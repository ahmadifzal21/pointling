using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Clicky.Windows.Display;
using Clicky.Windows.Meeting;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

public sealed class OverlayCaptureExclusionTests
{
    [Fact]
    public void AWindowThatCantBeHiddenFromCapture_IsLogged_AndOneThatCan_IsNot()
    {
        Func<IntPtr, uint, bool> realCall = CaptureExclusion.SetDisplayAffinity;
        List<(IntPtr, uint)> calls = [];
        bool succeeds = false;
        // Only this test's handles: a window another test opens meanwhile still gets the real call, which its test reads back.
        CaptureExclusion.SetDisplayAffinity = (handle, affinity) =>
        {
            if (handle is not (42 or 43)) return realCall(handle, affinity);
            lock (calls) calls.Add((handle, affinity));
            return succeeds;
        };
        using WarningRecorder warnings = new();
        try
        {
            CaptureExclusion.Exclude(42, "result card");
            succeeds = true;
            CaptureExclusion.Exclude(43, "guide card");
        }
        finally
        {
            CaptureExclusion.SetDisplayAffinity = realCall;
        }

        Assert.Equal([(42, 0x11u), (43, 0x11u)], calls); // WDA_EXCLUDEFROMCAPTURE
        Assert.Contains(warnings.Messages, message => message.Contains("Could not exclude the result card from screen capture"));
        Assert.DoesNotContain(warnings.Messages, message => message.Contains("guide card"));
    }

    [Fact]
    public void RegisteredWindows_ShowInScreenSharesOnlyWhileTheFirstTourShows() => StaTestThread.Run(() =>
    {
        List<(string, uint)> calls = [];
        Func<IntPtr, uint, bool> Record(string name, bool works = true) => (_, affinity) => { calls.Add((name, affinity)); return works; };
        Window first = OffScreenWindow(), refused = OffScreenWindow(), flaky = OffScreenWindow(), real = OffScreenWindow();
        Window? late = null;
        using WarningRecorder warnings = new();
        try
        {
            CaptureExclusion.SetFirstTourShowing(false); // unchanged, nothing registered: no calls
            CaptureExclusion.Register(first, "first", Record("first"));
            CaptureExclusion.Register(refused, "refused", Record("refused", works: false)); // logged, never switched again
            CaptureExclusion.Register(flaky, "flaky", (_, affinity) => affinity == 0x11); // can hide, can't show
            CaptureExclusion.Register(real, "real window"); // the real Win32 call
            CaptureExclusion.SetFirstTourShowing(true);
            late = OffScreenWindow();
            CaptureExclusion.Register(late, "late", Record("late")); // opened during the tour: starts visible
            Assert.Equal(0u, ReadAffinity(real));

            late.Close();
            CaptureExclusion.SetFirstTourShowing(true);
            CaptureExclusion.SetFirstTourShowing(false);

            Assert.Equal([("first", 0x11u), ("refused", 0x11u), ("first", 0u), ("late", 0u), ("first", 0x11u)], calls);
            Assert.Equal(0x11u, ReadAffinity(real));
            Assert.Contains(warnings.Messages, message => message.Contains("Could not exclude the refused from screen capture"));
            Assert.Contains(warnings.Messages, message => message.Contains("Could not show the flaky in screen shares."));
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            foreach (Window window in new[] { first, refused, flaky, real, late })
                window?.Close();
        }
    });

    [Fact]
    public void APointlingCapture_HidesThemFirst_ThenShowsThemAgain_EvenAfterAThrow() => StaTestThread.Run(() =>
    {
        List<string> events = [];
        Window card = OffScreenWindow();
        try
        {
            CaptureExclusion.Register(card, "card", (_, affinity) => { events.Add($"set {affinity:x}"); return true; });
            Assert.Null(CaptureExclusion.HideDuringOwnCapture()); // outside the tour: hidden already
            CaptureExclusion.SetFirstTourShowing(true);
            events.Clear();

            using (CaptureExclusion.HideDuringOwnCapture())
                events.Add("capture");
            Assert.Throws<InvalidOperationException>((Action)(() => { using (CaptureExclusion.HideDuringOwnCapture()) throw new InvalidOperationException(); }));
            IDisposable? outer = CaptureExclusion.HideDuringOwnCapture(); // nested
            CaptureExclusion.HideDuringOwnCapture()!.Dispose();
            outer!.Dispose();
            IDisposable? midTour = CaptureExclusion.HideDuringOwnCapture(); // the tour ends mid-capture
            CaptureExclusion.SetFirstTourShowing(false);
            midTour!.Dispose();

            Assert.Equal(["set 11", "capture", "set 0", "set 11", "set 0", "set 11", "set 11", "set 11", "set 0", "set 11", "set 11", "set 11"], events);
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            card.Close();
        }
    });

    [Fact]
    public void TheMeetingWindow_StaysHiddenThroughTheFirstTourAndPointlingsCaptures() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow meetingWindow = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, _ => true, _ => { }), _ => true, _ => { });
        try
        {
            IntPtr handle = new WindowInteropHelper(meetingWindow).EnsureHandle(); // OnSourceInitialized calls Exclude
            CaptureExclusion.SetFirstTourShowing(true);
            using (CaptureExclusion.HideDuringOwnCapture()) { }
            Assert.Equal(0x11u, ReadAffinity(handle));
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            meetingWindow.Close();
        }
    });

    [Fact]
    public void WindowsOpenedDuringTheFirstTour_StartVisible_AndHideWhenItEnds() => StaTestThread.Run(() =>
    {
        CaptureExclusion.SetFirstTourShowing(true);
        ResultCardWindow card = ResultCardWindow.Show("A command", "dir /s", null, null, _ => true);
        PixelRect offScreen = new(-20000, -20000, -19800, -19850);
        CursorOverlayWindow overlay = new(new DisplayMonitor("TESTDISPLAY", offScreen, offScreen, 96, 96, false), () => { });
        try
        {
            overlay.Show();
            Assert.Equal((0u, 0u), (ReadAffinity(card), ReadAffinity(overlay)));
            CaptureExclusion.SetFirstTourShowing(false);
            Assert.Equal((0x11u, 0x11u), (ReadAffinity(card), ReadAffinity(overlay)));
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            overlay.Close();
            card.Close();
        }
    });

    [Fact]
    public void MenusAndTooltips_OpenHiddenFromScreenShares_AndOneWithNoWindowIsLeftAlone() => StaTestThread.Run(() =>
    {
        CaptureExclusion.ExcludeMenusAndTooltips(); // Once in this test run, as the app does at start-up.
        Window owner = OffScreenWindow();
        ContextMenu menu = new() { PlacementTarget = owner, Items = { new MenuItem { Header = "Headset microphone" } } };
        ToolTip tip = new() { PlacementTarget = owner, Content = "The call plays on \"Headset\"." };
        try
        {
            menu.IsOpen = true;
            tip.IsOpen = true;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            Assert.Equal(0x11u, ReadAffinity(((HwndSource)PresentationSource.FromVisual(menu)).Handle));
            Assert.Equal(0x11u, ReadAffinity(((HwndSource)PresentationSource.FromVisual(tip)).Handle));
            new ContextMenu().RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent)); // Never shown: nothing to hide, nothing thrown.
        }
        finally
        {
            menu.IsOpen = false;
            tip.IsOpen = false;
            // The popups finish closing on the dispatcher: without this pump the test thread never ends.
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            owner.Close();
        }
    });

    /// <summary>A shown 10x10 window far off every screen, so it has a handle and never flashes up.</summary>
    internal static Window OffScreenWindow()
    {
        Window window = new()
        {
            Width = 10, Height = 10, Left = -30000, Top = -30000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
        };
        window.Show();
        return window;
    }

    internal static uint ReadAffinity(Window window) => ReadAffinity(new WindowInteropHelper(window).Handle);

    internal static uint ReadAffinity(IntPtr handle)
    {
        Assert.True(GetWindowDisplayAffinity(handle, out uint affinity));
        return affinity;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr windowHandle, out uint displayAffinity);

    private sealed class WarningRecorder : TraceListener
    {
        public readonly List<string> Messages = [];
        public WarningRecorder() => Trace.Listeners.Add(this);
        public override void Write(string? message) { lock (Messages) Messages.Add(message ?? ""); }
        public override void WriteLine(string? message) => Write(message);
        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
    }
}
