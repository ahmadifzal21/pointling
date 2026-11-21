using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// Parakeet TDT 0.6B v3 as the dictation notepad's speech model (<c>dictation.speechModel: "parakeet"</c>, T14.2f): more
/// accurate than Nemotron and it punctuates, but it decodes finished audio, so the notepad gets words phrase by phrase, at
/// each pause, instead of every 0.55 s. The ~670 MB of files download into the models folder on first use, pinned to one
/// commit and checked against their SHA-256 on every load.
/// </summary>
internal sealed class ParakeetTranscriber : ISpeechToTextTranscriber
{
    public const string FolderName = "parakeet-tdt-0.6b-v3";
    private const string Repository = "istupakov/parakeet-tdt-0.6b-v3-onnx";
    private const string Revision = "8f23f0c03c8761650bdb5b40aaf3e40d2c15f1ce";

    /// <summary>Hugging Face's LFS SHA-256 records at <see cref="Revision"/> (vocab.txt hashed after download), 20 Nov 2026.</summary>
    private static readonly (string FileName, string Sha256)[] ModelFiles =
    [
        ("nemo128.onnx", "a9fde1486ebfcc08f328d75ad4610c67835fea58c73ba57e3209a6f6cf019e9f"),
        ("decoder_joint-model.int8.onnx", "eea7483ee3d1a30375daedc8ed83e3960c91b098812127a0d99d1c8977667a70"),
        ("vocab.txt", "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"),
        ("encoder-model.int8.onnx", "6139d2fa7e1b086097b277c7149725edbab89cc7c7ae64b23c741be4055aff09"),
    ];

    private readonly CancellationTokenSource disposalCancellation = new();
    private volatile ParakeetTdtModel? model;
    private int isLoadStartedOrDone;
    private string currentStatus = "Dictation speech model (Parakeet) not loaded yet.";

    public event Action<string>? StatusChanged;

    public bool IsReady => model is not null;

    public static string ModelFolderPath => Path.Combine(ModelFileDownload.ModelsFolderPath, FolderName);

    public void Prepare(VoiceSettings voiceSettings)
    {
        if (Interlocked.Exchange(ref isLoadStartedOrDone, 1) == 0) _ = Task.Run(() => LoadAsync(disposalCancellation.Token));
    }

    public ILiveTranscription? BeginLiveTranscription() => model is { } loaded ? new ParakeetLiveTranscription(loaded) : null;

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        if (model is not { } loaded) throw new InvalidOperationException(currentStatus);
        return Task.Run(() => loaded.TextOf(loaded.Transcribe(samples).Select(token => token.Token)), cancellationToken);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (int index = 0; index < ModelFiles.Length; index++)
            {
                string filePath = Path.Combine(ModelFolderPath, ModelFiles[index].FileName);
                if (File.Exists(filePath)) continue;
                int fileNumber = index + 1;
                await ModelFileDownload.DownloadAsync($"https://huggingface.co/{Repository}/resolve/{Revision}/{ModelFiles[index].FileName}", filePath,
                    "the dictation speech model (Parakeet)", percent => ReportStatus($"Downloading dictation speech model (Parakeet), file {fileNumber} of {ModelFiles.Length}: {percent}%"),
                    ModelFileDownload.SharedModelDownloadHttpClient, cancellationToken);
            }
            ReportStatus("Loading dictation speech model (Parakeet)...");
            // Checked on every load: ONNX Runtime parses the files natively, so only the expected bytes go in.
            foreach ((string fileName, string expectedSha256) in ModelFiles)
            {
                string filePath = Path.Combine(ModelFolderPath, fileName);
                string actualSha256;
                await using (FileStream file = File.OpenRead(filePath))
                    actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
                if (actualSha256 == expectedSha256) continue;
                File.Delete(filePath); // A wrong or corrupt file is downloaded again on the next attempt.
                throw new InvalidDataException($"{fileName} doesn't match its expected hash.");
            }
            ParakeetTdtModel loaded = new(ModelFolderPath);
            loaded.Transcribe(new float[SpeechClip.SampleRateHertz]); // Pays first-run setup now.
            if (cancellationToken.IsCancellationRequested)
            {
                loaded.Dispose();
                return;
            }
            model = loaded;
            ReportStatus("Dictation speech model (Parakeet) ready.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref isLoadStartedOrDone, 0); // Lets the next Prepare (a config save) retry.
            Console.WriteLine($"Parakeet failed to load: {exception}");
            ReportStatus($"Dictation speech model (Parakeet) failed to load ({exception.Message}); dictation uses the live speech model.");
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
        model?.Dispose();
        model = null;
    }
}

/// <summary>
/// One dictation through Parakeet: the audio is cut at pauses (<see cref="FindCut"/>), and each piece is decoded on a background
/// thread together with up to <see cref="ContextSamples"/> of the audio before it, so a word that carries on a sentence keeps
/// its small letter and the word before the cut gets the punctuation the whole sentence calls for. Only tokens after the cut
/// are new words; the text only ever grows by words, as <see cref="DictationTranscript"/> needs.
/// </summary>
internal sealed class ParakeetLiveTranscription : ILiveTranscription
{
    public const int FrameSamples = SpeechClip.SampleRateHertz * 30 / 1000;
    public const int PauseFrames = 20; // 0.6 s of quiet ends a piece.
    public const int MaxPieceFrames = 667; // 20 s: a long run-on is cut anyway, at its quietest moment in the last 2 s.
    public const int MinimumSpeechFrames = 10; // 0.3 s of sound before a pause counts as a phrase.
    public const int ContextSamples = SpeechClip.SampleRateHertz * 2;
    private const float MinimumQuietLoudness = 0.005f;

    private readonly ParakeetTdtModel model;
    private readonly object audioLock = new();
    private readonly List<float> audio = [];
    private readonly List<float> frameLoudness = [];
    private readonly List<string> words = [];
    private readonly Channel<(int Start, int End)> pieces = Channel.CreateUnbounded<(int Start, int End)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource dropped = new();
    private readonly Task decoding;
    private float noiseFloor = float.MaxValue;
    private int pieceStartFrame;
    private bool isInputFinished;

    public event Action<string>? TextChanged;

    public ParakeetLiveTranscription(ParakeetTdtModel model)
    {
        this.model = model;
        decoding = Task.Run(DecodePiecesAsync);
    }

    public void Append(float[] samples)
    {
        lock (audioLock)
        {
            if (isInputFinished) return;
            audio.AddRange(samples);
            while ((frameLoudness.Count + 1) * FrameSamples <= audio.Count)
            {
                int start = frameLoudness.Count * FrameSamples;
                double sumOfSquares = 0;
                for (int index = start; index < start + FrameSamples; index++) sumOfSquares += audio[index] * audio[index];
                float loudness = (float)Math.Sqrt(sumOfSquares / FrameSamples);
                frameLoudness.Add(loudness);
                noiseFloor = Math.Min(noiseFloor, loudness);
            }
            if (FindCut(frameLoudness, pieceStartFrame, QuietLoudness(noiseFloor)) is { } cutFrame)
            {
                pieces.Writer.TryWrite((pieceStartFrame * FrameSamples, cutFrame * FrameSamples));
                pieceStartFrame = cutFrame;
            }
        }
    }

    public async Task<string> FinishAsync(CancellationToken cancellationToken)
    {
        lock (audioLock)
        {
            if (!isInputFinished)
            {
                isInputFinished = true;
                pieces.Writer.TryWrite((pieceStartFrame * FrameSamples, audio.Count));
                pieces.Writer.TryComplete();
            }
        }
        await decoding.WaitAsync(cancellationToken);
        lock (words) return string.Join(" ", words);
    }

    public void Dispose()
    {
        lock (audioLock)
        {
            isInputFinished = true;
            pieces.Writer.TryComplete();
        }
        dropped.Cancel(); // A dropped recording's pieces still waiting aren't decoded.
    }

    /// <summary>Quiet is under three times the quietest moment so far (the room), and never under a fixed minimum.</summary>
    internal static float QuietLoudness(float noiseFloor) => Math.Max(MinimumQuietLoudness, noiseFloor * 3);

    /// <summary>
    /// Where the piece that starts at <paramref name="startFrame"/> ends, in frames, or null while it goes on. A piece with at
    /// least <see cref="MinimumSpeechFrames"/> loud frames ends in the middle of the first <see cref="PauseFrames"/> quiet ones; at
    /// <see cref="MaxPieceFrames"/> it ends at the quietest frame of its last 2 s (one without speech is just dropped).
    /// </summary>
    internal static int? FindCut(IReadOnlyList<float> frameLoudness, int startFrame, float quietLoudness)
    {
        int endFrame = frameLoudness.Count;
        int speechFrames = 0;
        for (int frame = startFrame; frame < endFrame; frame++) if (frameLoudness[frame] >= quietLoudness) speechFrames++;
        bool endsInPause = endFrame - startFrame >= PauseFrames;
        for (int frame = endFrame - PauseFrames; endsInPause && frame < endFrame; frame++) endsInPause = frameLoudness[frame] < quietLoudness;
        if (endsInPause && speechFrames >= MinimumSpeechFrames) return endFrame - PauseFrames / 2;
        if (endFrame - startFrame < MaxPieceFrames) return null;
        if (speechFrames < MinimumSpeechFrames) return endFrame;
        int quietest = endFrame - 1;
        for (int frame = endFrame - 67; frame < endFrame; frame++) if (frameLoudness[frame] < frameLoudness[quietest]) quietest = frame;
        return quietest;
    }

    /// <summary>
    /// Adds a decoded piece. <paramref name="contextText"/> is the audio before the cut decoded again with this piece after it.
    /// Where the context has the text's last words, the last one takes the context's punctuation or case ("yesterday." against
    /// "yesterday"), and words the context has after them are added. Words never go, so the text only grows. Returns whether
    /// the text changed.
    /// </summary>
    internal static bool MergePiece(List<string> words, string contextText, string newText)
    {
        bool isChanged = false;
        string[] contextWords = contextText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Find the text's last words (two when there are two, so a lone "the" can't match anywhere) in the context, from its end.
        int matchLength = Math.Min(2, words.Count);
        int matchEnd = -1;
        for (int end = contextWords.Length - 1; matchLength > 0 && end >= matchLength - 1 && matchEnd < 0; end--)
        {
            if (Enumerable.Range(0, matchLength).All(offset => SameWord(words[words.Count - 1 - offset], contextWords[end - offset]))) matchEnd = end;
        }
        if (matchEnd >= 0)
        {
            if (words[^1] != contextWords[matchEnd])
            {
                words[^1] = contextWords[matchEnd];
                isChanged = true;
            }
            // Words the context heard after them were said before the cut but missed by the piece before ("until the" | "press").
            string[] missedWords = contextWords[(matchEnd + 1)..];
            words.AddRange(missedWords);
            isChanged |= missedWords.Length > 0;
        }
        string[] newWords = newText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Words said just before a cut can come out again at the start of the next piece ("that I" | "That I have", 20 Nov
        // test). Two or three repeated words there are dropped; one repeated word may be real ("had had").
        for (int overlap = Math.Min(3, Math.Min(words.Count, newWords.Length)); overlap >= 2; overlap--)
        {
            if (!Enumerable.Range(0, overlap).All(index =>
                SameWord(words[words.Count - overlap + index], newWords[index]))) continue;
            newWords = newWords[overlap..];
            break;
        }
        words.AddRange(newWords);
        return isChanged || newWords.Length > 0;
    }

    private static string Bare(string word) => word.Trim('.', ',', '?', '!', ';', ':');

    private static bool SameWord(string first, string second) => string.Equals(Bare(first), Bare(second), StringComparison.OrdinalIgnoreCase);

    private async Task DecodePiecesAsync()
    {
        try
        {
            await foreach ((int start, int end) in pieces.Reader.ReadAllAsync(dropped.Token))
            {
                float[] samples;
                int contextStart = Math.Max(0, start - ContextSamples);
                lock (audioLock) samples = audio.GetRange(contextStart, end - contextStart).ToArray();
                if (SpeechClip.GetRejection(samples[(start - contextStart)..]) != SpeechClipRejection.None) continue;
                try
                {
                    long decodeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    List<(string Word, int Frame)> heardWords = model.WordsOf(model.Transcribe(samples));
                    Console.WriteLine($"Parakeet piece: {(end - start) / (double)SpeechClip.SampleRateHertz:0.0} s (+{(start - contextStart) / (double)SpeechClip.SampleRateHertz:0.0} s before it) decoded in {System.Diagnostics.Stopwatch.GetElapsedTime(decodeStart).TotalMilliseconds:0} ms");
                    int boundaryFrame = (start - contextStart) / ParakeetTdtModel.SamplesPerEncoderFrame;
                    string contextText = string.Join(" ", heardWords.Where(word => word.Frame < boundaryFrame).Select(word => word.Word));
                    string newText = string.Join(" ", heardWords.Where(word => word.Frame >= boundaryFrame).Select(word => word.Word));
                    if (DictationPolish.LogText) Console.WriteLine($"Parakeet piece: context \"{contextText}\" | new \"{newText}\"");
                    string text;
                    lock (words)
                    {
                        if (!MergePiece(words, contextText, newText)) continue;
                        text = string.Join(" ", words);
                    }
                    TextChanged?.Invoke(text);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Console.WriteLine($"Parakeet couldn't decode a piece ({exception.Message}); its words are missing.");
                }
            }
        }
        catch (OperationCanceledException) when (dropped.IsCancellationRequested)
        {
        }
    }
}

/// <summary>
/// The dictation notepad's speech model: Parakeet when <c>dictation.speechModel</c> is "parakeet" and it has loaded, otherwise
/// the push-to-talk one (Nemotron, with Whisper behind it), so dictation works while Parakeet downloads or if it fails.
/// </summary>
internal sealed class DictationSpeechToText(ISpeechToTextTranscriber pushToTalkTranscriber) : ISpeechToTextTranscriber
{
    private ParakeetTranscriber? parakeet;

    public event Action<string>? StatusChanged;

    /// <summary>Loads or drops Parakeet to match the setting; called again with the same value, it retries a failed load.</summary>
    public void UseParakeet(bool isWanted)
    {
        if (isWanted && parakeet is not null)
        {
            parakeet.Prepare(new VoiceSettings());
            return;
        }
        parakeet?.Dispose();
        parakeet = null;
        if (!isWanted) return;
        ParakeetTranscriber loading = new();
        loading.StatusChanged += status => StatusChanged?.Invoke(status);
        parakeet = loading;
        loading.Prepare(new VoiceSettings());
    }

    public void Prepare(VoiceSettings voiceSettings) => parakeet?.Prepare(voiceSettings);

    public ILiveTranscription? BeginLiveTranscription() => parakeet?.BeginLiveTranscription() ?? pushToTalkTranscriber.BeginLiveTranscription();

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) =>
        parakeet is { IsReady: true } loaded ? loaded.TranscribeAsync(samples, cancellationToken) : pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);

    public void Dispose() => parakeet?.Dispose(); // The push-to-talk transcriber belongs to the app.
}
