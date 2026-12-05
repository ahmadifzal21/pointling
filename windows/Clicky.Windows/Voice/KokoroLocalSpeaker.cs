using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Logging;
using KokoroSharp;
using Microsoft.ML.OnnxRuntime;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.Wave;

namespace Clicky.Windows.Voice;

/// <summary>One line of a reply to speak. <paramref name="OnStarted"/> runs (on the caller's thread) when its audio starts.</summary>
internal sealed record SpokenLine(string Text, Action? OnStarted = null);

/// <summary>Speaks Clicky's replies aloud. Port target of the Mac's ElevenLabsTTSClient.</summary>
internal interface ITextToSpeechSpeaker : IDisposable
{
    /// <summary>Short human-readable state ("Downloading voice model: 42%"), shown in the panel.</summary>
    event Action<string>? StatusChanged;

    /// <summary>Raised when a <see cref="SpeakAsync"/> call's first audio starts playing (used for turn timing).</summary>
    event Action? SoundStarted;

    /// <summary>True from the start of <see cref="SpeakAsync"/> until the speech ends or is stopped.</summary>
    bool IsSpeaking { get; }

    /// <summary>Loads (downloading first if needed) whatever the voice settings ask for. Safe to call repeatedly.</summary>
    void Prepare(VoiceSettings voiceSettings);

    /// <summary>Stops anything already speaking, then speaks <paramref name="text"/>. Finishes when the speech ends or is stopped.</summary>
    Task SpeakAsync(string text, CancellationToken cancellationToken);

    /// <summary>
    /// Stops anything already speaking, then speaks each line as it arrives (a reply still being written), back to back.
    /// Finishes when the reader is complete and everything has been said, or when the speech is stopped. Never throws.
    /// </summary>
    Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken);

    void StopSpeaking();
}

internal static class SpokenLines
{
    /// <summary>A reader holding just <paramref name="text"/>, for speaking a whole reply in one go.</summary>
    public static ChannelReader<SpokenLine> Single(string text)
    {
        Channel<SpokenLine> spokenLines = Channel.CreateUnbounded<SpokenLine>();
        spokenLines.Writer.TryWrite(new SpokenLine(text));
        spokenLines.Writer.TryComplete();
        return spokenLines.Reader;
    }

    /// <summary><paramref name="firstLine"/> (if any) followed by whatever <paramref name="laterLines"/> still brings.</summary>
    public static ChannelReader<SpokenLine> Prepend(SpokenLine? firstLine, ChannelReader<SpokenLine> laterLines, CancellationToken cancellationToken)
    {
        Channel<SpokenLine> spokenLines = Channel.CreateUnbounded<SpokenLine>();
        if (firstLine is not null) spokenLines.Writer.TryWrite(firstLine);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (SpokenLine laterLine in laterLines.ReadAllAsync(cancellationToken)) spokenLines.Writer.TryWrite(laterLine);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                spokenLines.Writer.TryComplete();
            }
        }, CancellationToken.None);
        return spokenLines.Reader;
    }
}

/// <summary>The loaded model, reduced to what the speaker needs, so tests can stand in a fake that fails or is slow.</summary>
/// <param name="Synthesize">Tokens + voice style + speed -> 24 kHz mono samples. Can't be interrupted once started (one ONNX run).</param>
internal sealed record KokoroInference(Func<int[], float[,,], float, float[]> Synthesize, Action Release)
{
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Opens the real 320 MB Kokoro ONNX model; tests stand in a fake KokoroInference.")]
    public static KokoroInference Load(string modelFilePath, bool spinning)
    {
        KokoroModel kokoroModel = new(modelFilePath, CreateSessionOptions(spinning));
        return new KokoroInference((tokens, voiceStyle, speed) => kokoroModel.Infer(tokens, voiceStyle, speed), kokoroModel.Dispose);
    }

    /// <summary>
    /// Both Kokoro models' session options. ORT's default thread count (one per physical core, pinned) instead of KokoroSharp's 8
    /// unpinned: 25 % faster first chunks (KokoroInferenceBench, 12 Nov). Spin-waiting off unless asked for: on a busy PC the
    /// spinning threads stall each other (#48: 1,168–1,222 against 2,890–3,618 ms per chunk with 6 busy cores).
    /// </summary>
    internal static SessionOptions CreateSessionOptions(bool spinning)
    {
        SessionOptions options = new() { InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", spinning ? "1" : "0");
        return options;
    }
}

/// <summary>
/// Kokoro-82M in-process (ONNX Runtime, CPU; DirectML fails on the Arc GPU, see the E7 ticket log). The ~320 MB model is
/// downloaded on first use and loaded once; voices are the .npy files in the voices folder beside Clicky.exe. Until the model
/// is ready, or if Kokoro fails before making a sound, replies are spoken with Windows' built-in voice instead.
/// <para>
/// Uses KokoroSharp's model, tokenizer and segmenter but not its KokoroTTS/SpeakFast player: that one runs inference on its own
/// thread with no exception handling (an ONNX error there would end Clicky) and reports the end of speech only through
/// callbacks (a failure mid-reply would leave the speech "running" forever). Here inference runs in our own task, every error is
/// caught, and <see cref="SpeakAsync"/> finishes when that task does. <see cref="SpeakAsync"/> and <see cref="StopSpeaking"/>
/// are called from the UI thread.
/// </para>
/// </summary>
internal sealed partial class KokoroLocalSpeaker : IKokoroBackup
{
    /// <summary>
    /// Text fixes before Kokoro's G2P reads a line: an English voice gets numbers, money, dates, codes and symbols as words
    /// (<see cref="SpokenText"/>); other languages read their own way.
    /// </summary>
    internal static string PrepareForSpeech(string text, string voiceName = DefaultVoiceName) =>
        voiceName is ['a' or 'b', _, '_', ..] ? SpokenText.Spell(text) : text;

    public const string DefaultVoiceName = "af_heart";

    /// <summary>
    /// The first chunk is synthesized before anything plays, so it's kept short: 30 tokens gave first sound in ~0.8 s on the
    /// dev PC's CPU against ~2 s with KokoroSharp's 200, for about a second more in total.
    /// </summary>
    private static readonly DefaultSegmentationConfig QuickFirstSoundSegmentation = new() { MaxFirstSegmentLength = 30 };

    /// <summary>
    /// Silence after a chunk ending in punctuation: "relaxed" pacing, picked by ear on 12 Nov over KokoroSharp's 0.1 s / 0.5 s
    /// (kokoro-pacing-*.wav). A comma gets a short breath; a sentence end (. ! ? ; : and the rest) a longer one.
    /// </summary>
    private static TimeSpan PauseAfterPunctuation(char punctuation) => TimeSpan.FromSeconds(punctuation == ',' ? 0.25 : 0.65);

    /// <summary>
    /// Played after the last chunk. The speech counts as finished once the queued audio has been handed to the sound card,
    /// which still holds up to WaveOutEvent's 300 ms latency; this silence is what's left there, so stopping then cuts nothing.
    /// </summary>
    private static readonly TimeSpan TrailingSilence = TimeSpan.FromMilliseconds(500);

    private const string KokoroModelDownloadUrl = "https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro.onnx";
    internal const string KokoroModelSha256 = "0cfd5e79aab70a3d8c1a57dc639835110ddb32c9f5ff4fdd1f4db202ea43bb05"; // GitHub's asset digest.
    private const long KokoroModelByteCount = 325_508_342;

    /// <summary>The voice name, download progress and cancellation -> the model file for that voice (v1.0, or v1.1 for its voices).</summary>
    private readonly Func<string, Action<int>, CancellationToken, Task<string>> ensureModelDownloadedAsync;
    private readonly Func<string, bool, KokoroInference> loadKokoroInference;
    private readonly Func<string, string> getV11VoiceFilePath;
    private readonly KokoroAudioOutput audioOutput;
    private readonly ITextToSpeechSpeaker fallbackSpeaker;
    private readonly CancellationTokenSource disposalCancellation = new();

    /// <summary>One synthesis at a time: a reply that was just stopped may still be finishing its last ONNX run.</summary>
    private readonly SemaphoreSlim inferenceLock = new(1, 1);
    private KokoroInference? loadedKokoroInference;
    private KokoroVoice? selectedKokoroVoice;

    /// <summary>
    /// Lines rendered once after loading (the spoken fillers), so saying one starts at once instead of after ~0.6 s of synthesis.
    /// shortcut: rendered for the voice selected at load; after a voice change they're synthesized live until Clicky restarts.
    /// </summary>
    public IReadOnlyList<string> PrerenderedLines { get; init; } = [];

    private (KokoroVoice Voice, float Speed, IReadOnlyDictionary<string, float[]> Samples)? prerendered;

    /// <summary>The settings of the last <see cref="Prepare"/>; read at each line, so a config change applies to the next one.</summary>
    private VoiceSettings voiceSettings = new();

    private float Speed => voiceSettings.GetKokoroSpeed();

    /// <summary>A clause first chunk (<see cref="KokoroFirstChunk.Clause"/>) has 10–45 tokens: Kokoro is weak below ~10, and slow above.</summary>
    private const int MinClauseTokens = 10, MaxClauseTokens = 45;

    /// <summary>
    /// The chunks of the reply's first synthesized line. Words caps the first at 30 tokens (KokoroSharp cuts at punctuation,
    /// else at a word). Clause takes the line up to its first punctuation when that is 10–45 tokens in, so the first chunk is
    /// a whole clause; otherwise as Words. Later chunks use KokoroSharp's defaults either way.
    /// </summary>
    internal static List<int[]> SplitFirstLine(int[] tokens, KokoroFirstChunk firstChunk, string langCode)
    {
        if (firstChunk == KokoroFirstChunk.Line && tokens.Length <= MaxWholeLineTokens) return [tokens];
        if (firstChunk is KokoroFirstChunk.Phrase or KokoroFirstChunk.Line) return SplitBeforeASmallWord(tokens, langCode);
        if (firstChunk == KokoroFirstChunk.Clause && tokens.Length > MinClauseTokens)
        {
            int clauseEnd = Array.FindIndex(tokens, MinClauseTokens - 1, token => Tokenizer.PunctuationTokens.Contains(token));
            int restStart = clauseEnd + 1;
            while (restStart < tokens.Length && Tokenizer.TokenToChar[tokens[restStart]] == ' ') restStart++;
            if (clauseEnd >= 0 && clauseEnd < MaxClauseTokens && restStart < tokens.Length)
                return [tokens[..restStart], .. SegmentationSystem.SplitToSegments(tokens[restStart..], new DefaultSegmentationConfig())];
        }
        return SegmentationSystem.SplitToSegments(tokens, QuickFirstSoundSegmentation);
    }

    private const int MaxWholeLineTokens = 60;

    /// <summary>Words a chunk shouldn't end on: Kokoro would say them as a sentence's last word ("the" as "thuh.").</summary>
    private static readonly string[] SmallWords =
    [
        "the", "a", "an", "to", "of", "for", "in", "on", "at", "with", "by", "from", "into", "and", "or", "but", "as", "than",
        "your", "my", "our", "their", "his", "her", "its", "this", "that", "these", "those", "is", "are", "was", "be", "if", "so"
    ];

    /// <summary>Each small word as the G2P says it before a consonant and before a vowel ("ðə", "ði"), without stress marks.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> SmallWordPhonemes = new();

    /// <summary>
    /// KokoroSharp's 30-token first chunk, with the cut moved back before any small words it would end on, as long as at least
    /// <see cref="MinClauseTokens"/> tokens are left: "open the | display" becomes "open | the display".
    /// </summary>
    private static List<int[]> SplitBeforeASmallWord(int[] tokens, string langCode)
    {
        List<int[]> chunks = SegmentationSystem.SplitToSegments(tokens, QuickFirstSoundSegmentation);
        if (chunks.Count < 2) return chunks;
        HashSet<string> smallWords = SmallWordPhonemes.GetOrAdd(langCode, code =>
            [.. SmallWords.SelectMany(word => new[] { $"{word} cat", $"{word} apple" })
                .Select(text => WithoutStress(Tokenizer.Phonemize(text, code).Trim().Split(' ')[0]))]);
        int space = Tokenizer.Vocab[' '];
        int cut = chunks[0].Length;
        while (true)
        {
            int end = tokens.AsSpan(0, cut).LastIndexOfAnyExcept(space) + 1; // cut, less the spaces before it
            int wordStart = end;
            while (wordStart > 0 && tokens[wordStart - 1] != space) wordStart--;
            string lastWord = WithoutStress(new string(tokens[wordStart..end].Select(token => Tokenizer.TokenToChar[token]).ToArray()));
            if (wordStart < MinClauseTokens || !smallWords.Contains(lastWord)) break;
            cut = wordStart;
        }
        if (cut == chunks[0].Length) return chunks;
        int firstEnd = tokens.AsSpan(0, cut).LastIndexOfAnyExcept(space) + 1;
        return [tokens[..firstEnd], .. SegmentationSystem.SplitToSegments(tokens[cut..], new DefaultSegmentationConfig())];
    }

    private static string WithoutStress(string phonemes) => phonemes.Replace("ˈ", "").Replace("ˌ", "");

    /// <summary>The gap after a pre-rendered line (a filler) before the answer, from the same "relaxed" pick.</summary>
    private static readonly TimeSpan PauseAfterPrerenderedLine = TimeSpan.FromMilliseconds(500);

    /// <summary>Set while a load runs or its model is loaded; <see cref="Release"/> cancels it and frees the model.</summary>
    private CancellationTokenSource? modelLoadCancellation;

    /// <summary>The download in progress (for that voice), shared by a load and <see cref="PrepareAsBackup"/>.</summary>
    private (string VoiceName, Task<string> Download)? modelDownload;
    private readonly Lock modelDownloadLock = new();

    /// <summary>Completed by <see cref="Prepare"/> (a config save) to cut short the wait before the next load attempt.</summary>
    private TaskCompletionSource retryLoadNowSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<int, TimeSpan> getRetryDelayAfterFailedAttempts;
    private string currentStatus = "Voice model not loaded yet.";
    private CancellationTokenSource? currentSpeechCancellation;
    private Task currentKokoroSpeech = Task.CompletedTask;

    public KokoroLocalSpeaker() : this(EnsureModelForVoiceDownloadedAsync, LoadModelFile, () => new WaveOutEvent(), new WindowsBuiltInSpeaker())
    {
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Downloads into the real models folder; both downloads are tested through their folder and HttpClient overloads.")]
    private static Task<string> EnsureModelForVoiceDownloadedAsync(string voiceName, Action<int> reportDownloadPercent, CancellationToken cancellationToken) =>
        KokoroV11Zh.IsV11Voice(voiceName)
            ? KokoroV11Zh.EnsureDownloadedAsync(voiceName, reportDownloadPercent, cancellationToken)
            : EnsureModelDownloadedAsync(reportDownloadPercent, cancellationToken);

    internal static KokoroInference LoadModelFile(string modelFilePath, bool spinning) =>
        KokoroV11Zh.IsModelFile(modelFilePath) ? KokoroV11Zh.Load(modelFilePath, spinning) : KokoroInference.Load(modelFilePath, spinning);

    /// <summary>
    /// Takes the download, model, sound output and fallback voice so tests run without the network, the model or speakers,
    /// and the wait between load attempts so they needn't wait 30 s.
    /// </summary>
    internal KokoroLocalSpeaker(Func<string, Action<int>, CancellationToken, Task<string>> ensureModelDownloadedAsync,
        Func<string, bool, KokoroInference> loadKokoroInference, Func<IWavePlayer> createWavePlayer, ITextToSpeechSpeaker fallbackSpeaker,
        Func<int, TimeSpan>? getRetryDelayAfterFailedAttempts = null, Func<string?>? getDefaultOutputDeviceId = null,
        Func<string, string>? getV11VoiceFilePath = null)
    {
        this.getV11VoiceFilePath = getV11VoiceFilePath ?? KokoroV11Zh.VoiceFilePath;
        this.ensureModelDownloadedAsync = ensureModelDownloadedAsync;
        this.loadKokoroInference = loadKokoroInference;
        audioOutput = new KokoroAudioOutput(createWavePlayer, KokoroPlayback.waveFormat,
            getDefaultOutputDeviceId ?? KokoroAudioOutput.GetDefaultOutputDeviceId);
        this.fallbackSpeaker = fallbackSpeaker;
        fallbackSpeaker.SoundStarted += () => SoundStarted?.Invoke();
        this.getRetryDelayAfterFailedAttempts = getRetryDelayAfterFailedAttempts ?? GetDefaultRetryDelay;
    }

    /// <summary>
    /// Load failures are mostly a first-run download with no network, so retry soon, then back off: 30 s, 2 min, then every
    /// 10 min. Until it loads, replies use the Windows voice.
    /// </summary>
    internal static TimeSpan GetDefaultRetryDelay(int failedAttemptCount) => failedAttemptCount switch
    {
        1 => TimeSpan.FromSeconds(30),
        2 => TimeSpan.FromMinutes(2),
        _ => TimeSpan.FromMinutes(10)
    };

    public event Action<string>? StatusChanged;

    public event Action? SoundStarted;

    public bool IsSpeaking => !currentKokoroSpeech.IsCompleted || fallbackSpeaker.IsSpeaking;

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Downloads into the real models folder; the overload it calls is tested with a fake server and a temp folder.")]
    public static Task<string> EnsureModelDownloadedAsync(Action<int> reportDownloadPercent, CancellationToken cancellationToken) =>
        EnsureModelDownloadedAsync(reportDownloadPercent, ModelFileDownload.SharedModelDownloadHttpClient,
            ModelFileDownload.ModelsFolderPath, cancellationToken);

    internal static async Task<string> EnsureModelDownloadedAsync(Action<int> reportDownloadPercent,
        System.Net.Http.HttpClient modelDownloadHttpClient, string modelsFolderPath, CancellationToken cancellationToken,
        string modelSha256 = KokoroModelSha256)
    {
        string modelFilePath = Path.Combine(modelsFolderPath, "kokoro-v1.0.onnx");
        if (!File.Exists(modelFilePath))
        {
            await ModelFileDownload.DownloadAsync(KokoroModelDownloadUrl, modelFilePath, "the Kokoro voice model",
                reportDownloadPercent, modelDownloadHttpClient, cancellationToken, maximumByteCount: KokoroModelByteCount);
        }

        // About 1 s for 325 MB, on the background load, never inside a turn.
        await ModelFileDownload.VerifyAsync(modelFilePath, modelSha256, cancellationToken);
        return modelFilePath;
    }

    public void Prepare(VoiceSettings voiceSettings)
    {
        this.voiceSettings = voiceSettings;
        SelectVoice(voiceSettings.KokoroVoice);
        if (modelLoadCancellation is null)
        {
            modelLoadCancellation = CancellationTokenSource.CreateLinkedTokenSource(disposalCancellation.Token);
            _ = LoadModelWithRetriesAsync(modelLoadCancellation.Token);
        }
        else
        {
            retryLoadNowSignal.TrySetResult(); // Only matters while waiting to retry: try again now.
        }
    }

    public void PrepareAsBackup(VoiceSettings voiceSettings)
    {
        if (modelLoadCancellation is not null)
        {
            Prepare(voiceSettings); // Still loaded (or loading) from before Woof: it stays until Woof is heard.
            return;
        }
        this.voiceSettings = voiceSettings;
        _ = DownloadBackupAsync(voiceSettings.KokoroVoice);
    }

    private async Task DownloadBackupAsync(string voiceName)
    {
        try
        {
            await DownloadModelAsync(voiceName);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Couldn't download Kokoro as Woof Juno's backup ({exception.Message}); it is tried again if Kokoro is needed.");
        }
    }

    /// <summary>One download per voice at a time: a load that starts while the backup downloads waits for the same file.</summary>
    private Task<string> DownloadModelAsync(string voiceName)
    {
        lock (modelDownloadLock)
        {
            if (modelDownload is { Download.IsCompleted: false } running && running.VoiceName == voiceName) return running.Download;
            Task<string> download = ensureModelDownloadedAsync(voiceName,
                downloadPercent => ReportStatus($"Downloading voice model: {downloadPercent}%"), disposalCancellation.Token);
            modelDownload = (voiceName, download);
            return download;
        }
    }

    public void Release()
    {
        StopSpeaking(); // Nothing more is synthesized on the model being freed.
        modelLoadCancellation?.Cancel();
        modelLoadCancellation = null;
        prerendered = null;
        if (loadedKokoroInference is not { } kokoroInference) return;
        loadedKokoroInference = null;
        isLoadedModelV11 = null;
        ReleaseWhenIdle(kokoroInference);
        Console.WriteLine("Kokoro released from memory: Woof Juno speaks.");
    }

    /// <summary>Frees a model once no synthesis runs on it (an ONNX run can't be interrupted, and freeing it mid-run isn't safe).</summary>
    private void ReleaseWhenIdle(KokoroInference kokoroInference) => _ = Task.Run(async () =>
    {
        await inferenceLock.WaitAsync();
        try
        {
            kokoroInference.Release();
        }
        finally
        {
            inferenceLock.Release();
        }
    });

    public Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(text)) return SpeakLinesAsync(SpokenLines.Single(text), cancellationToken);
        StopSpeaking();
        return Task.CompletedTask;
    }

    public async Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
    {
        StopSpeaking();
        if (loadedKokoroInference is not { } kokoroInference || selectedKokoroVoice is not { } kokoroVoice)
        {
            Console.WriteLine($"Kokoro isn't ready ({currentStatus}); speaking with the Windows voice.");
            await fallbackSpeaker.SpeakLinesAsync(spokenLines, cancellationToken);
            return;
        }

        CancellationTokenSource speechCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        currentSpeechCancellation = speechCancellation;
        currentKokoroSpeech = SpeakWithKokoroAsync(spokenLines, kokoroInference, kokoroVoice, speechCancellation.Token);
        await currentKokoroSpeech;
    }

    public void StopSpeaking()
    {
        currentSpeechCancellation?.Cancel();
        fallbackSpeaker.StopSpeaking();
    }

    /// <summary>
    /// Synthesizes line by line, chunk by chunk, and plays each chunk as soon as it's ready. A line's OnStarted runs when playback
    /// reaches the line's first audio (tracked by bytes played, so it follows the sound card, not a timer). Never throws.
    /// </summary>
    private async Task SpeakWithKokoroAsync(ChannelReader<SpokenLine> spokenLines, KokoroInference kokoroInference, KokoroVoice kokoroVoice,
        CancellationToken speechCancellationToken)
    {
        Stopwatch firstSoundStopwatch = Stopwatch.StartNew();
        MachineLoad.CpuTimes speechStartCpuTimes = MachineLoad.ReadCpuTimes();
        BufferedWaveProvider queuedSpeechAudio = new(KokoroPlayback.waveFormat)
        {
            // Plays silence while waiting for the next chunk instead of stopping; a whole reply always fits.
            ReadFully = true,
            BufferDuration = TimeSpan.FromMinutes(10)
        };
        long queuedByteCount = 0;
        Queue<(long StartByte, Action OnStarted)> pendingLineStarts = new();
        bool hasStartedPlaying = false;
        bool hasSynthesizedALine = false;
        SpokenLine? lineInProgress = null;
        using CancellationTokenSource stopWatchingLineStarts = CancellationTokenSource.CreateLinkedTokenSource(speechCancellationToken);
        Task watchingLineStarts = Task.CompletedTask;
        KokoroAudioOutput.Device? output = null;

        // Before the device is open there is nothing playing to stop. The device stays open for the next reply.
        void StopPlaying() => output?.Stop(queuedSpeechAudio);

        void QueueAudio(float[] samples)
        {
            byte[] sampleBytes = KokoroPlayback.GetBytes(samples);
            queuedSpeechAudio.AddSamples(sampleBytes, 0, sampleBytes.Length);
            queuedByteCount += sampleBytes.Length;
        }

        // What each turn's speed depended on: spin-waiting as the model was loaded, voice, first-chunk rule,
        // and the PC's free memory and CPU load since windowStart.
        string DescribeSpeechConditions(MachineLoad.CpuTimes windowStart) =>
            $"spin={(isLoadedWithSpinning ? "on" : "off")} voice={kokoroVoice.Name} firstChunk={voiceSettings.KokoroFirstChunk.ToString().ToLowerInvariant()} " +
            MachineLoad.Describe(windowStart);

        double GetAudioSeconds(float[] samples) => samples.Length / (double)KokoroPlayback.waveFormat.SampleRate;

        void QueueSilence(TimeSpan silenceDuration) =>
            QueueAudio(new float[(int)(silenceDuration.TotalSeconds * KokoroPlayback.waveFormat.SampleRate)]);

        void RunLineStartsThatHavePlayed()
        {
            long playedByteCount = queuedByteCount - queuedSpeechAudio.BufferedBytes;
            while (pendingLineStarts.Count > 0 && pendingLineStarts.Peek().StartByte <= playedByteCount)
            {
                pendingLineStarts.Dequeue().OnStarted();
            }
        }

        async Task WatchLineStartsAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    RunLineStartsThatHavePlayed();
                    await Task.Delay(30, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            // Kept open between replies; when it has to open (first reply, new default device) it does so alongside the first chunk.
            Task<KokoroAudioOutput.Device> openingOutput = audioOutput.GetOrOpenAsync();
            // First-sound breakdown (E12 T12.1): where the time goes before the first chunk plays.
            double firstLineMs = double.NaN, segmentMs = 0, synthMs = 0, outputWaitMs = 0;
            using CancellationTokenRegistration stopPlaybackOnCancel = speechCancellationToken.Register(StopPlaying);

            async Task StartPlayingAsync(string firstAudioSource)
            {
                double outputWaitStartMs = firstSoundStopwatch.Elapsed.TotalMilliseconds;
                output = await openingOutput.WaitAsync(speechCancellationToken);
                outputWaitMs = firstSoundStopwatch.Elapsed.TotalMilliseconds - outputWaitStartMs;
                double playStartMs = firstSoundStopwatch.Elapsed.TotalMilliseconds;
                hasStartedPlaying = true;
                output.Play(queuedSpeechAudio);
                double firstSoundMs = firstSoundStopwatch.Elapsed.TotalMilliseconds; // Before the first line's marks run.
                SoundStarted?.Invoke();
                RunLineStartsThatHavePlayed();
                watchingLineStarts = WatchLineStartsAsync(stopWatchingLineStarts.Token);
                Console.WriteLine($"Kokoro first sound after {firstSoundMs:F0} ms (first line {firstLineMs:F0}, {firstAudioSource}, " +
                    $"output wait {outputWaitMs:F0}, play {firstSoundMs - playStartMs:F0}) {DescribeSpeechConditions(speechStartCpuTimes)}");
            }

            await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(speechCancellationToken))
            {
                lineInProgress = spokenLine;
                if (double.IsNaN(firstLineMs)) firstLineMs = firstSoundStopwatch.Elapsed.TotalMilliseconds;
                // A line starts when its first audio plays, so its start is queued with that audio, not before: if the line
                // is still being synthesized when the one before it ends (a waiting phrase), the silence in between isn't it.
                Action? startOfThisLine = spokenLine.OnStarted;
                void QueueStartOfThisLine()
                {
                    if (startOfThisLine is not null) pendingLineStarts.Enqueue((queuedByteCount, startOfThisLine));
                    startOfThisLine = null;
                }

                if (string.IsNullOrWhiteSpace(spokenLine.Text))
                {
                    QueueStartOfThisLine();
                    if (!hasStartedPlaying) RunLineStartsThatHavePlayed(); // A line that only points, before any sound.
                    lineInProgress = null;
                    continue;
                }

                float speed = Speed;
                // By name: every config save reads a v1.1 voice from its file again, as a new object with the same features.
                if (prerendered is { } cache && cache.Voice.Name == kokoroVoice.Name && cache.Speed == speed &&
                    cache.Samples.TryGetValue(spokenLine.Text, out float[]? prerenderedSamples))
                {
                    QueueStartOfThisLine();
                    QueueAudio(prerenderedSamples);
                    QueueSilence(PauseAfterPrerenderedLine);
                    if (!hasStartedPlaying) await StartPlayingAsync("pre-rendered");
                    lineInProgress = null;
                    continue;
                }

                // The first synthesized chunk is kept short (it's what the user waits for, even after a filler); later lines are
                // synthesized while earlier ones are still being heard.
                double segmentStartMs = firstSoundStopwatch.Elapsed.TotalMilliseconds;
                MachineLoad.CpuTimes segmentStartCpuTimes = MachineLoad.ReadCpuTimes();
                bool isFirstSynthesizedLine = !hasSynthesizedALine;
                hasSynthesizedALine = true;
                KokoroFirstChunk firstChunk = voiceSettings.KokoroFirstChunk;
                List<int[]> tokenChunks = await RunExclusiveInferenceAsync(() =>
                {
                    int[] tokens = Tokenizer.Tokenize(PrepareForSpeech(spokenLine.Text.Trim(), kokoroVoice.Name), KokoroLangCodeHelper.GetLangCode(kokoroVoice));
                    return isFirstSynthesizedLine ? SplitFirstLine(tokens, firstChunk, KokoroLangCodeHelper.GetLangCode(kokoroVoice))
                        : SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());
                }, speechCancellationToken);
                double tokenizeMs = firstSoundStopwatch.Elapsed.TotalMilliseconds - segmentStartMs;
                if (!hasStartedPlaying) segmentMs = tokenizeMs;
                // After a waiting phrase the first-sound line above already went out: this one times the answer's own start.
                bool isAnswerAfterPhrase = isFirstSynthesizedLine && hasStartedPlaying;
                foreach (int[] tokenChunk in tokenChunks)
                {
                    double synthStartMs = firstSoundStopwatch.Elapsed.TotalMilliseconds;
                    float[] chunkSamples = await RunExclusiveInferenceAsync(
                        () => KokoroPlayback.PostProcessSamples(kokoroInference.Synthesize(tokenChunk, kokoroVoice.Features, speed)),
                        speechCancellationToken);
                    speechCancellationToken.ThrowIfCancellationRequested();
                    QueueStartOfThisLine();
                    QueueAudio(chunkSamples);
                    if (Tokenizer.PunctuationTokens.Contains(tokenChunk.LastOrDefault(-1)))
                    {
                        QueueSilence(PauseAfterPunctuation(Tokenizer.TokenToChar[tokenChunk[^1]]));
                    }

                    if (!hasStartedPlaying)
                    {
                        synthMs = firstSoundStopwatch.Elapsed.TotalMilliseconds - synthStartMs;
                        await StartPlayingAsync($"tokenize {segmentMs:F0}, synth {synthMs:F0} for {tokenChunk.Length} tokens, " +
                            $"{GetAudioSeconds(chunkSamples):F1} s of audio");
                    }
                    else if (isAnswerAfterPhrase)
                    {
                        isAnswerAfterPhrase = false;
                        // Synth includes waiting for the inference lock; set against the audio length it shows a busy CPU.
                        Console.WriteLine($"Kokoro answer after the waiting phrase: first chunk ready {firstSoundStopwatch.Elapsed.TotalMilliseconds - segmentStartMs:F0} ms " +
                            $"after its line arrived (tokenize {tokenizeMs:F0}, synth {firstSoundStopwatch.Elapsed.TotalMilliseconds - synthStartMs:F0} for " +
                            $"{tokenChunk.Length} tokens, {GetAudioSeconds(chunkSamples):F1} s of audio) {DescribeSpeechConditions(segmentStartCpuTimes)}");
                    }
                }
                lineInProgress = null;
            }

            // A reply with nothing to pronounce ("🙂") never started playing: queued silence would never drain, and Pointling
            // would stay "speaking".
            if (hasStartedPlaying)
            {
                QueueSilence(TrailingSilence);
                while (queuedSpeechAudio.BufferedBytes > 0)
                {
                    await Task.Delay(50, speechCancellationToken);
                }
            }

            RunLineStartsThatHavePlayed(); // Everything has played, so every line has started.
        }
        catch (OperationCanceledException) when (speechCancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Kokoro failed to speak: {exception}");
            if (!hasStartedPlaying)
            {
                // Nothing was heard yet, so the Windows voice can say the whole reply. Mid-reply it just stops: restarting
                // in another voice would repeat what was already said.
                await fallbackSpeaker.SpeakLinesAsync(SpokenLines.Prepend(lineInProgress, spokenLines, speechCancellationToken),
                    speechCancellationToken);
            }
        }
        finally
        {
            StopPlaying();
            stopWatchingLineStarts.Cancel();
            await watchingLineStarts;
        }
    }

    /// <summary>
    /// Runs tokenizing or synthesis off the UI thread, one at a time. An ONNX run can't be interrupted, so on cancel this
    /// returns at once and the run finishes in the background, still holding the lock so the next one waits for it.
    /// </summary>
    private Task<TResult> RunExclusiveInferenceAsync<TResult>(Func<TResult> runInference, CancellationToken cancellationToken) =>
        RunUnderInferenceLockAsync(runInference, cancellationToken).WaitAsync(cancellationToken);

    private async Task<TResult> RunUnderInferenceLockAsync<TResult>(Func<TResult> runInference, CancellationToken cancellationToken)
    {
        await inferenceLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested(); // Queued for speech that has since been stopped: skip the run.
            return await Task.Run(runInference, CancellationToken.None);
        }
        finally
        {
            inferenceLock.Release();
        }
    }

    /// <summary>Whether the loaded model is v1.1-zh; a voice of the other model needs a restart (the model loads once).</summary>
    private bool? isLoadedModelV11;
    private bool isLoadedWithSpinning;

    private void SelectVoice(string kokoroVoiceName)
    {
        bool isV11Voice = KokoroV11Zh.IsV11Voice(kokoroVoiceName);
        if (isLoadedModelV11 is { } loadedV11 && loadedV11 != isV11Voice)
        {
            selectedKokoroVoice = null;
            ReportStatus($"Restart Pointling to use the Kokoro voice \"{kokoroVoiceName}\" (it needs the other voice model); using the Windows voice.");
            return;
        }
        if (isV11Voice)
        {
            // Downloaded with the model: until then it's selected again after the download.
            string voiceFilePath = getV11VoiceFilePath(kokoroVoiceName);
            selectedKokoroVoice = File.Exists(voiceFilePath) ? KokoroV11Zh.ReadVoice(voiceFilePath) : null;
            return;
        }
        try
        {
            selectedKokoroVoice = KokoroVoiceManager.GetVoice(kokoroVoiceName);
        }
        catch (Exception exception) when (exception is InvalidOperationException or DirectoryNotFoundException)
        {
            selectedKokoroVoice = null;
            Console.WriteLine($"Kokoro voice \"{kokoroVoiceName}\" not found: {exception.Message}");
            ReportStatus($"Kokoro voice \"{kokoroVoiceName}\" not found (try \"{DefaultVoiceName}\"); using the Windows voice.");
        }
    }

    /// <summary>Keeps trying until the model loads or Clicky exits. Never throws.</summary>
    private async Task LoadModelWithRetriesAsync(CancellationToken cancellationToken)
    {
        for (int failedAttemptCount = 1; ; failedAttemptCount++)
        {
            retryLoadNowSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? loadException = await TryLoadModelAsync(cancellationToken);
            if (loadException is null || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            TimeSpan retryDelay = getRetryDelayAfterFailedAttempts(failedAttemptCount);
            ReportStatus($"Voice model failed to load: {loadException.Message} Trying again in {FormatRetryDelay(retryDelay)}.");
            await Task.WhenAny(Task.Delay(retryDelay, cancellationToken), retryLoadNowSignal.Task); // WhenAny never throws

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static string FormatRetryDelay(TimeSpan retryDelay) =>
        retryDelay >= TimeSpan.FromMinutes(1) ? $"{retryDelay.TotalMinutes:0} min" : $"{Math.Max(1, retryDelay.TotalSeconds):0} s";

    /// <returns>Null when the model is loaded (or loading was cancelled), otherwise why it failed.</returns>
    private async Task<Exception?> TryLoadModelAsync(CancellationToken cancellationToken)
    {
        KokoroInference? kokoroInference = null;
        bool isPublished = false;
        try
        {
            string voiceName = voiceSettings.KokoroVoice;
            string modelFilePath = await DownloadModelAsync(voiceName).WaitAsync(cancellationToken);
            if (KokoroV11Zh.IsV11Voice(voiceName)) SelectVoice(voiceName); // Its voice file has just been downloaded too.
            ReportStatus("Loading voice model...");
            Stopwatch loadStopwatch = Stopwatch.StartNew();
            bool spinning = voiceSettings.KokoroSpinning;
            kokoroInference = await Task.Run(() => loadKokoroInference(modelFilePath, spinning), cancellationToken);
            KokoroInference warmUpInference = kokoroInference;
            // The first synthesis also loads the phonemizer's dictionaries (measured 3.5 s to first sound cold against
            // ~2 s warm), so pay that now rather than on the first reply. Skipped when no voice files were found.
            if (selectedKokoroVoice is { } warmUpVoice)
            {
                await RunExclusiveInferenceAsync(() => warmUpInference.Synthesize(
                    Tokenizer.Tokenize("Warming up the voice.", KokoroLangCodeHelper.GetLangCode(warmUpVoice)), warmUpVoice.Features, Speed),
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested(); // Released while it loaded: it isn't kept.
            loadedKokoroInference = kokoroInference;
            isPublished = true;
            isLoadedModelV11 = KokoroV11Zh.IsV11Voice(voiceName);
            isLoadedWithSpinning = spinning;
            _ = audioOutput.GetOrOpenAsync(); // Open the sound device now too, so the first reply doesn't wait for it.
            Console.WriteLine($"Kokoro loaded and warmed up in {loadStopwatch.ElapsedMilliseconds} ms from {modelFilePath}");
            // Only for the voice in use: loaded as Woof Juno's stand-in, Kokoro says the fillers live.
            if (selectedKokoroVoice is { } prerenderVoice && PrerenderedLines.Count > 0 && WoofSpeaker.EngineToUse(voiceSettings) == TextToSpeechEngineKind.Kokoro)
            {
                Stopwatch prerenderStopwatch = Stopwatch.StartNew();
                Dictionary<string, float[]> samples = [];
                float prerenderSpeed = Speed; // Same rate as the answers; a later rate change renders them live instead.
                foreach (string line in PrerenderedLines) // One lock each, so a reply asked meanwhile waits for one line at most.
                    samples[line] = await RunExclusiveInferenceAsync(() => KokoroPlayback.PostProcessSamples(warmUpInference.Synthesize(
                        Tokenizer.Tokenize(line, KokoroLangCodeHelper.GetLangCode(prerenderVoice)), prerenderVoice.Features, prerenderSpeed)), cancellationToken);
                prerendered = (prerenderVoice, prerenderSpeed, samples);
                Console.WriteLine($"Kokoro pre-rendered {samples.Count} lines in {prerenderStopwatch.ElapsedMilliseconds} ms");
            }
            if (selectedKokoroVoice is not null)
            {
                ReportStatus("Voice model ready.");
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (kokoroInference is not null && !isPublished) ReleaseWhenIdle(kokoroInference); // Released (or closing) mid-load.
            return null;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Kokoro failed to load: {exception}");
            // Loaded but failed to warm up: free it rather than keep a model that may not work (the next attempt reloads).
            if (kokoroInference is not null && loadedKokoroInference != kokoroInference)
            {
                kokoroInference.Release();
            }

            return exception;
        }
    }

    private void ReportStatus(string status)
    {
        currentStatus = status;
        StatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        disposalCancellation.Cancel();
        StopSpeaking();
        fallbackSpeaker.Dispose();
        audioOutput.Dispose();
        // Released only when no synthesis is mid-run (an ONNX run can't be interrupted); at exit the OS frees it otherwise.
        if (loadedKokoroInference is { } kokoroInference && inferenceLock.Wait(TimeSpan.FromSeconds(2)))
        {
            kokoroInference.Release();
        }
    }
}
