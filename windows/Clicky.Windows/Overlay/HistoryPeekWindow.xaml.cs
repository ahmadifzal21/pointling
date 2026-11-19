using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;

namespace Clicky.Windows.Overlay;

/// <summary>
/// The conversation history peek. Resting the pointer at the top centre of the main screen fills a small pill, then shows
/// the session's turns; it closes half a second after the pointer leaves. The tray's "Show conversation" opens it focused,
/// for the keyboard and Narrator. It never takes focus otherwise, lets clicks through while closed, and is left out of
/// screenshots, so the model never reads its own history.
/// </summary>
internal sealed partial class HistoryPeekWindow : Window
{
    private const double ShadowMarginDips = 16;
    private const double CardWidthDips = 420;
    private const double HotZoneWidthDips = 240;
    private const double HotZoneHeightDips = 28;

    /// <summary>How far past the card the pointer can stray before the close countdown starts.</summary>
    private const double PanelSlackDips = 8;

    private const double MaximumCardHeightDips = 560;
    private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan TimeStampGap = TimeSpan.FromMinutes(2);

    /// <summary>The one easing curve for the peek: a quick ease-out.</summary>
    private static readonly KeySpline EaseOut = new(0.22, 1, 0.36, 1);

    private readonly DisplayMonitorCatalog displayMonitorCatalog;
    private readonly ConversationLog conversationLog;
    private readonly Func<string> getPushToTalkShortcut;
    private readonly HoverDwell hoverDwell = new(TimeSpan.FromSeconds(0.5), HideDelay);
    private readonly DispatcherTimer pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private IReadOnlyList<ConversationSession> sessions = [];
    private int shownSessionIndex;
    private DateTimeOffset? lastShownTurnAt;
    private bool isCardShown;
    private IntPtr windowHandle;

    public HistoryPeekWindow(DisplayMonitorCatalog displayMonitorCatalog, ConversationLog conversationLog, Func<string> getPushToTalkShortcut)
    {
        this.displayMonitorCatalog = displayMonitorCatalog;
        this.conversationLog = conversationLog;
        this.getPushToTalkShortcut = getPushToTalkShortcut;
        InitializeComponent();
        pointerTimer.Tick += (_, _) => FollowPointer();
        displayMonitorCatalog.MonitorsChanged += PlaceOnMainMonitor;
        Deactivated += (_, _) => { if (hoverDwell.IsOpenedByKeyboard) Collapse(); };
        KeyDown += (_, keyEventArgs) => { if (keyEventArgs.Key == Key.Escape) Collapse(); };
        AddPressFeedback(OlderButton);
        AddPressFeedback(NewerButton);
    }

    /// <summary>Applies the history settings: the reveal time and whether hovering opens the peek at all.</summary>
    public void Apply(HistorySettings historySettings)
    {
        hoverDwell.RevealTime = TimeSpan.FromSeconds(Math.Clamp(historySettings.RevealSeconds, 0.3, 5));
        if (historySettings.HoverReveal)
        {
            pointerTimer.Start();
            return;
        }
        pointerTimer.Stop();
        if (!hoverDwell.IsOpenedByKeyboard) Collapse();
        ShowPill(false);
    }

    /// <summary>The tray's "Show conversation": opens focused, so Tab, Esc and Narrator work; closes on Esc or a click elsewhere.</summary>
    public void ShowFromTray()
    {
        hoverDwell.OpenByKeyboard();
        Expand();
        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
    }

    /// <summary>A turn just recorded: shown at once when the newest session is on screen, else picked up on the next open.</summary>
    public void AddTurn(ConversationSession session, ConversationTurn turn)
    {
        if (!isCardShown) return;
        bool wasShowingNewest = shownSessionIndex == 0;
        bool isSameSession = sessions.Count > 0 && sessions[0].Id == session.Id;
        if (!isSameSession)
        {
            sessions = conversationLog.Sessions();
            if (wasShowingNewest) ShowSession(0);
            else ShowSession(shownSessionIndex + 1); // Keep the older session the user is reading; Newer now has one more step.
            return;
        }
        if (!wasShowingNewest || TurnsScroller.Visibility != Visibility.Visible) return;
        bool wasAtBottom = TurnsScroller.VerticalOffset >= TurnsScroller.ScrollableHeight - 1;
        UIElement turnElement = AddTurnElement(turn);
        Animate(turnElement, OpacityProperty, 0, 1, 200);
        if (wasAtBottom) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TurnsScroller.ScrollToEnd);
    }

    /// <summary>After the history was cleared: shows what's left (nothing) if the peek is open.</summary>
    public void Reload()
    {
        if (isCardShown) LoadNewestSession();
    }

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        windowHandle = new WindowInteropHelper(this).Handle;
        SetWindowLong(windowHandle, GWL_EXSTYLE, GetWindowLong(windowHandle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
        SetWindowDisplayAffinity(windowHandle, WDA_EXCLUDEFROMCAPTURE); // Best effort: older Windows simply shows it in captures.
        HwndSource.FromHwnd(windowHandle).AddHook(HandleWindowMessage);
        PlaceOnMainMonitor();
    }

    protected override void OnClosed(EventArgs eventArgs)
    {
        pointerTimer.Stop();
        displayMonitorCatalog.MonitorsChanged -= PlaceOnMainMonitor;
        base.OnClosed(eventArgs);
    }

    /// <summary>Clicks on the peek (Copy, the chevrons, the scrollbar) leave the user's app in front, unless it was opened from the tray.</summary>
    private IntPtr HandleWindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WM_MOUSEACTIVATE || hoverDwell.IsOpenedByKeyboard) return IntPtr.Zero;
        handled = true;
        return MA_NOACTIVATE;
    }

    private DisplayMonitor MainMonitor => displayMonitorCatalog.Monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? displayMonitorCatalog.Monitors[0];

    /// <summary>Centred on the main monitor, at the top of its work area (below a taskbar docked at the top).</summary>
    private void PlaceOnMainMonitor()
    {
        if (windowHandle == IntPtr.Zero) return;
        DisplayMonitor monitor = MainMonitor;
        int windowWidthPixels = (int)Math.Round((CardWidthDips + 2 * ShadowMarginDips) * monitor.DpiScaleX);
        int left = monitor.Bounds.Left + (monitor.Bounds.Width - windowWidthPixels) / 2;
        SetWindowPos(windowHandle, HWND_TOPMOST, left, monitor.WorkArea.Top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        Card.MaxHeight = Math.Min(monitor.WorkArea.Height / monitor.DpiScaleY * 0.6, MaximumCardHeightDips);
    }

    private void FollowPointer()
    {
        if (!GetCursorPos(out NativePoint pointer)) return;
        DisplayMonitor monitor = MainMonitor;
        double zoneHalfWidth = HotZoneWidthDips / 2 * monitor.DpiScaleX;
        double zoneCentre = monitor.Bounds.Left + monitor.Bounds.Width / 2.0;
        bool isInZone = pointer.X >= zoneCentre - zoneHalfWidth && pointer.X <= zoneCentre + zoneHalfWidth
            && pointer.Y >= monitor.Bounds.Top && pointer.Y <= monitor.WorkArea.Top + HotZoneHeightDips * monitor.DpiScaleY;
        bool isOnPanel = isCardShown && IsOnPanel(pointer, monitor);
        // Only asked while it matters: a held button means a window drag (Snap Layouts live up here), fullscreen means a game or video.
        bool isBlocked = (isInZone || hoverDwell.State == HoverDwellState.Arming) && (IsMouseButtonDown() || IsFullscreenAppInFront());
        HoverDwellState before = hoverDwell.State;
        HoverDwellStep step = hoverDwell.Tick(clock.Elapsed, isInZone, isOnPanel, isBlocked);
        if (step.State == before) return;
        switch (step.State)
        {
            case HoverDwellState.Arming:
                ShowPill(true);
                break;
            case HoverDwellState.Open:
                Expand();
                break;
            case HoverDwellState.Hidden when before == HoverDwellState.Arming:
                ShowPill(false);
                break;
            case HoverDwellState.Hidden:
                Collapse();
                break;
        }
    }

    private bool IsOnPanel(NativePoint pointer, DisplayMonitor monitor)
    {
        if (!GetWindowRect(windowHandle, out NativeRect windowRect)) return false;
        double inset = (ShadowMarginDips - PanelSlackDips) * monitor.DpiScaleX;
        return pointer.X >= windowRect.Left + inset && pointer.X <= windowRect.Right - inset
            && pointer.Y >= windowRect.Top && pointer.Y <= windowRect.Bottom - inset;
    }

    /// <summary>The pill fades in and its bar fills over the reveal time (linear: it shows time passing), or fades out and empties.</summary>
    private void ShowPill(bool isArming)
    {
        Animate(Pill, OpacityProperty, null, isArming ? 1 : 0, 120);
        PillFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PillFillScale.ScaleX = 0;
        if (isArming)
            PillFillScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0, 1, new Duration(hoverDwell.RevealTime))); // Feedback, so it plays even with animations off.
    }

    private void Expand()
    {
        LoadNewestSession();
        isCardShown = true;
        SetClickThrough(false);
        PlaceOnMainMonitor(); // Also puts the peek back on top of Clicky's other topmost windows.
        ShowPill(false);
        Card.Visibility = Visibility.Visible;
        Animate(Card, OpacityProperty, 0, 1, 200);
        Animate(CardShift, TranslateTransform.YProperty, -8, 0, 200);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TurnsScroller.ScrollToEnd);
    }

    private void Collapse()
    {
        hoverDwell.Close();
        if (!isCardShown) return;
        isCardShown = false;
        SetClickThrough(true); // At once, so a click right after the pointer leaves reaches the app below.
        CardShift.BeginAnimation(TranslateTransform.YProperty, null);
        Animate(Card, OpacityProperty, null, 0, 140, () => { if (!isCardShown) Card.Visibility = Visibility.Collapsed; });
    }

    private void LoadNewestSession()
    {
        sessions = conversationLog.Sessions();
        ShowSession(0);
    }

    private void ShowSession(int index)
    {
        TurnsPanel.Children.Clear();
        lastShownTurnAt = null;
        bool isEmpty = sessions.Count == 0;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        HeaderRow.Visibility = HeaderDivider.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (isEmpty)
        {
            TurnsScroller.Visibility = UnreadableText.Visibility = Visibility.Collapsed;
            FillEmptyHint();
            return;
        }

        shownSessionIndex = Math.Clamp(index, 0, sessions.Count - 1);
        ConversationSession session = sessions[shownSessionIndex];
        SessionLabel.Text = ConversationLabels.Session(session.StartedAt, DateTimeOffset.Now, CultureInfo.CurrentCulture);
        OlderButton.IsEnabled = shownSessionIndex < sessions.Count - 1;
        NewerButton.IsEnabled = shownSessionIndex > 0;
        // One conversation has nowhere to step: two dead buttons would only be noise.
        OlderButton.Visibility = NewerButton.Visibility = sessions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ConversationRead read = conversationLog.Read(session);
        TurnsScroller.Visibility = read.IsUnreadable ? Visibility.Collapsed : Visibility.Visible;
        UnreadableText.Visibility = read.IsUnreadable ? Visibility.Visible : Visibility.Collapsed;
        foreach (ConversationTurn turn in read.Turns) AddTurnElement(turn);
    }

    private void HandleOlderButtonClick(object sender, RoutedEventArgs routedEventArgs) => StepSession(+1);

    private void HandleNewerButtonClick(object sender, RoutedEventArgs routedEventArgs) => StepSession(-1);

    private void StepSession(int step)
    {
        ShowSession(shownSessionIndex + step);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TurnsScroller.ScrollToEnd);
        // At either end the button that was clicked is now disabled; keep keyboard focus on the one that still steps.
        if (OlderButton.IsKeyboardFocused && !OlderButton.IsEnabled) NewerButton.Focus();
        else if (NewerButton.IsKeyboardFocused && !NewerButton.IsEnabled) OlderButton.Focus();
    }

    /// <summary>"Hold [ctrl] [alt] and ask about your screen.", with the keys of the configured talk shortcut drawn as key caps.</summary>
    private void FillEmptyHint()
    {
        EmptyHint.Inlines.Clear();
        EmptyHint.Inlines.Add(new Run("Hold "));
        foreach (string key in getPushToTalkShortcut().Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            EmptyHint.Inlines.Add(new InlineUIContainer(KeyCap(key.ToLowerInvariant())) { BaselineAlignment = BaselineAlignment.Center });
            EmptyHint.Inlines.Add(new Run(" "));
        }
        EmptyHint.Inlines.Add(new Run("and ask about your screen."));
    }

    private Border KeyCap(string key) => new()
    {
        Background = Token("DS.Surface2"),
        BorderBrush = Token("DS.BorderSubtle"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2, 6, 2),
        Child = new TextBlock { Text = key, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, Foreground = Token("DS.TextSecondary") }
    };

    /// <summary>
    /// One turn: a time stamp when the clock moved on, the question in a chip on the right, the reply as plain text on the left,
    /// and a Copy button that shows on hover or keyboard focus. A walkthrough's follow-up has no question, so no chip.
    /// </summary>
    private UIElement AddTurnElement(ConversationTurn turn)
    {
        StackPanel turnPanel = new() { Margin = new Thickness(0, TurnsPanel.Children.Count == 0 ? 0 : 16, 0, 0) };
        string time = ConversationLabels.Time(turn.At, CultureInfo.CurrentCulture);
        bool hasQuestion = turn.User.Trim().Length > 0;
        if (hasQuestion)
        {
            if (lastShownTurnAt is not { } previous || turn.At - previous >= TimeStampGap)
            {
                TextBlock timeStamp = new()
                {
                    Text = time,
                    FontSize = 11,
                    LineHeight = 16,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 0, 0, 4),
                    Foreground = Token("DS.TextSecondary")
                };
                Typography.SetNumeralAlignment(timeStamp, FontNumeralAlignment.Tabular);
                turnPanel.Children.Add(timeStamp);
            }
            TextBlock question = new()
            {
                Text = turn.User.Trim(),
                FontSize = 12,
                LineHeight = 18,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Token("DS.TextSecondary")
            };
            AutomationProperties.SetName(question, $"You, {time}: {turn.User.Trim()}");
            turnPanel.Children.Add(new Border
            {
                Background = Token("DS.Surface3"),
                CornerRadius = (CornerRadius)FindResource("DS.CornerRadius.Large"),
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
                MaxWidth = 300,
                Child = question
            });
        }
        lastShownTurnAt = turn.At;

        TextBlock reply = ScreenDrawingLayer.RichText(turn.Reply, 13);
        reply.Foreground = Token("DS.TextPrimary");
        reply.LineHeight = 20;
        reply.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        AutomationProperties.SetName(reply, $"Clicky: {turn.Reply}");

        Button copyButton = new()
        {
            Content = "Copy",
            FontSize = 11,
            Padding = new Thickness(10, 6, 10, 6),
            Style = (Style)FindResource("DS.PanelButton"),
            FocusVisualStyle = (Style)FindResource("PeekFocusRing")
        };
        AutomationProperties.SetName(copyButton, "Copy answer");
        AddPressFeedback(copyButton);
        DispatcherTimer copiedTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
        copiedTimer.Tick += (_, _) => { copiedTimer.Stop(); copyButton.Content = "Copy"; };
        copyButton.Click += (_, _) =>
        {
            if (!CompanionActions.Copy(turn.Reply)) return;
            copyButton.Content = "Copied";
            copiedTimer.Stop();
            copiedTimer.Start();
        };
        // An opaque backing, so the button's translucent hover wash doesn't show the reply's text through it.
        Border copyBacking = new()
        {
            Background = Token("DS.Surface1"),
            CornerRadius = (CornerRadius)FindResource("DS.CornerRadius.Medium"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -4, 0, 0),
            Opacity = 0,
            Child = copyButton
        };

        Grid replyRow = new() { Margin = new Thickness(0, hasQuestion ? 8 : 0, 0, 0), Background = Brushes.Transparent };
        replyRow.Children.Add(reply);
        replyRow.Children.Add(copyBacking);
        void ShowCopy(bool isShown) => Animate(copyBacking, OpacityProperty, null, isShown ? 1 : 0, 120);
        replyRow.MouseEnter += (_, _) => ShowCopy(true);
        replyRow.MouseLeave += (_, _) => { if (!copyButton.IsKeyboardFocused) ShowCopy(false); };
        copyButton.GotKeyboardFocus += (_, _) => ShowCopy(true);
        copyButton.LostKeyboardFocus += (_, _) => { if (!replyRow.IsMouseOver) ShowCopy(false); };
        turnPanel.Children.Add(replyRow);

        TurnsPanel.Children.Add(turnPanel);
        return turnPanel;
    }

    /// <summary>Buttons press in to 0.98 while held; nothing scales on hover.</summary>
    private static void AddPressFeedback(ButtonBase button)
    {
        ScaleTransform scale = new(1, 1);
        button.RenderTransform = scale;
        button.RenderTransformOrigin = new Point(0.5, 0.5);
        void PressTo(double value)
        {
            Animate(scale, ScaleTransform.ScaleXProperty, null, value, 120);
            Animate(scale, ScaleTransform.ScaleYProperty, null, value, 120);
        }
        button.PreviewMouseLeftButtonDown += (_, _) => PressTo(0.98);
        button.PreviewMouseLeftButtonUp += (_, _) => PressTo(1);
        button.MouseLeave += (_, _) => PressTo(1);
    }

    /// <summary>
    /// Every peek transition: one ease-out curve, opacity and transforms only. With Windows animation effects off the change
    /// is instant (the pill's fill is feedback, so it is animated separately and always plays).
    /// </summary>
    private static void Animate(IAnimatable target, DependencyProperty property, double? from, double to, int milliseconds, Action? completed = null)
    {
        Duration duration = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? milliseconds : 0);
        DoubleAnimationUsingKeyFrames animation = new() { Duration = duration };
        if (from is { } start) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(duration.TimeSpan), EaseOut));
        if (completed is not null) animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation);
    }

    private Brush Token(string key) => (Brush)FindResource(key);

    private void SetClickThrough(bool isClickThrough)
    {
        if (windowHandle == IntPtr.Zero) return;
        int exStyle = GetWindowLong(windowHandle, GWL_EXSTYLE);
        SetWindowLong(windowHandle, GWL_EXSTYLE, isClickThrough ? exStyle | WS_EX_TRANSPARENT : exStyle & ~WS_EX_TRANSPARENT);
    }

    private static bool IsMouseButtonDown() => (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;

    /// <summary>
    /// A fullscreen game, video or presentation is in front: Windows says so (Direct3D fullscreen, presentation mode), or the
    /// front window covers a whole monitor without being merely maximized. Not QUNS_BUSY: Windows reports it with an ordinary
    /// maximized editor in front (seen 2026-11-20), which would have kept the peek from ever opening.
    /// </summary>
    private bool IsFullscreenAppInFront()
    {
        if (SHQueryUserNotificationState(out int state) == 0 && state is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE) return true;
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero || front == windowHandle || front == GetShellWindow() || IsZoomed(front)) return false;
        System.Text.StringBuilder className = new(32);
        GetClassName(front, className, className.Capacity);
        if (className.ToString() is "WorkerW" or "Progman") return false; // The desktop.
        if (!GetWindowRect(front, out NativeRect rect)) return false;
        return displayMonitorCatalog.Monitors.Any(monitor => rect.Left <= monitor.Bounds.Left && rect.Top <= monitor.Bounds.Top
            && rect.Right >= monitor.Bounds.Right && rect.Bottom >= monitor.Bounds.Bottom);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private static readonly IntPtr MA_NOACTIVATE = 3;
    private static readonly IntPtr HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr handle, int index, int newLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, System.Text.StringBuilder className, int maxCount);
}
