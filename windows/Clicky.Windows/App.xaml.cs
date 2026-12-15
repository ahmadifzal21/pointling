using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Threading;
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
    /// would install two keyboard hooks and draw two cursors. The user's SID is in the name, so a process of another account
    /// can't take the name first and stop Pointling (and its updates) from starting.
    /// </summary>
    internal static string SingleInstanceMutexNameFor(string? userSid) => $"Pointling.SingleInstance.{userSid}";

    private Mutex? singleInstanceMutex;
    private TrayContextMenu? trayContextMenu;
    private DispatcherTimer? meetingDetectorTimer; // Polls for a call starting (Meeting/MeetingDetector).

    private TrayIconManager? trayIconManager;
    private ClickyAppParts? clickyAppParts;
    private bool isExiting; // Set when OnExit starts; the dispatcher's HasShutdownStarted only turns true after OnExit.

    /// <summary>
    /// Our own Main (Velopack's WPF sample; the csproj makes App.xaml a Page so WPF doesn't generate one). Velopack's start-up
    /// comes first, before WPF: Setup, updates and uninstall run Clicky.exe with --veloapp-* arguments, and Run handles them
    /// and exits (uninstall first removes the Start with Windows value). A downloaded update is applied here, restarting into
    /// it, unless another Clicky is running: Velopack's updater stops every process in the install folder, which could cut
    /// off that copy's meeting or dictation. Opening the single-instance mutex only looks; OnStartup takes it.
    /// </summary>
    [STAThread]
    [ExcludeFromCodeCoverage(Justification = "The process entry point: runs Velopack's real start-up and the real WPF Application.")]
    public static void Main()
    {
        bool isAnotherClickyRunning = Mutex.TryOpenExisting(SingleInstanceMutexNameFor(System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value), out Mutex? runningClickyMutex);
        runningClickyMutex?.Dispose();
        Velopack.VelopackApp.Build()
            .SetAutoApplyOnStartup(!isAnotherClickyRunning)
            .OnBeforeUninstallFastCallback([ExcludeFromCodeCoverage] (_) => WindowsStartupRegistration.RemoveForUninstall())
            .Run();
        App app = new();
        app.InitializeComponent();
        app.Run();
    }

    [ExcludeFromCodeCoverage(Justification = "Composition root: needs the real WPF Application, its resources, the tray icon, " +
        "global keyboard and mouse hooks, the microphone and the voice models. The logic it wires up lives in ClickyAppParts.")]
    protected override void OnStartup(StartupEventArgs startupEventArgs)
    {
        // First, so even a start-up or Quit-time crash leaves a log line (26 Nov: an out-of-memory during Quit left none).
        DispatcherUnhandledException += [ExcludeFromCodeCoverage] (_, eventArgs) => eventArgs.Handled =
            UnhandledExceptionHandlers.HandleDispatcherException(eventArgs.Exception, isExiting || Dispatcher.HasShutdownStarted, Shutdown);
        AppDomain.CurrentDomain.UnhandledException += UnhandledExceptionHandlers.LogDomainException;
        TaskScheduler.UnobservedTaskException += UnhandledExceptionHandlers.LogUnobservedTaskException;
        base.OnStartup(startupEventArgs);

        singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexNameFor(System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value), out bool isFirstRunningInstance);
        if (!isFirstRunningInstance)
        {
            Shutdown();
            return;
        }

        ClickyLogFile.Start();
        // Before any voice model loads, so Kokoro and Foundry bind this folder's ONNX Runtime, not System32's.
        Console.WriteLine(OnnxRuntimePreload.Preload(AppContext.BaseDirectory,
            [ExcludeFromCodeCoverage] (libraryPath) => System.Runtime.InteropServices.NativeLibrary.TryLoad(libraryPath, out _)));
        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreateDefault();
        DisplayMonitorCatalog displayMonitorCatalog = new();
        Console.WriteLine($"Pointling config loaded from {clickyConfigurationStore.ConfigurationFilePath}");
        Console.WriteLine(ClickyLogFile.DescribeBuildIdentity(clickyConfigurationStore.CurrentConfiguration));
        // In the background: the CLI takes a second to answer. A version change between launches marks a Codex trial day invalid.
        _ = Task.Run([ExcludeFromCodeCoverage] async () => Console.WriteLine(await AI.CodexCliChatBackend.DescribeVersionAsync(
            AI.CodexCliProtocol.BuildVersionStartInfo(clickyConfigurationStore.CurrentConfiguration.CodexCli.ExecutablePath), TimeSpan.FromSeconds(15))));
        // Memory now and every 15 minutes, so a slowdown or crash can be read from the log (the dispatcher keeps the timer alive).
        Console.WriteLine(MachineLoad.DescribeMemory());
        _ = new DispatcherTimer(TimeSpan.FromMinutes(15), DispatcherPriority.Background,
            [ExcludeFromCodeCoverage] (_, _) => Console.WriteLine(MachineLoad.DescribeMemory()), Dispatcher);
        SessionEnding += [ExcludeFromCodeCoverage] (_, eventArgs) => Console.WriteLine($"shutdown: session-ending ({eventArgs.ReasonSessionEnding})");
        ModelFileDownload.UseModelsFolder(clickyConfigurationStore.CurrentConfiguration.ModelsFolder);
        Console.WriteLine($"Pointling models folder: {ModelFileDownload.ModelsFolderPath}");
        string pushToTalkWhisperModel = clickyConfigurationStore.CurrentConfiguration.Voice.WhisperModel;
        _ = Task.Run([ExcludeFromCodeCoverage] () => RemovedModelCleanup.RunOnce(ModelFileDownload.ModelsFolderPath, pushToTalkWhisperModel));

        CaptureExclusion.ExcludeMenusAndTooltips(); // Before any window: none of their menus or tooltips shows in a screen share.
        CompanionPanelWindow companionPanelWindow = new(clickyConfigurationStore);
        System.Diagnostics.Stopwatch gestureClock = System.Diagnostics.Stopwatch.StartNew();
        ClickyAppParts parts = new(Dispatcher)
        {
            ShowVoiceNote = companionPanelWindow.SetVoiceNote,
            IsStartWithWindowsRegistered = WindowsStartupRegistration.IsEnabled,
            SetStartWithWindowsRegistered = WindowsStartupRegistration.SetEnabled,
            ConfirmClearConversationHistory = () => MessageBox.Show("This deletes every saved conversation on this PC. You can't undo it.",
                "Clear conversation history?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
            ShowErrorMessage = errorMessage => MessageBox.Show(errorMessage, "Pointling"),
            ConfirmWoofLicense = [ExcludeFromCodeCoverage] () => MessageBox.Show(ClickyAppParts.WoofLicenseQuestion, "Woof Juno licence",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
            SaveDebugScreenshotsAsync = DebugScreenshotWriter.SaveAndOpenFolderAsync,
            CreateDictationCorrector = DictationCorrectors.Create,
            ShowResultCard = (headline, body) => ResultCardWindow.Show(headline, body),
            GetGestureTime = () => gestureClock.Elapsed
        };
        clickyAppParts = parts;
        parts.ClickyConfigurationStore = clickyConfigurationStore;
        parts.DisplayMonitorCatalog = displayMonitorCatalog;
        parts.CompanionPanelWindow = companionPanelWindow;
        companionPanelWindow.QuitRequested += Shutdown;
        // The key tester is set where the meeting services are built; while it is null, Settings and the key dialog hide Test.
        // "Test key" in Settings and the key dialog: one cheap authenticated read against the service the key is for.
        Settings.ApiKeyTester? apiKeyTester = parts.ReportKeyChecks([ExcludeFromCodeCoverage] async (slot, plainKey, configuration, cancellationToken) =>
        {
            (bool works, string message) = await ApiKeyCheck.CheckAsync(slot.SettingName, plainKey, configuration, cancellationToken);
            return new Settings.ApiKeyCheckResult(works, message);
        });
        Settings.SettingsWindow.CheckService = [ExcludeFromCodeCoverage] (provider, configuration, cancellationToken) =>
            Settings.ServiceCheck.CheckAsync(provider, configuration, cancellationToken);
        companionPanelWindow.SettingsRequested += [ExcludeFromCodeCoverage] () => Settings.SettingsWindow.Open(clickyConfigurationStore, apiKeyTester);
        CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog,
            clickyConfigurationStore.CurrentConfiguration.IsClickyCursorAlwaysVisible);
        parts.CursorOverlayManager = cursorOverlayManager;
        cursorOverlayManager.CompanionStatusChanged += companionPanelWindow.SetCompanionStatus;
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyShowClickySetting;
        parts.SyncStartWithWindowsFromRegistry();
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyStartWithWindowsSetting;

        ISpeechToTextTranscriber speechToTextTranscriber = SpeechToTextTranscriberFactory.Create(clickyConfigurationStore.CurrentConfiguration.Voice);
        parts.SpeechToTextTranscriber = speechToTextTranscriber;
        speechToTextTranscriber.StatusChanged += parts.ShowVoiceNoteFromAnyThread;
        speechToTextTranscriber.StatusChanged += parts.PublishSpeechModelStatus;
        speechToTextTranscriber.Prepare(clickyConfigurationStore.CurrentConfiguration.Voice);
        WoofSpeaker textToSpeechSpeaker = new(new KokoroLocalSpeaker { PrerenderedLines = SpokenFillers.Phrases }, SpokenFillers.Phrases);
        textToSpeechSpeaker.LicenseNeeded += parts.AskWoofLicenseSoon;
        parts.TextToSpeechSpeaker = textToSpeechSpeaker;
        textToSpeechSpeaker.StatusChanged += parts.ShowVoiceNoteFromAnyThread;
        textToSpeechSpeaker.StatusChanged += parts.PublishVoiceStatus;
        textToSpeechSpeaker.Services = clickyConfigurationStore.CurrentConfiguration.Meeting.Transcription;
        textToSpeechSpeaker.Prepare(clickyConfigurationStore.CurrentConfiguration.Voice);
        MicrophoneRecorder microphoneRecorder = new() { KeepOpenAfterRecording = ClickyAppParts.GetMicrophoneKeepOpenTime(clickyConfigurationStore.CurrentConfiguration.Voice) };
        parts.MicrophoneRecorder = microphoneRecorder;
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyVoiceSettings;
        parts.ApplyGestureTimings(clickyConfigurationStore.CurrentConfiguration.Voice);
        // One owner for the voice state and one answer path, shared by push-to-talk and the typed question.
        CompanionInteractionStateMachine companionInteractionStateMachine = new(cursorOverlayManager.SetVoiceState);
        parts.InteractionStateMachine = companionInteractionStateMachine;
        TypedScreenQuestionRunner typedScreenQuestionRunner = new(cursorOverlayManager, displayMonitorCatalog,
            TypedScreenQuestionRunner.CreateRouter(clickyConfigurationStore),
            new CompanionConversationHistory(() => clickyConfigurationStore.CurrentConfiguration.Ai.GetHistoryExchanges()),
            companionInteractionStateMachine, textToSpeechSpeaker);
        _ = parts.ShowAnswersInPanelAsync(typedScreenQuestionRunner.TurnEventLog.Follow(0, parts.AppExitCancellation.Token));
        // Guided walkthroughs (E11): the user's clicks and scrolls on screen move a step-by-step answer on.
        GlobalMouseHook globalMouseHook = new();
        parts.GlobalMouseHook = globalMouseHook;
        CursorOverlayManager overlayManager = cursorOverlayManager;
        GuidedWalkthrough guidedWalkthrough = new(globalMouseHook, new ScreenSettleWaiter(), new GuidedWalkthroughHost
        {
            DrawTarget = overlayManager.Draw,
            RemoveTarget = () => overlayManager.RemoveMarks(ScreenMarkKind.TargetRing),
            ClearDrawing = overlayManager.ClearDrawing,
            HasDrawing = () => overlayManager.HasDrawing,
            InterruptTurn = typedScreenQuestionRunner.StopCurrentTurn,
            StartFollowUp = trigger => typedScreenQuestionRunner.AnswerFollowUpAsync(trigger),
            IsTalkKeyHeld = () => companionInteractionStateMachine.CurrentState == CompanionVoiceState.Listening,
            DrawingLifetimeSeconds = () => overlayManager.GetOverlaySettings().GetDrawingSeconds()
        });
        parts.GuidedWalkthrough = guidedWalkthrough;
        typedScreenQuestionRunner.Walkthrough = guidedWalkthrough;
        typedScreenQuestionRunner.Memory = new CompanionMemory(CompanionMemory.PathNextTo(clickyConfigurationStore.ConfigurationFilePath));
        ClickyConfigurationStore configurationStore = clickyConfigurationStore;
        typedScreenQuestionRunner.ShouldReadBrowserPage = () => configurationStore.CurrentConfiguration.ReadBrowserPage;
        typedScreenQuestionRunner.ShouldReadControlOutline = () => configurationStore.CurrentConfiguration.ReadControlOutline;
        typedScreenQuestionRunner.ShouldReadScreenText = () => configurationStore.CurrentConfiguration.ReadScreenText;
        ScreenTextReader.ShouldRead = () => configurationStore.CurrentConfiguration.ReadScreenText;
        CompanionScreenCaptureLayout.GetScreenSettings = () => configurationStore.CurrentConfiguration.Screen;
        overlayManager.GetOverlaySettings = () => configurationStore.CurrentConfiguration.Overlay;
        typedScreenQuestionRunner.ShouldSaveTurns = new TurnSavingSwitch(() => configurationStore.CurrentConfiguration, TimeProvider.System, Console.WriteLine).ShouldSave;
        _ = Task.Run(TurnRecorder.Prune); // Saved turns expire even while saveTurns is off.
        typedScreenQuestionRunner.GetWaitingPhraseDelay = () => ClickyAppParts.GetWaitingPhraseDelay(configurationStore.CurrentConfiguration.Voice);
        // The history peek at the top of the screen: every answered turn is saved (encrypted, text only) and shown there.
        HistorySettings historySettings = clickyConfigurationStore.CurrentConfiguration.History;
        ConversationLog history = new(ConversationLog.FolderNextTo(clickyConfigurationStore.ConfigurationFilePath)) { Keep = historySettings.Keep };
        history.DeleteOlderThan(historySettings.RetentionDays);
        HistoryPeekWindow peek = new(displayMonitorCatalog, history, () => configurationStore.CurrentConfiguration.PushToTalkShortcut);
        peek.Show();
        peek.Apply(historySettings);
        parts.ConversationLog = history;
        parts.HistoryPeekWindow = peek;
        typedScreenQuestionRunner.TurnFinished = parts.AddTurnToHistory;
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyHistorySettings;
        // Background jobs: a finished one is announced (when Clicky isn't talking) and its summary shown on a card.
        Clicky.Windows.Agents.AgentJobManager agentJobManager = new(() => configurationStore.CurrentConfiguration.Agents,
            () => configurationStore.CurrentConfiguration.ClaudeCodeCli, () => configurationStore.CurrentConfiguration.CodexCli,
            job => Dispatcher.BeginInvoke(() => parts.AnnounceFinishedJob(job)));
        parts.AgentJobManager = agentJobManager;
        typedScreenQuestionRunner.AgentJobs = agentJobManager;
        // Lambdas in excluded methods carry the attribute too: coverlet still counts their branches otherwise.
        agentJobManager.JobsChanged += [ExcludeFromCodeCoverage] () => Dispatcher.BeginInvoke([ExcludeFromCodeCoverage] () => companionPanelWindow.SetJobs(agentJobManager.Jobs));
        companionPanelWindow.StopJobsRequested += [ExcludeFromCodeCoverage] () => { foreach (var job in agentJobManager.Jobs) agentJobManager.Stop(job.Id); };
        companionPanelWindow.JobsFolder = agentJobManager.JobsRootFolder;
        HighlightGesture highlighter = new(globalMouseHook, overlayManager.ShowHighlightTrail, overlayManager.HideHighlightTrail);
        parts.HighlightGesture = highlighter;
        // Held-key questions go to the model on this PC unless voice.speechService names a service (applied with the dictation settings).
        DictationSpeechToText questionSpeechToText = new(speechToTextTranscriber, use: "question");
        parts.QuestionSpeechToText = questionSpeechToText;
        questionSpeechToText.StatusChanged += parts.ShowVoiceNoteFromAnyThread;
        PushToTalkDictation pushToTalkDictation = new(cursorOverlayManager, questionSpeechToText,
            companionPanelWindow.SetVoiceNote, Dispatcher, microphoneRecorder, interactionStateMachine: companionInteractionStateMachine,
            answerTranscriptAsync: (transcript, turnId, cancellationToken) =>
                typedScreenQuestionRunner.AnswerAsync(transcript, callerCancellationToken: cancellationToken, turnId: turnId,
                    screenCapturesTask: typedScreenQuestionRunner.TakeCaptureFromPress()),
            turnEventLog: typedScreenQuestionRunner.TurnEventLog,
            onReleaseWithoutQuestion: typedScreenQuestionRunner.DiscardPrestartedAnswer);
        parts.PushToTalkDictation = pushToTalkDictation;
        parts.TypedScreenQuestionRunner = typedScreenQuestionRunner;

        // An invalid shortcut falls back to ctrl+alt (TryParse's out value); the panel explains why.
        PushToTalkShortcut.TryParse(clickyConfigurationStore.CurrentConfiguration.PushToTalkShortcut, out PushToTalkShortcut pushToTalkShortcut);
        GlobalPushToTalkKeyboardHook pushToTalkKeyboardHook = new(pushToTalkShortcut);
        parts.PushToTalkKeyboardHook = pushToTalkKeyboardHook;
        // Hold to talk, or double-tap to listen hands-free until the next tap (E10 T10.9).
        pushToTalkKeyboardHook.ShortcutTransitioned += parts.HandlePushToTalkShortcutTransition;
        // The dictation notepad (E12): its shortcut starts it, and pressed again types the note into the app that was in front.
        DictationSpeechToText dictationSpeechToText = new(speechToTextTranscriber);
        parts.DictationSpeechToText = dictationSpeechToText;
        dictationSpeechToText.StatusChanged += parts.ShowVoiceNoteFromAnyThread;
        parts.ApplyDictationSettings(clickyConfigurationStore.CurrentConfiguration);
        parts.DictationNotepadSession = new DictationNotepadSession(microphoneRecorder, dictationSpeechToText, parts.PrepareDictationCorrector,
            targetWindow => new DictationNotepadWindow(targetWindow, clickyConfigurationStore), TextInsertion.ForegroundWindow, TextInsertion.InsertAsync,
            () => $"Press {clickyConfigurationStore.CurrentConfiguration.Dictation.Shortcut} to type it in, Esc to cancel.", TextInsertion.CopyPrivately);
        parts.DictationNotepadSession.GetPauseBeforePolish = () => clickyConfigurationStore.CurrentConfiguration.Dictation.GetPauseBeforePolish();
        typedScreenQuestionRunner.StartDictation = parts.StartDictationIfNotListening;
        pushToTalkKeyboardHook.DictationShortcutTransitioned += parts.HandleDictationShortcutTransition;
        pushToTalkKeyboardHook.MeetingShortcutTransitioned += parts.HandleMeetingShortcutTransition;
        if (!pushToTalkKeyboardHook.Start())
        {
            Console.WriteLine("Pointling couldn't install its push-to-talk keyboard hook.");
        }

        clickyConfigurationStore.ConfigurationChanged += parts.ApplyPushToTalkShortcutSetting;
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyDictationSettings;

        // The guide ("Show me around"): steps finished by doing the real thing, on the buddy's overlay and a card of its own.
        Guide.ClickyGuide guide = new(clickyConfigurationStore,
            new Guide.GuideTargetResolver([ExcludeFromCodeCoverage] () => this.Windows.OfType<Window>(), [ExcludeFromCodeCoverage] () => displayMonitorCatalog.Monitors,
                new Guide.GuideTrayMenu([ExcludeFromCodeCoverage] () => trayContextMenu?.ContextMenuStrip),
                new TrayIconLocator([ExcludeFromCodeCoverage] () => TrayIconLocator.ReadFromTaskbar(trayIconManager?.notifyIcon.Text ?? "Pointling"),
                    TimeSpan.FromMilliseconds(500))),
            new Guide.GuideOverlay(overlayManager.ShowTransiently, overlayManager.PointAt, overlayManager.Draw, overlayManager.RemoveMarks,
                overlayManager.ClearDrawing, overlayManager.ScheduleTransientHide),
            [ExcludeFromCodeCoverage] () => new Guide.GuideCardWindow(Guide.GuideCardLook.FromSystem()), [ExcludeFromCodeCoverage] () => SystemParameters.ClientAreaAnimation,
            Dispatcher, [ExcludeFromCodeCoverage] () => DateTimeOffset.Now,
            Guide.GuideEventLog.CreateIfEnabled(Environment.GetEnvironmentVariable(Guide.GuideEventLog.EnvironmentVariableName), Guide.GuideEventLog.DefaultFilePath,
                [ExcludeFromCodeCoverage] () => DateTimeOffset.Now));
        parts.GuideSignals = guide.Signals;
        _ = guide.Signals.FollowTurnsAsync(typedScreenQuestionRunner.TurnEventLog.Follow(0, parts.AppExitCancellation.Token));
        // Dictate anywhere: the note landing (or why not), and the card's "Open Notepad".
        parts.DictationNotepadSession.Finished += guide.PublishDictationFinished;
        guide.RegisterAction(Guide.GuideActionIds.OpenNotepad,
            [ExcludeFromCodeCoverage] () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Tray.BackendRoutingPickerRows.NotepadPath) { UseShellExecute = true })?.Dispose());

        PointingTestTour pointingTestTour = new(cursorOverlayManager, displayMonitorCatalog);
        Action<string?> openSettings = [ExcludeFromCodeCoverage] (pageName) => Settings.SettingsWindow.Open(clickyConfigurationStore, apiKeyTester, pageName);
        // The guide's Talk and Pick your AI chapters: their card buttons, and the probing and timing their steps wait on.
        Func<ClickyConfiguration> currentConfiguration = [ExcludeFromCodeCoverage] () => configurationStore.CurrentConfiguration;
        AI.CliSignInProbe cliSignInProbe = new(currentConfiguration);
        _ = new Guide.GuideStepWatcher(guide.Runner, guide.Signals, cliSignInProbe);
        Guide.GuideSetupActions.Register(guide.RegisterAction, Dispatcher, openSettings, guide.Presenter.MarkTargetAgain,
            cliSignInProbe.LaunchInstall, cliSignInProbe.LaunchSignIn);
        // The Meeting transcripts card's keyless services open the same key box as the tray's Meeting transcription menu.
        Func<string, Window> openMeetingServiceKey = [ExcludeFromCodeCoverage] (provider) => Settings.ApiKeyDialog.Open(clickyConfigurationStore, provider, apiKeyTester);
        Guide.GuideSetupActions.FollowMeetingServiceChoices(guide.Signals, openMeetingServiceKey, currentConfiguration);
        Meeting.MeetingController meetingController = new(clickyConfigurationStore, [ExcludeFromCodeCoverage] () => textToSpeechSpeaker.IsSpeaking, Dispatcher,
            openSettings, [ExcludeFromCodeCoverage] async () => CompanionScreenQuestion.LabelScreenshots(
                await CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync(displayMonitorCatalog.Monitors, CancellationToken.None)));
        parts.MeetingController = meetingController;
        parts.ShowOrStartMeeting = meetingController.ShowOrStart;
        // While meeting notes run the call would hear Pointling: answers only show, job news only shows on its card, and an
        // answer playing when the notes start is cut off. "Speak test line" stays audible: it's the user's own click.
        typedScreenQuestionRunner.ShouldSpeak = parts.ShouldSpeak = [ExcludeFromCodeCoverage] () => !meetingController.IsRunning;
        meetingController.RunningChanged += [ExcludeFromCodeCoverage] (isRunning) => { if (isRunning) parts.EndCurrentTurn(); };
        parts.ApplyMeetingShortcutSetting(clickyConfigurationStore.CurrentConfiguration);
        Meeting.MeetingDetector meetingDetector = new(Meeting.MeetingDetector.ReadMicrophoneUsers, Meeting.MeetingWindowFinder.EnumerateTopLevelWindows,
            [ExcludeFromCodeCoverage] () => clickyConfigurationStore.CurrentConfiguration.Meeting,
            [ExcludeFromCodeCoverage] () => meetingController.IsRunning || guide.Runner.IsOpen);
        meetingDetector.MeetingNoticed += [ExcludeFromCodeCoverage] (app) =>
        {
            (string title, string body, (string Label, Action Run)[] choices) = Meeting.MeetingDetector.Offer(app,
                meetingController.ShowOrStart,
                [ExcludeFromCodeCoverage] () => clickyConfigurationStore.UpdateAndSave([ExcludeFromCodeCoverage] (configuration) => configuration.Meeting.IgnoredApps.Add(app)));
            ResultCardWindow.ShowQuestion(title, body, choices);
        };
        meetingDetectorTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background,
            [ExcludeFromCodeCoverage] (_, _) => meetingDetector.Poll(), Dispatcher);
        clickyConfigurationStore.ConfigurationChanged += parts.ApplyMeetingShortcutSetting;
        // Automatic updates (Velopack): checked quietly, installed at the next start, or now by Restart once Clicky is free.
        Updates.IUpdateChannel updateChannel = Updates.VelopackUpdateChannel.Create();
        Updates.ClickyUpdater updater = new(updateChannel, [ExcludeFromCodeCoverage] () => Updates.ClickyUpdater.DescribeBusy(
            companionInteractionStateMachine.CurrentState, textToSpeechSpeaker.IsSpeaking, parts.DictationNotepadSession!.IsListening,
            meetingController.IsRunning, agentJobManager.Jobs.Any([ExcludeFromCodeCoverage] (job) => job.Status == Clicky.Windows.Agents.AgentJobStatus.Working)),
            Shutdown);
        Action restartToUpdate = [ExcludeFromCodeCoverage] () => _ = updater.RestartWhenIdleAsync(parts.AppExitCancellation.Token);
        companionPanelWindow.RestartToUpdateRequested += restartToUpdate;
        updater.RestartWaiting += companionPanelWindow.ShowUpdateWaiting;
        trayContextMenu = new TrayContextMenu(clickyConfigurationStore, askAboutScreenRequested: typedScreenQuestionRunner.Run,
            testPointingRequested: pointingTestTour.Run, speakTestLineRequested: parts.SpeakTestLine,
            saveDebugScreenshotsRequested: parts.SaveDebugScreenshots, quitRequested: Shutdown,
            showConversationRequested: peek.ShowFromTray, clearConversationHistoryRequested: parts.ClearConversationHistory,
            meetingRequested: meetingController.ShowOrStart,
            settingsRequested: openSettings,
            meetingServiceKeyRequested: [ExcludeFromCodeCoverage] (provider) => openMeetingServiceKey(provider),
            guideRequested: guide.ShowMeAround, restartToUpdateRequested: restartToUpdate);
        meetingController.RunningChanged += trayContextMenu.SetMeetingRunning;
        meetingController.RunningChanged += Guide.GuideMeetingPanel.Follow([ExcludeFromCodeCoverage] () => meetingController.Panel, guide.Signals.Publish, Dispatcher);
        trayIconManager = new TrayIconManager(trayContextMenu.ContextMenuStrip, Updates.ClickyUpdater.DescribeTrayToolTip(updateChannel.CurrentVersion));
        TrayContextMenu readyMenu = trayContextMenu;
        TrayIconManager readyTrayIcon = trayIconManager;
        updater.UpdateReady += [ExcludeFromCodeCoverage] (version) =>
        {
            companionPanelWindow.ShowUpdateReady(version);
            readyMenu.ShowUpdateReady(version);
            (string title, string text) = Updates.ClickyUpdater.DescribeNotification(version);
            // Skipped while meeting notes run: a Windows notification shows in a screen share. The panel and tray still say it.
            if (!meetingController.IsRunning) readyTrayIcon.ShowNotification(title, text);
        };
        trayIconManager.TrayIconLeftClicked += companionPanelWindow.TogglePanel;
        trayIconManager.TrayIconLeftClicked += guide.PublishTrayClick;
        Console.WriteLine($"tray ready +{(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds:F0} ms from process start");
        clickyConfigurationStore.WatchForHandEdits(Dispatcher);
        // Once startup has settled: pay the first press's one-time costs now (E12 T12.4).
        Dispatcher.BeginInvoke(async () => await StartupWarmUp.RunAsync(cursorOverlayManager, displayMonitorCatalog, microphoneRecorder),
            DispatcherPriority.ApplicationIdle);
        Dispatcher.BeginInvoke([ExcludeFromCodeCoverage] () => guide.OfferFirstRun(history), DispatcherPriority.ApplicationIdle); // First launch only.
        // After the warm-up, at idle; runs on this dispatcher, so UpdateReady and the Restart check are on the UI thread.
        Dispatcher.BeginInvoke([ExcludeFromCodeCoverage] () => updater.RunAsync(parts.AppExitCancellation.Token), DispatcherPriority.ApplicationIdle);
    }

    [ExcludeFromCodeCoverage(Justification = "Runs only when the real WPF Application exits; the tray icon it removes can't exist in a test. " +
        "Everything else it stops is ClickyAppParts.Shutdown, which is tested.")]
    protected override void OnExit(ExitEventArgs exitEventArgs)
    {
        isExiting = true;
        Console.WriteLine($"Pointling exiting with code {exitEventArgs.ApplicationExitCode}");
        clickyAppParts?.AppExitCancellation.Cancel();
        // Tray icon first: Dispose hides it, so no ghost icon is left behind.
        trayIconManager?.Dispose();
        trayContextMenu?.Dispose();
        clickyAppParts?.Shutdown();
        singleInstanceMutex?.Dispose();
        base.OnExit(exitEventArgs);
    }
}

/// <summary>
/// What <see cref="App.OnStartup"/> builds, and the handlers that keep it in step with the config, the shortcuts and the tray
/// menu. Kept out of <see cref="Application"/> (one per process, and it owns the tray) so they can be tested; the
/// <c>required</c> members are the parts that touch the registry, show dialogs, load models or read the clock.
/// </summary>
internal sealed class ClickyAppParts
{
    private readonly Dispatcher dispatcher;
    private readonly PushToTalkGestureRecognizer pushToTalkGestureRecognizer = new();
    private readonly DispatcherTimer handsFreeCapTimer;
    private readonly DispatcherTimer dictationCorrectorIdleTimer;
    private string? wantedCorrectorModel; // dictation.polishModel, or null when dictation polish is off
    private IDictationCorrector? dictationCorrector; // null when polish is off, before the first dictation, and after the idle unload

    public ClickyAppParts(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        handsFreeCapTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        handsFreeCapTimer.Tick += (_, _) => ApplyGesture(pushToTalkGestureRecognizer.HandleTimeElapsed(GetGestureTime!()));
        dictationCorrectorIdleTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        dictationCorrectorIdleTimer.Tick += (_, _) => UnloadIdleDictationCorrector();
    }

    /// <summary>The correction model is unloaded after this long without dictation; tests shorten it.</summary>
    internal TimeSpan DictationCorrectorIdleTime { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>One line on the companion panel: a transcript, a model's progress, how a turn ended.</summary>
    public required Action<string> ShowVoiceNote { get; init; }
    public required Func<bool> IsStartWithWindowsRegistered { get; init; }
    public required Action<bool> SetStartWithWindowsRegistered { get; init; }
    public required Func<bool> ConfirmClearConversationHistory { get; init; }
    public required Action<string> ShowErrorMessage { get; init; }
    public required Func<IReadOnlyList<DisplayMonitor>, Task> SaveDebugScreenshotsAsync { get; init; }
    public required Func<string, IDictationCorrector> CreateDictationCorrector { get; init; }
    public required Action<string, string> ShowResultCard { get; init; }
    /// <summary>A steady clock for the push-to-talk gesture timings.</summary>
    public required Func<TimeSpan> GetGestureTime { get; init; }

    public CancellationTokenSource AppExitCancellation { get; } = new();
    public ClickyConfigurationStore? ClickyConfigurationStore { get; set; }
    public Window? CompanionPanelWindow { get; set; }
    public DisplayMonitorCatalog? DisplayMonitorCatalog { get; set; }
    public CursorOverlayManager? CursorOverlayManager { get; set; }
    public GlobalPushToTalkKeyboardHook? PushToTalkKeyboardHook { get; set; }
    public ISpeechToTextTranscriber? SpeechToTextTranscriber { get; set; }
    public PushToTalkDictation? PushToTalkDictation { get; set; }
    public MicrophoneRecorder? MicrophoneRecorder { get; set; }
    public DictationNotepadSession? DictationNotepadSession { get; set; }
    public DictationSpeechToText? DictationSpeechToText { get; set; }
    public DictationSpeechToText? QuestionSpeechToText { get; set; }
    public ITextToSpeechSpeaker? TextToSpeechSpeaker { get; set; }
    public CompanionInteractionStateMachine? InteractionStateMachine { get; set; }
    public TypedScreenQuestionRunner? TypedScreenQuestionRunner { get; set; }
    public GlobalMouseHook? GlobalMouseHook { get; set; }
    public GuidedWalkthrough? GuidedWalkthrough { get; set; }
    public HighlightGesture? HighlightGesture { get; set; }
    public Clicky.Windows.Agents.AgentJobManager? AgentJobManager { get; set; }
    public ConversationLog? ConversationLog { get; set; }
    public Meeting.MeetingController? MeetingController { get; set; }
    public HistoryPeekWindow? HistoryPeekWindow { get; set; }
    public Guide.GuideSignalHub? GuideSignals { get; set; }

    internal bool IsHandsFreeCapTimerRunning => handsFreeCapTimer.IsEnabled;
    internal TimeSpan HandsFreeCapTimerInterval => handsFreeCapTimer.Interval;

    /// <summary>For status raised on a model's or the microphone's own thread.</summary>
    public void ShowVoiceNoteFromAnyThread(string status) => dispatcher.BeginInvoke(() => ShowVoiceNote(status));

    /// <summary>The speech model's status ("Downloading live speech model: 42%"), for the guide's hold-to-talk step.</summary>
    public void PublishSpeechModelStatus(string status) =>
        dispatcher.BeginInvoke(() => GuideSignals?.Publish(new Guide.GuideSignal.ModelProgress(status)));

    /// <summary>The speaking voice's status (Woof Juno's setup), for the guide's voice step.</summary>
    public void PublishVoiceStatus(string status) =>
        dispatcher.BeginInvoke(() => GuideSignals?.Publish(new Guide.GuideSignal.VoiceStatus(status)));

    /// <summary>The key tester, also telling the guide how each check came out (whether it works and the row's message, never the key).</summary>
    public Settings.ApiKeyTester ReportKeyChecks(Settings.ApiKeyTester apiKeyTester) => async (slot, plainKey, configuration, cancellationToken) =>
    {
        Settings.ApiKeyCheckResult checkResult = await apiKeyTester(slot, plainKey, configuration, cancellationToken);
        _ = dispatcher.BeginInvoke(() => GuideSignals?.Publish(new Guide.GuideSignal.KeyChecked(slot.SettingName, checkResult.Works, checkResult.Message)));
        return checkResult;
    };

    public static TimeSpan? GetWaitingPhraseDelay(VoiceSettings voiceSettings) =>
        voiceSettings.WaitingPhraseDelaySeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>Every answered turn is saved (encrypted, text only) and shown in the history peek.</summary>
    public void AddTurnToHistory(string question, string reply, bool isVoice, string backend)
    {
        try
        {
            (ConversationSession session, ConversationTurn turn) = ConversationLog!.Append(question, reply, isVoice, backend);
            HistoryPeekWindow!.AddTurn(session, turn);
        }
        catch (Exception exception)
        {
            // The answer was already given; a history problem must not turn it into a failed turn.
            Console.WriteLine($"Couldn't add the turn to the history: {exception}");
        }
    }

    /// <summary>Whether Pointling may speak by itself: off while meeting notes run, so the call never hears it (the app sets it).</summary>
    public Func<bool> ShouldSpeak { get; set; } = () => true;

    /// <summary>
    /// A finished background job is shown on a card, and said aloud when Clicky isn't talking and may speak, and the notepad
    /// isn't listening (it would type the line into the note).
    /// </summary>
    public void AnnounceFinishedJob(Clicky.Windows.Agents.AgentJob job)
    {
        string headline = job.Status switch
        {
            Clicky.Windows.Agents.AgentJobStatus.Done => $"{job.Title} is done.",
            Clicky.Windows.Agents.AgentJobStatus.NeedsYou => $"{job.Title} has a question for you.",
            _ => $"{job.Title} didn't work out."
        };
        ShowResultCard(headline, $"{job.LastMessage}\n\n**Folder:** {job.Folder}");
        if (ShouldSpeak() && DictationNotepadSession?.IsListening != true && InteractionStateMachine!.CurrentState == CompanionVoiceState.Idle)
            _ = TextToSpeechSpeaker!.SpeakAsync(headline, CancellationToken.None);
    }

    /// <summary>
    /// Raised on the hook thread, which must return fast; the overlay lives on the UI thread. The time is taken here, when the
    /// key moved: the UI thread can be busy for a while starting to listen, and a tap timed on arrival there would look like a hold.
    /// </summary>
    public void HandlePushToTalkShortcutTransition(PushToTalkShortcutTransition shortcutTransition)
    {
        TimeSpan transitionTime = GetGestureTime();
        dispatcher.BeginInvoke(() =>
        {
            // While the dictation notepad listens, ctrl+alt (part of its own shortcut) is not a question.
            if (DictationNotepadSession?.IsListening == true) return;
            GuideSignals?.Publish(new Guide.GuideSignal.ShortcutHeld(shortcutTransition == PushToTalkShortcutTransition.Pressed));
            PushToTalkGestureAction? gestureAction = pushToTalkGestureRecognizer.Handle(shortcutTransition, transitionTime);
            // Tap and gap timings vary by person and shortcut; this line is how they get tuned.
            Console.WriteLine($"Push-to-talk {shortcutTransition} at {transitionTime.TotalMilliseconds:F0} ms -> " +
                $"{gestureAction?.ToString() ?? (pushToTalkGestureRecognizer.IsHandsFree ? "hands-free" : "nothing")}");
            ApplyGesture(gestureAction);
        });
    }

    /// <summary>Hold to talk, or double-tap to listen hands-free until the next tap (E10 T10.9).</summary>
    private void ApplyGesture(PushToTalkGestureAction? gestureAction)
    {
        bool wasHandsFree = handsFreeCapTimer.IsEnabled; // Runs exactly while hands-free listening is on.
        switch (gestureAction)
        {
            case PushToTalkGestureAction.StartListening:
                // Like the Mac: talking over Clicky cancels its answer and cuts its speech off.
                TypedScreenQuestionRunner!.InterruptCurrentAnswer();
                PushToTalkDictation!.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
                // While the microphone opens; the screen is captured while the user talks (E10 T10.2).
                TypedScreenQuestionRunner.CaptureOnPress();
                HighlightGesture!.Begin(); // Moving the mouse while talking highlights what "this" is (E11 T11.23).
                break;
            case PushToTalkGestureAction.StopAndAnswer:
                TypedScreenQuestionRunner!.SetHighlightForNextVoiceTurn(HighlightGesture!.End());
                PushToTalkDictation!.HandleShortcutTransition(PushToTalkShortcutTransition.Released);
                break;
            case PushToTalkGestureAction.StopAndDiscard:
                HighlightGesture!.End();
                PushToTalkDictation!.DiscardRecording();
                break;
        }
        handsFreeCapTimer.Stop();
        if (gestureAction is { } action) GuideSignals?.Publish(new Guide.GuideSignal.GestureAction(action, EndsHandsFree: wasHandsFree));
        if (pushToTalkGestureRecognizer.HandsFreeDeadline is { } handsFreeDeadline)
        {
            if (gestureAction is null)
            {
                ShowVoiceNote("Listening hands-free. Tap the shortcut again to send.");
                GuideSignals?.Publish(new Guide.GuideSignal.HandsFreeStarted());
            }
            handsFreeCapTimer.Interval = TimeSpan.FromTicks(Math.Max(1, (handsFreeDeadline - GetGestureTime()).Ticks));
            handsFreeCapTimer.Start();
        }
    }

    /// <summary>The dictation notepad's shortcut: starts it, and pressed again types the note into the app that was in front.</summary>
    public void HandleDictationShortcutTransition(PushToTalkShortcutTransition shortcutTransition)
    {
        if (shortcutTransition == PushToTalkShortcutTransition.Pressed) dispatcher.BeginInvoke(StartOrFinishDictation);
    }

    /// <summary>ctrl+alt+space or ctrl+alt+m begins as a ctrl+alt press, which started a push-to-talk recording: drop it quietly.</summary>
    /// <summary>
    /// Meeting notes or the dictation notepad take over: a voice question still being transcribed is dropped, and the answer
    /// in progress ends with Pointling idle.
    /// </summary>
    public void EndCurrentTurn()
    {
        PushToTalkDictation!.DropReleasedQuestion();
        TypedScreenQuestionRunner!.EndCurrentAnswer();
    }

    private async Task DropPushToTalkPressAsync()
    {
        pushToTalkGestureRecognizer.Cancel();
        handsFreeCapTimer.Stop();
        HighlightGesture!.End();
        await PushToTalkDictation!.DiscardRecording();
    }

    /// <summary>Starts meeting notes, or shows the running ones' window; never stops them (the app sets it to MeetingController.ShowOrStart).</summary>
    public Action ShowOrStartMeeting { get; set; } = () => { };

    /// <summary>The meeting notes shortcut: starts meeting notes, or brings their hidden window back, from any app.</summary>
    public void HandleMeetingShortcutTransition(PushToTalkShortcutTransition shortcutTransition)
    {
        if (shortcutTransition == PushToTalkShortcutTransition.Pressed) dispatcher.BeginInvoke(ShowOrStartMeetingFromShortcut);
    }

    private async void ShowOrStartMeetingFromShortcut()
    {
        try
        {
            await DropPushToTalkPressAsync();
            ShowOrStartMeeting();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting shortcut failed: {exception}");
        }
    }

    /// <summary>The meeting notes shortcut: one with a non-modifier key that isn't the dictation shortcut; "" or anything else turns it off.</summary>
    public void ApplyMeetingShortcutSetting(ClickyConfiguration clickyConfiguration)
    {
        string shortcutText = clickyConfiguration.Meeting.Shortcut;
        bool isValid = PushToTalkShortcut.TryParse(shortcutText, out PushToTalkShortcut meetingShortcut) && meetingShortcut.TriggerVirtualKeyCode is not null;
        bool isDictationShortcut = isValid && PushToTalkShortcut.TryParse(clickyConfiguration.Dictation.Shortcut, out PushToTalkShortcut dictationShortcut)
            && dictationShortcut == meetingShortcut;
        if (isDictationShortcut)
            Console.WriteLine($"Meeting shortcut \"{shortcutText}\" is the dictation shortcut; meeting shortcut off.");
        else if (!isValid && shortcutText.Trim().Length > 0)
            Console.WriteLine($"Meeting shortcut \"{shortcutText}\" needs a key besides the modifiers (like ctrl+alt+m); meeting shortcut off.");
        PushToTalkKeyboardHook?.ChangeMeetingShortcut(isValid && !isDictationShortcut ? meetingShortcut : null);
    }

    /// <summary>A turn asked for the notepad: start it unless it's already listening.</summary>
    public void StartDictationIfNotListening() => dispatcher.BeginInvoke(() => { if (!DictationNotepadSession!.IsListening) StartOrFinishDictation(); });

    private async void StartOrFinishDictation()
    {
        try
        {
            if (DictationNotepadSession!.IsListening)
            {
                await DictationNotepadSession.StopAndInsertAsync();
                return;
            }
            await DropPushToTalkPressAsync();
            EndCurrentTurn(); // Clicky stops talking, so the note can't pick up its voice.
            await DictationNotepadSession.StartAsync();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Dictation notepad failed: {exception}");
        }
    }

    /// <summary>
    /// The notepad's corrector, asked for as the notepad opens and for every phrase: built and loaded (downloaded the first
    /// time) on the first ask, a failed load retried, and the 10-minute idle unload counted again from now.
    /// </summary>
    public IDictationCorrector? PrepareDictationCorrector()
    {
        if (wantedCorrectorModel is null) return null;
        if (dictationCorrector is null)
        {
            string polishModel = wantedCorrectorModel;
            dictationCorrector = CreateDictationCorrector(polishModel);
            // Attached before Prepare, which can report at once; the ready line also goes to the log, timed from the load's start.
            long loadStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            dictationCorrector.StatusChanged += ShowVoiceNoteFromAnyThread;
            dictationCorrector.StatusChanged += status =>
            {
                if (status == "Correction model ready.")
                    Console.WriteLine($"Correction model ready ({polishModel}) +{System.Diagnostics.Stopwatch.GetElapsedTime(loadStartTimestamp).TotalMilliseconds:F0} ms from load start");
            };
        }
        dictationCorrector.Prepare();
        dictationCorrectorIdleTimer.Stop();
        dictationCorrectorIdleTimer.Interval = DictationCorrectorIdleTime;
        dictationCorrectorIdleTimer.Start();
        return dictationCorrector;
    }

    /// <summary>
    /// No dictation for <see cref="DictationCorrectorIdleTime"/>: the correction model's memory is freed (Foundry's own unload,
    /// or LLamaSharp's weights released) and it loads again when the notepad next opens. Never while the notepad listens or a
    /// download or load is still running; the timer starts over then.
    /// </summary>
    internal void UnloadIdleDictationCorrector()
    {
        if (DictationNotepadSession?.IsListening == true || dictationCorrector is { IsReady: false }) return; // The timer keeps running.
        dictationCorrectorIdleTimer.Stop();
        if (dictationCorrector is null) return;
        Console.WriteLine($"Correction model ({dictationCorrector.Name}) unloaded after {DictationCorrectorIdleTime.TotalMinutes:0.#} minutes without dictation.");
        dictationCorrector.Dispose();
        dictationCorrector = null;
    }

    internal bool IsDictationCorrectorIdleTimerRunning => dictationCorrectorIdleTimer.IsEnabled;

    public void ApplyShowClickySetting(ClickyConfiguration clickyConfiguration)
    {
        CursorOverlayManager?.SetCursorAlwaysVisible(clickyConfiguration.IsClickyCursorAlwaysVisible);
    }

    /// <summary>The registry is the truth on start (the user may have removed the value, or moved the exe).</summary>
    public void SyncStartWithWindowsFromRegistry()
    {
        bool isRegistered;
        try
        {
            isRegistered = IsStartWithWindowsRegistered();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Couldn't read the Start with Windows setting: {exception.Message}");
            return;
        }

        if (ClickyConfigurationStore!.CurrentConfiguration.StartWithWindows != isRegistered)
            ClickyConfigurationStore.UpdateAndSave(configuration => configuration.StartWithWindows = isRegistered);
    }

    public void ApplyStartWithWindowsSetting(ClickyConfiguration clickyConfiguration)
    {
        try
        {
            if (IsStartWithWindowsRegistered() == clickyConfiguration.StartWithWindows) return;
            SetStartWithWindowsRegistered(clickyConfiguration.StartWithWindows);
            Console.WriteLine($"Start with Windows turned {(clickyConfiguration.StartWithWindows ? "on" : "off")}.");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Couldn't change Start with Windows: {exception.Message}");
            // Put the toggle back to what the registry really says; that save finds them equal and stops.
            dispatcher.BeginInvoke(SyncStartWithWindowsFromRegistry);
        }
    }

    public void ApplyHistorySettings(ClickyConfiguration clickyConfiguration)
    {
        if (ConversationLog is not null) ConversationLog.Keep = clickyConfiguration.History.Keep;
        HistoryPeekWindow?.Apply(clickyConfiguration.History);
    }

    /// <summary>Tray "Clear conversation history…": deletes every saved conversation after the user says yes.</summary>
    public void ClearConversationHistory()
    {
        if (ConversationLog is null) return;
        if (!ConfirmClearConversationHistory()) return;
        ConversationLog.Clear();
        HistoryPeekWindow?.Reload();
        Console.WriteLine("Conversation history cleared.");
    }

    /// <summary>Asks whether the user accepts Woof's licence (true accepts). The default refuses.</summary>
    public Func<bool> ConfirmWoofLicense { get; init; } = () => false;

    internal const string WoofLicenseQuestion =
        "Woof Juno is Underdog Woof's voice, under the Underdog Non-Commercial License 1.0.\n\n" +
        "It is free for personal use, research and non-profits. Any use by or for a company, in a business's work, or that " +
        "earns money needs a commercial licence, which you arrange with Underdog yourself (license@conway.tech).\n\n" +
        "Setting it up downloads Woof (41 MB) and numpy into Pointling's models folder. If this PC has no Python, Pointling installs " +
        "Python 3.14 for you (python.org, for your user only).\n\nAccept the licence and set up Woof Juno?";

    private bool isAskingWoofLicense;

    /// <summary>
    /// Woof Juno was picked without its licence accepted. Asked after the current settings change finishes, once at a time:
    /// yes records the acceptance (the save prepares the voice again, which sets Woof up), no puts the voice back to Kokoro.
    /// </summary>
    public void AskWoofLicenseSoon()
    {
        if (isAskingWoofLicense || ClickyConfigurationStore is not { } store) return;
        isAskingWoofLicense = true;
        dispatcher.BeginInvoke(() =>
        {
            bool accepted = ConfirmWoofLicense();
            isAskingWoofLicense = false;
            store.UpdateAndSave(configuration =>
            {
                if (accepted) configuration.Voice.WoofLicenseAccepted = true;
                else configuration.Voice.VoiceEngine = TextToSpeechEngineKind.Kokoro;
            });
        });
    }

    public void ApplyVoiceSettings(ClickyConfiguration clickyConfiguration)
    {
        SpeechToTextTranscriber?.Prepare(clickyConfiguration.Voice);
        if (TextToSpeechSpeaker is WoofSpeaker speaker) speaker.Services = clickyConfiguration.Meeting.Transcription;
        TextToSpeechSpeaker?.Prepare(clickyConfiguration.Voice);
        if (MicrophoneRecorder is not null) MicrophoneRecorder.KeepOpenAfterRecording = GetMicrophoneKeepOpenTime(clickyConfiguration.Voice);
        ApplyGestureTimings(clickyConfiguration.Voice);
    }

    /// <summary>voice.tapMaxMs and voice.doubleTapGapMs: what counts as a tap, and how quick a double-tap must be.</summary>
    public void ApplyGestureTimings(VoiceSettings voiceSettings)
    {
        pushToTalkGestureRecognizer.TapMaximumDuration = voiceSettings.GetTapMaximumDuration();
        pushToTalkGestureRecognizer.DoubleTapMaximumGap = voiceSettings.GetDoubleTapMaximumGap();
    }

    /// <summary>A follow-up within two minutes records at once instead of waiting 0.35–1.3 s for the device to open.</summary>
    public static TimeSpan GetMicrophoneKeepOpenTime(VoiceSettings voiceSettings) =>
        voiceSettings.InstantListening ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(2);

    /// <summary>Tray debug item (E7 checkpoint): speaks a reply-length line; push-to-talk or a second click interrupts it.</summary>
    public async void SpeakTestLine()
    {
        if (TextToSpeechSpeaker is null) return;
        System.Diagnostics.Stopwatch speechStopwatch = System.Diagnostics.Stopwatch.StartNew();
        await TextToSpeechSpeaker.SpeakAsync("Hi, I'm Pointling. Hold control and alt, ask me about anything on your screen, " +
            "and I'll point you right to it.", CancellationToken.None);
        Console.WriteLine($"Speak test line finished after {speechStopwatch.ElapsedMilliseconds} ms");
    }

    public async void SaveDebugScreenshots()
    {
        if (DisplayMonitorCatalog is null) return;
        try
        {
            await SaveDebugScreenshotsAsync(DisplayMonitorCatalog.Monitors);
        }
        catch (Exception exception)
        {
            ShowErrorMessage($"Pointling couldn't save debug screenshots: {exception.Message}");
        }
    }

    public void ApplyPushToTalkShortcutSetting(ClickyConfiguration clickyConfiguration)
    {
        PushToTalkShortcut.TryParse(clickyConfiguration.PushToTalkShortcut, out PushToTalkShortcut pushToTalkShortcut);
        PushToTalkKeyboardHook?.ChangeShortcut(pushToTalkShortcut);
    }

    /// <summary>
    /// The dictation shortcut (one with a non-modifier key; "" or an invalid one turns it off) and the correction model, which
    /// is dropped when its setting changes and loads when the notepad next opens (never at start-up).
    /// </summary>
    public void ApplyDictationSettings(ClickyConfiguration clickyConfiguration)
    {
        DictationSettings settings = clickyConfiguration.Dictation;
        ClickyLogFile.LogText = clickyConfiguration.LogText; // Top-level, applied with the dictation settings it used to sit in.
        bool isShortcutValid = PushToTalkShortcut.TryParse(settings.Shortcut, out PushToTalkShortcut dictationShortcut)
            && dictationShortcut.TriggerVirtualKeyCode is not null;
        if (!isShortcutValid && settings.Shortcut.Trim().Length > 0)
            Console.WriteLine($"Dictation shortcut \"{settings.Shortcut}\" needs a key besides the modifiers (like ctrl+alt+space); dictation shortcut off.");
        PushToTalkKeyboardHook?.ChangeDictationShortcut(isShortcutValid ? dictationShortcut : null);

        string speechModel = settings.SpeechModel.Trim().ToLowerInvariant();
        if (speechModel.Length > 0 && speechModel != settings.GetSpeechModel())
            Console.WriteLine($"Dictation speechModel \"{settings.SpeechModel}\" isn't \"nemotron\", \"api\", \"elevenlabs\", \"assemblyai\" or \"deepgram\"; using nemotron.");
        DictationSpeechToText?.Use(settings, clickyConfiguration.Meeting.Transcription);
        QuestionSpeechToText?.Use(new DictationSettings { SpeechModel = clickyConfiguration.Voice.SpeechService, Api = settings.Api },
            clickyConfiguration.Meeting.Transcription);

        string? wantedModel = settings.Polish && settings.GetPolishModel().Length > 0 ? settings.GetPolishModel() : null;
        if (wantedModel == wantedCorrectorModel) return;
        wantedCorrectorModel = wantedModel;
        dictationCorrector?.Dispose();
        dictationCorrector = null;
        dictationCorrectorIdleTimer.Stop();
    }

    /// <summary>The panel follows the turn event log (from the start, so nothing is missed) and shows how each turn ended.</summary>
    public async Task ShowAnswersInPanelAsync(System.Threading.Channels.ChannelReader<CompanionTurnEvent> turnEvents)
    {
        try
        {
            await foreach (CompanionTurnEvent turnEvent in turnEvents.ReadAllAsync())
            {
                if (CompanionPanelText.GetTurnNote(turnEvent) is { } turnNote) ShowVoiceNote(turnNote);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Clicky is quitting: stop the hooks, child processes and models, and close the windows.</summary>
    public void Shutdown()
    {
        // First, while the config and Claude are still there: a running meeting's transcript (and notes, if quick) is saved.
        MeetingController?.StopForExit();
        if (ClickyConfigurationStore is not null)
        {
            ClickyConfigurationStore.ConfigurationChanged -= ApplyShowClickySetting;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyStartWithWindowsSetting;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyPushToTalkShortcutSetting;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyDictationSettings;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyMeetingShortcutSetting;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyVoiceSettings;
            ClickyConfigurationStore.ConfigurationChanged -= ApplyHistorySettings;
            ClickyConfigurationStore.Dispose();
        }

        PushToTalkKeyboardHook?.Dispose();
        GuidedWalkthrough?.Dispose();
        AgentJobManager?.Dispose(); // Background jobs are Clicky's children: they stop with it.
        GlobalMouseHook?.Dispose();
        TypedScreenQuestionRunner?.Shutdown(); // A prestarted CLI process or the Claude session would outlive Clicky otherwise.
        dictationCorrector?.Dispose();
        MicrophoneRecorder?.Dispose();
        DictationSpeechToText?.Dispose();
        SpeechToTextTranscriber?.Dispose();
        TextToSpeechSpeaker?.Dispose();

        CompanionPanelWindow?.Close();
        HistoryPeekWindow?.Close();
        CursorOverlayManager?.Dispose();
        DisplayMonitorCatalog?.Dispose();
    }
}
