using System.Diagnostics;
using System.IO;
using System.Text;
using Clicky.Windows.Configuration;
using Clicky.Windows.Logging;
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
        ClickyLogFile.LogText = true; // The pieces' words, for the report.
        try { await MeasureAsync(pieceLog); }
        finally
        {
            ClickyLogFile.LogText = false;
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

    /// <summary>
    /// Opt-in experiment: is Parakeet usable word by word if the audio heard so far is decoded again every 0.5 s? A word is
    /// typed once two passes in a row agree on it (it can't be taken back after that). Against Nemotron and the pause cuts, it
    /// reports words on screen over time, ms per pass, CPU cores busy, words that changed after being typed, and word errors.
    /// The passes run one after another on a simulated clock (a pass starts when the last ends, at least 0.5 s later), so the
    /// times are what one decoder thread would give. Clips: .wav + .txt in CLICKY_DICTATION_AUDIO. Run with
    /// <c>$env:CLICKY_LIVE_PARAKEET_REDECODE=1; $env:CLICKY_DICTATION_AUDIO="..."; dotnet test --filter FullyQualifiedName~RealParakeet_Redecoded --logger "console;verbosity=detailed"</c>.
    /// </summary>
    [Fact]
    public async Task RealParakeet_RedecodedEveryHalfSecond()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_PARAKEET_REDECODE") != "1") return;
        string audioFolder = Environment.GetEnvironmentVariable("CLICKY_DICTATION_AUDIO") ?? "";
        string[] clips = Directory.Exists(audioFolder) ? Directory.GetFiles(audioFolder, "*.wav") : [];
        Assert.NotEmpty(clips);

        using ParakeetTranscriber parakeet = new();
        await WaitUntilReadyAsync(parakeet, parakeet.Prepare);
        using FoundryLocalTranscriber nemotron = new(() => { });
        await WaitUntilReadyAsync(nemotron, nemotron.Prepare);
        await parakeet.TranscribeAsync(ReadAs16KhzMono(clips[0])[..32000], CancellationToken.None); // Warm-up.

        StringBuilder summary = new("| Clip | s | Errors: Nemotron / Parakeet pauses / re-decode | ms after end: same | Re-decode ms per pass (median / last) | Cores busy in a pass | Decoder busy while talking | Typed words changed later |\n|---|---|---|---|---|---|---|---|\n");
        StringBuilder curves = new(), texts = new();
        foreach (string clip in clips)
        {
            float[] samples = ReadAs16KhzMono(clip);
            double seconds = samples.Length / 16000.0;
            string reference = File.ReadAllText(Path.ChangeExtension(clip, ".txt")).Trim();
            int referenceWords = NormalizedWords(reference).Length;
            var nemotronRun = await FeedLiveTimedAsync(nemotron.BeginLiveTranscription()!, samples);
            var pausesRun = await FeedLiveTimedAsync(parakeet.BeginLiveTranscription()!, samples);
            var redecode = await RedecodeAsync(parakeet, samples);

            long[] passMs = [.. redecode.PassMs.Order()];
            summary.AppendLine($"| {Path.GetFileName(clip)} | {seconds:0.0} | {WordErrors(reference, nemotronRun.Text)} / {WordErrors(reference, pausesRun.Text)} / {WordErrors(reference, redecode.Text)} of {referenceWords} | " +
                $"{nemotronRun.MsAfterEnd} / {pausesRun.MsAfterEnd} / {redecode.MsAfterEnd} | {passMs[passMs.Length / 2]} / {redecode.PassMs[^1]} | {redecode.CoresBusy:0.0} | {redecode.BusyWhileTalking:P0} | {redecode.ChangedAfterTyped} |");

            curves.AppendLine($"\n**{Path.GetFileName(clip)}**: words on screen (re-decode: typed + not yet sure); ~ marks the words spoken by then, assuming an even pace\n\n| s | ~spoken | Nemotron | Parakeet pauses | Re-decode typed | Re-decode shown |\n|---|---|---|---|---|---|");
            for (double at = 2; at < seconds + 2; at += 2)
                curves.AppendLine($"| {at:0} | {Math.Min(referenceWords, (int)(referenceWords * at / seconds))} | {WordsAt(nemotronRun.Timeline, at)} | {WordsAt(pausesRun.Timeline, at)} | " +
                    $"{WordsAt(redecode.Timeline.Select(point => (point.At, point.Typed)).ToList(), at)} | {WordsAt(redecode.Timeline.Select(point => (point.At, point.Shown)).ToList(), at)} |");
            texts.AppendLine($"- **{Path.GetFileName(clip)}**\n  - reference: {reference}\n  - Nemotron: {nemotronRun.Text}\n  - Parakeet pauses: {pausesRun.Text}\n  - Parakeet re-decode: {redecode.Text}");
        }

        string report = $"# Parakeet decoded again every 0.5 s, {DateTime.Now:d MMM yyyy}\n\nCPU: {Environment.ProcessorCount} logical cores. Simulated clock, one decoder.\n\n{summary}{curves}\n\n{texts}";
        string resultsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "results"));
        File.WriteAllText(Path.Combine(resultsFolder, $"parakeet-redecode-{DateTime.Now:yyyyMMdd-HHmm}.md"), report);
        output.WriteLine(report);
    }

    private sealed record RedecodeRun(string Text, long MsAfterEnd, List<long> PassMs, double CoresBusy, double BusyWhileTalking,
        int ChangedAfterTyped, List<(double At, int Typed, int Shown)> Timeline);

    private static async Task<RedecodeRun> RedecodeAsync(ParakeetTranscriber parakeet, float[] samples)
    {
        double seconds = samples.Length / 16000.0, start = 0.5, busyWhileTalking = 0;
        List<long> passMs = [];
        List<(double, int, int)> timeline = [];
        List<string> typed = [];
        HashSet<int> changed = [];
        string[] previous = [];
        TimeSpan cpu = TimeSpan.Zero, wall = TimeSpan.Zero;
        int changedAfterTyped = 0;
        while (true)
        {
            int end = Math.Min(samples.Length, (int)(start * 16000));
            TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            Stopwatch clock = Stopwatch.StartNew();
            string[] words = (await parakeet.TranscribeAsync(samples[..end], CancellationToken.None)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            clock.Stop();
            cpu += Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
            wall += clock.Elapsed;
            passMs.Add(clock.ElapsedMilliseconds);
            double finish = start + clock.Elapsed.TotalSeconds;
            if (start < seconds) busyWhileTalking += Math.Min(finish, seconds) - start;

            for (int index = 0; index < Math.Min(typed.Count, words.Length); index++)
                if (words[index] != typed[index] && changed.Add(index)) changedAfterTyped++; // Typed words stay, as in the notepad.
            if (end == samples.Length)
            {
                typed.AddRange(words.Skip(typed.Count)); // At the stop, the last pass's words are all typed.
                timeline.Add((finish, typed.Count, typed.Count));
                return new RedecodeRun(string.Join(' ', typed), (long)((finish - seconds) * 1000), passMs, cpu / wall,
                    busyWhileTalking / seconds, changedAfterTyped, timeline);
            }
            int agreed = 0;
            while (agreed < Math.Min(words.Length, previous.Length) && words[agreed] == previous[agreed]) agreed++;
            if (agreed > typed.Count) typed.AddRange(words[typed.Count..agreed]);
            timeline.Add((finish, typed.Count, Math.Max(typed.Count, words.Length)));
            previous = words;
            start = Math.Max(start + 0.5, finish);
            if (start > seconds) start = Math.Max(seconds, finish);
        }
    }

    private static int WordsAt(List<(double At, int Words)> timeline, double at) =>
        timeline.LastOrDefault(point => point.At <= at).Words;

    /// <summary><see cref="FeedLiveAsync"/>, also noting how many words were on screen and when.</summary>
    private static async Task<(string Text, long MsAfterEnd, List<(double At, int Words)> Timeline)> FeedLiveTimedAsync(ILiveTranscription liveTranscription, float[] samples)
    {
        List<(double, int)> timeline = [];
        Stopwatch since = Stopwatch.StartNew();
        liveTranscription.TextChanged += text => { lock (timeline) timeline.Add((since.Elapsed.TotalSeconds, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length)); };
        (string text, long msAfterEnd) = await FeedLiveAsync(liveTranscription, samples);
        lock (timeline) timeline.Add((samples.Length / 16000.0 + msAfterEnd / 1000.0, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
        return (text, msAfterEnd, timeline);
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
