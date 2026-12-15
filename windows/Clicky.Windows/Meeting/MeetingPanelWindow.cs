using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Meeting;

/// <summary>What the panel's buttons and hotkey do; the meeting controller supplies them.</summary>
/// <param name="SetPeopleCount">How many people are on the call, you included; 0 for "Auto" (not known).</param>
/// <param name="SetMicTranscribed">Whether what the user's microphone hears is transcribed (the panel's "My mic" switch).</param>
/// <param name="TranscriberChoices">What can hear the meeting, listed when the user clicks the source line.</param>
/// <param name="ChooseTranscriber">A pick from that list.</param>
/// <param name="ListDevices">The microphones and outputs the Devices menu offers, microphones first, chosen ones marked.</param>
/// <param name="ChooseDevice">A device picked in the Devices menu.</param>
/// <param name="CorrectSpeakers">What the other side's speaker labels offer when clicked; without it they are plain text.</param>
/// <param name="ChooseFolder">The folder picked for this meeting: its documents are read, and the notes are saved there.</param>
internal sealed record MeetingPanelActions(Action AnswerNow, Action SearchWeb, Action<bool> SetAutoAnswer, Action Stop,
    Func<string, bool> CopyText, Action<string> OpenFile, Action<int>? SetPeopleCount = null, Action<bool>? SetMicTranscribed = null,
    Func<IReadOnlyList<MeetingTranscriberChoice>>? TranscriberChoices = null, Action<MeetingTranscriberChoice>? ChooseTranscriber = null,
    MeetingSpeakerCorrections? CorrectSpeakers = null, Func<IReadOnlyList<MeetingDeviceOption>>? ListDevices = null,
    Action<MeetingDeviceOption>? ChooseDevice = null, Action<string>? ChooseFolder = null, Action<bool>? SetScreenIncluded = null);

/// <summary>The speaker corrections for a shown line, by its <see cref="MeetingLine.Id"/>.</summary>
/// <param name="OtherSpeakers">The "Same person as…" choices: the other speakers heard so far (number and shown label), most recent first.</param>
/// <param name="SameSpeakerAs">Merges the line's speaker into the chosen speaker number.</param>
/// <param name="SomeoneElse">Makes the line a new speaker's.</param>
internal sealed record MeetingSpeakerCorrections(
    Func<int, IReadOnlyList<(int Speaker, string Label)>> OtherSpeakers, Action<int, int> SameSpeakerAs, Action<int> SomeoneElse);

/// <summary>
/// The meeting's small always-on-top panel: suggested answers (newest first), the last few transcript lines, and the
/// controls. Like Clicky's other windows it never takes focus from the call and is left out of screen shares, so the other
/// side can't see it when the user presents. Ctrl+Shift+Space asks for an answer while it is open (ctrl+alt is push-to-talk).
/// </summary>
internal sealed class MeetingPanelWindow : Window
{
    /// <summary>
    /// Said or pasted into the meeting chat at the start: Clicky joins no call, so the other side gets no notice otherwise. It
    /// says where the audio goes when a cloud service hears the call, and that names are read when they are.
    /// </summary>
    public static string ConsentNoteFor(string? cloudServiceName, bool readsNames) =>
        "Heads-up: I'm using an AI note-taker on my computer to transcribe this call for my notes" +
        (readsNames ? ", and it reads the names shown in the meeting. " : ". ") +
        (cloudServiceName is null ? "No audio is recorded." : $"The audio is sent to {cloudServiceName} to be transcribed and isn't recorded.") +
        " Tell me if you'd rather I turn it off.";

    /// <summary>Whether this meeting reads names from the meeting window; set before the panel shows.</summary>
    public bool ReadsNames { get; set; } = true;

    /// <summary>The paid service hearing this meeting, or null when it is transcribed on this PC; set before the panel shows.</summary>
    public string? CloudServiceName { get; set; }

    internal const int ShownSuggestionCount = 3;
    internal const int ShownLineCount = 6;
    internal const int HotkeyId = 0x4D45; // "ME"
    private const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000, VirtualKeySpace = 0x20;
    private const int WmHotkey = 0x0312;
    private const int WmSysCommand = 0x0112;
    private const int ScClose = 0xF060;

    // Frozen: shared statics must be usable from any UI thread.
    private static readonly Brush Ink = Frozen(new SolidColorBrush(ScreenDrawingLayer.InkColor));
    private static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xEC, 0xEE, 0xED)));
    private static readonly Brush QuietText = Frozen(new SolidColorBrush(Color.FromRgb(0xA4, 0xAA, 0xA7)));
    private static readonly Brush HoverWash = Frozen(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush RecordingRed = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0x6D, 0x6D)));

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private readonly MeetingPanelActions actions;
    private readonly Func<IntPtr, bool> registerHotkey;
    private readonly Action<IntPtr> unregisterHotkey;
    private readonly Action<IntPtr, bool> setTaskbarButtonFlashing;
    private readonly List<MeetingSuggestion> suggestions = [];
    private readonly List<MeetingLine> lines = [];
    private readonly StackPanel suggestionList = new();
    private readonly StackPanel transcriptList = new();
    private readonly TextBlock statusText = new() { Foreground = QuietText, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock elapsedText = new() { Foreground = QuietText, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    /// <summary>The most people the − / + buttons go to.</summary>
    internal const int MaximumPeopleCount = 50;

    private readonly TextBlock peopleText = new() { Foreground = TextBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
    private int peopleCount;
    private readonly TextBlock liveText = new()
    {
        Foreground = QuietText, FontSize = 12, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 2, 0, 0)
    };
    private readonly TextBlock sourceText = new() { Foreground = QuietText, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button stopButton;
    private readonly Button closeButton;
    private readonly WrapPanel closeQuestionRow = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock closeQuestionText = new() { Foreground = TextBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) };
    private readonly Button closeConfirmButton;
    private readonly Button closeDismissButton;
    /// <summary>Never cleared: after a failed save the window can only be saving, failed again or saved, and ✕ checks saved first.</summary>
    private bool saveFailed;
    private readonly ToggleButton micToggle;
    private bool micMutedInCall;
    private readonly ToggleButton screenToggle;
    private bool isSharing;
    /// <summary>The user flipped "My screen" this meeting: sharing no longer moves it, so a choice isn't undone by the next reading.</summary>
    private bool screenChosenByUser;
    private bool screenFollowingCall;
    private readonly Button answerButton;
    private readonly Button searchButton;
    private readonly Button devicesButton;
    private readonly Button folderButton;
    private readonly StackPanel folderBrowser = new() { Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock folderPathText = new() { Foreground = TextBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel folderList = new();
    private readonly Button useFolderButton;
    /// <summary>The folder the list shows; null at the top, where the drives and the usual folders are listed.</summary>
    private string? browsedFolder;
    private readonly TextBlock heardOnText = new() { Foreground = QuietText, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private IntPtr handle;
    private bool isHotkeyRegistered;

    public MeetingPanelWindow(MeetingPanelActions actions) : this(actions, RegisterAnswerHotkey, UnregisterAnswerHotkey, SetTaskbarButtonFlashing)
    {
    }

    /// <summary>Takes the hotkey and taskbar-flash calls so tests don't claim ctrl+shift+space or flash a real button.</summary>
    internal MeetingPanelWindow(MeetingPanelActions actions, Func<IntPtr, bool> registerHotkey, Action<IntPtr> unregisterHotkey, Action<IntPtr, bool> setTaskbarButtonFlashing)
    {
        this.actions = actions;
        this.registerHotkey = registerHotkey;
        this.unregisterHotkey = unregisterHotkey;
        this.setTaskbarButtonFlashing = setTaskbarButtonFlashing;
        Title = "Pointling meeting notes";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = true; // Its taskbar button is how the window comes back after –.
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = 400;

        TextBlock title = new() { Text = "● Meeting notes", Foreground = RecordingRed, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        stopButton = PanelButton("Stop & save", StopOrOpenNotes);
        // Transparent rather than none: the empty middle drags the window like the title does.
        DockPanel header = new() { LastChildFill = false, Cursor = Cursors.SizeAll, Background = Brushes.Transparent };
        header.Children.Add(title);
        header.Children.Add(elapsedText);
        closeButton = HeaderGlyphButton("\uE8BB", "Close meeting notes", RecordingRed, CloseOrAsk);
        DockPanel.SetDock(closeButton, Dock.Right);
        header.Children.Add(closeButton);
        Button minimizeButton = HeaderGlyphButton("\uE921", "Minimize meeting notes", TextBrush, () => WindowState = WindowState.Minimized);
        DockPanel.SetDock(minimizeButton, Dock.Right);
        header.Children.Add(minimizeButton);
        DockPanel.SetDock(stopButton, Dock.Right);
        header.Children.Add(stopButton);
        header.MouseLeftButtonDown += (_, _) => DragMove();
        // The answers get their words only when ✕ asks: the guide tags whatever reads "Stop & save" when the meeting starts.
        closeConfirmButton = PanelButton("", () => { if (saveFailed) Close(); else StopOrOpenNotes(); });
        closeConfirmButton.Margin = new Thickness(0, 0, 8, 0);
        closeDismissButton = PanelButton("", () => closeQuestionRow.Visibility = Visibility.Collapsed);
        closeQuestionRow.Children.Add(closeQuestionText);
        // One piece, so a row too narrow for the question and both answers wraps the answers together.
        closeQuestionRow.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Children = { closeConfirmButton, closeDismissButton } });

        Button consentButton = PanelButton("Copy consent note", () => { });
        consentButton.Click += (_, _) => { if (actions.CopyText(ConsentNoteFor(CloudServiceName, ReadsNames))) SetStatus("Consent note copied: paste it in the meeting chat."); };
        answerButton = PanelButton("Answer now (Ctrl+Shift+Space)", actions.AnswerNow);
        searchButton = PanelButton("Search web", actions.SearchWeb);
        ToggleButton autoToggle = new()
        {
            Content = "Auto answers: on", IsChecked = true, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4),
            Foreground = Brushes.White, Background = Ink, BorderThickness = new Thickness(0), Cursor = Cursors.Hand
        };
        autoToggle.Checked += (_, _) => { autoToggle.Content = "Auto answers: on"; actions.SetAutoAnswer(true); };
        autoToggle.Unchecked += (_, _) => { autoToggle.Content = "Auto answers: off"; actions.SetAutoAnswer(false); };
        micToggle = new ToggleButton
        {
            IsChecked = true, Padding = new Thickness(10, 4, 10, 4), Foreground = Brushes.White, Background = Ink, BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand, ToolTip = "Off: nothing your microphone hears is transcribed. Pointling also leaves it out while you're muted in the call."
        };
        micToggle.Checked += (_, _) => { actions.SetMicTranscribed?.Invoke(true); ShowMicState(); };
        micToggle.Unchecked += (_, _) => { actions.SetMicTranscribed?.Invoke(false); ShowMicState(); };
        ShowMicState();
        screenToggle = new ToggleButton
        {
            IsChecked = false, Padding = new Thickness(10, 4, 10, 4), Foreground = Brushes.White, Background = Ink, BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "On: each answer also sees a screenshot of your screens, so it can explain what you're showing. Turns on by itself while you share your screen in the call, if Read names is on in Settings, until you flip it yourself."
        };
        screenToggle.Checked += (_, _) => ScreenSwitched(true);
        screenToggle.Unchecked += (_, _) => ScreenSwitched(false);
        ShowScreenState();
        Button fewerPeople = PanelButton("−", () => ChangePeopleCount(peopleCount <= 2 ? 0 : peopleCount - 1));
        Button morePeople = PanelButton("+", () => ChangePeopleCount(peopleCount == 0 ? 2 : Math.Min(peopleCount + 1, MaximumPeopleCount)));
        AutomationProperties.SetName(fewerPeople, "Fewer people on the call");
        AutomationProperties.SetName(morePeople, "More people on the call");
        fewerPeople.Margin = morePeople.Margin = new Thickness(0, 0, 4, 0);
        StackPanel people = new() { Orientation = Orientation.Horizontal, ToolTip = "People on the call, you included. Auto works it out; press + when someone joins." };
        people.Children.Add(peopleText);
        people.Children.Add(fewerPeople);
        people.Children.Add(morePeople);
        SetPeopleCount(0);
        devicesButton = PanelButton("Devices", OpenDeviceMenu);
        devicesButton.ToolTip = "The microphone and the output the meeting is heard from.";
        AutomationProperties.SetName(devicesButton, "Choose the meeting's microphone and output");
        StackPanel devices = new() { Orientation = Orientation.Horizontal };
        devices.Children.Add(devicesButton);
        devices.Children.Add(heardOnText);
        folderButton = PanelButton("Folder", ToggleFolderBrowser);
        folderButton.ToolTip = "The folder this meeting reads its documents from (md, docx, html, pdf, pptx, txt). The notes are saved there too.";
        AutomationProperties.SetName(folderButton, "Choose this meeting's documents folder");
        useFolderButton = PanelButton("Use this folder", UseBrowsedFolder);
        useFolderButton.Margin = new Thickness(0, 0, 8, 0);
        folderBrowser.Children.Add(folderPathText);
        // In the panel itself, not a Windows dialog: the panel is left out of screen shares, a dialog would show in them.
        folderBrowser.Children.Add(new ScrollViewer { MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 6), Content = folderList });
        folderBrowser.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { useFolderButton, PanelButton("Cancel", () => folderBrowser.Visibility = Visibility.Collapsed) }
        });
        WrapPanel controls = new() { Margin = new Thickness(0, 10, 0, 0) };
        foreach (UIElement control in new UIElement[] { answerButton, searchButton, autoToggle, micToggle, screenToggle, consentButton, people, devices, folderButton })
        {
            if (control is FrameworkElement element) element.Margin = new Thickness(0, 0, 8, 6);
            controls.Children.Add(control);
        }

        StackPanel content = new();
        content.Children.Add(header);
        content.Children.Add(closeQuestionRow);
        content.Children.Add(SourceButton()); // Its own row: beside the title, a long source line squeezed Stop & save to nothing.
        content.Children.Add(controls);
        content.Children.Add(folderBrowser);
        content.Children.Add(suggestionList);
        content.Children.Add(new TextBlock { Text = "Transcript", Foreground = QuietText, FontSize = 11, Margin = new Thickness(0, 10, 0, 2) });
        content.Children.Add(transcriptList);
        content.Children.Add(liveText);
        content.Children.Add(statusText);
        SetStatus("Starting… Paste the consent note in the meeting chat.");

        Content = new Border
        {
            Margin = new Thickness(16), // Room for the shadow.
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x17, 0x19, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, ScreenDrawingLayer.InkColor.R, ScreenDrawingLayer.InkColor.G, ScreenDrawingLayer.InkColor.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12),
            Child = content,
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.4, BlurRadius = 24, ShadowDepth = 6, Direction = 270 }
        };
        Loaded += (_, _) =>
        {
            Rect workArea = SystemParameters.WorkArea;
            Left = workArea.Right - ActualWidth - 8;
            Top = workArea.Top + 8;
        };
    }

    private static Button PanelButton(string text, Action onClick)
    {
        Button button = new()
        {
            Content = text,
            Padding = new Thickness(10, 4, 10, 4),
            Foreground = Brushes.White,
            Background = Ink,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Button HeaderGlyphButton(string glyph, string name, Brush hoverForeground, Action onClick)
    {
        FrameworkElementFactory content = new(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        FrameworkElementFactory chrome = new(typeof(Border));
        chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        chrome.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        chrome.AppendChild(content);
        Trigger hover = new() { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(BackgroundProperty, HoverWash));
        hover.Setters.Add(new Setter(ForegroundProperty, hoverForeground));
        Trigger disabled = new() { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, 0.4));
        // The resting colours come from a style: a value set on the button would outrank the template's hover setters.
        Style restingColours = new(typeof(Button));
        restingColours.Setters.Add(new Setter(ForegroundProperty, QuietText));
        restingColours.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        Button button = new()
        {
            Content = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10,
            Width = 28,
            Margin = new Thickness(4, 0, 0, 0),
            Style = restingColours,
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = name,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = chrome, Triggers = { hover, disabled } }
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => onClick();
        return button;
    }

    internal IReadOnlyList<MeetingSuggestion> ShownSuggestions => suggestions;
    internal IReadOnlyList<MeetingLine> ShownLines => lines;
    internal string Status => statusText.Text;
    internal bool IsHotkeyRegistered => isHotkeyRegistered;

    public void SetStatus(string status) => statusText.Text = status;

    /// <summary>The meeting app says the user is muted (or not): the switch shows that their mic is left out meanwhile.</summary>
    public void SetMicMutedInCall(bool muted)
    {
        micMutedInCall = muted;
        ShowMicState();
    }

    /// <summary>
    /// The user started or stopped sharing their screen in the call: "My screen" turns to <paramref name="includeScreen"/>
    /// (on while sharing when screenshots are allowed), unless the user has flipped it this meeting; their choice stays.
    /// </summary>
    public void SetSharing(bool sharing, bool includeScreen)
    {
        isSharing = sharing;
        if (!screenChosenByUser)
        {
            screenFollowingCall = true;
            screenToggle.IsChecked = includeScreen;
            screenFollowingCall = false;
        }
        ShowScreenState();
    }

    private void ScreenSwitched(bool isOn)
    {
        screenChosenByUser |= !screenFollowingCall;
        actions.SetScreenIncluded?.Invoke(isOn);
        ShowScreenState();
    }

    private void ShowScreenState() =>
        screenToggle.Content = screenToggle.IsChecked != true ? "My screen: off" : isSharing ? "My screen: on (sharing)" : "My screen: on";

    private void ShowMicState() =>
        micToggle.Content = micToggle.IsChecked != true ? "My mic: off" : micMutedInCall ? "My mic: muted in the call" : "My mic: on";

    /// <summary>People on the call, you included; 0 (or 1) shows "Auto". Set when Clicky works the number out itself.</summary>
    public void SetPeopleCount(int count)
    {
        peopleCount = count < 2 ? 0 : Math.Min(count, MaximumPeopleCount);
        peopleText.Text = peopleCount == 0 ? "People: Auto" : $"People: {peopleCount}";
    }

    internal int PeopleCount => peopleCount;

    private void ChangePeopleCount(int count)
    {
        SetPeopleCount(count);
        actions.SetPeopleCount?.Invoke(peopleCount);
    }

    /// <summary>
    /// The Devices menu, listed fresh on each click (devices come and go): each channel's devices under a heading, the chosen
    /// ones checked.
    /// </summary>
    private void OpenDeviceMenu()
    {
        ContextMenu menu = new() { PlacementTarget = devicesButton, Placement = PlacementMode.Bottom };
        MeetingChannel? shownChannel = null;
        foreach (MeetingDeviceOption option in actions.ListDevices?.Invoke() ?? [])
        {
            if (option.Channel != shownChannel)
            {
                if (shownChannel is not null) menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = option.Channel == MeetingChannel.Me ? "Microphone" : "Call plays on", IsEnabled = false });
                shownChannel = option.Channel;
            }
            // Doubled: a single underscore in a device's name would be taken as an access key.
            MenuItem item = new() { Header = option.Label.Replace("_", "__"), IsChecked = option.IsChosen };
            item.Click += (_, _) => actions.ChooseDevice?.Invoke(option);
            menu.Items.Add(item);
        }
        devicesButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    internal ContextMenu? DeviceMenu => devicesButton.ContextMenu;

    /// <summary>Where the folder list opens: the folder picked last time; null (or a folder that is gone) opens Documents.</summary>
    public string? BrowseStartFolder { get; set; }

    /// <summary>The most subfolders the list shows; a folder with more says how many are left out.</summary>
    internal const int MaximumFolderRows = 200;

    /// <summary>The folder list being read (or the last one read), for tests to wait on.</summary>
    internal Task FolderListing { get; private set; } = Task.CompletedTask;

    private int latestFolderListing;

    private void ToggleFolderBrowser()
    {
        if (folderBrowser.Visibility == Visibility.Visible)
        {
            folderBrowser.Visibility = Visibility.Collapsed;
            return;
        }
        folderBrowser.Visibility = Visibility.Visible;
        FolderListing = ShowFolderAsync(null, isStartFolder: true);
    }

    private void OpenFolder(string? folder) => FolderListing = ShowFolderAsync(folder, isStartFolder: false);

    /// <summary>
    /// Lists a folder's subfolders as rows to click (the panel never takes the keyboard), with "Up" first. The disk is read off
    /// the UI thread: a network drive that is gone can take many seconds, and the meeting's transcript and answers must keep
    /// coming meanwhile. Only the latest click's list is shown.
    /// </summary>
    private async Task ShowFolderAsync(string? folder, bool isStartFolder)
    {
        int listing = ++latestFolderListing;
        useFolderButton.IsEnabled = false;
        folderPathText.Text = "Reading…";
        string? startFolder = BrowseStartFolder;
        (string? shownFolder, IReadOnlyList<(string Label, string Path)> choices, int documentCount) = await Task.Run(() =>
        {
            string? shown = isStartFolder
                ? Directory.Exists(startFolder) ? startFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                : folder;
            return (shown, FolderChoices(shown), shown is null ? 0 : MeetingDocuments.CountReadableFiles(shown));
        });
        if (listing != latestFolderListing) return;
        browsedFolder = shownFolder;
        useFolderButton.IsEnabled = shownFolder is not null;
        folderPathText.Text = shownFolder is null ? "This PC" : $"{shownFolder} · {documentCount} document(s) a meeting can read";
        folderList.Children.Clear();
        // Above a drive's root is the top, where the drives are listed.
        if (shownFolder is not null) folderList.Children.Add(FolderRow("↑ Up", "Up one folder", () => OpenFolder(Path.GetDirectoryName(shownFolder))));
        foreach ((string label, string path) in choices.Take(MaximumFolderRows))
            folderList.Children.Add(FolderRow("▸ " + label, $"Open the folder {label}", () => OpenFolder(path)));
        if (choices.Count > MaximumFolderRows)
            folderList.Children.Add(new TextBlock { Text = $"… and {choices.Count - MaximumFolderRows} more", Foreground = QuietText, FontSize = 12, Margin = new Thickness(4, 2, 4, 2) });
    }

    private static Button FolderRow(string text, string name, Action onClick)
    {
        // Its own chrome: the standard button's hover turns pale blue under the light text.
        FrameworkElementFactory chrome = new(typeof(Border));
        chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        chrome.SetValue(Border.PaddingProperty, new Thickness(4, 2, 4, 2));
        chrome.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        chrome.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        Trigger hover = new() { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(BackgroundProperty, HoverWash));
        // The resting colour comes from a style: a value set on the button would outrank the template's hover setter.
        Style restingColour = new(typeof(Button));
        restingColour.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        Button row = new()
        {
            // A text block, so an underscore in a folder's name isn't taken as an access key.
            Content = new TextBlock { Text = text, Foreground = TextBrush, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
            Cursor = Cursors.Hand, Style = restingColour, Focusable = false,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = chrome, Triggers = { hover } }
        };
        AutomationProperties.SetName(row, name);
        // The second press of a double-click would land on the next list's row and open one folder too many.
        row.PreviewMouseLeftButtonDown += (_, mouseEvent) => mouseEvent.Handled = mouseEvent.ClickCount > 1;
        row.Click += (_, _) => onClick();
        return row;
    }

    /// <summary>
    /// What the folder list offers inside <paramref name="folder"/>: its subfolders by name (hidden and system ones left out;
    /// none when it can't be read). At the top (null): Desktop, Documents and Downloads, then the drives.
    /// </summary>
    internal static IReadOnlyList<(string Label, string Path)> FolderChoices(string? folder)
    {
        if (folder is null)
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            IEnumerable<string> usualFolders = new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), downloads }.Where(Directory.Exists);
            return [.. usualFolders.Select(path => (Path.GetFileName(path), path)),
                .. DriveInfo.GetDrives().Where(drive => drive.IsReady).Select(drive => (drive.Name, drive.Name))];
        }
        try
        {
            return [.. new DirectoryInfo(folder).GetDirectories()
                .Where(subfolder => (subfolder.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .OrderBy(subfolder => subfolder.Name, StringComparer.OrdinalIgnoreCase)
                .Select(subfolder => (subfolder.Name, subfolder.FullName))];
        }
        catch (Exception) // Gone, or not ours to read: an empty list, with Up still there.
        {
            return [];
        }
    }

    private void UseBrowsedFolder()
    {
        if (browsedFolder is not { } folder) return;
        folderBrowser.Visibility = Visibility.Collapsed;
        SetFolder(folder);
        actions.ChooseFolder?.Invoke(folder);
    }

    /// <summary>The folder this meeting uses, named on the Folder button with its full path as the tip.</summary>
    public void SetFolder(string folder)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        // Doubled: a single underscore in a folder's name would be taken as an access key.
        folderButton.Content = "Folder: " + Shorten(name.Length > 0 ? name : folder, 24).Replace("_", "__");
        // No path here: a tooltip is a window of its own, hidden from screen shares only where Windows allows it
        // (CaptureExclusion.ExcludeMenusAndTooltips). The status line has the path.
        folderButton.ToolTip = "This meeting reads its documents from this folder and saves its notes there. Click to pick another folder.";
    }

    internal bool IsFolderBrowserOpen => folderBrowser.Visibility == Visibility.Visible;
    internal string? BrowsedFolder => browsedFolder;

    /// <summary>Where the call is heard, beside the Devices button; the tooltip names the device and why headphones help.</summary>
    public void SetCallHeardOn(MeetingCallHeardOn heardOn)
    {
        heardOnText.Text = HeardOnLabel(heardOn);
        heardOnText.ToolTip = heardOn.DeviceName is null ? null : $"The call plays on \"{heardOn.DeviceName}\"." + (heardOn.Kind == MeetingOutputKind.Headphones ? ""
            : " Your microphone may hear it there: Pointling takes the call's sound out of your microphone, but headphones keep your lines cleanest.");
    }

    internal string HeardOnText => heardOnText.Text;

    internal static string HeardOnLabel(MeetingCallHeardOn heardOn) => heardOn switch
    {
        { DeviceName: null } => "",
        { Kind: MeetingOutputKind.Headphones } => "Headphones",
        { Kind: MeetingOutputKind.Speakers } => "Speakers: echo canceller on",
        _ => "Headphones or speakers? Echo canceller on"
    };

    /// <summary>What is hearing the meeting right now, e.g. "Live: Deepgram" or "Local (Deepgram offline)".</summary>
    public void SetSource(string source) => sourceText.Text = source;

    /// <summary>The source line under the header, as a button that lists what else can hear the meeting. Plain text: no button chrome.</summary>
    private Button SourceButton()
    {
        StackPanel content = new() { Orientation = Orientation.Horizontal };
        content.Children.Add(sourceText);
        content.Children.Add(new TextBlock { Text = " ▾", Foreground = QuietText, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        Button button = new()
        {
            Content = content, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "What hears the meeting: click to switch",
            Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }
        };
        AutomationProperties.SetName(button, "Switch what hears the meeting");
        button.Click += (_, _) => ShowTranscriberMenu(button);
        return button;
    }

    /// <summary>The list under the source line; a context menu opens without activating the panel.</summary>
    internal ContextMenu? TranscriberMenu { get; private set; }

    private void ShowTranscriberMenu(Button sourceButton)
    {
        if (actions.TranscriberChoices is not { } choices) return;
        TranscriberMenu = new ContextMenu { PlacementTarget = sourceButton, Placement = PlacementMode.Bottom };
        foreach (MeetingTranscriberChoice choice in choices())
        {
            MenuItem item = new() { Header = choice.Label, IsChecked = choice.IsCurrent };
            AutomationProperties.SetName(item, choice.Label);
            item.Click += (_, _) =>
            {
                // "Add a service key…" opens Settings, a window that would show in the share.
                if (choice.Provider is null && isSharing)
                    SetStatus("Settings would show in your screen share: stop sharing, then pick Add a service key… again.");
                else actions.ChooseTranscriber?.Invoke(choice);
            };
            TranscriberMenu.Items.Add(item);
        }
        TranscriberMenu.IsOpen = true;
    }

    public void SetElapsed(TimeSpan elapsed) => elapsedText.Text = elapsed.ToString(elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");

    /// <summary>
    /// The words being said right now, in grey under the transcript, as the service hears them; null or empty hides it. Never
    /// saved: the finished line replaces it.
    /// </summary>
    public void SetLiveText(string? text)
    {
        liveText.Text = string.IsNullOrWhiteSpace(text) ? "" : text + " …";
        liveText.Visibility = liveText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal string LiveText => liveText.Text;

    public void AddLine(MeetingLine line)
    {
        SetLiveText(null); // The finished words take the place of the ones in progress.
        lines.Add(line);
        if (lines.Count > ShownLineCount) lines.RemoveAt(0);
        RenderLines();
    }

    /// <summary>Lines whose speaker the user corrected: the shown ones take their new label in place.</summary>
    public void UpdateLines(IReadOnlyList<MeetingLine> changed)
    {
        for (int index = 0; index < lines.Count; index++)
            if (changed.FirstOrDefault(line => line.Id == lines[index].Id) is { } update) lines[index] = update;
        RenderLines();
    }

    private void RenderLines()
    {
        transcriptList.Children.Clear();
        foreach (MeetingLine shown in lines)
        {
            TextBlock text = new() { FontSize = 12, Foreground = QuietText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
            text.Inlines.Add(SpeakerLabel(shown, text));
            text.Inlines.Add(new System.Windows.Documents.Run(shown.Text));
            transcriptList.Children.Add(text);
        }
    }

    /// <summary>"Me" as it is; another speaker's label is a link to the corrections, when the controller offers them.</summary>
    private System.Windows.Documents.Inline SpeakerLabel(MeetingLine line, FrameworkElement owner)
    {
        System.Windows.Documents.Run label = new(line.Speaker + ": ") { Foreground = line.Speaker == "Me" ? Ink : TextBrush, FontWeight = FontWeights.SemiBold };
        if (line.Speaker == "Me" || actions.CorrectSpeakers is not { } corrections) return label;
        System.Windows.Documents.Hyperlink link = new(label)
        {
            Foreground = TextBrush, TextDecorations = null, Cursor = Cursors.Hand, ToolTip = "Wrong speaker? Click to correct it."
        };
        AutomationProperties.SetName(link, $"Correct the speaker {line.Speaker}");
        link.Click += (_, _) =>
        {
            SpeakerMenu = SpeakerCorrectionMenu(line, corrections);
            SpeakerMenu.PlacementTarget = owner;
            SpeakerMenu.IsOpen = true;
        };
        return link;
    }

    /// <summary>The menu the last click on a speaker label opened.</summary>
    internal ContextMenu? SpeakerMenu { get; private set; }

    /// <summary>
    /// "Same person as …" for each other speaker heard so far, then "Someone else", read when it opens. One flat list: a
    /// submenu is a popup window that isn't kept out of screen shares (<see cref="CaptureExclusion.ExcludeMenusAndTooltips"/>).
    /// </summary>
    private static ContextMenu SpeakerCorrectionMenu(MeetingLine line, MeetingSpeakerCorrections corrections)
    {
        ContextMenu menu = new();
        foreach ((int speaker, string label) in corrections.OtherSpeakers(line.Id))
        {
            MenuItem choice = new() { Header = $"Same person as {label.Replace("_", "__")}" }; // Not an access key.
            choice.Click += (_, _) => corrections.SameSpeakerAs(line.Id, speaker);
            menu.Items.Add(choice);
        }
        MenuItem someoneElse = new() { Header = "Someone else" };
        someoneElse.Click += (_, _) => corrections.SomeoneElse(line.Id);
        menu.Items.Add(someoneElse);
        return menu;
    }

    /// <summary>A new or changed suggestion. A passed one (nothing worth answering) is taken away; the newest shows first.</summary>
    public void ShowSuggestion(MeetingSuggestion suggestion)
    {
        suggestions.Remove(suggestion);
        if (suggestion.State != MeetingSuggestionState.Passed) suggestions.Insert(0, suggestion);
        if (suggestions.Count > ShownSuggestionCount) suggestions.RemoveRange(ShownSuggestionCount, suggestions.Count - ShownSuggestionCount);
        RenderSuggestions();
        // Only a Done answer: Thinking and Streaming can still end as Passed.
        if (suggestion.State == MeetingSuggestionState.Done && WindowState == WindowState.Minimized) setTaskbarButtonFlashing(handle, true);
    }

    private void RenderSuggestions()
    {
        suggestionList.Children.Clear();
        foreach (MeetingSuggestion shown in suggestions) suggestionList.Children.Add(SuggestionCard(shown));
    }

    private UIElement SuggestionCard(MeetingSuggestion suggestion)
    {
        string label = suggestion.Kind switch
        {
            MeetingSuggestionKind.Web => "Web answer",
            MeetingSuggestionKind.Asked => "Answer",
            _ => "Suggested answer"
        };
        StackPanel card = new();
        card.Children.Add(new TextBlock
        {
            Text = $"{label} · {suggestion.Question.Speaker}: {Shorten(suggestion.Question.Text, 90)}",
            Foreground = QuietText, FontSize = 11, TextWrapping = TextWrapping.Wrap
        });
        string body = suggestion.State == MeetingSuggestionState.Thinking ? "Thinking…" : suggestion.Text;
        card.Children.Add(new TextBlock { Text = body, Foreground = TextBrush, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) });
        DockPanel buttons = new() { LastChildFill = false };
        Button dismiss = PanelButton("Dismiss", () => { suggestions.Remove(suggestion); RenderSuggestions(); });
        Button copy = PanelButton("Copy", () => actions.CopyText(suggestion.Text));
        copy.Margin = dismiss.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(copy);
        buttons.Children.Add(dismiss);
        card.Children.Add(buttons);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x33, ScreenDrawingLayer.InkColor.R, ScreenDrawingLayer.InkColor.G, ScreenDrawingLayer.InkColor.B)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 0),
            Child = card
        };
    }

    internal static string Shorten(string text, int maxLength) => text.Length <= maxLength ? text : text[..(maxLength - 1)].TrimEnd() + "…";

    private string? savedNotesPath;

    /// <summary>
    /// Stops the meeting; once its notes are saved the same button opens them and closes the panel, but not while the user
    /// shares their screen: the editor would show in the share.
    /// </summary>
    private void StopOrOpenNotes()
    {
        if (savedNotesPath is { } notesFilePath)
        {
            if (isSharing)
            {
                SetStatus($"Notes saved: {notesFilePath}. Stop sharing your screen, then press Open notes.");
                return;
            }
            actions.OpenFile(notesFilePath);
            Close();
            return;
        }
        ShowSaving();
        actions.Stop();
    }

    /// <summary>Stop &amp; save was pressed, here or in the tray: ✕ is off until the save ends, so a failed save is never hidden.</summary>
    public void ShowSaving()
    {
        stopButton.IsEnabled = answerButton.IsEnabled = searchButton.IsEnabled = closeButton.IsEnabled = folderButton.IsEnabled = false;
        closeQuestionRow.Visibility = folderBrowser.Visibility = Visibility.Collapsed;
        SetStatus("Saving the transcript and writing the notes…");
    }

    /// <summary>
    /// ✕: once the notes are saved it closes the window without opening them; before that it asks in the row under the header
    /// (a dialog would take focus from the call).
    /// </summary>
    private void CloseOrAsk()
    {
        if (savedNotesPath is not null)
        {
            Close();
            return;
        }
        (closeQuestionText.Text, closeConfirmButton.Content, closeDismissButton.Content) = saveFailed
            ? ("Your notes aren't saved. Close anyway?", "Close anyway", "Keep open")
            : ("Stop and save your notes?", "Stop & save", "Keep running");
        closeQuestionRow.Visibility = Visibility.Visible;
        // The taskbar's Close window can come while minimized: bring the question where it can be seen.
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    }

    /// <summary>What ✕'s row asks while it shows, else null.</summary>
    internal string? CloseQuestion => closeQuestionRow.Visibility == Visibility.Visible ? closeQuestionText.Text : null;

    /// <summary>The meeting has ended and its notes are saved: the panel offers them.</summary>
    public void ShowSaved(string notesFilePath)
    {
        savedNotesPath = notesFilePath;
        SetStatus($"Notes saved: {notesFilePath}");
        stopButton.Content = "Open notes";
        stopButton.IsEnabled = closeButton.IsEnabled = true;
    }

    /// <summary>Saving failed (a full disk, a locked folder): Stop can be tried again, and saves the same notes.</summary>
    public void ShowSaveFailed(string message)
    {
        saveFailed = true;
        SetStatus($"Couldn't save the notes: {message.TrimEnd('.')}. Press Stop & save to try again.");
        stopButton.IsEnabled = closeButton.IsEnabled = true;
    }

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        handle = new WindowInteropHelper(this).Handle;
        // A WS_EX_NOACTIVATE window gets a taskbar button only with WS_EX_APPWINDOW.
        SetWindowLong(handle, GWL_EXSTYLE, GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_APPWINDOW);
        Overlay.CaptureExclusion.Exclude(handle, "meeting panel");
        HwndSource.FromHwnd(handle).AddHook(OnWindowMessage); // A shown WPF window always has its source.
        isHotkeyRegistered = registerHotkey(handle);
        if (!isHotkeyRegistered) SetStatus("Ctrl+Shift+Space is taken by another app: use the Answer now button.");
    }

    protected override void OnStateChanged(EventArgs eventArgs)
    {
        base.OnStateChanged(eventArgs);
        if (WindowState != WindowState.Minimized) setTaskbarButtonFlashing(handle, false);
    }

    protected override void OnClosed(EventArgs eventArgs)
    {
        if (isHotkeyRegistered) unregisterHotkey(handle);
        isHotkeyRegistered = false;
        base.OnClosed(eventArgs);
    }

    internal IntPtr OnWindowMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // SC_CLOSE, not WM_CLOSE: Window.Close() sends WM_CLOSE itself, so the window's own closes stay untouched.
        if (message == WmSysCommand && (wParam.ToInt32() & 0xFFF0) == ScClose) { handled = true; if (closeButton.IsEnabled) CloseOrAsk(); return IntPtr.Zero; }
        if (message != WmHotkey || wParam.ToInt32() != HotkeyId) return IntPtr.Zero;
        handled = true;
        actions.AnswerNow();
        return IntPtr.Zero;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Claims ctrl+shift+space for the whole desktop; tests pass a fake.")]
    private static bool RegisterAnswerHotkey(IntPtr windowHandle) => RegisterHotKey(windowHandle, HotkeyId, ModControl | ModShift | ModNoRepeat, VirtualKeySpace);

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Releases the real hotkey; tests pass a fake.")]
    private static void UnregisterAnswerHotkey(IntPtr windowHandle) => UnregisterHotKey(windowHandle, HotkeyId);

    // Stop explicitly on restore: FLASHW_TIMERNOFG waits for the foreground, and this window never gets it.
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Flashes the real taskbar button; tests pass a fake.")]
    private static void SetTaskbarButtonFlashing(IntPtr windowHandle, bool isFlashing)
    {
        FlashWindowInfo info = new() { Size = (uint)Marshal.SizeOf<FlashWindowInfo>(), WindowHandle = windowHandle, Flags = isFlashing ? FlashTray | FlashTimer : FlashStop, Count = 0 };
        FlashWindowEx(ref info);
    }

    private const uint FlashStop = 0;
    private const uint FlashTray = 0x2;
    private const uint FlashTimer = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr WindowHandle;
        public uint Flags;
        public uint Count;
        public uint TimeoutMilliseconds;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr windowHandle, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr windowHandle, int index, int newLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr windowHandle, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr windowHandle, int id);
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashWindowInfo info);
}
