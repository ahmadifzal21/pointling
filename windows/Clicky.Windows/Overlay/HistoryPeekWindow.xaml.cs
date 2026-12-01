using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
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
/// for the keyboard and Narrator: each turn is one keyboard stop that reads as "You, time: question. Clicky: answer", Up and
/// Down move between turns, Tab reaches its Copy button, and Esc closes it and gives the keyboard back to the app the user
/// was in. It never takes focus otherwise, lets clicks through while closed, and is left out of screenshots, so the model
/// never reads its own history.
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
    internal static readonly TimeSpan CopiedLabelTime = TimeSpan.FromSeconds(1.5);

    /// <summary>The one easing curve for the peek: a quick ease-out.</summary>
    private static readonly KeySpline EaseOut = new(0.22, 1, 0.36, 1);

    private readonly DisplayMonitorCatalog displayMonitorCatalog;
    private readonly ConversationLog conversationLog;
    private readonly Func<string> getPushToTalkShortcut;
    private readonly HoverDwell hoverDwell = new(TimeSpan.FromSeconds(0.5), HideDelay);
    private readonly DispatcherTimer pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch clock = Stopwatch.StartNew();

    /// <summary>Kept in a field: Windows calls it for as long as the hook lives.</summary>
    private readonly WinEventProcedure foregroundChanged;

    private IntPtr foregroundHook;
    private IReadOnlyList<ConversationSession> sessions = [];
    private int shownSessionIndex;
    private DateTimeOffset? lastShownTurnAt;
    private bool isCardShown;
    private PeekTurn? copyShownForFocus;
    private IntPtr windowHandle;

    public HistoryPeekWindow(DisplayMonitorCatalog displayMonitorCatalog, ConversationLog conversationLog, Func<string> getPushToTalkShortcut)
    {
        this.displayMonitorCatalog = displayMonitorCatalog;
        this.conversationLog = conversationLog;
        this.getPushToTalkShortcut = getPushToTalkShortcut;
        // Called straight from user32, outside WPF's exception handling: an exception escaping it ends Clicky (0xC000041D). Only
        // Windows calls it, and only running out of memory makes it throw; RememberForeground is what the tests cover.
        foregroundChanged = [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] (_, _, window, _, _, _, _) =>
        {
            try { RememberForeground(window); }
            catch (Exception exception) { Trace.TraceWarning($"History peek foreground hook failed: {exception.Message}"); }
        };
        IsPointerBlocked = () => IsMouseButtonPressed() || IsFullscreenAppInFront();
        Now = () => clock.Elapsed;
        InitializeComponent();
        pointerTimer.Tick += (_, _) => FollowPointer();
        displayMonitorCatalog.MonitorsChanged += PlaceOnMainMonitor;
        Deactivated += (_, _) => HandleDeactivated();
        PreviewKeyDown += HandlePreviewKeyDown;
        GotFocus += (_, routedEventArgs) => FollowFocusForCopy(TurnOf(routedEventArgs.OriginalSource));
        AddPressFeedback(OlderButton);
        AddPressFeedback(NewerButton);
    }

    /// <summary>Where the pointer is, in physical pixels (null if Windows can't say). Swapped in tests.</summary>
    internal Func<(int X, int Y)?> ReadCursor { get; set; } = ReadSystemCursor;

    /// <summary>A mouse button is held (a window drag: Snap Layouts live up here) or a fullscreen app is in front. Swapped in tests.</summary>
    internal Func<bool> IsPointerBlocked { get; set; }

    /// <summary>The default <see cref="IsPointerBlocked"/>'s mouse-button check. Swapped in tests.</summary>
    internal Func<bool> IsMouseButtonPressed { get; set; } = IsMouseButtonDown;

    internal Func<TimeSpan> Now { get; set; }

    /// <summary>Windows' "Animation effects" setting: off makes every transition instant. Swapped in tests.</summary>
    internal Func<bool> AreAnimationsOn { get; set; } = () => SystemParameters.ClientAreaAnimation;

    internal Func<string, bool> CopyText { get; set; } = CompanionActions.Copy;

    /// <summary>Gives the keyboard back to a window (on Esc). Swapped in tests, so a test run never moves the user's focus.</summary>
    internal Action<IntPtr> ReturnFocus { get; set; } = ReturnFocusTo;

    /// <summary>The last window the user was in that isn't Clicky or the taskbar (clicking the tray icon activates the taskbar).</summary>
    internal IntPtr WindowToReturnTo { get; private set; }

    internal bool IsCardShown => isCardShown;

    internal IReadOnlyList<PeekTurn> Turns => TurnsPanel.Children.OfType<PeekTurn>().ToArray();

    /// <summary>Applies the history settings: the reveal and hide times and whether hovering opens the peek at all.</summary>
    public void Apply(HistorySettings historySettings)
    {
        hoverDwell.RevealTime = TimeSpan.FromSeconds(Math.Clamp(historySettings.RevealSeconds, 0.3, 5));
        hoverDwell.HideDelay = TimeSpan.FromSeconds(Math.Clamp(historySettings.HideSeconds, 0.1, 5));
        if (historySettings.HoverReveal)
        {
            pointerTimer.Start();
            return;
        }
        pointerTimer.Stop();
        if (!hoverDwell.IsOpenedByKeyboard) Collapse();
        ShowPill(false);
    }

    /// <summary>
    /// The tray's "Show conversation": opens focused on the newest turn, so Narrator reads it at once; Up/Down, Tab and Esc
    /// work from there. Closes on Esc (giving the keyboard back to the user's app) or a click elsewhere.
    /// </summary>
    public void ShowFromTray()
    {
        hoverDwell.OpenByKeyboard();
        Expand();
        Activate();
        IInputElement start = Turns.LastOrDefault() ?? (IInputElement)(EmptyState.Visibility == Visibility.Visible ? EmptyTitle : UnreadableText);
        FocusManager.SetFocusedElement(this, start);
        // Keyboard focus only after the activation's own messages: WPF gives the window itself focus on WM_SETFOCUS, which
        // arrives after Activate returns, and Narrator would then read only the window's name.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (isCardShown) FocusElement(start); });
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
        RememberForeground(GetForegroundWindow());
        foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, foregroundChanged, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        PlaceOnMainMonitor();
    }

    protected override void OnClosed(EventArgs eventArgs)
    {
        pointerTimer.Stop();
        UnhookWinEvent(foregroundHook);
        displayMonitorCatalog.MonitorsChanged -= PlaceOnMainMonitor;
        base.OnClosed(eventArgs);
    }

    /// <summary>Clicks on the peek (Copy, the chevrons, the scrollbar) leave the user's app in front, unless it was opened from the tray.</summary>
    internal IntPtr HandleWindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WM_MOUSEACTIVATE || hoverDwell.IsOpenedByKeyboard) return IntPtr.Zero;
        handled = true;
        return MA_NOACTIVATE;
    }

    /// <summary>Esc closes the peek; Up and Down move between turns (from a turn or its Copy button).</summary>
    internal void HandlePreviewKeyDown(object sender, KeyEventArgs keyEventArgs)
    {
        if (keyEventArgs.Key == Key.Escape)
        {
            CloseFromKeyboard();
            keyEventArgs.Handled = true;
            return;
        }
        if (keyEventArgs.Key is not (Key.Up or Key.Down) || TurnOf(FocusManager.GetFocusedElement(this)) is not { } focusedTurn) return;
        IReadOnlyList<PeekTurn> turns = Turns;
        int next = turns.ToList().IndexOf(focusedTurn) + (keyEventArgs.Key == Key.Down ? 1 : -1);
        if (next >= 0 && next < turns.Count) FocusElement(turns[next]);
        keyEventArgs.Handled = true; // At either end too: the arrow must not scroll the list away from the focused turn.
    }

    /// <summary>Opened from the tray, a click elsewhere closes the peek; that click already put the keyboard where the user wants it.</summary>
    internal void HandleDeactivated()
    {
        if (hoverDwell.IsOpenedByKeyboard) Collapse();
    }

    /// <summary>
    /// Records the window the user is in, so Esc can give the keyboard back. Clicky's own windows and the taskbar don't count:
    /// opening the tray menu activates the taskbar, and the peek opens from that menu.
    /// </summary>
    internal void RememberForeground(IntPtr window)
    {
        // Windows 11 reports the taskbar's XAML input child (Windows.UI.Input.InputSite.WindowClass), not Shell_TrayWnd itself.
        window = GetAncestor(window, GA_ROOT);
        if (window == IntPtr.Zero || IsTaskbarWindow(window)) return;
        GetWindowThreadProcessId(window, out uint processId);
        if (processId == Environment.ProcessId) return;
        WindowToReturnTo = window;
    }

    internal static bool IsTaskbarWindow(IntPtr window) =>
        ClassName(window) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";

    /// <summary>The primary monitor: the catalog always lists it first.</summary>
    private DisplayMonitor MainMonitor => displayMonitorCatalog.Monitors[0];

    /// <summary>Centred on the main monitor, at the top of its work area (below a taskbar docked at the top).</summary>
    internal void PlaceOnMainMonitor()
    {
        DisplayMonitor monitor = MainMonitor;
        int windowWidthPixels = (int)Math.Round((CardWidthDips + 2 * ShadowMarginDips) * monitor.DpiScaleX);
        int left = monitor.Bounds.Left + (monitor.Bounds.Width - windowWidthPixels) / 2;
        SetWindowPos(windowHandle, HWND_TOPMOST, left, monitor.WorkArea.Top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        Card.MaxHeight = Math.Min(monitor.WorkArea.Height / monitor.DpiScaleY * 0.6, MaximumCardHeightDips);
    }

    /// <summary>The hot zone's centre on the main monitor, in physical pixels (where a resting pointer opens the peek).</summary>
    internal (int X, int Y) HotZoneCentre
    {
        get
        {
            DisplayMonitor monitor = MainMonitor;
            return (monitor.Bounds.Left + monitor.Bounds.Width / 2, monitor.WorkArea.Top + (int)(HotZoneHeightDips / 2 * monitor.DpiScaleY));
        }
    }

    /// <summary>One look at the pointer (every 100 ms while hover reveal is on): opens, keeps open or closes the peek.</summary>
    internal void FollowPointer()
    {
        if (ReadCursor() is not { } pointer) return;
        DisplayMonitor monitor = MainMonitor;
        double zoneHalfWidth = HotZoneWidthDips / 2 * monitor.DpiScaleX;
        double zoneCentre = monitor.Bounds.Left + monitor.Bounds.Width / 2.0;
        bool isInZone = pointer.X >= zoneCentre - zoneHalfWidth && pointer.X <= zoneCentre + zoneHalfWidth
            && pointer.Y >= monitor.Bounds.Top && pointer.Y <= monitor.WorkArea.Top + HotZoneHeightDips * monitor.DpiScaleY;
        bool isOnPanel = isCardShown && IsOnPanel(pointer, monitor);
        // Only asked while it matters: these checks cost a few system calls.
        bool isBlocked = (isInZone || hoverDwell.State == HoverDwellState.Arming) && IsPointerBlocked();
        HoverDwellState before = hoverDwell.State;
        HoverDwellStep step = hoverDwell.Tick(Now(), isInZone, isOnPanel, isBlocked);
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

    private bool IsOnPanel((int X, int Y) pointer, DisplayMonitor monitor)
    {
        GetWindowRect(windowHandle, out NativeRect windowRect); // Only asked while the card is shown, so the handle is live.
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

    /// <summary>
    /// Esc. Opened from the tray, the peek is the active window, and it stays on screen (for the pill) after it closes, so
    /// without this the user's next keystrokes would go nowhere: the keyboard goes back to the app they were in.
    /// </summary>
    private void CloseFromKeyboard()
    {
        bool wasOpenedByKeyboard = hoverDwell.IsOpenedByKeyboard;
        Collapse();
        if (wasOpenedByKeyboard) ReturnFocus(WindowToReturnTo);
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
        copyShownForFocus = null;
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
        // At either end the button that was used is now disabled; keep the keyboard on the one that still steps.
        IInputElement? focused = FocusManager.GetFocusedElement(this);
        if (focused == OlderButton && !OlderButton.IsEnabled) FocusElement(NewerButton);
        else if (focused == NewerButton && !NewerButton.IsEnabled) FocusElement(OlderButton);
    }

    /// <summary>"Hold [ctrl] [alt] and ask about your screen.", with the keys of the configured talk shortcut drawn as key caps.</summary>
    private void FillEmptyHint()
    {
        string[] keys = getPushToTalkShortcut().Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(key => key.ToLowerInvariant()).ToArray();
        EmptyHint.Inlines.Clear();
        EmptyHint.Inlines.Add(new Run("Hold "));
        foreach (string key in keys)
        {
            EmptyHint.Inlines.Add(new InlineUIContainer(KeyCap(key)) { BaselineAlignment = BaselineAlignment.Center });
            EmptyHint.Inlines.Add(new Run(" "));
        }
        EmptyHint.Inlines.Add(new Run("and ask about your screen."));
        AutomationProperties.SetName(EmptyTitle, $"No questions yet. Hold {string.Join(" ", keys)} and ask about your screen.");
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
    /// and a Copy button that shows on hover or keyboard focus. A walkthrough's follow-up has no question, so no chip. The
    /// whole turn is one keyboard stop, named for Narrator.
    /// </summary>
    private PeekTurn AddTurnElement(ConversationTurn turn)
    {
        StackPanel turnPanel = new();
        string time = ConversationLabels.Time(turn.At, CultureInfo.CurrentCulture);
        string question = turn.User.Trim();
        if (question.Length > 0)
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
            turnPanel.Children.Add(new Border
            {
                Background = Token("DS.Surface3"),
                CornerRadius = (CornerRadius)FindResource("DS.CornerRadius.Large"),
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
                MaxWidth = 300,
                Child = new TextBlock
                {
                    Text = question,
                    FontSize = 12,
                    LineHeight = 18,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Token("DS.TextSecondary")
                }
            });
        }
        lastShownTurnAt = turn.At;

        TextBlock reply = ScreenDrawingLayer.RichText(turn.Reply, 13);
        reply.Foreground = Token("DS.TextPrimary");
        reply.LineHeight = 20;
        reply.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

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
        DispatcherTimer copiedTimer = new() { Interval = CopiedLabelTime };
        copiedTimer.Tick += (_, _) => { copiedTimer.Stop(); copyButton.Content = "Copy"; };
        copyButton.Click += (_, _) =>
        {
            if (!CopyText(turn.Reply)) return;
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

        Grid replyRow = new() { Margin = new Thickness(0, question.Length > 0 ? 8 : 0, 0, 0), Background = Brushes.Transparent };
        replyRow.Children.Add(reply);
        replyRow.Children.Add(copyBacking);
        turnPanel.Children.Add(replyRow);

        PeekTurn peekTurn = new(SpokenText(time, question, turn.Reply), copyBacking, replyRow)
        {
            Margin = new Thickness(0, TurnsPanel.Children.Count == 0 ? 0 : 16, 0, 0),
            Content = turnPanel,
            FocusVisualStyle = (Style)FindResource("PeekFocusRing")
        };
        copyButton.Tag = peekTurn; // So Up/Down and the Copy reveal know which turn a focused Copy button belongs to.
        replyRow.MouseEnter += (_, _) => ShowCopy(peekTurn, true);
        replyRow.MouseLeave += (_, _) => { if (copyShownForFocus != peekTurn) ShowCopy(peekTurn, false); };

        TurnsPanel.Children.Add(peekTurn);
        return peekTurn;
    }

    /// <summary>
    /// What Narrator reads for a turn: "You, 2:14 PM: Where is Save? Clicky: Top right." The question gets a full stop only
    /// when it has no end punctuation, and the reply loses its ** bold marks.
    /// </summary>
    internal static string SpokenText(string time, string question, string reply)
    {
        string spokenReply = "Clicky: " + reply.Replace("**", "", StringComparison.Ordinal);
        if (question.Length == 0) return spokenReply;
        return $"You, {time}: {question}{(question[^1] is '.' or '?' or '!' ? "" : ".")} {spokenReply}";
    }

    private static PeekTurn? TurnOf(object? element) => element switch
    {
        PeekTurn turn => turn,
        FrameworkElement { Tag: PeekTurn turn } => turn,
        _ => null
    };

    /// <summary>The Copy button shows for the turn the keyboard is on (and hides on the one it left, unless the pointer is there).</summary>
    private void FollowFocusForCopy(PeekTurn? focusedTurn)
    {
        if (focusedTurn == copyShownForFocus) return;
        if (copyShownForFocus is { } previous && !previous.ReplyRow.IsMouseOver) ShowCopy(previous, false);
        copyShownForFocus = focusedTurn;
        if (focusedTurn is not null) ShowCopy(focusedTurn, true);
    }

    private void ShowCopy(PeekTurn turn, bool isShown) => Animate(turn.CopyBacking, OpacityProperty, null, isShown ? 1 : 0, 120);

    /// <summary>Moves focus inside the peek: logical focus always, keyboard focus too when the peek is the active window.</summary>
    private void FocusElement(IInputElement element)
    {
        FocusManager.SetFocusedElement(this, element);
        Keyboard.Focus(element);
    }

    /// <summary>Buttons press in to 0.98 while held; nothing scales on hover.</summary>
    private void AddPressFeedback(ButtonBase button)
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
    private void Animate(IAnimatable target, DependencyProperty property, double? from, double to, int milliseconds, Action? completed = null)
    {
        Duration duration = TimeSpan.FromMilliseconds(AreAnimationsOn() ? milliseconds : 0);
        DoubleAnimationUsingKeyFrames animation = new() { Duration = duration };
        if (from is { } start) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(duration.TimeSpan), EaseOut));
        if (completed is not null) animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation);
    }

    private Brush Token(string key) => (Brush)FindResource(key);

    private void SetClickThrough(bool isClickThrough)
    {
        int exStyle = GetWindowLong(windowHandle, GWL_EXSTYLE);
        SetWindowLong(windowHandle, GWL_EXSTYLE, isClickThrough ? exStyle | WS_EX_TRANSPARENT : exStyle & ~WS_EX_TRANSPARENT);
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "GetCursorPos fails only without an interactive desktop (locked or secure desktop), which a test process can't have.")]
    private static (int X, int Y)? ReadSystemCursor() => GetCursorPos(out NativePoint point) ? (point.X, point.Y) : null;

    internal static bool IsMouseButtonDown() => AreMouseButtonsDown(GetAsyncKeyState);

    /// <summary>The left or right button is held, read through <paramref name="readKeyState"/> (GetAsyncKeyState).</summary>
    internal static bool AreMouseButtonsDown(Func<int, short> readKeyState) =>
        (readKeyState(VK_LBUTTON) & 0x8000) != 0 || (readKeyState(VK_RBUTTON) & 0x8000) != 0;

    /// <summary>
    /// A fullscreen game, video or presentation is in front: Windows says so (Direct3D fullscreen, presentation mode), or the
    /// front window covers a whole monitor. Not QUNS_BUSY: Windows reports it with an ordinary maximized editor in front
    /// (seen 2026-11-20), which would have kept the peek from ever opening.
    /// </summary>
    internal bool IsFullscreenAppInFront() =>
        IsFullscreenAppInFront(SHQueryUserNotificationState(out int state), state, GetForegroundWindow);

    /// <summary><see cref="IsFullscreenAppInFront()"/> given what SHQueryUserNotificationState returned and said.</summary>
    internal bool IsFullscreenAppInFront(int queryResult, int notificationState, Func<IntPtr> readForegroundWindow) =>
        queryResult == 0 && notificationState is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE
        || IsFullscreenWindow(readForegroundWindow());

    /// <summary>The window covers a whole monitor without being merely maximized, and isn't the desktop or the peek itself.</summary>
    internal bool IsFullscreenWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || window == windowHandle || window == GetShellWindow() || IsZoomed(window)) return false;
        if (ClassName(window) is "WorkerW" or "Progman") return false; // The desktop.
        if (!GetWindowRect(window, out NativeRect rect)) return false;
        return displayMonitorCatalog.Monitors.Any(monitor => rect.Left <= monitor.Bounds.Left && rect.Top <= monitor.Bounds.Top
            && rect.Right >= monitor.Bounds.Right && rect.Bottom >= monitor.Bounds.Bottom);
    }

    private static string ClassName(IntPtr window)
    {
        StringBuilder className = new(64);
        GetClassName(window, className, className.Capacity);
        return className.ToString();
    }

    /// <summary>Hands the keyboard back to the window the user was in, if it still exists.</summary>
    internal static void ReturnFocusTo(IntPtr window)
    {
        if (IsWindow(window)) SetForegroundWindow(window);
    }

    private delegate void WinEventProcedure(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    internal const int WM_MOUSEACTIVATE = 0x0021;
    internal static readonly IntPtr MA_NOACTIVATE = 3;
    private static readonly IntPtr HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint GA_ROOT = 2;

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
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr handle);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder className, int maxCount);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProcedure procedure, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
}

/// <summary>
/// One turn in the history peek and one keyboard stop. Narrator reads its name ("You, 2:14 PM: question. Clicky: answer")
/// when it gets focus, as an item of the conversation list.
/// </summary>
internal sealed class PeekTurn : ContentControl
{
    public PeekTurn(string spokenText, Border copyBacking, Grid replyRow)
    {
        Focusable = true;
        IsTabStop = true;
        CopyBacking = copyBacking;
        ReplyRow = replyRow;
        AutomationProperties.SetName(this, spokenText);
    }

    /// <summary>The Copy button's backing, faded in for the turn under the pointer or the keyboard.</summary>
    internal Border CopyBacking { get; }

    internal Grid ReplyRow { get; }

    protected override AutomationPeer OnCreateAutomationPeer() => new PeekTurnAutomationPeer(this);

    private sealed class PeekTurnAutomationPeer(PeekTurn owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override string GetClassNameCore() => nameof(PeekTurn);
    }
}
