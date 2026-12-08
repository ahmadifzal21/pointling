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
/// The Talk extras (typing, the 20 s keys hint, model progress, the main-AI pre-flight), the Keys and Choose your AI chapters, the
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
    public void WatchItPoint_DivertsToChooseYourAi_WhenThePreflightFindsTheMainAiCantAnswer()
    {
        GuideStep watch = TalkChapter.Steps(DefaultConfiguration)[1]; // Claude Code answers.
        CliStatus codexIn = Status(CliTool.Codex, true, CliSignIn.SignedIn);
        Assert.Equal(GuideChapterId.SetUp, watch.DivertTo(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, false), codexIn))));
        Assert.Equal(GuideChapterId.SetUp, watch.DivertTo(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), codexIn))));
        // An older CLI that can't say whether it's signed in (Unknown) may still answer: no detour.
        Assert.Null(watch.DivertTo(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, true), Status(CliTool.Codex, false)))));

        ClickyConfiguration api = new() { JobRouting = { Answer = ChatBackendKind.ApiEndpoint } };
        CliSignInReport noClis = Report(Status(CliTool.ClaudeCode, false), Status(CliTool.Codex, false));
        Assert.Equal(GuideChapterId.SetUp, TalkChapter.Steps(api)[1].DivertTo(new GuideSignal.CliReportReady(noClis))); // No model yet.
        api.ApiEndpoint.Model = "a-vision-model";
        Assert.Null(TalkChapter.Steps(api)[1].DivertTo(new GuideSignal.CliReportReady(noClis)));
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
        GuideStep add = GuideChapters.Steps(GuideChapterId.Keys, DefaultConfiguration)[0]; // Keys isn't walked any more; its steps still load.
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
            // Choose your AI's key step rings the answering API's row on the Answering page, scrolled into view.
            window.ShowPage(SettingsCatalog.AnsweringPage);
            window.UpdateLayout();
            GuideTarget apiKeyRow = SignInChapter.Steps(store.CurrentConfiguration).Single(step => step.Id == "5.7").Target;
            resolver.BringIntoView(apiKeyRow);
            Assert.NotNull(resolver.Resolve(apiKeyRow));
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    });

    // ---- Choose your AI ----

    private static GuideContext Context(ClickyConfiguration configuration, CliSignInReport? report, string? backupChoice = null) => new(configuration, report)
    {
        Choices = backupChoice is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [SignInChapter.BackupStepId] = backupChoice }
    };

    private static string[] Shown(ClickyConfiguration configuration, GuideContext context) =>
        [.. SignInChapter.Steps(configuration).Where(step => step.ShowWhen(context)).Select(step => step.Id)];

    private static GuideStep StepById(ClickyConfiguration configuration, string id) => SignInChapter.Steps(configuration).Single(step => step.Id == id);

    private static ClickyConfiguration Answering(ChatBackendKind main, ChatBackendKind? backup = ChatBackendKind.CodexCli, bool apiSetUp = false) => new()
    {
        JobRouting = { Answer = main, Fallback = backup },
        ApiEndpoint = { Model = apiSetUp ? "a-vision-model" : "" }
    };

    [Fact]
    public void PickYourMainAi_SaysWhatYouNeed_AndEachChoiceShowsWhatTheProbeFound()
    {
        GuideStep main = SignInChapter.Steps(DefaultConfiguration)[0];
        Assert.Equal(("5.1", "Pick your main AI"), (main.Id, main.Title));
        Assert.Contains("a Claude or ChatGPT plan, or an API key. None yet? Get one first", main.Body);
        Assert.Equal(["Claude Code", "Codex", "API key"], main.Choices.Select(choice => choice.Label));
        Assert.Equal("Set up", GuideChapters.Name(GuideChapterId.SetUp));

        string?[] Details(GuideContext context) => [.. main.Choices.Select(choice => main.ChoiceState(choice.Id, context).Detail)];
        Assert.Equal(["Claude plan · Checking…", "ChatGPT plan · Checking…", null], Details(Context(DefaultConfiguration, null)));
        Assert.Equal(["Claude plan · Not installed", "ChatGPT plan · Signed in", "Set up"], Details(Context(Answering(ChatBackendKind.ClaudeCodeCli, apiSetUp: true),
            Report(Status(CliTool.ClaudeCode, false), Status(CliTool.Codex, true, CliSignIn.SignedIn)))));
        Assert.Equal(["Claude plan · Not signed in", "ChatGPT plan · Installed", null], Details(Context(DefaultConfiguration,
            Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), Status(CliTool.Codex, true)))));
        Assert.All(main.Choices, choice => Assert.True(main.ChoiceState(choice.Id, Context(DefaultConfiguration, null)).IsEnabled));

        Assert.True(main.IsDone(new GuideSignal.ChoiceMade("5.1", "codex")));
        Assert.False(main.IsDone(new GuideSignal.ChoiceMade("5.8", "codex")));
        Assert.False(main.IsDone(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, false)))));
    }

    [Fact]
    public void PickYourMainAi_WarnsOfAnEnvironmentKey_ForTheMainCliOnly()
    {
        CliSignInReport bothKeys = Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, true, CliSignIn.SignedIn), anthropicKey: true, openAiKey: true);
        CliSignInReport noKeys = Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, true, CliSignIn.SignedIn));
        string? Hint(ChatBackendKind main, CliSignInReport report) => SignInChapter.Steps(Answering(main))[0].StuckHint(new GuideSignal.CliReportReady(report));
        Assert.Equal("ANTHROPIC_API_KEY in your environment will be billed instead of your Claude plan.", Hint(ChatBackendKind.ClaudeCodeCli, bothKeys));
        Assert.Equal("OPENAI_API_KEY in your environment will be billed instead of your ChatGPT plan.", Hint(ChatBackendKind.CodexCli, bothKeys));
        Assert.Null(Hint(ChatBackendKind.ApiEndpoint, bothKeys));
        Assert.Null(Hint(ChatBackendKind.ClaudeCodeCli, noKeys));
        Assert.Null(Hint(ChatBackendKind.CodexCli, noKeys));
        Assert.Null(SignInChapter.Steps(DefaultConfiguration)[0].StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void PickingTheMainAndTheBackup_WritesRouting_AndKeepsComplexOnlyWhenItIsOneOfThem()
    {
        ClickyConfiguration configuration = new() { JobRouting = { Fallback = ChatBackendKind.CodexCli, Complex = ChatBackendKind.CodexCli } }; // Claude answers, Codex is the fallback and takes complex questions.
        GuideStep main = SignInChapter.Steps(configuration)[0];
        GuideStep backup = StepById(configuration, SignInChapter.BackupStepId);

        main.Choose("claude", configuration);
        Assert.Equal((ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli, ChatBackendKind.CodexCli),
            (configuration.JobRouting.Answer, configuration.JobRouting.Fallback, configuration.JobRouting.Complex)); // Codex is still the backup.
        backup.Choose("none", configuration);
        Assert.Equal(((ChatBackendKind?)null, (ChatBackendKind?)null), (configuration.JobRouting.Fallback, configuration.JobRouting.Complex)); // Claude-only.

        configuration.JobRouting.Complex = ChatBackendKind.CodexCli;
        main.Choose("codex", configuration);
        Assert.Equal((ChatBackendKind.CodexCli, ChatBackendKind.CodexCli), (configuration.JobRouting.Answer, configuration.JobRouting.Complex)); // The main itself.
        backup.Choose("api", configuration);
        Assert.Equal(ChatBackendKind.ApiEndpoint, configuration.JobRouting.Fallback);
        main.Choose("api", configuration);
        Assert.Equal((ChatBackendKind.ApiEndpoint, (ChatBackendKind?)null), (configuration.JobRouting.Answer, configuration.JobRouting.Complex));
        backup.Choose("claude", configuration);
        Assert.Equal(ChatBackendKind.ClaudeCodeCli, configuration.JobRouting.Fallback);

        ClickyConfiguration codexOnDefaults = new() { JobRouting = { Fallback = ChatBackendKind.CodexCli, Complex = ChatBackendKind.CodexCli } }; // Codex is the default backup: picking it as the main leaves no backup.
        SignInChapter.Steps(codexOnDefaults)[0].Choose("codex", codexOnDefaults);
        Assert.Equal((ChatBackendKind.CodexCli, (ChatBackendKind?)null, ChatBackendKind.CodexCli),
            (codexOnDefaults.JobRouting.Answer, codexOnDefaults.JobRouting.Fallback, codexOnDefaults.JobRouting.Complex));
    }

    [Fact]
    public void SetupSteps_ShowOnlyWhatTheMainAiIsMissing()
    {
        CliStatus claudeMissing = Status(CliTool.ClaudeCode, false), codexMissing = Status(CliTool.Codex, false);
        ClickyConfiguration claude = Answering(ChatBackendKind.ClaudeCodeCli);
        Assert.Equal(["5.1", "5.2", "5.4", "5.8"], Shown(claude, Context(claude, null))); // Not probed yet: install, then sign in.
        Assert.Equal(["5.1", "5.2", "5.4", "5.8"], Shown(claude, Context(claude, Report(claudeMissing, codexMissing))));
        Assert.Equal(["5.1", "5.4", "5.8"], Shown(claude, Context(claude, Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), codexMissing))));
        Assert.Equal(["5.1", "5.8"], Shown(claude, Context(claude, Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), codexMissing))));
        Assert.Equal(["5.1", "5.8"], Shown(claude, Context(claude, Report(Status(CliTool.ClaudeCode, true), codexMissing)))); // Unknown may answer.

        ClickyConfiguration codex = Answering(ChatBackendKind.CodexCli, backup: null);
        Assert.Equal(["5.1", "5.3", "5.5", "5.8"], Shown(codex, Context(codex, Report(claudeMissing, codexMissing))));

        ClickyConfiguration api = Answering(ChatBackendKind.ApiEndpoint);
        Assert.Equal(["5.1", "5.6", "5.7", "5.8"], Shown(api, Context(api, null)));
        ClickyConfiguration apiSetUp = Answering(ChatBackendKind.ApiEndpoint, apiSetUp: true);
        Assert.Equal(["5.1", "5.8"], Shown(apiSetUp, Context(apiSetUp, null)));
        apiSetUp.ApiEndpoint.BaseUrl = " ";
        Assert.Equal(["5.1", "5.6", "5.7", "5.8"], Shown(apiSetUp, Context(apiSetUp, null)));
    }

    [Fact]
    public void SetupSteps_ForTheBackup_ShowOnlyWhenOneWasPickedHere_AndIsNotReady()
    {
        CliSignInReport onlyClaude = Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, false));
        ClickyConfiguration codexBackup = Answering(ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli);
        Assert.Equal(["5.1", "5.8"], Shown(codexBackup, Context(codexBackup, onlyClaude))); // Next on 5.8 leaves it alone.
        Assert.Equal(["5.1", "5.8", "5.10", "5.12"], Shown(codexBackup, Context(codexBackup, onlyClaude, "codex")));
        Assert.Equal(["5.1", "5.8"], Shown(codexBackup, Context(codexBackup,
            Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, true, CliSignIn.SignedIn)), "codex")));

        ClickyConfiguration apiBackup = Answering(ChatBackendKind.ClaudeCodeCli, ChatBackendKind.ApiEndpoint);
        Assert.Equal(["5.1", "5.8", "5.13", "5.14"], Shown(apiBackup, Context(apiBackup, onlyClaude, "api")));
        ClickyConfiguration claudeBackup = Answering(ChatBackendKind.CodexCli, ChatBackendKind.ClaudeCodeCli);
        Assert.Equal(["5.1", "5.3", "5.5", "5.8", "5.9", "5.11"], Shown(claudeBackup, Context(claudeBackup, null, "claude"))); // The most that show.

        ClickyConfiguration sameAsMain = Answering(ChatBackendKind.CodexCli, ChatBackendKind.CodexCli);
        Assert.Equal(["5.1", "5.3", "5.5", "5.8"], Shown(sameAsMain, Context(sameAsMain, null, "codex")));
        ClickyConfiguration none = Answering(ChatBackendKind.ClaudeCodeCli, backup: null);
        Assert.Equal(["5.1", "5.8"], Shown(none, Context(none, onlyClaude, "none")));
    }

    [Fact]
    public void PickABackup_SaysWhyAndThatItsOptional_GreysTheMain_AndMarksReadyOnes()
    {
        GuideStep backup = StepById(DefaultConfiguration, "5.8");
        Assert.Equal("Pick a backup (optional)", backup.Title);
        Assert.Contains("fails or hits its limit", backup.Body);
        Assert.Contains("skip it now", backup.Body);
        Assert.Equal(["Claude Code", "Codex", "API key", "No backup"], backup.Choices.Select(choice => choice.Label));
        Assert.True(backup.IsDone(new GuideSignal.ChoiceMade("5.8", "none")));
        Assert.False(backup.IsDone(new GuideSignal.ChoiceMade("5.1", "none")));
        Assert.False(backup.IsDone(new GuideSignal.ReplyReady()));

        GuideChoiceState[] States(ClickyConfiguration configuration, CliSignInReport? report) =>
            [.. backup.Choices.Select(choice => backup.ChoiceState(choice.Id, Context(configuration, report)))];
        CliSignInReport codexIn = Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn), Status(CliTool.Codex, true, CliSignIn.SignedIn));
        Assert.Equal([new("Main", false), new("Ready"), new(), new()], States(Answering(ChatBackendKind.ClaudeCodeCli), codexIn));
        Assert.Equal([new("Checking…"), new("Main", false), new("Ready"), new()], States(Answering(ChatBackendKind.CodexCli, apiSetUp: true), null));
        Assert.Equal([new("Not signed in"), new("Not installed"), new("Main", false), new()], States(Answering(ChatBackendKind.ApiEndpoint),
            Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), Status(CliTool.Codex, false)))); // One API slot: it can't be both.
    }

    [Fact]
    public void InstallAndSignIn_FollowTheirOwnCli_WithTheirButtonsAndHints()
    {
        GuideStep install = StepById(DefaultConfiguration, "5.2");
        Assert.Equal("Install Claude Code", install.Title);
        Assert.EndsWith("The command: irm https://claude.ai/install.ps1 | iex", install.Body);
        Assert.Equal(new GuideAction("Copy", GuideActionIds.CopyInstallCommand), install.Action);
        Assert.True(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true))));
        Assert.False(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true)))); // Codex being there doesn't install Claude Code.
        Assert.False(install.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, false))));
        Assert.Equal("Copied. Paste it into PowerShell and press Enter.", install.StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopiedButtonName)));
        Assert.Equal("Couldn't copy. Try again in a moment.", install.StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopyFailedButtonName)));
        Assert.Null(install.StuckHint(new GuideSignal.ButtonClicked("Other")));

        GuideStep installCodex = StepById(DefaultConfiguration, "5.3");
        Assert.Equal(("Install Codex", new GuideAction("Open Codex docs", GuideActionIds.OpenCodexDocs)), (installCodex.Title, installCodex.Action));
        Assert.True(installCodex.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true))));
        Assert.False(installCodex.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true))));
        Assert.Null(installCodex.StuckHint(new GuideSignal.ButtonClicked(SignInChapter.CopiedButtonName)));

        GuideStep signIn = StepById(DefaultConfiguration, "5.4");
        Assert.Equal("Sign in to Claude Code", signIn.Title);
        Assert.Equal(new GuideAction("Sign in", GuideActionIds.SignInClaude), signIn.Action);
        Assert.Contains("press c in the terminal", signIn.Body);
        Assert.True(signIn.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedIn))));
        Assert.False(signIn.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true, CliSignIn.SignedIn))));
        Assert.False(signIn.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut))));
        Assert.False(signIn.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("Still waiting? Close the terminal and press Sign in again.",
            signIn.StuckHint(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut))));
        Assert.Null(signIn.StuckHint(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true, CliSignIn.SignedOut))));
        Assert.Null(signIn.StuckHint(new GuideSignal.ReplyReady()));

        GuideStep signInCodex = StepById(DefaultConfiguration, "5.12"); // The backup's copy.
        Assert.Equal(("Sign in to Codex", GuideActionIds.SignInCodex), (signInCodex.Title, signInCodex.Action!.Id));
        Assert.Contains("ChatGPT", signInCodex.Body);
        Assert.True(signInCodex.IsDone(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true, CliSignIn.SignedIn))));

        Assert.Equal((CliTool.ClaudeCode, false), SignInChapter.CliWaits["5.9"]);
        Assert.Equal((CliTool.Codex, true), SignInChapter.CliWaits["5.5"]);
        Assert.Equal(8, SignInChapter.CliWaits.Count);
    }

    [Theory]
    [InlineData("openai", "openai", "https://api.openai.com/v1")]
    [InlineData("anthropic", "anthropic", "https://api.anthropic.com/v1")]
    [InlineData("openrouter", "openai", "https://openrouter.ai/api/v1")]
    [InlineData("local", "openai", "http://127.0.0.1:8080/v1")]
    [InlineData("custom", "anthropic", "https://my.example.com/v1")] // Custom changes nothing.
    public void ApiPresets_FillTheFormatAndAddressOnly(string preset, string format, string baseUrl)
    {
        ClickyConfiguration configuration = new()
        {
            ApiEndpoint = { ApiFormat = ApiEndpointSettings.AnthropicFormat, BaseUrl = "https://my.example.com/v1", Model = "kept", ApiKey = "encrypted:kept" }
        };
        StepById(configuration, "5.6").Choose(preset, configuration);
        Assert.Equal((format, baseUrl, "kept", "encrypted:kept"),
            (configuration.ApiEndpoint.ApiFormat, configuration.ApiEndpoint.BaseUrl, configuration.ApiEndpoint.Model, configuration.ApiEndpoint.ApiKey));
        // Every preset address is one the API backend accepts.
        Assert.Equal(baseUrl + (format == "anthropic" ? "/messages" : "/chat/completions"),
            ApiEndpointChatBackend.BuildUri(configuration.ApiEndpoint, ApiEndpointChatBackend.IsAnthropicFormat(configuration.ApiEndpoint) ? "messages" : "chat/completions").AbsoluteUri);
    }

    [Fact]
    public void WhereIsYourApi_AndAddYourKeyAndModel_OpenTheAnsweringApiRow_AndAPassingTestFinishes()
    {
        GuideStep preset = StepById(DefaultConfiguration, "5.6");
        Assert.Equal(["OpenAI", "Anthropic", "OpenRouter", "Local", "Custom"], preset.Choices.Select(choice => choice.Label));
        Assert.Equal([null, null, null, "LM Studio, llama-server or Ollama", "Type the address in Settings"],
            preset.Choices.Select(choice => preset.ChoiceState(choice.Id, Context(DefaultConfiguration, null)).Detail));
        Assert.Contains("LM Studio (1234) or Ollama (11434)", preset.Body);
        Assert.True(preset.IsDone(new GuideSignal.ChoiceMade("5.6", "openai")));
        Assert.False(preset.IsDone(new GuideSignal.ChoiceMade("5.13", "openai")));
        Assert.False(preset.IsDone(new GuideSignal.ReplyReady()));
        Assert.True(StepById(DefaultConfiguration, "5.13").IsDone(new GuideSignal.ChoiceMade("5.13", "local")));

        GuideStep key = StepById(DefaultConfiguration, "5.7");
        Assert.Equal(GuideTarget.Element("Setting.apiEndpoint.apiKey"), key.Target);
        Assert.Equal(new GuideAction("Open Settings", GuideActionIds.OpenApiSettings), key.Action);
        Assert.Contains("paste your key and the model, then press Test", key.Body);
        Assert.True(key.IsDone(new GuideSignal.KeyChecked("apiEndpoint.apiKey", true, "Works: m answered (api.openai.com).")));
        Assert.False(key.IsDone(new GuideSignal.KeyChecked("apiEndpoint.apiKey", false, "m can't read images; Pointling needs one that can.")));
        Assert.False(key.IsDone(new GuideSignal.KeyChecked("dictation.api.apiKey", true, "The key works.")));
        Assert.False(key.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("m can't read images; Pointling needs one that can.",
            key.StuckHint(new GuideSignal.KeyChecked("apiEndpoint.apiKey", false, "m can't read images; Pointling needs one that can.")));
        Assert.Null(key.StuckHint(new GuideSignal.KeyChecked("dictation.api.apiKey", false, "No.")));
        Assert.Null(key.StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void IsReady_ForEachBackend()
    {
        CliSignInReport report = Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), Status(CliTool.Codex, true));
        Assert.False(SignInChapter.IsReady(ChatBackendKind.ClaudeCodeCli, DefaultConfiguration, report));
        Assert.True(SignInChapter.IsReady(ChatBackendKind.CodexCli, DefaultConfiguration, report));
        Assert.False(SignInChapter.IsReady(ChatBackendKind.CodexCli, DefaultConfiguration, null));
        Assert.False(SignInChapter.IsReady(ChatBackendKind.ApiEndpoint, DefaultConfiguration, report));
        Assert.True(SignInChapter.IsReady(ChatBackendKind.ApiEndpoint, Answering(ChatBackendKind.ApiEndpoint, apiSetUp: true), null));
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
                : CodexSignedIn ? ("Logged in using ChatGPT", 0) : ("Not logged in", 1);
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
            CliSignInProbe probe = new(() => Configuration, Clis.RunAsync, (name, _) => name == "ANTHROPIC_API_KEY" && anthropicKeySet ? "set" : null)
            {
                Delay = pollDelay ?? ((_, cancellationToken) => Task.Delay(1, cancellationToken)),
                TimeProvider = clock ?? TimeProvider.System
            };
            Runner = new GuideRunner(chapter => GuideChapters.Steps(chapter, Configuration), _ => true, () => null, () => DateTimeOffset.Now,
                () => new GuideContext(Configuration, Signals.LatestCliReport));
            Signals.Published += Published.Add;
            Signals.Published += Runner.Handle;
            Watcher = new GuideStepWatcher(Runner, Signals, probe)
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
        rig.Configuration.JobRouting.Answer = ChatBackendKind.ApiEndpoint; // Set up: the pre-flight on 1.2 finds nothing to fix.
        rig.Configuration.ApiEndpoint.Model = "a-vision-model";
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
    });

    [Fact]
    public void ThePreflight_DivertsWatchItPointToChooseYourAi_OncePerStart_WhenTheMainAiCantAnswer() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new(); // Claude Code answers; nothing is installed.
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal((GuideChapterId.SetUp, "5.1"), (rig.Runner.CurrentChapter, rig.StepId));

        // Back from the detour: no second probe, no second detour.
        int calls = rig.Clis.Calls;
        rig.Runner.SkipChapter();
        rig.Settle();
        Assert.Equal((GuideChapterId.Talk, "1.2", calls), (rig.Runner.CurrentChapter, rig.StepId, rig.Clis.Calls));

        // A fresh start checks again; Codex signed in answers, so it stays.
        rig.Clis.CodexInstalled = rig.Clis.CodexSignedIn = true;
        rig.Configuration.JobRouting.Answer = ChatBackendKind.CodexCli;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.True(rig.Clis.Calls > calls);
        Assert.Equal((GuideChapterId.Talk, "1.2"), (rig.Runner.CurrentChapter, rig.StepId));

        // The API answers: it needs an address and a model, not a CLI.
        rig.Configuration.JobRouting.Answer = ChatBackendKind.ApiEndpoint;
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal((GuideChapterId.SetUp, "5.1"), (rig.Runner.CurrentChapter, rig.StepId));
        rig.Configuration.ApiEndpoint.Model = "a-vision-model";
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal((GuideChapterId.Talk, "1.2"), (rig.Runner.CurrentChapter, rig.StepId));
        rig.Runner.Close();
    });

    [Fact]
    public void AMainAiThatIsReady_NeedsNoSetup_SoNextGoesStraightToTheBackup() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Clis.ClaudeInstalled = rig.Clis.ClaudeSignedIn = true;
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        rig.Settle();
        Assert.Equal("5.1", rig.StepId); // Picking is the user's call: a ready main doesn't finish it.
        Assert.Equal(CliSignIn.SignedIn, rig.Signals.LatestCliReport!.ClaudeCode.SignIn);
        Assert.Null(rig.Runner.CurrentHint);
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal("5.8", rig.StepId);
        rig.Runner.Next(); // Skipping the backup leaves it alone, and there is nothing to set up.
        Assert.Equal(GuideChapterId.Talk, rig.Runner.CurrentChapter);
        Assert.Null(rig.Configuration.JobRouting.Fallback);
    });

    [Fact]
    public void InstallAndSignIn_PollTheMainsOwnCli_ThenBackGoesToTheChoice_AndClosingStopsThePoll() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new(anthropicKeySet: true);
        rig.Clis.CodexInstalled = rig.Clis.CodexSignedIn = true; // Codex being ready doesn't finish Claude Code's steps.
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        rig.Settle();
        Assert.Equal("5.1", rig.StepId);
        Assert.Equal("ANTHROPIC_API_KEY in your environment will be billed instead of your Claude plan.", rig.Runner.CurrentHint);

        rig.Runner.Next();
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.2", rig.StepId);
        rig.Clis.ClaudeInstalled = true;
        rig.PumpUntil(() => rig.StepId == "5.4"); // Installed, not signed in yet.
        rig.Clis.ClaudeSignedIn = true;
        rig.PumpUntil(() => rig.StepId == "5.8");

        // Back skips the setup that is done now: straight to the choice, which is only shown.
        rig.Runner.Back();
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.1", rig.StepId);
        Assert.True(rig.Watcher.Watching.IsCompleted);

        // Waiting on 5.4 for a sign-in, then the guide closes: the poll stops.
        rig.Clis.ClaudeSignedIn = false;
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        rig.Settle();
        rig.Runner.Next();
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.4", rig.StepId); // Known to be installed: no install step.
        Task polling = rig.Watcher.Watching;
        Assert.False(polling.IsCompleted);
        rig.Runner.Close();
        StaTestThread.WaitFor(polling);
    });

    [Fact]
    public void ABackupPickedHere_IsSetUpToo_WithItsOwnPolls() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Clis.ClaudeInstalled = rig.Clis.ClaudeSignedIn = true;
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        rig.Settle();
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal("5.8", rig.StepId);
        SignInChapter.SetBackup(rig.Configuration.JobRouting, ChatBackendKind.CodexCli); // What the card's Codex button saves.
        rig.Signals.Publish(new GuideSignal.ChoiceMade("5.8", "codex"));
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.10", rig.StepId);
        rig.Clis.CodexInstalled = true;
        rig.PumpUntil(() => rig.StepId == "5.12");
        rig.Clis.CodexSignedIn = true;
        rig.PumpUntil(() => rig.Runner.CurrentChapter == GuideChapterId.Talk);
    });

    [Fact]
    public void APollThatGivesUp_ShowsTheStillWaitingHint() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new(clock: new JumpingClock());
        rig.Clis.ClaudeInstalled = true; // Installed, not signed in.
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        rig.Settle();
        rig.Runner.Next();
        rig.Settle();
        Assert.Equal("5.4", rig.StepId);
        Assert.Equal("Still waiting? Close the terminal and press Sign in again.", rig.Runner.CurrentHint);
        Assert.Single(rig.Published.OfType<GuideSignal.CliStatusChanged>());
        rig.Runner.Close();
    });

    [Fact]
    public void AResultThatComesBackAfterItsStepHasGone_IsDropped() => StaTestThread.Run(() =>
    {
        WatcherRig rig = new();
        rig.Clis.Gate = new TaskCompletionSource();
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        StaTestThread.DrainDispatcher();
        Task report = rig.Watcher.Watching;
        rig.Runner.Next(); // Not probed yet: the install step shows and polls.
        StaTestThread.DrainDispatcher();
        Assert.Equal("5.2", rig.StepId);
        Task install = rig.Watcher.Watching;
        rig.Runner.Close();
        rig.Clis.ClaudeInstalled = true;
        rig.Clis.Gate.SetResult();
        StaTestThread.WaitFor(report);
        StaTestThread.WaitFor(install);
        Assert.DoesNotContain(rig.Published, signal => signal is GuideSignal.CliReportReady or GuideSignal.CliStatusChanged);
        Assert.Null(rig.Signals.LatestCliReport);

        // A probe that throws when cancelled ends quietly too.
        rig.Clis.Gate = new TaskCompletionSource();
        rig.Clis.ThrowWhenCancelled = true;
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        StaTestThread.DrainDispatcher();
        Task cancelledReport = rig.Watcher.Watching;
        rig.Runner.Close();
        rig.Clis.Gate.SetResult();
        StaTestThread.WaitFor(cancelledReport);
        Assert.DoesNotContain(rig.Published, signal => signal is GuideSignal.CliReportReady);
    });

    [Fact]
    public void TheHub_KeepsTheLatestCliReport_FoldingInEachPolledStatus()
    {
        GuideSignalHub hub = new();
        hub.Publish(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true))); // No report yet: nothing to fold into.
        Assert.Null(hub.LatestCliReport);
        hub.Publish(new GuideSignal.CliReportReady(Report(Status(CliTool.ClaudeCode, false), Status(CliTool.Codex, false))));
        hub.Publish(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut)));
        hub.Publish(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, true, CliSignIn.SignedIn)));
        hub.Publish(new GuideSignal.ReplyReady());
        Assert.Equal(Report(Status(CliTool.ClaudeCode, true, CliSignIn.SignedOut), Status(CliTool.Codex, true, CliSignIn.SignedIn)), hub.LatestCliReport);
    }

    // ---- The card buttons ----

    [Fact]
    public void MarkTargetAgain_RingsATargetThatHasJustAppeared_FlyingOnlyIfItWasntFound() => StaTestThread.Run(() =>
    {
        List<string> overlayCalls = [];
        List<Window> windows = [];
        bool animationsOn = false;
        GuideRunner runner = new(chapter => chapter == GuideChapterId.Welcome
            ? [new GuideStep("w1", "A row", "Here.") { Target = GuideTarget.Element("Guide.Test.Row") }] : [], _ => true, () => null, () => DateTimeOffset.Now,
            () => new GuideContext(new ClickyConfiguration(), null));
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
        actions[GuideActionIds.OpenApiSettings]();
        Assert.Equal([SettingsCatalog.GeneralPage, SettingsCatalog.ApiKeysPage, SettingsCatalog.MeetingsPage, SettingsCatalog.AnsweringPage], openedPages);
        Assert.Empty(published); // Not before the page is laid out.
        StaTestThread.DrainDispatcher();
        Assert.Equal([new GuideSignal.SettingsOpened(SettingsCatalog.GeneralPage), new GuideSignal.SettingsOpened(SettingsCatalog.ApiKeysPage),
            new GuideSignal.SettingsOpened(SettingsCatalog.MeetingsPage), new GuideSignal.SettingsOpened(SettingsCatalog.AnsweringPage)], published);
        Assert.Equal(4, marks);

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
            Assert.Equal(2, starts.Count);
            Assert.All(starts, start => Assert.Equal((SignInChapter.CodexDocsUrl, true), (start.FileName, start.UseShellExecute)));
            starts.Clear(); // Woof's licence: once with no process back, once with one.
            actions[TalkChapter.OpenWoofLicenseActionId]();
            actions[TalkChapter.OpenWoofLicenseActionId]();
        }
        finally
        {
            BackendRoutingPickerRows.StartProcess = originalStartProcess;
        }
        Assert.All(starts, start => Assert.Equal((TalkChapter.WoofLicenseUrl, true), (start.FileName, start.UseShellExecute)));
        Assert.Equal(2, starts.Count);
        Assert.Equal(9, actions.Count);
    });
}
