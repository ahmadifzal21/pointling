using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using Clicky.Windows.Configuration;
using Clicky.Windows.Settings;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>
/// The Settings window and the key dialog driven through their controls on an STA thread. The windows sit off-screen; the folder
/// picker, clipboard and process starts are faked, and each test has its own config file.
/// </summary>
[Collection("Tray process launches")]
public sealed class SettingsWindowTests
{
    [Fact]
    public void OpensOnGeneral_ShowingTheConfig_WithEveryPageListed() => RunWithWindow(rig =>
    {
        Assert.Equal(SettingsCatalog.Pages, rig.Window.PageList.Items.Cast<ListBoxItem>().Select(item => (string)item.Content));
        Assert.Equal(0, rig.Window.PageList.SelectedIndex);
        Assert.Equal("START-UP", rig.Window.PageContent.Children.OfType<TextBlock>().First().Text);
        Assert.Equal("ctrl+alt", rig.Control<TextBox>("Setting.pushToTalkShortcut").Text);
        Assert.True(rig.Control<ToggleButton>("Setting.isClickyCursorAlwaysVisible").IsChecked);
        Assert.Equal("Show Pointling", AutomationProperties.GetName(rig.Control<ToggleButton>("Setting.isClickyCursorAlwaysVisible")));
        Assert.Equal(Visibility.Collapsed, rig.Window.ConfigurationErrorBanner.Visibility);
        Assert.Equal(Visibility.Collapsed, rig.Control<TextBlock>("Setting.pushToTalkShortcut.Message").Visibility);
    });

    [Fact]
    public void Toggles_SaveAtOnce_AndFollowChangesMadeElsewhere() => RunWithWindow(rig =>
    {
        ToggleButton startWithWindows = rig.Control<ToggleButton>("Setting.startWithWindows");

        startWithWindows.IsChecked = true;
        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows);
        Assert.Contains("\"startWithWindows\": true", File.ReadAllText(rig.Store.ConfigurationFilePath));

        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = false); // The tray, say.
        Assert.False(startWithWindows.IsChecked);
    });

    [Fact]
    public void Choices_SaveAtOnce_AndAValueThatIsNotAChoiceStillShows() => RunWithWindow(rig =>
    {
        rig.Window.ShowPage(SettingsCatalog.AnsweringPage);
        ComboBox answerWith = rig.Control<ComboBox>("Setting.jobRouting.answer");

        answerWith.SelectedItem = answerWith.Items.Cast<ComboBoxItem>().Single(item => (string)item.Content == "Codex");
        Assert.Equal(ChatBackendKind.CodexCli, rig.Store.CurrentConfiguration.JobRouting.Answer);

        rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroVoice = "zf_xiaobei");
        rig.Window.ShowPage(SettingsCatalog.VoicePage);
        ComboBox kokoroVoice = rig.Control<ComboBox>("Setting.voice.kokoroVoice");
        Assert.Equal("zf_xiaobei", ((ComboBoxItem)kokoroVoice.SelectedItem).Content);
        Assert.Equal(["af_heart", "am_michael", "zf_xiaobei"], kokoroVoice.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content));
    });

    [Fact]
    public void TypedNumbers_SaveOnEnterOrLeaving_OnlyWhenValid_AndUnsavedTypingIsKept() => RunWithWindow(rig =>
    {
        rig.Window.ShowPage(SettingsCatalog.AnsweringPage);
        TextBox wordCount = rig.Control<TextBox>("Setting.jobRouting.complexWordCount");
        TextBlock message = rig.Control<TextBlock>("Setting.jobRouting.complexWordCount.Message");
        Assert.Equal("12", wordCount.Text);
        Assert.Equal(120, wordCount.Width);

        wordCount.Text = "300";
        rig.Press(wordCount, Key.Enter);
        Assert.Equal("Use a whole number from 1 to 200.", message.Text);
        Assert.Equal(Visibility.Visible, message.Visibility);
        Assert.Equal(12, rig.Store.CurrentConfiguration.JobRouting.ComplexWordCount);

        wordCount.Text = " 40 ";
        rig.Press(wordCount, Key.Tab); // Not Enter: nothing yet.
        Assert.Equal(12, rig.Store.CurrentConfiguration.JobRouting.ComplexWordCount);
        rig.LoseFocus(wordCount);
        Assert.Equal(40, rig.Store.CurrentConfiguration.JobRouting.ComplexWordCount);
        Assert.Equal("40", wordCount.Text);
        Assert.Equal(Visibility.Collapsed, message.Visibility);

        rig.Press(wordCount, Key.Enter); // Unchanged: nothing is written.
        rig.Store.UpdateAndSave(configuration => configuration.JobRouting.ComplexWordCount = 50);
        Assert.Equal("50", wordCount.Text);

        wordCount.Text = "77"; // Being typed, not yet saved.
        rig.Store.UpdateAndSave(configuration => configuration.JobRouting.ComplexWordCount = 60);
        Assert.Equal("77", wordCount.Text);
        Assert.Equal(420, rig.Control<TextBox>("Setting.claudeCodeCli.executablePath").Width);
    });

    [Fact]
    public void Shortcuts_AreCheckedByTheParserBeforeSaving() => RunWithWindow(rig =>
    {
        TextBox shortcut = rig.Control<TextBox>("Setting.pushToTalkShortcut");

        shortcut.Text = "k";
        rig.Press(shortcut, Key.Enter);
        Assert.StartsWith("Use modifiers joined by +", rig.Control<TextBlock>("Setting.pushToTalkShortcut.Message").Text);
        Assert.Equal("ctrl+alt", rig.Store.CurrentConfiguration.PushToTalkShortcut);

        shortcut.Text = "ctrl+shift";
        rig.Press(shortcut, Key.Enter);
        Assert.Equal("ctrl+shift", rig.Store.CurrentConfiguration.PushToTalkShortcut);
    });

    [Fact]
    public void Folders_CanBeTypedOrPicked() => RunWithWindow(rig =>
    {
        Button browse = rig.Control<Button>("Setting.modelsFolder.Browse");
        TextBox modelsFolder = rig.Control<TextBox>("Setting.modelsFolder");

        rig.ChosenFolder = null; // Cancelled.
        rig.Click(browse);
        Assert.Null(rig.Store.CurrentConfiguration.ModelsFolder);

        modelsFolder.Text = "%TEMP%";
        rig.ChosenFolder = @"D:\Clicky models";
        rig.Click(browse);

        Assert.Equal(new string?[] { null, Environment.ExpandEnvironmentVariables("%TEMP%") }, rig.FolderPickerStarts);
        Assert.Equal(@"D:\Clicky models", rig.Store.CurrentConfiguration.ModelsFolder);
        Assert.Equal(@"D:\Clicky models", modelsFolder.Text);
    });

    [Fact]
    public void Keys_ArePastedSavedEncryptedAndRemoved_AndNeverShown() => RunWithWindow(rig =>
    {
        rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
        const string Id = "Setting.meeting.transcription.geminiCompatible.apiKey";
        PasswordBox keyBox = rig.Control<PasswordBox>(Id);
        TextBlock message = rig.Control<TextBlock>(Id + ".Message");
        Assert.Equal("No key saved", rig.Control<TextBlock>(Id + ".Status").Text);
        Assert.False(rig.Control<Button>(Id + ".Remove").IsEnabled);
        Assert.DoesNotContain(rig.Descendants<Button>(), button => AutomationProperties.GetAutomationId(button).EndsWith(".Test")); // No tester.

        rig.Click(rig.Control<Button>(Id + ".Save"));
        Assert.Equal("Paste or type a key first.", message.Text);

        rig.ClipboardText = "  sk-test-123 ";
        rig.Click(rig.Control<Button>(Id + ".Paste"));
        Assert.Equal("sk-test-123", keyBox.Password);
        rig.Click(rig.Control<Button>(Id + ".Save"));

        string savedKey = rig.Store.CurrentConfiguration.Meeting.Transcription.GeminiCompatible.ApiKey;
        Assert.StartsWith(UserSecret.KeyPrefix, savedKey);
        Assert.Equal("sk-test-123", UserSecret.RevealKey(savedKey, "test"));
        Assert.DoesNotContain("sk-test-123", File.ReadAllText(rig.Store.ConfigurationFilePath));
        Assert.Equal("", keyBox.Password);
        Assert.Equal("Saved", rig.Control<TextBlock>(Id + ".Status").Text);
        Assert.Equal("Key saved.", message.Text);
        Assert.True(rig.Control<Button>(Id + ".Remove").IsEnabled);

        rig.Click(rig.Control<Button>(Id + ".Remove"));
        Assert.Equal("", rig.Store.CurrentConfiguration.Meeting.Transcription.GeminiCompatible.ApiKey);
        Assert.Equal("No key saved", rig.Control<TextBlock>(Id + ".Status").Text);
    });

    [Fact]
    public void TestingAKey_UsesTheTypedKeyOrTheSavedOne_AndShowsTheResult()
    {
        List<(string SettingName, string PlainKey)> checks = [];
        ApiKeyCheckResult nextResult = new(true, "Key works");
        Task<ApiKeyCheckResult> Tester(ApiKeySlot slot, string plainKey, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            checks.Add((slot.SettingName, plainKey));
            return plainKey == "throw" ? throw new InvalidOperationException("sk-secret in an error") : Task.FromResult(nextResult);
        }

        RunWithWindow(rig =>
        {
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            const string Id = "Setting.apiEndpoint.apiKey";
            Button test = rig.Control<Button>(Id + ".Test");
            TextBlock message = rig.Control<TextBlock>(Id + ".Message");

            rig.Click(rig.Control<Button>("Setting.meeting.transcription.geminiCompatible.apiKey.Test"));
            Assert.Equal("There is no key to test.", rig.Control<TextBlock>("Setting.meeting.transcription.geminiCompatible.apiKey.Message").Text);
            rig.Click(test); // The answering API's key is optional: a local server is tested without one.
            Assert.Equal("Key works", message.Text);

            rig.Control<PasswordBox>(Id).Password = "typed-key";
            rig.Click(test);
            Assert.Equal("Key works", message.Text);
            Assert.True(test.IsEnabled);

            rig.Control<PasswordBox>(Id).Password = "";
            rig.Store.UpdateAndSave(configuration => configuration.ApiEndpoint.ApiKey = UserSecret.ProtectKey("saved-key"));
            nextResult = new ApiKeyCheckResult(false, "Key rejected");
            rig.Click(test);
            Assert.Equal("Key rejected", message.Text);

            rig.Control<PasswordBox>(Id).Password = "throw";
            rig.Click(test);
            Assert.Equal("Couldn't check the key.", message.Text); // Never the exception text, which could hold the key.

            rig.Control<PasswordBox>(Id).Password = "";
            rig.Store.UpdateAndSave(configuration => configuration.ApiEndpoint.ApiKey = UserSecret.KeyPrefix + "bm90IGEga2V5");
            rig.Click(test);
            Assert.Contains("encrypted by another Windows account", message.Text);

            Assert.Equal([("apiEndpoint.apiKey", ""), ("apiEndpoint.apiKey", "typed-key"), ("apiEndpoint.apiKey", "saved-key"), ("apiEndpoint.apiKey", "throw")], checks);
        }, apiKeyTester: Tester);
    }

    [Fact]
    public void AnUnwritableConfigFile_ShowsUnderTheSetting_InsteadOfCrashing() => RunWithWindow(rig =>
    {
        Directory.CreateDirectory(rig.Store.ConfigurationFilePath + ".tmp"); // The atomic save's temp file can't be written.

        rig.Control<ToggleButton>("Setting.startWithWindows").IsChecked = true;
        Assert.StartsWith("Couldn't save the config file:", rig.Control<TextBlock>("Setting.startWithWindows.Message").Text);

        TextBox shortcut = rig.Control<TextBox>("Setting.pushToTalkShortcut");
        shortcut.Text = "ctrl+shift";
        rig.Press(shortcut, Key.Enter);
        Assert.Equal("ctrl+shift", shortcut.Text); // Kept, so it can be saved again.
        Assert.StartsWith("Couldn't save the config file:", rig.Control<TextBlock>("Setting.pushToTalkShortcut.Message").Text);

        rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
        rig.Control<PasswordBox>("Setting.apiEndpoint.apiKey").Password = "sk-test";
        rig.Click(rig.Control<Button>("Setting.apiEndpoint.apiKey.Save"));
        Assert.Equal("sk-test", rig.Control<PasswordBox>("Setting.apiEndpoint.apiKey").Password);
        Assert.StartsWith("Couldn't save the config file:", rig.Control<TextBlock>("Setting.apiEndpoint.apiKey.Message").Text);
    });

    [Fact]
    public void ABrokenConfigFile_ShowsTheBanner_AndChangesStayInMemory() => RunWithWindow(rig =>
    {
        Assert.Equal(Visibility.Visible, rig.Window.ConfigurationErrorBanner.Visibility);
        Assert.StartsWith("clicky.config.json couldn't be read", rig.Window.ConfigurationErrorText.Text);

        rig.Control<ToggleButton>("Setting.startWithWindows").IsChecked = true;

        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows);
        Assert.Equal("{ not json", File.ReadAllText(rig.Store.ConfigurationFilePath));
    }, configurationFileText: "{ not json");

    [Fact]
    public void Search_FindsSettingsAcrossPages_AndPickingAPageClearsIt() => RunWithWindow(rig =>
    {
        rig.Window.SearchBox.Text = "TIMEOUT";

        string[] headings = rig.Window.PageContent.Children.OfType<TextBlock>().Select(heading => heading.Text).ToArray();
        Assert.Equal(["ANSWERING", "DICTATION"], headings);
        Assert.Equal(4, rig.Window.PageContent.Children.OfType<StackPanel>().Count());

        rig.Window.SearchBox.Text = "no such setting";
        Assert.Equal("No setting matches.", rig.Window.PageContent.Children.OfType<TextBlock>().Single().Text);

        rig.Window.SearchBox.Text = "old api"; // Only the moved dictation API settings match, and they are hidden: so is their heading.
        Assert.Equal(Visibility.Collapsed, rig.Window.PageContent.Children.OfType<TextBlock>().Single(heading => heading.Text == "DICTATION").Visibility);

        rig.Window.ShowPage(SettingsCatalog.HistoryPage);
        Assert.Equal("", rig.Window.SearchBox.Text);
        Assert.Equal(["CONVERSATION HISTORY", "LOGS AND RECORDINGS"], rig.Window.PageContent.Children.OfType<TextBlock>().Select(heading => heading.Text));
    });

    [Fact]
    public void Meetings_OfferAServiceOnceItsKeyIsSaved_AndShowItsPrice() => RunWithWindow(rig =>
    {
        rig.Window.ShowPage(SettingsCatalog.MeetingsPage);
        ComboBox service = rig.Control<ComboBox>("Setting.meeting.transcription.provider");
        TextBlock note = rig.Control<TextBlock>("Setting.meeting.transcription.provider.Note");
        Assert.Equal(["This PC (free)"], service.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content));
        Assert.StartsWith(SettingsCatalog.AddServiceNote + " Free", note.Text);

        rig.Store.UpdateAndSave(configuration => configuration.Meeting.Transcription.Deepgram.ApiKey = UserSecret.ProtectKey("dg-key"));
        service.SelectedItem = service.Items.Cast<ComboBoxItem>().Single(item => (string)item.Content == "Deepgram");

        Assert.Equal("deepgram", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
        Assert.StartsWith("Deepgram Nova-3", note.Text);
        // The less-used meeting settings wait under Advanced options, closed.
        Assert.Same(rig.Window.AdvancedOptions, rig.Window.PageContent.Children[^1]);
        Assert.False(rig.Window.AdvancedOptions.IsExpanded);
        Assert.Contains(rig.Control<TextBox>("Setting.meeting.notesModel"), Descendants<TextBox>(rig.Window.AdvancedOptions));
        Assert.DoesNotContain(service, Descendants<ComboBox>(rig.Window.AdvancedOptions));
    });

    [Fact]
    public void AServiceKey_IsTriedWhenPasted_AndItsSwitchesFollowWhatItCanDo() => RunWithWindow(rig =>
    {
        List<string> checkedProviders = [];
        TaskCompletionSource<ServiceCheckResult> check = new();
        SettingsWindow.CheckService = (provider, _, _) =>
        {
            checkedProviders.Add(provider);
            return check.Task;
        };
        try
        {
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            const string Id = "Setting.meeting.transcription.elevenLabs.apiKey";
            ToggleButton hearQuestions = rig.Control<ToggleButton>("Setting.service.elevenLabs.questions");
            ToggleButton speak = rig.Control<ToggleButton>("Setting.service.elevenLabs.voice");
            Assert.False(hearQuestions.IsEnabled); // No key yet.
            Assert.DoesNotContain(rig.Descendants<ToggleButton>(), toggle => AutomationProperties.GetAutomationId(toggle) == "Setting.service.assemblyAi.voice");

            rig.ClipboardText = "el-key";
            rig.Click(rig.Control<Button>(Id + ".Paste")); // Pasting saves, and saving starts the check.

            Assert.Equal("el-key", UserSecret.RevealKey(rig.Store.CurrentConfiguration.Meeting.Transcription.ElevenLabs.ApiKey, "test"));
            Assert.Equal(["elevenlabs"], checkedProviders);
            Assert.Equal("Checking what this key can do…", rig.Control<TextBlock>(Id + ".Message").Text);

            check.SetResult(new ServiceCheckResult(true, "Works (model scribe_v3_live).", false, "ElevenLabs returned HTTP 401: no text_to_speech permission."));
            rig.PumpDispatcher();

            Assert.Equal("Hearing (questions, dictation, meetings): Works (model scribe_v3_live).\nSpeaking the replies: ElevenLabs returned HTTP 401: no text_to_speech permission.",
                rig.Control<TextBlock>(Id + ".Note").Text);
            Assert.True(hearQuestions.IsEnabled);
            Assert.False(speak.IsEnabled);
            hearQuestions.IsChecked = true;
            Assert.Equal("elevenlabs", rig.Store.CurrentConfiguration.Voice.SpeechService);
            rig.Window.ShowPage(SettingsCatalog.VoicePage);
            Assert.Equal(["This PC (free)", "ElevenLabs"], rig.Control<ComboBox>("Setting.voice.speechService").Items.Cast<ComboBoxItem>().Select(item => (string)item.Content));
            Assert.Equal(["This PC (free)"], rig.Control<ComboBox>("Setting.voice.voiceService").Items.Cast<ComboBoxItem>().Select(item => (string)item.Content));

            // The same key isn't tried twice; a changed voice model is a new question. Removing the key gives its jobs back to this PC.
            rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroSpeed = 1.1);
            Assert.Single(checkedProviders);
            rig.Store.UpdateAndSave(configuration => configuration.Meeting.Transcription.ElevenLabs.VoiceModel = "eleven_v4");
            Assert.Equal(2, checkedProviders.Count);
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            rig.Click(rig.Control<Button>(Id + ".Remove"));
            Assert.Equal("", rig.Store.CurrentConfiguration.Voice.SpeechService);
        }
        finally
        {
            SettingsWindow.CheckService = null;
        }
    });

    [Fact]
    public void AServiceKey_IsSavedWithEnter_AndCheckAgainAsksTheServiceAfresh()
    {
        List<string> checkedProviders = [];
        TaskCompletionSource<ServiceCheckResult> check = new();
        Task<ServiceCheckResult> Checker(string provider, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            checkedProviders.Add(provider);
            return check.Task;
        }

        RunWithServiceChecker(Checker, rig =>
        {
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            const string Id = "Setting.meeting.transcription.deepgram.apiKey";
            PasswordBox keyBox = rig.Control<PasswordBox>(Id);
            TextBlock message = rig.Control<TextBlock>(Id + ".Message");
            ToggleButton speak = rig.Control<ToggleButton>("Setting.service.deepgram.voice");

            keyBox.Password = "dg-key";
            rig.Press(keyBox, Key.Tab); // Only Enter saves.
            Assert.Equal("", rig.Store.CurrentConfiguration.Meeting.Transcription.Deepgram.ApiKey);
            rig.Press(keyBox, Key.Enter);
            Assert.Equal("dg-key", UserSecret.RevealKey(rig.Store.CurrentConfiguration.Meeting.Transcription.Deepgram.ApiKey, "test"));
            Assert.Equal("", keyBox.Password);
            Assert.Equal(["deepgram"], checkedProviders);
            Assert.Equal("Checking what this key can do…", message.Text);

            rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroSpeed = 1.1); // A change while the check is out asks nothing more.
            Assert.Single(checkedProviders);
            Assert.Equal("Checking what this key can do…", message.Text);

            check.SetResult(new ServiceCheckResult(true, "Works (model nova-3).", false, "No voice on this plan."));
            rig.PumpDispatcher();
            Assert.Equal(Visibility.Collapsed, message.Visibility);
            Assert.False(speak.IsEnabled);

            check = new TaskCompletionSource<ServiceCheckResult>(); // Say the plan has voices now.
            rig.Click(rig.Control<Button>(Id + ".Check"));
            Assert.Equal(["deepgram", "deepgram"], checkedProviders); // The remembered result is forgotten, so the same key is tried again.
            Assert.Equal("Checking what this key can do…", message.Text);
            check.SetResult(new ServiceCheckResult(true, "Works (model nova-3).", true, "Works."));
            rig.PumpDispatcher();
            Assert.True(speak.IsEnabled);
            Assert.EndsWith("Speaking the replies: Works.", rig.Control<TextBlock>(Id + ".Note").Text);
        });
    }

    [Fact]
    public void AFailedKeyCheck_SaysSoWithoutTheErrorText_AndIsNotRetriedOnEveryChange()
    {
        int checkCount = 0;
        TaskCompletionSource<ServiceCheckResult> check = new();
        Task<ServiceCheckResult> Checker(string provider, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            checkCount++;
            return check.Task;
        }

        RunWithServiceChecker(Checker, rig =>
        {
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            const string Id = "Setting.meeting.transcription.assemblyAi.apiKey";
            TextBlock message = rig.Control<TextBlock>(Id + ".Message");
            rig.ClipboardText = "as-key";
            rig.Click(rig.Control<Button>(Id + ".Paste"));

            check.SetException(new HttpRequestException("as-key was refused"));
            rig.PumpDispatcher();
            Assert.Equal("Couldn't check the key.", message.Text); // Never the exception text, which could hold the key.
            Assert.Equal("", rig.Control<TextBlock>(Id + ".Note").Text); // Nothing was found out, so nothing is remembered.

            rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroSpeed = 1.1);
            Assert.Equal(1, checkCount);
            Assert.Equal("Couldn't check the key.", message.Text);

            rig.Press(rig.Control<PasswordBox>(Id), Key.Enter); // The box is empty after the paste saved.
            rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroSpeed = 1.2); // A refresh never overwrites a newer message.
            Assert.Equal(1, checkCount);
            Assert.Equal("Paste or type a key first.", message.Text);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReopenedSettings_ShowAKeyCheckStillOut_AndThenHowItEnded(bool checkFinishes)
    {
        int checkCount = 0;
        TaskCompletionSource<ServiceCheckResult> check = new();
        Task<ServiceCheckResult> Checker(string provider, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            checkCount++;
            return check.Task;
        }

        RunWithServiceChecker(Checker, rig =>
        {
            const string Id = "Setting.meeting.transcription.openAiCompatible.apiKey";
            rig.Window.ShowPage(SettingsCatalog.ApiKeysPage);
            rig.ClipboardText = "custom-key";
            rig.Click(rig.Control<Button>(Id + ".Paste"));
            rig.Window.Close(); // Closed while the key is being tried.

            SettingsWindow reopened = new(rig.Store, null, SettingsCatalog.Create([])) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000 };
            reopened.Show();
            try
            {
                reopened.ShowPage(SettingsCatalog.ApiKeysPage);
                TextBlock message = Descendants<TextBlock>(reopened).Single(text => AutomationProperties.GetAutomationId(text) == Id + ".Message");
                Assert.Equal("Checking what this key can do…", message.Text);
                Assert.Equal(1, checkCount); // The same key isn't tried twice at once.

                if (checkFinishes) check.SetResult(new ServiceCheckResult(true, "Works (model whisper-1).", true, "Works."));
                else check.SetException(new HttpRequestException("custom-key was refused"));
                rig.PumpDispatcher();
                // The closed window refreshed only itself when its check ended; this one catches up on its next refresh.
                rig.Store.UpdateAndSave(configuration => configuration.Voice.KokoroSpeed = 1.1);

                Assert.Equal(checkFinishes ? "" : "Couldn't check the key.", message.Text);
                Assert.Equal(1, checkCount);
            }
            finally
            {
                reopened.Close();
            }
        });
    }

    [Fact]
    public void SaveTurnsUntil_IsShownReadOnly() => RunWithWindow(rig =>
    {
        rig.Window.ShowPage(SettingsCatalog.HistoryPage);
        TextBlock saveTurnsUntil = rig.Control<TextBlock>("Setting.saveTurnsUntil");
        Assert.Equal("Not set", saveTurnsUntil.Text);

        rig.Store.UpdateAndSave(configuration => configuration.SaveTurnsUntil = new DateTime(2026, 12, 12, 18, 30, 0));

        Assert.Equal(new DateTime(2026, 12, 12, 18, 30, 0).ToString("d MMM yyyy HH:mm"), saveTurnsUntil.Text);
    });

    [Fact]
    public void OpenConfigFile_OpensItInTheEditor() => RunWithWindow(rig =>
    {
        rig.Click(rig.Descendants<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "Settings.OpenConfigFile"));

        Assert.Equal([rig.Store.ConfigurationFilePath], rig.StartedProcesses);
    });

    [Fact]
    public void Open_ShowsOneWindow_AndBringsItBackAtTheAskedPage() => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        using WindowRig rig = new(null, null, createWindow: false);

        SettingsWindow first = SettingsWindow.Open(rig.Store, null);
        SettingsWindow second = SettingsWindow.Open(rig.Store, null, SettingsCatalog.MeetingsPage);
        Assert.Same(first, second);
        Assert.Equal(SettingsCatalog.MeetingsPage, (string)((ListBoxItem)first.PageList.SelectedItem).Content);
        Assert.True(first.IsVisible);

        first.Close();
        SettingsWindow third = SettingsWindow.Open(rig.Store, null);
        Assert.NotSame(first, third);
        third.Close();
    });

    // ---- the key dialog ----

    [Fact]
    public void KeyDialog_ShowsTheServicesModel_AndAnAddressOnlyForCompatibleServers() => RunWithDialog(MeetingTranscriptionSettings.DeepgramProvider, null, rig =>
    {
        Assert.Equal("Add your Deepgram key", rig.Dialog!.Title);
        Assert.Equal(rig.Store.CurrentConfiguration.Meeting.Transcription.Deepgram.Model, rig.Dialog.ModelBox.Text);
        Assert.Null(rig.Dialog.BaseUrlBox);
        Assert.Equal("Save", rig.Dialog.TestAndSaveButton.Content); // No tester: nothing to test.

        rig.StartedProcessResult = Process.GetCurrentProcess();
        rig.Dialog.GetKeyLink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, rig.Dialog.GetKeyLink));
        rig.StartedProcessResult = null;
        rig.Dialog.GetKeyLink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, rig.Dialog.GetKeyLink));
        Assert.Equal(["https://console.deepgram.com", "https://console.deepgram.com"], rig.StartedProcesses);
    });

    [Fact]
    public void KeyDialog_WithoutATester_SavesKeyModelAndAddress_AndSwitchesTheService() =>
        RunWithDialog(MeetingTranscriptionSettings.OpenAiCompatibleProvider, null, rig =>
        {
            ApiKeyDialog dialog = rig.Dialog!;
            Assert.Equal(rig.Store.CurrentConfiguration.Meeting.Transcription.OpenAiCompatible.BaseUrl, dialog.BaseUrlBox!.Text);

            rig.Click(dialog.TestAndSaveButton);
            Assert.Equal("Paste your key first.", dialog.MessageText.Text);
            Assert.Equal("local", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);

            dialog.KeyBox.Password = " sk-meeting ";
            dialog.ModelBox.Text = " whisper-1 ";
            dialog.BaseUrlBox.Text = "https://api.groq.com/openai/v1";
            StaTestThread.WaitFor(dialog.TestAndSaveAsync());

            MeetingTranscriptionSettings transcription = rig.Store.CurrentConfiguration.Meeting.Transcription;
            Assert.Equal("openai-compatible", transcription.Provider);
            Assert.Equal("sk-meeting", UserSecret.RevealKey(transcription.OpenAiCompatible.ApiKey, "test"));
            Assert.Equal("whisper-1", transcription.OpenAiCompatible.Model);
            Assert.Equal("https://api.groq.com/openai/v1", transcription.OpenAiCompatible.BaseUrl);
            Assert.DoesNotContain("sk-meeting", File.ReadAllText(rig.Store.ConfigurationFilePath));
            Assert.False(dialog.IsVisible);
        });

    [Fact]
    public void KeyDialog_WithATester_SavesOnlyAKeyThatWorks()
    {
        List<(string SettingName, string PlainKey)> checks = [];
        bool keyWorks = false;
        Task<ApiKeyCheckResult> Tester(ApiKeySlot slot, string plainKey, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            checks.Add((slot.SettingName, plainKey));
            return Task.FromResult(new ApiKeyCheckResult(keyWorks, keyWorks ? "Key works" : "Key rejected"));
        }

        RunWithDialog(MeetingTranscriptionSettings.DeepgramProvider, Tester, rig =>
        {
            ApiKeyDialog dialog = rig.Dialog!;
            Assert.Equal("Test and save", dialog.TestAndSaveButton.Content);
            string defaultBaseUrl = rig.Store.CurrentConfiguration.Meeting.Transcription.Deepgram.BaseUrl;
            dialog.KeyBox.Password = "dg-key";

            StaTestThread.WaitFor(dialog.TestAndSaveAsync());
            Assert.Equal("Key rejected", dialog.MessageText.Text);
            Assert.Equal("local", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
            Assert.True(dialog.TestAndSaveButton.IsEnabled);
            Assert.True(dialog.IsVisible);

            keyWorks = true;
            StaTestThread.WaitFor(dialog.TestAndSaveAsync());

            Assert.Equal("deepgram", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
            Assert.Equal(defaultBaseUrl, rig.Store.CurrentConfiguration.Meeting.Transcription.Deepgram.BaseUrl); // No address box: unchanged.
            Assert.Equal([("meeting.transcription.deepgram.apiKey", "dg-key"), ("meeting.transcription.deepgram.apiKey", "dg-key")], checks);
            Assert.False(dialog.IsVisible);
        });
    }

    [Fact]
    public void KeyDialog_TestsTheKeyAgainstTheTypedAddress_NotTheSavedOne()
    {
        List<string> checkedHosts = [];
        Task<ApiKeyCheckResult> Tester(ApiKeySlot slot, string plainKey, ClickyConfiguration configuration, CancellationToken cancellationToken)
        {
            // Builds the request the way App's tester does.
            using HttpRequestMessage request = ApiKeyCheck.BuildRequest(slot.SettingName, plainKey, configuration);
            checkedHosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new ApiKeyCheckResult(false, "Key rejected"));
        }

        RunWithDialog(MeetingTranscriptionSettings.OpenAiCompatibleProvider, Tester, rig =>
        {
            string savedBaseUrl = rig.Store.CurrentConfiguration.Meeting.Transcription.OpenAiCompatible.BaseUrl;
            rig.Dialog!.KeyBox.Password = "gsk-key";
            rig.Dialog.BaseUrlBox!.Text = " https://api.groq.com/openai/v1 ";

            StaTestThread.WaitFor(rig.Dialog.TestAndSaveAsync());

            Assert.Equal(["api.groq.com"], checkedHosts);
            Assert.Equal(savedBaseUrl, rig.Store.CurrentConfiguration.Meeting.Transcription.OpenAiCompatible.BaseUrl); // A rejected key saves nothing.
        });
    }

    [Fact]
    public void KeyDialog_Cancel_LeavesTheServiceAlone_AndASaveErrorIsShown() => RunWithDialog(MeetingTranscriptionSettings.ElevenLabsProvider, null, rig =>
    {
        ApiKeyDialog dialog = rig.Dialog!;
        Directory.CreateDirectory(rig.Store.ConfigurationFilePath + ".tmp");
        dialog.KeyBox.Password = "el-key";

        StaTestThread.WaitFor(dialog.TestAndSaveAsync());
        Assert.StartsWith("Couldn't save the config file:", dialog.MessageText.Text);
        Assert.True(dialog.IsVisible);

        rig.Click(dialog.CancelButton);
        Assert.False(dialog.IsVisible);
    });

    [Fact]
    public void KeyDialog_Open_ShowsItWithTheKeyBoxFocused() => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        using WindowRig rig = new(null, null, createWindow: false);

        ApiKeyDialog dialog = ApiKeyDialog.Open(rig.Store, MeetingTranscriptionSettings.GeminiCompatibleProvider, null);
        StaTestThread.DrainDispatcher();

        Assert.True(dialog.IsVisible);
        Assert.Equal("Add your Gemini-compatible key", dialog.Title);
        Assert.Same(dialog.KeyBox, FocusManager.GetFocusedElement(dialog));
        dialog.Close();
    });

    // ---- helpers ----

    private static void RunWithWindow(Action<WindowRig> testAction, string? configurationFileText = null, ApiKeyTester? apiKeyTester = null) =>
        StaTestThread.Run(() =>
        {
            TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
            using WindowRig rig = new(configurationFileText, apiKeyTester);
            testAction(rig);
        });

    /// <summary>Runs <paramref name="testAction"/> with service keys tried by <paramref name="serviceChecker"/>, never a real service.</summary>
    private static void RunWithServiceChecker(ServiceChecker serviceChecker, Action<WindowRig> testAction) => RunWithWindow(rig =>
    {
        SettingsWindow.CheckService = serviceChecker;
        try
        {
            testAction(rig);
        }
        finally
        {
            SettingsWindow.CheckService = null;
        }
    });

    private static void RunWithDialog(string provider, ApiKeyTester? apiKeyTester, Action<WindowRig> testAction) => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        using WindowRig rig = new(null, null, createWindow: false);
        rig.Dialog = new ApiKeyDialog(rig.Store, provider, apiKeyTester) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000 };
        rig.Dialog.Show();
        testAction(rig);
        rig.Dialog.Close();
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is not DependencyObject childObject) continue;
            if (childObject is T match) yield return match;
            foreach (T descendant in Descendants<T>(childObject)) yield return descendant;
        }
    }

    private sealed class WindowRig : IDisposable
    {
        private readonly string configurationFolder = Path.Combine(Path.GetTempPath(), "clicky-settings-window-test-" + Guid.NewGuid().ToString("N"));
        private readonly Func<ProcessStartInfo, Process?> originalStartProcess = BackendRoutingPickerRows.StartProcess;
        private readonly Func<string?, string?> originalPickFolder = SettingsWindow.PickFolder;
        private readonly Func<string> originalReadClipboardText = SettingsWindow.ReadClipboardText;
        public readonly ClickyConfigurationStore Store;
        public readonly SettingsWindow Window = null!;
        public ApiKeyDialog? Dialog;
        public readonly List<string> StartedProcesses = [];
        public readonly List<string?> FolderPickerStarts = [];
        public Process? StartedProcessResult;
        public string? ChosenFolder;
        public string ClipboardText = "";

        public WindowRig(string? configurationFileText, ApiKeyTester? apiKeyTester, bool createWindow = true)
        {
            Directory.CreateDirectory(configurationFolder);
            string configurationFilePath = Path.Combine(configurationFolder, ClickyConfigurationStore.ConfigurationFileName);
            if (configurationFileText is not null) File.WriteAllText(configurationFilePath, configurationFileText);
            Store = ClickyConfigurationStore.LoadOrCreate(configurationFilePath);
            BackendRoutingPickerRows.StartProcess = processStartInfo =>
            {
                StartedProcesses.Add(processStartInfo.FileName);
                return StartedProcessResult;
            };
            SettingsWindow.PickFolder = initialFolder =>
            {
                FolderPickerStarts.Add(initialFolder);
                return ChosenFolder;
            };
            SettingsWindow.ReadClipboardText = () => ClipboardText;
            if (!createWindow) return;
            Window = new SettingsWindow(Store, apiKeyTester, SettingsCatalog.Create(["af_heart", "am_michael"]))
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000
            };
            Window.Show();
        }

        public IEnumerable<T> Descendants<T>() where T : DependencyObject => SettingsWindowTests.Descendants<T>(Window);

        public T Control<T>(string automationId) where T : FrameworkElement =>
            SettingsWindowTests.Descendants<T>((DependencyObject?)Dialog ?? Window).Single(control => AutomationProperties.GetAutomationId(control) == automationId);

        /// <summary>The whole row of a setting: the panel that holds its control.</summary>
        public FrameworkElement RowOf(string automationId) =>
            Window.PageContent.Children.OfType<StackPanel>().Single(row => SettingsWindowTests.Descendants<FrameworkElement>(row)
                .Any(control => AutomationProperties.GetAutomationId(control) == automationId));

        /// <summary>Runs what an awaited check posted back to the window.</summary>
        public void PumpDispatcher() =>
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        public void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

        public void Press(UIElement element, Key key) =>
            element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

        public void LoseFocus(UIElement element) =>
            element.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, element, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });

        public void Dispose()
        {
            Window?.Close();
            BackendRoutingPickerRows.StartProcess = originalStartProcess;
            SettingsWindow.PickFolder = originalPickFolder;
            SettingsWindow.ReadClipboardText = originalReadClipboardText;
            Store.Dispose();
            Directory.Delete(configurationFolder, recursive: true);
        }
    }
}
