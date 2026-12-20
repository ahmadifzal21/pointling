using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>
/// The history peek as a real window on an STA dispatcher: hover timing, the keyboard path (focus, Up/Down, Esc and giving the
/// keyboard back), what Narrator reads, Copy, session stepping and live turns. The pointer, the clock, the clipboard and the
/// focus hand-back are swapped for fakes, so a test run never moves the user's mouse, clipboard or focus. The peek sits on a copy of
/// the main monitor far off every screen, so the user's real pointer can't hover it mid-test.
/// </summary>
public sealed class HistoryPeekWindowTests
{
    /// <summary>A peek with a temporary history, fake pointer and clock, and animations off (transitions land on the next frame).</summary>
    private sealed class PeekRig : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "clicky-peek-test-" + Guid.NewGuid().ToString("N"));
        public DateTimeOffset Clock = DateTimeOffset.Now.AddHours(-3);
        public (int X, int Y)? Cursor;
        public bool IsBlocked;
        public TimeSpan Now;
        public bool CopySucceeds = true;
        public readonly List<string> Copied = [];
        public readonly List<IntPtr> ReturnedTo = [];
        public readonly DisplayMonitorCatalog Monitors;
        public readonly ConversationLog Log;
        public readonly HistoryPeekWindow Window;

        public PeekRig(bool animations = false, string shortcut = "ctrl+alt")
        {
            MatchTheAppsDpiAwareness();
            DisplayMonitor offScreenMonitor = OffScreenMainMonitor();
            Monitors = new DisplayMonitorCatalog(() => [offScreenMonitor]);
            Log = new ConversationLog(folder, () => Clock);
            Window = new HistoryPeekWindow(Monitors, Log, () => shortcut)
            {
                ReadCursor = () => Cursor,
                IsPointerBlocked = () => IsBlocked,
                Now = () => Now,
                AreAnimationsOn = () => animations,
                CopyText = text => { Copied.Add(text); return CopySucceeds; },
                ReturnFocus = window => ReturnedTo.Add(window)
            };
            Window.Show();
        }

        public string Folder => folder;

        public (ConversationSession Session, ConversationTurn Turn) Ask(string question, string reply, double minutesLater = 1)
        {
            Clock = Clock.AddMinutes(minutesLater);
            return Log.Append(question, reply, true, "ClaudeCodeCli");
        }

        public void Tick(double seconds)
        {
            Now = TimeSpan.FromSeconds(seconds);
            Window.FollowPointer();
        }

        /// <summary>
        /// Rests the pointer in the hot zone until the peek opens. Tests that only need the peek open use this, not ShowFromTray:
        /// a tray-opened peek is the active window and closes when any other app takes the foreground (HandleDeactivated), which
        /// another process on the PC can do in the middle of a pump.
        /// </summary>
        public void OpenByHover()
        {
            Cursor = Window.HotZoneCentre;
            Tick(0);
            Tick(0.5);
            Pump();
        }

        public void Press(Key key) => Window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(Window)!, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });

        public IInputElement? Focused => FocusManager.GetFocusedElement(Window);

        public string[] TurnNames => Window.Turns.Select(AutomationProperties.GetName).ToArray();

        public void Dispose()
        {
            Window.Close();
            Monitors.Dispose();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The real main monitor's size and DPI, moved far off every screen (a real pointer there raised MouseEnter mid-test).</summary>
    private static DisplayMonitor OffScreenMainMonitor()
    {
        using DisplayMonitorCatalog realMonitors = new();
        DisplayMonitor mainMonitor = realMonitors.Monitors[0];
        PixelRect Moved(PixelRect rect) => new(rect.Left - mainMonitor.Bounds.Left - 30000, rect.Top - mainMonitor.Bounds.Top - 30000,
            rect.Right - mainMonitor.Bounds.Left - 30000, rect.Bottom - mainMonitor.Bounds.Top - 30000);
        return new DisplayMonitor("PEEKTEST", Moved(mainMonitor.Bounds), Moved(mainMonitor.WorkArea), mainMonitor.DpiX, mainMonitor.DpiY, isPrimary: true);
    }

    /// <summary>The app is PerMonitorV2 through its manifest; the test host is not, so match it on this thread (physical pixels).</summary>
    private static void MatchTheAppsDpiAwareness() => SetThreadDpiAwarenessContext(new IntPtr(-4));

    private static void Pump(double milliseconds = 120)
    {
        DispatcherFrame frame = new();
        DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static string Time(ConversationTurn turn) => ConversationLabels.Time(turn.At, System.Globalization.CultureInfo.CurrentCulture);

    private static Button CopyButtonOf(PeekTurn turn) => (Button)turn.CopyBacking.Child;

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    // ---- Hover ----

    [Fact]
    public void Hover_OpensAfterTheRevealTime_OnTheNewestSession_AndClosesHalfASecondAfterThePointerLeaves() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("old question", "old answer");
        rig.Ask("Where is the export button?", "Top right.", minutesLater: 40);
        rig.Ask("And CSV?", "Pick CSV.");

        rig.Cursor = rig.Window.HotZoneCentre;
        rig.Tick(0);
        rig.Tick(0.4);
        Assert.False(rig.Window.IsCardShown);
        rig.Tick(0.5);
        Pump();
        Assert.True(rig.Window.IsCardShown);
        Assert.Equal(Visibility.Visible, rig.Window.Card.Visibility);
        Assert.Equal(1, rig.Window.Card.Opacity);
        Assert.Equal(2, rig.Window.Turns.Count); // The newest session only.

        rig.Cursor = (rig.Window.HotZoneCentre.X, rig.Window.HotZoneCentre.Y + 5000);
        rig.Tick(0.6); // The pointer was last inside at 0.5 s.
        rig.Tick(0.9);
        Assert.True(rig.Window.IsCardShown);
        rig.Tick(1.0);
        Pump();
        Assert.False(rig.Window.IsCardShown);
        Assert.Equal(Visibility.Collapsed, rig.Window.Card.Visibility);
    });

    [Fact]
    public void Hover_ThePillFillsWhileArming_AndEmptiesWhenThePointerLeavesEarly() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Cursor = rig.Window.HotZoneCentre;
        rig.Tick(0);
        Pump();
        Assert.Equal(1, rig.Window.Pill.Opacity);
        Assert.True(rig.Window.PillFillScale.HasAnimatedProperties);

        rig.Cursor = null; // Windows couldn't say where the pointer is: nothing changes.
        rig.Tick(0.2);
        Assert.Equal(1, rig.Window.Pill.Opacity);

        rig.Cursor = (rig.Window.HotZoneCentre.X + 5000, rig.Window.HotZoneCentre.Y);
        rig.Tick(0.3);
        Pump();
        Assert.Equal(0, rig.Window.Pill.Opacity);
        Assert.Equal(0, rig.Window.PillFillScale.ScaleX);
        Assert.False(rig.Window.IsCardShown);
    });

    [Fact]
    public void Hover_AHeldButtonOrFullscreenApp_KeepsItClosed() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new() { IsBlocked = true };
        rig.Cursor = rig.Window.HotZoneCentre;
        rig.Tick(0);
        rig.Tick(2);
        Assert.False(rig.Window.IsCardShown);
        Assert.Equal(0, rig.Window.Pill.Opacity);
    });

    [Fact]
    public void Hover_StaysOpenWhileThePointerIsOnThePanel() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        for (int index = 0; index < 4; index++) rig.Ask($"question {index}", $"answer {index}");
        rig.OpenByHover();
        GetWindowRect(new WindowInteropHelper(rig.Window).Handle, out NativeRect rect);

        rig.Cursor = ((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        rig.Tick(3);
        rig.Tick(6);
        Assert.True(rig.Window.IsCardShown);
    });

    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("below")]
    public void Hover_ClosesWhenThePointerLeavesThePanelOnAnySide(string side) => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        for (int index = 0; index < 4; index++) rig.Ask($"question {index}", $"answer {index}");
        rig.OpenByHover();
        GetWindowRect(new WindowInteropHelper(rig.Window).Handle, out NativeRect rect);
        int middleY = (rect.Top + rect.Bottom) / 2, middleX = (rect.Left + rect.Right) / 2;
        rig.Cursor = side switch { "left" => (rect.Left - 1, middleY), "right" => (rect.Right + 1, middleY), _ => (middleX, rect.Bottom + 1) };

        rig.Tick(0.6);
        rig.Tick(1.0);
        Assert.False(rig.Window.IsCardShown);
    });

    [Fact]
    public void Hover_WithAnimationsOn_FadesTheCardIn() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new(animations: true);
        rig.Ask("q", "a");
        rig.OpenByHover();
        Pump(400);
        Assert.Equal(1, rig.Window.Card.Opacity, precision: 3);
        Assert.Equal(0, rig.Window.CardShift.Y, precision: 3);
    });

    [Fact]
    public void Apply_SetsTheRevealTime_AndHoverOffClosesAHoverOpenPeekButNotOneOpenedFromTheTray() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        rig.Window.Apply(new HistorySettings { HoverReveal = true, RevealSeconds = 2 });
        rig.Cursor = rig.Window.HotZoneCentre;
        rig.Tick(0);
        rig.Tick(1.9);
        Assert.False(rig.Window.IsCardShown);
        rig.Tick(2);
        Assert.True(rig.Window.IsCardShown);

        rig.Window.Apply(new HistorySettings { HoverReveal = false });
        Assert.False(rig.Window.IsCardShown);

        rig.Window.ShowFromTray();
        rig.Window.Apply(new HistorySettings { HoverReveal = false, RevealSeconds = 99 });
        Assert.True(rig.Window.IsCardShown);
    });

    // ---- Keyboard: tray > Show conversation ----

    [Fact]
    public void ShowFromTray_FocusesTheNewestTurn_AndUpDownMoveBetweenTurnsWithinTheEnds() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("first", "one");
        rig.Ask("second", "two");
        rig.Ask("third", "three");

        rig.Window.ShowFromTray();
        IReadOnlyList<PeekTurn> turns = rig.Window.Turns;
        Assert.Same(turns[2], rig.Focused);
        Pump();
        Assert.Same(turns[2], rig.Focused);

        rig.Press(Key.Down); // Already the newest: stays.
        Assert.Same(turns[2], rig.Focused);
        rig.Press(Key.Up);
        Assert.Same(turns[1], rig.Focused);
        rig.Press(Key.Up);
        rig.Press(Key.Up); // Already the oldest: stays.
        Assert.Same(turns[0], rig.Focused);
        rig.Press(Key.Down);
        Assert.Same(turns[1], rig.Focused);

        FocusManager.SetFocusedElement(rig.Window, CopyButtonOf(turns[1])); // From a turn's Copy button too.
        rig.Press(Key.Down);
        Assert.Same(turns[2], rig.Focused);

        rig.Press(Key.Left); // Other keys are left alone.
        Assert.Same(turns[2], rig.Focused);
        FocusManager.SetFocusedElement(rig.Window, rig.Window.OlderButton); // Up/Down off a turn do nothing.
        rig.Press(Key.Up);
        Assert.Same(rig.Window.OlderButton, rig.Focused);
    });

    [Fact]
    public void Esc_ClosesAndGivesTheKeyboardBackToTheAppTheUserWasIn() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        IntPtr desktop = GetShellWindow();
        rig.Window.RememberForeground(desktop);

        rig.Window.ShowFromTray();
        rig.Press(Key.Escape);
        Pump();
        Assert.False(rig.Window.IsCardShown);
        Assert.Equal([desktop], rig.ReturnedTo);
    });

    [Fact]
    public void Esc_OnAHoverOpenPeek_ClosesItWithoutMovingTheKeyboard() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        rig.OpenByHover();
        rig.Press(Key.Escape);
        Assert.False(rig.Window.IsCardShown);
        Assert.Empty(rig.ReturnedTo);
    });

    [Fact]
    public void Esc_BeforeTheDeferredFocus_LeavesTheClosedPeekAlone() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        rig.Window.ShowFromTray();
        rig.Press(Key.Escape);
        Pump(); // The keyboard focus queued by ShowFromTray runs now and must not touch the closed peek.
        Assert.False(rig.Window.IsCardShown);
    });

    [Fact]
    public void ClickingElsewhere_ClosesATrayOpenPeek_ButNotAHoverOpenOne() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        rig.OpenByHover();
        rig.Window.HandleDeactivated();
        Assert.True(rig.Window.IsCardShown);

        rig.Window.ShowFromTray();
        rig.Window.HandleDeactivated();
        Assert.False(rig.Window.IsCardShown);
        Assert.Empty(rig.ReturnedTo); // The click already put the keyboard where the user wanted it.
    });

    [Fact]
    public void MouseActivation_IsRefusedWhenHoverOpen_AndAllowedWhenOpenedFromTheTray() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        bool handled = false;
        Assert.Equal(HistoryPeekWindow.MA_NOACTIVATE, rig.Window.HandleWindowMessage(IntPtr.Zero, HistoryPeekWindow.WM_MOUSEACTIVATE, 0, 0, ref handled));
        Assert.True(handled);

        handled = false;
        Assert.Equal(IntPtr.Zero, rig.Window.HandleWindowMessage(IntPtr.Zero, 0x0200 /* WM_MOUSEMOVE */, 0, 0, ref handled));
        Assert.False(handled);

        rig.Window.ShowFromTray();
        Assert.Equal(IntPtr.Zero, rig.Window.HandleWindowMessage(IntPtr.Zero, HistoryPeekWindow.WM_MOUSEACTIVATE, 0, 0, ref handled));
        Assert.False(handled);
    });

    [Fact]
    public void RememberForeground_SkipsClickyTheTaskbarAndItsXamlChild_ButKeepsOtherApps() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        IntPtr desktop = GetShellWindow();
        rig.Window.RememberForeground(desktop);
        Assert.Equal(desktop, rig.Window.WindowToReturnTo);

        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        Assert.True(HistoryPeekWindow.IsTaskbarWindow(taskbar));
        rig.Window.RememberForeground(taskbar);
        IntPtr taskbarChild = FindWindowEx(taskbar, IntPtr.Zero, null, null);
        rig.Window.RememberForeground(taskbarChild); // Windows 11 reports this XAML child when the taskbar is clicked.
        rig.Window.RememberForeground(new WindowInteropHelper(rig.Window).Handle);
        rig.Window.RememberForeground(IntPtr.Zero);
        Assert.Equal(desktop, rig.Window.WindowToReturnTo);
        Assert.False(HistoryPeekWindow.IsTaskbarWindow(desktop));
    });

    // ---- What Narrator reads ----

    [Fact]
    public void EachTurn_IsAFocusableListItemNamedWithTheQuestionAndAnswer() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        (_, ConversationTurn asked) = rig.Ask("Where is Save?", "Top **right**.");
        (_, ConversationTurn followUp) = rig.Ask("", "Now click it.");
        rig.OpenByHover();
        rig.Window.UpdateLayout(); // Laid out: only a visible element counts as keyboard-focusable.

        AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(rig.Window.Turns[0]);
        Assert.Equal(AutomationControlType.ListItem, peer.GetAutomationControlType());
        Assert.Equal(nameof(PeekTurn), peer.GetClassName());
        Assert.True(peer.IsKeyboardFocusable());
        Assert.Equal($"You, {Time(asked)}: Where is Save? Pointling: Top right.", peer.GetName());
        Assert.Equal("Pointling: Now click it.", AutomationProperties.GetName(rig.Window.Turns[1]));
        Assert.Equal("Conversation", AutomationProperties.GetName(rig.Window.TurnsScroller));
        _ = followUp;
    });

    [Theory]
    [InlineData("Where is Save?", "Top right.", "You, 2:14 PM: Where is Save? Pointling: Top right.")]
    [InlineData("open settings", "Done.", "You, 2:14 PM: open settings. Pointling: Done.")]
    [InlineData("Stop!", "OK.", "You, 2:14 PM: Stop! Pointling: OK.")]
    [InlineData("I see.", "**Good**.", "You, 2:14 PM: I see. Pointling: Good.")]
    [InlineData("", "Next, click **Export**.", "Pointling: Next, click Export.")]
    public void SpokenText_AddsAFullStopOnlyWhenTheQuestionHasNone(string question, string reply, string expected) =>
        Assert.Equal(expected, HistoryPeekWindow.SpokenText("2:14 PM", question, reply));

    // ---- Turns, time stamps, Copy ----

    [Fact]
    public void TimeStamps_ShowOnTheFirstQuestionAndAfterTwoMinutes_AndAFollowUpHasNoChip() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("first", "one");
        rig.Ask("second", "two");                   // 1 minute later: no time stamp.
        rig.Ask("third", "three", minutesLater: 9); // Time stamp again.
        rig.Ask("", "follow-up step");               // A walkthrough step: reply only.
        rig.Window.ShowFromTray();

        int[] parts = rig.Window.Turns.Select(turn => ((StackPanel)turn.Content).Children.Count).ToArray();
        Assert.Equal([3, 2, 3, 1], parts);
    });

    [Fact]
    public void Copy_CopiesTheAnswer_SaysCopiedForAMoment_AndStaysCopyWhenTheClipboardIsBusy() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q1", "first **answer**");
        rig.Ask("q2", "second answer");
        rig.Window.ShowFromTray();
        Button firstCopy = CopyButtonOf(rig.Window.Turns[0]);
        Assert.Equal("Copy answer", AutomationProperties.GetName(firstCopy));

        Click(firstCopy);
        Assert.Equal(["first **answer**"], rig.Copied);
        Assert.Equal("Copied", firstCopy.Content);
        Click(firstCopy); // A second click restarts the label's timer.
        Pump(HistoryPeekWindow.CopiedLabelTime.TotalMilliseconds + 300);
        Assert.Equal("Copy", firstCopy.Content);

        rig.CopySucceeds = false;
        Button secondCopy = CopyButtonOf(rig.Window.Turns[1]);
        Click(secondCopy);
        Assert.Equal("Copy", secondCopy.Content);
    });

    [Fact]
    public void CopyButton_ShowsForTheFocusedTurnAndTheHoveredReply() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q1", "a1");
        rig.Ask("q2", "a2");
        rig.Window.ShowFromTray();
        Pump();
        PeekTurn first = rig.Window.Turns[0], second = rig.Window.Turns[1];
        Assert.Equal(1, second.CopyBacking.Opacity); // Focused on open.
        Assert.Equal(0, first.CopyBacking.Opacity);

        rig.Press(Key.Up);
        Pump();
        Assert.Equal(1, first.CopyBacking.Opacity);
        Assert.Equal(0, second.CopyBacking.Opacity);

        FocusManager.SetFocusedElement(rig.Window, CopyButtonOf(first)); // Same turn: stays shown.
        Pump();
        Assert.Equal(1, first.CopyBacking.Opacity);

        second.ReplyRow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        Pump();
        Assert.Equal(1, second.CopyBacking.Opacity);
        second.ReplyRow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        first.ReplyRow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent }); // Focused: stays.
        Pump();
        Assert.Equal(0, second.CopyBacking.Opacity);
        Assert.Equal(1, first.CopyBacking.Opacity);

        FocusManager.SetFocusedElement(rig.Window, rig.Window.OlderButton); // Off the turns: the focused one hides.
        Pump();
        Assert.Equal(0, first.CopyBacking.Opacity);
    });

    [Fact]
    public void Buttons_PressInWhileHeld_AndComeBackOnReleaseOrLeave() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        Button older = rig.Window.OlderButton;
        ScaleTransform scale = (ScaleTransform)older.RenderTransform;

        older.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        Pump();
        Assert.Equal(0.98, scale.ScaleX, precision: 3);
        older.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
        Pump();
        Assert.Equal(1, scale.ScaleY, precision: 3);
        older.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        older.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        Pump();
        Assert.Equal(1, scale.ScaleX, precision: 3);
    });

    // ---- Sessions ----

    [Fact]
    public void Chevrons_StepBetweenSessions_KeepTheKeyboardOnTheOneThatStillSteps_AndHideForASingleSession() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        (ConversationSession older, _) = rig.Ask("old", "old answer");
        (ConversationSession newer, _) = rig.Ask("new", "new answer", minutesLater: 40);
        rig.Window.ShowFromTray();
        string Label(ConversationSession session) => ConversationLabels.Session(session.StartedAt, DateTimeOffset.Now, System.Globalization.CultureInfo.CurrentCulture);

        Assert.Equal(Label(newer), rig.Window.SessionLabel.Text);
        Assert.Equal(Visibility.Visible, rig.Window.OlderButton.Visibility);
        Assert.False(rig.Window.NewerButton.IsEnabled);

        FocusManager.SetFocusedElement(rig.Window, rig.Window.OlderButton);
        Click(rig.Window.OlderButton);
        Assert.Equal(Label(older), rig.Window.SessionLabel.Text);
        Assert.Equal(["You"], rig.TurnNames.Select(name => name[..3]));
        Assert.False(rig.Window.OlderButton.IsEnabled);
        Assert.Same(rig.Window.NewerButton, rig.Focused);

        Click(rig.Window.NewerButton);
        Assert.Equal(Label(newer), rig.Window.SessionLabel.Text);
        Assert.Same(rig.Window.OlderButton, rig.Focused);

        FocusManager.SetFocusedElement(rig.Window, rig.Window.Turns[0]); // Focus elsewhere: left where it is.
        Click(rig.Window.OlderButton);
        Click(rig.Window.NewerButton);
        Assert.Equal(Label(newer), rig.Window.SessionLabel.Text);

        rig.Log.Clear();
        rig.Ask("only", "one");
        rig.Window.Reload();
        Assert.Equal(Visibility.Collapsed, rig.Window.OlderButton.Visibility);
        Assert.Equal(Visibility.Collapsed, rig.Window.NewerButton.Visibility);
    });

    [Fact]
    public void Empty_ShowsTheTalkKeys_HidesTheHeader_AndIsWhatTheKeyboardAndNarratorLandOn() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new(shortcut: "Ctrl + Shift + Space");
        rig.Window.ShowFromTray();

        Assert.Equal(Visibility.Visible, rig.Window.EmptyState.Visibility);
        Assert.Equal(Visibility.Collapsed, rig.Window.HeaderRow.Visibility);
        Assert.Equal(Visibility.Collapsed, rig.Window.TurnsScroller.Visibility);
        Assert.Same(rig.Window.EmptyTitle, rig.Focused);
        Assert.Equal("No questions yet. Hold ctrl shift space and ask about your screen.", AutomationProperties.GetName(rig.Window.EmptyTitle));
        string[] keyCaps = rig.Window.EmptyHint.Inlines.OfType<System.Windows.Documents.InlineUIContainer>()
            .Select(container => ((TextBlock)((Border)container.Child).Child).Text).ToArray();
        Assert.Equal(["ctrl", "shift", "space"], keyCaps);
    });

    [Fact]
    public void AnUnreadableSession_SaysSo_AndTakesTheKeyboard() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        Directory.CreateDirectory(rig.Folder);
        File.WriteAllText(Path.Combine(rig.Folder, "20991231-000000.jsonl"), "not ours\n");
        rig.Window.ShowFromTray();

        Assert.Equal(Visibility.Visible, rig.Window.UnreadableText.Visibility);
        Assert.Equal(Visibility.Collapsed, rig.Window.TurnsScroller.Visibility);
        Assert.Same(rig.Window.UnreadableText, rig.Focused);

        // A turn for that session can't be appended to a list that isn't showing.
        rig.Window.AddTurn(new ConversationSession("20991231-000000", DateTimeOffset.Now), new ConversationTurn(DateTimeOffset.Now, "q", "a", true, "x"));
        Assert.Empty(rig.Window.Turns);
    });

    // ---- Turns arriving while the peek is open ----

    [Fact]
    public void AddTurn_IsIgnoredWhileClosed_AppendsToTheShownSession_AndFollowsANewSession() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        (ConversationSession session, ConversationTurn turn) = rig.Ask("q1", "a1");
        rig.Window.AddTurn(session, turn);
        Assert.Empty(rig.Window.Turns);

        rig.OpenByHover();
        (session, turn) = rig.Ask("q2", "a2");
        rig.Window.AddTurn(session, turn);
        Pump();
        Assert.Equal(2, rig.Window.Turns.Count);
        Assert.Equal(1, rig.Window.Turns[1].Opacity);

        (session, turn) = rig.Ask("q3", "a3", minutesLater: 40); // A new session: the peek moves to it.
        rig.Window.AddTurn(session, turn);
        Assert.Single(rig.Window.Turns);
        Assert.StartsWith("You", rig.TurnNames[0]);
        Assert.Contains("q3", rig.TurnNames[0]);
    });

    [Fact]
    public void AddTurn_WhileTheEmptyStateIsShowing_ShowsTheFirstTurn() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Window.ShowFromTray();
        Assert.Equal(Visibility.Visible, rig.Window.EmptyState.Visibility);

        (ConversationSession session, ConversationTurn turn) = rig.Ask("first ever", "hello");
        rig.Window.AddTurn(session, turn);
        Assert.Equal(Visibility.Collapsed, rig.Window.EmptyState.Visibility);
        Assert.Single(rig.Window.Turns);
    });

    [Fact]
    public void AddTurn_WhileReadingAnOlderSession_KeepsThatSessionOnScreen() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("oldest", "a");
        rig.Ask("middle", "b", minutesLater: 40);
        rig.Window.ShowFromTray();
        Click(rig.Window.OlderButton);
        string readingLabel = rig.Window.SessionLabel.Text;

        (ConversationSession session, ConversationTurn turn) = rig.Ask("middle again", "c"); // Same newest session.
        rig.Window.AddTurn(session, turn);
        Assert.Equal(readingLabel, rig.Window.SessionLabel.Text);
        Assert.Contains("oldest", rig.TurnNames[0]);

        (session, turn) = rig.Ask("newest", "d", minutesLater: 40); // A new session.
        rig.Window.AddTurn(session, turn);
        Assert.Equal(readingLabel, rig.Window.SessionLabel.Text);
        Assert.Contains("oldest", rig.TurnNames[0]);
        Assert.True(rig.Window.NewerButton.IsEnabled);
    });

    [Fact]
    public void AddTurn_SticksToTheBottomOnlyWhenTheListWasAtTheBottom() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        string longAnswer = string.Join(" ", Enumerable.Repeat("This answer is long enough to wrap over several lines.", 6));
        for (int index = 0; index < 12; index++) rig.Ask($"question {index}", longAnswer);
        rig.OpenByHover();
        ScrollViewer scroller = rig.Window.TurnsScroller;
        Assert.True(scroller.ScrollableHeight > 0);
        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset, precision: 0);

        (ConversationSession session, ConversationTurn turn) = rig.Ask("at the bottom", longAnswer);
        rig.Window.AddTurn(session, turn);
        Pump();
        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset, precision: 0);

        scroller.ScrollToTop();
        Pump();
        (session, turn) = rig.Ask("scrolled up", longAnswer);
        rig.Window.AddTurn(session, turn);
        Pump();
        Assert.Equal(0, scroller.VerticalOffset);
    });

    [Fact]
    public void Reload_AfterClearing_ShowsTheEmptyStateWhenOpen_AndDoesNothingWhenClosed() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Ask("q", "a");
        rig.Window.Reload();
        Assert.Empty(rig.Window.Turns);

        rig.Window.ShowFromTray();
        rig.Log.Clear();
        rig.Window.Reload();
        Assert.Equal(Visibility.Visible, rig.Window.EmptyState.Visibility);
        Assert.Empty(rig.Window.Turns);
    });

    // ---- Placement and the real-system defaults ----

    [Fact]
    public void Placement_CentresOnTheMainMonitorUnderItsTopEdge_AndCapsTheCardHeight() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        rig.Window.PlaceOnMainMonitor();
        DisplayMonitor monitor = rig.Monitors.Monitors.First(display => display.IsPrimary);
        GetWindowRect(new WindowInteropHelper(rig.Window).Handle, out NativeRect rect);

        Assert.Equal(monitor.WorkArea.Top, rect.Top);
        Assert.InRange((rect.Left + rect.Right) / 2.0 - (monitor.Bounds.Left + monitor.Bounds.Width / 2.0), -2, 2);
        Assert.Equal(Math.Min(monitor.WorkArea.Height / monitor.DpiScaleY * 0.6, 560), rig.Window.Card.MaxHeight, precision: 3);
        Assert.Equal((monitor.Bounds.Left + monitor.Bounds.Width / 2, monitor.WorkArea.Top + (int)(14 * monitor.DpiScaleY)), rig.Window.HotZoneCentre);
    });

    [Fact]
    public void Defaults_ReadTheRealSystem_AndHandTheKeyboardBackWithSetForegroundWindow() => StaTestThread.Run(() =>
    {
        MatchTheAppsDpiAwareness();
        using DisplayMonitorCatalog monitors = new();
        HistoryPeekWindow window = new(monitors, new ConversationLog(Path.Combine(Path.GetTempPath(), "clicky-peek-unused")), () => "ctrl+alt");
        window.Show();
        try
        {
            Assert.NotNull(window.ReadCursor());
            Assert.Equal(HistoryPeekWindow.IsMouseButtonDown() || window.IsFullscreenAppInFront(), window.IsPointerBlocked());
            Assert.True(window.Now() >= TimeSpan.Zero);
            Assert.Equal(SystemParameters.ClientAreaAnimation, window.AreAnimationsOn());
            Assert.Equal(nameof(CompanionActions.Copy), window.CopyText.Method.Name); // Not called: it would overwrite the user's clipboard.
            Assert.Equal(nameof(HistoryPeekWindow.ReturnFocusTo), window.ReturnFocus.Method.Name);

            HistoryPeekWindow.ReturnFocusTo(IntPtr.Zero); // Gone: nothing happens.
            HistoryPeekWindow.ReturnFocusTo(GetForegroundWindow()); // Already in front: nothing visible changes.
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void FullscreenCheck_IsTrueOnlyForAWindowCoveringAMonitorThatIsntMaximizedTheDesktopOrThePeek() => StaTestThread.Run(() =>
    {
        using PeekRig rig = new();
        DisplayMonitor monitor = rig.Monitors.Monitors.First(display => display.IsPrimary);
        Assert.False(rig.Window.IsFullscreenWindow(IntPtr.Zero));
        Assert.False(rig.Window.IsFullscreenWindow(new WindowInteropHelper(rig.Window).Handle));
        Assert.False(rig.Window.IsFullscreenWindow(GetShellWindow()));
        Assert.False(rig.Window.IsFullscreenWindow(new IntPtr(0x7FFFFFF0))); // Not a window.

        Window cover = InvisibleWindow();
        cover.Show();
        IntPtr coverHandle = new WindowInteropHelper(cover).Handle;
        Assert.False(rig.Window.IsFullscreenWindow(coverHandle)); // Small.
        SetWindowPos(coverHandle, IntPtr.Zero, monitor.Bounds.Left, monitor.Bounds.Top, monitor.Bounds.Width, monitor.Bounds.Height, 0x0010 | 0x0004);
        Assert.True(rig.Window.IsFullscreenWindow(coverHandle));
        cover.Close();

        Window maximized = InvisibleWindow();
        maximized.Show();
        maximized.WindowState = WindowState.Maximized; // After Show: WPF refuses to show a maximized window without activating it.
        Assert.False(rig.Window.IsFullscreenWindow(new WindowInteropHelper(maximized).Handle));
        maximized.Close();

        IntPtr workerW = FindWindow("WorkerW", null);
        if (workerW != IntPtr.Zero) Assert.False(rig.Window.IsFullscreenWindow(workerW));
    });

    private static Window InvisibleWindow() => new()
    {
        WindowStyle = WindowStyle.None,
        AllowsTransparency = true,
        Background = Brushes.Transparent,
        Opacity = 0,
        ShowActivated = false,
        ShowInTaskbar = false,
        Width = 10,
        Height = 10,
        Left = -32000,
        Top = -32000
    };

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
}
