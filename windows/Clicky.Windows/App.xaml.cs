using System.Windows;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Clicky.Windows.Tray;
using Clicky.Windows.Voice;

namespace Clicky.Windows;

/// <summary>
/// Tray-only app entry point (the Windows counterpart of leanring_buddyApp.swift +
/// CompanionAppDelegate). There is no main window; Clicky lives in the system tray, and a
/// left-click on the tray icon toggles the floating companion panel.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// Named mutex that keeps a second copy of Clicky from starting. Two copies
    /// would install two keyboard hooks and draw two cursors.
    /// </summary>
    private const string SingleInstanceMutexName = "Clicky.Windows.SingleInstance";

    private Mutex? singleInstanceMutex;
    private ClickyConfigurationStore? clickyConfigurationStore;
    private CompanionPanelWindow? companionPanelWindow;
    private TrayContextMenu? trayContextMenu;
    private TrayIconManager? trayIconManager;
    private DisplayMonitorCatalog? displayMonitorCatalog;
    private CursorOverlayManager? cursorOverlayManager;
    private GlobalPushToTalkKeyboardHook? pushToTalkKeyboardHook;
    private ISpeechToTextTranscriber? speechToTextTranscriber;
    private PushToTalkDictation? pushToTalkDictation;
    private MicrophoneRecorder? microphoneRecorder;
    private DictationNotepadSession? dictationNotepadSession;
    private IDictationCorrector? dictationCorrector; // null when dictation polish is off
    private DictationSpeechToText? dictationSpeechToText;
    private ITextToSpeechSpeaker? textToSpeechSpeaker;
    private readonly CancellationTokenSource appExitCancellation = new();
    private TypedScreenQuestionRunner? typedScreenQuestionRunner;
    private GlobalMouseHook? globalMouseHook;
    private GuidedWalkthrough? guidedWalkthrough;
    private HighlightGesture? highlightGesture;
    private Clicky.Windows.Agents.AgentJobManager? agentJobManager;
    private ConversationLog? conversationLog;
    private HistoryPeekWindow? historyPeekWindow;

    protected override void OnStartup(StartupEventArgs startupEventArgs)
    {
        base.OnStartup(startupEventArgs);

        singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool isFirstRunningInstance);
        if (!isFirstRunningInstance)
        {
            Shutdown();
            return;
        }

        ClickyLogFile.Start();
        clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreateDefault();
        displayMonitorCatalog = new DisplayMonitorCatalog();
        Console.WriteLine($"Clicky config loaded from {clickyConfigurationStore.ConfigurationFilePath}");
        ModelFileDownload.UseModelsFolder(clickyConfigurationStore.CurrentConfiguration.ModelsFolder);
        Console.WriteLine($"Clicky models folder: {ModelFileDownload.ModelsFolderPath}");

        companionPanelWindow = new CompanionPanelWindow(clickyConfigurationStore);
        companionPanelWindow.QuitRequested += Shutdown;
        cursorOverlayManager = new CursorOverlayManager(displayMonitorCatalog,
            clickyConfigurationStore.CurrentConfiguration.IsClickyCursorAlwaysVisible);
        cursorOverlayManager.CompanionStatusChanged += companionPanelWindow.SetCompanionStatus;
        clickyConfigurationStore.ConfigurationChanged += ApplyShowClickySetting;
        SyncStartWithWindowsFromRegistry();
        clickyConfigurationStore.ConfigurationChanged += ApplyStartWithWindowsSetting;

        speechToTextTranscriber = SpeechToTextTranscriberFactory.Create(clickyConfigurationStore.CurrentConfiguration.Voice);
        speechToTextTranscriber.StatusChanged += status => Dispatcher.BeginInvoke(() => companionPanelWindow.SetVoiceNote(status));
        speechToTextTranscriber.Prepare(clickyConfigurationStore.CurrentConfiguration.Voice);
        textToSpeechSpeaker = new KokoroLocalSpeaker { PrerenderedLines = SpokenFillers.Phrases };
        textToSpeechSpeaker.StatusChanged += status => Dispatcher.BeginInvoke(() => companionPanelWindow.SetVoiceNote(status));
        textToSpeechSpeaker.Prepare(clickyConfigurationStore.CurrentConfiguration.Voice);
        microphoneRecorder = new MicrophoneRecorder { KeepOpenAfterRecording = GetMicrophoneKeepOpenTime(clickyConfigurationStore.CurrentConfiguration.Voice) };
        clickyConfigurationStore.ConfigurationChanged += ApplyVoiceSettings;
        // One owner for the voice state and one answer path, shared by push-to-talk and the typed question.
        CompanionInteractionStateMachine companionInteractionStateMachine = new(cursorOverlayManager.SetVoiceState);
        TypedScreenQuestionRunner typedScreenQuestionRunner = new(cursorOverlayManager, displayMonitorCatalog,
            TypedScreenQuestionRunner.CreateRouter(clickyConfigurationStore), new CompanionConversationHistory(),
            companionInteractionStateMachine, textToSpeechSpeaker);
        _ = ShowAnswersInPanelAsync(typedScreenQuestionRunner.TurnEventLog.Follow(0, appExitCancellation.Token));
        // Guided walkthroughs (E11): the user's clicks and scrolls on screen move a step-by-step answer on.
        globalMouseHook = new GlobalMouseHook();
        CursorOverlayManager overlayManager = cursorOverlayManager;
        guidedWalkthrough = new GuidedWalkthrough(globalMouseHook, new ScreenSettleWaiter(), new GuidedWalkthroughHost
        {
            DrawTarget = overlayManager.Draw,
            RemoveTarget = () => overlayManager.RemoveMarks(ScreenMarkKind.TargetRing),
            ClearDrawing = overlayManager.ClearDrawing,
            HasDrawing = () => overlayManager.HasDrawing,
            InterruptTurn = typedScreenQuestionRunner.StopCurrentTurn,
            StartFollowUp = trigger => typedScreenQuestionRunner.AnswerFollowUpAsync(trigger),
            IsTalkKeyHeld = () => companionInteractionStateMachine.CurrentState == CompanionVoiceState.Listening
        });
        typedScreenQuestionRunner.Walkthrough = guidedWalkthrough;
        typedScreenQuestionRunner.Memory = new CompanionMemory(CompanionMemory.PathNextTo(clickyConfigurationStore.ConfigurationFilePath));
        ClickyConfigurationStore configurationStore = clickyConfigurationStore;
        typedScreenQuestionRunner.ShouldReadBrowserPage = () => configurationStore.CurrentConfiguration.ReadBrowserPage;
        typedScreenQuestionRunner.ShouldReadControlOutline = () => configurationStore.CurrentConfiguration.ReadControlOutline;
        typedScreenQuestionRunner.ShouldSaveTurns = () => configurationStore.CurrentConfiguration.SaveTurns;
        typedScreenQuestionRunner.GetWaitingPhraseDelay = () =>
            configurationStore.CurrentConfiguration.Voice.WaitingPhraseDelaySeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null;
        // The history peek at the top of the screen: every answered turn is saved (encrypted, text only) and shown there.
        HistorySettings historySettings = clickyConfigurationStore.CurrentConfiguration.History;
        ConversationLog history = new(ConversationLog.FolderNextTo(clickyConfigurationStore.ConfigurationFilePath)) { Keep = historySettings.Keep };
        history.DeleteOlderThan(historySettings.RetentionDays);
        HistoryPeekWindow peek = new(displayMonitorCatalog, history, () => configurationStore.CurrentConfiguration.PushToTalkShortcut);
        peek.Show();
        peek.Apply(historySettings);
        typedScreenQuestionRunner.TurnFinished = (question, reply, isVoice, backend) =>
        {
            try
            {
                (ConversationSession session, ConversationTurn turn) = history.Append(question, reply, isVoice, backend);
                peek.AddTurn(session, turn);
            }
            catch (Exception exception)
            {
                // The answer was already given; a history problem must not turn it into a failed turn.
                Console.WriteLine($"Couldn't add the turn to the history: {exception}");
            }
        };
        conversationLog = history;
        historyPeekWindow = peek;
        clickyConfigurationStore.ConfigurationChanged += ApplyHistorySettings;
        // Background jobs: a finished one is announced (when Clicky isn't talking) and its summary shown on a card.
        ITextToSpeechSpeaker speaker = textToSpeechSpeaker;
        agentJobManager = new Clicky.Windows.Agents.AgentJobManager(() => configurationStore.CurrentConfiguration.Agents,
            () => configurationStore.CurrentConfiguration.ClaudeCodeCli, () => configurationStore.CurrentConfiguration.CodexCli,
            job => Dispatcher.BeginInvoke(() =>
            {
                string headline = job.Status switch
                {
                    Clicky.Windows.Agents.AgentJobStatus.Done => $"{job.Title} is done.",
                    Clicky.Windows.Agents.AgentJobStatus.NeedsYou => $"{job.Title} has a question for you.",
                    _ => $"{job.Title} didn't work out."
                };
                ResultCardWindow.Show(headline, $"{job.LastMessage}\n\n**Folder:** {job.Folder}");
                if (companionInteractionStateMachine.CurrentState == CompanionVoiceState.Idle) _ = speaker.SpeakAsync(headline, CancellationToken.None);
            }));
        typedScreenQuestionRunner.AgentJobs = agentJobManager;
        agentJobManager.JobsChanged += () => Dispatcher.BeginInvoke(() => companionPanelWindow.SetJobs(agentJobManager.Jobs));
        companionPanelWindow.StopJobsRequested += () => { foreach (var job in agentJobManager.Jobs) agentJobManager.Stop(job.Id); };
        companionPanelWindow.JobsFolder = agentJobManager.JobsRootFolder;
        highlightGesture = new HighlightGesture(globalMouseHook, overlayManager.ShowHighlightTrail, overlayManager.HideHighlightTrail);
        HighlightGesture highlighter = highlightGesture;
        pushToTalkDictation = new PushToTalkDictation(cursorOverlayManager, speechToTextTranscriber,
            companionPanelWindow.SetVoiceNote, Dispatcher, microphoneRecorder, interactionStateMachine: companionInteractionStateMachine,
            answerTranscriptAsync: (transcript, turnId, cancellationToken) =>
                typedScreenQuestionRunner.AnswerAsync(transcript, callerCancellationToken: cancellationToken, turnId: turnId,
                    screenCapturesTask: typedScreenQuestionRunner.TakeCaptureFromPress()),
            turnEventLog: typedScreenQuestionRunner.TurnEventLog,
            onReleaseWithoutQuestion: typedScreenQuestionRunner.DiscardPrestartedAnswer);
        this.typedScreenQuestionRunner = typedScreenQuestionRunner;

        // An invalid shortcut falls back to ctrl+alt (TryParse's out value); the panel explains why.
        PushToTalkShortcut.TryParse(clickyConfigurationStore.CurrentConfiguration.PushToTalkShortcut, out PushToTalkShortcut pushToTalkShortcut);
        pushToTalkKeyboardHook = new GlobalPushToTalkKeyboardHook(pushToTalkShortcut);
        // Hold to talk, or double-tap to listen hands-free until the next tap (E10 T10.9).
        PushToTalkGestureRecognizer pushToTalkGestureRecognizer = new();
        System.Diagnostics.Stopwatch gestureClock = System.Diagnostics.Stopwatch.StartNew();
        System.Windows.Threading.DispatcherTimer handsFreeCapTimer = new();
        void ApplyGesture(PushToTalkGestureAction? gestureAction)
        {
            switch (gestureAction)
            {
                case PushToTalkGestureAction.StartListening:
                    // Like the Mac: talking over Clicky cancels its answer and cuts its speech off.
                    typedScreenQuestionRunner.InterruptCurrentAnswer();
                    pushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
                    // While the microphone opens; the screen is captured while the user talks (E10 T10.2).
                    typedScreenQuestionRunner.CaptureOnPress();
                    highlighter.Begin(); // Moving the mouse while talking highlights what "this" is (E11 T11.23).
                    break;
                case PushToTalkGestureAction.StopAndAnswer:
                    typedScreenQuestionRunner.SetHighlightForNextVoiceTurn(highlighter.End());
                    pushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Released);
                    break;
                case PushToTalkGestureAction.StopAndDiscard:
                    highlighter.End();
                    pushToTalkDictation.DiscardRecording();
                    break;
            }
            handsFreeCapTimer.Stop();
            if (pushToTalkGestureRecognizer.HandsFreeDeadline is { } handsFreeDeadline)
            {
                if (gestureAction is null) companionPanelWindow.SetVoiceNote("Listening hands-free. Tap the shortcut again to send.");
                handsFreeCapTimer.Interval = TimeSpan.FromTicks(Math.Max(1, (handsFreeDeadline - gestureClock.Elapsed).Ticks));
                handsFreeCapTimer.Start();
            }
        }
        handsFreeCapTimer.Tick += (_, _) => ApplyGesture(pushToTalkGestureRecognizer.HandleTimeElapsed(gestureClock.Elapsed));
        // Raised on the hook thread, which must return fast; the overlay lives on the UI thread.
        // The time is taken here, when the key moved: the UI thread can be busy for a while starting to listen, and a tap
        // timed on arrival there would look like a hold.
        pushToTalkKeyboardHook.ShortcutTransitioned += shortcutTransition =>
        {
            TimeSpan transitionTime = gestureClock.Elapsed;
            Dispatcher.BeginInvoke(() =>
            {
                // While the dictation notepad listens, ctrl+alt (part of its own shortcut) is not a question.
                if (dictationNotepadSession?.IsListening == true) return;
                PushToTalkGestureAction? gestureAction = pushToTalkGestureRecognizer.Handle(shortcutTransition, transitionTime);
                // Tap and gap timings vary by person and shortcut; this line is how they get tuned.
                Console.WriteLine($"Push-to-talk {shortcutTransition} at {transitionTime.TotalMilliseconds:F0} ms -> " +
                    $"{gestureAction?.ToString() ?? (pushToTalkGestureRecognizer.IsHandsFree ? "hands-free" : "nothing")}");
                ApplyGesture(gestureAction);
            });
        };
        // The dictation notepad (E12): its shortcut starts it, and pressed again types the note into the app that was in front.
        dictationSpeechToText = new DictationSpeechToText(speechToTextTranscriber);
        dictationSpeechToText.StatusChanged += status => Dispatcher.BeginInvoke(() => companionPanelWindow?.SetVoiceNote(status));
        ApplyDictationSettings(clickyConfigurationStore.CurrentConfiguration);
        dictationNotepadSession = new DictationNotepadSession(microphoneRecorder, dictationSpeechToText, () =>
            {
                dictationCorrector?.Prepare(); // Retries a model that failed to load.
                return dictationCorrector;
            },
            targetWindow => new DictationNotepadWindow(targetWindow, clickyConfigurationStore), TextInsertion.ForegroundWindow, TextInsertion.InsertAsync,
            () => $"Press {clickyConfigurationStore.CurrentConfiguration.Dictation.Shortcut} to type it in, Esc to cancel.", TextInsertion.CopyPrivately);
        DictationNotepadSession dictation = dictationNotepadSession;
        async void StartOrFinishDictation()
        {
            try
            {
                if (dictation.IsListening)
                {
                    await dictation.StopAndInsertAsync();
                    return;
                }
                // ctrl+alt+space begins as a ctrl+alt press, which started a push-to-talk recording: drop it quietly.
                pushToTalkGestureRecognizer.Cancel();
                handsFreeCapTimer.Stop();
                highlighter.End();
                await pushToTalkDictation.DiscardRecording();
                typedScreenQuestionRunner.InterruptCurrentAnswer(); // Clicky stops talking, so the note can't pick up its voice.
                await dictation.StartAsync();
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Dictation notepad failed: {exception}");
            }
        }
        typedScreenQuestionRunner.StartDictation = () => Dispatcher.BeginInvoke(() => { if (!dictation.IsListening) StartOrFinishDictation(); });
        pushToTalkKeyboardHook.DictationShortcutTransitioned += shortcutTransition =>
        {
            if (shortcutTransition == PushToTalkShortcutTransition.Pressed) Dispatcher.BeginInvoke(StartOrFinishDictation);
        };
        if (!pushToTalkKeyboardHook.Start())
        {
            Console.WriteLine("Clicky couldn't install its push-to-talk keyboard hook.");
        }

        clickyConfigurationStore.ConfigurationChanged += ApplyPushToTalkShortcutSetting;
        clickyConfigurationStore.ConfigurationChanged += ApplyDictationSettings;

        PointingTestTour pointingTestTour = new(cursorOverlayManager, displayMonitorCatalog);
        trayContextMenu = new TrayContextMenu(clickyConfigurationStore, askAboutScreenRequested: typedScreenQuestionRunner.Run,
            testPointingRequested: pointingTestTour.Run, speakTestLineRequested: SpeakTestLine,
            saveDebugScreenshotsRequested: SaveDebugScreenshots, quitRequested: Shutdown,
            showConversationRequested: peek.ShowFromTray, clearConversationHistoryRequested: ClearConversationHistory);
        trayIconManager = new TrayIconManager(trayContextMenu.ContextMenuStrip);
        trayIconManager.TrayIconLeftClicked += companionPanelWindow.TogglePanel;
        clickyConfigurationStore.WatchForHandEdits(Dispatcher);
        // Once startup has settled: pay the first press's one-time costs now (E12 T12.4).
        Dispatcher.BeginInvoke(async () => await StartupWarmUp.RunAsync(cursorOverlayManager, displayMonitorCatalog, microphoneRecorder),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void ApplyShowClickySetting(ClickyConfiguration clickyConfiguration)
    {
        cursorOverlayManager?.SetCursorAlwaysVisible(clickyConfiguration.IsClickyCursorAlwaysVisible);
    }

    /// <summary>The registry is the truth on start (the user may have removed the value, or moved the exe).</summary>
    private void SyncStartWithWindowsFromRegistry()
    {
        bool isRegistered;
        try
        {
            isRegistered = WindowsStartupRegistration.IsEnabled();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Couldn't read the Start with Windows setting: {exception.Message}");
            return;
        }

        if (clickyConfigurationStore!.CurrentConfiguration.StartWithWindows != isRegistered)
            clickyConfigurationStore.UpdateAndSave(configuration => configuration.StartWithWindows = isRegistered);
    }

    private void ApplyStartWithWindowsSetting(ClickyConfiguration clickyConfiguration)
    {
        try
        {
            if (WindowsStartupRegistration.IsEnabled() == clickyConfiguration.StartWithWindows) return;
            WindowsStartupRegistration.SetEnabled(clickyConfiguration.StartWithWindows);
            Console.WriteLine($"Start with Windows turned {(clickyConfiguration.StartWithWindows ? "on" : "off")}.");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Couldn't change Start with Windows: {exception.Message}");
            // Put the toggle back to what the registry really says; that save finds them equal and stops.
            Dispatcher.BeginInvoke(SyncStartWithWindowsFromRegistry);
        }
    }

    private void ApplyHistorySettings(ClickyConfiguration clickyConfiguration)
    {
        if (conversationLog is not null) conversationLog.Keep = clickyConfiguration.History.Keep;
        historyPeekWindow?.Apply(clickyConfiguration.History);
    }

    /// <summary>Tray "Clear conversation history…": deletes every saved conversation after the user says yes.</summary>
    private void ClearConversationHistory()
    {
        if (conversationLog is null) return;
        MessageBoxResult answer = MessageBox.Show("This deletes every saved conversation on this PC. You can't undo it.",
            "Clear conversation history?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        conversationLog.Clear();
        historyPeekWindow?.Reload();
        Console.WriteLine("Conversation history cleared.");
    }

    private void ApplyVoiceSettings(ClickyConfiguration clickyConfiguration)
    {
        speechToTextTranscriber?.Prepare(clickyConfiguration.Voice);
        textToSpeechSpeaker?.Prepare(clickyConfiguration.Voice);
        if (microphoneRecorder is not null) microphoneRecorder.KeepOpenAfterRecording = GetMicrophoneKeepOpenTime(clickyConfiguration.Voice);
    }

    /// <summary>A follow-up within two minutes records at once instead of waiting 0.35–1.3 s for the device to open.</summary>
    private static TimeSpan GetMicrophoneKeepOpenTime(VoiceSettings voiceSettings) =>
        voiceSettings.InstantListening ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(2);

    /// <summary>Tray debug item (E7 checkpoint): speaks a reply-length line; push-to-talk or a second click interrupts it.</summary>
    private async void SpeakTestLine()
    {
        if (textToSpeechSpeaker is null) return;
        System.Diagnostics.Stopwatch speechStopwatch = System.Diagnostics.Stopwatch.StartNew();
        await textToSpeechSpeaker.SpeakAsync("Hi, I'm Clicky. Hold control and alt, ask me about anything on your screen, " +
            "and I'll point you right to it.", CancellationToken.None);
        Console.WriteLine($"Speak test line finished after {speechStopwatch.ElapsedMilliseconds} ms");
    }

    private async void SaveDebugScreenshots()
    {
        if (displayMonitorCatalog is null) return;
        try
        {
            await DebugScreenshotWriter.SaveAndOpenFolderAsync(displayMonitorCatalog.Monitors);
        }
        catch (Exception exception)
        {
            MessageBox.Show($"Clicky couldn't save debug screenshots: {exception.Message}", "Clicky");
        }
    }

    private void ApplyPushToTalkShortcutSetting(ClickyConfiguration clickyConfiguration)
    {
        PushToTalkShortcut.TryParse(clickyConfiguration.PushToTalkShortcut, out PushToTalkShortcut pushToTalkShortcut);
        pushToTalkKeyboardHook?.ChangeShortcut(pushToTalkShortcut);
    }

    /// <summary>
    /// The dictation shortcut (one with a non-modifier key; "" or an invalid one turns it off) and the correction model, which
    /// is replaced when its setting changes and loads on the next dictation.
    /// </summary>
    private void ApplyDictationSettings(ClickyConfiguration clickyConfiguration)
    {
        DictationSettings settings = clickyConfiguration.Dictation;
        DictationPolish.LogText = settings.LogText;
        bool isShortcutValid = PushToTalkShortcut.TryParse(settings.Shortcut, out PushToTalkShortcut dictationShortcut)
            && dictationShortcut.TriggerVirtualKeyCode is not null;
        if (!isShortcutValid && settings.Shortcut.Trim().Length > 0)
            Console.WriteLine($"Dictation shortcut \"{settings.Shortcut}\" needs a key besides the modifiers (like ctrl+alt+space); dictation shortcut off.");
        pushToTalkKeyboardHook?.ChangeDictationShortcut(isShortcutValid ? dictationShortcut : null);

        string speechModel = settings.SpeechModel.Trim().ToLowerInvariant();
        if (speechModel is not (DictationSettings.NemotronSpeechModel or DictationSettings.ParakeetSpeechModel or DictationSettings.ApiSpeechModel or ""))
            Console.WriteLine($"Dictation speechModel \"{settings.SpeechModel}\" isn't \"nemotron\", \"parakeet\" or \"api\"; using nemotron.");
        dictationSpeechToText?.Use(settings);

        string? wantedModel = settings.Polish && settings.PolishModel.Trim().Length > 0 ? settings.PolishModel.Trim() : null;
        if (wantedModel == dictationCorrector?.Name) return;
        dictationCorrector?.Dispose();
        dictationCorrector = wantedModel is null ? null : DictationCorrectors.Create(wantedModel);
        // Loaded now, not on the first dictation: phrases spoken while it loads can't be corrected (13 Nov test).
        dictationCorrector?.Prepare();
        if (dictationCorrector is not null)
            dictationCorrector.StatusChanged += status => Dispatcher.BeginInvoke(() => companionPanelWindow?.SetVoiceNote(status));
    }

    /// <summary>The panel follows the turn event log (from the start, so nothing is missed) and shows how each turn ended.</summary>
    private async Task ShowAnswersInPanelAsync(System.Threading.Channels.ChannelReader<CompanionTurnEvent> turnEvents)
    {
        try
        {
            await foreach (CompanionTurnEvent turnEvent in turnEvents.ReadAllAsync())
            {
                if (CompanionPanelText.GetTurnNote(turnEvent) is { } turnNote) companionPanelWindow?.SetVoiceNote(turnNote);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    protected override void OnExit(ExitEventArgs exitEventArgs)
    {
        appExitCancellation.Cancel();
        // Tray icon first: Dispose hides it, so no ghost icon is left behind.
        trayIconManager?.Dispose();
        trayContextMenu?.Dispose();

        if (clickyConfigurationStore is not null)
        {
            clickyConfigurationStore.ConfigurationChanged -= ApplyShowClickySetting;
            clickyConfigurationStore.ConfigurationChanged -= ApplyStartWithWindowsSetting;
            clickyConfigurationStore.ConfigurationChanged -= ApplyPushToTalkShortcutSetting;
            clickyConfigurationStore.ConfigurationChanged -= ApplyDictationSettings;
            clickyConfigurationStore.ConfigurationChanged -= ApplyVoiceSettings;
            clickyConfigurationStore.ConfigurationChanged -= ApplyHistorySettings;
            clickyConfigurationStore.Dispose();
        }

        pushToTalkKeyboardHook?.Dispose();
        guidedWalkthrough?.Dispose();
        agentJobManager?.Dispose(); // Background jobs are Clicky's children: they stop with it.
        globalMouseHook?.Dispose();
        typedScreenQuestionRunner?.Shutdown(); // A prestarted CLI process or the Claude session would outlive Clicky otherwise.
        dictationCorrector?.Dispose();
        microphoneRecorder?.Dispose();
        dictationSpeechToText?.Dispose();
        speechToTextTranscriber?.Dispose();
        textToSpeechSpeaker?.Dispose();

        companionPanelWindow?.Close();
        historyPeekWindow?.Close();
        cursorOverlayManager?.Dispose();
        displayMonitorCatalog?.Dispose();
        singleInstanceMutex?.Dispose();
        base.OnExit(exitEventArgs);
    }
}
