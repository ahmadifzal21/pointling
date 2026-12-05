using System.IO;
using System.Net;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>The Kokoro speaker's own logic, with the model download faked and the Windows fallback voice recorded, not played.</summary>
[Collection(KokoroVoices.Collection)] // KokoroSharp's voice loading isn't safe in parallel.
public sealed class KokoroLocalSpeakerTests : IDisposable
{
    private readonly string scratchModelsFolderPath = Path.Combine(Path.GetTempPath(), "ClickyTests", Guid.NewGuid().ToString("N"), "models");

    /// <summary>Records what it was asked to say ("speaking" lasts until stopped) and, as Woof's Kokoro, each load, backup and release.</summary>
    internal sealed class RecordingFallbackSpeaker : IKokoroBackup
    {
        private TaskCompletionSource? currentSpeech;
        private readonly List<string> calls = [];
        public List<string> SpokenTexts { get; } = [];
        public int StopCount { get; private set; }
        public bool IsDisposed { get; private set; }
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action? SoundStarted { add { } remove { } }
        public bool IsSpeaking => currentSpeech is { Task.IsCompleted: false };

        /// <summary>"load", "backup" and "release", in order.</summary>
        public IReadOnlyList<string> Calls { get { lock (calls) return [.. calls]; } }

        private void Record(string call) { lock (calls) calls.Add(call); }
        public void Prepare(VoiceSettings voiceSettings) => Record("load");
        public void PrepareAsBackup(VoiceSettings voiceSettings) => Record("backup");
        public void Release() => Record("release");

        public Task SpeakAsync(string text, CancellationToken cancellationToken)
        {
            SpokenTexts.Add(text);
            currentSpeech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return currentSpeech.Task;
        }

        public async Task SpeakLinesAsync(System.Threading.Channels.ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
        {
            currentSpeech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource thisSpeech = currentSpeech;
            try
            {
                await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(cancellationToken))
                {
                    SpokenTexts.Add(spokenLine.Text);
                    spokenLine.OnStarted?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await thisSpeech.Task;
        }

        public void StopSpeaking()
        {
            StopCount++;
            currentSpeech?.TrySetResult();
        }

        public void Dispose() => IsDisposed = true;
    }

    private static (KokoroLocalSpeaker Speaker, RecordingFallbackSpeaker Fallback, List<string> Statuses, TaskCompletionSource LoadFailed)
        CreateSpeakerWhoseModelDownloadFails()
    {
        RecordingFallbackSpeaker fallbackSpeaker = new();
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromException<string>(new InvalidOperationException("offline")), FakeKokoroModel.NeverLoaded,
            () => new FakeWavePlayer(), fallbackSpeaker);
        List<string> statuses = [];
        TaskCompletionSource loadFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status =>
        {
            lock (statuses) statuses.Add(status);
            if (status.Contains("failed to load")) loadFailed.TrySetResult();
        };
        return (kokoroLocalSpeaker, fallbackSpeaker, statuses, loadFailed);
    }

    [Fact]
    public async Task ModelThatFailsToLoad_IsReported_AndSpeechUsesTheWindowsVoice()
    {
        var (kokoroLocalSpeaker, fallbackSpeaker, statuses, loadFailed) = CreateSpeakerWhoseModelDownloadFails();

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await loadFailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task speech = kokoroLocalSpeaker.SpeakAsync("Hello there.", CancellationToken.None);

        Assert.Contains("Voice model failed to load: offline Trying again in 30 s.", statuses);
        Assert.Equal(["Hello there."], fallbackSpeaker.SpokenTexts);
        Assert.True(kokoroLocalSpeaker.IsSpeaking);

        kokoroLocalSpeaker.StopSpeaking();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task FailedLoad_IsRetriedAutomatically_UntilTheModelLoads()
    {
        int downloadAttemptCount = 0;
        FakeKokoroModel fakeKokoroModel = new();
        List<int> retryDelayRequests = [];
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Interlocked.Increment(ref downloadAttemptCount) < 3
                ? Task.FromException<string>(new InvalidOperationException("offline"))
                : Task.FromResult("fake-model.onnx"),
            fakeKokoroModel.Load, () => new FakeWavePlayer(), new RecordingFallbackSpeaker(),
            failedAttemptCount => { lock (retryDelayRequests) retryDelayRequests.Add(failedAttemptCount); return TimeSpan.FromMilliseconds(20); });
        TaskCompletionSource modelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { if (status == "Voice model ready.") modelReady.TrySetResult(); };

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await modelReady.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(3, downloadAttemptCount);
        Assert.Equal([1, 2], retryDelayRequests);
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task ModelThatLoadsButFailsToWarmUp_IsReleased_AndRetried()
    {
        FakeKokoroModel fakeKokoroModel = new() { FailsOnCall = callNumber => callNumber == 1 }; // First warm-up fails.
        List<string> statuses = [];
        TaskCompletionSource modelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromResult("fake-model.onnx"), fakeKokoroModel.Load,
            () => new FakeWavePlayer(), new RecordingFallbackSpeaker(), _ => TimeSpan.FromMilliseconds(20));
        kokoroLocalSpeaker.StatusChanged += status =>
        {
            lock (statuses) statuses.Add(status);
            if (status == "Voice model ready.") modelReady.TrySetResult();
        };

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await modelReady.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, fakeKokoroModel.ReleaseCount);
        lock (statuses) Assert.Contains("Voice model failed to load: ONNX run 1 failed Trying again in 1 s.", statuses);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 120)]
    [InlineData(3, 600)]
    [InlineData(50, 600)]
    public void DefaultRetryDelay_BacksOffToTenMinutes(int failedAttemptCount, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), KokoroLocalSpeaker.GetDefaultRetryDelay(failedAttemptCount));
    }

    [Fact]
    public async Task FailedLoad_IsRetriedAtOnceByTheNextPrepare()
    {
        int downloadAttemptCount = 0;
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) =>
        {
            Interlocked.Increment(ref downloadAttemptCount);
            return Task.FromException<string>(new InvalidOperationException("offline"));
        }, FakeKokoroModel.NeverLoaded, () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        SemaphoreSlim loadFailures = new(0);
        kokoroLocalSpeaker.StatusChanged += status => { if (status.Contains("failed to load")) loadFailures.Release(); };

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        Assert.True(await loadFailures.WaitAsync(TimeSpan.FromSeconds(10)));
        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        Assert.True(await loadFailures.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(2, downloadAttemptCount);
    }

    [Fact]
    public void ModelStillDownloading_IsNotRequestedTwice_AndReportsProgress()
    {
        int downloadAttemptCount = 0;
        TaskCompletionSource<string> neverFinishingDownload = new();
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, reportDownloadPercent, _) =>
        {
            Interlocked.Increment(ref downloadAttemptCount);
            reportDownloadPercent(42);
            return neverFinishingDownload.Task;
        }, FakeKokoroModel.NeverLoaded, () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        List<string> statuses = [];
        kokoroLocalSpeaker.StatusChanged += statuses.Add;

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = "am_michael" });

        Assert.Equal(1, downloadAttemptCount);
        Assert.Contains("Downloading voice model: 42%", statuses);
        kokoroLocalSpeaker.Dispose();
    }

    [Fact]
    public void UnknownVoice_IsReportedWithTheDefaultToTry()
    {
        var (kokoroLocalSpeaker, _, statuses, _) = CreateSpeakerWhoseModelDownloadFails();

        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = "zz_nobody" });

        lock (statuses) Assert.Contains(statuses, status => status.StartsWith("Kokoro voice \"zz_nobody\" not found (try \"af_heart\")"));
    }

    [Theory]
    [InlineData("af_heart")]
    [InlineData("BM_George")]
    public void BundledVoice_IsFound(string kokoroVoiceName)
    {
        var (kokoroLocalSpeaker, _, statuses, _) = CreateSpeakerWhoseModelDownloadFails();

        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = kokoroVoiceName });

        lock (statuses) Assert.DoesNotContain(statuses, status => status.Contains("not found"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankText_SaysNothing(string blankText)
    {
        var (kokoroLocalSpeaker, fallbackSpeaker, _, _) = CreateSpeakerWhoseModelDownloadFails();

        await kokoroLocalSpeaker.SpeakAsync(blankText, CancellationToken.None);

        Assert.Empty(fallbackSpeaker.SpokenTexts);
    }

    [Fact]
    public void Dispose_DisposesTheFallbackVoice()
    {
        var (kokoroLocalSpeaker, fallbackSpeaker, _, _) = CreateSpeakerWhoseModelDownloadFails();

        kokoroLocalSpeaker.Dispose();

        Assert.True(fallbackSpeaker.IsDisposed);
    }

    [Fact]
    public async Task MissingModel_IsDownloadedFromKokoroSharpBinaries_IntoTheModelsFolder()
    {
        byte[] modelBytes = Enumerable.Range(0, 100_000).Select(byteIndex => (byte)byteIndex).ToArray();
        List<Uri> requestedUris = [];
        HttpClient fakeModelServer = new(new FakeHttpMessageHandler(request =>
        {
            requestedUris.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(modelBytes) };
        }));
        List<int> reportedPercents = [];

        string modelSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(modelBytes)).ToLowerInvariant();
        string modelFilePath = await KokoroLocalSpeaker.EnsureModelDownloadedAsync(reportedPercents.Add, fakeModelServer,
            scratchModelsFolderPath, CancellationToken.None, modelSha256);
        string cachedModelFilePath = await KokoroLocalSpeaker.EnsureModelDownloadedAsync(reportedPercents.Add, fakeModelServer,
            scratchModelsFolderPath, CancellationToken.None, modelSha256); // Checked again on this load, not downloaded.

        Assert.Equal(Path.Combine(scratchModelsFolderPath, "kokoro-v1.0.onnx"), modelFilePath);
        Assert.Equal(modelFilePath, cachedModelFilePath);
        Assert.Equal(modelBytes, File.ReadAllBytes(modelFilePath));
        Assert.Equal("https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro.onnx", Assert.Single(requestedUris).ToString());
        Assert.Equal(100, reportedPercents[^1]);
    }

    /// <summary>Stands in for the ONNX model: a short tone per chunk, optionally slow, optionally failing on chosen calls.</summary>
    private sealed class FakeKokoroModel
    {
        public static readonly Func<string, bool, KokoroInference> NeverLoaded = (_, _) => throw new InvalidOperationException("no model in this test");

        private int synthesizeCallCount;
        public System.Collections.Concurrent.ConcurrentQueue<float> Speeds { get; } = new();
        public Func<int, bool> FailsOnCall { get; init; } = _ => false;
        public TimeSpan TimePerChunk { get; init; } = TimeSpan.Zero;
        /// <summary>Once assigned (after the speaker is ready), each synthesis waits for it, so a test decides when synthesis ends.</summary>
        public ManualResetEventSlim? HoldSynthesisUntilSet { get; set; }
        public int SynthesizeCallCount => Volatile.Read(ref synthesizeCallCount);
        private int releaseCount;
        public int ReleaseCount => Volatile.Read(ref releaseCount);
        public bool IsReleased => ReleaseCount > 0;

        public bool? LoadedWithSpinning { get; private set; }
        private int loadCount;
        public int LoadCount => Volatile.Read(ref loadCount);

        /// <summary>Runs as each load starts (on the load's thread), so a test can hold the load there.</summary>
        public Action? OnLoad { get; init; }

        /// <summary>Runs as each synthesis starts, with its call number, so a test can hold one run.</summary>
        public Action<int>? OnCall { get; init; }

        public KokoroInference Load(string modelFilePath, bool spinning)
        {
            Interlocked.Increment(ref loadCount);
            OnLoad?.Invoke();
            LoadedWithSpinning = spinning;
            return new(Synthesize, () => Interlocked.Increment(ref releaseCount));
        }

        private float[] Synthesize(int[] tokens, float[,,] voiceStyle, float speed)
        {
            int callNumber = Interlocked.Increment(ref synthesizeCallCount); // Call 1 is the warm-up at load.
            OnCall?.Invoke(callNumber);
            Speeds.Enqueue(speed);
            Thread.Sleep(TimePerChunk);
            HoldSynthesisUntilSet?.Wait(TimeSpan.FromSeconds(30));
            if (FailsOnCall(callNumber)) throw new InvalidOperationException($"ONNX run {callNumber} failed");
            return VoiceTestAudio.Tone(0.05, 0.5f);
        }
    }

    /// <summary>Stands in for the sound card: on Play it drains the queued audio as fast as it can until stopped.</summary>
    internal sealed class FakeWavePlayer : IWavePlayer
    {
        private IWaveProvider? waveProvider;
        private volatile bool isStopped;
        public bool HasPlayed { get; private set; }
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; } = 1;
        public WaveFormat OutputWaveFormat => waveProvider!.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) => this.waveProvider = waveProvider;

        public void Play()
        {
            HasPlayed = true;
            isStopped = false; // The speaker keeps one output open and plays it again for the next reply.
            PlaybackState = PlaybackState.Playing;
            byte[] readBuffer = new byte[4800];
            Task.Run(() => { while (!isStopped) { waveProvider!.Read(readBuffer, 0, readBuffer.Length); Thread.Sleep(1); } });
        }

        public void Stop()
        {
            isStopped = true;
            PlaybackState = PlaybackState.Stopped;
        }

        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Dispose() => Stop();
    }

    private const string ThreeSentenceReply = "That's the Save button. It's in the top left corner. Click it, and your changes are kept.";

    [Fact]
    public async Task SpeakLines_StartsOnTheFirstLine_AndSpeaksLinesThatArriveLater()
    {
        FakeKokoroModel fakeKokoroModel = new();
        (KokoroLocalSpeaker kokoroLocalSpeaker, RecordingFallbackSpeaker fallbackSpeaker) = await CreateReadySpeakerAsync(fakeKokoroModel);
        System.Threading.Channels.Channel<SpokenLine> spokenLines = System.Threading.Channels.Channel.CreateUnbounded<SpokenLine>();
        TaskCompletionSource firstLineStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondLineStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        spokenLines.Writer.TryWrite(new SpokenLine("That's the Save button.", firstLineStarted.SetResult));
        Task speech = kokoroLocalSpeaker.SpeakLinesAsync(spokenLines.Reader, CancellationToken.None);
        await firstLineStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); // Speaking before the rest of the reply exists.
        spokenLines.Writer.TryWrite(new SpokenLine("Click it to keep your changes.", secondLineStarted.SetResult));
        spokenLines.Writer.TryComplete();
        await speech.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(secondLineStarted.Task.IsCompleted);
        Assert.Empty(fallbackSpeaker.SpokenTexts);
        Assert.True(fakeKokoroModel.SynthesizeCallCount >= 3, "warm-up plus at least one chunk per line");
    }

    [Fact]
    public async Task SpeakLines_StopsWhenCancelled_WhileWaitingForTheNextLine()
    {
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(new FakeKokoroModel());
        System.Threading.Channels.Channel<SpokenLine> spokenLines = System.Threading.Channels.Channel.CreateUnbounded<SpokenLine>();
        using CancellationTokenSource speechCancellation = new();
        TaskCompletionSource firstLineStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool laterLineStarted = false;

        spokenLines.Writer.TryWrite(new SpokenLine("One moment.", firstLineStarted.SetResult));
        Task speech = kokoroLocalSpeaker.SpeakLinesAsync(spokenLines.Reader, speechCancellation.Token);
        await firstLineStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        speechCancellation.Cancel();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        spokenLines.Writer.TryWrite(new SpokenLine("Too late.", () => laterLineStarted = true));

        Assert.False(laterLineStarted);
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task APrerenderedLine_PlaysWithoutSynthesis_AndTheNextLineStillStartsWithAShortChunk()
    {
        FakeKokoroModel fakeKokoroModel = new();
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel, prerenderedLines: ["mm, let me look."],
            voiceSettings: new VoiceSettings { KokoroFirstChunk = KokoroFirstChunk.Words }); // A first-chunk rule that splits this line.
        int callsAfterLoad = fakeKokoroModel.SynthesizeCallCount; // Warm-up plus the pre-rendered line.
        System.Threading.Channels.Channel<SpokenLine> spokenLines = System.Threading.Channels.Channel.CreateUnbounded<SpokenLine>();
        TaskCompletionSource answerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        spokenLines.Writer.TryWrite(new SpokenLine("mm, let me look."));
        spokenLines.Writer.TryWrite(new SpokenLine("the Windows start button is at the bottom, in the taskbar.", answerStarted.SetResult));
        spokenLines.Writer.TryComplete();
        await kokoroLocalSpeaker.SpeakLinesAsync(spokenLines.Reader, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, callsAfterLoad);
        Assert.True(answerStarted.Task.IsCompleted);
        // The answer line is 55 tokens: the quick first-chunk cap (30) splits it in two even though the filler played first.
        Assert.Equal(callsAfterLoad + 2, fakeKokoroModel.SynthesizeCallCount);
    }

    [Fact]
    public async Task TheFirstSoundAndAfterFillerLines_SayWhatTheSpeedDependedOn_AndTheNoFillerLineItsAudioLength()
    {
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(new FakeKokoroModel(), prerenderedLines: ["mm, let me look."],
            voiceSettings: new VoiceSettings { KokoroFirstChunk = KokoroFirstChunk.Phrase });
        StringWriter capturedConsole = new();
        TextWriter originalConsoleOut = Console.Out;
        Console.SetOut(TextWriter.Synchronized(capturedConsole));
        try
        {
            System.Threading.Channels.Channel<SpokenLine> spokenLines = System.Threading.Channels.Channel.CreateUnbounded<SpokenLine>();
            spokenLines.Writer.TryWrite(new SpokenLine("mm, let me look."));
            spokenLines.Writer.TryWrite(new SpokenLine("That's the Save button."));
            spokenLines.Writer.TryComplete();
            await kokoroLocalSpeaker.SpeakLinesAsync(spokenLines.Reader, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await kokoroLocalSpeaker.SpeakAsync("That's the Save button.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Console.SetOut(originalConsoleOut);
        }

        string[] kokoroTimingLines = capturedConsole.ToString().Split(Environment.NewLine)
            .Where(line => line.StartsWith("Kokoro first sound after") || line.StartsWith("Kokoro answer after the waiting phrase")).ToArray();
        Assert.Equal(3, kokoroTimingLines.Length);
        Assert.Contains("pre-rendered", kokoroTimingLines[0]);
        Assert.StartsWith("Kokoro answer after the waiting phrase", kokoroTimingLines[1]);
        Assert.Matches(@"synth \d+ for \d+ tokens, \d+\.\d s of audio, output wait", kokoroTimingLines[2]); // The no-filler turn.
        foreach (string kokoroTimingLine in kokoroTimingLines)
        {
            Assert.Matches(@" spin=off voice=af_heart firstChunk=phrase availMB=\d+ cpu=\d+%$", kokoroTimingLine);
            foreach (string field in new[] { "spin=", "voice=", "firstChunk=", "availMB=", "cpu=" })
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(kokoroTimingLine, field));
        }
    }

    [Theory]
    [InlineData(false, "off")]
    [InlineData(true, "on")]
    public async Task SpinWaiting_IsLoadedAsConfigured_AndEachTurnSaysWhichItWas(bool spinning, string logged)
    {
        FakeKokoroModel fakeKokoroModel = new();
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel, voiceSettings: new VoiceSettings { KokoroSpinning = spinning });
        StringWriter capturedConsole = new();
        TextWriter originalConsoleOut = Console.Out;
        Console.SetOut(TextWriter.Synchronized(capturedConsole));
        try
        {
            await kokoroLocalSpeaker.SpeakAsync("That's the Save button.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Console.SetOut(originalConsoleOut);
        }

        Assert.Equal(spinning, fakeKokoroModel.LoadedWithSpinning);
        Assert.Contains($" spin={logged} ", Assert.Single(capturedConsole.ToString().Split(Environment.NewLine), line => line.StartsWith("Kokoro first sound after")));
    }

    [Fact]
    public void SpinWaiting_IsOffByDefault() => Assert.False(new VoiceSettings().KokoroSpinning);

    [Theory]
    [InlineData(0.9, 0.9f)]
    [InlineData(2.0, 1.2f)] // Kept to 0.8–1.2.
    public async Task TheConfiguredRate_IsUsedForTheWaitingPhrasesAndTheAnswerAlike(double configuredSpeed, float expectedSpeed)
    {
        FakeKokoroModel fakeKokoroModel = new();
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel, prerenderedLines: ["One moment."],
            voiceSettings: new VoiceSettings { KokoroSpeed = configuredSpeed });

        await kokoroLocalSpeaker.SpeakAsync("That's the Save button.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(fakeKokoroModel.Speeds, speed => Assert.Equal(expectedSpeed, speed));
        Assert.True(fakeKokoroModel.Speeds.Count >= 3, "warm-up, the pre-rendered phrase and the answer");
    }

    [Fact]
    public async Task CancellingDuringAWaitingPhrase_DropsTheQueuedAnswer()
    {
        // The answer's synthesis is held until after the cancel: timing alone flaked on a slow CI runner (5 Dec 2026).
        using ManualResetEventSlim answerSynthesis = new();
        FakeKokoroModel fakeKokoroModel = new();
        (KokoroLocalSpeaker kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel, prerenderedLines: ["One moment."]);
        fakeKokoroModel.HoldSynthesisUntilSet = answerSynthesis; // After the warm-up and the pre-rendered phrase.
        System.Threading.Channels.Channel<SpokenLine> spokenLines = System.Threading.Channels.Channel.CreateUnbounded<SpokenLine>();
        using CancellationTokenSource speechCancellation = new();
        bool answerStarted = false;

        spokenLines.Writer.TryWrite(new SpokenLine("One moment."));
        spokenLines.Writer.TryWrite(new SpokenLine("That's the Save button.", () => answerStarted = true));
        Task speech = kokoroLocalSpeaker.SpeakLinesAsync(spokenLines.Reader, speechCancellation.Token);
        await Task.Delay(50); // The phrase is playing; the answer is still being synthesized.
        speechCancellation.Cancel();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        answerSynthesis.Set(); // The answer's synthesis finishes only now, after the cancel.
        await Task.Delay(400);

        Assert.False(answerStarted);
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task TheModelIsChosenByTheVoice_AndAVoiceOfTheOtherModelNeedsARestart()
    {
        List<string> requestedForVoices = [];
        List<string> statuses = [];
        FakeKokoroModel fakeKokoroModel = new();
        KokoroLocalSpeaker kokoroLocalSpeaker = new((voiceName, _, _) =>
        {
            lock (requestedForVoices) requestedForVoices.Add(voiceName);
            return Task.FromResult("fake-model.onnx");
        }, fakeKokoroModel.Load, () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { lock (statuses) statuses.Add(status); if (status == "Voice model ready.") ready.TrySetResult(); };

        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = "af_heart" });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = "af_sol" }); // A v1.1 voice while v1.0 is loaded.

        Assert.Equal(["af_heart"], requestedForVoices);
        lock (statuses) Assert.Contains(statuses, status => status.StartsWith("Restart Pointling to use the Kokoro voice \"af_sol\""));
        Assert.True(KokoroV11Zh.IsV11Voice("AF_SOL") && !KokoroV11Zh.IsV11Voice("af_heart"));
    }

    /// <summary>A speaker whose (fake) model has loaded and warmed up; <paramref name="createdPlayers"/> collects its sound outputs.</summary>
    private static async Task<(KokoroLocalSpeaker Speaker, RecordingFallbackSpeaker Fallback)> CreateReadySpeakerAsync(
        FakeKokoroModel fakeKokoroModel, List<FakeWavePlayer>? createdPlayers = null, IReadOnlyList<string>? prerenderedLines = null,
        VoiceSettings? voiceSettings = null)
    {
        RecordingFallbackSpeaker fallbackSpeaker = new();
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromResult("fake-model.onnx"), fakeKokoroModel.Load, () =>
        {
            FakeWavePlayer fakeWavePlayer = new();
            lock (createdPlayers ?? []) createdPlayers?.Add(fakeWavePlayer);
            return fakeWavePlayer;
        }, fallbackSpeaker) { PrerenderedLines = prerenderedLines ?? [] };
        TaskCompletionSource modelReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { if (status == "Voice model ready.") modelReady.TrySetResult(); };
        kokoroLocalSpeaker.Prepare(voiceSettings ?? new VoiceSettings());
        await modelReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (kokoroLocalSpeaker, fallbackSpeaker);
    }

    [Fact]
    public async Task ReadyModel_SpeaksEveryChunk_AndFinishesWhenTheAudioIsPlayed()
    {
        FakeKokoroModel fakeKokoroModel = new();
        var (kokoroLocalSpeaker, fallbackSpeaker) = await CreateReadySpeakerAsync(fakeKokoroModel);

        Task speech = kokoroLocalSpeaker.SpeakAsync(ThreeSentenceReply, CancellationToken.None);
        Assert.True(kokoroLocalSpeaker.IsSpeaking);
        await speech.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(kokoroLocalSpeaker.IsSpeaking);
        Assert.True(fakeKokoroModel.SynthesizeCallCount >= 3, $"warm-up + at least two chunks, got {fakeKokoroModel.SynthesizeCallCount}");
        Assert.Empty(fallbackSpeaker.SpokenTexts);
    }

    [Fact]
    public async Task ModelErrorBeforeAnySound_DoesNotEscape_AndTheWindowsVoiceSaysTheReply()
    {
        FakeKokoroModel fakeKokoroModel = new() { FailsOnCall = callNumber => callNumber > 1 };
        var (kokoroLocalSpeaker, fallbackSpeaker) = await CreateReadySpeakerAsync(fakeKokoroModel);

        Task speech = kokoroLocalSpeaker.SpeakAsync(ThreeSentenceReply, CancellationToken.None);
        while (fallbackSpeaker.SpokenTexts.Count == 0 && !speech.IsCompleted) await Task.Delay(10);

        Assert.Equal([ThreeSentenceReply], fallbackSpeaker.SpokenTexts);
        Assert.True(kokoroLocalSpeaker.IsSpeaking);
        kokoroLocalSpeaker.StopSpeaking();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task ModelErrorMidReply_DoesNotEscape_AndTheSpeechFinishes_WithoutRepeatingInAnotherVoice()
    {
        FakeKokoroModel fakeKokoroModel = new() { FailsOnCall = callNumber => callNumber == 3 }; // Warm-up, chunk 1, then chunk 2 fails.
        var (kokoroLocalSpeaker, fallbackSpeaker) = await CreateReadySpeakerAsync(fakeKokoroModel);

        await kokoroLocalSpeaker.SpeakAsync(ThreeSentenceReply, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(kokoroLocalSpeaker.IsSpeaking);
        Assert.Empty(fallbackSpeaker.SpokenTexts);
        Assert.Equal(3, fakeKokoroModel.SynthesizeCallCount);
    }

    [Fact]
    public async Task StopMidReply_FinishesPromptly_AndSynthesizesNoFurtherChunks()
    {
        // Each chunk takes a second, so the stop lands while the second chunk's (uninterruptible) run is in progress.
        FakeKokoroModel fakeKokoroModel = new() { TimePerChunk = TimeSpan.FromSeconds(1) };
        List<FakeWavePlayer> createdPlayers = [];
        var (kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel, createdPlayers);

        Task speech = kokoroLocalSpeaker.SpeakAsync(ThreeSentenceReply + " " + ThreeSentenceReply, CancellationToken.None);
        while (!createdPlayers.Any(fakeWavePlayer => fakeWavePlayer.HasPlayed)) await Task.Delay(5);
        kokoroLocalSpeaker.StopSpeaking();
        await speech.WaitAsync(TimeSpan.FromMilliseconds(300));
        await Task.Delay(1500); // Let the run that was in progress finish in the background.
        int synthesizeCallsAtStop = fakeKokoroModel.SynthesizeCallCount;
        await Task.Delay(1500);

        Assert.False(kokoroLocalSpeaker.IsSpeaking);
        Assert.Equal(synthesizeCallsAtStop, fakeKokoroModel.SynthesizeCallCount);
        Assert.Equal(PlaybackState.Stopped, Assert.Single(createdPlayers).PlaybackState);
    }

    [Fact]
    public async Task NewReply_StopsTheOneStillSpeaking()
    {
        FakeKokoroModel fakeKokoroModel = new() { TimePerChunk = TimeSpan.FromMilliseconds(200) };
        var (kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel);

        Task firstSpeech = kokoroLocalSpeaker.SpeakAsync(ThreeSentenceReply + " " + ThreeSentenceReply, CancellationToken.None);
        Task secondSpeech = kokoroLocalSpeaker.SpeakAsync("Never mind.", CancellationToken.None);

        await firstSpeech.WaitAsync(TimeSpan.FromSeconds(2));
        await secondSpeech.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(kokoroLocalSpeaker.IsSpeaking);
    }

    [Fact]
    public async Task ModelFileThatFailsToOpen_IsReported_NotThrown()
    {
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromResult("corrupt.onnx"), FakeKokoroModel.NeverLoaded,
            () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        TaskCompletionSource loadFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { if (status.StartsWith("Voice model failed to load")) loadFailed.TrySetResult(); };

        kokoroLocalSpeaker.Prepare(new VoiceSettings());

        await loadFailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Dispose_ReleasesTheLoadedModel()
    {
        FakeKokoroModel fakeKokoroModel = new();
        var (kokoroLocalSpeaker, _) = await CreateReadySpeakerAsync(fakeKokoroModel);

        kokoroLocalSpeaker.Dispose();

        Assert.True(fakeKokoroModel.IsReleased);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int wait = 0; !condition() && wait < 1000; wait++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task AsWoofsBackup_TheModelIsDownloadedNotLoaded_AndALoadMeanwhileWaitsForTheSameDownload()
    {
        List<string> downloadedVoices = [];
        TaskCompletionSource<string> download = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeKokoroModel fakeKokoroModel = new();
        KokoroLocalSpeaker kokoroLocalSpeaker = new((voiceName, _, _) =>
        {
            lock (downloadedVoices) downloadedVoices.Add(voiceName);
            return download.Task;
        }, fakeKokoroModel.Load, () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { if (status == "Voice model ready.") ready.TrySetResult(); };

        kokoroLocalSpeaker.PrepareAsBackup(new VoiceSettings());
        kokoroLocalSpeaker.PrepareAsBackup(new VoiceSettings { KokoroVoice = "am_michael" }); // Another voice: its own download.
        kokoroLocalSpeaker.Prepare(new VoiceSettings { KokoroVoice = "am_michael" }); // Woof failed: the load waits for that download.
        Assert.Equal(["af_heart", "am_michael"], downloadedVoices);
        Assert.Equal(0, fakeKokoroModel.LoadCount);

        download.SetResult("fake-model.onnx");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        kokoroLocalSpeaker.PrepareAsBackup(new VoiceSettings { KokoroVoice = "am_michael" }); // Loaded: kept until Woof speaks.
        Assert.Equal(1, fakeKokoroModel.LoadCount);
        Assert.Equal(2, downloadedVoices.Count);
    }

    [Fact]
    public void AFailedBackupDownload_IsOnlyLogged()
    {
        var (kokoroLocalSpeaker, fallbackSpeaker, statuses, _) = CreateSpeakerWhoseModelDownloadFails();
        kokoroLocalSpeaker.PrepareAsBackup(new VoiceSettings());
        lock (statuses) Assert.Empty(statuses);
        Assert.Empty(fallbackSpeaker.SpokenTexts);
    }

    [Fact]
    public async Task Release_FreesTheModel_TheWindowsVoiceSpeaksMeanwhile_AndTheNextPrepareLoadsItAgain()
    {
        var (unprepared, _, _, _) = CreateSpeakerWhoseModelDownloadFails();
        unprepared.Release(); // Nothing loaded or loading: nothing to do.

        FakeKokoroModel fakeKokoroModel = new();
        var (kokoroLocalSpeaker, fallbackSpeaker) = await CreateReadySpeakerAsync(fakeKokoroModel, prerenderedLines: ["One moment."]);
        TaskCompletionSource readyAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kokoroLocalSpeaker.StatusChanged += status => { if (status == "Voice model ready.") readyAgain.TrySetResult(); };

        kokoroLocalSpeaker.Release();
        await WaitUntilAsync(() => fakeKokoroModel.ReleaseCount == 1);
        Task speech = kokoroLocalSpeaker.SpeakAsync("Hello.", CancellationToken.None);
        await WaitUntilAsync(() => fallbackSpeaker.SpokenTexts.Count == 1);
        Assert.Equal(["Hello."], fallbackSpeaker.SpokenTexts);
        kokoroLocalSpeaker.StopSpeaking();
        await speech.WaitAsync(TimeSpan.FromSeconds(5));
        kokoroLocalSpeaker.Release(); // Already freed: freed once only.

        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await readyAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((2, 1), (fakeKokoroModel.LoadCount, fakeKokoroModel.ReleaseCount));
    }

    [Fact]
    public async Task ReleaseWhileDownloadingOrLoading_StopsTheLoad_AndFreesAModelThatLoadedAnyway()
    {
        TaskCompletionSource<string> neverDownloaded = new();
        KokoroLocalSpeaker waitingForDownload = new((_, _, _) => neverDownloaded.Task, FakeKokoroModel.NeverLoaded,
            () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        waitingForDownload.Prepare(new VoiceSettings());
        waitingForDownload.Release(); // Still downloading: the load stops waiting for it.

        using ManualResetEventSlim loadHeld = new();
        TaskCompletionSource loadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeKokoroModel fakeKokoroModel = new() { OnLoad = () => { loadStarted.TrySetResult(); loadHeld.Wait(TimeSpan.FromSeconds(30)); } };
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromResult("fake-model.onnx"), fakeKokoroModel.Load,
            () => new FakeWavePlayer(), new RecordingFallbackSpeaker());
        List<string> loadStatuses = [];
        kokoroLocalSpeaker.StatusChanged += status => { lock (loadStatuses) loadStatuses.Add(status); };
        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        kokoroLocalSpeaker.Release();
        loadHeld.Set(); // The model opens after all: it is freed, not kept.

        await WaitUntilAsync(() => fakeKokoroModel.ReleaseCount == 1);
        Assert.Equal(0, fakeKokoroModel.SynthesizeCallCount); // Not even warmed up.
        lock (loadStatuses) Assert.DoesNotContain("Voice model ready.", loadStatuses);
    }

    [Fact]
    public async Task ReleaseWhileTheFillersArePrerendered_FreesTheModelOnce_WhenItsRunEnds()
    {
        using ManualResetEventSlim prerenderHeld = new();
        TaskCompletionSource prerenderStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeKokoroModel fakeKokoroModel = new()
        {
            OnCall = callNumber => { if (callNumber == 2) { prerenderStarted.TrySetResult(); prerenderHeld.Wait(TimeSpan.FromSeconds(30)); } }
        };
        KokoroLocalSpeaker kokoroLocalSpeaker = new((_, _, _) => Task.FromResult("fake-model.onnx"), fakeKokoroModel.Load,
            () => new FakeWavePlayer(), new RecordingFallbackSpeaker()) { PrerenderedLines = ["One moment."] };
        kokoroLocalSpeaker.Prepare(new VoiceSettings());
        await prerenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        kokoroLocalSpeaker.Release();
        Assert.Equal(0, fakeKokoroModel.ReleaseCount); // Not while its run is going.
        prerenderHeld.Set();
        await WaitUntilAsync(() => fakeKokoroModel.ReleaseCount == 1);
        await Task.Delay(100);
        Assert.Equal(1, fakeKokoroModel.ReleaseCount);
    }

    [Fact]
    public async Task LoadedAsWoofsStandIn_KokoroDoesntPrerenderTheFillers()
    {
        FakeKokoroModel fakeKokoroModel = new();
        await CreateReadySpeakerAsync(fakeKokoroModel, prerenderedLines: ["One moment."],
            voiceSettings: new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
        Assert.Equal(1, fakeKokoroModel.SynthesizeCallCount); // The warm-up only.
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    public void Dispose()
    {
        string scratchRootPath = Path.GetDirectoryName(scratchModelsFolderPath)!;
        if (Directory.Exists(scratchRootPath)) Directory.Delete(scratchRootPath, recursive: true);
    }
}
