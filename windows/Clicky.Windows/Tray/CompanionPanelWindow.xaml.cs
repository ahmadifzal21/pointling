using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;

namespace Clicky.Windows.Tray;

/// <summary>
/// The floating companion panel shown next to the tray icon. Like the Mac's non-activating
/// NSPanel it never steals focus (WS_EX_NOACTIVATE), so the app the user was in stays active.
/// Because it's never active it can't rely on Deactivated or keyboard focus, so while visible it
/// watches for outside clicks with a low-level mouse hook and for Escape with a hotkey.
/// </summary>
public partial class CompanionPanelWindow : Window
{
    /// <summary>Visible gap between the card and the taskbar / work-area edges, in DIPs.</summary>
    private const double CardGapFromTaskbarDips = 8;

    /// <summary>
    /// A click on the tray icon while the panel is open first hides it via the outside-click
    /// hook, then arrives as a tray click. Ignoring tray clicks this soon after an outside-click
    /// hide makes the icon toggle the panel closed instead of reopening it.
    /// </summary>
    private static readonly TimeSpan TrayClickIgnoreWindowAfterOutsideClickHide = TimeSpan.FromMilliseconds(350);

    private const int EscapeHotKeyId = 0xC11C;

    private IntPtr panelWindowHandle;
    private HwndSource? panelHwndSource;
    private IntPtr mouseHookHandle;
    private LowLevelMouseProc? mouseHookCallback; // kept in a field so the GC can't collect it while hooked
    private DateTime lastOutsideClickHideTimeUtc = DateTime.MinValue;

    private readonly ClickyConfigurationStore clickyConfigurationStore;

    // Test seams: the clock and the system-wide calls (outside-click mouse hook, Escape hotkey, capture exclusion, monitor
    // lookup), so tests never hook the real mouse or keyboard.
    internal TimeProvider TimeProvider = TimeProvider.System;
    internal Func<int, LowLevelMouseProc, IntPtr, uint, IntPtr> InstallMouseHook = SetWindowsHookEx;
    internal Func<IntPtr, bool> RemoveMouseHook = UnhookWindowsHookEx;
    internal Func<IntPtr, int, uint, uint, bool> RegisterEscapeHotKey = RegisterHotKey;
    internal Func<IntPtr, uint, bool> ExcludeFromCapture = SetWindowDisplayAffinity;
    internal Func<NativePoint, uint, IntPtr> FindMonitor = MonitorFromPoint;

    /// <summary>Raised when the user clicks Quit Clicky; the app owns shutdown.</summary>
    public event Action? QuitRequested;

    public CompanionPanelWindow(ClickyConfigurationStore clickyConfigurationStore)
    {
        this.clickyConfigurationStore = clickyConfigurationStore;
        InitializeComponent();
        SourceInitialized += HandleSourceInitialized;
        SizeChanged += HandlePanelSizeChanged;

        BuildBackendPickers();
        clickyConfigurationStore.ConfigurationChanged += ApplyConfiguration;
        ApplyConfiguration(clickyConfigurationStore.CurrentConfiguration);
        SetCompanionStatus(clickyConfigurationStore.CurrentConfiguration.IsClickyCursorAlwaysVisible, CompanionVoiceState.Idle);
    }

    /// <summary>Updates the header status dot and text. Called by the app as companion state changes.</summary>
    public void SetCompanionStatus(bool isCursorOverlayVisible, CompanionVoiceState voiceState)
    {
        StatusTextBlock.Text = CompanionPanelText.GetStatusText(isCursorOverlayVisible, voiceState);

        string statusDotBrushKey = CompanionPanelText.GetStatusDotColor(isCursorOverlayVisible, voiceState) switch
        {
            CompanionStatusDotColor.Ready => "DS.Success",
            CompanionStatusDotColor.Busy => "DS.Blue400",
            _ => "DS.TextTertiary"
        };
        SolidColorBrush statusDotBrush = (SolidColorBrush)FindResource(statusDotBrushKey);
        StatusDot.Fill = statusDotBrush;
        StatusDotGlow.Color = statusDotBrush.Color;
    }

    /// <summary>One line under the push-to-talk hint: the last transcript, model download progress or a mic problem.</summary>
    public void SetVoiceNote(string voiceNote)
    {
        VoiceNoteTextBlock.Text = voiceNote;
        VoiceNoteTextBlock.Visibility = string.IsNullOrEmpty(voiceNote) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Raised by the update row's Restart button; the app restarts into the downloaded update once Clicky is free.</summary>
    public event Action? RestartToUpdateRequested;

    /// <summary>A downloaded update: "Clicky 1.2.3 is ready. Restart now?" with a Restart button.</summary>
    public void ShowUpdateReady(string version)
    {
        UpdateTextBlock.Text = Updates.ClickyUpdater.DescribeReady(version);
        RestartToUpdateButton.Visibility = Visibility.Visible;
        UpdateRow.Visibility = Visibility.Visible;
    }

    /// <summary>Restart was pressed while Clicky is busy: says it restarts once free, and the button goes (it's already waiting).</summary>
    public void ShowUpdateWaiting(string busyReason)
    {
        UpdateTextBlock.Text = Updates.ClickyUpdater.DescribeWaiting(busyReason);
        RestartToUpdateButton.Visibility = Visibility.Collapsed;
    }

    private void HandleRestartToUpdateButtonClick(object sender, RoutedEventArgs routedEventArgs) => RestartToUpdateRequested?.Invoke();

    private readonly List<(BackendRoutingPickerRow PickerRow, System.Windows.Controls.Primitives.ToggleButton SegmentButton, BackendPickerOption Option)> backendSegmentButtons = [];

    /// <summary>
    /// One labeled segmented control per picker row. Each segment is a ToggleButton whose checked
    /// state is driven from the config (in ApplyConfiguration), never left to the button itself.
    /// </summary>
    private void BuildBackendPickers()
    {
        Style segmentButtonStyle = (Style)FindResource("DS.SegmentButton");

        foreach (BackendRoutingPickerRow pickerRow in BackendRoutingPickerRows.All.Where(pickerRow => pickerRow.ShownInPanel))
        {
            System.Windows.Controls.Grid pickerRowGrid = new() { Margin = new Thickness(0, 0, 0, 6) };
            pickerRowGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(64) });
            pickerRowGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            pickerRowGrid.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = pickerRow.Title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("DS.TextSecondary")
            });

            System.Windows.Controls.Primitives.UniformGrid segmentsGrid = new() { Rows = 1 };
            foreach (BackendPickerOption option in pickerRow.Options)
            {
                System.Windows.Controls.Primitives.ToggleButton segmentButton = new()
                {
                    Content = option.Label,
                    Style = segmentButtonStyle
                };
                // Checked/Unchecked, not Click: UI Automation's Toggle (screen readers, voice control) flips IsChecked without raising Click.
                segmentButton.Checked += (_, _) =>
                {
                    if (!pickerRow.IsSelected(clickyConfigurationStore.CurrentConfiguration, option))
                    {
                        clickyConfigurationStore.UpdateAndSave(configuration => pickerRow.SetSelectedValue(configuration, option.Value));
                    }
                };
                // A segment can't be turned off directly; only choosing another option moves the selection.
                segmentButton.Unchecked += (_, _) =>
                {
                    if (pickerRow.IsSelected(clickyConfigurationStore.CurrentConfiguration, option))
                    {
                        segmentButton.IsChecked = true;
                    }
                };
                segmentsGrid.Children.Add(segmentButton);
                backendSegmentButtons.Add((pickerRow, segmentButton, option));
            }

            System.Windows.Controls.Border segmentsTrack = new()
            {
                Background = (Brush)FindResource("DS.Surface1"),
                CornerRadius = (CornerRadius)FindResource("DS.CornerRadius.Small"),
                Padding = new Thickness(2),
                Child = segmentsGrid
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(segmentsTrack, "Panel.Picker." + pickerRow.Title); // The guide rings "Answer".
            System.Windows.Controls.Grid.SetColumn(segmentsTrack, 1);
            pickerRowGrid.Children.Add(segmentsTrack);

            BackendPickersSection.Children.Add(pickerRowGrid);
            backendPickerRowGrids.Add((pickerRow, pickerRowGrid));
        }

        routingNoteTextBlock.Foreground = (Brush)FindResource("DS.TextSecondary");
        BackendPickersSection.Children.Add(routingNoteTextBlock);
    }

    /// <summary>Under the pickers: says when complex questions go to another backend (keyword routing).</summary>
    private readonly System.Windows.Controls.TextBlock routingNoteTextBlock = new()
    {
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 6)
    };

    private readonly List<(BackendRoutingPickerRow PickerRow, System.Windows.Controls.Grid RowGrid)> backendPickerRowGrids = [];

    private void HandleOpenConfigurationFileButtonClick(object sender, RoutedEventArgs routedEventArgs)
    {
        HidePanel();
        BackendRoutingPickerRows.OpenConfigurationFileInEditor(clickyConfigurationStore.ConfigurationFilePath);
    }

    /// <summary>Raised by the Settings button; the app opens the Settings window (a normal window, so text can be typed).</summary>
    public event Action? SettingsRequested;

    private void HandleSettingsButtonClick(object sender, RoutedEventArgs routedEventArgs)
    {
        HidePanel();
        SettingsRequested?.Invoke();
    }

    /// <summary>Raised by "Stop running jobs".</summary>
    public event Action? StopJobsRequested;

    /// <summary>Where background jobs keep their folders; "Open jobs folder" opens it.</summary>
    public string? JobsFolder { get; set; }

    /// <summary>Shows the background jobs, newest first: id, title, status.</summary>
    internal void SetJobs(IReadOnlyList<Clicky.Windows.Agents.AgentJob> jobs)
    {
        JobsSection.Visibility = jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        JobsTextBlock.Text = string.Join("\n", jobs.Reverse().Take(6).Select(job => $"{job.Id}  {job.Title} — {job.Status}"));
    }

    private void HandleOpenJobsFolderButtonClick(object sender, RoutedEventArgs routedEventArgs)
    {
        if (JobsFolder is null) return;
        HidePanel();
        try
        {
            System.IO.Directory.CreateDirectory(JobsFolder);
            BackendRoutingPickerRows.StartProcess(new System.Diagnostics.ProcessStartInfo(JobsFolder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A click handler: an escaping exception would close Pointling (a file where the folder should be, no shell).
            System.Diagnostics.Trace.TraceWarning($"Couldn't open the jobs folder: {exception.Message}");
        }
    }

    private void HandleStopJobsButtonClick(object sender, RoutedEventArgs routedEventArgs) => StopJobsRequested?.Invoke();

    /// <summary>What Clicky remembers about the user (E11 T11.24), created empty first so there is something to open.</summary>
    private void HandleOpenMemoryFileButtonClick(object sender, RoutedEventArgs routedEventArgs)
    {
        HidePanel();
        string memoryFilePath = Companion.CompanionMemory.PathNextTo(clickyConfigurationStore.ConfigurationFilePath);
        try
        {
            // CreateNew, not "exists, then write": a file made in between is never written over.
            using System.IO.StreamWriter newFile = new(new System.IO.FileStream(memoryFilePath, System.IO.FileMode.CreateNew));
            newFile.Write("# What Pointling remembers about you. One fact per line; edit or delete freely.\n");
        }
        catch (System.IO.IOException) { } // Already there (or can't be made): open what is there.
        BackendRoutingPickerRows.OpenConfigurationFileInEditor(memoryFilePath);
    }

    private void ApplyConfiguration(ClickyConfiguration clickyConfiguration)
    {
        // A file that can't be read (defaults, no saves) or can't be written (changes last until Pointling closes).
        string? configurationProblem = clickyConfigurationStore.ConfigurationLoadErrorMessage is { } configurationLoadErrorMessage
            ? $"clicky.config.json couldn't be read, so Pointling is using defaults and won't save changes until it's fixed.\n{configurationLoadErrorMessage}"
            : clickyConfigurationStore.ConfigurationWarningMessage;
        ConfigurationErrorTextBlock.Text = configurationProblem ?? "";
        ConfigurationErrorBanner.Visibility = configurationProblem is null ? Visibility.Collapsed : Visibility.Visible;

        foreach ((BackendRoutingPickerRow pickerRow, System.Windows.Controls.Primitives.ToggleButton segmentButton, BackendPickerOption option) in backendSegmentButtons)
        {
            segmentButton.IsChecked = pickerRow.IsSelected(clickyConfiguration, option);
        }

        foreach ((BackendRoutingPickerRow pickerRow, System.Windows.Controls.Grid rowGrid) in backendPickerRowGrids)
        {
            rowGrid.Visibility = pickerRow.IsShown(clickyConfiguration) ? Visibility.Visible : Visibility.Collapsed;
        }

        string? routingNote = CompanionPanelText.GetRoutingNote(clickyConfiguration.JobRouting);
        routingNoteTextBlock.Text = routingNote ?? "";
        routingNoteTextBlock.Visibility = routingNote is null ? Visibility.Collapsed : Visibility.Visible;

        PushToTalkShortcutRun.Text = CompanionPanelText.FormatEffectiveShortcutForDisplay(clickyConfiguration.PushToTalkShortcut);
        string? shortcutNote = CompanionPanelText.GetShortcutNote(clickyConfiguration.PushToTalkShortcut);
        ShortcutNoteTextBlock.Text = shortcutNote ?? "";
        ShortcutNoteTextBlock.Visibility = shortcutNote == null ? Visibility.Collapsed : Visibility.Visible;

        ShowClickyToggle.IsChecked = clickyConfiguration.IsClickyCursorAlwaysVisible;
        StartWithWindowsToggle.IsChecked = clickyConfiguration.StartWithWindows;
        ShowClickyDescriptionTextBlock.Text = clickyConfiguration.IsClickyCursorAlwaysVisible
            ? "The blue cursor stays on screen."
            : "The cursor only appears while you talk to Pointling.";
    }

    // Checked/Unchecked handlers, not Click: UI Automation's Toggle flips IsChecked without raising Click. ApplyConfiguration
    // also sets IsChecked, so save only when the switch disagrees with the settings.
    private void HandleShowClickyToggleChanged(object sender, RoutedEventArgs routedEventArgs)
    {
        bool isClickyCursorAlwaysVisible = ShowClickyToggle.IsChecked == true;
        if (clickyConfigurationStore.CurrentConfiguration.IsClickyCursorAlwaysVisible == isClickyCursorAlwaysVisible) return;
        clickyConfigurationStore.UpdateAndSave(configuration => configuration.IsClickyCursorAlwaysVisible = isClickyCursorAlwaysVisible);
    }

    private void HandleStartWithWindowsToggleChanged(object sender, RoutedEventArgs routedEventArgs)
    {
        bool startWithWindows = StartWithWindowsToggle.IsChecked == true;
        if (clickyConfigurationStore.CurrentConfiguration.StartWithWindows == startWithWindows) return;
        clickyConfigurationStore.UpdateAndSave(configuration => configuration.StartWithWindows = startWithWindows);
    }

    private void HandleCloseButtonClick(object sender, RoutedEventArgs routedEventArgs) => HidePanel();

    private void HandleQuitButtonClick(object sender, RoutedEventArgs routedEventArgs)
    {
        HidePanel();
        Console.WriteLine("shutdown: panel");
        QuitRequested?.Invoke();
    }

    /// <summary>Toggles the panel from a tray-icon click at <paramref name="trayClickPhysicalPoint"/>.</summary>
    public void TogglePanel(System.Drawing.Point trayClickPhysicalPoint)
    {
        if (IsVisible)
        {
            HidePanel();
            return;
        }

        if (TimeProvider.GetUtcNow().UtcDateTime - lastOutsideClickHideTimeUtc < TrayClickIgnoreWindowAfterOutsideClickHide)
        {
            return;
        }

        Show();
        UpdateLayout();
        lastTrayClickPhysicalPoint = trayClickPhysicalPoint;
        PositionNextToTaskbar(trayClickPhysicalPoint);
        StartWatchingForDismissal();
    }

    /// <summary>Where the open panel was placed from; a row appearing or hiding changes its height, so it is placed again.</summary>
    private System.Drawing.Point? lastTrayClickPhysicalPoint;

    private void HandlePanelSizeChanged(object sender, SizeChangedEventArgs sizeChangedEventArgs)
    {
        if (IsVisible && sizeChangedEventArgs.HeightChanged && lastTrayClickPhysicalPoint is { } trayClickPhysicalPoint)
            PositionNextToTaskbar(trayClickPhysicalPoint);
    }

    public void HidePanel()
    {
        StopWatchingForDismissal();
        Hide();
    }

    private void HandleSourceInitialized(object? sender, EventArgs eventArgs)
    {
        panelWindowHandle = new WindowInteropHelper(this).Handle;

        // NOACTIVATE: clicks don't pull focus from the user's app. TOOLWINDOW: no Alt+Tab entry.
        int extendedWindowStyle = GetWindowLong(panelWindowHandle, GWL_EXSTYLE);
        SetWindowLong(panelWindowHandle, GWL_EXSTYLE, extendedWindowStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        // Like the Mac's SCContentFilter, keep Clicky's own panel out of the screenshots the model sees.
        if (!ExcludeFromCapture(panelWindowHandle, WDA_EXCLUDEFROMCAPTURE))
        {
            System.Diagnostics.Trace.TraceWarning("Could not exclude the Pointling panel from screen capture.");
        }

        panelHwndSource = HwndSource.FromHwnd(panelWindowHandle);
        panelHwndSource.AddHook(HandlePanelWindowMessage);
    }

    /// <summary>
    /// Places the window in physical pixels on the monitor that was clicked. The window is the
    /// card plus a transparent shadow margin, so the gap passed to the placement math is the
    /// visible gap minus that margin (it can be negative: the shadow may overlap the taskbar).
    /// </summary>
    private void PositionNextToTaskbar(System.Drawing.Point trayClickPhysicalPoint)
    {
        IntPtr monitorHandle = FindMonitor(new NativePoint { X = trayClickPhysicalPoint.X, Y = trayClickPhysicalPoint.Y }, MONITOR_DEFAULTTONEAREST);
        MonitorInfo monitorInfo = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitorHandle, ref monitorInfo))
        {
            return;
        }

        double monitorDpiScale = ToMonitorDpiScale(GetDpiForMonitor(monitorHandle, MDT_EFFECTIVE_DPI, out uint monitorDpiX, out _), monitorDpiX);

        PixelRect monitorBounds = monitorInfo.MonitorRect.ToPixelRect();
        PixelRect workArea = monitorInfo.WorkRect.ToPixelRect();
        TaskbarEdge taskbarEdge = CompanionPanelPlacement.DetectTaskbarEdge(monitorBounds, workArea, trayClickPhysicalPoint.X, trayClickPhysicalPoint.Y);

        int panelWidthPixels = (int)Math.Ceiling(ActualWidth * monitorDpiScale);
        int panelHeightPixels = (int)Math.Ceiling(ActualHeight * monitorDpiScale);
        int gapPixels = (int)Math.Round((CardGapFromTaskbarDips - PanelCard.Margin.Left) * monitorDpiScale);

        (int panelLeft, int panelTop) = CompanionPanelPlacement.CalculatePanelTopLeft(
            workArea, taskbarEdge, trayClickPhysicalPoint.X, trayClickPhysicalPoint.Y, panelWidthPixels, panelHeightPixels, gapPixels);

        SetWindowPos(panelWindowHandle, HWND_TOPMOST, panelLeft, panelTop, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    /// <summary>The monitor's scale from GetDpiForMonitor's result, or 1 (96 DPI) when that call failed.</summary>
    internal static double ToMonitorDpiScale(int getDpiForMonitorResult, uint monitorDpiX) =>
        getDpiForMonitorResult == 0 ? monitorDpiX / 96.0 : 1.0;

    private void StartWatchingForDismissal()
    {
        if (mouseHookHandle == IntPtr.Zero)
        {
            mouseHookCallback = HandleLowLevelMouseEvent;
            mouseHookHandle = InstallMouseHook(WH_MOUSE_LL, mouseHookCallback, GetModuleHandle(null), 0);
        }

        // Registered only while the panel is open, so Escape behaves normally the rest of the time. Another app may hold it;
        // a click outside still closes the panel.
        if (!RegisterEscapeHotKey(panelWindowHandle, EscapeHotKeyId, MOD_NOREPEAT, VK_ESCAPE))
            System.Diagnostics.Trace.TraceWarning("Escape won't close the panel: another app holds the Escape hotkey.");
    }

    private void StopWatchingForDismissal()
    {
        if (mouseHookHandle != IntPtr.Zero)
        {
            RemoveMouseHook(mouseHookHandle);
            mouseHookHandle = IntPtr.Zero;
            mouseHookCallback = null;
        }

        UnregisterHotKey(panelWindowHandle, EscapeHotKeyId);
    }

    private IntPtr HandleLowLevelMouseEvent(int hookCode, IntPtr mouseMessage, IntPtr mouseHookStructPointer)
    {
        // An exception escaping into user32 ends Clicky (0xC000041D), so nothing here may throw past the hook.
        try
        {
            int message = mouseMessage.ToInt32();
            bool isButtonDown = message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN;
            if (hookCode >= 0 && isButtonDown)
            {
                NativePoint clickPoint = Marshal.PtrToStructure<LowLevelMouseHookStruct>(mouseHookStructPointer).Point;
                if (GetWindowRect(panelWindowHandle, out NativeRect panelRect) && !panelRect.Contains(clickPoint))
                {
                    // Never do real work inside a low-level hook (Windows drops slow hooks); hide on the dispatcher.
                    Dispatcher.BeginInvoke(() =>
                    {
                        lastOutsideClickHideTimeUtc = TimeProvider.GetUtcNow().UtcDateTime;
                        HidePanel();
                    });
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning($"Panel mouse hook failed: {exception.Message}");
        }

        return CallNextHookEx(IntPtr.Zero, hookCode, mouseMessage, mouseHookStructPointer);
    }

    private IntPtr HandlePanelWindowMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WM_HOTKEY && wParam.ToInt32() == EscapeHotKeyId)
        {
            HidePanel();
            handled = true;
        }

        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs eventArgs)
    {
        StopWatchingForDismissal();
        panelHwndSource?.RemoveHook(HandlePanelWindowMessage);
        clickyConfigurationStore.ConfigurationChanged -= ApplyConfiguration;
        base.OnClosed(eventArgs);
    }

    // ---- Win32 interop ----

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_ESCAPE = 0x1B;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    internal delegate IntPtr LowLevelMouseProc(int hookCode, IntPtr mouseMessage, IntPtr mouseHookStructPointer);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly bool Contains(NativePoint point) => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;

        public readonly PixelRect ToPixelRect() => new(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorRect;
        public NativeRect WorkRect;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LowLevelMouseHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr windowHandle, uint displayAffinity);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr windowHandle, int index, int newValue);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr windowHandle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect windowRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitorHandle, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelMouseProc callback, IntPtr moduleHandle, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hookHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hookHandle, int hookCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr windowHandle, int hotKeyId, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr windowHandle, int hotKeyId);
}
