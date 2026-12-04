using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Input;
using Clicky.Windows.Settings;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>
/// The Talk extras (typing, the 20 s keys hint, model progress, the sign-in pre-flight), the Keys and Sign in chapters, the
/// watcher that probes and times their steps, and what their card buttons do. CLIs are a fake command runner; nothing signs in.
/// </summary>
public sealed class GuideSetupChaptersTests
{
    private static readonly ClickyConfiguration DefaultConfiguration = new();
    private static readonly DisplayMonitor Everywhere = new("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 40000), 96, 96, true);

    private static CliStatus Status(CliTool tool, bool installed, CliSignIn signIn = CliSignIn.Unknown) => new(tool, installed, installed ? "1.0" : null, signIn);

    private static CliSignInReport Report(CliStatus claudeCode, CliStatus codex, bool anthropicKey = false, bool openAiKey = false) =>
        new(claudeCode, codex, anthropicKey, openAiKey);

    // ---- Talk ----

    [Fact]
    public void HoldToTalk_OffersAShortcutChange_HintsWhenNoKeyCame_AndShowsTheSpeechModelsProgress()
    {
        GuideStep hold = TalkChapter.Steps(DefaultConfiguration)[0];
        Assert.Equal(new GuideAction("Change shortcut", TalkChapter.ChangeShortcutActionId), hold.Action);
        Assert.Equal("Keys not working? Press Change shortcut to pick others.", hold.StuckHint(new GuideSignal.NoTalkKeyYet()));
        Assert.Equal("Downloading live speech model: 42%", hold.StuckHint(new GuideSignal.ModelProgress("Downloading live speech model: 42%")));
    }

    [Fact]
    public void WatchItPoint_DivertsToSignIn_WhenThePreflightFindsNoCliThatCanAnswer()
    {
        GuideStep watch = TalkChapter.Steps(DefaultConfiguration)[1];
        CliStatus missingClaude = Status(CliTool.ClaudeCode, false);
        Assert.Equal(GuideChapterId.SignIn, watch.DivertTo(new GuideSignal.CliReportReady(Report(missingClaude, Status(CliTool.Codex, true, CliSignIn.SignedOut)))));
        // An older CLI that can't say whether it's signed in (Unknown) may still answer: no detour.
        Assert.Null(watch.DivertTo(new GuideSignal.CliReportReady(Report(missingClaude, Status(CliTool.Codex, true)))));
        Assert.Null(watch.DivertTo(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, false)))));
    }

    [Fact]
    public void PreferTyping_PointsAtTheTray_AndIsDoneWhenATypedTurnStarts()
    {
        GuideStep typing = TalkChapter.Steps(DefaultConfiguration)[3];
        Assert.Equal(("1.4", "Prefer typing?"), (typing.Id, typing.Title));
        Assert.Contains("Shift+Enter sends", typing.Body);
        Assert.Equal(GuideTarget.TrayIcon, typing.Target);
        Assert.Equal("Right-click me", typing.Bubble);
        Assert.True(typing.IsDone(new GuideSignal.TypedTurnStarted()));
        Assert.False(typing.IsDone(new GuideSignal.TranscriptReady("hi")));
    }

    // ---- Keys ----

    [Fact]
    public void AddAKey_OpensSettingsAtApiKeys_AndIsDoneOnceItIsOpen()
    {
        GuideStep add = KeysChapter.Steps(DefaultConfiguration)[0];
        Assert.Equal(GuideTarget.Element("Settings.Page.API keys"), add.Target);
        Assert.Equal(new GuideAction("Open Settings", GuideActionIds.OpenKeySettings), add.Action);
        Assert.Contains("ElevenLabs is best for talk-over", add.Body);
        Assert.True(add.IsDone(new GuideSignal.SettingsOpened(SettingsCatalog.ApiKeysPage)));
        Assert.False(add.IsDone(new GuideSignal.SettingsOpened(SettingsCatalog.GeneralPage)));
        Assert.False(add.IsDone(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void GetPasteTest_RingsElevenLabsOrThePickedService_AndDeepgramGetsItsShowOnceLine()
    {
        GuideStep elevenLabs = KeysChapter.Steps(DefaultConfiguration)[1]; // Meetings are local: ElevenLabs, best for talk-over.
        Assert.Equal(GuideTarget.Element("Setting.meeting.transcription.elevenLabs.apiKey"), elevenLabs.Target);
        Assert.Equal("Get your ElevenLabs key, paste it here, then press Save or Test. Tip: give the key a credit limit.", elevenLabs.Body);
        Assert.Equal(GuideActionIds.OpenKeySettings, elevenLabs.Action!.Id);

        ClickyConfiguration deepgram = new();
        deepgram.Meeting.Transcription.Provider = MeetingTranscriptionSettings.DeepgramProvider;
        GuideStep deepgramStep = KeysChapter.Steps(deepgram)[1];
        Assert.Equal(GuideTarget.Element("Setting.meeting.transcription.deepgram.apiKey"), deepgramStep.Target);
        Assert.Contains("Copy it now: Deepgram shows it once.", deepgramStep.Body);

        // Every paid service's key row is one of the config's key slots.
        IReadOnlyList<string> slotPaths = [.. DefaultConfiguration.ApiKeySlots().Select(slot => slot.SettingName)];
        foreach (string provider in MeetingTranscriptionSettings.Providers.Skip(1))
        {
            ClickyConfiguration picked = new();
            picked.Meeting.Transcription.Provider = provider;
            Assert.Equal(provider, KeysChapter.ChosenProvider(picked));
            Assert.Contains(KeysChapter.KeyPath(provider), slotPaths);
            Assert.Equal(GuideTarget.Element("Setting." + KeysChapter.KeyPath(provider)), KeysChapter.Steps(picked)[1].Target);
        }
    }

    [Fact]
    public void GetPasteTest_IsDoneWhenAnyKeyWorksOrIsSaved_AndAFailedTestSaysWhy()
    {
        ClickyConfiguration configuration = new();
        GuideStep step = KeysChapter.Steps(configuration)[1];
        Assert.True(step.IsDone(new GuideSignal.KeyChecked("meeting.transcription.deepgram.apiKey", true, "The key works (api.deepgram.com).")));
        Assert.False(step.IsDone(new GuideSignal.KeyChecked("apiEndpoint.apiKey", false, "api.example.com turned the key down (HTTP 401). Check you copied the whole key.")));
        Assert.Equal("api.example.com turned the key down (HTTP 401). Check you copied the whole key.",
            step.StuckHint(new GuideSignal.KeyChecked("apiEndpoint.apiKey", false, "api.example.com turned the key down (HTTP 401). Check you copied the whole key.")));
        Assert.Null(step.StuckHint(new GuideSignal.KeyChecked("apiEndpoint.apiKey", true, "The key works.")));

        // A key row's save: done once the slot holds a key (Remove empties it, which is not done). The value is never looked at.
        Assert.False(step.IsDone(new GuideSignal.ConfigChanged("dictation.api.apiKey")));
        configuration.Dictation.Api.ApiKey = "encrypted:abc";
        Assert.True(step.IsDone(new GuideSignal.ConfigChanged("dictation.api.apiKey")));
        Assert.False(step.IsDone(new GuideSignal.ConfigChanged("dictation.api.baseUrl")));
        Assert.False(step.IsDone(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void UseItForMeetings_RingsTheTranscriptionService_AndIsDoneWhenItChanges()
    {
        GuideStep meetings = KeysChapter.Steps(DefaultConfiguration)[2];
        Assert.Equal(GuideTarget.Element("Setting.meeting.transcription.provider"), meetings.Target);
        Assert.Equal(new GuideAction("Open Settings", KeysChapter.OpenMeetingSettingsActionId), meetings.Action);
        Assert.True(meetings.IsDone(new GuideSignal.ConfigChanged("meeting.transcription.provider")));
        Assert.False(meetings.IsDone(new GuideSignal.ConfigChanged("meeting.transcription.language")));
        Assert.False(meetings.IsDone(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void EveryKeyRow_AndTheKeysChaptersTargets_AreFoundInTheRealSettingsWindow() => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
        SettingsWindow window = new(store, null, SettingsCatalog.Create([])) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000 };
        try
        {
            window.Show();
            GuideTargetResolver resolver = new(() => [window], () => [Everywhere]);
            window.ShowPage(SettingsCatalog.ApiKeysPage);
            window.UpdateLayout();
            Assert.NotNull(resolver.Resolve(KeysChapter.Steps(store.CurrentConfiguration)[0].Target));
            foreach (ApiKeySlot slot in store.CurrentConfiguration.ApiKeySlots())
                Assert.True(resolver.Resolve(GuideTarget.Element("Setting." + slot.SettingName)) is not null, $"{slot.SettingName}'s row isn't on the API keys page.");
            window.ShowPage(SettingsCatalog.MeetingsPage);
            window.UpdateLayout();
            Assert.NotNull(resolver.Resolve(KeysChapter.Steps(store.CurrentConfiguration)[2].Target));
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    });

    // ---- Sign in ----

    [Fact]
    public void WhoAnswersYou_ShowsBothClisAndAnyEnvironmentKey_AndIsDoneOnlyWhenOneIsSignedInWithNoKeySet()
    {
        GuideStep who = SignInChapter.Steps(DefaultConfiguration)[0];
        CliStatus claudeIn = Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn);
        CliStatus codexIn = Status(CliTool.Codex, true, CliSignIn.SignedIn);
        CliStatus claudeOut = Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut);
        CliStatus codexMissing = Status(CliTool.Codex, false);
        Assert.True(who.IsDone(new GuideSignal.CliReportReady(Report(claudeIn, codexMissing))));
        Assert.True(who.IsDone(new GuideSignal.CliReportReady(Report(claudeOut, codexIn))));
        Assert.False(who.IsDone(new GuideSignal.CliReportReady(Report(claudeOut, codexMissing))));
        Assert.False(who.IsDone(new GuideSignal.CliReportReady(Report(claudeIn, codexMissing, anthropicKey: true))));
        Assert.False(who.IsDone(new GuideSignal.CliReportReady(Report(claudeIn, codexMissing, openAiKey: true))));
        Assert.False(who.IsDone(new GuideSignal.ReplyReady()));

        Assert.Equal("Claude Code: not signed in\nCodex: not installed", who.StuckHint(new GuideSignal.CliReportReady(Report(claudeOut, codexMissing))));
        Assert.Equal("Claude Code: signed in\nCodex: installed\nANTHROPIC_API_KEY in your environment will be billed instead of your plan.",
            who.StuckHint(new GuideSignal.CliReportReady(Report(claudeIn, Status(CliTool.Codex, true), anthropicKey: true))));
        Assert.Equal("Claude Code: signed in\nCodex: signed in\nANTHROPIC_API_KEY and OPENAI_API_KEY in your environment will be billed instead of your plan.",
            who.StuckHint(new GuideSignal.CliReportReady(Report(claudeIn, codexIn, anthropicKey: true, openAiKey: true))));
        Assert.EndsWith("\nOPENAI_API_KEY in your environment will be billed instead of your plan.",
            who.StuckHint(new GuideSignal.CliReportReady(Report(claudeIn, codexIn, openAiKey: true))));
        Assert.Null(who.StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void InstallAndSignIn_FollowClaudeCode_WithACopyButtonAndHints()
    {
        IReadOnlyList<GuideStep> steps = SignInChapter.Steps(DefaultConfiguration);
        GuideStep install = steps[1];
        Assert.Equal("Install Claude Code", install.Title);
        Assert.EndsWith("The command: irm https://claude.ai/install.ps1 | iex", install.Body);
        Assert.Equal(new GuideAction("Copy", GuideActionIds.CopyInstallCommand), install.Action);
        Assert.True(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true))));
        Assert.True(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true))));
        Assert.False(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, false))));
        Assert.False(install.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("Copied. Paste it into PowerShell and press Enter.", install.StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopiedButtonName)));
        Assert.Equal("Couldn't copy. Try again in a moment.", install.StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopyFailedButtonName)));
        Assert.Null(install.StuckHint(new GuideSignal.ButtonClicked("Other")));

        GuideStep signIn = steps[2];
        Assert.Equal("Sign in to Claude Code", signIn.Title); // Not just "Sign in": the chapter and the button already say that.
        Assert.Equal(new GuideAction("Sign in", GuideActionIds.SignInClaude), signIn.Action);
        Assert.Contains("press c in the terminal", signIn.Body);
        Assert.True(signIn.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn))));
        Assert.False(signIn.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut))));
        Assert.False(signIn.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("Still waiting? Close the terminal and press Sign in again.",
            signIn.StuckHint(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut))));
        Assert.Null(signIn.StuckHint(new GuideSignal.ReplyReady()));

        GuideStep choose = steps[3];
        Assert.Equal(GuideTarget.Element("Panel.Picker.Answer"), choose.Target);
        Assert.True(choose.IsDone(new GuideSignal.ConfigChanged("jobRouting.answer")));
        Assert.False(choose.IsDone(new GuideSignal.ConfigChanged("jobRouting.fallback")));
        Assert.False(choose.IsDone(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void InstallAndSignIn_FollowCodex_WhenCodexAnswers()
    {
        ClickyConfiguration codex = new() { JobRouting = { Answer = ChatBackendKind.CodexCli } };
        IReadOnlyList<GuideStep> steps = SignInChapter.Steps(codex);
        Assert.Equal("Install Codex", steps[1].Title);
        Assert.Equal(new GuideAction("Open Codex docs", GuideActionIds.OpenCodexDocs), steps[1].Action);
        Assert.True(steps[1].IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true))));
        Assert.Null(steps[1].StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopiedButtonName)));
        Assert.Equal(GuideActionIds.SignInCodex, steps[2].Action!.Id);
        Assert.Equal("Sign in to Codex", steps[2].Title);
        Assert.Contains("ChatGPT", steps[2].Body);
    }

    [Fact]
    public void ThePanelsAnswerPicker_HasTheIdTheGuideRings() => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-panel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
        CompanionPanelWindow panel = new(store);
        try
        {
            Assert.Contains(LogicalDescendants(panel), element => AutomationProperties.GetAutomationId(element) == SignInChapter.AnswerPickerAutomationId);
        }
        finally
        {
            panel.Close();
            Directory.Delete(folder, recursive: true);
        }
    });

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (DependencyObject descendant in LogicalDescendants(child)) yield return descendant;
        }
    }

    // ---- The watcher ----

    /// <summary>Two CLIs whose install and sign-in the test flips; a gate holds every command until the test lets it answer.</summary>
    private sealed class FakeClis
    {
        public bool ClaudeInstalled, CodexInstalled, ClaudeSignedIn, CodexSignedIn, ThrowWhenCancelled;
        public TaskCompletionSource? Gate;
        public int Calls;

        public async Task<(string Output, int ExitCode)> RunAsync(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            if (Gate is { } gate) await gate.Task;
            if (ThrowWhenCancelled) cancellationToken.ThrowIfCancellationRequested();
            bool isClaude = executablePath.Contains("claude");
            if (!(isClaude ? ClaudeInstalled : CodexInstalled)) throw new Win32Exception(2);
            if (arguments[0] == "--version") return ("1.2.3", 0);
            return isClaude
                ? (ClaudeSignedIn ? "Login method: Claude Max account" : "Not logged in. Run claude auth login to authenticate.", 0)
                : (CodexSignedIn ? "Logged in using ChatGPT" : "Not logged in", 1);
        }
    }

    /// <summary>Every reading is 16 minutes after the last, so each poll gives up after its first probe.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks += TimeSpan.FromMinutes(16).Ticks;
    }

    private sealed class WatcherRig
    {
        public readonly ClickyConfiguration Configuration = new();
        public readonly FakeClis Clis = new();
        public readonly GuideSignalHub Signals = new();
        public readonly GuideRunner Runner;
        public readonly GuideStepWatcher Watcher;
        public readonly List<GuideSignal> Published = [];
        public readonly List<TimeSpan> Delays = [];
        public Func<CancellationToken, Task> TalkKeyDelay = cancellationToken => Task.Delay(Timeout.Infinite, cancellationToken);

        public WatcherRig(Func<TimeSpan, CancellationToken, Task>? pollDelay = null, TimeProvider? clock = null, bool anthropicKeySet = false)
        {
            CliSignInProbe probe = new(() => Configuration, Clis.RunAsync, name => name == "ANTHROPIC_API_KEY" && anthropicKeySet ? "set" : null)
            {
                Delay = pollDelay ?? ((_, cancellationToken) => Task.Delay(1, cancellationToken)),
                TimeProvider = clock ?? TimeProvider.System
            };
            Runner = new GuideRunner(chapter => GuideChapters.Steps(chapter, Configuration), _ => true, () => null, () => DateTimeOffset.Now);
            Signals.Published += Published.Add;
            Signals.Published += Runner.Handle;
            Watcher = new GuideStepWatcher(Runner, Signals, probe, () => Configuration)
            {
                Delay = (delay, cancellationToken) =>
                {
                    Delays.Add(delay);
                    return TalkKeyDelay(cancellationToken);
                }
            };
        }

        public string? StepId => Runner.CurrentStep?.Id;

        /// <summary>Runs the dispatcher until the step's waiting (and any step it leads to) has finished.</summary>
        public void Settle()
        {
            while (true)
            {
                Task watching = Watcher.Watching;
                StaTestThread.WaitFor(watching);
                StaTestThread.DrainDispatcher();
                if (watching == Watcher.Watching) return;
            }
        }

        public void PumpUntil(Func<bool> condition)
        {
            DispatcherFrame frame = new();
            DispatcherTimer poll = new(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background, (_, _) => { if (condition()) frame.Continue = false; }, Dispatcher.CurrentDispatcher);
            DispatcherTimer giveUp = new(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
            if (!condition()) Dispatcher.PushFrame(frame);
            poll.Stop();
            giveUp.Stop();
            Assert.True(condition());
        }
    }

    [Fact]
    public void HoldToTalk_HintsAfter20Seconds_UnlessTheKeysGoDownOrTheStepChanges() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Configuration.JobRouting.Answer = ChatBackendKind.ApiEndpoint; // No pre-flight on 1.2 here.
        rig.TalkKeyDelay = _ => Task.CompletedTask;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Settle();
        Assert.Equal("Keys not working? Press Change shortcut to pick others.", rig.Runner.CurrentHint);
        Assert.Equal([GuideStepWatcher.NoTalkKeyDelay], rig.Delays);

        // The keys going down means they work: the wait stops.
        rig.TalkKeyDelay = cancellationToken => Task.Delay(Timeout.Infinite, cancellationToken);
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Task waiting = rig.Watcher.Watching;
        rig.Signals.Publish(new GuideSignal.ShortcutHeld(false));
        Assert.Same(waiting, rig.Watcher.Watching);
        rig.Signals.Publish(new GuideSignal.ShortcutHeld(true));
        StaTestThread.WaitFor(waiting);
        Assert.Null(rig.Runner.CurrentHint);

        // A delay that ends after the step changed says nothing.
        rig.Published.Clear();
        TaskCompletionSource late = new();
        rig.TalkKeyDelay = _ => late.Task;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Task lateWaiting = rig.Watcher.Watching;
        rig.Runner.Next();
        rig.Signals.Publish(new GuideSignal.ShortcutHeld(true)); // On 1.2 the keys change nothing.
        late.SetResult();
        StaTestThread.WaitFor(lateWaiting);
        Assert.Equal(("1.2", null), (rig.StepId, rig.Runner.CurrentHint));
        Assert.DoesNotContain(rig.Published, signal => signal is GuideSignal.NoTalkKeyYet);
        Assert.Equal(0, rig.Clis.Calls);
    });

    [Fact]
    public void ThePreflight_DivertsWatchItPointToSignIn_OncePerStart_AndOnlyWhenACliAnswers() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal((GuideChapterId.SignIn, "5.1"), (rig.Runner.CurrentChapter, rig.StepId));
        Assert.Equal("Claude Code: not installed\nCodex: not installed", rig.Runner.CurrentHint);

        // Back from the detour: no second probe, no second detour.
        int calls = rig.Clis.Calls;
        rig.Runner.SkipChapter();
        rig.Settle();
        Assert.Equal((GuideChapterId.Talk, "1.2", calls), (rig.Runner.CurrentChapter, rig.StepId, rig.Clis.Calls));

        // A fresh start checks again; Codex signed in can answer, so it stays.
        rig.Clis.CodexInstalled = rig.Clis.CodexSignedIn = true;
        rig.Configuration.JobRouting.Answer = ChatBackendKind.CodexCli;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.True(rig.Clis.Calls > calls);
        Assert.Equal((GuideChapterId.Talk, "1.2"), (rig.Runner.CurrentChapter, rig.StepId));

        // Answering with the API needs no CLI: no probe.
        calls = rig.Clis.Calls;
        rig.Configuration.JobRouting.Answer = ChatBackendKind.ApiEndpoint;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal(calls, rig.Clis.Calls);
        rig.Runner.Close();
    });

    [Fact]
    public void SignedInAlready_WhoAnswersYouAndTheInstallAndSignInSteps_FinishAtOnce() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Clis.ClaudeInstalled = rig.Clis.ClaudeSignedIn = true;
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        rig.Settle();
        Assert.Equal("5.4", rig.StepId);
        Assert.Equal(2, rig.Published.OfType<GuideSignal.CliStatusChanged>().Count()); // Install and sign-in, from what 5.1 found.
        rig.Runner.Close();
    });

    [Fact]
    public void InstallAndSignIn_PollUntilTheCliIsInstalledAndThenSignedIn_AndClosingStopsThePoll() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new(anthropicKeySet: true);
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        rig.Settle();
        Assert.Equal("5.1", rig.StepId);
        Assert.EndsWith("ANTHROPIC_API_KEY in your environment will be billed instead of your plan.", rig.Runner.CurrentHint);

        rig.Runner.Next();
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.2", rig.StepId);
        rig.Clis.ClaudeInstalled = true;
        rig.PumpUntil(() => rig.StepId == "5.3");
        rig.Clis.ClaudeSignedIn = true;
        rig.PumpUntil(() => rig.StepId == "5.4");

        // Back to 5.3 only shows it: the known sign-in doesn't push the user straight on again.
        rig.Runner.Back();
        StaTestThread.DrainDispatcher();
        Assert.True(rig.Watcher.Watching.IsCompleted);
        Assert.Equal("5.3", rig.StepId);

        // Waiting on 5.3 for a sign-in, then the guide closes: the poll stops.
        rig.Clis.ClaudeSignedIn = false;
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        rig.Settle();
        rig.Runner.Next();
        StaTestThread.DrainDispatcher();
        rig.PumpUntil(() => rig.StepId == "5.3"); // 5.2 finishes at once: Claude Code is known to be installed.
        StaTestThread.DrainDispatcher();
        Task polling = rig.Watcher.Watching;
        Assert.False(polling.IsCompleted);
        rig.Runner.Close();
        StaTestThread.WaitFor(polling);
    });

    [Fact]
    public void APollThatGivesUp_ShowsTheStillWaitingHint() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new(clock: new JumpingClock());
        rig.Clis.ClaudeInstalled = rig.Clis.CodexInstalled = true; // Both installed, neither signed in.
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        rig.Settle();
        rig.Runner.Next(); // 5.2 finishes at once: both are known to be installed.
        rig.Settle();
        Assert.Equal("5.3", rig.StepId);
        Assert.Equal("Still waiting? Close the terminal and press Sign in again.", rig.Runner.CurrentHint);
        Assert.Equal(3, rig.Published.OfType<GuideSignal.CliStatusChanged>().Count()); // The known install, then each CLI's give-up.
    });

    [Fact]
    public void AResultThatComesBackAfterItsStepHasGone_IsDropped() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Clis.Gate = new TaskCompletionSource();
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        StaTestThread.DrainDispatcher();
        Task report = rig.Watcher.Watching;
        rig.Runner.Next();
        StaTestThread.DrainDispatcher();
        Task install = rig.Watcher.Watching;
        rig.Runner.Close();
        rig.Clis.ClaudeInstalled = true;
        rig.Clis.Gate.SetResult();
        StaTestThread.WaitFor(report);
        StaTestThread.WaitFor(install);
        Assert.DoesNotContain(rig.Published, signal => signal is GuideSignal.CliReportReady or GuideSignal.CliStatusChanged);

        // A probe that throws when cancelled ends quietly too.
        rig.Clis.Gate = new TaskCompletionSource();
        rig.Clis.ThrowWhenCancelled = true;
        rig.Runner.Start(GuideChapterId.SignIn, GuideTrigger.Tray);
        StaTestThread.DrainDispatcher();
        Task cancelledReport = rig.Watcher.Watching;
        rig.Runner.Close();
        rig.Clis.Gate.SetResult();
        StaTestThread.WaitFor(cancelledReport);
        Assert.DoesNotContain(rig.Published, signal => signal is GuideSignal.CliReportReady);
    });

    // ---- The card buttons ----

    [Fact]
    public void MarkTargetAgain_RingsATargetThatHasJustAppeared_FlyingOnlyIfItWasntFound() => StaTestThread.Run(() =>
    {
        List<string> overlayCalls = [];
        List<Window> windows = [];
        bool animationsOn = false;
        GuideRunner runner = new(chapter => chapter == GuideChapterId.Welcome
            ? [new GuideStep("w1", "A row", "Here.") { Target = GuideTarget.Element("Guide.Test.Row") }] : [], _ => true, () => null, () => DateTimeOffset.Now);
        GuideOverlay overlay = new(() => overlayCalls.Add("show"), (_, _, bubble) => overlayCalls.Add("point " + bubble), mark => overlayCalls.Add("draw"),
            kind => overlayCalls.Add("remove"), () => overlayCalls.Add("clear"), () => overlayCalls.Add("hide later"));
        GuidePresenter presenter = new(runner, new GuideTargetResolver(() => windows, () => [Everywhere]), overlay,
            () => new GuideCardWindow(new GuideCardLook(AreAnimationsOn: false, IsHighContrast: false, IsTransparencyOn: false)),
            () => animationsOn, Dispatcher.CurrentDispatcher);
        presenter.MarkTargetAgain(); // Closed: nothing.
        Assert.Empty(overlayCalls);

        runner.Start(GuideChapterId.Welcome, GuideTrigger.Tray);
        presenter.MarkTargetAgain(); // Still not there.
        Assert.Equal(["remove", "remove"], overlayCalls);

        Button row = new() { Content = "Row" };
        AutomationProperties.SetAutomationId(row, "Guide.Test.Row");
        Window window = new() { Left = -29000, Top = -29500, Width = 200, Height = 100, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Content = row };
        window.Show();
        windows.Add(window);
        animationsOn = true;
        overlayCalls.Clear();
        presenter.MarkTargetAgain();
        Assert.Equal(["remove", "show", "point A row", "draw", "hide later"], overlayCalls);
        overlayCalls.Clear();
        presenter.MarkTargetAgain(); // Found before: ringed again, no second flight.
        Assert.Equal(["remove", "show", "draw", "hide later"], overlayCalls);
        runner.Close();
        window.Close();
    });
}

/// <summary>The card buttons' handlers; the Codex docs go through the tray's process seam, shared with the Settings tests.</summary>
[Collection("Tray process launches")]
public sealed class GuideSetupActionsTests
{
    [Fact]
    public void EachButton_DoesItsJob_AndSettingsPagesAreRingedOnceLaidOut() => StaTestThread.Run(() =>
    {
        Dictionary<string, Action> actions = [];
        GuideSignalHub signals = new();
        List<GuideSignal> published = [];
        signals.Published += published.Add;
        List<string> openedPages = [];
        List<string> copied = [];
        List<CliTool> signIns = [];
        int marks = 0;
        bool clipboardBusy = false;
        GuideSetupActions.Register((id, run) => actions[id] = run, signals, Dispatcher.CurrentDispatcher, openedPages.Add, () => marks++,
            text =>
            {
                if (clipboardBusy) throw new COMException("CLIPBRD_E_CANT_OPEN");
                copied.Add(text);
            },
            tool =>
            {
                signIns.Add(tool);
                return true;
            });

        actions[TalkChapter.ChangeShortcutActionId]();
        actions[GuideActionIds.OpenKeySettings]();
        actions[KeysChapter.OpenMeetingSettingsActionId]();
        Assert.Equal([SettingsCatalog.GeneralPage, SettingsCatalog.ApiKeysPage, SettingsCatalog.MeetingsPage], openedPages);
        Assert.Empty(published); // Not before the page is laid out.
        StaTestThread.DrainDispatcher();
        Assert.Equal([new GuideSignal.SettingsOpened(SettingsCatalog.GeneralPage), new GuideSignal.SettingsOpened(SettingsCatalog.ApiKeysPage),
            new GuideSignal.SettingsOpened(SettingsCatalog.MeetingsPage)], published);
        Assert.Equal(3, marks);

        published.Clear();
        actions[GuideActionIds.CopyInstallCommand]();
        clipboardBusy = true;
        actions[GuideActionIds.CopyInstallCommand]();
        Assert.Equal(["irm https://claude.ai/install.ps1 | iex"], copied);
        Assert.Equal([new GuideSignal.ButtonClicked(SignInChapter.CopiedButtonName), new GuideSignal.ButtonClicked(SignInChapter.CopyFailedButtonName)], published);

        actions[GuideActionIds.SignInClaude]();
        actions[GuideActionIds.SignInCodex]();
        Assert.Equal([CliTool.ClaudeCode, CliTool.Codex], signIns);

        Func<ProcessStartInfo, Process?> originalStartProcess = BackendRoutingPickerRows.StartProcess;
        List<ProcessStartInfo> starts = [];
        try
        {
            BackendRoutingPickerRows.StartProcess = startInfo =>
            {
                starts.Add(startInfo);
                return starts.Count == 1 ? null : new Process();
            };
            actions[GuideActionIds.OpenCodexDocs]();
            actions[GuideActionIds.OpenCodexDocs]();
        }
        finally
        {
            BackendRoutingPickerRows.StartProcess = originalStartProcess;
        }
        Assert.All(starts, start => Assert.Equal((SignInChapter.CodexDocsUrl, true), (start.FileName, start.UseShellExecute)));
        Assert.Equal(2, starts.Count);
        Assert.Equal(7, actions.Count);
    });
}
