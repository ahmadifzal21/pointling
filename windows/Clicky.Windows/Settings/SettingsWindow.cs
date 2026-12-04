using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Settings;

/// <summary>What a key check found: whether the service took the key, and a line to show.</summary>
internal sealed record ApiKeyCheckResult(bool Works, string Message);

/// <summary>Checks a key against its service, at the address <paramref name="configuration"/> gives, with one cheap authenticated read.</summary>
internal delegate Task<ApiKeyCheckResult> ApiKeyTester(ApiKeySlot slot, string plainKey, ClickyConfiguration configuration, CancellationToken cancellationToken);

/// <summary>
/// Every setting in clicky.config.json on one window: a page list and a search box on the left, the page's settings on the
/// right, built from <see cref="SettingsCatalog"/> with one control per kind. A normal window that takes focus, so text can be
/// typed; only one is open at a time. Toggles and choices save at once, typed values on Enter or when the box loses focus, and a
/// key only through its own Save button, encrypted first. Edits made in the tray or the file show up live.
/// </summary>
internal sealed class SettingsWindow : Window
{
    /// <summary>Opens the folder picker (the starting folder, or null) and returns the chosen folder, or null on Cancel. A test seam.</summary>
    internal static Func<string?, string?> PickFolder = ShowFolderPicker;

    /// <summary>The clipboard's text for Paste. A test seam.</summary>
    internal static Func<string> ReadClipboardText = ReadClipboard;

    private static SettingsWindow? openWindow;

    private readonly ClickyConfigurationStore configurationStore;
    private readonly ApiKeyTester? apiKeyTester;
    private readonly List<SettingRow> settingRows = [];

    internal readonly TextBox SearchBox;
    internal readonly ListBox PageList = new();
    internal readonly StackPanel PageContent = new() { Margin = new Thickness(24, 16, 24, 16) };
    internal readonly Border ConfigurationErrorBanner;
    internal readonly TextBlock ConfigurationErrorText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    /// <summary>One setting on screen: the whole row (hidden when the setting doesn't apply) and how to show the current value.</summary>
    private sealed record SettingRow(SettingDescriptor Setting, FrameworkElement Container, Action<ClickyConfiguration> Refresh);

    /// <summary>Opens the Settings window, or brings the open one to the front, at <paramref name="pageName"/> when given.</summary>
    public static SettingsWindow Open(ClickyConfigurationStore configurationStore, ApiKeyTester? apiKeyTester, string? pageName = null)
    {
        if (openWindow is null)
        {
            openWindow = new SettingsWindow(configurationStore, apiKeyTester,
                SettingsCatalog.Create(SettingsCatalog.ListKokoroVoices(Path.Combine(AppContext.BaseDirectory, "voices")),
                    Meeting.MeetingAudioDevices.ListOptions(configurationStore.CurrentConfiguration.Meeting)));
            openWindow.Show();
        }

        if (pageName is not null) openWindow.ShowPage(pageName);
        openWindow.Activate();
        return openWindow;
    }

    internal SettingsWindow(ClickyConfigurationStore configurationStore, ApiKeyTester? apiKeyTester, IReadOnlyList<SettingDescriptor> settings)
    {
        this.configurationStore = configurationStore;
        this.apiKeyTester = apiKeyTester;
        Title = "Pointling settings";
        Width = 860;
        Height = 640;
        MinWidth = 560;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush("DS.Background");
        Foreground = Brush("DS.TextPrimary");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        AutomationProperties.SetAutomationId(this, "SettingsWindow");

        SearchBox = StyledTextBox("Settings.Search", "Search settings");
        SearchBox.TextChanged += (_, _) => RenderPage();
        PageList.Background = Brush("DS.Surface1");
        PageList.Foreground = Brush("DS.TextSecondary");
        PageList.BorderThickness = new Thickness(0);
        PageList.FontSize = 13;
        AutomationProperties.SetAutomationId(PageList, "Settings.Pages");
        AutomationProperties.SetName(PageList, "Settings pages");
        foreach (string pageName in SettingsCatalog.Pages)
        {
            ListBoxItem pageItem = new() { Content = pageName, Padding = new Thickness(10, 6, 10, 6) };
            AutomationProperties.SetAutomationId(pageItem, "Settings.Page." + pageName);
            PageList.Items.Add(pageItem);
        }
        PageList.SelectionChanged += (_, _) =>
        {
            SearchBox.Text = "";
            RenderPage();
        };

        foreach (SettingDescriptor setting in settings) settingRows.Add(BuildRow(setting));

        StackPanel sidebar = new() { Width = 210, Background = Brush("DS.Surface1") };
        sidebar.Children.Add(new TextBlock { Text = "Search", Margin = new Thickness(12, 14, 12, 4), FontSize = 11, Foreground = Brush("DS.TextTertiary") });
        SearchBox.Margin = new Thickness(12, 0, 12, 12);
        sidebar.Children.Add(SearchBox);
        sidebar.Children.Add(PageList);

        ConfigurationErrorText.Foreground = Brush("DS.Warning");
        ConfigurationErrorBanner = new Border
        {
            Margin = new Thickness(24, 16, 24, 0),
            Padding = new Thickness(10, 8, 10, 8),
            BorderBrush = Brush("DS.Warning"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = ConfigurationErrorText
        };
        AutomationProperties.SetAutomationId(ConfigurationErrorBanner, "Settings.ConfigurationError");

        Button openConfigurationFileButton = CreateButton("Open config file", "Settings.OpenConfigFile");
        openConfigurationFileButton.Margin = new Thickness(20, 8, 20, 12);
        openConfigurationFileButton.HorizontalAlignment = HorizontalAlignment.Left;
        openConfigurationFileButton.Click += (_, _) => BackendRoutingPickerRows.OpenConfigurationFileInEditor(configurationStore.ConfigurationFilePath);

        DockPanel layout = new();
        DockPanel.SetDock(sidebar, Dock.Left);
        DockPanel.SetDock(ConfigurationErrorBanner, Dock.Top);
        DockPanel.SetDock(openConfigurationFileButton, Dock.Bottom);
        layout.Children.Add(sidebar);
        layout.Children.Add(ConfigurationErrorBanner);
        layout.Children.Add(openConfigurationFileButton);
        layout.Children.Add(new ScrollViewer { Content = PageContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        Content = layout;

        configurationStore.ConfigurationChanged += ApplyConfiguration;
        Closed += (_, _) =>
        {
            configurationStore.ConfigurationChanged -= ApplyConfiguration;
            if (openWindow == this) openWindow = null;
        };
        ApplyConfiguration(configurationStore.CurrentConfiguration);
        PageList.SelectedIndex = 0;
    }

    /// <summary>Shows one page of settings (and clears the search).</summary>
    public void ShowPage(string pageName) => PageList.SelectedIndex = SettingsCatalog.Pages.ToList().IndexOf(pageName);

    /// <summary>The selected page grouped by section, or with search text, every setting whose label matches, grouped by page.</summary>
    private void RenderPage()
    {
        PageContent.Children.Clear();
        string searchText = SearchBox.Text.Trim();
        bool isSearching = searchText.Length > 0;
        IEnumerable<SettingRow> shownRows = isSearching
            ? settingRows.Where(row => row.Setting.Label.Contains(searchText, StringComparison.OrdinalIgnoreCase))
            : settingRows.Where(row => row.Setting.Page == SettingsCatalog.Pages[Math.Max(PageList.SelectedIndex, 0)]);
        string? lastHeading = null;
        foreach (SettingRow row in shownRows)
        {
            string heading = isSearching ? row.Setting.Page : row.Setting.Section;
            if (heading != lastHeading)
            {
                PageContent.Children.Add(new TextBlock
                {
                    Text = heading.ToUpperInvariant(),
                    Margin = new Thickness(0, lastHeading is null ? 0 : 18, 0, 8),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brush("DS.TextTertiary")
                });
                lastHeading = heading;
            }
            PageContent.Children.Add(row.Container);
        }

        if (lastHeading is null) PageContent.Children.Add(new TextBlock { Text = "No setting matches.", Foreground = Brush("DS.TextSecondary") });
    }

    private void ApplyConfiguration(ClickyConfiguration configuration)
    {
        foreach (SettingRow row in settingRows) row.Refresh(configuration);
        ConfigurationErrorText.Text = configurationStore.ConfigurationLoadErrorMessage is { } configurationLoadErrorMessage
            ? $"clicky.config.json couldn't be read, so Pointling is using defaults and won't save changes until it's fixed.\n{configurationLoadErrorMessage}"
            : "";
        ConfigurationErrorBanner.Visibility = ConfigurationErrorText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private SettingRow BuildRow(SettingDescriptor setting)
    {
        TextBlock messageText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(messageText, setting.AutomationId + ".Message");
        AutomationProperties.SetLiveSetting(messageText, AutomationLiveSetting.Polite);
        (FrameworkElement editor, Action<ClickyConfiguration> refreshEditor) = setting.Kind switch
        {
            SettingKind.Toggle => ToggleEditor(setting, messageText),
            SettingKind.Choice => ChoiceEditor(setting, messageText),
            SettingKind.Key => KeyEditor(setting, messageText),
            SettingKind.ReadOnly => ReadOnlyEditor(setting),
            _ => TextEditor(setting, messageText)
        };

        StackPanel container = new() { Margin = new Thickness(0, 0, 0, 14) };
        container.Children.Add(new TextBlock { Text = setting.Label, FontSize = 13, FontWeight = FontWeights.Medium, Foreground = Brush("DS.TextPrimary") });
        container.Children.Add(new TextBlock
        {
            Text = setting.Help,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 6),
            Foreground = Brush("DS.TextTertiary")
        });
        editor.HorizontalAlignment = HorizontalAlignment.Left;
        container.Children.Add(editor);
        TextBlock noteText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 6, 0, 0), Foreground = Brush("DS.TextSecondary") };
        AutomationProperties.SetAutomationId(noteText, setting.AutomationId + ".Note");
        if (setting.Note is not null) container.Children.Add(noteText);
        container.Children.Add(messageText);

        return new SettingRow(setting, container, configuration =>
        {
            refreshEditor(configuration);
            container.Visibility = setting.IsShown(configuration) ? Visibility.Visible : Visibility.Collapsed;
            noteText.Text = setting.Note?.Invoke(configuration) ?? "";
        });
    }

    /// <summary>Saves one setting; an unwritable config file shows under the setting instead of crashing Clicky.</summary>
    /// <returns>True when the file was written (or the change is held in memory because the file has errors).</returns>
    private bool TrySave(SettingDescriptor setting, object? value, TextBlock messageText)
    {
        try
        {
            configurationStore.UpdateAndSave(configuration => setting.Set(configuration, value));
            ShowMessage(messageText, null);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowMessage(messageText, $"Couldn't save the config file: {exception.Message}");
            return false;
        }
    }

    internal static void ShowMessage(TextBlock messageText, string? message, bool isError = true)
    {
        messageText.Text = message ?? "";
        messageText.Foreground = Brush(isError ? "DS.Warning" : "DS.TextSecondary");
        messageText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private (FrameworkElement, Action<ClickyConfiguration>) ToggleEditor(SettingDescriptor setting, TextBlock messageText)
    {
        ToggleButton toggle = new() { Style = (Style)FindResource("DS.ToggleSwitch"), FocusVisualStyle = FocusRing() };
        SetAccessibleNames(toggle, setting);
        // Checked/Unchecked, not Click: UI Automation's Toggle flips IsChecked without raising Click. Refresh sets IsChecked too,
        // so save only when the switch disagrees with the settings.
        void HandleToggleChanged(object sender, RoutedEventArgs routedEventArgs)
        {
            bool isOn = toggle.IsChecked == true;
            if (!Equals(setting.Get(configurationStore.CurrentConfiguration), isOn)) TrySave(setting, isOn, messageText);
        }
        toggle.Checked += HandleToggleChanged;
        toggle.Unchecked += HandleToggleChanged;
        return (toggle, configuration => toggle.IsChecked = (bool)setting.Get(configuration)!);
    }

    private (FrameworkElement, Action<ClickyConfiguration>) ChoiceEditor(SettingDescriptor setting, TextBlock messageText)
    {
        ComboBox comboBox = new() { MinWidth = 240 };
        SetAccessibleNames(comboBox, setting);
        foreach (SettingChoice choice in setting.Choices) comboBox.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice });
        bool isRefreshing = false;
        comboBox.SelectionChanged += (_, _) =>
        {
            if (isRefreshing) return;
            TrySave(setting, ((SettingChoice)((ComboBoxItem)comboBox.SelectedItem).Tag).Value, messageText);
        };
        return (comboBox, configuration =>
        {
            object? currentValue = setting.Get(configuration);
            ComboBoxItem? currentItem = comboBox.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(((SettingChoice)item.Tag).Value, currentValue));
            if (currentItem is null)
            {
                // A value typed into the file that isn't one of the choices still shows, so nothing is lost by opening Settings.
                string currentText = setting.FormatText(currentValue);
                currentItem = new ComboBoxItem { Content = currentText, Tag = new SettingChoice(currentText, currentValue) };
                comboBox.Items.Add(currentItem);
            }
            isRefreshing = true;
            comboBox.SelectedItem = currentItem;
            isRefreshing = false;
        });
    }

    /// <summary>Number, text, shortcut and folder settings: a box saved on Enter or when it loses focus, if the value is valid.</summary>
    private (FrameworkElement, Action<ClickyConfiguration>) TextEditor(SettingDescriptor setting, TextBlock messageText)
    {
        TextBox textBox = StyledTextBox(setting.AutomationId, setting.Label);
        textBox.Width = setting.Kind == SettingKind.Number ? 120 : 420;
        // The text last shown from the settings. A box whose text differs holds the user's unsaved typing, which a change made
        // elsewhere (the tray, the file) must not overwrite.
        string shownText = "";
        void ShowSavedValue()
        {
            shownText = setting.FormatText(setting.Get(configurationStore.CurrentConfiguration));
            textBox.Text = shownText;
        }
        void Commit()
        {
            if (setting.TryParseText(textBox.Text, out object? value) is { } errorMessage)
            {
                ShowMessage(messageText, errorMessage);
                return;
            }
            if (setting.FormatText(setting.Get(configurationStore.CurrentConfiguration)) == setting.FormatText(value)) ShowMessage(messageText, null);
            else if (!TrySave(setting, value, messageText)) return;
            ShowSavedValue();
        }
        // handledEventsToo: the text box's own key handling must not swallow Enter before it saves.
        textBox.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, keyEventArgs) =>
        {
            if (keyEventArgs.Key == Key.Enter) Commit();
        }), handledEventsToo: true);
        textBox.LostKeyboardFocus += (_, _) => Commit();
        void Refresh(ClickyConfiguration configuration)
        {
            if (textBox.Text == shownText) ShowSavedValue();
        }
        if (setting.Kind != SettingKind.Folder) return (textBox, Refresh);

        Button browseButton = CreateButton("Browse…", setting.AutomationId + ".Browse");
        AutomationProperties.SetName(browseButton, "Browse for " + setting.Label);
        browseButton.Margin = new Thickness(8, 0, 0, 0);
        browseButton.Click += (_, _) =>
        {
            if (PickFolder(textBox.Text.Length > 0 ? Environment.ExpandEnvironmentVariables(textBox.Text) : null) is not { } chosenFolder) return;
            textBox.Text = chosenFolder;
            Commit();
        };
        StackPanel folderRow = new() { Orientation = Orientation.Horizontal };
        folderRow.Children.Add(textBox);
        folderRow.Children.Add(browseButton);
        return (folderRow, Refresh);
    }

    private (FrameworkElement, Action<ClickyConfiguration>) ReadOnlyEditor(SettingDescriptor setting)
    {
        TextBlock valueText = new() { FontSize = 13, Foreground = Brush("DS.TextSecondary"), Focusable = true };
        SetAccessibleNames(valueText, setting);
        return (valueText, configuration => valueText.Text = setting.Get(configuration) is { } value ? setting.FormatText(value) : "Not set");
    }

    /// <summary>A masked key box with Paste, Save, Remove and (when a tester is given) Test. A saved key is never shown, only "Saved".</summary>
    private (FrameworkElement, Action<ClickyConfiguration>) KeyEditor(SettingDescriptor setting, TextBlock messageText)
    {
        (StackPanel keyRow, PasswordBox keyBox) = MaskedKeyBox(setting.AutomationId, setting.Label);
        Button saveButton = CreateButton("Save", setting.AutomationId + ".Save");
        Button removeButton = CreateButton("Remove", setting.AutomationId + ".Remove");
        TextBlock savedText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), FontSize = 12, Foreground = Brush("DS.TextSecondary") };
        AutomationProperties.SetAutomationId(savedText, setting.AutomationId + ".Status");
        AutomationProperties.SetName(saveButton, "Save " + setting.Label);
        AutomationProperties.SetName(removeButton, "Remove " + setting.Label);

        saveButton.Click += (_, _) =>
        {
            string plainKey = keyBox.Password.Trim();
            if (plainKey.Length == 0)
            {
                ShowMessage(messageText, "Paste or type a key first.");
                return;
            }
            if (!TrySave(setting, UserSecret.ProtectKey(plainKey), messageText)) return;
            keyBox.Clear();
            ShowMessage(messageText, "Key saved.", isError: false);
        };
        removeButton.Click += (_, _) => TrySave(setting, "", messageText);
        keyRow.Children.Add(saveButton);
        keyRow.Children.Add(removeButton);

        if (apiKeyTester is { } tester)
        {
            Button testButton = CreateButton("Test", setting.AutomationId + ".Test");
            AutomationProperties.SetName(testButton, "Test " + setting.Label);
            testButton.Click += async (_, _) =>
            {
                string plainKey = keyBox.Password.Trim();
                try
                {
                    if (plainKey.Length == 0) plainKey = UserSecret.RevealKey((string?)setting.Get(configurationStore.CurrentConfiguration), setting.JsonPath);
                }
                catch (InvalidOperationException exception)
                {
                    ShowMessage(messageText, exception.Message);
                    return;
                }
                if (plainKey.Length == 0 && setting.JsonPath != ApiKeyCheck.ModelCheckedSettingName) // A local answering server needs no key.
                {
                    ShowMessage(messageText, "There is no key to test.");
                    return;
                }
                testButton.IsEnabled = false;
                ShowMessage(messageText, "Checking the key…", isError: false);
                ApiKeyCheckResult checkResult = await CheckKeyAsync(tester, setting.KeySlotIn(configurationStore.CurrentConfiguration), plainKey, configurationStore.CurrentConfiguration);
                testButton.IsEnabled = true;
                ShowMessage(messageText, checkResult.Message, isError: !checkResult.Works);
            };
            keyRow.Children.Add(testButton);
        }
        keyRow.Children.Add(savedText);

        return (keyRow, configuration =>
        {
            bool hasKey = !string.IsNullOrWhiteSpace((string?)setting.Get(configuration));
            savedText.Text = hasKey ? "Saved" : "No key saved";
            removeButton.IsEnabled = hasKey;
        });
    }

    /// <summary>Runs a key check; a tester that throws shows a plain line (never the exception text, which could echo the key).</summary>
    internal static async Task<ApiKeyCheckResult> CheckKeyAsync(ApiKeyTester apiKeyTester, ApiKeySlot slot, string plainKey, ClickyConfiguration configuration)
    {
        try
        {
            return await apiKeyTester(slot, plainKey, configuration, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Key check for {slot.SettingName} failed: {exception.GetType().Name}");
            return new ApiKeyCheckResult(false, "Couldn't check the key.");
        }
    }

    // ---- Shared controls (the key dialog uses them too) ----

    /// <summary>A password box that hides the key, with a Paste button beside it.</summary>
    internal static (StackPanel KeyRow, PasswordBox KeyBox) MaskedKeyBox(string automationId, string accessibleName)
    {
        PasswordBox keyBox = new()
        {
            Width = 300,
            Padding = new Thickness(6, 4, 6, 4),
            Background = Brush("DS.Surface2"),
            Foreground = Brush("DS.TextPrimary"),
            BorderBrush = Brush("DS.BorderStrong"),
            CaretBrush = Brush("DS.TextPrimary")
        };
        AutomationProperties.SetAutomationId(keyBox, automationId);
        AutomationProperties.SetName(keyBox, accessibleName);
        Button pasteButton = CreateButton("Paste", automationId + ".Paste");
        AutomationProperties.SetName(pasteButton, "Paste " + accessibleName);
        pasteButton.Click += (_, _) => keyBox.Password = ReadClipboardText().Trim();
        StackPanel keyRow = new() { Orientation = Orientation.Horizontal };
        keyRow.Children.Add(keyBox);
        keyRow.Children.Add(pasteButton);
        return (keyRow, keyBox);
    }

    internal static TextBox StyledTextBox(string automationId, string accessibleName)
    {
        TextBox textBox = new()
        {
            Padding = new Thickness(6, 4, 6, 4),
            Background = Brush("DS.Surface2"),
            Foreground = Brush("DS.TextPrimary"),
            BorderBrush = Brush("DS.BorderStrong"),
            CaretBrush = Brush("DS.TextPrimary")
        };
        AutomationProperties.SetAutomationId(textBox, automationId);
        AutomationProperties.SetName(textBox, accessibleName);
        return textBox;
    }

    internal static Button CreateButton(string text, string automationId)
    {
        Button button = new()
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("DS.PanelButton"),
            Background = Brush("DS.Surface3"),
            Margin = new Thickness(6, 0, 0, 0),
            FocusVisualStyle = FocusRing()
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, text);
        return button;
    }

    /// <summary>The design system's buttons draw no focus; the Settings window is keyboard-driven, so it draws a blue ring.</summary>
    private static Style FocusRing()
    {
        FrameworkElementFactory ring = new(typeof(System.Windows.Shapes.Rectangle));
        ring.SetValue(System.Windows.Shapes.Shape.StrokeProperty, Brush("DS.Blue400"));
        ring.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 2.0);
        ring.SetValue(System.Windows.Shapes.Rectangle.RadiusXProperty, 6.0);
        ring.SetValue(System.Windows.Shapes.Rectangle.RadiusYProperty, 6.0);
        Style focusRing = new(typeof(Control));
        focusRing.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Control)) { VisualTree = ring }));
        return focusRing;
    }

    private static void SetAccessibleNames(FrameworkElement control, SettingDescriptor setting)
    {
        AutomationProperties.SetAutomationId(control, setting.AutomationId);
        AutomationProperties.SetName(control, setting.Label);
        AutomationProperties.SetHelpText(control, setting.Help);
    }

    private static Brush Brush(string resourceKey) => (Brush)Application.Current.FindResource(resourceKey);

    [ExcludeFromCodeCoverage(Justification = "Shows the real Windows folder picker; tests replace PickFolder.")]
    private static string? ShowFolderPicker(string? initialFolder)
    {
        Microsoft.Win32.OpenFolderDialog folderDialog = new() { InitialDirectory = initialFolder ?? "" };
        return folderDialog.ShowDialog() == true ? folderDialog.FolderName : null;
    }

    [ExcludeFromCodeCoverage(Justification = "Reads the real clipboard, which another app may hold open; tests replace ReadClipboardText.")]
    private static string ReadClipboard()
    {
        try
        {
            return Clipboard.GetText();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return "";
        }
    }
}
