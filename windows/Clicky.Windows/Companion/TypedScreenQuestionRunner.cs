using System.Diagnostics;
using System.Threading.Channels;
using System.Windows;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Companion;

/// <summary>
/// One answer turn (capture -> route -> bubble -> point -> speak), shared by push-to-talk (after transcription) and the tray's
/// "Ask about my screen…" item (<see cref="TypedQuestionWindow"/>). Runs on the UI thread, where the overlay manager and history live.
/// </summary>
internal sealed class TypedScreenQuestionRunner(
    CursorOverlayManager cursorOverlayManager, DisplayMonitorCatalog displayMonitorCatalog,
    ChatBackendRouter chatBackendRouter, CompanionConversationHistory conversationHistory,
    CompanionInteractionStateMachine? interactionStateMachine = null, ITextToSpeechSpeaker? textToSpeechSpeaker = null,
    CompanionTurnEventLog? turnEventLog = null)
{
    /// <summary>Every turn's stages go here; the timing line and the panel read them back.</summary>
    public CompanionTurnEventLog TurnEventLog { get; } = turnEventLog ?? new CompanionTurnEventLog();

    /// <summary>Spoken when a turn fails; the bubble carries the details.</summary>
    internal const string SpokenErrorLine = "Sorry, I couldn't answer that. The details are on screen.";

    private readonly CompanionInteractionStateMachine interactionStateMachine =
        interactionStateMachine ?? new CompanionInteractionStateMachine(cursorOverlayManager.SetVoiceState);
    private bool isRunning;

    /// <summary>The in-flight turn's cancellation; <see cref="InterruptCurrentAnswer"/> fires it.</summary>
    private CancellationTokenSource? currentAnswerCancellation;

    /// <summary>Started by <see cref="CaptureOnPress"/>, used once by the voice turn that the press leads to.</summary>
    private Task<IReadOnlyList<CompanionScreenCapture>>? captureFromPress;
    private TimeSpan captureFromPressStartedAt; // On TurnEventLog's clock: the press comes before its turn exists.

    /// <summary>The app in front at the press, for the voice turn's context (by the release, Clicky's own UI may be in front).</summary>
    private ForegroundAppInfo? frontAppFromPress;

    /// <summary>What the user drew with the mouse while asking (E11 T11.23), for the voice turn that follows the release.</summary>
    private HighlightStroke? highlightFromPress;

    /// <summary>The release's highlighter stroke (or null); the next voice turn paints it into its screenshot and describes it.</summary>
    public void SetHighlightForNextVoiceTurn(HighlightStroke? stroke) => highlightFromPress = stroke;

    /// <summary>The browser page read at the press (E11 T11.26), for the voice turn that follows.</summary>
    private Task<string?>? pageFromPress;

    /// <summary>The foreground controls read at the press, consumed only by the turn that follows that press.</summary>
    private Task<Automation.UiaOutlineSnapshot?>? outlineFromPress;

    /// <summary>The screen text read (OCR) from the press's capture (SN-1), for the voice turn that follows.</summary>
    private Task<string?>? screenTextFromPress;

    /// <summary>
    /// The history version of the last turn that read untrusted text (a page, web results). Text from it stays in the history (and
    /// the session) for up to 10 more exchanges, so side effects stay gated that long, not just in that turn.
    /// </summary>
    private long? untrustedTextAtVersion;

    /// <summary>Whether to keep each turn on disk for the bench (config saveTurns, E11 T11.28).</summary>
    public Func<bool> ShouldSaveTurns { get; set; } = () => false;

    /// <summary>
    /// How long after the key release a voice answer still waiting for text gets a waiting phrase (<see cref="SpokenFillers"/>);
    /// null: never. Read per turn, so a config change applies to the next question.
    /// </summary>
    public Func<TimeSpan?> GetWaitingPhraseDelay { get; set; } = () => TimeSpan.FromSeconds(2);

    /// <summary>
    /// Each answered turn, for the history peek: the question (empty for a walkthrough's follow-up step), the reply as shown
    /// (no seen notes), whether it was spoken, and the backend that answered. Failed and cancelled turns aren't reported.
    /// </summary>
    public Action<string, string, bool, string>? TurnFinished { get; set; }

    /// <summary>Whether to read the page when a browser is in front (config readBrowserPage).</summary>
    public Func<bool> ShouldReadBrowserPage { get; set; } = () => true;

    /// <summary>Whether the foreground controls may be included when ready, without delaying a turn.</summary>
    public Func<bool> ShouldReadControlOutline { get; set; } = () => true;

    /// <summary>Whether to read the text in the screenshots with OCR (config readScreenText, SN-1).</summary>
    public Func<bool> ShouldReadScreenText { get; set; } = () => true;

    /// <summary>
    /// Whether a turn is spoken, read once when it starts. Off while meeting notes run: the call would hear Pointling, so the
    /// answer only shows (no waiting phrase, no error line).
    /// </summary>
    public Func<bool> ShouldSpeak { get; set; } = () => true;

    /// <summary>Whether the last question was spoken; a walkthrough's follow-ups carry it on.</summary>
    private bool lastQuestionWasVoice = true;

    /// <summary>More app lines for each turn's context (memory, the browser page, a highlight, jobs); added by later features.</summary>
    public List<Func<IEnumerable<string>>> TurnContextSources { get; } = [];

    // Test seams: the defaults read the real screen, browser, clipboard and UI, and open real windows and links.
    internal Func<string> AskTypedQuestion { get; set; } = TypedQuestionWindow.Ask;
    internal Func<CancellationToken, Task<IReadOnlyList<CompanionScreenCapture>>> CaptureScreens { get; set; } =
        cancellationToken => CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync(displayMonitorCatalog.Monitors, cancellationToken);
    internal Func<ForegroundAppInfo?> ReadFrontApp { get; set; } = ForegroundAppInfo.Read;
    internal Func<ForegroundAppInfo?, Task<string?>> ReadBrowserPage { get; set; } = Automation.BrowserPageReader.ReadContextLineAsync;
    internal Func<ForegroundAppInfo?, Task<Automation.UiaOutlineSnapshot?>> ReadControlOutline { get; set; } = Automation.UiaOutlineReader.ReadAsync;
    internal Func<IReadOnlyList<CompanionScreenCapture>, Task<string?>> ReadScreenText { get; set; } = ScreenTextReader.ReadContextLineAsync;
    internal Func<HighlightStroke, Task<string?>> ReadTextUnderHighlight { get; set; } = HighlightGesture.ReadTextUnderAsync;
    internal Func<Rect, Rect, Task<Rect?>> SnapToControl { get; set; } = Automation.UiaControlSnapper.SnapAsync;
    internal Func<string, bool> CopyText { get; set; } = CompanionActions.Copy;

    /// <summary>What a held side effect's card says Clicky read before its reply asked for it (the log's tainted-by word).</summary>
    internal static string DescribeUntrustedSource(string? untrustedSource) => untrustedSource switch
    {
        "page" => "a web page",
        "outline" => "the app's control names",
        "highlight" => "the text you highlighted",
        "web" => "web search results",
        "earlier" => "page or app text earlier in this conversation",
        _ => "text on your screen"
    };

    /// <summary>Tells the model, on a turn where copy() can only offer a card, not to say the text is already copied.</summary>
    internal const string HeldCopyNote = "Copy: text from a page or an app reached you recently, so copy() shows its text on a card " +
        "and copies only when the user clicks Copy there. Say \"click copy on the card\", never that it's already copied.";

    /// <summary>A rephrasing offered with suggest() and read out, waiting for the user's yes or no.</summary>
    /// <param name="Number">1 for the first version offered, counting up while the user turns versions down.</param>
    /// <param name="Window">The app window it was suggested over (where replace() pastes), or zero when that was Clicky's own.</param>
    internal sealed record SuggestedEdit(string Text, int Number, IntPtr Window);

    /// <summary>Versions offered before Clicky stops suggesting and asks the user for their own wording.</summary>
    internal const int MaximumSuggestions = 3;

    internal const string ReplacedLine = "Done, the new version is in.";
    internal const string PasteItYourselfLine = "I couldn't paste it there, so it's on your clipboard. Press Control V to paste it.";

    /// <summary>The suggested edit waiting for an answer; a turn without a new one (walkthrough steps aside) drops it.</summary>
    private SuggestedEdit? waitingEdit;

    internal Func<IntPtr> GetTargetWindow { get; set; } = TextInsertion.ForegroundWindowOfAnotherApp;
    internal Func<IntPtr, string, Task<TextInsertionResult>> InsertText { get; set; } = TextInsertion.InsertAsync;
    internal Func<IntPtr, bool> IsTerminalWindow { get; set; } = TextInsertion.IsTerminalWindow;

    private static readonly string[] YesWords = ["yes", "yeah", "yep", "yup", "sure", "ok", "okay", "good", "great", "perfect", "fine", "do it", "go ahead", "that works", "use it", "replace it"];
    private static readonly string[] NoWords = ["no", "nope", "nah", "not", "don't", "dont", "isn't", "another", "different", "instead", "but", "try", "again", "change", "shorter", "longer", "more", "less"];

    // shortcut: a word list, not a classifier; "not bad" reads as a no. Upgrade if real answers get misread.
    /// <summary>Whether the user's own words agree: a yes word or phrase, and nothing that turns it down.</summary>
    internal static bool IsAYes(string userWords)
    {
        string words = " " + string.Join(' ', userWords.ToLowerInvariant().Split([' ', ',', '.', '!', '?', ';', ':'], StringSplitOptions.RemoveEmptyEntries)) + " ";
        return YesWords.Any(yes => words.Contains($" {yes} ")) && !NoWords.Any(no => words.Contains($" {no} "));
    }

    /// <summary>The [edit] note: what is waiting, how to accept it, and whether another version may be offered.</summary>
    internal static string EditNote(SuggestedEdit edit) =>
        $"[edit] Your suggested edit {edit.Number} of {MaximumSuggestions} is waiting for their answer: \"{edit.Text}\". If they agree, " +
        "reply with replace() and nothing else: the app puts it over their selection and tells them how that went. If they don't, " +
        (edit.Number < MaximumSuggestions
            ? "suggest() a different version and ask again."
            : "that was the last one: don't suggest again, ask them to say the wording they want.");
    internal Func<string, bool> OpenLink { get; set; } = CompanionActions.Open;
    internal Action<string, string, string?, Action?> ShowResultCard { get; set; } =
        (title, body, actionLabel, action) => ResultCardWindow.Show(title, body, actionLabel, action);
    internal Action<int, CompanionChatRequest, string, string, string> SaveTurn { get; set; } = TurnRecorder.Save;
    internal Func<TimeSpan, CancellationToken, Task> WaitBeforeFiller { get; set; } = Task.Delay;

    /// <summary>
    /// Push-to-talk press: capture now, while the user talks, so the turn doesn't wait for it after the release. The screen at
    /// the press is what the question is about (HeyClicky captures at release). A tap or an empty transcript leaves it unused;
    /// the next press replaces it.
    /// </summary>
    public void CaptureOnPress()
    {
        frontAppFromPress = ReadFrontApp();
        pageFromPress = ShouldReadBrowserPage() ? ReadBrowserPage(frontAppFromPress) : null;
        outlineFromPress = ShouldReadControlOutline() ? ReadControlOutline(frontAppFromPress) : null;
        captureFromPressStartedAt = TurnEventLog.Elapsed;
        captureFromPress = CaptureThenPrestartAnswerAsync(CaptureScreens(CancellationToken.None));
        // A failure surfaces in the turn that uses it; one that is never used must not go unobserved.
        captureFromPress.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        screenTextFromPress = ShouldReadScreenText() ? ReadScreenTextAsync(captureFromPress) : null;
    }

    /// <summary>OCR of the press's capture, while the user talks; null if the capture fails (the turn reports that, not this).</summary>
    private async Task<string?> ReadScreenTextAsync(Task<IReadOnlyList<CompanionScreenCapture>> capture)
    {
        try { return await ReadScreenText(await capture.ConfigureAwait(false)).ConfigureAwait(false); }
        catch { return null; }
    }

    /// <summary>
    /// Once the press's screenshots exist, starts the answer's CLI process too (E10 T10.6), so its start-up (about 1 s for Claude
    /// Code, 1.5 s for Codex) happens while the user is still talking. The turn awaits this task, so the process is ready first.
    /// </summary>
    private async Task<IReadOnlyList<CompanionScreenCapture>> CaptureThenPrestartAnswerAsync(Task<IReadOnlyList<CompanionScreenCapture>> capture)
    {
        IReadOnlyList<CompanionScreenCapture> screenCaptures = await capture.ConfigureAwait(false);
        chatBackendRouter.Prestart(CompanionJobKind.Answer, CompanionSystemPrompts.CompanionVoiceResponseSystemPrompt,
            CompanionScreenQuestion.LabelScreenshots(screenCaptures));
        return screenCaptures;
    }

    /// <summary>The press led to no question (a tap, an empty transcript) or Clicky is quitting: kill the prestarted process.</summary>
    public void DiscardPrestartedAnswer() => chatBackendRouter.DiscardPrestarted();

    /// <summary>Clicky is quitting: no CLI process may outlive it.</summary>
    public void Shutdown() => chatBackendRouter.Shutdown();

    /// <summary>The press's capture for the voice turn that follows it (null if there was none); each capture is used once.</summary>
    public Task<IReadOnlyList<CompanionScreenCapture>>? TakeCaptureFromPress()
    {
        Task<IReadOnlyList<CompanionScreenCapture>>? pressCapture = captureFromPress;
        captureFromPress = null;
        return pressCapture;
    }

    /// <summary>
    /// A new push-to-talk press talks over Clicky (Mac: currentResponseTask?.cancel() + stopPlayback): cancels the in-flight
    /// turn (capture, the backend request — CLI process trees are killed — and speech), stops any speech and drops the bubble.
    /// </summary>
    public void InterruptCurrentAnswer()
    {
        Walkthrough?.StopAll(); // A new question ends any guided step in progress.
        StopCurrentTurn();
    }

    /// <summary>
    /// Something other than a press takes over (meeting notes, the dictation notepad): the answer stops as on a press, and
    /// with no press to own the state, Pointling goes back to idle (a cancelled turn leaves it as it was) and its cursor
    /// fades as after any answer. A held talk key keeps its listening.
    /// </summary>
    public void EndCurrentAnswer()
    {
        InterruptCurrentAnswer();
        if (interactionStateMachine.CurrentState is CompanionVoiceState.Listening) return;
        interactionStateMachine.Apply(CompanionInteractionTrigger.InteractionEnded);
        cursorOverlayManager.ScheduleTransientHide();
    }

    /// <summary>Cancels the turn in flight and its speech; the walkthrough does this itself before a step's follow-up.</summary>
    internal void StopCurrentTurn()
    {
        currentAnswerCancellation?.Cancel();
        textToSpeechSpeaker?.StopSpeaking();
        cursorOverlayManager.HideResponse();
    }

    /// <summary>What the model remembers about the user (E11 T11.24); its [memory] line goes into every turn's context.</summary>
    public CompanionMemory? Memory
    {
        get => memory;
        set
        {
            memory = value;
            ReplaceContextSource(ref memoryContextSource, value is null ? null : () => value.ContextLine() is { } line ? [line] : []);
        }
    }

    private CompanionMemory? memory;
    private Func<IEnumerable<string>>? memoryContextSource;

    /// <summary>Set again, a source replaces its old line instead of adding a second; set to null, it's gone.</summary>
    private void ReplaceContextSource(ref Func<IEnumerable<string>>? current, Func<IEnumerable<string>>? replacement)
    {
        if (current is not null) TurnContextSources.Remove(current);
        current = replacement;
        if (replacement is not null) TurnContextSources.Add(replacement);
    }

    /// <summary>Opens the dictation notepad and starts listening (E12), for a reply's <c>dictate()</c> once it has been spoken.</summary>
    public Action? StartDictation { get; set; }

    /// <summary>Background jobs (E11 T11.27); their [jobs] line goes into every turn's context.</summary>
    public Agents.AgentJobManager? AgentJobs
    {
        get => agentJobs;
        set
        {
            agentJobs = value;
            ReplaceContextSource(ref agentJobsContextSource, value is null ? null : () => value.ContextLine() is { } line ? [line] : []);
        }
    }

    private Agents.AgentJobManager? agentJobs;
    private Func<IEnumerable<string>>? agentJobsContextSource;

    /// <summary>The guided walkthrough (E11 T11.12-T11.17), attached after construction since it starts this runner's follow-ups.</summary>
    public GuidedWalkthrough? Walkthrough { get; set; }

    /// <summary>The backend keyword routing picked for the last question; its walkthrough follow-ups use it too (null: the Answer backend).</summary>
    private ChatBackendKind? walkthroughBackend;

    /// <summary>The walkthrough step the last reply was on (its step(n)); a follow-up continues from it.</summary>
    private int walkthroughStep;
    private int latestTurnId;

    /// <summary>The next step's turn, after the user did what the last one asked (clicked its target, or acted on screen).</summary>
    public Task<string> AnswerFollowUpAsync(TurnTrigger trigger) => AnswerAsync("", trigger: trigger);

    /// <summary>Asks for a question, answers it; clicks while a question is in flight are ignored.</summary>
    public async void Run()
    {
        if (isRunning) return;
        string userQuestion = AskTypedQuestion().Trim();
        if (userQuestion.Length == 0) return;
        // A voice turn that started while the box was open keeps the overlay; the typed question waits for another click.
        if (interactionStateMachine.CurrentState is CompanionVoiceState.Listening or CompanionVoiceState.Processing) return;
        // Let the closed question box leave the compositor before it can end up in the screenshot.
        await AnswerAsync(userQuestion, TimeSpan.FromMilliseconds(150));
    }

    /// <summary>
    /// One full turn for <paramref name="userQuestion"/>; returns the text put in the bubble (reply or error). Ends Idle with
    /// the transient hide scheduled, unless <paramref name="cancellationToken"/> fired (a new press, or <see cref="EndCurrentAnswer"/>, owns the state then).
    /// The stages are appended to <see cref="TurnEventLog"/> as turn <paramref name="turnId"/> (a voice turn, started at the key
    /// release), or as a new turn starting now; the turn's timing line is logged at the end.
    /// <paramref name="screenCapturesTask"/> is a capture already started (at the key press); without one the turn captures now.
    /// </summary>
    internal async Task<string> AnswerAsync(string userQuestion, TimeSpan delayBeforeCapture = default,
        CancellationToken callerCancellationToken = default, int? turnId = null,
        Task<IReadOnlyList<CompanionScreenCapture>>? screenCapturesTask = null, TurnTrigger? trigger = null)
    {
        trigger ??= TurnTrigger.Question;
        int thisTurnId = turnId ?? TurnEventLog.StartTurn(trigger.IsWalkthrough ? trigger.Kind.ToString() : "question");
        latestTurnId = thisTurnId;
        if (!trigger.IsWalkthrough) walkthroughStep = 0;
        IReadOnlyList<string> appNotes = Walkthrough?.TakeNotes() ?? [];
        SuggestedEdit? editWaitingAtStart = waitingEdit; // replace() pastes only a version the user heard before this turn.
        string editNote = editWaitingAtStart is null ? "" : EditNote(editWaitingAtStart);
        bool suggestedThisTurn = false;
        bool isVoice = trigger.IsWalkthrough ? lastQuestionWasVoice : screenCapturesTask is not null || turnId is not null;
        if (!trigger.IsWalkthrough) lastQuestionWasVoice = isVoice;
        ForegroundAppInfo? frontApp = screenCapturesTask is not null ? frontAppFromPress : ReadFrontApp();
        HighlightStroke? highlight = screenCapturesTask is not null ? highlightFromPress : null;
        highlightFromPress = null;
        Task<string?>? pageRead = screenCapturesTask is not null ? pageFromPress
            : ShouldReadBrowserPage() ? ReadBrowserPage(frontApp) : null;
        pageFromPress = null;
        Task<Automation.UiaOutlineSnapshot?>? outlineRead = TakeControlOutlineRead(ref outlineFromPress, screenCapturesTask is not null,
            () => ShouldReadControlOutline() ? ReadControlOutline(frontApp) : null);
        Automation.UiaOutlineSnapshot? outlineForTurn = null;
        Task<string?>? screenTextRead = screenCapturesTask is not null ? screenTextFromPress : null;
        TimeSpan? captureStartedAt = screenCapturesTask is not null ? captureFromPressStartedAt : null;
        screenTextFromPress = null;
        string? highlightLine = null;
        string userPrompt = CompanionScreenQuestion.BuildUserPrompt(userQuestion, trigger);
        string historyUserText = userQuestion.Length > 0 ? userQuestion : trigger.AppFact ?? "";
        bool armedATargetThisTurn = false;
        bool isCardHeld = false; // copy() or a side effect became a card waiting for the user's click.
        bool isDictationAsked = false; // dictate()'s card was clicked mid-reply: the notepad starts listening once it's spoken.
        bool turnEnded = false;
        string? openedPage = null; // "The ... page", once opened: the walkthrough carries on from it after the reply.
        bool replyPlayed = false;
        int armedTargetLine = -1;
        // Untrusted text reached the model this turn (a page's text, web results): side effects need the user's own click.
        // The tainted exchange is recorded as version+1; it stays in the history for ai.historyExchanges exchanges and its seen
        // note in [earlier] for 12 more. When that has passed, the live Claude session (which still holds the text) is replaced too.
        int untrustedWindow = conversationHistory.CurrentMaximumExchangeCount + CompanionConversationHistory.MaximumEarlierNotes;
        bool turnHasUntrustedText = untrustedTextAtVersion is { } taintedVersion && conversationHistory.Version - taintedVersion <= untrustedWindow;
        string? untrustedSource = turnHasUntrustedText ? "earlier" : null; // For the log and the cards: page, outline, highlight, web.
        if (untrustedTextAtVersion is not null && !turnHasUntrustedText)
        {
            untrustedTextAtVersion = null;
            chatBackendRouter.Shutdown(); // Starts the next turn from the text history, which no longer holds the old page or web text.
        }
        bool turnReadUntrustedText = false; // This turn itself read a page or the web: the gate restarts from this exchange.
        void MarkUntrusted(string source)
        {
            turnHasUntrustedText = turnReadUntrustedText = true;
            untrustedSource = source;
        }

        // remember, forget, dictate and the agent calls run only from the user's click on their card: text on the screen (OCR on
        // most turns, and the screenshot always), a page or the web could have asked for them. A new card replaces the shown one,
        // so a reply's held calls share one card and one click runs them all.
        // shortcut: a copy() card and a side-effect card in one reply still replace each other; upgrade if the logs show both.
        List<(string Summary, Action Run)> heldSideEffects = [];
        void HoldForTheUsersClick(string callName, string title, string body, string actionLabel, string summary, Action run)
        {
            Trace.WriteLine($"card shown for {callName} (turn tainted by {untrustedSource ?? "none"})"); // No text: the log is a file.
            isCardHeld = true;
            heldSideEffects.Add((summary, run));
            bool isTheOnlyOne = heldSideEffects.Count == 1;
            string cardActionLabel = isTheOnlyOne ? actionLabel : "Do all";
            string cardBody = (isTheOnlyOne ? body : string.Join("\n", heldSideEffects.Select(held => "- " + held.Summary))) +
                $"\n\nPointling's reply asked for this after reading {DescribeUntrustedSource(untrustedSource)}. Nothing happens until you click {cardActionLabel}.";
            ShowResultCard(isTheOnlyOne ? title : "Do these?", cardBody, cardActionLabel, RunHeldSideEffects);
        }

        void RunHeldSideEffects()
        {
            (string Summary, Action Run)[] clickedSideEffects = [.. heldSideEffects];
            heldSideEffects.Clear(); // A later call in this reply gets a card of its own.
            foreach ((string _, Action run) in clickedSideEffects) run();
        }
        (CompanionChatRequest Request, RoutedChatResponse Response)? turnToSave = null;
        ITextToSpeechSpeaker? speaker = ShouldSpeak() ? textToSpeechSpeaker : null; // Null: ReplyPlayback shows the reply silently.
        Action logFirstSound = () => TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.SpeechStarted);
        if (speaker is not null) speaker.SoundStarted += logFirstSound;
        Action logPointerLanded = () => TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.PointerLanded);
        cursorOverlayManager.PointerLanded += logPointerLanded;
        isRunning = true;
        string bubbleText;
        currentAnswerCancellation?.Cancel(); // Only one turn at a time; the newest wins.
        using CancellationTokenSource answerCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        currentAnswerCancellation = answerCancellation;
        CancellationToken cancellationToken = answerCancellation.Token;
        cursorOverlayManager.ShowTransiently();
        cursorOverlayManager.ClearDrawing(); // A new turn draws on a clean screen.
        // A voice turn is already Processing (the trigger is ignored then); a typed one starts here.
        interactionStateMachine.Apply(CompanionInteractionTrigger.TypedQuestionAsked);

        // The reply streams in (backend thread) -> textDeltas -> ReplyPlayback on the UI thread: the bubble grows, and the speaker
        // starts on the first complete line while the backend is still writing the rest.
        Channel<string> textDeltas = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        IReadOnlyList<CompanionScreenCapture> screenCaptures = [];
        ReplyPlayback replyPlayback = null!; // Assigned next; PerformReplyCall reads it only once the reply plays.
        replyPlayback = new(speaker,
            onSpeechStarting: () =>
            {
                TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.SpeechQueued);
                interactionStateMachine.Apply(CompanionInteractionTrigger.ReplyReady); // Responding while speaking.
            },
            showText: cursorOverlayManager.ShowResponseText, perform: PerformReplyCall, cancellationToken);
        // A target counts only in the reply's last line: when more lines follow, it was just shown, not a step to wait on.
        replyPlayback.LineAdded += lineCount =>
        {
            if (armedATargetThisTurn && armedTargetLine < lineCount - 1 && Walkthrough?.HasTarget == true)
                Walkthrough.DisarmTarget("more lines follow it");
        };
        replyPlayback.FirstLineStarted += () => TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.AnswerHeard);
        if (GetWaitingPhraseDelay() is { } waitingPhraseDelay && isVoice && !trigger.IsWalkthrough) _ = SayFillerIfStillSilentAsync(waitingPhraseDelay);

        // A voice question still waiting for its answer waitingPhraseDelay after the key release gets a waiting phrase. Runs
        // on the UI thread like ReplyPlayback; a new press or a cancelled turn cancels it before it is said.
        async Task SayFillerIfStillSilentAsync(TimeSpan waitingPhraseDelay)
        {
            try
            {
                TimeSpan remaining = waitingPhraseDelay - TurnEventLog.SinceTurnStarted(thisTurnId);
                if (remaining > TimeSpan.Zero) await WaitBeforeFiller(remaining, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            // Not when the answer has started arriving: its first line is then about 0.5 s away, and a ~1 s filler would delay
            // it (12 Nov bench: Claude's answer heard 3.45 s after release with the filler, 2.73 s without).
            if (!replyPlayback.HasReceivedText && !replyPlayback.HasStartedSpeaking && SpokenFillers.Next() is var filler &&
                replyPlayback.SayFiller(filler))
                TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.FillerQueued, filler);
        }

        void PerformReplyCall(ProgramCall call, int lineIndex)
        {
            if (call.Name is "point" or "click" or "hover" or "ring" && Automation.ControlReferenceResolver.HasReference(call))
            {
                if (ResolveControlReferenceCall(call, outlineForTurn, cancellationToken) is not { } controlBounds) return;
                if (call.Name == "ring")
                {
                    cursorOverlayManager.Draw(ScreenMarkBuilder.FromCall(call, screenCaptures, outlineForTurn)!);
                    return;
                }
                Point controlCenter = new(controlBounds.Left + controlBounds.Width / 2, controlBounds.Top + controlBounds.Height / 2);
                Trace.WriteLine($"Pointing at \"{call.Label}\" ({controlCenter.X}, {controlCenter.Y}) physical px from its control reference.");
                cursorOverlayManager.PointAt(controlCenter.X, controlCenter.Y, call.Label);
                TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.Pointed, call.Label ?? "");
                if (call.Name is "click" or "hover")
                {
                    cursorOverlayManager.Draw(new ScreenMark(ScreenMarkKind.Box, [controlBounds.TopLeft, controlBounds.BottomRight]) { Text = call.Label });
                    if (lineIndex >= replyPlayback.LineCount - 1 && Walkthrough is not null &&
                        BuildReferencedControlTarget(call, controlBounds, replyPlayback.Step ?? Math.Max(1, trigger.WalkthroughStep ?? 1), screenCaptures)
                        is { } controlTarget)
                    {
                        armedATargetThisTurn = true;
                        armedTargetLine = lineIndex;
                        Walkthrough.ArmTarget(controlTarget);
                        PrestartTheNextStep();
                    }
                }
                return;
            }
            switch (call.Name)
            {
                case "point" when call.LeadingNumbers() is [var x, var y, ..]:
                    PointAtReplyTarget(x, y, call.ScreenNumber, call.Label);
                    break;
                case "click" or "hover" when call.LeadingNumbers() is [var left, var top, var right, var bottom, ..]:
                    PointAtReplyTarget((left + right) / 2, (top + bottom) / 2, call.ScreenNumber, call.Label);
                    if (lineIndex >= replyPlayback.LineCount - 1)
                    {
                        armedATargetThisTurn = true;
                        armedTargetLine = lineIndex;
                        _ = ArmTargetAsync(call, left, top, right, bottom, replyPlayback.Step ?? Math.Max(1, trigger.WalkthroughStep ?? 1),
                            screenCaptures, cancellationToken);
                    }
                    break;
                case "clear":
                    cursorOverlayManager.ClearDrawing();
                    break;
                case "remember" or "forget" or "agent" or "agent_send" or "agent_stop" or "dictate" when trigger.IsWalkthrough:
                    Trace.WriteLine($"{call.Name}() refused: it only follows something the user said, not a walkthrough step.");
                    break;
                // dictate() switches the microphone on and types into the user's app.
                case "dictate":
                    HoldForTheUsersClick(call.Name, "Start dictating?", "Opens the dictation notepad and starts listening.", "Dictate",
                        "Start dictating", () =>
                        {
                            // While the reply still plays, the notepad waits until it has, so it can't hear Clicky.
                            if (replyPlayed || turnEnded) StartDictation?.Invoke();
                            else isDictationAsked = true;
                        });
                    break;
                case "remember" when call.Text(0) is { Length: > 0 } fact:
                    HoldForTheUsersClick(call.Name, "Remember this?", fact, "Remember", $"Remember: {fact}", () => Memory?.Remember(fact));
                    break;
                case "forget" when call.Text(0) is { Length: > 0 } words:
                    HoldForTheUsersClick(call.Name, "Forget what you remembered about this?", words, "Forget", $"Forget: {words}",
                        () => Memory?.Forget(words));
                    break;
                case "copy" when call.Text(0) is { } textToCopy:
                    if (turnHasUntrustedText)
                    {
                        isCardHeld = true;
                        Trace.WriteLine("copy() held for the user's click: page or app text was read recently.");
                        ShowResultCard("Copy this?", textToCopy, null, null); // The user's click copies it.
                    }
                    else CopyText(textToCopy);
                    break;
                case "suggest": // Its line is playing: the user is hearing this version now.
                    waitingEdit = new SuggestedEdit(call.Text(0)!, (editWaitingAtStart?.Number ?? 0) + 1, GetTargetWindow());
                    suggestedThisTurn = true;
                    break;
                // One card at a time: a later result() would close a held card, and with it the only way to copy or say yes.
                case "result" when isCardHeld:
                    Trace.WriteLine("result() card not shown: the held card stays up.");
                    break;
                case "open" when call.Text(0) is { } link:
                    // Settings pages open at once, unless a page or the web was read lately; a web link waits for the user's click:
                    // text on the screen, a page or the web could have asked for it, and a link can carry data out.
                    if (link.TrimStart().StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (turnHasUntrustedText)
                            HoldForTheUsersClick(call.Name, "Open this Settings page?", CompanionTurnContext.OneLine(link), "Open",
                                $"Open {CompanionTurnContext.OneLine(link)}", () => OpenLink(link));
                        else if (OpenLink(link)) openedPage = $"The Settings page you opened ({(link.Trim() is { Length: > 60 } longLink ? longLink[..60] : link.Trim())})";
                    }
                    // The card shows the parsed address on one line, so hidden or right-to-left characters can't disguise where it goes.
                    else if (CompanionActions.IsAllowedLink(link, out Uri? webUri)) ShowResultCard("Open this link?", CompanionTurnContext.OneLine(webUri!.AbsoluteUri), "Open", () =>
                    {
                        if (!OpenLink(link)) return;
                        // Only the host: the rest of a link the model wrote could carry text from the page into an [App] line.
                        string page = $"The web page they opened from your card ({webUri!.Host})";
                        // Opened while the reply still plays: it carries on once played. Later: now, unless another turn started.
                        if (!replyPlayed) openedPage = page;
                        else if (latestTurnId == thisTurnId && !cancellationToken.IsCancellationRequested) ContinueAfterOpen(page, screenCaptures);
                    });
                    break;
                case "agent" when call.Arguments.OfType<string>().ToArray() is [var jobTitle, var jobTask, ..]:
                    // A job writes files and runs for minutes: it starts only from the user's own click on its card.
                    if (AgentJobs is null) Trace.WriteLine("agent() skipped: background jobs aren't set up.");
                    else HoldForTheUsersClick(call.Name, $"Start a background job: {jobTitle}?", jobTask, "Start", $"Start job: {jobTitle}",
                        () => AgentJobs.Start(jobTitle, jobTask));
                    break;
                case "agent_send" when call.Arguments.OfType<string>().ToArray() is [var sendJobId, var jobMessage, ..]:
                    // Like starting one: a message to a running job goes only from the user's own click.
                    if (AgentJobs is null) Trace.WriteLine("agent_send() skipped: background jobs aren't set up.");
                    else HoldForTheUsersClick(call.Name, $"Send this to job {sendJobId}?", jobMessage, "Send", $"Send to job {sendJobId}: {jobMessage}", () =>
                    {
                        if (!AgentJobs.Send(sendJobId, jobMessage)) Trace.WriteLine($"agent_send() found no job {sendJobId}.");
                    });
                    break;
                case "agent_stop" when call.Text(0) is { } stopJobId:
                    if (AgentJobs is null) Trace.WriteLine("agent_stop() skipped: background jobs aren't set up.");
                    else HoldForTheUsersClick(call.Name, $"Stop background job {stopJobId}?", "The job stops where it is.", "Stop", $"Stop job {stopJobId}", () =>
                    {
                        if (!AgentJobs.Stop(stopJobId)) Trace.WriteLine($"agent_stop() found no running job {stopJobId}.");
                    });
                    break;
                case "result":
                    string[] resultTexts = call.Arguments.OfType<string>().ToArray();
                    if (resultTexts.Length > 0)
                        ShowResultCard(resultTexts.Length >= 2 ? resultTexts[0] : "", resultTexts.Length >= 2 ? resultTexts[1] : resultTexts[0], null, null);
                    break;
                case var name when ScreenMarkBuilder.DrawingCallNames.Contains(name):
                    if (ScreenMarkBuilder.FromCall(call, screenCaptures) is { } mark) cursorOverlayManager.Draw(mark);
                    else Trace.TraceWarning($"Reply mark skipped (missing numbers or screen): {call}");
                    break;
                default:
                    Trace.WriteLine($"Reply call not handled: {call}");
                    break;
            }
        }

        void PointAtReplyTarget(double x, double y, int? screenNumber, string? label)
        {
            if (CompanionScreenQuestion.ResolveScreenshotPoint(new ScreenshotPixelCoordinate(x, y), screenNumber, screenCaptures)
                is not { } pointTarget) return;
            Trace.WriteLine($"Pointing at \"{label}\" ({pointTarget.X}, {pointTarget.Y}) physical px.");
            cursorOverlayManager.PointAt(pointTarget.X, pointTarget.Y, label);
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.Pointed, label ?? "");
        }

        async Task PlayTheReplyAsItArrivesAsync()
        {
            await foreach (string textDelta in textDeltas.Reader.ReadAllAsync()) replyPlayback.AddText(textDelta); // Ends with the backend.
        }

        try
        {
            if (delayBeforeCapture > TimeSpan.Zero) await Task.Delay(delayBeforeCapture, cancellationToken);
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.CaptureStarted, happenedAt: captureStartedAt);
            screenCaptures = await (screenCapturesTask
                ?? CaptureScreens(cancellationToken))
                .WaitAsync(cancellationToken);
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.CaptureDone);
            screenTextRead ??= ShouldReadScreenText() ? ReadScreenText(screenCaptures) : null;
            if (highlight is not null)
            {
                (screenCaptures, highlightLine) = await ApplyHighlightAsync(screenCaptures, highlight);
                // Text read out of another app is untrusted like a page's.
                if (highlightLine?.Contains("; text there:", StringComparison.Ordinal) == true) MarkUntrusted("highlight");
            }

            Task playingTheReply = PlayTheReplyAsItArrivesAsync();
            RoutedChatResponse routedResponse;
            try
            {
                string? pageLine = pageRead is null ? null : await pageRead;
                if (pageLine is not null) MarkUntrusted("page");
                long screenTextWaitStart = Stopwatch.GetTimestamp();
                string? screenTextLine = screenTextRead is null ? null : await screenTextRead.WaitAsync(cancellationToken);
                TimeSpan screenTextWait = Stopwatch.GetElapsedTime(screenTextWaitStart);
                outlineForTurn = TakeReadyControlOutline(ref outlineRead);
                if (outlineForTurn is not null)
                {
                    appNotes = [.. appNotes, outlineForTurn.ContextLine];
                    MarkUntrusted("outline");
                }
                if (turnHasUntrustedText) appNotes = [.. appNotes, HeldCopyNote];
                string turnContext = CompanionTurnContext.Build(DateTime.Now, frontApp, isVoice, trigger.WalkthroughStep,
                    [.. appNotes, editNote, highlightLine ?? "", pageLine ?? "", conversationHistory.EarlierSummary ?? "", .. TurnContextSources.SelectMany(source => source())]);
                if (screenTextLine is not null) turnContext += "\n" + screenTextLine;
                CompanionChatRequest request = CompanionScreenQuestion.BuildChatRequest(userPrompt, screenCaptures, conversationHistory.GetExchanges())
                    with
                    {
                        TurnContext = turnContext, HistoryVersion = conversationHistory.Version, OnWebContent = () => MarkUntrusted("web"),
                        OnTokenUsage = usage => TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.TokensUsed, usage.ToString())
                    };
                // Keyword routing (E12 T12.5): a question picks its backend; a walkthrough's follow-ups stay with the one it picked.
                ChatBackendKind? chosenBackend = trigger.IsWalkthrough ? walkthroughBackend : chatBackendRouter.ChooseBackendForQuestion(userQuestion);
                if (!trigger.IsWalkthrough) walkthroughBackend = chosenBackend;
                if (chosenBackend is not null) chatBackendRouter.DiscardPrestarted(keep: chosenBackend);
                TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.RequestBuilt,
                    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"OCR wait {screenTextWait.TotalSeconds:0.00} s"));
                routedResponse = await chatBackendRouter.GetResponseAsync(CompanionJobKind.Answer, request,
                    cancellationToken, textDelta =>
                    {
                        TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.TextDelta, textDelta);
                        textDeltas.Writer.TryWrite(textDelta);
                    }, chosenBackend);
                turnToSave = (request, routedResponse);
                if (turnReadUntrustedText) untrustedTextAtVersion = conversationHistory.Version;
            }
            finally
            {
                textDeltas.Writer.TryComplete();
                await playingTheReply; // Every streamed piece is in the bubble and queued for speech.
            }
            cancellationToken.ThrowIfCancellationRequested();
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.ReplyReady, routedResponse.ResponseText);
            Trace.WriteLine($"Question answered by {routedResponse.AnsweringBackendKind}.");
            // The raw reply, marks included: the only way to see what the model actually wrote when a turn misbehaves.
            if (ClickyLogFile.LogText)
                Trace.WriteLine($"Reply text ({routedResponse.AnsweringBackendKind}): {routedResponse.ResponseText.ReplaceLineEndings(" | ")}");

            replyPlayback.Finish(routedResponse.ResponseText);
            string? replaceLine = replyPlayback.IsReplaceAsked ? await ReplaceTheSelectionAsync(editWaitingAtStart, trigger, userQuestion) : null;
            conversationHistory.Record(historyUserText, $"{replyPlayback.HistoryText}\n{replaceLine}".Trim());
            bubbleText = $"{replyPlayback.VisibleText}\n{replaceLine}".Trim();
            TurnFinished?.Invoke(userQuestion, bubbleText, isVoice, routedResponse.AnsweringBackendKind.ToString());
            // Responding (or Idle) before pointing: both draw the triangle, which the spinner would hide during the flight.
            if (!replyPlayback.HasStartedSpeaking) interactionStateMachine.Apply(CompanionInteractionTrigger.InteractionEnded);
            // Spoken: the bubble grows line by line as each is heard, and holds once the last has played.
            if (!replyPlayback.HasStartedSpeaking) ShowFinishedResponse(bubbleText);
            walkthroughStep = replyPlayback.Step ?? trigger.WalkthroughStep ?? walkthroughStep;
            await replyPlayback.WaitUntilPlayedAsync();
            replyPlayed = true;
            if (replyPlayback.HasStartedSpeaking && !cancellationToken.IsCancellationRequested) ShowFinishedResponse(bubbleText);
            if (replaceLine is not null && speaker is not null) await SpeakLineAsync(speaker, replaceLine, cancellationToken);
            if (!trigger.IsWalkthrough && !suggestedThisTurn) waitingEdit = null; // They moved on (or it was just pasted).
            if (isDictationAsked && !cancellationToken.IsCancellationRequested) StartDictation?.Invoke(); // Its card was clicked mid-reply.
            WatchForTheNextStep(replyPlayback, armedATargetThisTurn, openedPage, screenCaptures, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            replyPlayback.Stop();
            bubbleText = ""; // Interrupted by a new press (or by meeting notes or the notepad), which now owns the state and the overlay.
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.Cancelled);
            Trace.WriteLine("Answer cancelled (a new press, meeting notes or the notepad).");
        }
        catch (Exception exception)
        {
            replyPlayback.Stop();
            Trace.TraceWarning($"Question failed: {exception}");
            bubbleText = $"Pointling couldn't answer: {exception.Message}";
            TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.Failed, bubbleText);
            interactionStateMachine.Apply(speaker is null
                ? CompanionInteractionTrigger.InteractionEnded : CompanionInteractionTrigger.ReplyReady);
            ShowFinishedResponse(bubbleText);
            if (speaker is not null) await SpeakErrorLineAsync(speaker, cancellationToken);
        }

        turnEnded = true; // A dictate() card clicked from now on starts the notepad at once.
        if (speaker is not null) speaker.SoundStarted -= logFirstSound;
        cursorOverlayManager.PointerLanded -= logPointerLanded;
        TurnEventLog.Append(thisTurnId, CompanionTurnEventKind.TurnEnded);
        string timingLine = CompanionTurnTiming.Describe(TurnEventLog.ReadTurn(thisTurnId));
        Trace.WriteLine(timingLine);
        if (turnToSave is { } saved && ShouldSaveTurns())
            SaveTurn(thisTurnId, saved.Request, saved.Response.ResponseText, saved.Response.AnsweringBackendKind.ToString(), timingLine);
        if (currentAnswerCancellation == answerCancellation)
        {
            currentAnswerCancellation = null;
            isRunning = false;
        }
        if (cancellationToken.IsCancellationRequested) return bubbleText;
        interactionStateMachine.Apply(CompanionInteractionTrigger.InteractionEnded);
        cursorOverlayManager.ScheduleTransientHide();
        return bubbleText;
    }

    /// <summary>The highlighter stroke painted into its screen's capture, and the [highlight] line describing it.</summary>
    private async Task<(IReadOnlyList<CompanionScreenCapture> Captures, string? Line)> ApplyHighlightAsync(
        IReadOnlyList<CompanionScreenCapture> screenCaptures, HighlightStroke stroke)
    {
        int captureIndex = -1;
        for (int index = 0; index < screenCaptures.Count; index++)
            if (screenCaptures[index].CapturedMonitor.Contains(stroke.Points[0].X, stroke.Points[0].Y)) captureIndex = index;
        if (captureIndex < 0) return (screenCaptures, null);
        CompanionScreenCapture capture = screenCaptures[captureIndex];
        CompanionScreenCapture[] painted = [.. screenCaptures];
        try
        {
            painted[captureIndex] = HighlightGesture.PaintInto(capture, stroke);
        }
        catch (Exception exception)
        {
            // Only the painting is lost: the turn still gets the screenshot and the words describing the stroke.
            Trace.TraceWarning($"Couldn't paint the highlight into the screenshot: {exception.Message}");
        }
        string described = HighlightGesture.Describe(stroke, capture.CapturedMonitor.Bounds);
        string? text = await ReadTextUnderHighlight(stroke);
        string screen = screenCaptures.Count > 1 ? $" on screen {captureIndex + 1}" : "";
        string line = $"[highlight] while asking, they {described}{screen} (it's drawn in the screenshot)" + (text is null ? "" : $"; text there: \"{text}\"");
        Trace.WriteLine($"Highlight: they {described}{screen}{(text is null ? "" : " (text under it read)")}."); // Not the text itself: the log is a file.
        return (painted, line);
    }

    /// <summary>
    /// A click/hover target in the reply's last line: snap its box to the real control, then arm it, and prestart the next
    /// step's Claude process while the user reaches for the mouse (Claude's prestart matches on the prompt alone).
    /// </summary>
    private async Task ArmTargetAsync(ProgramCall call, double left, double top, double right, double bottom, int step,
        IReadOnlyList<CompanionScreenCapture> screenCaptures, CancellationToken cancellationToken)
    {
        if (Walkthrough is null || CompanionScreenQuestion.CaptureForScreen(call.ScreenNumber, screenCaptures) is not { } capture) return;
        // Both resolve: they use the same screen rule as the capture found above.
        Point topLeft = CompanionScreenQuestion.ResolveScreenshotPoint(
            new ScreenshotPixelCoordinate(Math.Min(left, right), Math.Min(top, bottom)), call.ScreenNumber, screenCaptures)!.Value;
        Point bottomRight = CompanionScreenQuestion.ResolveScreenshotPoint(
            new ScreenshotPixelCoordinate(Math.Max(left, right), Math.Max(top, bottom)), call.ScreenNumber, screenCaptures)!.Value;
        Rect box = new(topLeft, bottomRight);
        PixelRect monitorBounds = capture.CapturedMonitor.Bounds;
        Rect? snapped = await SnapToControl(box,
            new Rect(monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, monitorBounds.Height));
        if (cancellationToken.IsCancellationRequested) return;
        Walkthrough.ArmTarget(new GuidedTarget(snapped ?? box, call.Label ?? "the target", call.Name == "hover", step, monitorBounds,
            capture.CapturedMonitor.DpiScaleX));
        PrestartTheNextStep();
    }

    /// <summary>
    /// After a reply has played: a step without a target whose last line tells the user to do something arms the step
    /// watcher; any marks left on screen are watched so they go once the screen changes under them.
    /// </summary>
    private void WatchForTheNextStep(ReplyPlayback replyPlayback, bool armedATarget, string? openedPage,
        IReadOnlyList<CompanionScreenCapture> screenCaptures, CancellationToken cancellationToken)
    {
        if (Walkthrough is null || cancellationToken.IsCancellationRequested) return;
        if (screenCaptures.FirstOrDefault(capture => capture.IsCursorScreen) is not { } cursorCapture) return;
        PixelRect monitorBounds = cursorCapture.CapturedMonitor.Bounds;
        if (!armedATarget && openedPage is not null) ContinueAfterOpen(openedPage, screenCaptures);
        else if (!armedATarget && replyPlayback.HasMarks && GuidedWalkthrough.IsInstruction(replyPlayback.LastLineText))
        {
            Walkthrough.ArmStepWatch(monitorBounds, Math.Max(1, walkthroughStep));
            PrestartTheNextStep();
        }
        if (cursorOverlayManager.HasDrawing) Walkthrough.WatchDrawing(monitorBounds);
    }

    private void ContinueAfterOpen(string whatOpened, IReadOnlyList<CompanionScreenCapture> screenCaptures)
    {
        if (Walkthrough is null || screenCaptures.FirstOrDefault(capture => capture.IsCursorScreen) is not { } cursorCapture) return;
        Walkthrough.ContinueAfterOpen(cursorCapture.CapturedMonitor.Bounds, Math.Max(1, walkthroughStep), whatOpened);
        PrestartTheNextStep();
    }

    /// <summary>
    /// Starts the next step's CLI while the user reaches for the mouse. The step's screenshots don't exist yet: Claude's prestart
    /// matches on the prompt alone, and Codex's reserves one image file per monitor and gets the pictures at send time.
    /// </summary>
    private void PrestartTheNextStep() =>
        chatBackendRouter.Prestart(CompanionJobKind.Answer, CompanionSystemPrompts.CompanionVoiceResponseSystemPrompt,
            displayMonitorCatalog.Monitors.Select(_ => new LabeledScreenshotImage([], "")).ToArray());

    /// <summary>
    /// replace(): pastes the suggested edit the user heard over their selection, or copies it when it can't (another window in
    /// front, an admin app, Clicky's own panel). Allowed after page or app text too: only the version the user just heard and
    /// agreed to can go in, and Ctrl+Z takes it out. Returns the line telling them which happened.
    /// </summary>
    private async Task<string?> ReplaceTheSelectionAsync(SuggestedEdit? edit, TurnTrigger trigger, string userWords)
    {
        // The user's own words must say yes: text on screen or a page can steer the model's reply, not the transcript.
        if (trigger.IsWalkthrough || edit is null || !IsAYes(userWords))
        {
            Trace.WriteLine("replace() skipped: it only follows the user's own yes to a suggested edit.");
            return null;
        }
        waitingEdit = null;
        // A terminal runs pasted lines as commands: there the user pastes it themselves.
        if (edit.Window == IntPtr.Zero || IsTerminalWindow(edit.Window))
        {
            CopyText(edit.Text);
            Trace.WriteLine("replace(): no app window to paste into safely; copied instead.");
            return PasteItYourselfLine;
        }
        TextInsertionResult result = await InsertText(edit.Window, edit.Text);
        Trace.WriteLine($"replace(): {result}.");
        return result == TextInsertionResult.Inserted ? ReplacedLine : PasteItYourselfLine;
    }

    private static Task SpeakErrorLineAsync(ITextToSpeechSpeaker textToSpeechSpeaker, CancellationToken cancellationToken) =>
        SpeakLineAsync(textToSpeechSpeaker, SpokenErrorLine, cancellationToken);

    private static async Task SpeakLineAsync(ITextToSpeechSpeaker textToSpeechSpeaker, string line, CancellationToken cancellationToken)
    {
        try
        {
            await textToSpeechSpeaker.SpeakAsync(line, cancellationToken);
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException) Trace.TraceWarning($"Couldn't speak {(ClickyLogFile.LogText ? $"\"{line}\"" : $"a {line.Length}-character line")}: {exception.Message}");
        }
    }

    private void ShowFinishedResponse(string responseText)
    {
        cursorOverlayManager.ShowResponseText(responseText);
        cursorOverlayManager.FinishResponse();
    }

    /// <summary>The backends, reading the current settings on each question so any config change (panel or file) applies.</summary>
    public static ChatBackendRouter CreateRouter(ClickyConfigurationStore clickyConfigurationStore) =>
        new(() => clickyConfigurationStore.CurrentConfiguration.JobRouting,
        [
            new ClaudeCodeCliChatBackend(() => clickyConfigurationStore.CurrentConfiguration.ClaudeCodeCli),
            new CodexCliChatBackend(() => clickyConfigurationStore.CurrentConfiguration.CodexCli),
            new ApiEndpointChatBackend(() => clickyConfigurationStore.CurrentConfiguration.ApiEndpoint)
        ], RoutingEmbeddingClassifier.GetOrStartLoading);

    /// <summary>A press read belongs to one voice turn; typed questions and follow-ups start their own read.</summary>
    internal static Task<Automation.UiaOutlineSnapshot?>? TakeControlOutlineRead(ref Task<Automation.UiaOutlineSnapshot?>? pressRead,
        bool usePressRead, Func<Task<Automation.UiaOutlineSnapshot?>?> startRead)
    {
        Task<Automation.UiaOutlineSnapshot?>? turnRead = usePressRead ? pressRead : startRead();
        pressRead = null;
        return turnRead;
    }

    /// <summary>Called after the existing capture/page waits: an unfinished outline is dropped, never awaited or reused.</summary>
    internal static Automation.UiaOutlineSnapshot? TakeReadyControlOutline(ref Task<Automation.UiaOutlineSnapshot?>? turnRead)
    {
        Task<Automation.UiaOutlineSnapshot?>? readyRead = turnRead;
        turnRead = null;
        if (readyRead?.IsFaulted == true) _ = readyRead.Exception;
        return readyRead?.IsCompletedSuccessfully == true ? readyRead.Result : null;
    }

    /// <summary>A cancelled turn or a reference absent from this turn's sent outline cannot affect the overlay.</summary>
    internal static Rect? ResolveControlReferenceCall(ProgramCall call, Automation.UiaOutlineSnapshot? outlineForTurn,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return null;
        if (Automation.ControlReferenceResolver.TryResolve(call, outlineForTurn, out Rect controlBounds)) return controlBounds;
        Trace.WriteLine($"Reply control reference skipped (unknown or stale): {call}");
        return null;
    }

    /// <summary>Reference bounds are already physical pixels: keep them exact and choose the monitor they overlap most.</summary>
    internal static GuidedTarget? BuildReferencedControlTarget(ProgramCall call, Rect controlBounds, int step,
        IReadOnlyList<CompanionScreenCapture> screenCaptures)
    {
        CompanionScreenCapture? targetCapture = null;
        double largestIntersectionArea = 0;
        foreach (CompanionScreenCapture capture in screenCaptures)
        {
            PixelRect monitorBounds = capture.CapturedMonitor.Bounds;
            Rect intersection = Rect.Intersect(controlBounds, new Rect(monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, monitorBounds.Height));
            if (intersection.IsEmpty) continue;
            double intersectionArea = intersection.Width * intersection.Height;
            if (intersectionArea <= largestIntersectionArea) continue;
            largestIntersectionArea = intersectionArea;
            targetCapture = capture;
        }
        return targetCapture is null ? null : new GuidedTarget(controlBounds, call.Label ?? "the target", call.Name == "hover", step,
            targetCapture.CapturedMonitor.Bounds, targetCapture.CapturedMonitor.DpiScaleX);
    }
}
