using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Settings;

/// <summary>
/// "Add your Deepgram key": opened when a meeting service with no saved key is picked in the tray. Test and save checks the key
/// (when a tester is given), encrypts it, saves it with the model and address, and only then switches meetings to the service,
/// so a meeting can never start on a service without a key. Cancel leaves the old service in place.
/// </summary>
internal sealed class ApiKeyDialog : Window
{
    /// <summary>Where each service hands out keys, for the "Get a key" link.</summary>
    public static readonly IReadOnlyDictionary<string, string> KeyPageUrls = new Dictionary<string, string>
    {
        [MeetingTranscriptionSettings.DeepgramProvider] = "https://console.deepgram.com",
        [MeetingTranscriptionSettings.AssemblyAiProvider] = "https://www.assemblyai.com/dashboard",
        [MeetingTranscriptionSettings.ElevenLabsProvider] = "https://elevenlabs.io/app/settings/api-keys",
        [MeetingTranscriptionSettings.OpenAiCompatibleProvider] = "https://platform.openai.com/api-keys",
        [MeetingTranscriptionSettings.GeminiCompatibleProvider] = "https://aistudio.google.com/apikey"
    };

    private readonly ClickyConfigurationStore configurationStore;
    private readonly string provider;
    private readonly ApiKeyTester? apiKeyTester;

    internal readonly PasswordBox KeyBox;
    internal readonly TextBox ModelBox;
    internal readonly TextBox? BaseUrlBox;
    internal readonly Button TestAndSaveButton;
    internal readonly Button CancelButton;
    internal readonly Hyperlink GetKeyLink;
    internal readonly TextBlock MessageText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };

    /// <summary>Opens the dialog for <paramref name="provider"/> (one of the paid meeting services) and brings it to the front.</summary>
    public static ApiKeyDialog Open(ClickyConfigurationStore configurationStore, string provider, ApiKeyTester? apiKeyTester)
    {
        ApiKeyDialog apiKeyDialog = new(configurationStore, provider, apiKeyTester);
        apiKeyDialog.Show();
        apiKeyDialog.Activate();
        return apiKeyDialog;
    }

    internal ApiKeyDialog(ClickyConfigurationStore configurationStore, string provider, ApiKeyTester? apiKeyTester)
    {
        this.configurationStore = configurationStore;
        this.provider = provider;
        this.apiKeyTester = apiKeyTester;
        string serviceName = MeetingTranscriptionSettings.DisplayName(provider);
        string automationIdPrefix = "ApiKeyDialog.";
        MeetingServiceSettings service = configurationStore.CurrentConfiguration.Meeting.Transcription.GetService(provider)!;

        Title = $"Add your {serviceName} key";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush("DS.Background");
        Foreground = Brush("DS.TextPrimary");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        AutomationProperties.SetAutomationId(this, "ApiKeyDialog");

        StackPanel body = new() { Margin = new Thickness(20) };
        body.Children.Add(new TextBlock { Text = Title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        body.Children.Add(Caption($"Meetings will be transcribed by {serviceName}: your mic and the call are sent to it. " +
            "The key is saved encrypted for your Windows account."));

        GetKeyLink = new Hyperlink(new Run("Get a key")) { Foreground = Brush("DS.AccentText") };
        AutomationProperties.SetAutomationId(GetKeyLink, automationIdPrefix + "GetKey");
        AutomationProperties.SetName(GetKeyLink, $"Get a {serviceName} key");
        GetKeyLink.Click += (_, _) =>
            BackendRoutingPickerRows.StartProcess(new System.Diagnostics.ProcessStartInfo(KeyPageUrls[provider]) { UseShellExecute = true })?.Dispose();
        body.Children.Add(new TextBlock(GetKeyLink) { Margin = new Thickness(0, 8, 0, 0), FontSize = 12 });

        body.Children.Add(FieldLabel("API key"));
        (StackPanel keyRow, KeyBox) = SettingsWindow.MaskedKeyBox(automationIdPrefix + "Key", $"{serviceName} API key");
        body.Children.Add(keyRow);

        body.Children.Add(FieldLabel("Model"));
        ModelBox = SettingsWindow.StyledTextBox(automationIdPrefix + "Model", $"{serviceName} model");
        ModelBox.Text = service.Model;
        body.Children.Add(ModelBox);

        if (provider is MeetingTranscriptionSettings.OpenAiCompatibleProvider or MeetingTranscriptionSettings.GeminiCompatibleProvider)
        {
            body.Children.Add(FieldLabel("Address"));
            BaseUrlBox = SettingsWindow.StyledTextBox(automationIdPrefix + "BaseUrl", $"{serviceName} address");
            BaseUrlBox.Text = service.BaseUrl;
            body.Children.Add(BaseUrlBox);
        }

        AutomationProperties.SetAutomationId(MessageText, automationIdPrefix + "Message");
        AutomationProperties.SetLiveSetting(MessageText, AutomationLiveSetting.Polite);
        body.Children.Add(MessageText);

        TestAndSaveButton = SettingsWindow.CreateButton(apiKeyTester is null ? "Save" : "Test and save", automationIdPrefix + "TestAndSave");
        TestAndSaveButton.IsDefault = true;
        TestAndSaveButton.Click += async (_, _) => await TestAndSaveAsync();
        CancelButton = SettingsWindow.CreateButton("Cancel", automationIdPrefix + "Cancel");
        CancelButton.IsCancel = true;
        CancelButton.Click += (_, _) => Close();
        StackPanel buttonRow = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttonRow.Children.Add(TestAndSaveButton);
        buttonRow.Children.Add(CancelButton);
        body.Children.Add(buttonRow);
        Content = body;
        Loaded += (_, _) => KeyBox.Focus();
    }

    /// <summary>Checks the key (when there is a tester), then saves key, model and address and switches meetings to the service, in one save.</summary>
    internal async Task TestAndSaveAsync()
    {
        string plainKey = KeyBox.Password.Trim();
        if (plainKey.Length == 0)
        {
            SettingsWindow.ShowMessage(MessageText, "Paste your key first.");
            return;
        }

        if (apiKeyTester is { } tester)
        {
            TestAndSaveButton.IsEnabled = false;
            SettingsWindow.ShowMessage(MessageText, "Checking the key…", isError: false);
            // The key goes to the address typed here, not the saved one: a key for one host must never be sent to another.
            ClickyConfiguration checkedConfiguration = ClickyConfigurationStore.ParseConfigurationJson(
                ClickyConfigurationStore.SerializeConfigurationJson(configurationStore.CurrentConfiguration));
            if (BaseUrlBox is { } baseUrlBox) checkedConfiguration.Meeting.Transcription.GetService(provider)!.BaseUrl = baseUrlBox.Text.Trim();
            ApiKeySlot slot = checkedConfiguration.ApiKeySlots()
                .Single(keySlot => keySlot.SettingName == $"meeting.transcription.{ClickyConfiguration.ServicePropertyName(provider)}.apiKey");
            ApiKeyCheckResult checkResult = await SettingsWindow.CheckKeyAsync(tester, slot, plainKey, checkedConfiguration);
            TestAndSaveButton.IsEnabled = true;
            if (!checkResult.Works)
            {
                SettingsWindow.ShowMessage(MessageText, checkResult.Message);
                return;
            }
        }

        string model = ModelBox.Text.Trim();
        string? baseUrl = BaseUrlBox?.Text.Trim();
        try
        {
            configurationStore.UpdateAndSave(configuration =>
            {
                MeetingServiceSettings service = configuration.Meeting.Transcription.GetService(provider)!;
                service.ApiKey = UserSecret.ProtectKey(plainKey);
                service.Model = model;
                service.BaseUrl = baseUrl ?? service.BaseUrl;
                configuration.Meeting.Transcription.Provider = provider;
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SettingsWindow.ShowMessage(MessageText, $"Couldn't save the config file: {exception.Message}");
            return;
        }

        Close();
    }

    private static TextBlock FieldLabel(string text) =>
        new() { Text = text, Margin = new Thickness(0, 14, 0, 4), FontSize = 12, Foreground = Brush("DS.TextSecondary") };

    private static TextBlock Caption(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), FontSize = 12, Foreground = Brush("DS.TextTertiary") };

    private static Brush Brush(string resourceKey) => (Brush)Application.Current.FindResource(resourceKey);
}
