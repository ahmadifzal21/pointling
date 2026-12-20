using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Clicky.Windows.Agents;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// What App.OnStartup wires together, driven through <see cref="ClickyAppParts"/> on an STA dispatcher: the settings handlers,
/// the push-to-talk gestures, the dictation notepad shortcut, finished jobs, the history and shutdown. The registry, dialogs,
/// models, microphone and gesture clock are fakes, and the only "monitor" is a 64-pixel square.
/// </summary>
public sealed class AppShellClickyAppPartsCoverageTests
{
    [Fact]
    public void WaitingPhraseDelay_AndMicrophoneKeepOpenTime_FollowTheVoiceSettings()
    {
        Assert.Equal(TimeSpan.FromSeconds(1.5), ClickyAppParts.GetWaitingPhraseDelay(new VoiceSettings { WaitingPhraseDelaySeconds = 1.5 }));
        Assert.Null(ClickyAppParts.GetWaitingPhraseDelay(new VoiceSettings { WaitingPhraseDelaySeconds = 0 }));
        Assert.Equal(Timeout.InfiniteTimeSpan, ClickyAppParts.GetMicrophoneKeepOpenTime(new VoiceSettings { InstantListening = true }));
        Assert.Equal(TimeSpan.FromMinutes(2), ClickyAppParts.GetMicrophoneKeepOpenTime(new VoiceSettings { InstantListening = false }));
    }

    [Fact]
    public void VoiceNotesRaisedOnAnotherThread_AreShownOnTheDispatcher() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();

        Task.Run(() => rig.Parts.ShowVoiceNoteFromAnyThread("Downloading speech model: 42%")).Wait();
        Assert.Empty(rig.VoiceNotes);
        StaTestThread.DrainDispatcher();

        Assert.Equal(["Downloading speech model: 42%"], rig.VoiceNotes);
    });

    [Fact]
    public void TheGuide_HearsTheSpeechModelsProgress_AndHowEachKeyCheckCameOut_NeverTheKey() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        ApiKeySlot slot = rig.Store.CurrentConfiguration.ApiKeySlots()[^1];
        List<(string PlainKey, ApiKeySlot Slot)> testedKeys = [];
        Settings.ApiKeyTester tester = rig.Parts.ReportKeyChecks((testedSlot, plainKey, _, _) =>
        {
            testedKeys.Add((plainKey, testedSlot));
            return Task.FromResult(new Settings.ApiKeyCheckResult(false, "example.com turned the key down (HTTP 401). Check you copied the whole key."));
        });
        rig.Parts.PublishSpeechModelStatus("No guide yet: nothing to tell.");
        rig.Parts.PublishVoiceStatus("No guide yet: nothing to tell.");
        Assert.False(tester(slot, "sk-secret", rig.Store.CurrentConfiguration, CancellationToken.None).Result.Works);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); // Runs the publishes queued so far.

        Guide.GuideSignalHub hub = new();
        List<Guide.GuideSignal> published = [];
        hub.Published += published.Add;
        rig.Parts.GuideSignals = hub;
        rig.Parts.PublishSpeechModelStatus("Downloading live speech model: 42%");
        rig.Parts.PublishVoiceStatus("Setting up Woof Juno: installing numpy…");
        Settings.ApiKeyCheckResult result = tester(slot, "sk-secret", rig.Store.CurrentConfiguration, CancellationToken.None).Result;
        PumpUntil(() => published.Count == 3);

        Assert.Equal([new Guide.GuideSignal.ModelProgress("Downloading live speech model: 42%"),
            new Guide.GuideSignal.VoiceStatus("Setting up Woof Juno: installing numpy…"),
            new Guide.GuideSignal.KeyChecked(slot.SettingName, false, result.Message)], published);
        Assert.Equal([("sk-secret", slot), ("sk-secret", slot)], testedKeys);
        Assert.DoesNotContain("sk-secret", published[1].ToString());
    });

    [Fact]
    public void StartWithWindows_OnStart_FollowsTheRegistry_AndAnUnreadableRegistryChangesNothing() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        int savedChanges = 0;
        rig.Store.ConfigurationChanged += _ => savedChanges++;

        rig.RegistryReadFailure = new UnauthorizedAccessException("policy");
        rig.IsRegistered = true;
        rig.Parts.SyncStartWithWindowsFromRegistry();
        Assert.Equal((false, 0), (rig.Store.CurrentConfiguration.StartWithWindows, savedChanges));

        rig.RegistryReadFailure = null;
        rig.Parts.SyncStartWithWindowsFromRegistry();
        Assert.Equal((true, 1), (rig.Store.CurrentConfiguration.StartWithWindows, savedChanges));
        Assert.True(ClickyConfigurationStore.LoadOrCreate(rig.Store.ConfigurationFilePath).CurrentConfiguration.StartWithWindows);

        rig.Parts.SyncStartWithWindowsFromRegistry(); // Already in step: no save.
        Assert.Equal(1, savedChanges);
    });

    [Fact]
    public void StartWithWindowsToggle_WritesTheRegistryOnlyWhenItDiffers_AndAFailedWriteResetsTheToggle() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Store.ConfigurationChanged += rig.Parts.ApplyStartWithWindowsSetting;

        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = true);
        Assert.Equal([true], rig.RegistryWrites);
        rig.Store.UpdateAndSave(configuration => configuration.ReadScreenText = !configuration.ReadScreenText); // Unrelated save.
        Assert.Equal([true], rig.RegistryWrites);
        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = false);
        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = true);
        Assert.Equal([true, false, true], rig.RegistryWrites);

        rig.RegistryWriteFailure = new UnauthorizedAccessException("blocked by policy");
        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = false);
        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows is false);
        StaTestThread.DrainDispatcher();

        Assert.Equal([true, false, true], rig.RegistryWrites);
        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows); // Back to what the registry says.
    });

    [Fact]
    public void ShowClicky_ShowsAndHidesTheOverlay_AndIsIgnoredBeforeTheOverlayExists() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        ClickyConfiguration showClicky = new() { IsClickyCursorAlwaysVisible = true };
        rig.Parts.ApplyShowClickySetting(showClicky);

        rig.WireOverlay();
        rig.Parts.ApplyShowClickySetting(showClicky);
        Assert.True(rig.Parts.CursorOverlayManager!.IsOverlayVisible);
        rig.Parts.ApplyShowClickySetting(new ClickyConfiguration { IsClickyCursorAlwaysVisible = false });
        Assert.False(rig.Parts.CursorOverlayManager.IsOverlayVisible);
    });

    [Fact]
    public void VoiceSettings_ReachBothModelsAndTheMicrophone() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        ClickyConfiguration instantListening = new() { Voice = new VoiceSettings { InstantListening = true } };
        rig.Parts.ApplyVoiceSettings(instantListening); // Nothing built yet.

        RecordingTranscriber transcriber = new();
        RecordingSpeaker speaker = new();
        rig.Parts.SpeechToTextTranscriber = transcriber;
        rig.Parts.TextToSpeechSpeaker = speaker;
        rig.Parts.MicrophoneRecorder = rig.CreateMicrophoneRecorder();
        rig.Parts.ApplyVoiceSettings(instantListening);

        Assert.Same(instantListening.Voice, Assert.Single(transcriber.PreparedWith));
        Assert.Same(instantListening.Voice, Assert.Single(speaker.PreparedWith));
        Assert.Equal(Timeout.InfiniteTimeSpan, rig.Parts.MicrophoneRecorder.KeepOpenAfterRecording);
    });

    [Fact]
    public void AVoiceServicePickedInSettings_IsStartedWithItsKeyFromMeetingTranscription() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        List<(string Provider, MeetingServiceSettings Service)> serviceVoicesStarted = [];
        using WoofSpeaker woofSpeaker = new(new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(),
            (_, _) => throw new InvalidOperationException("Woof isn't picked."), () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers",
            ["One moment."], (provider, service, _) =>
            {
                serviceVoicesStarted.Add((provider, service));
                throw new InvalidOperationException("No network in tests."); // Caught by the speaker: Kokoro speaks instead.
            });
        List<string> statuses = [];
        woofSpeaker.StatusChanged += statuses.Add;
        rig.Parts.TextToSpeechSpeaker = woofSpeaker;
        ClickyConfiguration deepgramSpeaks = new() { Voice = new VoiceSettings { VoiceService = "deepgram" } };
        deepgramSpeaks.Meeting.Transcription.Deepgram.ApiKey = "dg-key";

        rig.Parts.ApplyVoiceSettings(deepgramSpeaks);

        // Handed the keys before it prepared: without them it would say the key is missing and never start Deepgram's voice.
        Assert.Equal([("deepgram", deepgramSpeaks.Meeting.Transcription.Deepgram)], serviceVoicesStarted);
        Assert.DoesNotContain(statuses, status => status.Contains("needs its key"));
    });

    [Fact]
    public void SpeakTestLine_SpeaksTheIntroduction_OnlyOnceThereIsASpeaker() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Parts.SpeakTestLine();

        RecordingSpeaker speaker = new();
        rig.Parts.TextToSpeechSpeaker = speaker;
        rig.Parts.SpeakTestLine();
        StaTestThread.DrainDispatcher();

        Assert.StartsWith("Hi, I'm Pointling.", Assert.Single(speaker.Spoken));
    });

    [Fact]
    public void DebugScreenshots_CoverEveryMonitor_AndAFailureIsShownToTheUser() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Parts.SaveDebugScreenshots();
        Assert.Empty(rig.SavedScreenshotMonitors);

        rig.Parts.DisplayMonitorCatalog = rig.CreateCatalog();
        rig.Parts.SaveDebugScreenshots();
        StaTestThread.DrainDispatcher();
        Assert.Same(rig.Parts.DisplayMonitorCatalog.Monitors, Assert.Single(rig.SavedScreenshotMonitors));
        Assert.Empty(rig.ErrorMessages);

        rig.SaveScreenshots = _ => Task.FromException(new IOException("disk full"));
        rig.Parts.SaveDebugScreenshots();
        StaTestThread.DrainDispatcher();
        Assert.Equal(["Pointling couldn't save debug screenshots: disk full"], rig.ErrorMessages);
    });

    [Fact]
    public void AnsweredTurns_GoIntoTheHistoryAndTheOpenPeek_AndAHistoryProblemDoesNotFailTheTurn() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WireHistory();
        rig.Parts.HistoryPeekWindow!.ShowFromTray();

        rig.Parts.AddTurnToHistory("what is this?", "The Share button.", true, "ClaudeCodeCli");

        ConversationTurn savedTurn = Assert.Single(rig.Parts.ConversationLog!.Read(Assert.Single(rig.Parts.ConversationLog.Sessions())).Turns);
        Assert.Equal(("what is this?", "The Share button.", true, "ClaudeCodeCli"), (savedTurn.User, savedTurn.Reply, savedTurn.Voice, savedTurn.Backend));
        Assert.Single(rig.Parts.HistoryPeekWindow.Turns);

        rig.Parts.ConversationLog = null;
        Assert.Null(Record.Exception(() => rig.Parts.AddTurnToHistory("again?", "Yes.", false, "CodexCli")));
    });

    [Fact]
    public void ClearConversationHistory_AsksFirst_AndClearsOnlyOnYes() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Parts.ClearConversationHistory();
        Assert.Equal(0, rig.ConfirmCount); // No history yet: nothing to ask about.

        rig.WireHistory();
        HistoryPeekWindow peek = rig.Parts.HistoryPeekWindow!;
        rig.Parts.HistoryPeekWindow = null;
        rig.Parts.ConversationLog!.Append("first", "one", false, "CodexCli");
        rig.ConfirmAnswer = false;
        rig.Parts.ClearConversationHistory();
        Assert.Single(rig.Parts.ConversationLog.Sessions());

        rig.ConfirmAnswer = true;
        rig.Parts.ClearConversationHistory();
        Assert.Empty(rig.Parts.ConversationLog.Sessions());

        rig.Parts.HistoryPeekWindow = peek;
        rig.Parts.ConversationLog.Append("second", "two", false, "CodexCli");
        peek.ShowFromTray();
        Assert.Single(peek.Turns);
        rig.Parts.ClearConversationHistory();
        Assert.Empty(peek.Turns);
        Assert.Equal(3, rig.ConfirmCount);
    });

    [Fact]
    public void HistorySettings_ReachTheLogAndThePeek() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        ClickyConfiguration keepNothing = new() { History = new HistorySettings { Keep = false, HoverReveal = false } };
        rig.Parts.ApplyHistorySettings(keepNothing);

        rig.WireHistory();
        rig.Parts.HistoryPeekWindow!.ShowFromTray();
        rig.Parts.ApplyHistorySettings(keepNothing);

        Assert.False(rig.Parts.ConversationLog!.Keep);
        Assert.True(rig.Parts.HistoryPeekWindow.IsCardShown); // Opened from the tray, so turning hover off doesn't close it.
    });

    [Fact]
    public void FinishedJobs_AreShownOnACard_AndSpokenOnlyWhileClickyIsIdle() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        RecordingSpeaker speaker = new();
        rig.Parts.TextToSpeechSpeaker = speaker;
        rig.Parts.InteractionStateMachine = new CompanionInteractionStateMachine(_ => { });
        AgentJob Finished(string title, AgentJobStatus status) =>
            new("job-1", title, "task", @"C:\jobs\" + title) { Status = status, LastMessage = "All set." };

        rig.Parts.AnnounceFinishedJob(Finished("Report", AgentJobStatus.Done));
        rig.Parts.AnnounceFinishedJob(Finished("Budget", AgentJobStatus.NeedsYou));
        rig.Parts.InteractionStateMachine.Apply(CompanionInteractionTrigger.ShortcutPressed);
        rig.Parts.AnnounceFinishedJob(Finished("Backup", AgentJobStatus.Failed));

        Assert.Equal([("Report is done.", "All set.\n\n**Folder:** C:\\jobs\\Report"),
            ("Budget has a question for you.", "All set.\n\n**Folder:** C:\\jobs\\Budget"),
            ("Backup didn't work out.", "All set.\n\n**Folder:** C:\\jobs\\Backup")], rig.ResultCards);
        Assert.Equal(["Report is done.", "Budget has a question for you."], speaker.Spoken);
    });

    [Fact]
    public void AFinishedJob_DuringMeetingNotes_IsShownButNotSaid() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        RecordingSpeaker speaker = new();
        rig.Parts.TextToSpeechSpeaker = speaker;
        rig.Parts.InteractionStateMachine = new CompanionInteractionStateMachine(_ => { });
        rig.Parts.ShouldSpeak = () => false; // Meeting notes run: the call would hear it.

        rig.Parts.AnnounceFinishedJob(new AgentJob("job-1", "Report", "task", @"C:\jobs\Report") { Status = AgentJobStatus.Done, LastMessage = "All set." });

        Assert.Equal("Report is done.", Assert.Single(rig.ResultCards).Headline);
        Assert.Empty(speaker.Spoken);
    });

    [Fact]
    public void AFinishedJob_WhileTheNotepadListens_IsShownButNotSaid() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.WireNotepad("Note.");
        RecordingSpeaker speaker = new();
        rig.Parts.TextToSpeechSpeaker = speaker;
        AgentJob job = new("job-1", "Report", "task", @"C:\jobs\Report") { Status = AgentJobStatus.Done, LastMessage = "All set." };

        rig.Parts.AnnounceFinishedJob(job); // The notepad is closed: said.
        rig.Parts.StartDictationIfNotListening();
        PumpUntil(() => rig.Parts.DictationNotepadSession!.IsListening);
        rig.Parts.AnnounceFinishedJob(job); // The note would get the line.

        Assert.Equal(2, rig.ResultCards.Count);
        Assert.Equal(["Report is done."], speaker.Spoken);
    });

    [Fact]
    public void AFinishedJob_IsNotSpoken_WhileAPressWaitsForTheMicrophonesFirstSound() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        RecordingSpeaker speaker = new();
        rig.Parts.TextToSpeechSpeaker = speaker;

        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0); // The fake microphone sends nothing yet.
        rig.Parts.AnnounceFinishedJob(new AgentJob("job-1", "Report", "task", @"C:\jobs\Report") { Status = AgentJobStatus.Done, LastMessage = "All set." });

        Assert.Empty(speaker.Spoken); // The press is under way, so Clicky keeps quiet...
        Assert.NotEqual(CompanionVoiceState.Listening, rig.VoiceStates[^1]); // ...though it doesn't show Listening yet.
        Assert.Equal("Report is done.", Assert.Single(rig.ResultCards).Headline);
        rig.HearSomething();
    });

    [Fact]
    public void PushToTalkShortcutSetting_ReachesTheHook_AndABadValueFallsBackInsteadOfThrowing() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Parts.ApplyPushToTalkShortcutSetting(new ClickyConfiguration { PushToTalkShortcut = "ctrl+shift" });

        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        rig.Parts.PushToTalkKeyboardHook = keyboardHook;
        Assert.Null(Record.Exception(() => rig.Parts.ApplyPushToTalkShortcutSetting(new ClickyConfiguration { PushToTalkShortcut = "not a shortcut" })));
        Assert.False(keyboardHook.IsInstalled); // Changing the shortcut never installs the hook by itself.
    });

    [Fact]
    public void DictationSettings_SetTheShortcutModelAndCorrector_ReplacingTheCorrectorOnlyWhenItsModelChanges() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        bool originalLogText = ClickyLogFile.LogText;
        try
        {
            // Nothing built yet, an unknown speech model and a modifier-only shortcut: logged, never thrown.
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt", speechModel: "whisper", logText: true));
            Assert.True(ClickyLogFile.LogText);
            Assert.Null(rig.Parts.PrepareDictationCorrector());

            using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
            rig.Parts.PushToTalkKeyboardHook = keyboardHook;
            DictationSpeechToText dictationSpeechToText = new(new RecordingTranscriber());
            rig.Parts.DictationSpeechToText = dictationSpeechToText;
            List<string> dictationProblems = [];
            dictationSpeechToText.StatusChanged += dictationProblems.Add;
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt", speechModel: "api"));
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "", speechModel: "parakeet-not-really"));
            Assert.Single(dictationProblems); // The empty API settings were reported by the speech model it was given.

            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: " quill-0.8b "));
            Assert.Empty(rig.CreatedCorrectors); // Never loaded at start-up or on a settings change: only when the notepad asks.
            RecordingCorrector firstCorrector = Assert.IsType<RecordingCorrector>(rig.Parts.PrepareDictationCorrector());
            Assert.Equal(("qwen2.5-1.5b-gguf", 1), (firstCorrector.Name, firstCorrector.PrepareCount)); // Quill is gone: the default model.
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: "qwen2.5-1.5b-gguf"));
            Assert.Same(firstCorrector, rig.Parts.PrepareDictationCorrector());
            Assert.Single(rig.CreatedCorrectors);
            Assert.Equal(2, firstCorrector.PrepareCount); // Asking for it retries a failed load.

            using (ConsoleCapture console = new())
            {
                firstCorrector.RaiseStatus("Loading correction model...");
                firstCorrector.RaiseStatus("Correction model ready.");
                StaTestThread.DrainDispatcher();
                Assert.Equal(["Loading correction model...", "Correction model ready."], rig.VoiceNotes);
                Assert.Matches(@"Correction model ready \(qwen2\.5-1\.5b-gguf\) \+\d+ ms from load start", console.Text);
                Assert.DoesNotContain("Loading correction model", console.Text); // Only the ready line is logged.
            }

            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: "qwen2.5-0.5b"));
            Assert.True(firstCorrector.IsDisposed);
            Assert.Equal("qwen2.5-0.5b", rig.Parts.PrepareDictationCorrector()!.Name);
            Assert.Equal(2, rig.CreatedCorrectors.Count);

            using (ConsoleCapture console = new())
            {
                rig.Parts.UnloadIdleDictationCorrector(); // No notepad at all: idle, so it goes.
                Assert.Contains("Correction model (qwen2.5-0.5b) unloaded after 2 minutes without dictation.", console.Text);
            }
            Assert.True(rig.CreatedCorrectors[1].IsDisposed);
            Assert.False(rig.Parts.IsDictationCorrectorIdleTimerRunning);

            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: "  "));
            Assert.Null(rig.Parts.PrepareDictationCorrector());
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: false, polishModel: "qwen2.5-0.5b"));
            Assert.Null(rig.Parts.PrepareDictationCorrector());
            Assert.Equal(2, rig.CreatedCorrectors.Count);
        }
        finally
        {
            ClickyLogFile.LogText = originalLogText;
        }
    });

    [Fact]
    public void TheCorrectionModel_LoadsAsTheNotepadOpens_AndIsUnloadedWhenIdle_NeverWhileTheNotepadListensOrItIsStillLoading() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new(dictationCorrectorIdleTime: TimeSpan.FromMilliseconds(30)); // Instead of the real 2 minutes.
        rig.WirePushToTalk();
        rig.WireNotepad("Note.");
        rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: "qwen2.5-0.5b"));
        Assert.Empty(rig.CreatedCorrectors); // Nothing loads at start-up.
        rig.Parts.UnloadIdleDictationCorrector(); // Nothing loaded: nothing to unload.

        rig.Parts.StartDictationIfNotListening();
        PumpUntil(() => rig.Parts.DictationNotepadSession!.IsListening);
        RecordingCorrector corrector = Assert.Single(rig.CreatedCorrectors);
        Assert.Equal(1, corrector.PrepareCount); // Loaded (downloaded the first time) as the notepad opened.
        rig.Parts.UnloadIdleDictationCorrector(); // The notepad is listening: kept, and the timer goes on.
        Assert.False(corrector.IsDisposed);
        Assert.True(rig.Parts.IsDictationCorrectorIdleTimerRunning);

        rig.Parts.HandleDictationShortcutTransition(PushToTalkShortcutTransition.Pressed);
        PumpUntil(() => rig.InsertedNotes.Count == 1 && !rig.Parts.DictationNotepadSession!.IsListening);
        corrector.IsReady = false; // As if still downloading: a download is never cut off.
        rig.Parts.UnloadIdleDictationCorrector();
        Assert.False(corrector.IsDisposed);
        Assert.True(rig.Parts.IsDictationCorrectorIdleTimerRunning);

        corrector.IsReady = true;
        PumpUntil(() => corrector.IsDisposed); // The timer itself, shortened.
        Assert.False(rig.Parts.IsDictationCorrectorIdleTimerRunning);

        rig.Parts.StartDictationIfNotListening();
        PumpUntil(() => rig.CreatedCorrectors.Count == 2); // Loaded again when the notepad next opens.
    });

    [Fact]
    public void HeldKeyQuestions_ListenWithVoiceSpeechService_AndOnlyAnUnknownDictationModelIsWarnedAbout() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        DictationSpeechToText dictationSpeechToText = new(new RecordingTranscriber());
        DictationSpeechToText questionSpeechToText = new(new RecordingTranscriber(), use: "question");
        rig.Parts.DictationSpeechToText = dictationSpeechToText;
        rig.Parts.QuestionSpeechToText = questionSpeechToText;
        List<string> dictationProblems = [];
        List<string> questionProblems = [];
        dictationSpeechToText.StatusChanged += dictationProblems.Add;
        questionSpeechToText.StatusChanged += questionProblems.Add;
        ClickyConfiguration deepgramHearsQuestions = Dictation(shortcut: "ctrl+alt+space", speechModel: "  ");
        deepgramHearsQuestions.Voice.SpeechService = "deepgram";

        using (ConsoleCapture console = new())
        {
            rig.Parts.ApplyDictationSettings(deepgramHearsQuestions);
            Assert.DoesNotContain("Dictation speechModel", console.Text); // Blank means the default, Nemotron: nothing to warn about.
        }
        Assert.Empty(dictationProblems);
        Assert.Contains("Deepgram needs your Deepgram key to listen", Assert.Single(questionProblems));

        using (ConsoleCapture console = new())
        {
            rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", speechModel: "whisper"));
            Assert.Contains("Dictation speechModel \"whisper\" isn't", console.Text);
        }
        Assert.Single(questionProblems); // Questions are back on this PC: nothing more to report.
    });

    private static ClickyConfiguration Dictation(string shortcut, string speechModel = "nemotron", bool polish = false, string polishModel = "",
        bool logText = false) =>
        new()
        {
            LogText = logText,
            Dictation = new DictationSettings { Shortcut = shortcut, SpeechModel = speechModel, Polish = polish, PolishModel = polishModel }
        };

    [Fact]
    public void TurnEvents_ShowHowEachTurnEnded_UntilClickyQuits() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        CompanionTurnEventLog turnEventLog = new();
        Task following = rig.Parts.ShowAnswersInPanelAsync(turnEventLog.Follow(0, rig.Parts.AppExitCancellation.Token));

        int turnId = turnEventLog.StartTurn("question");
        turnEventLog.Append(turnId, CompanionTurnEventKind.ReplyReady, "Top right, next to Share.");
        turnEventLog.Append(turnId, CompanionTurnEventKind.Failed, "The answer timed out.");
        PumpUntil(() => rig.VoiceNotes.Count == 2);
        rig.Parts.AppExitCancellation.Cancel();
        StaTestThread.WaitFor(following);

        Assert.Equal(["Answered: Top right, next to Share.", "The answer timed out."], rig.VoiceNotes);
        Assert.True(following.IsCompletedSuccessfully);

        // A reader that ends by being cancelled stops the follower quietly too.
        System.Threading.Channels.Channel<CompanionTurnEvent> cancelledEvents = System.Threading.Channels.Channel.CreateUnbounded<CompanionTurnEvent>();
        cancelledEvents.Writer.TryComplete(new OperationCanceledException());
        Task followingCancelled = rig.Parts.ShowAnswersInPanelAsync(cancelledEvents.Reader);
        StaTestThread.WaitFor(followingCancelled);
        Assert.True(followingCancelled.IsCompletedSuccessfully);
    });

    [Fact]
    public void HoldingTheShortcut_ListensAndFollowsTheMouse_AndReleasingAnswers() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();

        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        Assert.Equal(1, rig.Mouse.ActiveLeases);
        rig.HearSomething();
        Assert.NotNull(rig.Parts.TypedScreenQuestionRunner!.TakeCaptureFromPress()); // The screen was captured at the press.

        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 1);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
        Assert.NotEqual(CompanionVoiceState.Listening, rig.VoiceStates[^1]);
        Assert.False(rig.Parts.IsHandsFreeCapTimerRunning);
    });

    [Fact]
    public void AQuickTap_IsDroppedQuietly() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();

        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 0.1);

        Assert.Equal(0, rig.Mouse.ActiveLeases);
        Assert.Equal(CompanionVoiceState.Idle, rig.VoiceStates[^1]);
        Assert.DoesNotContain(rig.VoiceNotes, note => note.Contains("hands-free"));
    });

    [Fact]
    public void ADoubleTap_ListensHandsFree_UntilTheNextTap() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        List<Clicky.Windows.Guide.GuideSignal> guideSignals = [];
        rig.Parts.GuideSignals = new Clicky.Windows.Guide.GuideSignalHub();
        rig.Parts.GuideSignals.Published += guideSignals.Add;

        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 0.1);
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0.2);
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 0.3);

        Assert.Equal("Listening hands-free. Tap the shortcut again to send.", rig.VoiceNotes[^1]);
        Assert.True(rig.Parts.IsHandsFreeCapTimerRunning);
        Assert.Equal(TimeSpan.FromSeconds(0.2) + PushToTalkGestureRecognizer.HandsFreeMaximumDuration - TimeSpan.FromSeconds(0.3),
            rig.Parts.HandsFreeCapTimerInterval);
        rig.HearSomething(); // Still recording after the second tap's release.

        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 5);
        Assert.False(rig.Parts.IsHandsFreeCapTimerRunning);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 5.1); // This release only ends the tap.
        Assert.Equal(0, rig.Mouse.ActiveLeases);
        // The guide sees the keys go down and up, each gesture, and whether a send ended hands-free listening.
        Assert.Equal<Clicky.Windows.Guide.GuideSignal>(
        [
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(true),
            new Clicky.Windows.Guide.GuideSignal.GestureAction(PushToTalkGestureAction.StartListening, EndsHandsFree: false),
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(false),
            new Clicky.Windows.Guide.GuideSignal.GestureAction(PushToTalkGestureAction.StopAndDiscard, EndsHandsFree: false),
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(true),
            new Clicky.Windows.Guide.GuideSignal.GestureAction(PushToTalkGestureAction.StartListening, EndsHandsFree: false),
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(false),
            new Clicky.Windows.Guide.GuideSignal.HandsFreeStarted(),
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(true),
            new Clicky.Windows.Guide.GuideSignal.GestureAction(PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true),
            new Clicky.Windows.Guide.GuideSignal.ShortcutHeld(false)
        ], guideSignals);
    });

    [Fact]
    public void HandsFreeListening_StopsByItselfAtTheCap() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 0.1);
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0.2);

        // The UI thread was busy: by the time the release is handled, the cap has already passed.
        rig.GestureTime = TimeSpan.FromSeconds(0.3);
        rig.Parts.HandlePushToTalkShortcutTransition(PushToTalkShortcutTransition.Released);
        rig.GestureTime = PushToTalkGestureRecognizer.HandsFreeMaximumDuration + TimeSpan.FromSeconds(1);
        StaTestThread.DrainDispatcher();
        Assert.Equal(TimeSpan.FromTicks(1), rig.Parts.HandsFreeCapTimerInterval);

        PumpUntil(() => !rig.Parts.IsHandsFreeCapTimerRunning);
        StaTestThread.DrainDispatcher();
        Assert.Equal(0, rig.Mouse.ActiveLeases);
        Assert.NotEqual(CompanionVoiceState.Listening, rig.VoiceStates[^1]);
    });

    [Fact]
    public void TheDictationShortcut_OpensTheNotepad_DroppingThePushToTalkPress_AndPressedAgainTypesTheNoteIn() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.WireNotepad("Hello there.");

        // ctrl+alt+space starts as a ctrl+alt press.
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        Assert.Equal(1, rig.Mouse.ActiveLeases);
        rig.Parts.HandleDictationShortcutTransition(PushToTalkShortcutTransition.Released);
        StaTestThread.DrainDispatcher();
        Assert.False(rig.Parts.DictationNotepadSession!.IsListening);

        rig.Parts.HandleDictationShortcutTransition(PushToTalkShortcutTransition.Pressed);
        PumpUntil(() => rig.Parts.DictationNotepadSession.IsListening);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
        Assert.True(rig.NotepadView.IsOpen);

        // While the notepad listens, the push-to-talk shortcut is part of its own shortcut, not a question.
        rig.Transition(PushToTalkShortcutTransition.Released, atSeconds: 0.5);
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 2);
        Assert.Equal(0, rig.Mouse.ActiveLeases);

        rig.Parts.HandleDictationShortcutTransition(PushToTalkShortcutTransition.Pressed);
        PumpUntil(() => rig.InsertedNotes.Count == 1);
        Assert.Equal("Hello there.", rig.InsertedNotes[0]);
        Assert.False(rig.Parts.DictationNotepadSession.IsListening);
    });

    [Fact]
    public void TheMeetingShortcut_DropsThePushToTalkPress_AndShowsOrStartsTheMeeting() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.Parts.ShowOrStartMeeting(); // Nothing wired yet: nothing happens.
        int toggles = 0;
        rig.Parts.ShowOrStartMeeting = () => { if (++toggles == 2) throw new InvalidOperationException("meeting bug"); };

        // ctrl+alt+m starts as a ctrl+alt press.
        rig.Transition(PushToTalkShortcutTransition.Pressed, atSeconds: 0);
        Assert.Equal(1, rig.Mouse.ActiveLeases);
        rig.Parts.HandleMeetingShortcutTransition(PushToTalkShortcutTransition.Released);
        StaTestThread.DrainDispatcher();
        Assert.Equal(0, toggles);

        rig.Parts.HandleMeetingShortcutTransition(PushToTalkShortcutTransition.Pressed);
        PumpUntil(() => toggles == 1);
        Assert.Equal(0, rig.Mouse.ActiveLeases);

        using ConsoleCapture console = new();
        rig.Parts.HandleMeetingShortcutTransition(PushToTalkShortcutTransition.Pressed);
        PumpUntil(() => console.Text.Contains("Meeting shortcut failed: System.InvalidOperationException: meeting bug"));
    });

    [Fact]
    public void TheMeetingShortcutSetting_NeedsAKey_AndIsNeverTheDictationShortcut() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        static ClickyConfiguration Shortcuts(string meeting, string dictation = "ctrl+alt+space") =>
            new() { Meeting = new MeetingSettings { Shortcut = meeting }, Dictation = new DictationSettings { Shortcut = dictation } };
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts("ctrl+alt+m")); // No hook yet: nothing to change.

        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        rig.Parts.PushToTalkKeyboardHook = keyboardHook;
        using ConsoleCapture console = new();
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts("ctrl+alt+m"));
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts(""));
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts("ctrl+alt+m", dictation: "nonsense"));
        Assert.Equal("", console.Text);
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts("ctrl+alt"));
        Assert.Contains("Meeting shortcut \"ctrl+alt\" needs a key besides the modifiers (like ctrl+alt+m); meeting shortcut off.", console.Text);
        rig.Parts.ApplyMeetingShortcutSetting(Shortcuts("Ctrl+Alt+Space"));
        Assert.Contains("Meeting shortcut \"Ctrl+Alt+Space\" is the dictation shortcut; meeting shortcut off.", console.Text);
    });

    [Fact]
    public void ATurnCanOpenTheNotepad_ButNotCloseIt() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.WireNotepad("Note.");

        rig.Parts.StartDictationIfNotListening();
        PumpUntil(() => rig.Parts.DictationNotepadSession!.IsListening);
        rig.Parts.StartDictationIfNotListening();
        StaTestThread.DrainDispatcher();

        Assert.True(rig.Parts.DictationNotepadSession!.IsListening);
        Assert.Empty(rig.InsertedNotes);
    });

    [Fact]
    public void ANotepadThatFailsToStart_IsLogged_NotThrownOnTheDispatcher() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WireNotepad("Note.");
        rig.Parts.HighlightGesture = new HighlightGesture(rig.Mouse, _ => { }, () => { }); // No push-to-talk dictation: starting fails.

        rig.Parts.HandleDictationShortcutTransition(PushToTalkShortcutTransition.Pressed);
        StaTestThread.DrainDispatcher();

        Assert.False(rig.Parts.DictationNotepadSession!.IsListening);
        Assert.False(rig.NotepadView.IsOpen);
    });

    [Fact]
    public void Shutdown_WithNothingBuilt_DoesNothing() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new(withStore: false);
        Assert.Null(Record.Exception(rig.Parts.Shutdown));
    });

    [Fact]
    public void Shutdown_StopsEverythingAndClosesTheWindows_AndConfigChangesNoLongerReachThem() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.WirePushToTalk();
        rig.WireNotepad("Note.");
        rig.WireHistory();
        RecordingTranscriber transcriber = new();
        RecordingSpeaker speaker = new();
        rig.Parts.SpeechToTextTranscriber = transcriber;
        rig.Parts.TextToSpeechSpeaker = speaker;
        rig.Parts.DictationSpeechToText = new DictationSpeechToText(transcriber);
        rig.Parts.PushToTalkKeyboardHook = new GlobalPushToTalkKeyboardHook(PushToTalkShortcut.Default);
        rig.Parts.GlobalMouseHook = new GlobalMouseHook();
        rig.Parts.GuidedWalkthrough = new GuidedWalkthrough(rig.Mouse, new ScreenSettleWaiter(), new GuidedWalkthroughHost
        {
            DrawTarget = _ => { }, RemoveTarget = () => { }, ClearDrawing = () => { }, HasDrawing = () => false,
            InterruptTurn = () => { }, StartFollowUp = _ => Task.CompletedTask, IsTalkKeyHeld = () => false
        });
        rig.Parts.AgentJobManager = new AgentJobManager(() => new AgentSettings(), () => new ClaudeCodeCliBackendSettings(),
            () => new CodexCliBackendSettings(), _ => { });
        rig.Parts.ApplyDictationSettings(Dictation(shortcut: "ctrl+alt+space", polish: true, polishModel: "qwen2.5-0.5b"));
        rig.Parts.PrepareDictationCorrector();
        Window companionPanel = new() { Width = 10, Height = 10, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        companionPanel.Show();
        bool isCompanionPanelClosed = false;
        companionPanel.Closed += (_, _) => isCompanionPanelClosed = true;
        rig.Parts.CompanionPanelWindow = companionPanel;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyShowClickySetting;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyStartWithWindowsSetting;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyPushToTalkShortcutSetting;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyDictationSettings;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyVoiceSettings;
        rig.Store.ConfigurationChanged += rig.Parts.ApplyHistorySettings;
        rig.Parts.MeetingController = new Clicky.Windows.Meeting.MeetingController(rig.Store, () => false, Dispatcher.CurrentDispatcher);

        rig.Parts.Shutdown();
        rig.Store.UpdateAndSave(configuration =>
        {
            configuration.StartWithWindows = true;
            configuration.Dictation.PolishModel = "qwen2.5-1.5b-gguf";
        });

        Assert.Empty(rig.RegistryWrites);
        Assert.Single(rig.CreatedCorrectors);
        Assert.Empty(transcriber.PreparedWith);
        Assert.True(rig.CreatedCorrectors[0].IsDisposed);
        Assert.True(transcriber.IsDisposed);
        Assert.True(speaker.IsDisposed);
        Assert.True(isCompanionPanelClosed);
        Assert.False(rig.Parts.HistoryPeekWindow!.IsVisible);
        Assert.False(rig.Parts.GlobalMouseHook.IsInstalled);
        Assert.False(rig.Parts.MeetingController.IsRunning); // No meeting was running: quitting has nothing to save.
    });

    [Fact]
    public void WoofLicence_IsAskedOnceAtATime_YesAcceptsIt_NoPutsKokoroBack() => StaTestThread.Run(() =>
    {
        using PartsRig rig = new();
        rig.Store.UpdateAndSave(configuration => configuration.Voice.VoiceEngine = TextToSpeechEngineKind.WoofJuno);
        rig.Parts.AskWoofLicenseSoon();
        rig.Parts.AskWoofLicenseSoon(); // Already asking: not asked twice.
        PumpUntil(() => rig.WoofLicenseAsks == 1 && rig.Store.CurrentConfiguration.Voice.VoiceEngine == TextToSpeechEngineKind.Kokoro);
        Assert.False(rig.Store.CurrentConfiguration.Voice.WoofLicenseAccepted);

        rig.WoofLicenseAnswer = true;
        rig.Store.UpdateAndSave(configuration => configuration.Voice.VoiceEngine = TextToSpeechEngineKind.WoofJuno);
        rig.Parts.AskWoofLicenseSoon();
        PumpUntil(() => rig.Store.CurrentConfiguration.Voice.WoofLicenseAccepted);
        Assert.Equal(TextToSpeechEngineKind.WoofJuno, rig.Store.CurrentConfiguration.Voice.VoiceEngine);
        Assert.Contains("license@conway.tech", ClickyAppParts.WoofLicenseQuestion);

        using PartsRig withoutStore = new(withStore: false);
        withoutStore.Parts.AskWoofLicenseSoon(); // Nothing to save to: nothing is asked.
        Assert.Equal(0, withoutStore.WoofLicenseAsks);
        Assert.False(new ClickyAppParts(System.Windows.Threading.Dispatcher.CurrentDispatcher)
        {
            ShowVoiceNote = _ => { }, IsStartWithWindowsRegistered = () => false, SetStartWithWindowsRegistered = _ => { },
            ConfirmClearConversationHistory = () => false, ShowErrorMessage = _ => { }, SaveDebugScreenshotsAsync = _ => Task.CompletedTask,
            CreateDictationCorrector = _ => null!, ShowResultCard = (_, _) => { }, GetGestureTime = () => TimeSpan.Zero
        }.ConfirmWoofLicense()); // Refuses unless the app asks the user.
    });

    /// <summary>Pumps the dispatcher until the condition holds (timers and async continuations run meanwhile), failing after 5 s.</summary>
    private static void PumpUntil(Func<bool> condition)
    {
        DispatcherFrame frame = new();
        DispatcherTimer poll = new(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background,
            (_, _) => { if (condition()) frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        DispatcherTimer giveUp = new(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        if (!condition()) Dispatcher.PushFrame(frame);
        poll.Stop();
        giveUp.Stop();
        Assert.True(condition());
    }

    private sealed class PartsRig : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "clicky-shell-parts-" + Guid.NewGuid().ToString("N"));
        private readonly List<IDisposable> disposables = [];
        public readonly ClickyConfigurationStore Store;
        public readonly ClickyAppParts Parts;
        public readonly List<string> VoiceNotes = [];
        public readonly List<CompanionVoiceState> VoiceStates = [CompanionVoiceState.Idle];
        public readonly List<bool> RegistryWrites = [];
        public readonly List<IReadOnlyList<DisplayMonitor>> SavedScreenshotMonitors = [];
        public readonly List<RecordingCorrector> CreatedCorrectors = [];
        public readonly List<(string Headline, string Body)> ResultCards = [];
        public readonly List<string> ErrorMessages = [];
        public readonly List<string> InsertedNotes = [];
        public readonly FakeMouseEventSource Mouse = new();
        public readonly NotepadView NotepadView = new();
        public bool IsRegistered;
        public Exception? RegistryReadFailure;
        public Exception? RegistryWriteFailure;
        public bool ConfirmAnswer = true;
        public int ConfirmCount;
        public bool WoofLicenseAnswer;
        public int WoofLicenseAsks;
        public Func<IReadOnlyList<DisplayMonitor>, Task> SaveScreenshots = _ => Task.CompletedTask;
        public TimeSpan GestureTime;

        public PartsRig(bool withStore = true, TimeSpan? dictationCorrectorIdleTime = null)
        {
            Directory.CreateDirectory(folder);
            Store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
            Parts = new ClickyAppParts(Dispatcher.CurrentDispatcher)
            {
                ShowVoiceNote = VoiceNotes.Add,
                IsStartWithWindowsRegistered = () => RegistryReadFailure is { } readFailure ? throw readFailure : IsRegistered,
                SetStartWithWindowsRegistered = isEnabled =>
                {
                    if (RegistryWriteFailure is { } writeFailure) throw writeFailure;
                    RegistryWrites.Add(isEnabled);
                    IsRegistered = isEnabled;
                },
                ConfirmClearConversationHistory = () => { ConfirmCount++; return ConfirmAnswer; },
                ConfirmWoofLicense = () => { WoofLicenseAsks++; return WoofLicenseAnswer; },
                ShowErrorMessage = ErrorMessages.Add,
                SaveDebugScreenshotsAsync = monitors => { SavedScreenshotMonitors.Add(monitors); return SaveScreenshots(monitors); },
                CreateDictationCorrector = polishModel =>
                {
                    RecordingCorrector corrector = new(polishModel);
                    CreatedCorrectors.Add(corrector);
                    return corrector;
                },
                ShowResultCard = (headline, body) => ResultCards.Add((headline, body)),
                GetGestureTime = () => GestureTime,
                DictationCorrectorIdleTime = dictationCorrectorIdleTime ?? TimeSpan.FromMinutes(2),
                ClickyConfigurationStore = withStore ? Store : null
            };
        }

        public DisplayMonitorCatalog CreateCatalog()
        {
            DisplayMonitorCatalog catalog = new(() =>
                [new DisplayMonitor("DISPLAY1", new PixelRect(0, 0, 64, 64), new PixelRect(0, 0, 64, 64), 96, 96, true)]);
            disposables.Add(catalog);
            return catalog;
        }

        public MicrophoneRecorder CreateMicrophoneRecorder()
        {
            MicrophoneRecorder microphoneRecorder = new(() =>
            {
                FakeWaveIn waveIn = new();
                lock (waveIns) waveIns.Add(waveIn);
                return waveIn;
            }, () => 1);
            disposables.Add(microphoneRecorder);
            return microphoneRecorder;
        }

        public void WireOverlay()
        {
            if (Parts.CursorOverlayManager is not null) return;
            Parts.DisplayMonitorCatalog = CreateCatalog();
            Parts.CursorOverlayManager = new CursorOverlayManager(Parts.DisplayMonitorCatalog, isCursorAlwaysVisible: false);
            disposables.Add(Parts.CursorOverlayManager);
            Parts.CursorOverlayManager.CompanionStatusChanged += (_, voiceState) =>
            {
                if (voiceState != VoiceStates[^1]) VoiceStates.Add(voiceState);
            };
        }

        /// <summary>The push-to-talk path as OnStartup builds it, with a silent fake microphone and speech model.</summary>
        public void WirePushToTalk()
        {
            WireOverlay();
            Parts.MicrophoneRecorder = CreateMicrophoneRecorder();
            Parts.InteractionStateMachine = new CompanionInteractionStateMachine(Parts.CursorOverlayManager!.SetVoiceState); // One owner, as in OnStartup.
            ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null, Complex = null },
                [new SilentBackend()]);
            Parts.TypedScreenQuestionRunner = new TypedScreenQuestionRunner(Parts.CursorOverlayManager!, Parts.DisplayMonitorCatalog!, router,
                new CompanionConversationHistory(), Parts.InteractionStateMachine)
            {
                ShouldReadBrowserPage = () => false,
                ShouldReadScreenText = () => false
            };
            Parts.PushToTalkDictation = new PushToTalkDictation(Parts.CursorOverlayManager!,
                new FakeSpeechToTextTranscriber(_ => Task.FromResult("")), VoiceNotes.Add, Dispatcher.CurrentDispatcher, Parts.MicrophoneRecorder,
                Parts.InteractionStateMachine);
            Parts.HighlightGesture = new HighlightGesture(Mouse, _ => { }, () => { });
        }

        public void WireNotepad(string finalTranscript)
        {
            FakeLiveTranscription liveTranscription = new(() => Task.FromResult(finalTranscript));
            Parts.DictationNotepadSession = new DictationNotepadSession(Parts.MicrophoneRecorder ?? CreateMicrophoneRecorder(),
                new FakeSpeechToTextTranscriber(_ => Task.FromResult("")) { BeginLive = () => liveTranscription },
                Parts.PrepareDictationCorrector, _ => NotepadView, () => new IntPtr(42),
                (_, text) => { InsertedNotes.Add(text); return Task.FromResult(TextInsertionResult.Inserted); }, () => "Press the shortcut to type it in.");
        }

        public void WireHistory()
        {
            SetThreadDpiAwarenessContext(new IntPtr(-4)); // The app is PerMonitorV2; match it, as the peek's own tests do.
            Parts.ConversationLog = new ConversationLog(Path.Combine(folder, "history"));
            Parts.HistoryPeekWindow = new HistoryPeekWindow(CreateCatalog(), Parts.ConversationLog, () => "ctrl+alt")
            {
                ReadCursor = () => null,
                IsPointerBlocked = () => false,
                Now = () => TimeSpan.Zero,
                AreAnimationsOn = () => false,
                CopyText = _ => true,
                ReturnFocus = _ => { }
            };
            Parts.HistoryPeekWindow.Show();
        }

        /// <summary>The hook thread reports a key moving at this time; the UI thread then handles it.</summary>
        private readonly List<FakeWaveIn> waveIns = [];

        /// <summary>The microphone sends sound until Listening shows (it opens on a worker thread; earlier buffers are pre-roll).</summary>
        public void HearSomething() => Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (waveIns) waveIns.LastOrDefault()?.Feed(VoiceTestAudio.Tone(0.05, 0.3f));
            StaTestThread.DrainDispatcher();
            return VoiceStates.LastOrDefault() == CompanionVoiceState.Listening;
        }, TimeSpan.FromSeconds(5)));

        public void Transition(PushToTalkShortcutTransition shortcutTransition, double atSeconds)
        {
            GestureTime = TimeSpan.FromSeconds(atSeconds);
            Parts.HandlePushToTalkShortcutTransition(shortcutTransition);
            StaTestThread.DrainDispatcher();
        }

        public void Dispose()
        {
            if (Parts.HistoryPeekWindow is { } peek && PresentationSource.FromVisual(peek) is not null) peek.Close();
            Parts.HighlightGesture?.End();
            foreach (IDisposable disposable in disposables) disposable.Dispose();
            Store.Dispose();
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { } // A history file still being written by a finished turn.
        }

        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    }

    private sealed class SilentBackend : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "silent";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null) => Task.FromResult("");
    }

    private sealed class FakeMouseEventSource : IMouseEventSource
    {
        public int ActiveLeases { get; private set; }
        public event Action<LowLevelMouseEvent>? MouseEventObserved { add { } remove { } }

        public IDisposable Acquire()
        {
            ActiveLeases++;
            return new Lease(this);
        }

        private sealed class Lease(FakeMouseEventSource mouseEventSource) : IDisposable
        {
            private bool isReleased;

            public void Dispose()
            {
                if (isReleased) return;
                isReleased = true;
                mouseEventSource.ActiveLeases--;
            }
        }
    }

    private sealed class NotepadView : IDictationNotepadView
    {
        public event Action? CancelRequested { add { } remove { } }
        public bool IsOpen { get; private set; }
        public void Open() => IsOpen = true;
        public void ShowText(string settledText, string pendingText) { }
        public void SetStatus(string status) { }
        public void FadeOutAndClose() => IsOpen = false;
    }

    private sealed class RecordingTranscriber : ISpeechToTextTranscriber
    {
        public List<VoiceSettings> PreparedWith { get; } = [];
        public bool IsDisposed { get; private set; }
        public event Action<string>? StatusChanged { add { } remove { } }
        public void Prepare(VoiceSettings voiceSettings) => PreparedWith.Add(voiceSettings);
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) => Task.FromResult("");
        public void Dispose() => IsDisposed = true;
    }

    private sealed class RecordingSpeaker : ITextToSpeechSpeaker
    {
        public List<VoiceSettings> PreparedWith { get; } = [];
        public List<string> Spoken { get; } = [];
        public bool IsDisposed { get; private set; }
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action? SoundStarted { add { } remove { } }
        public bool IsSpeaking => false;
        public void Prepare(VoiceSettings voiceSettings) => PreparedWith.Add(voiceSettings);

        public Task SpeakAsync(string text, CancellationToken cancellationToken)
        {
            Spoken.Add(text);
            return Task.CompletedTask;
        }

        public Task SpeakLinesAsync(System.Threading.Channels.ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void StopSpeaking() { }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class RecordingCorrector(string name) : IDictationCorrector
    {
        public event Action<string>? StatusChanged;
        public bool IsReady { get; set; } = true;
        public string Name => name;
        public int PrepareCount { get; private set; }
        public bool IsDisposed { get; private set; }
        public void Prepare() => PrepareCount++;
        public Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken) => Task.FromResult(phrase);
        public void RaiseStatus(string status) => StatusChanged?.Invoke(status);
        public void Dispose() => IsDisposed = true;
    }
}
