using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tray;

/// <summary>
/// Builds the tray icon's right-click menu: one submenu per backend picker (radio-style checks
/// kept in sync with the config), Open config file, a config error line when the file couldn't be
/// parsed, and Quit. Mirrors the pickers in the companion panel.
/// </summary>
internal sealed class TrayContextMenu : IDisposable
{
    private readonly ClickyConfigurationStore clickyConfigurationStore;
    private readonly System.Windows.Forms.ToolStripMenuItem startWithWindowsMenuItem = new("Start with Windows");
    private readonly System.Windows.Forms.ToolStripMenuItem instantListeningMenuItem = new("Instant listening (keeps the microphone on)")
    {
        ToolTipText = "Every press records at once. Windows shows the microphone icon the whole time, and Bluetooth headsets switch to call quality."
    };
    private readonly List<(BackendRoutingPickerRow PickerRow, System.Windows.Forms.ToolStripMenuItem OptionItem, BackendPickerOption Option)> backendOptionMenuItems = [];
    private readonly List<(BackendRoutingPickerRow PickerRow, System.Windows.Forms.ToolStripMenuItem Submenu)> pickerSubmenus = [];

    internal const string AskAboutScreenText = "Ask about my screen…";
    internal const string StartMeetingText = "Start meeting notes";

    private readonly System.Windows.Forms.ToolStripMenuItem meetingMenuItem = new(StartMeetingText);
    private readonly System.Windows.Forms.ToolStripMenuItem restartToUpdateMenuItem = new() { Visible = false };

    public System.Windows.Forms.ContextMenuStrip ContextMenuStrip { get; } = new();

    /// <summary>"About Pointling": read-only lines saying whose app this is not, and under which licences it ships.</summary>
    internal static readonly string[] AboutLines =
    [
        "Pointling is an independent open-source app for Windows.",
        "It is not made by, affiliated with or endorsed by Humansongs, Inc. or HeyClicky.",
        "Licence: MIT. Models keep their own licences (see CREDITS.md).",
        "LICENSE, NOTICE and CREDITS.md are in Pointling's install folder.",
    ];

    /// <summary>The meeting item starts a meeting, or brings the running one's window back (stopping is the window's Stop &amp; save).</summary>
    public void SetMeetingRunning(bool isRunning) => meetingMenuItem.Text = isRunning ? "Show meeting notes" : StartMeetingText;

    internal string? MeetingMenuText => meetingMenuItem.Text;

    /// <summary>A downloaded update: the menu's first item restarts Clicky into it (Updates/ClickyUpdater).</summary>
    public void ShowUpdateReady(string version)
    {
        restartToUpdateMenuItem.Text = Updates.ClickyUpdater.DescribeTrayMenuItem(version);
        restartToUpdateMenuItem.Visible = true;
    }

    internal System.Windows.Forms.ToolStripMenuItem RestartToUpdateMenuItem => restartToUpdateMenuItem;

    /// <param name="settingsRequested">Opens the Settings window at a page (null: the first); null leaves the Settings items out.</param>
    /// <param name="guideRequested">Opens the "Show me around" guide; null leaves the item out.</param>
    /// <param name="restartToUpdateRequested">Restarts into a downloaded update; null leaves the item out.</param>
    /// <param name="meetingServiceKeyRequested">
    /// Asks for the key of a meeting service picked without one (the provider is passed); null switches to it anyway.
    /// </param>
    public TrayContextMenu(ClickyConfigurationStore clickyConfigurationStore, Action askAboutScreenRequested, Action testPointingRequested,
        Action speakTestLineRequested, Action saveDebugScreenshotsRequested, Action quitRequested,
        Action showConversationRequested, Action clearConversationHistoryRequested, Action? meetingRequested = null,
        Action<string?>? settingsRequested = null, Action<string>? meetingServiceKeyRequested = null, Action? guideRequested = null,
        Action? restartToUpdateRequested = null)
    {
        this.clickyConfigurationStore = clickyConfigurationStore;
        this.meetingServiceKeyRequested = meetingServiceKeyRequested;
        if (restartToUpdateRequested is not null)
        {
            // Hidden until an update has downloaded (ShowUpdateReady).
            restartToUpdateMenuItem.Click += (_, _) => restartToUpdateRequested();
            ContextMenuStrip.Items.Add(restartToUpdateMenuItem);
        }

        foreach (BackendRoutingPickerRow pickerRow in BackendRoutingPickerRows.All)
        {
            System.Windows.Forms.ToolStripMenuItem pickerSubmenu = new(pickerRow.MenuTitle);
            foreach (BackendPickerOption option in pickerRow.Options)
            {
                System.Windows.Forms.ToolStripMenuItem optionItem = new(option.Label);
                optionItem.Click += (_, _) => ChooseOption(pickerRow, option);
                pickerSubmenu.DropDownItems.Add(optionItem);
                backendOptionMenuItems.Add((pickerRow, optionItem, option));
            }

            if (pickerRow == BackendRoutingPickerRows.MeetingTranscription && settingsRequested is not null)
            {
                pickerSubmenu.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());
                pickerSubmenu.DropDownItems.Add("Keys and models…", image: null, onClick: (_, _) => settingsRequested(Settings.SettingsCatalog.MeetingsPage));
            }

            ContextMenuStrip.Items.Add(pickerSubmenu);
            pickerSubmenus.Add((pickerRow, pickerSubmenu));
        }

        ContextMenuStrip.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        if (clickyConfigurationStore.ConfigurationLoadErrorMessage is not null)
        {
            // Disabled, informational: the panel shows the full message.
            ContextMenuStrip.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Config file has errors — using defaults") { Enabled = false });
        }

        startWithWindowsMenuItem.Click += (_, _) =>
            clickyConfigurationStore.UpdateAndSave(configuration => configuration.StartWithWindows = !configuration.StartWithWindows);
        ContextMenuStrip.Items.Add(startWithWindowsMenuItem);
        instantListeningMenuItem.Click += (_, _) =>
            clickyConfigurationStore.UpdateAndSave(configuration => configuration.Voice.InstantListening = !configuration.Voice.InstantListening);
        ContextMenuStrip.Items.Add(instantListeningMenuItem);
        // The history peek without hovering: opened focused, for the keyboard and Narrator.
        ContextMenuStrip.Items.Add("Show conversation", image: null, onClick: (_, _) => showConversationRequested());
        ContextMenuStrip.Items.Add("Clear conversation history…", image: null, onClick: (_, _) => clearConversationHistoryRequested());
        ContextMenuStrip.Items.Add("Open config file", image: null,
            onClick: (_, _) => BackendRoutingPickerRows.OpenConfigurationFileInEditor(clickyConfigurationStore.ConfigurationFilePath));
        if (settingsRequested is not null) ContextMenuStrip.Items.Add("Settings…", image: null, onClick: (_, _) => settingsRequested(null));
        if (guideRequested is not null) ContextMenuStrip.Items.Add("Show me around…", image: null, onClick: (_, _) => guideRequested());
        if (meetingRequested is not null)
        {
            meetingMenuItem.Click += (_, _) => meetingRequested();
            ContextMenuStrip.Items.Add(meetingMenuItem);
        }
        ContextMenuStrip.Items.Add(AskAboutScreenText, image: null, onClick: (_, _) => askAboutScreenRequested());
        // Debug: flies to known spots on every monitor to check pointing at the user's scaling settings.
        ContextMenuStrip.Items.Add("Test pointing", image: null, onClick: (_, _) => testPointingRequested());
        // Debug: speaks a line with the configured voice, to hear the voice and check that push-to-talk interrupts it.
        ContextMenuStrip.Items.Add("Speak test line", image: null, onClick: (_, _) => speakTestLineRequested());
        // Debug: writes the screenshots the model would see, to check capture, ordering and overlay exclusion.
        ContextMenuStrip.Items.Add("Save debug screenshots", image: null, onClick: (_, _) => saveDebugScreenshotsRequested());
        ContextMenuStrip.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        System.Windows.Forms.ToolStripMenuItem aboutMenuItem = new("About Pointling");
        foreach (string aboutLine in AboutLines)
            aboutMenuItem.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem(aboutLine) { Enabled = false });
        ContextMenuStrip.Items.Add(aboutMenuItem);
        ContextMenuStrip.Items.Add("Quit Pointling", image: null, onClick: (_, _) =>
        {
            Console.WriteLine("shutdown: tray");
            quitRequested();
        });

        // The menu and each submenu are their own popup windows: hidden from screen shares, like Pointling's other windows.
        foreach (System.Windows.Forms.ToolStripDropDown dropDown in
                 (System.Windows.Forms.ToolStripDropDown[])[ContextMenuStrip, .. ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Where(item => item.HasDropDownItems).Select(item => item.DropDown)])
            dropDown.Opened += (_, _) => Overlay.CaptureExclusion.Exclude(dropDown.Handle, "tray menu");

        clickyConfigurationStore.ConfigurationChanged += RefreshCheckMarks;
        RefreshCheckMarks(clickyConfigurationStore.CurrentConfiguration);
    }

    private readonly Action<string>? meetingServiceKeyRequested;

    /// <summary>
    /// Saves the picked option. A meeting service with no saved key asks for the key instead, so a meeting never starts on a
    /// service it can't use; the key dialog switches to the service once the key is saved.
    /// </summary>
    private void ChooseOption(BackendRoutingPickerRow pickerRow, BackendPickerOption option)
    {
        if (pickerRow == BackendRoutingPickerRows.MeetingTranscription && meetingServiceKeyRequested is not null
            && clickyConfigurationStore.CurrentConfiguration.Meeting.Transcription.GetService((string)option.Value!) is { HasKey: false })
        {
            meetingServiceKeyRequested((string)option.Value!);
            return;
        }

        clickyConfigurationStore.UpdateAndSave(configuration => pickerRow.SetSelectedValue(configuration, option.Value));
    }

    private void RefreshCheckMarks(ClickyConfiguration clickyConfiguration)
    {
        startWithWindowsMenuItem.Checked = clickyConfiguration.StartWithWindows;
        foreach ((BackendRoutingPickerRow pickerRow, System.Windows.Forms.ToolStripMenuItem pickerSubmenu) in pickerSubmenus)
        {
            pickerSubmenu.Visible = pickerRow.IsShown(clickyConfiguration);
        }
        instantListeningMenuItem.Checked = clickyConfiguration.Voice.InstantListening;
        string meetingShortcut = clickyConfiguration.Meeting.Shortcut.Trim();
        meetingMenuItem.ShortcutKeyDisplayString = meetingShortcut.Length == 0 ? null : CompanionPanelText.FormatShortcutForDisplay(meetingShortcut).Replace(" + ", "+");
        foreach ((BackendRoutingPickerRow pickerRow, System.Windows.Forms.ToolStripMenuItem optionItem, BackendPickerOption option) in backendOptionMenuItems)
        {
            optionItem.Checked = pickerRow.IsSelected(clickyConfiguration, option);
        }
    }

    public void Dispose()
    {
        clickyConfigurationStore.ConfigurationChanged -= RefreshCheckMarks;
        ContextMenuStrip.Dispose();
    }
}
