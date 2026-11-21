using System.Diagnostics;
using System.IO;
using System.Text;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>Parakeet's decode loop, pause cuts and piece merging with fakes, plus an opt-in run and bench of the real model.</summary>
public sealed class ParakeetTranscriberTests(ITestOutputHelper output)
{
    private const int Blank = 9;

    [Fact]
    public void GreedyDecode_KeepsTokens_SkipsFrames_AndMovesTheStateOnlyOnATokenOrBlank()
    {
        // frame 0: token 1 (stay), token 2 skipping 2 frames; frame 2: blank; frame 3: token 3 skipping 1; frame 4 is past the end.
        Queue<(int Token, int Duration)> script = new([(1, 0), (2, 2), (Blank, 0), (3, 1)]);
        List<(int Frame, int PreviousToken, int State)> calls = [];

        List<(int Token, int Frame)> tokens = ParakeetTdtModel.DecodeGreedy(4, Blank, 0, (frame, previousToken, state) =>
        {
            calls.Add((frame, previousToken, state));
            (int token, int duration) = script.Dequeue();
            return (token, duration, state + 1);
        });

        Assert.Equal([(1, 0), (2, 0), (3, 3)], tokens);
        // The state counts kept tokens only: the blank at frame 2 didn't move it.
        Assert.Equal([(0, Blank, 0), (0, 1, 1), (2, 2, 2), (3, 2, 2)], calls);
    }

    [Fact]
    public void GreedyDecode_MovesOnAfterTenTokensOnOneFrame()
    {
        List<(int Token, int Frame)> tokens = ParakeetTdtModel.DecodeGreedy(2, Blank, 0, (frame, _, state) => (frame == 0 ? 5 : Blank, 0, state));

        Assert.Equal(10, tokens.Count);
        Assert.All(tokens, token => Assert.Equal(0, token.Frame));
    }

    [Fact]
    public void Pieces_JoinIntoWords_WithoutSpacesBeforePunctuation()
    {
        string[] vocabulary = ParakeetTdtModel.ReadVocabulary(["<unk> 0", "▁Hel 1", "lo 2", ", 3", "▁world 4", ". 5"]);

        Assert.Equal(" Hel", vocabulary[1]);
        Assert.Equal("Hello, world.", ParakeetTdtModel.JoinPieces([vocabulary[1], vocabulary[2], vocabulary[3], vocabulary[4], vocabulary[5]]));
    }

    [Fact]
    public void WordEndingsAndLatePunctuation_BelongToTheWordBefore()
    {
        List<(string Word, int Frame)> words = ParakeetTdtModel.GroupWords([(" yester", 3), ("day", 4), (".", 9), (" And", 12), (",", 13)]);

        Assert.Equal([("yesterday.", 3), ("And,", 12)], words);
    }

    [Fact]
    public void Cut_FallsInTheMiddleOfAPauseAfterSpeech()
    {
        float quiet = ParakeetLiveTranscription.QuietLoudness(0.001f);
        List<float> loudness = [.. Frames(30, 0.1f), .. Frames(ParakeetLiveTranscription.PauseFrames - 1, 0.001f)];

        Assert.Null(ParakeetLiveTranscription.FindCut(loudness, 0, quiet)); // The pause isn't long enough yet.
        loudness.Add(0.001f);
        Assert.Equal(30 + ParakeetLiveTranscription.PauseFrames / 2, ParakeetLiveTranscription.FindCut(loudness, 0, quiet));
    }

    [Fact]
    public void Cut_NeedsSpeechBeforeAPause_AndForcesOneInALongRunOn()
    {
        float quiet = ParakeetLiveTranscription.QuietLoudness(0.001f);
        // A cough before the pause isn't a phrase.
        Assert.Null(ParakeetLiveTranscription.FindCut([.. Frames(5, 0.1f), .. Frames(40, 0.001f)], 0, quiet));

        // 20 s of talk with no pause: cut at its quietest moment in the last 2 s.
        List<float> runOn = [.. Frames(ParakeetLiveTranscription.MaxPieceFrames, 0.1f)];
        runOn[^30] = 0.02f;
        Assert.Equal(runOn.Count - 30, ParakeetLiveTranscription.FindCut(runOn, 0, quiet));

        // 20 s of room noise is dropped whole.
        Assert.Equal(ParakeetLiveTranscription.MaxPieceFrames,
            ParakeetLiveTranscription.FindCut([.. Frames(ParakeetLiveTranscription.MaxPieceFrames, 0.002f)], 0, quiet));
    }

    [Fact]
    public void Merge_AddsNewWords_AndTakesTheContextsPunctuationForTheLastWord()
    {
        List<string> words = ["I", "went", "to", "the", "store."];

        Assert.True(ParakeetLiveTranscription.MergePiece(words, "to the store", "and bought milk."));
        Assert.Equal("I went to the store and bought milk.", string.Join(" ", words));

        // A context that doesn't end on the same word changes nothing before the new words.
        Assert.True(ParakeetLiveTranscription.MergePiece(words, "something else", "Then home."));
        Assert.Equal("I went to the store and bought milk. Then home.", string.Join(" ", words));
        Assert.False(ParakeetLiveTranscription.MergePiece(words, "home.", ""));
    }

    [Fact]
    public void Merge_AddsWordsTheContextHeardBeforeTheCut()
    {
        List<string> words = ["staying", "with", "me", "until", "the"];

        ParakeetLiveTranscription.MergePiece(words, "with me until the press", "announces that Troy is on the team.");

        Assert.Equal("staying with me until the press announces that Troy is on the team.", string.Join(" ", words));
    }

    [Fact]
    public void Merge_DropsWordsRepeatedAcrossTheCut()
    {
        List<string> words = ["Do", "you", "understand", "the", "questions", "that", "I"];

        ParakeetLiveTranscription.MergePiece(words, "", "That I have.");
        Assert.Equal("Do you understand the questions that I have.", string.Join(" ", words));

        // One repeated word can be meant.
        ParakeetLiveTranscription.MergePiece(words, "", "have to go.");
        Assert.Equal("Do you understand the questions that I have. have to go.", string.Join(" ", words));
    }

    [Fact]
    public async Task DictationSpeechToText_UsesThePushToTalkModel_UntilParakeetIsWanted()
    {
        RecordingTranscriber pushToTalk = new();
        using DictationSpeechToText dictation = new(pushToTalk);

        Assert.Equal("push-to-talk", await dictation.TranscribeAsync([], CancellationToken.None));
        Assert.Same(pushToTalk.Live, dictation.BeginLiveTranscription());
    }

    private sealed class RecordingTranscriber : ISpeechToTextTranscriber
    {
        public ILiveTranscription Live { get; } = new NoLive();
        public event Action<string>? StatusChanged { add { } remove { } }
        public void Prepare(VoiceSettings voiceSettings) { }
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) => Task.FromResult("push-to-talk");
        public ILiveTranscription? BeginLiveTranscription() => Live;
        public void Dispose() { }

        private sealed class NoLive : ILiveTranscription
        {
            public void Append(float[] samples) { }
            public Task<string> FinishAsync(CancellationToken cancellationToken) => Task.FromResult("");
            public void Dispose() { }
        }
    }

    private static IEnumerable<float> Frames(int count, float loudness) => Enumerable.Repeat(loudness, count);

    /// <summary>
    /// Opt-in: downloads (~670 MB, once) and loads the real model, transcribes the JFK clip whole and fed live (50 ms buffers at
    /// real-time pace, like the microphone), and times the text after the end. With .wav files (any rate) and same-named .txt
    /// references in windows/bench/dictation/audio, it also scores word errors for Parakeet and Nemotron, live as dictation
    /// runs, into windows/bench/results/dictation-speech-*.md. Run with
    /// <c>$env:CLICKY_LIVE_PARAKEET=1; dotnet test --filter FullyQualifiedName~RealParakeet --logger "console;verbosity=detailed"</c>.
    /// </summary>
    [Fact]
    public async Task RealParakeet_TranscribesSpeechWholeAndLive()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_PARAKEET") != "1") return;
        StringWriter pieceLog = new();
        TextWriter consoleOut = Console.Out;
        Console.SetOut(pieceLog);
        DictationPolish.LogText = true; // The pieces' words, for the report.
        try { await MeasureAsync(pieceLog); }
        finally
        {
            DictationPolish.LogText = false;
            Console.SetOut(consoleOut);
            output.WriteLine(pieceLog.ToString());
        }
    }

    private async Task MeasureAsync(StringWriter pieceLog)
    {
        using ParakeetTranscriber parakeet = new();
        await WaitUntilReadyAsync(parakeet, parakeet.Prepare);

        float[] jfk = await LiveWhisperTranscriptionTests.DownloadJfkSampleAsync();
        Stopwatch wholeClock = Stopwatch.StartNew();
        string whole = await parakeet.TranscribeAsync(jfk, CancellationToken.None);
        output.WriteLine($"whole: {jfk.Length / 16000.0:0.0} s in {wholeClock.ElapsedMilliseconds} ms: {whole}");
        (string live, long finishMs) = await FeedLiveAsync(parakeet.BeginLiveTranscription()!, jfk);
        output.WriteLine($"live: text {finishMs} ms after the end: {live}");
        Assert.Contains("ask not what your country can do for you", whole, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ask not what your country can do for you", live, StringComparison.OrdinalIgnoreCase);
        // Audio that starts right on speech, as a dictation piece can: the first words must not be dropped.
        string fromMidSpeech = await parakeet.TranscribeAsync(jfk[(int)(3.4 * 16000)..], CancellationToken.None);
        output.WriteLine($"from 3.4 s: {fromMidSpeech}");
        Assert.Contains("not what your country", fromMidSpeech, StringComparison.OrdinalIgnoreCase);

        string audioFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "dictation", "audio"));
        string[] clips = Directory.Exists(audioFolder) ? Directory.GetFiles(audioFolder, "*.wav") : [];
        if (clips.Length == 0) return;
        using FoundryLocalTranscriber nemotron = new(() => { });
        await WaitUntilReadyAsync(nemotron, nemotron.Prepare);
        StringBuilder report = new StringBuilder("| Clip | Seconds | Nemotron errors | Nemotron ms after end | Parakeet errors | Parakeet ms after end |\n|---|---|---|---|---|---|\n");
        StringBuilder texts = new();
        (double Words, double NemotronErrors, double ParakeetErrors) totals = (0, 0, 0);
        foreach (string clip in clips)
        {
            float[] samples = ReadAs16KhzMono(clip);
            string reference = File.Exists(Path.ChangeExtension(clip, ".txt")) ? File.ReadAllText(Path.ChangeExtension(clip, ".txt")) : "";
            (string nemotronText, long nemotronMs) = await FeedLiveAsync(nemotron.BeginLiveTranscription()!, samples);
            (string parakeetText, long parakeetMs) = await FeedLiveAsync(parakeet.BeginLiveTranscription()!, samples);
            string parakeetWhole = await parakeet.TranscribeAsync(samples, CancellationToken.None);
            int referenceWords = NormalizedWords(reference).Length;
            int nemotronErrors = WordErrors(reference, nemotronText), parakeetErrors = WordErrors(reference, parakeetText);
            totals = (totals.Words + referenceWords, totals.NemotronErrors + nemotronErrors, totals.ParakeetErrors + parakeetErrors);
            report.AppendLine($"| {Path.GetFileName(clip)} | {samples.Length / 16000.0:0.0} | {nemotronErrors}/{referenceWords} | {nemotronMs} | {parakeetErrors}/{referenceWords} | {parakeetMs} |");
            texts.AppendLine($"- **{Path.GetFileName(clip)}**\n  - reference: {reference.Trim()}\n  - Nemotron: {nemotronText}\n  - Parakeet: {parakeetText}\n  - Parakeet, whole clip at once: {parakeetWhole}");
        }
        report.AppendLine($"\nWord error rate: Nemotron {totals.NemotronErrors / Math.Max(1, totals.Words):P1}, Parakeet {totals.ParakeetErrors / Math.Max(1, totals.Words):P1}.\n\n{texts}");
        string resultsFolder = Path.Combine(audioFolder, "..", "..", "results");
        string reportPath = Path.Combine(resultsFolder, $"dictation-speech-{DateTime.Now:yyyyMMdd-HHmm}.md");
        File.WriteAllText(reportPath, $"# Dictation speech models, {DateTime.Now:d MMM yyyy}\n\n{report}");
        output.WriteLine(report.ToString());
    }

    private static async Task WaitUntilReadyAsync(ISpeechToTextTranscriber transcriber, Action<VoiceSettings> prepare)
    {
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        transcriber.StatusChanged += status =>
        {
            if (status.EndsWith("ready.")) ready.TrySetResult();
            if (status.Contains("failed")) ready.TrySetException(new Exception(status));
        };
        prepare(new VoiceSettings());
        await ready.Task.WaitAsync(TimeSpan.FromMinutes(30));
    }

    /// <summary>Feeds 50 ms buffers at real-time pace, like the microphone; returns the text and how long after the end it came.</summary>
    private static async Task<(string Text, long MillisecondsAfterEnd)> FeedLiveAsync(ILiveTranscription liveTranscription, float[] samples)
    {
        using (liveTranscription)
        {
            Stopwatch feedClock = Stopwatch.StartNew();
            for (int offset = 0, index = 0; offset < samples.Length; offset += 800, index++)
            {
                while (feedClock.Elapsed.TotalSeconds < index * 0.05) await Task.Delay(1);
                liveTranscription.Append(samples[offset..Math.Min(samples.Length, offset + 800)]);
            }
            Stopwatch finishClock = Stopwatch.StartNew();
            string text = await liveTranscription.FinishAsync(CancellationToken.None);
            return (text, finishClock.ElapsedMilliseconds);
        }
    }

    private static float[] ReadAs16KhzMono(string wavePath)
    {
        using WaveFileReader reader = new(wavePath);
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = samples.ToMono();
        if (samples.WaveFormat.SampleRate != 16000) samples = new WdlResamplingSampleProvider(samples, 16000);
        List<float> all = [];
        float[] buffer = new float[16000];
        int read;
        while ((read = samples.Read(buffer, 0, buffer.Length)) > 0) all.AddRange(buffer.Take(read));
        return [.. all];
    }

    private static string[] NormalizedWords(string text) =>
        new string(text.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) || character == '\'' ? character : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Word-level edit distance (substitutions + insertions + deletions), ignoring case and punctuation.</summary>
    private static int WordErrors(string reference, string heard)
    {
        string[] expected = NormalizedWords(reference), actual = NormalizedWords(heard);
        int[] previous = Enumerable.Range(0, actual.Length + 1).ToArray();
        for (int row = 1; row <= expected.Length; row++)
        {
            int[] current = new int[actual.Length + 1];
            current[0] = row;
            for (int column = 1; column <= actual.Length; column++)
                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + (expected[row - 1] == actual[column - 1] ? 0 : 1));
            previous = current;
        }
        return previous[actual.Length];
    }
}
