using System.IO;
using System.Reflection;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Tests;

/// <summary>
/// Foundry Local's live speech model without the SDK's native runtime: the catalog and model are scripted stand-ins for the
/// SDK interfaces, and the native streaming request is a fake behind <see cref="FoundryLocalTranscriber.IFoundryStreamingAudio"/>.
/// </summary>
[Collection(VoiceSpeechToTextSettingsCollection.Name)]
public sealed class VoiceFoundryLocalCoverageTests
{
    /// <summary>Implements any SDK interface by handing each call to <see cref="Respond"/>.</summary>
    public class ScriptedInterface : DispatchProxy
    {
        private Func<MethodInfo, object?[], object?> respond = (_, _) => null;

        public static TInterface Create<TInterface>(Func<MethodInfo, object?[], object?> respond) where TInterface : class
        {
            TInterface proxy = Create<TInterface, ScriptedInterface>();
            ((ScriptedInterface)(object)proxy).respond = respond;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => respond(targetMethod!, args ?? []);
    }

    private sealed class ScriptedModel
    {
        public Func<Action<float>, CancellationToken, Task> Download { get; init; } = (_, _) => Task.CompletedTask;
        public Func<CancellationToken, Task> Load { get; init; } = _ => Task.CompletedTask;

        public IModel Create() => ScriptedInterface.Create<IModel>((method, args) => method.Name switch
        {
            "get_Id" => "nemotron-test",
            "DownloadAsync" => Download((Action<float>)args[0]!, (CancellationToken?)args[1] ?? CancellationToken.None),
            "LoadAsync" => Load((CancellationToken?)args[0] ?? CancellationToken.None),
            _ => throw new NotSupportedException(method.Name),
        });
    }

    /// <summary>The native request: records the PCM it is pushed, then (once input is finished) sends the scripted segments.</summary>
    private sealed class FakeStreamingAudio : FoundryLocalTranscriber.IFoundryStreamingAudio
    {
        private readonly TaskCompletionSource inputFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<byte[]> PushedPcm { get; } = [];
        public int MarkFinishedCount { get; private set; }
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (SpeechSegmentKind Kind, string? Text)[] Segments { get; init; } = [];
        public string? FullTranscript { get; init; }

        public void Push(byte[] pcmBytes) => PushedPcm.Add(pcmBytes);

        public void MarkFinished()
        {
            MarkFinishedCount++;
            inputFinished.TrySetResult();
        }

        public async Task<string?> ReadAsync(Action<SpeechSegmentKind, string?> onSegment)
        {
            await inputFinished.Task;
            foreach ((SpeechSegmentKind kind, string? text) in Segments) onSegment(kind, text);
            return FullTranscript;
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class Harness
    {
        public required FoundryLocalTranscriber Transcriber { get; init; }
        public List<string> Statuses { get; } = [];
        public List<string> RequestedAliases { get; } = [];
        public List<FakeStreamingAudio> OpenedAudio { get; } = [];
        public int UnavailableCount;
        public int ReadyCount;
    }

    private static Harness CreateHarness(Func<IModel?> findModel, string? fullTranscript = "warmed up")
    {
        Harness? harness = null;
        ICatalog catalog = ScriptedInterface.Create<ICatalog>((method, args) =>
        {
            Assert.Equal("GetModelAsync", method.Name);
            harness!.RequestedAliases.Add((string)args[0]!);
            return Task.FromResult(findModel());
        });
        harness = new Harness
        {
            Transcriber = new FoundryLocalTranscriber(() => Interlocked.Increment(ref harness!.UnavailableCount), () => Interlocked.Increment(ref harness!.ReadyCount), _ => Task.FromResult(catalog), _ =>
            {
                FakeStreamingAudio audio = new() { FullTranscript = fullTranscript };
                harness!.OpenedAudio.Add(audio);
                return audio;
            }),
        };
        harness.Transcriber.StatusChanged += harness.Statuses.Add;
        return harness;
    }

    [Fact]
    public async Task Load_DownloadsWithProgress_LoadsWarmsUp_ThenTranscribesAndStreams()
    {
        IModel model = new ScriptedModel
        {
            Download = (reportPercent, _) =>
            {
                reportPercent(42.7f);
                reportPercent(55f);
                reportPercent(100f); // The finished download isn't reported as progress.
                return Task.CompletedTask;
            },
        }.Create();
        Harness harness = CreateHarness(() => model);
        using FoundryLocalTranscriber transcriber = harness.Transcriber;
        Assert.Null(transcriber.BeginLiveTranscription());

        transcriber.Prepare(new VoiceSettings());
        transcriber.Prepare(new VoiceSettings()); // Already loading: one load.
        await transcriber.LoadTask;

        Assert.Equal([FoundryLocalTranscriber.ModelAlias], harness.RequestedAliases);
        Assert.Equal(["Loading live speech model...", "Downloading live speech model: 42%", "Downloading live speech model: 55%",
            "Loading live speech model...", "Live speech model ready."], harness.Statuses);
        Assert.Equal(1, harness.UnavailableCount); // The fallback gets ready during the first-run download, once.
        Assert.Equal(1, harness.ReadyCount); // ... and is told when it can go again.
        FakeStreamingAudio warmUp = Assert.Single(harness.OpenedAudio);
        Assert.Equal([16000, 16000], warmUp.PushedPcm.Select(pcm => pcm.Length)); // One second of silence in half-second pieces.

        Assert.Equal("warmed up", await transcriber.TranscribeAsync(new float[19200], CancellationToken.None));
        Assert.Equal([16000, 16000, 6400], harness.OpenedAudio[1].PushedPcm.Select(pcm => pcm.Length));
        using ILiveTranscription? live = transcriber.BeginLiveTranscription();
        Assert.IsType<FoundryLocalTranscriber.FoundryLiveTranscription>(live);
        Assert.Equal(3, harness.OpenedAudio.Count);
    }

    [Fact]
    public async Task ModelMissingFromTheCatalog_FailsOnce_AndRetriesOnTheNextPrepare()
    {
        Harness harness = CreateHarness(() => null);
        using FoundryLocalTranscriber transcriber = harness.Transcriber;

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;
        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.Equal(2, harness.RequestedAliases.Count);
        Assert.Equal("Live speech model failed to load (\"nemotron-speech-streaming-en-0.6b\" isn't in the Foundry Local catalog.); using Whisper.",
            harness.Statuses[^1]);
        Assert.Equal(1, harness.UnavailableCount); // Reported once, however often it fails.
        Assert.Equal(0, harness.ReadyCount);
        Assert.Null(transcriber.BeginLiveTranscription());
        InvalidOperationException notReady = await Assert.ThrowsAsync<InvalidOperationException>(() => transcriber.TranscribeAsync([], CancellationToken.None));
        Assert.Equal(harness.Statuses[^1], notReady.Message);
    }

    [Fact]
    public async Task ModelThatFailsToLoad_IsNotUsed()
    {
        IModel model = new ScriptedModel { Load = _ => throw new IOException("onnx file is corrupt") }.Create();
        Harness harness = CreateHarness(() => model);
        using FoundryLocalTranscriber transcriber = harness.Transcriber;

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.Equal("Live speech model failed to load (onnx file is corrupt); using Whisper.", harness.Statuses[^1]);
        Assert.Equal(1, harness.UnavailableCount);
        Assert.Null(transcriber.BeginLiveTranscription());
    }

    [Fact]
    public async Task DisposedWhileDownloading_StopsWithoutReportingAFailure()
    {
        TaskCompletionSource downloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IModel model = new ScriptedModel
        {
            Download = async (_, cancellationToken) =>
            {
                downloadStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            },
        }.Create();
        Harness harness = CreateHarness(() => model);
        FoundryLocalTranscriber transcriber = harness.Transcriber;

        transcriber.Prepare(new VoiceSettings());
        await downloadStarted.Task;
        transcriber.Dispose();
        await transcriber.LoadTask;

        Assert.Equal(["Loading live speech model..."], harness.Statuses);
        Assert.Equal(0, harness.UnavailableCount);
    }

    [Fact]
    public async Task Load_WithNobodyWatchingItsStatus_StillGetsReady()
    {
        IModel model = new ScriptedModel().Create();
        ICatalog catalog = ScriptedInterface.Create<ICatalog>((_, _) => Task.FromResult(model));
        using FoundryLocalTranscriber transcriber = new(() => { }, () => { }, _ => Task.FromResult(catalog), _ => new FakeStreamingAudio());

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.NotNull(transcriber.BeginLiveTranscription());
    }

    [Fact]
    public async Task DefaultTranscriber_IsNotReadyUntilPrepared()
    {
        using FoundryLocalTranscriber transcriber = new(() => { }, () => { });

        Assert.Null(transcriber.BeginLiveTranscription());
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => transcriber.TranscribeAsync([], CancellationToken.None));
        Assert.Equal("Live speech model not loaded yet.", exception.Message);
    }

    // --- One streaming request ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Live_SendsClampedLittleEndianPcm_AndReleasesTheRequestWhenItEnds()
    {
        FakeStreamingAudio audio = new() { FullTranscript = " Whole transcript. " };
        FoundryLocalTranscriber.FoundryLiveTranscription live = new(audio);

        live.Append([0.5f, -1.5f, 1f, 0f]);
        string transcript = await live.FinishAsync(CancellationToken.None);

        short[] samples = [.. Enumerable.Range(0, 4).Select(index => BitConverter.ToInt16(audio.PushedPcm[0], index * 2))];
        short[] expectedSamples = [16383, short.MinValue, short.MaxValue, 0];
        Assert.Equal(expectedSamples, samples);
        Assert.Equal("Whole transcript.", transcript); // The SDK's whole transcript wins over the segments.
        await audio.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Live_RaisesTheTextSoFar_AndFallsBackToTheFinalSegments()
    {
        FakeStreamingAudio audio = new()
        {
            Segments =
            [
                (SpeechSegmentKind.Partial, "open the"), (SpeechSegmentKind.Partial, "open the"), (SpeechSegmentKind.Final, "open the menu"),
                (SpeechSegmentKind.None, " please"), (SpeechSegmentKind.Final, "  "),
            ],
            FullTranscript = " ",
        };
        FoundryLocalTranscriber.FoundryLiveTranscription live = new(audio);
        List<string> texts = [];
        live.TextChanged += texts.Add;

        Assert.Equal("open the menu", await live.FinishAsync(CancellationToken.None));
        Assert.Equal(["open the", "open the menu", "open the menu please"], texts); // A repeated guess raises nothing.
    }

    [Fact]
    public async Task Live_DroppedRecording_IgnoresLaterAudio_AndFinishesOnce()
    {
        FakeStreamingAudio audio = new() { Segments = [(SpeechSegmentKind.Final, "tap")] };
        FoundryLocalTranscriber.FoundryLiveTranscription live = new(audio);

        live.Dispose();
        live.Append([0.1f]);
        live.Dispose();

        Assert.Equal("tap", await live.FinishAsync(CancellationToken.None)); // Nobody listening for text is fine.
        Assert.Empty(audio.PushedPcm);
        Assert.Equal(1, audio.MarkFinishedCount);
    }

    // --- The process-wide manager ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Runtime_WithoutItsNativeLibrary_IsUnavailable_AndNeverCreatesTheManager()
    {
        Task? creation = null;
        string missingLibraryPath = Path.Combine(Path.GetTempPath(), "ClickyTests", Guid.NewGuid().ToString("N"), "foundry_local.dll");
        int createCount = 0;

        Task result = FoundryLocalRuntime.CreateOnceAsync(ref creation, missingLibraryPath, () => { createCount++; return Task.CompletedTask; });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => result);
        Assert.Equal($"Foundry Local's native runtime couldn't be loaded from {missingLibraryPath}.", exception.Message);
        Assert.Equal(0, createCount);
        Assert.Null(creation);
    }

    [Fact]
    public void Runtime_CreatesTheManagerOnce()
    {
        Task? creation = null;
        string loadableLibraryPath = Path.Combine(Environment.SystemDirectory, "kernel32.dll"); // Any library that loads.
        TaskCompletionSource managerCreated = new();
        int createCount = 0;

        Task first = FoundryLocalRuntime.CreateOnceAsync(ref creation, loadableLibraryPath, () => { createCount++; return managerCreated.Task; });
        Task second = FoundryLocalRuntime.CreateOnceAsync(ref creation, loadableLibraryPath, () => { createCount++; return Task.CompletedTask; });

        Assert.Equal(1, createCount);
        Assert.Same(managerCreated.Task, first);
        Assert.Same(first, second);
        Assert.Same(first, creation);
    }

    [Fact]
    public void Runtime_AFailedOrCancelledCreation_IsTriedAgain()
    {
        string loadableLibraryPath = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        foreach (Task failed in (Task[])[Task.FromException(new InvalidOperationException("no")), Task.FromCanceled(new CancellationToken(true))])
        {
            Task? creation = failed;
            int createCount = 0;

            Task retried = FoundryLocalRuntime.CreateOnceAsync(ref creation, loadableLibraryPath, () => { createCount++; return Task.CompletedTask; });

            Assert.Equal(1, createCount);
            Assert.Same(retried, creation);
            Assert.True(retried.IsCompletedSuccessfully);
        }
    }

    [Fact]
    public void Runtime_KeepsFoundryFilesInClickysFolders_WithTelemetryCut()
    {
        Microsoft.AI.Foundry.Local.Configuration configuration = FoundryLocalRuntime.CreateConfiguration();

        string clickyDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky");
        Assert.Equal("Clicky", configuration.AppName);
        Assert.Equal(Path.Combine(clickyDataFolder, "foundry"), configuration.AppDataDir);
        Assert.Equal(Path.Combine(ModelFileDownload.ModelsFolderPath, "foundry"), configuration.ModelCacheDir);
        Assert.Equal(Path.Combine(clickyDataFolder, "logs", "foundry"), configuration.LogsDir);
        Assert.Equal(Microsoft.AI.Foundry.Local.LogLevel.Warning, configuration.LogLevel);
        Assert.True(configuration.DisableNonessentialTelemetry);
    }
}
