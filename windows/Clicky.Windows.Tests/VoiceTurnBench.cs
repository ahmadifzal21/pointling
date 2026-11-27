using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in (CLICKY_BENCH=1): times every phase of real voice turns, press to done, with the app's own parts wired as App does:
/// the real microphone device (its open time and 50 ms buffer cadence), Foundry live transcription, screen capture with the
/// answer prestarted at the press, the real Claude / Codex CLI, the overlay's pointing and Kokoro speech (audible).
/// Only the microphone's samples are replaced, by a question from Windows' offline synthesizer, so no one has to talk.
/// The real screen is captured and sent to the backend, like any question. CLICKY_BENCH_CONFIGS: "claude,codex".
/// Writes windows/bench/results/voice-*.md.
/// </summary>
public sealed class VoiceTurnBench
{
    private static readonly string[] Questions =
    [
        "Where is the start button?",
        "How do I change my display resolution?",
        "What is this window for?",
        "Where do I close this window?",
        "Explain what this window is for and how I should use it" // Complex (E12 T12.5): with the claude config it goes to Codex.
    ];

    private sealed record BenchConfig(string Name, ChatBackendKind Kind, ChatBackendKind? Complex, bool SaysFillers = true);

    private static readonly BenchConfig[] AllConfigs =
    [
        // App defaults: Answer = Claude (Sonnet, low effort, one session kept across turns), complex questions to Codex
        // (gpt-6-luna, low; both prestarted at the press). "codex" answers everything with Codex, so it routes nothing.
        new("claude", ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli),
        new("claude-no-filler", ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli, SaysFillers: false), // To compare.
        new("codex", ChatBackendKind.CodexCli, null)
    ];

    private sealed record TurnRow(string Config, int Turn, string Mic, double UiBlockedMs, double ListeningSetMs, double ListeningPaintedMs,
        double MicRecordingMs, double FirstBufferMs, double HoldSeconds, IReadOnlyDictionary<string, double> FromRelease, string Transcript, string Route, string AnsweredBy, FirstClauseTiming.Result? FirstClause, string KokoroFirstSound);

    private static int CountKokoroTokens(string text) =>
        KokoroSharp.Processing.Tokenizer.Tokenize(text, KokoroSharp.Core.KokoroLangCodeHelper.GetLangCode(KokoroSharp.KokoroVoiceManager.GetVoice(KokoroLocalSpeaker.DefaultVoiceName))).Length;

    /// <summary>Passes everything through, and records each streamed text piece (step B of the Kokoro first-sound plan).</summary>
    private sealed class TextPieceRecordingBackend(ICompanionChatBackend inner, Action<string> recordTextPiece) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => inner.BackendKind;
        public string DisplayName => inner.DisplayName;
        public void Shutdown() => inner.Shutdown();
        public void Prestart(string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots) => inner.Prestart(systemPrompt, screenshots);
        public void DiscardPrestarted() => inner.DiscardPrestarted();

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken, Action<string>? onTextDelta = null) =>
            inner.GetResponseTextAsync(companionChatRequest, cancellationToken, onTextDelta is null ? null : delta =>
            {
                recordTextPiece(delta);
                onTextDelta(delta);
            });
    }

    [Fact]
    public void MeasureEveryPhaseOfAVoiceTurn()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_BENCH") is not { Length: > 0 }) return;
        string? configFilter = Environment.GetEnvironmentVariable("CLICKY_BENCH_CONFIGS");
        BenchConfig[] configs = configFilter is { Length: > 0 }
            ? AllConfigs.Where(config => configFilter.Split(',').Contains(config.Name)).ToArray()
            : AllConfigs;
        float[][] spokenQuestions = Questions.Select(VoiceTestAudio.Synthesize).ToArray();

        TimestampedConsole console = new(Console.Out);
        TextWriter originalConsole = Console.Out;
        Console.SetOut(console);
        TextWriterTraceListener traceListener = new(console); // The turn timing line is a Trace line (the app's log file).
        Trace.Listeners.Add(traceListener);
        bool logTextBefore = ClickyLogFile.LogText;
        ClickyLogFile.LogText = true; // The report shows what was heard (its synthetic questions, not anyone's speech).
        List<TurnRow> rows = [];
        List<double> foundrySessionStartMs = [];
        try
        {
            StaTestThread.Run(() => RunTurns(configs, spokenQuestions, console, rows, foundrySessionStartMs));
        }
        finally
        {
            ClickyLogFile.LogText = logTextBefore;
            Trace.Listeners.Remove(traceListener);
            Console.SetOut(originalConsole);
        }

        string report = BuildReport(rows, foundrySessionStartMs);
        Console.WriteLine(report);
        string resultsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "results"));
        Directory.CreateDirectory(resultsFolder);
        File.WriteAllText(Path.Combine(resultsFolder, $"voice-{DateTime.Now:yyyyMMdd-HHmm}.md"), report);
    }

    private static void RunTurns(BenchConfig[] configs, float[][] spokenQuestions, TimestampedConsole console, List<TurnRow> rows,
        List<double> foundrySessionStartMs)
    {
        VoiceSettings voiceSettings = new();
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        using ISpeechToTextTranscriber transcriber = SpeechToTextTranscriberFactory.Create(voiceSettings);
        using KokoroLocalSpeaker speaker = new() { PrerenderedLines = SpokenFillers.Phrases }; // As App builds it.
        transcriber.Prepare(voiceSettings);
        speaker.Prepare(voiceSettings);
        WaitForLine(console, line => line.Contains("Foundry Local") && line.Contains("loaded and warmed up"), TimeSpan.FromMinutes(5));
        WaitForLine(console, line => line.Contains("Kokoro loaded and warmed up"), TimeSpan.FromMinutes(5));

        // The Foundry streaming session the press creates, on its own.
        for (int sample = 0; sample < 20; sample++)
        {
            Stopwatch sessionStopwatch = Stopwatch.StartNew();
            ILiveTranscription? liveTranscription = transcriber.BeginLiveTranscription();
            foundrySessionStartMs.Add(sessionStopwatch.Elapsed.TotalMilliseconds);
            liveTranscription?.Dispose();
        }

        SpeechSource speechSource = new();
        foreach (BenchConfig config in configs)
        {
            Stopwatch clock = Stopwatch.StartNew();
            double listeningSetAt = double.NaN;
            void RecordListening(bool isVisible, CompanionVoiceState voiceState)
            {
                if (voiceState == CompanionVoiceState.Listening && double.IsNaN(listeningSetAt)) listeningSetAt = clock.Elapsed.TotalMilliseconds;
            }
            cursorOverlayManager.CompanionStatusChanged += RecordListening;

            CompanionInteractionStateMachine stateMachine = new(cursorOverlayManager.SetVoiceState);
            List<(double Ms, string Delta)> textPieces = [];
            void RecordTextPiece(string delta) { lock (textPieces) textPieces.Add((clock.Elapsed.TotalMilliseconds, delta)); }
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = config.Kind, Fallback = null, Complex = config.Complex },
                [new TextPieceRecordingBackend(new ClaudeCodeCliChatBackend(() => new ClaudeCodeCliBackendSettings()), RecordTextPiece),
                 new TextPieceRecordingBackend(new CodexCliChatBackend(() => new CodexCliBackendSettings()), RecordTextPiece)],
                RoutingEmbeddingClassifier.GetOrStartLoading); // As CreateRouter wires it.
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                stateMachine, speaker) { GetWaitingPhraseDelay = () => config.SaysFillers ? TimeSpan.FromSeconds(2) : null };
            using MicrophoneRecorder recorder = new(() => new SpeechInjectingWaveIn(speechSource), MicrophoneRecorder.GetDefaultInputDeviceCount)
            {
                KeepOpenAfterRecording = TimeSpan.FromMinutes(2) // The app's default warm window.
            };
            double firstBufferAt = double.NaN;
            recorder.SamplesRecorded += _ => { if (double.IsNaN(firstBufferAt)) firstBufferAt = clock.Elapsed.TotalMilliseconds; };
            PushToTalkDictation dictation = new(cursorOverlayManager, transcriber, _ => { }, Dispatcher.CurrentDispatcher, recorder, stateMachine,
                answerTranscriptAsync: (transcript, turnId, cancellationToken) => runner.AnswerAsync(transcript, callerCancellationToken: cancellationToken,
                    turnId: turnId, screenCapturesTask: runner.TakeCaptureFromPress()),
                turnEventLog: runner.TurnEventLog, onReleaseWithoutQuestion: runner.DiscardPrestartedAnswer);

            StaTestThread.WaitFor(StartupWarmUp.RunAsync(cursorOverlayManager, displayMonitorCatalog, recorder)); // As App does at startup.
            for (int turn = 0; turn < spokenQuestions.Length; turn++)
            {
                StaTestThread.WaitFor(Task.Delay(TimeSpan.FromSeconds(3))); // A pause between questions, inside the warm window.
                bool isWarm = recorder.IsDeviceOpen;
                listeningSetAt = double.NaN;
                firstBufferAt = double.NaN;
                double listeningPaintedAt = double.NaN;
                int linesBefore = console.Lines.Count;

                clock.Restart();
                lock (textPieces) textPieces.Clear();
                runner.InterruptCurrentAnswer();
                speechSource.Begin(spokenQuestions[turn]);
                Task press = dictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
                runner.CaptureOnPress();
                double uiBlockedMs = clock.Elapsed.TotalMilliseconds;
                // Runs after the dispatcher's render pass that follows the Listening state.
                Dispatcher.CurrentDispatcher.InvokeAsync(() => listeningPaintedAt = clock.Elapsed.TotalMilliseconds, DispatcherPriority.Loaded);
                StaTestThread.WaitFor(press);
                double micRecordingAt = clock.Elapsed.TotalMilliseconds;

                // Hold for the spoken question plus a natural 0.3 s, counted from the first buffer (the bench's "user" starts talking then).
                while (double.IsNaN(firstBufferAt)) StaTestThread.WaitFor(Task.Delay(5));
                double speechSeconds = spokenQuestions[turn].Length / (double)SpeechClip.SampleRateHertz;
                double releaseAt = firstBufferAt + (speechSeconds + 0.3) * 1000;
                StaTestThread.WaitFor(Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, releaseAt - clock.Elapsed.TotalMilliseconds))));
                double holdSeconds = clock.Elapsed.TotalSeconds;
                StaTestThread.WaitFor(dictation.HandleShortcutTransition(PushToTalkShortcutTransition.Released));
                string timingLine = WaitForLine(console, line => line.Contains(" timing from release:"), TimeSpan.FromSeconds(120), linesBefore);
                string transcript = console.Lines.Skip(linesBefore).Select(line => Regex.Match(line, "Transcribed .*?: \"(.*)\"")).FirstOrDefault(match => match.Success)?.Groups[1].Value ?? "";

                string answeredBy = console.Lines.Skip(linesBefore).Select(line => Regex.Match(line, @"Question answered by (\w+)"))
                    .FirstOrDefault(match => match.Success)?.Groups[1].Value ?? "?";
                string route = console.Lines.Skip(linesBefore).Select(line => Regex.Match(line, @"Route: (\w+ \(.*?\))"))
                    .FirstOrDefault(match => match.Success)?.Groups[1].Value ?? "–";
                Dictionary<string, double> fromRelease = Regex.Matches(timingLine, @"([a-z ]+?) ([\d.]+) s")
                    .ToDictionary(match => match.Groups[1].Value.Trim(), match => double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
                FirstClauseTiming.Result? firstClause;
                lock (textPieces)
                    firstClause = FirstClauseTiming.Analyze([.. textPieces.Select(piece => (piece.Ms - holdSeconds * 1000, piece.Delta))], CountKokoroTokens);
                rows.Add(new TurnRow(config.Name, turn + 1, isWarm ? "warm" : "cold", uiBlockedMs, listeningSetAt, listeningPaintedAt,
                    micRecordingAt, firstBufferAt, holdSeconds, fromRelease, transcript, route, answeredBy, firstClause,
                    console.Lines.Skip(linesBefore).Select(line => Regex.Match(line, @"Kokoro first sound after (\d+) ms .*synth (\d+) for (\d+) tokens"))
                        .FirstOrDefault(match => match.Success) is { } kokoro ? $"{kokoro.Groups[1].Value} ({kokoro.Groups[2].Value} synth, {kokoro.Groups[3].Value} tok)" : "–"));
                StaTestThread.WaitFor(Task.Delay(TimeSpan.FromSeconds(1))); // Let the pointer settle and hide before the next press.
            }

            cursorOverlayManager.CompanionStatusChanged -= RecordListening;
            runner.Shutdown();
        }
    }

    private static string BuildReport(List<TurnRow> rows, List<double> foundrySessionStartMs)
    {
        static string Ms(double value) => double.IsNaN(value) ? "–" : $"{value:F0}";
        static string Sec(IReadOnlyDictionary<string, double> stages, string stage) => stages.TryGetValue(stage, out double value) ? $"{value:F2}" : "–";
        StringBuilder report = new();
        report.AppendLine($"# Voice turn bench {DateTime.Now:yyyy-MM-dd HH:mm}").AppendLine();
        List<double> sessionStarts = foundrySessionStartMs.Order().ToList();
        if (sessionStarts.Count > 0)
            report.AppendLine($"Foundry streaming session start (BeginLiveTranscription on its own, {sessionStarts.Count} runs): median {sessionStarts[sessionStarts.Count / 2]:F1} ms, max {sessionStarts[^1]:F1} ms.").AppendLine();
        report.AppendLine("Press columns are ms from the key press; release columns are seconds from the release.").AppendLine();
        report.AppendLine("| Config | Turn | Mic | UI busy | Listening set | Listening painted | Mic recording | First buffer | Hold s | Transcript | Capture | First text | Answer | First sound | Pointed | Done | Heard | Route | Answered by |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (TurnRow row in rows)
        {
            report.AppendLine($"| {row.Config} | {row.Turn} | {row.Mic} | {Ms(row.UiBlockedMs)} | {Ms(row.ListeningSetMs)} | {Ms(row.ListeningPaintedMs)} | " +
                $"{Ms(row.MicRecordingMs)} | {Ms(row.FirstBufferMs)} | {row.HoldSeconds:F2} | {Sec(row.FromRelease, "transcript")} | {Sec(row.FromRelease, "capture")} | " +
                $"{Sec(row.FromRelease, "first text")} | {Sec(row.FromRelease, "answer")} | {Sec(row.FromRelease, "first sound")} | " +
                $"{Sec(row.FromRelease, "pointed")} | {Sec(row.FromRelease, "done")} | {row.Transcript} | {row.Route} | {row.AnsweredBy} |");
        }

        report.AppendLine().AppendLine("## First say line: from arriving to being heard (Kokoro first-sound plan, steps B and 1–2)").AppendLine();
        report.AppendLine("Seconds from release. Arrived = the line's closing \") reached the backend callback; queued = handed to the speaker on " +
                          $"the UI thread; Kokoro = its own first-sound ms (synth ms, tokens). Clause saving = how much earlier a first clause " +
                          $"(≥ {FirstClauseTiming.MinClauseTokens} tokens, forced at {FirstClauseTiming.ForcedCutTokens}) was complete.").AppendLine();
        report.AppendLine("| Config | Turn | Answered by | First text | Arrived | Queued | Filler | First sound | Answer heard | Arrived→heard | Kokoro ms | Clause saving | Line |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (TurnRow row in rows)
        {
            double queued = row.FromRelease.GetValueOrDefault("first line", double.NaN), sound = row.FromRelease.GetValueOrDefault("first sound", double.NaN);
            double filler = row.FromRelease.GetValueOrDefault("filler", double.NaN), heard = row.FromRelease.GetValueOrDefault("answer heard", sound);
            string fillerText = double.IsNaN(filler) ? "–" : $"{filler:F2}";
            if (row.FirstClause is not { } clause)
            {
                report.AppendLine($"| {row.Config} | {row.Turn} | {row.AnsweredBy} | – | – | {queued:F2} | {fillerText} | {sound:F2} | {heard:F2} | – | {row.KokoroFirstSound} | – | no say line |");
                continue;
            }
            double arrived = clause.LineMs / 1000;
            report.AppendLine($"| {row.Config} | {row.Turn} | {row.AnsweredBy} | {clause.FirstTextMs / 1000:F2} | {arrived:F2} | {queued:F2} | " +
                $"{fillerText} | {sound:F2} | {heard:F2} | {heard - arrived:F2} | {row.KokoroFirstSound} | {(clause.LineMs - clause.ClauseMs) / 1000:F2} | {clause.Line} |");
        }

        return report.ToString();
    }

    private static string WaitForLine(TimestampedConsole console, Func<string, bool> isMatch, TimeSpan timeout, int fromLine = 0)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (true)
        {
            if (console.Lines.Skip(fromLine).FirstOrDefault(isMatch) is { } line) return line;
            Assert.True(waited.Elapsed < timeout, "Timed out waiting for a log line.");
            StaTestThread.WaitFor(Task.Delay(50));
        }
    }

    /// <summary>The question the bench "speaks": handed out in microphone-sized pieces from the press on, then silence.</summary>
    private sealed class SpeechSource
    {
        private readonly object sourceLock = new();
        private float[] speech = [];
        private int position;

        public void Begin(float[] spokenQuestion)
        {
            lock (sourceLock) (speech, position) = (spokenQuestion, 0);
        }

        public void Fill(byte[] buffer, int byteCount)
        {
            lock (sourceLock)
            {
                for (int sampleIndex = 0; sampleIndex < byteCount / 2; sampleIndex++)
                {
                    short sample = position < speech.Length ? (short)(speech[position++] * 32767) : (short)0;
                    buffer[sampleIndex * 2] = (byte)sample;
                    buffer[sampleIndex * 2 + 1] = (byte)(sample >> 8);
                }
            }
        }
    }

    /// <summary>The real default microphone (open time, buffer timing), with its samples swapped for the bench's question.</summary>
    private sealed class SpeechInjectingWaveIn : IWaveIn
    {
        private readonly IWaveIn device = MicrophoneRecorder.CreateDefaultMicrophoneWaveIn();

        public SpeechInjectingWaveIn(SpeechSource speechSource)
        {
            device.DataAvailable += (_, waveInEventArgs) =>
            {
                speechSource.Fill(waveInEventArgs.Buffer, waveInEventArgs.BytesRecorded);
                DataAvailable?.Invoke(this, waveInEventArgs);
            };
            device.RecordingStopped += (_, stoppedEventArgs) => RecordingStopped?.Invoke(this, stoppedEventArgs);
        }

        public WaveFormat WaveFormat { get => device.WaveFormat; set => device.WaveFormat = value; }
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public void StartRecording() => device.StartRecording();
        public void StopRecording() => device.StopRecording();
        public void Dispose() => device.Dispose();
    }

    /// <summary>Keeps every line the app writes (its own timing lines) and still shows them.</summary>
    private sealed class TimestampedConsole(TextWriter forwardTo) : TextWriter
    {
        private readonly List<string> lines = [];
        private readonly StringBuilder currentLine = new();
        public override Encoding Encoding => Encoding.UTF8;

        public IReadOnlyList<string> Lines
        {
            get { lock (lines) return lines.ToList(); }
        }

        public override void Write(char value)
        {
            lock (lines)
            {
                if (value == '\n')
                {
                    lines.Add(currentLine.ToString().TrimEnd('\r'));
                    currentLine.Clear();
                }
                else currentLine.Append(value);
            }
            forwardTo.Write(value);
        }
    }
}
