using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Kokoro's speaker, sound output and v1.1-zh model at their edges, with the model, downloads and sound card faked (nothing is
/// played) and v1.1 files written to a temp folder.
/// </summary>
[Collection(KokoroVoices.Collection)]
public sealed class VoiceKokoroCoverageTests : IDisposable
{
    private static readonly WaveFormat SpeechFormat = new(24000, 16, 1);
    private static readonly string LangCode = KokoroLangCodeHelper.GetLangCode(KokoroVoiceManager.GetVoice(KokoroLocalSpeaker.DefaultVoiceName));
    private readonly string temporaryFolderPath = Path.Combine(Path.GetTempPath(), "ClickyTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolderPath)) Directory.Delete(temporaryFolderPath, recursive: true);
    }

    // ---- KokoroAudioOutput ----

    /// <summary>A sound card the test can make fail (PlaybackStopped with an exception), and whose opening can be held.</summary>
    private sealed class FailingWavePlayer : IWavePlayer
    {
        public IWaveProvider? Source { get; private set; }
        public bool IsDisposed { get; private set; }
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; } = 1;
        public WaveFormat OutputWaveFormat => SpeechFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public void Init(IWaveProvider waveProvider) => Source = waveProvider;
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Dispose() => IsDisposed = true;
        public void RaiseStopped(Exception? exception) => PlaybackStopped?.Invoke(this, new StoppedEventArgs(exception));
    }

    [Fact]
    public async Task AnIdleDevice_PlaysSilence_AndAReplysAudioWhilePlaying()
    {
        using KokoroAudioOutput output = new(() => new FailingWavePlayer(), SpeechFormat, () => "speakers");
        KokoroAudioOutput.Device device = await output.GetOrOpenAsync();
        IWaveProvider deviceAudio = device;
        byte[] buffer = [1, 2, 3, 4];

        Assert.Equal(4, deviceAudio.Read(buffer, 0, 4));
        Assert.Equal([0, 0, 0, 0], buffer);

        BufferedWaveProvider reply = new(SpeechFormat);
        reply.AddSamples([5, 6], 0, 2);
        device.Play(reply);
        Assert.Equal(4, deviceAudio.Read(buffer, 0, 4)); // Buffered audio, then the buffer's own silence.
        Assert.Equal([5, 6, 0, 0], buffer);
    }

    [Fact]
    public async Task ADeviceStillOpening_IsSharedByEveryCaller()
    {
        using ManualResetEventSlim openGate = new();
        int createdCount = 0;
        using KokoroAudioOutput output = new(() =>
        {
            Interlocked.Increment(ref createdCount);
            openGate.Wait(TimeSpan.FromSeconds(10));
            return new FailingWavePlayer();
        }, SpeechFormat, () => "speakers");

        Task<KokoroAudioOutput.Device> first = output.GetOrOpenAsync();
        Task<KokoroAudioOutput.Device> second = output.GetOrOpenAsync();
        openGate.Set();

        Assert.Same(first, second);
        Assert.Same(await first, await second);
        Assert.Equal(1, createdCount);
    }

    [Fact]
    public async Task ADeviceThatFails_IsReopenedNextTime_ButAStopOnPurposeOrAnOldDevicesFailureChangesNothing()
    {
        using ManualResetEventSlim openGate = new(initialState: true);
        List<FailingWavePlayer> players = [];
        using KokoroAudioOutput output = new(() =>
        {
            openGate.Wait(TimeSpan.FromSeconds(10));
            FailingWavePlayer player = new();
            lock (players) players.Add(player);
            return player;
        }, SpeechFormat, () => "speakers");
        KokoroAudioOutput.Device first = await output.GetOrOpenAsync();

        players[0].RaiseStopped(null); // Stopped on purpose.
        Assert.Same(first, await output.GetOrOpenAsync());

        players[0].RaiseStopped(new IOException("unplugged"));
        players[0].RaiseStopped(new IOException("unplugged")); // Already forgotten.
        openGate.Reset();
        Task<KokoroAudioOutput.Device> reopening = output.GetOrOpenAsync();
        players[0].RaiseStopped(new IOException("unplugged")); // While the new one opens.
        openGate.Set();
        KokoroAudioOutput.Device second = await reopening;
        players[0].RaiseStopped(new IOException("unplugged")); // The old device, after the new one opened.

        Assert.NotSame(first, second);
        Assert.Same(second, await output.GetOrOpenAsync());
        Assert.Equal(2, players.Count);
    }

    [Fact]
    public async Task Dispose_ClosesAnOpenDevice_AndIsHarmlessWithNone()
    {
        FailingWavePlayer player = new();
        KokoroAudioOutput output = new(() => player, SpeechFormat, () => "speakers");
        await output.GetOrOpenAsync();

        output.Dispose();
        output.Dispose();

        Assert.True(player.IsDisposed);
    }

    [Fact]
    public void TheDefaultOutputDevice_IsNullWhenItCantBeRead()
    {
        Assert.Equal("speakers", KokoroAudioOutput.GetDefaultOutputDeviceId(() => "speakers"));
        Assert.Null(KokoroAudioOutput.GetDefaultOutputDeviceId(() => throw new System.Runtime.InteropServices.COMException("no audio endpoint")));
    }

    // ---- KokoroV11Zh ----

    private const string V11DownloadBaseUrl = "https://huggingface.co/onnx-community/Kokoro-82M-v1.1-zh-ONNX/resolve/6cc0f0d2ebe369a68b0df87c2b65c1af8c0ac3e3/";

    private static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FakeFileServer(Func<HttpRequestMessage, byte[]> serve) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (RequestedUrls) RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(serve(request)) });
        }
    }

    [Fact]
    public void V11Paths_AreInItsOwnModelsSubfolder()
    {
        Assert.Equal(Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.1-zh"), KokoroV11Zh.FolderPath);
        Assert.Equal(Path.Combine(KokoroV11Zh.FolderPath, "af_sol.bin"), KokoroV11Zh.VoiceFilePath("AF_Sol"));
        Assert.True(KokoroV11Zh.IsModelFile(Path.Combine(KokoroV11Zh.FolderPath, "model.onnx")));
        Assert.False(KokoroV11Zh.IsModelFile(Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx")));
    }

    [Fact]
    public async Task V11Download_FetchesThePinnedModelAndVoice_ChecksTheirHashes_AndThenUsesTheFilesOnDisk()
    {
        byte[] modelBytes = [1, 2, 3, 4, 5];
        byte[] voiceBytes = [6, 7, 8];
        FakeFileServer server = new(request => request.RequestUri!.AbsolutePath.EndsWith("model.onnx") ? modelBytes : voiceBytes);
        List<int> percents = [];
        Dictionary<string, string> voiceHashes = new(StringComparer.OrdinalIgnoreCase) { ["af_sol"] = Sha256Of(voiceBytes) };

        string modelFilePath = await KokoroV11Zh.EnsureDownloadedAsync("AF_SOL", percents.Add, temporaryFolderPath, new HttpClient(server),
            Sha256Of(modelBytes), voiceHashes, CancellationToken.None);
        await KokoroV11Zh.EnsureDownloadedAsync("af_sol", percents.Add, temporaryFolderPath, new HttpClient(server),
            Sha256Of(modelBytes), voiceHashes, CancellationToken.None);

        Assert.Equal(Path.Combine(temporaryFolderPath, "model.onnx"), modelFilePath);
        Assert.Equal(modelBytes, File.ReadAllBytes(modelFilePath));
        Assert.Equal(voiceBytes, File.ReadAllBytes(Path.Combine(temporaryFolderPath, "af_sol.bin")));
        Assert.Equal([V11DownloadBaseUrl + "onnx/model.onnx", V11DownloadBaseUrl + "voices/af_sol.bin"], server.RequestedUrls);
        Assert.Equal([100], percents); // The model's progress only; the voice is small.
    }

    [Fact]
    public async Task V11Download_AFileThatDoesntMatchItsHash_IsDeleted_AndTheVoiceIsNotFetched()
    {
        FakeFileServer server = new(_ => [9, 9, 9]);
        Dictionary<string, string> voiceHashes = new() { ["af_sol"] = Sha256Of([6]) };

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => KokoroV11Zh.EnsureDownloadedAsync("af_sol", _ => { },
            temporaryFolderPath, new HttpClient(server), Sha256Of([1]), voiceHashes, CancellationToken.None));

        Assert.Equal("model.onnx doesn't match its expected hash.", exception.Message);
        Assert.False(File.Exists(Path.Combine(temporaryFolderPath, "model.onnx")));
        Assert.Single(server.RequestedUrls);
    }

    private string WriteV11Voice(string voiceName, float firstFeature)
    {
        float[] features = new float[510 * 256];
        features[0] = firstFeature;
        features[^1] = -firstFeature;
        byte[] bytes = new byte[features.Length * sizeof(float)];
        Buffer.BlockCopy(features, 0, bytes, 0, bytes.Length);
        Directory.CreateDirectory(temporaryFolderPath);
        string voiceFilePath = Path.Combine(temporaryFolderPath, $"{voiceName}.bin");
        File.WriteAllBytes(voiceFilePath, bytes);
        return voiceFilePath;
    }

    [Fact]
    public void V11Voice_IsRead_AsA510By1By256Style_AndAnyOtherSizeIsRefused()
    {
        KokoroVoice voice = KokoroV11Zh.ReadVoice(WriteV11Voice("af_maple", 0.5f));
        Assert.Equal("af_maple", voice.Name);
        Assert.Equal([510, 1, 256], new[] { voice.Features.GetLength(0), voice.Features.GetLength(1), voice.Features.GetLength(2) });
        Assert.Equal(0.5f, voice.Features[0, 0, 0]);
        Assert.Equal(-0.5f, voice.Features[509, 0, 255]);

        string truncatedFilePath = Path.Combine(temporaryFolderPath, "broken.bin");
        File.WriteAllBytes(truncatedFilePath, new byte[100]);
        Assert.Throws<InvalidDataException>(() => KokoroV11Zh.ReadVoice(truncatedFilePath));
    }

    [Fact]
    public void V11Synthesis_PadsTheTokens_DropsSymbolsItLacks_AndPicksTheStyleRowForTheTokenCount()
    {
        float[,,] voiceStyle = new float[510, 1, 3];
        voiceStyle[1, 0, 0] = 7f; // Two tokens survive: row 1.
        voiceStyle[1, 0, 2] = 9f;
        List<NamedOnnxValue> runInputs = [];

        float[] samples = KokoroV11Zh.Synthesize([5, 99, -3], voiceStyle, 1.1f, "input_ids", token => token == 99, inputs =>
        {
            runInputs.AddRange(inputs);
            return [0.25f];
        });

        Assert.Equal([0.25f], samples);
        Assert.Equal(["input_ids", "style", "speed"], runInputs.Select(input => input.Name));
        Assert.Equal([0L, 5L, 4L, 0L], runInputs[0].AsTensor<long>().ToArray()); // <pad> 5, an unknown symbol as 4, <pad>.
        Assert.Equal([7f, 0f, 9f], runInputs[1].AsTensor<float>().ToArray());
        Assert.Equal([1.1f], runInputs[2].AsTensor<float>().ToArray());
    }

    [Fact]
    public void V11Synthesis_OfNothing_RunsNothing_AndALongLineIsCutTo510Tokens()
    {
        int runCount = 0;
        float[] nothing = KokoroV11Zh.Synthesize([1, 2], new float[510, 1, 4], 1f, "tokens", _ => true, _ => { runCount++; return [1f]; });
        Assert.Empty(nothing);
        Assert.Equal(0, runCount);

        long tokenCount = 0;
        KokoroV11Zh.Synthesize(Enumerable.Repeat(3, 600).ToArray(), new float[510, 1, 4], 1f, "tokens", _ => false, inputs =>
        {
            tokenCount = inputs.First().AsTensor<long>().Length;
            return [];
        });
        Assert.Equal(510 + 2, tokenCount);
    }

    [Fact]
    public void LoadingAModelFileThatIsntThere_FailsWithOnnxRuntimesError_ForEitherModel()
    {
        Assert.ThrowsAny<OnnxRuntimeException>(() => KokoroLocalSpeaker.LoadModelFile(Path.Combine(KokoroV11Zh.FolderPath, $"missing-{Guid.NewGuid():N}.onnx"), spinning: false));
        Assert.ThrowsAny<OnnxRuntimeException>(() => KokoroLocalSpeaker.LoadModelFile(Path.Combine(temporaryFolderPath, "missing.onnx"), spinning: true));
    }

    // ---- KokoroLocalSpeaker ----

    /// <summary>A short tone per chunk, optionally slow; counts its calls.</summary>
    private sealed class ToneModel
    {
        private int synthesizeCallCount;
        public TimeSpan TimePerChunk { get; init; } = TimeSpan.Zero;
        public int SynthesizeCallCount => Volatile.Read(ref synthesizeCallCount);
        public List<int> ChunkLengths { get; } = [];

        public KokoroInference Load(string modelFilePath, bool spinning) => new((tokens, _, _) =>
        {
            Interlocked.Increment(ref synthesizeCallCount);
            lock (ChunkLengths) ChunkLengths.Add(tokens.Length);
            Thread.Sleep(TimePerChunk);
            return VoiceTestAudio.Tone(0.02, 0.5f);
        }, () => { });
    }

    private static KokoroLocalSpeaker CreateSpeaker(ToneModel model, Func<string, Action<int>, CancellationToken, Task<string>>? ensureModelDownloadedAsync = null,
        Func<string, string>? getV11VoiceFilePath = null, Func<IWavePlayer>? createWavePlayer = null, Func<int, TimeSpan>? getRetryDelay = null) =>
        new(ensureModelDownloadedAsync ?? ((_, _, _) => Task.FromResult("fake-model.onnx")), model.Load,
            createWavePlayer ?? (() => new KokoroLocalSpeakerTests.FakeWavePlayer()), new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(),
            getRetryDelay, () => "speakers", getV11VoiceFilePath);

    private static async Task WaitForStatusAsync(KokoroLocalSpeaker speaker, Action prepare, string status)
    {
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(string reported) { if (reported == status) reached.TrySetResult(); }
        speaker.StatusChanged += OnStatus;
        prepare();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        speaker.StatusChanged -= OnStatus;
    }

    [Fact]
    public async Task Prepend_ForwardsTheLaterLines_AfterTheFirst()
    {
        Channel<SpokenLine> laterLines = Channel.CreateUnbounded<SpokenLine>();
        laterLines.Writer.TryWrite(new SpokenLine("second"));
        laterLines.Writer.TryWrite(new SpokenLine("third"));
        laterLines.Writer.TryComplete();

        ChannelReader<SpokenLine> lines = SpokenLines.Prepend(new SpokenLine("first"), laterLines.Reader, CancellationToken.None);
        List<string> read = [];
        await foreach (SpokenLine line in lines.ReadAllAsync().WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token)) read.Add(line.Text);

        Assert.Equal(["first", "second", "third"], read);
    }

    [Fact]
    public async Task Prepend_StopsForwardingWhenCancelled()
    {
        Channel<SpokenLine> laterLines = Channel.CreateUnbounded<SpokenLine>();
        using CancellationTokenSource cancellation = new();
        ChannelReader<SpokenLine> lines = SpokenLines.Prepend(new SpokenLine("first"), laterLines.Reader, cancellation.Token);

        cancellation.Cancel();
        List<string> read = [];
        await foreach (SpokenLine line in lines.ReadAllAsync().WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token)) read.Add(line.Text);

        Assert.Equal(["first"], read);
    }

    [Fact]
    public void TheAppsSpeaker_IsBuiltWithoutLoadingAnything()
    {
        using KokoroLocalSpeaker speaker = new();

        Assert.False(speaker.IsSpeaking);
    }

    [Fact]
    public async Task AV11Voice_IsReadOnceItsDownloadBringsIt_AndAV10VoiceThenNeedsARestart()
    {
        ToneModel model = new();
        string voiceFilePath = Path.Combine(temporaryFolderPath, "af_sol.bin");
        List<string> statuses = [];
        KokoroLocalSpeaker speaker = CreateSpeaker(model, (voiceName, _, _) =>
        {
            WriteV11Voice(voiceName, 0.1f); // The download brings the voice file with the model.
            return Task.FromResult(Path.Combine(temporaryFolderPath, "model.onnx"));
        }, getV11VoiceFilePath: voiceName => Path.Combine(temporaryFolderPath, $"{voiceName.ToLowerInvariant()}.bin"));
        speaker.StatusChanged += status => { lock (statuses) statuses.Add(status); };
        bool soundStarted = false;
        speaker.SoundStarted += () => soundStarted = true;

        Assert.False(File.Exists(voiceFilePath));
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings { KokoroVoice = "af_sol" }), "Voice model ready.");
        await speaker.SpeakAsync("Hello there.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        speaker.Prepare(new VoiceSettings { KokoroVoice = "af_heart" });

        Assert.True(soundStarted);
        Assert.True(model.SynthesizeCallCount >= 2, "warm-up and the line");
        lock (statuses) Assert.StartsWith("Restart Pointling to use the Kokoro voice \"af_heart\"", statuses[^1]);
        speaker.Dispose();
    }

    [Fact]
    public async Task AV11Voice_KeepsItsPrerenderedLines_AfterAConfigSavePreparesTheSameVoiceAgain()
    {
        ToneModel model = new();
        WriteV11Voice("af_sol", 0.1f);
        using KokoroLocalSpeaker speaker = new((_, _, _) => Task.FromResult(Path.Combine(temporaryFolderPath, "model.onnx")), model.Load,
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(), null, () => "speakers",
            voiceName => Path.Combine(temporaryFolderPath, $"{voiceName.ToLowerInvariant()}.bin")) { PrerenderedLines = ["One moment."] };
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings { KokoroVoice = "af_sol" }), "Voice model ready.");
        speaker.Prepare(new VoiceSettings { KokoroVoice = "af_sol" }); // What any config save does, such as picking the answering backend.
        int callsBefore = model.SynthesizeCallCount;

        await speaker.SpeakAsync("One moment.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(callsBefore, model.SynthesizeCallCount);
    }

    [Fact]
    public async Task LinesThatOnlyPoint_StartBeforeAnySound_OrInTurnOnceSpeechIsPlaying()
    {
        KokoroLocalSpeaker speaker = CreateSpeaker(new ToneModel());
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings()), "Voice model ready.");
        List<string> started = [];
        Channel<SpokenLine> lines = Channel.CreateUnbounded<SpokenLine>();
        lines.Writer.TryWrite(new SpokenLine(" ", () => { lock (started) started.Add("point before"); }));
        lines.Writer.TryWrite(new SpokenLine("Here it is.", () => { lock (started) started.Add("speech"); }));
        lines.Writer.TryWrite(new SpokenLine("", () => { lock (started) started.Add("point after"); }));
        lines.Writer.TryComplete();

        await speaker.SpeakLinesAsync(lines.Reader, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        lock (started) Assert.Equal(["point before", "speech", "point after"], started);
        speaker.Dispose();
    }

    [Fact]
    public async Task ALineCutAtCommas_IsSpokenChunkByChunk()
    {
        ToneModel model = new();
        KokoroLocalSpeaker speaker = CreateSpeaker(model);
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings { KokoroFirstChunk = KokoroFirstChunk.Words }), "Voice model ready.");

        await speaker.SpeakAsync("Okay, so first, open the settings, then click the button, and after that, choose the option you want.",
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(model.SynthesizeCallCount >= 3, "warm-up and at least two chunks");
        Assert.False(speaker.IsSpeaking);
        speaker.Dispose();
    }

    // A reply that only points (no words) plays nothing, so it finishes once its line has started instead of waiting forever
    // for queued silence that never plays to drain.
    [Fact]
    public async Task AReplyThatOnlyPoints_FinishesAtOnce()
    {
        ToneModel model = new();
        KokoroLocalSpeaker speaker = CreateSpeaker(model);
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings()), "Voice model ready.");
        Channel<SpokenLine> lines = Channel.CreateUnbounded<SpokenLine>();
        bool pointed = false;
        lines.Writer.TryWrite(new SpokenLine(" ", () => pointed = true));
        lines.Writer.Complete();

        await speaker.SpeakLinesAsync(lines.Reader, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(pointed);
        Assert.False(speaker.IsSpeaking);
        Assert.Equal(1, model.SynthesizeCallCount); // Only the warm-up: nothing to synthesize.
        speaker.Dispose();
    }

    [Fact]
    public async Task CancelledBeforeTheFirstChunkIsReady_StopsWithoutASound()
    {
        ToneModel model = new() { TimePerChunk = TimeSpan.FromMilliseconds(300) };
        List<KokoroLocalSpeakerTests.FakeWavePlayer> players = [];
        KokoroLocalSpeaker speaker = CreateSpeaker(model, createWavePlayer: () =>
        {
            KokoroLocalSpeakerTests.FakeWavePlayer player = new();
            lock (players) players.Add(player);
            return player;
        });
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings()), "Voice model ready.");
        using CancellationTokenSource cancellation = new();

        Task speech = speaker.SpeakAsync("That's the Save button.", cancellation.Token);
        cancellation.Cancel();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));

        lock (players) Assert.DoesNotContain(players, player => player.HasPlayed);
        speaker.Dispose();
    }

    [Fact]
    public async Task AnUnknownVoice_LoadsTheModelButSkipsTheWarmUpAndPrerendering_AndNeverSaysReady()
    {
        ToneModel model = new();
        TaskCompletionSource outputOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KokoroLocalSpeaker speaker = new((_, _, _) => Task.FromResult("fake-model.onnx"), model.Load, () =>
        {
            outputOpened.TrySetResult();
            return new KokoroLocalSpeakerTests.FakeWavePlayer();
        }, new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(), getDefaultOutputDeviceId: () => "speakers")
        {
            PrerenderedLines = ["One moment."]
        };

        speaker.Prepare(new VoiceSettings { KokoroVoice = "zz_nobody" }); // Nobody listens to the statuses either.
        await outputOpened.Task.WaitAsync(TimeSpan.FromSeconds(10)); // Opened right after the load.
        await Task.Delay(100);

        Assert.Equal(0, model.SynthesizeCallCount);
        speaker.Dispose();
    }

    /// <summary>The Windows voice, faked: each line "plays" at once and raises <see cref="SoundStarted"/>.</summary>
    private sealed class SoundingFallbackSpeaker : ITextToSpeechSpeaker
    {
        public List<string> SpokenTexts { get; } = [];
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action? SoundStarted;
        public bool IsSpeaking => false;
        public void Prepare(VoiceSettings voiceSettings) { }
        public Task SpeakAsync(string text, CancellationToken cancellationToken) => SpeakLinesAsync(SpokenLines.Single(text), cancellationToken);

        public async Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
        {
            await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(cancellationToken))
            {
                SpokenTexts.Add(spokenLine.Text);
                SoundStarted?.Invoke();
            }
        }

        public void StopSpeaking() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task TheWindowsVoicesFirstSound_IsReportedAsTheSpeakersOwn()
    {
        SoundingFallbackSpeaker fallbackSpeaker = new();
        using KokoroLocalSpeaker speaker = new((_, _, _) => Task.FromException<string>(new HttpRequestException("offline")), new ToneModel().Load,
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), fallbackSpeaker, getDefaultOutputDeviceId: () => "speakers");
        int soundStartedCount = 0;

        await speaker.SpeakAsync("Nobody listening yet.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        speaker.SoundStarted += () => soundStartedCount++;
        await speaker.SpeakAsync("Now somebody is.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["Nobody listening yet.", "Now somebody is."], fallbackSpeaker.SpokenTexts);
        Assert.Equal(1, soundStartedCount);
    }

    [Fact]
    public async Task CancelledOnceSpeechIsPlaying_StopsTheSoundOutput()
    {
        ToneModel model = new() { TimePerChunk = TimeSpan.FromMilliseconds(200) };
        List<KokoroLocalSpeakerTests.FakeWavePlayer> players = [];
        KokoroLocalSpeaker speaker = CreateSpeaker(model, createWavePlayer: () =>
        {
            KokoroLocalSpeakerTests.FakeWavePlayer player = new();
            lock (players) players.Add(player);
            return player;
        });
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings()), "Voice model ready.");
        TaskCompletionSource soundStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        speaker.SoundStarted += () => soundStarted.TrySetResult();
        using CancellationTokenSource cancellation = new();

        Task speech = speaker.SpeakAsync("That's the Save button. It's in the top left corner. Click it, and your changes are kept.", cancellation.Token);
        await soundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));

        lock (players) Assert.Equal(PlaybackState.Stopped, Assert.Single(players).PlaybackState);
        speaker.Dispose();
    }

    [Fact]
    public async Task DisposedWhileWaitingToRetry_StopsRetrying()
    {
        int attemptCount = 0;
        KokoroLocalSpeaker speaker = CreateSpeaker(new ToneModel(), (_, _, _) =>
        {
            Interlocked.Increment(ref attemptCount);
            return Task.FromException<string>(new HttpRequestException("offline"));
        }, getRetryDelay: _ => TimeSpan.FromMinutes(10));
        await WaitForStatusAsync(speaker, () => speaker.Prepare(new VoiceSettings()), "Voice model failed to load: offline Trying again in 10 min.");

        speaker.Dispose();
        await Task.Delay(100);

        Assert.Equal(1, attemptCount);
    }

    [Fact]
    public async Task DisposedWhileDownloading_StopsQuietly()
    {
        TaskCompletionSource downloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource downloadEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> statuses = [];
        KokoroLocalSpeaker speaker = CreateSpeaker(new ToneModel(), async (_, _, cancellationToken) =>
        {
            downloadStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return "never";
            }
            finally
            {
                downloadEnded.TrySetResult();
            }
        });
        speaker.StatusChanged += status => { lock (statuses) statuses.Add(status); };

        speaker.Prepare(new VoiceSettings());
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        speaker.Dispose();
        await downloadEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        lock (statuses) Assert.DoesNotContain(statuses, status => status.Contains("failed"));
    }

    private static string[] Chunks(string line, KokoroFirstChunk firstChunk) =>
        [.. KokoroLocalSpeaker.SplitFirstLine(Tokenizer.Tokenize(line, LangCode), firstChunk, LangCode)
            .Select(chunk => new string(chunk.Select(token => Tokenizer.TokenToChar[token]).ToArray()).Trim())];

    [Fact]
    public void Phrase_KeepsAShortLineWhole()
    {
        Assert.Single(Chunks("open the settings.", KokoroFirstChunk.Phrase));
    }

    [Fact]
    public void Phrase_LeavesACutAlone_WhenTheFirstChunkIsOneLongWord()
    {
        string line = string.Concat(Enumerable.Repeat("supercalifragilistic", 3)) + " is a word.";

        Assert.Equal(Chunks(line, KokoroFirstChunk.Words), Chunks(line, KokoroFirstChunk.Phrase));
    }

    [Fact]
    public void Phrase_BacksOffARunOfSmallWords_NoFurtherThanTenTokens()
    {
        string line = "go to the of the a an in on at with by from into and or but as than the end of it all.";

        int[] tokens = Tokenizer.Tokenize(line, LangCode);

        List<int[]> phrase = KokoroLocalSpeaker.SplitFirstLine(tokens, KokoroFirstChunk.Phrase, LangCode);
        List<int[]> words = KokoroLocalSpeaker.SplitFirstLine(tokens, KokoroFirstChunk.Words, LangCode);

        Assert.InRange(phrase[0].Length, 9, words[0].Length - 1); // Moved back, but never under ten tokens (less the space).
    }
}
