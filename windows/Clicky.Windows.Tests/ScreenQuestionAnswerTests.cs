using Clicky.Windows.ScreenCapture;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// T8.2: the answer step the voice pipeline shares with the typed question — real capture and overlay, fake backend and
/// speaker (no CLIs, no audio). Checks the spoken text, the voice states and the bubble.
/// </summary>
public class ScreenQuestionAnswerTests
{
    internal sealed class FakeSpeaker : ITextToSpeechSpeaker
    {
        public List<string> SpokenTexts { get; } = [];
        public List<CompanionVoiceState> StatesWhileSpeaking { get; } = [];
        public Func<CompanionVoiceState>? ReadCurrentState { get; set; }
        public Action? OnSpeak { get; set; }
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action? SoundStarted;
        public void Prepare(VoiceSettings voiceSettings) { }

        public Task SpeakAsync(string text, CancellationToken cancellationToken)
        {
            SpokenTexts.Add(text);
            SoundStarted?.Invoke();
            OnSpeak?.Invoke();
            if (ReadCurrentState is not null) StatesWhileSpeaking.Add(ReadCurrentState());
            return Task.CompletedTask;
        }

        public List<string> LinesStarted { get; } = [];

        public async Task SpeakLinesAsync(System.Threading.Channels.ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(cancellationToken))
                {
                    SpokenTexts.Add(spokenLine.Text);
                    if (SpokenTexts.Count == 1) SoundStarted?.Invoke();
                    LinesStarted.Add(spokenLine.Text);
                    spokenLine.OnStarted?.Invoke();
                    OnSpeak?.Invoke();
                    if (ReadCurrentState is not null) StatesWhileSpeaking.Add(ReadCurrentState());
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public bool IsSpeaking => false;
        public int StopCount { get; private set; }
        public void StopSpeaking() => StopCount++;
        public void Dispose() { }
    }

    private sealed class FakeBackend(Func<CancellationToken, Task<string>> reply) : ICompanionChatBackend
    {
        public List<string> UserPrompts { get; } = [];
        public List<string> ImageLabels { get; } = [];
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "fake";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            UserPrompts.Add(companionChatRequest.UserPrompt);
            ImageLabels.AddRange(companionChatRequest.LabeledScreenshotImages.Select(image => image.ImageLabel));
            return reply(cancellationToken);
        }
    }

    private static void RunAnswer(Func<string> reply, Action<string, FakeSpeaker, FakeBackend, List<CompanionVoiceState>, CursorOverlayManager> check) =>
        RunAnswer(_ => Task.FromResult(reply()), (_, _) => { }, check);

    private static void RunAnswer(Func<CancellationToken, Task<string>> reply, Action<TypedScreenQuestionRunner, CompanionInteractionStateMachine> whileAnswering,
        Action<string, FakeSpeaker, FakeBackend, List<CompanionVoiceState>, CursorOverlayManager> check) =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            List<CompanionVoiceState> voiceStates = [];
            CompanionInteractionStateMachine stateMachine = new(voiceState => { voiceStates.Add(voiceState); cursorOverlayManager.SetVoiceState(voiceState); });
            FakeSpeaker speaker = new() { ReadCurrentState = () => stateMachine.CurrentState };
            FakeBackend backend = new(reply);
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                stateMachine, speaker);

            // As the voice pipeline does: the transcript arrives while Processing.
            stateMachine.Apply(CompanionInteractionTrigger.ShortcutPressed);
            stateMachine.Apply(CompanionInteractionTrigger.RecordingFinished);
            Task<string> answerTask = runner.AnswerAsync("where is the start button");
            whileAnswering(runner, stateMachine);
            StaTestThread.WaitFor(answerTask);
            check(answerTask.Result, speaker, backend, voiceStates, cursorOverlayManager);
        });

    [Fact]
    public void Reply_IsSpokenWithoutThePointTag_PointsAndEndsIdle() => RunAnswer(
        () => "it's down in the bottom left. [POINT:5,5:start button]",
        (bubbleText, speaker, backend, voiceStates, cursorOverlayManager) =>
        {
            Assert.Equal(["where is the start button"], backend.UserPrompts);
            Assert.Equal("it's down in the bottom left.", bubbleText);
            Assert.Equal(["it's down in the bottom left."], speaker.SpokenTexts);
            Assert.Equal([CompanionVoiceState.Responding], speaker.StatesWhileSpeaking);
            Assert.Equal([CompanionVoiceState.Listening, CompanionVoiceState.Processing, CompanionVoiceState.Responding, CompanionVoiceState.Idle],
                voiceStates);
            Assert.True(cursorOverlayManager.IsPointing);
            Assert.True(cursorOverlayManager.IsShowingResponse);
        });

    [Fact]
    public void Turn_AppendsItsStagesToTheEventLog_InOrder() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeSpeaker speaker = new();
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null },
                [new FakeBackend(_ => Task.FromResult("over there. [POINT:none]"))]);
            CompanionTurnEventLog turnEventLog = new();
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: speaker, turnEventLog: turnEventLog);
            int turnId = turnEventLog.StartTurn("release");
            turnEventLog.Append(turnId, CompanionTurnEventKind.TranscriptReady, "where is it");

            StaTestThread.WaitFor(runner.AnswerAsync("where is it", turnId: turnId));

            Assert.Equal([CompanionTurnEventKind.TurnStarted, CompanionTurnEventKind.TranscriptReady, CompanionTurnEventKind.CaptureStarted,
                    CompanionTurnEventKind.CaptureDone, CompanionTurnEventKind.RequestBuilt, CompanionTurnEventKind.ReplyReady,
                    CompanionTurnEventKind.SpeechQueued, CompanionTurnEventKind.SpeechStarted, CompanionTurnEventKind.AnswerHeard, CompanionTurnEventKind.TurnEnded],
                turnEventLog.ReadTurn(turnId).Select(turnEvent => turnEvent.Kind));
            Assert.Equal("over there. [POINT:none]", turnEventLog.ReadTurn(turnId)[5].Text);
            Assert.Matches(@"^Turn 1 timing from release: transcript [\d.]+ s, capture started [\d.]+ s, capture [\d.]+ s, request built [\d.]+ s \(OCR wait [\d.]+ s\), " +
                @"answer [\d.]+ s, first line [\d.]+ s, first sound [\d.]+ s, answer heard [\d.]+ s, done [\d.]+ s$",
                CompanionTurnTiming.Describe(turnEventLog.ReadTurn(turnId)));
        });

    /// <summary>Reports its token counts the way the CLI backends do, then replies.</summary>
    private sealed class TokenReportingBackend(TokenUsage usage) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "token-reporting fake";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            companionChatRequest.OnTokenUsage?.Invoke(usage);
            return Task.FromResult("over there. [POINT:none]");
        }
    }

    [Fact]
    public void Turn_PutsTheBackendsTokenCountsOnItsTimingLine() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null },
                [new TokenReportingBackend(new TokenUsage(60016, 60000, 12, 9))]);
            CompanionTurnEventLog turnEventLog = new();
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: new FakeSpeaker(), turnEventLog: turnEventLog);
            int turnId = turnEventLog.StartTurn("release");

            StaTestThread.WaitFor(runner.AnswerAsync("where is it", turnId: turnId));

            Assert.Matches(@"^Turn 1 timing from release: .*, done [\d.]+ s · tokens in=60016 cached=60000 created=12 out=9$",
                CompanionTurnTiming.Describe(turnEventLog.ReadTurn(turnId)));
        });

    /// <summary>A voice turn (it has a turn id, started at the "release") with the given backend and waiting-phrase delay.</summary>
    private static (FakeSpeaker Speaker, CompanionTurnEventLog Log) RunVoiceTurn(ICompanionChatBackend backend, TimeSpan? waitingPhraseDelay,
        bool isVoice = true, TimeSpan? cancelAfter = null, Func<TimeSpan, CancellationToken, Task>? waitBeforeFiller = null)
    {
        FakeSpeaker speaker = new();
        CompanionTurnEventLog turnEventLog = new();
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: speaker, turnEventLog: turnEventLog) { GetWaitingPhraseDelay = () => waitingPhraseDelay };
            if (waitBeforeFiller is not null) runner.WaitBeforeFiller = waitBeforeFiller;
            using CancellationTokenSource cancellation = new();
            if (cancelAfter is { } delay) cancellation.CancelAfter(delay);
            int? turnId = isVoice ? turnEventLog.StartTurn("release") : null;
            StaTestThread.WaitFor(runner.AnswerAsync("where is it", callerCancellationToken: cancellation.Token, turnId: turnId));
            StaTestThread.WaitFor(Task.Delay(300)); // A phrase that was going to be said has been by now.
        });
        return (speaker, turnEventLog);
    }

    private static FakeBackend SlowBackend() => new(async cancellationToken =>
    {
        await Task.Delay(250, cancellationToken);
        return "over there. [POINT:none]";
    });

    [Fact]
    public void ASlowVoiceAnswer_HearsOneWaitingPhraseFirst_ThenTheAnswer()
    {
        (FakeSpeaker speaker, CompanionTurnEventLog log) = RunVoiceTurn(SlowBackend(), TimeSpan.FromMilliseconds(50));

        Assert.Equal(2, speaker.SpokenTexts.Count);
        Assert.Contains(speaker.SpokenTexts[0], SpokenFillers.Phrases);
        Assert.Equal("over there.", speaker.SpokenTexts[1]);
        Assert.Single(log.ReadAfter(0), turnEvent => turnEvent.Kind == CompanionTurnEventKind.FillerQueued);
    }

    [Fact]
    public void AnAnswerAlreadyArriving_GetsNoWaitingPhrase()
    {
        // The waiting phrase falls due once the first piece has arrived and before the rest does (not on the wall clock, which a
        // slow screen capture under load pushed past the first piece). The answer is arriving, so a phrase would only delay it.
        TaskCompletionSource firstPieceArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StreamingBackend arriving = new(["over ", "there. [POINT:none]"])
        {
            AfterPiece = index => { if (index == 0) firstPieceArrived.TrySetResult(); return index == 0 ? Task.Delay(200) : Task.CompletedTask; }
        };
        (FakeSpeaker speaker, _) = RunVoiceTurn(arriving, TimeSpan.FromSeconds(1), waitBeforeFiller: (_, _) => firstPieceArrived.Task);

        Assert.Equal(["over there."], speaker.SpokenTexts);
    }

    [Fact]
    public void NoWaitingPhrase_WhenTurnedOff_ForATypedQuestion_OrOnceTheTurnIsCancelled()
    {
        Assert.Equal(["over there."], RunVoiceTurn(SlowBackend(), waitingPhraseDelay: null).Speaker.SpokenTexts);
        Assert.Equal(["over there."], RunVoiceTurn(SlowBackend(), TimeSpan.FromMilliseconds(50), isVoice: false).Speaker.SpokenTexts);
        Assert.Empty(RunVoiceTurn(SlowBackend(), TimeSpan.FromMilliseconds(100), cancelAfter: TimeSpan.FromMilliseconds(30)).Speaker.SpokenTexts);
    }

    [Fact]
    public void WaitingPhrases_AreShortPlainWords_NeverAHum()
    {
        Assert.All(SpokenFillers.Phrases, phrase => Assert.DoesNotMatch(SpokenFillers.HumOrFilledPause(), phrase));
        Assert.All(["mm, let me look.", "hmm", "Hmmm", "umm", "uh", "mmm, okay"], hum => Assert.Matches(SpokenFillers.HumOrFilledPause(), hum));
        Assert.All(SpokenFillers.Phrases, phrase => Assert.InRange(phrase.Split(' ').Length, 2, 3));
    }

    /// <summary>Streams its reply in the given pieces, pausing between them so the UI thread can show and speak each one.</summary>
    private sealed class StreamingBackend(string[] pieces, Exception? failAfterPieces = null) : ICompanionChatBackend
    {
        public Func<int, Task>? AfterPiece { get; init; }
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "streaming fake";

        public async Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            for (int index = 0; index < pieces.Length; index++)
            {
                onTextDelta?.Invoke(pieces[index]);
                await Task.Delay(30, cancellationToken);
                if (AfterPiece is not null) await AfterPiece(index);
            }
            if (failAfterPieces is not null) throw failAfterPieces;
            return string.Concat(pieces);
        }
    }

    [Fact]
    public void StreamedReply_IsSpokenLineByLine_StartingBeforeTheReplyIsComplete() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeSpeaker speaker = new();
            List<string> spokenWhileStreaming = [];
            StreamingBackend backend = new(["That's the Save button. ", "Click it to keep", " your changes. [POINT:none]"])
            {
                AfterPiece = index => { if (index == 1) spokenWhileStreaming.AddRange(speaker.SpokenTexts); return Task.CompletedTask; }
            };
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: speaker);

            Task<string> answerTask = runner.AnswerAsync("where is save");
            StaTestThread.WaitFor(answerTask);

            Assert.Equal(["That's the Save button."], spokenWhileStreaming);
            Assert.Equal(["That's the Save button.", "Click it to keep your changes."], speaker.SpokenTexts);
            Assert.Equal("That's the Save button. Click it to keep your changes.", answerTask.Result);
            Assert.Contains(runner.TurnEventLog.ReadAfter(0), turnEvent => turnEvent.Kind == CompanionTurnEventKind.TextDelta);
        });

    [Fact]
    public void StreamThatBreaksAfterSpeechStarted_EndsWithTheErrorInsteadOfAFallback() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeSpeaker speaker = new();
            FakeBackend fallback = new(_ => Task.FromResult("fallback answer"));
            StreamingBackend streamingBackend = new(["It's the Save button. ", "Then"], new InvalidOperationException("stream broke"));
            ChatBackendRouter router = new(() => new JobBackendRouting
            {
                Answer = ChatBackendKind.ClaudeCodeCli, Fallback = ChatBackendKind.CodexCli
            }, [streamingBackend, new CodexKindBackend(fallback)]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: speaker);

            Task<string> answerTask = runner.AnswerAsync("where is save");
            StaTestThread.WaitFor(answerTask);

            Assert.Equal("Pointling couldn't answer: stream broke", answerTask.Result);
            Assert.Empty(fallback.UserPrompts);
            Assert.Equal(["It's the Save button.", TypedScreenQuestionRunner.SpokenErrorLine], speaker.SpokenTexts);
        });

    /// <summary>Presents another fake as the Codex backend, so a router can hold it next to a Claude-kind fake.</summary>
    private sealed class CodexKindBackend(ICompanionChatBackend innerBackend) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.CodexCli;
        public string DisplayName => "codex fake";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null) => innerBackend.GetResponseTextAsync(companionChatRequest, cancellationToken, onTextDelta);
    }

    private static (string BubbleText, FakeSpeaker Speaker, List<string> PointedLabels) RunReply(string reply, bool withSpeaker = true)
    {
        string bubbleText = "";
        FakeSpeaker speaker = new();
        List<string> pointedLabels = [];
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null },
                [new FakeBackend(_ => Task.FromResult(reply))]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: withSpeaker ? speaker : null);
            Task<string> answerTask = runner.AnswerAsync("how do i export a pdf");
            StaTestThread.WaitFor(answerTask);
            bubbleText = answerTask.Result;
            pointedLabels.AddRange(runner.TurnEventLog.ReadAfter(0)
                .Where(turnEvent => turnEvent.Kind == CompanionTurnEventKind.Pointed).Select(turnEvent => turnEvent.Text));
        });
        return (bubbleText, speaker, pointedLabels);
    }

    [Fact]
    public void Walkthrough_PointsAtEachStep_AsThatStepIsSpoken()
    {
        (string bubbleText, FakeSpeaker speaker, List<string> pointedLabels) = RunReply(
            "first, open the file menu. [POINT:24,12:file menu]\nthen pick export. [POINT:60,410:export]\nand hit create pdf. [POINT:520,300:create pdf]");

        Assert.Equal(["first, open the file menu.", "then pick export.", "and hit create pdf."], speaker.SpokenTexts);
        Assert.Equal(["file menu", "export", "create pdf"], pointedLabels);
        Assert.Equal("first, open the file menu.\nthen pick export.\nand hit create pdf.", bubbleText);
    }

    [Fact]
    public void ClassicReply_WithOneTagAtTheEnd_PointsOnce()
    {
        (string bubbleText, FakeSpeaker speaker, List<string> pointedLabels) = RunReply(
            "you'll want the color inspector up top. click it to get the color wheels. [POINT:1100,42:color inspector]");

        Assert.Equal(["you'll want the color inspector up top.", "click it to get the color wheels."], speaker.SpokenTexts);
        Assert.Equal(["color inspector"], pointedLabels);
        Assert.Equal("you'll want the color inspector up top. click it to get the color wheels.", bubbleText);
    }

    [Fact]
    public void WithoutSpeech_EachStepPointsInTurn_AfterTheLineBeforeHadItsReadingTime()
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        (_, _, List<string> pointedLabels) = RunReply(
            "open file. [POINT:24,12:file menu]\nthen export. [POINT:60,410:export]", withSpeaker: false);

        Assert.Equal(["file menu", "export"], pointedLabels);
        Assert.True(stopwatch.Elapsed >= ReplyPlayback.ReadingTime(2), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public void ProgramReply_SpeaksEachSay_AndPointsAtItsMarksWhileThatLineIsSpoken()
    {
        (string bubbleText, FakeSpeaker speaker, List<string> pointedLabels) = RunReply("""
            ```clicky
            step(1)
            say("open the file menu up top.")
            point(24, 12, "file menu")
            say("then pick export.");  click(40, 400, 80, 420, "export")
            seen("exporting a document in Word")
            ```
            """);

        Assert.Equal(["open the file menu up top.", "then pick export."], speaker.SpokenTexts);
        Assert.Equal(["file menu", "export"], pointedLabels);
        Assert.Equal("open the file menu up top.\nthen pick export.", bubbleText);
    }

    [Fact]
    public void ProgramReply_StreamedInPieces_StartsSpeakingTheFirstSayBeforeTheRestArrives() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeSpeaker speaker = new();
            List<string> spokenWhileStreaming = [];
            StreamingBackend backend = new(["```clicky\nsay(\"that's the save", " button.\")\npoint(5, 5, \"save\")\n", "say(\"click it.\")\n```"])
            {
                AfterPiece = index => { if (index == 1) spokenWhileStreaming.AddRange(speaker.SpokenTexts); return Task.CompletedTask; }
            };
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            CompanionConversationHistory history = new();
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, history, textToSpeechSpeaker: speaker);

            StaTestThread.WaitFor(runner.AnswerAsync("where is save"));

            Assert.Equal(["that's the save button."], spokenWhileStreaming);
            Assert.Equal(["that's the save button.", "click it."], speaker.SpokenTexts);
            Assert.Equal("that's the save button.\nclick it.\n[showed: save]", history.GetExchanges()[0].AssistantResponse);
        });

    /// <summary>Reads "web results" (as Claude's WebSearch does), then replies.</summary>
    private sealed class WebReadingBackend(string reply) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "web-reading fake";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            companionChatRequest.OnWebContent?.Invoke();
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public void AfterReadingWebText_AReplyStopsABackgroundJobOnlyFromItsCard() =>
        StaTestThread.Run(() =>
        {
            string root = Path.Combine(Path.GetTempPath(), "clicky-gate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string slowAgent = Path.Combine(root, "claude.cmd");
            File.WriteAllText(slowAgent, "@ping -n 30 127.0.0.1 >nul\r\n");
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            using Clicky.Windows.Agents.AgentJobManager jobs = new(() => new AgentSettings { JobsFolder = root },
                () => new ClaudeCodeCliBackendSettings { ExecutablePath = slowAgent }, () => new CodexCliBackendSettings(), _ => { });
            Clicky.Windows.Agents.AgentJob job = jobs.Start("Site", "make a site");
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null },
                [new WebReadingBackend("""
                    ```clicky
                    say("done.")
                    agent_stop("j1")
                    ```
                    """)]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
                textToSpeechSpeaker: new FakeSpeaker()) { AgentJobs = jobs };
            List<(string Body, Action? Action)> cards = [];
            runner.ShowResultCard = (_, body, _, action) => cards.Add((body, action));

            StaTestThread.WaitFor(runner.AnswerAsync("what does this page say"));

            Assert.Equal(Clicky.Windows.Agents.AgentJobStatus.Working, job.Status);
            Assert.Contains("after reading web search results.", Assert.Single(cards).Body);
            cards[0].Action!();
            Assert.Equal(Clicky.Windows.Agents.AgentJobStatus.Stopped, job.Status);
        });

    [Fact]
    public void PointNone_PointsNowhere_AndIsNotSpoken()
    {
        (string bubbleText, FakeSpeaker speaker, List<string> pointedLabels) = RunReply("html is the skeleton of a web page. [POINT:none]");

        Assert.Equal(["html is the skeleton of a web page."], speaker.SpokenTexts);
        Assert.Empty(pointedLabels);
        Assert.Equal("html is the skeleton of a web page.", bubbleText);
    }

    private sealed class StillMouse : IMouseEventSource
    {
        public event Action<Clicky.Windows.Input.LowLevelMouseEvent>? MouseEventObserved { add { } remove { } }
        public IDisposable Acquire() => new NoLease();
        private sealed class NoLease : IDisposable { public void Dispose() { } }
    }

    private sealed class SteadyScreen : IScreenSampler
    {
        private int sampleCount;
        public byte[]? Sample(PixelRect area) => Enumerable.Repeat((byte)(sampleCount++ == 0 ? 0 : 200), 64).ToArray();
    }

    [Fact]
    public void Walkthrough_ClickingTheStepsTarget_RunsTheNextStepWithAFreshScreenAndTheAppsFact() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        FakeSpeaker speaker = new();
        int requestCount = 0;
        FakeBackend backend = new(_ => Task.FromResult(++requestCount == 1
            ? "```clicky\nstep(1)\nsay(\"open the file menu.\")\nclick(600, 300, 680, 330, \"file menu\")\nseen(\"in an editor\")\n```"
            : "```clicky\nstep(2)\nsay(\"done.\")\n```"));
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
        CompanionConversationHistory history = new();
        TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, history, textToSpeechSpeaker: speaker);
        TaskCompletionSource<string> followUp = new();
        GuidedWalkthrough walkthrough = new(new StillMouse(), new ScreenSettleWaiter(new SteadyScreen()), new GuidedWalkthroughHost
        {
            DrawTarget = cursorOverlayManager.Draw,
            RemoveTarget = () => cursorOverlayManager.RemoveMarks(ScreenMarkKind.TargetRing),
            ClearDrawing = cursorOverlayManager.ClearDrawing,
            HasDrawing = () => cursorOverlayManager.HasDrawing,
            InterruptTurn = runner.StopCurrentTurn,
            StartFollowUp = async trigger => followUp.TrySetResult(await runner.AnswerFollowUpAsync(trigger)),
            IsTalkKeyHeld = () => false,
            ForegroundProcessId = () => 1,
            IsClickyWindowAt = (_, _) => false
        });
        runner.Walkthrough = walkthrough;

        StaTestThread.WaitFor(runner.AnswerAsync("how do i export this"));
        DateTime deadline = DateTime.UtcNow.AddSeconds(3); // The target arms after its UI Automation snap (300 ms at most).
        while (!walkthrough.HasTarget && DateTime.UtcNow < deadline) StaTestThread.WaitFor(Task.Delay(50));
        Assert.True(walkthrough.HasTarget);
        Assert.Equal("file menu", walkthrough.Target!.Label);
        Assert.Equal(1, walkthrough.Target.Step);

        System.Windows.Point center = walkthrough.Target.Center;
        walkthrough.HandleMouseEvent(new Clicky.Windows.Input.LowLevelMouseEvent(Clicky.Windows.Input.LowLevelMouseEventKind.LeftDown,
            (int)center.X, (int)center.Y, 0));
        StaTestThread.WaitFor(followUp.Task);

        Assert.Equal(2, backend.UserPrompts.Count);
        Assert.StartsWith("[App] They clicked \"file menu\", the step you asked for.", backend.UserPrompts[1]);
        Assert.Equal(["open the file menu.", "done."], speaker.SpokenTexts);
        Assert.Equal(2, backend.ImageLabels.Count(label => label.Contains("cursor") || label.Contains("screen")) / Math.Max(1, displayMonitorCatalog.Monitors.Count));
        Assert.StartsWith("[App] They clicked", history.GetExchanges()[1].UserTranscript);
        Assert.False(walkthrough.HasTarget);
        walkthrough.Dispose();
    });

    private static CompanionScreenCapture FakePressCapture()
    {
        PixelRect bounds = new(0, 0, 1920, 1080);
        return new CompanionScreenCapture([0xFF, 0xD8], "captured at the press", true,
            new DisplayMonitor("D", bounds, bounds, 96, 96, true), 1280, 720, ScreenCaptureMethod.WindowsGraphicsCapture, TimeSpan.Zero);
    }

    [Fact]
    public void CaptureFromThePress_IsSentInsteadOfANewOne() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeBackend backend = new(_ => Task.FromResult("there. [POINT:none]"));
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory());

            StaTestThread.WaitFor(runner.AnswerAsync("where is it",
                screenCapturesTask: Task.FromResult<IReadOnlyList<CompanionScreenCapture>>([FakePressCapture()])));

            Assert.Equal(["captured at the press (image dimensions: 1280x720 pixels)"], backend.ImageLabels);
        });

    [Fact]
    public void CaptureFromThePress_IsHandedOutOnce() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            ChatBackendRouter router = new(() => new JobBackendRouting(), [new FakeBackend(_ => Task.FromResult(""))]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory());

            Assert.Null(runner.TakeCaptureFromPress());
            runner.CaptureOnPress();
            Task<IReadOnlyList<CompanionScreenCapture>>? pressCapture = runner.TakeCaptureFromPress();
            Assert.NotNull(pressCapture);
            Assert.Null(runner.TakeCaptureFromPress());
            StaTestThread.WaitFor(pressCapture!);
            Assert.NotEmpty(pressCapture!.Result);
        });

    [Fact]
    public void Interrupt_WhileWaitingForThePressCapture_CancelsTheTurn() =>
        StaTestThread.Run(() =>
        {
            using DisplayMonitorCatalog displayMonitorCatalog = new();
            using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
            FakeBackend backend = new(_ => Task.FromResult("never asked"));
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null }, [backend]);
            TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory());
            TaskCompletionSource<IReadOnlyList<CompanionScreenCapture>> slowCapture = new();

            Task<string> answerTask = runner.AnswerAsync("where is it", screenCapturesTask: slowCapture.Task);
            runner.InterruptCurrentAnswer();
            StaTestThread.WaitFor(answerTask);

            Assert.Equal("", answerTask.Result);
            Assert.Empty(backend.UserPrompts);
        });

    [Fact]
    public void BackendError_IsShownInTheBubble_AndSpokenBriefly() => RunAnswer(
        () => throw new InvalidOperationException("Claude Code CLI isn't logged in."),
        (bubbleText, speaker, _, voiceStates, cursorOverlayManager) =>
        {
            Assert.Contains("Claude Code CLI isn't logged in.", bubbleText);
            Assert.StartsWith("Pointling couldn't answer:", bubbleText);
            Assert.Equal([TypedScreenQuestionRunner.SpokenErrorLine], speaker.SpokenTexts);
            Assert.Equal(CompanionVoiceState.Idle, voiceStates[^1]);
            Assert.False(cursorOverlayManager.IsPointing);
            Assert.True(cursorOverlayManager.IsShowingResponse);
        });

    [Fact]
    public void NewPress_CancelsTheInFlightAnswer_StopsSpeech_AndKeepsListening()
    {
        bool sawCancellation = false;
        TaskCompletionSource backendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RunAnswer(
            async cancellationToken =>
            {
                backendStarted.SetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { sawCancellation = true; throw; }
                return "never";
            },
            (runner, stateMachine) =>
            {
                StaTestThread.WaitFor(backendStarted.Task); // Interrupt mid-request, after the capture.
                // What the app does on a press: interrupt, then dictation starts listening.
                runner.InterruptCurrentAnswer();
                stateMachine.Apply(CompanionInteractionTrigger.ShortcutPressed);
            },
            (bubbleText, speaker, _, voiceStates, cursorOverlayManager) =>
            {
                Assert.True(sawCancellation);
                Assert.Equal("", bubbleText);
                Assert.Empty(speaker.SpokenTexts);
                Assert.Equal(1, speaker.StopCount);
                Assert.Equal(CompanionVoiceState.Listening, voiceStates[^1]);
                Assert.False(cursorOverlayManager.IsShowingResponse);
            });
    }

    [Fact]
    public void TransientMode_StaysUpThroughLongSpeech_ThenFadesOutAfterTheLastActivity() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        CompanionInteractionStateMachine stateMachine = new(cursorOverlayManager.SetVoiceState);
        List<bool> visibleWhileSpeaking = [];
        FakeSpeaker speaker = new()
        {
            OnSpeak = () =>
            {
                // 20 s of speech, well past the bubble's 6 s hold and the 1 s pause.
                for (int frame = 0; frame < 40; frame++)
                {
                    cursorOverlayManager.AdvanceFrame(0, 0, 0.5);
                    visibleWhileSpeaking.Add(cursorOverlayManager.IsOverlayVisible);
                }
            }
        };
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null },
            [new FakeBackend(_ => Task.FromResult("a long answer. [POINT:none]"))]);
        TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory(),
            stateMachine, speaker);

        Assert.False(cursorOverlayManager.IsOverlayVisible);
        StaTestThread.WaitFor(runner.AnswerAsync("explain this"));

        Assert.Equal(40, visibleWhileSpeaking.Count);
        Assert.All(visibleWhileSpeaking, Assert.True);
        cursorOverlayManager.AdvanceFrame(0, 0, 5.5);
        Assert.True(cursorOverlayManager.IsOverlayVisible); // The answer's bubble holds 6 s from the end of the speech.
        for (int frame = 0; frame < 30 && cursorOverlayManager.IsOverlayVisible; frame++) cursorOverlayManager.AdvanceFrame(0, 0, 0.2);
        Assert.False(cursorOverlayManager.IsOverlayVisible);
    });
}
