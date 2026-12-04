using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shapes;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>
/// The cursor overlay's failure paths and multi-monitor rules, on small off-screen test monitors: Win32 calls that fail, a
/// foreground hook Windows won't install or remove, rebuilds after a display change, and the "Test pointing" tour stepped
/// frame by frame. The real cursor is never moved and every window is closed.
/// </summary>
public sealed class OverlayCursorCoverageTests
{
    private const uint AccessDenied = 5;

    // --- CursorOverlayWindow -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("style", "click-through")]
    [InlineData("affinity", "screen capture")]
    [InlineData("position", "position the Pointling overlay")]
    public void AWin32CallThatFails_StopsTheOverlayShowing_AndSaysWhich(string failingCall, string reason) => OverlayTestThread.Run(() =>
    {
        CursorOverlayWindow cursorOverlayWindow = new(OverlayTestThread.OffScreenMonitor(-20000), () => { }, OverlayTestThread.FailingCalls(failingCall));
        try
        {
            Win32Exception exception = Assert.Throws<Win32Exception>(cursorOverlayWindow.Show);
            Assert.Contains(reason, exception.Message);
            Assert.Equal((int)AccessDenied, exception.NativeErrorCode);
        }
        finally
        {
            OverlayTestThread.CloseQuietly(cursorOverlayWindow);
        }
    });

    [Fact]
    public void APreviousStyleOfZero_WithNoError_IsNotAFailure() => OverlayTestThread.Run(() =>
    {
        // SetWindowLong returns 0 both on failure and when the old style really was 0; only the last error tells them apart.
        CursorOverlayWindow.NativeWindowCalls calls = OverlayTestThread.WorkingCalls with
        {
            SetWindowLong = (windowHandle, index, newStyle) =>
            {
                OverlayTestThread.WorkingCalls.SetWindowLong(windowHandle, index, newStyle);
                Marshal.SetLastPInvokeError(0);
                return 0;
            }
        };
        DisplayMonitor displayMonitor = OverlayTestThread.OffScreenMonitor(-20000);
        CursorOverlayWindow cursorOverlayWindow = new(displayMonitor, () => { }, calls);
        try
        {
            cursorOverlayWindow.Show();
            IntPtr windowHandle = new WindowInteropHelper(cursorOverlayWindow).Handle;
            Assert.True(OverlayTestThread.IsWindowVisible(windowHandle));
            Assert.Equal(displayMonitor.Bounds, OverlayTestThread.ReadWindowBounds(windowHandle));
        }
        finally
        {
            cursorOverlayWindow.Close();
        }
    });

    [Fact]
    public void RaisingAnOverlayWithoutAWindow_Throws() => OverlayTestThread.Run(() =>
    {
        CursorOverlayWindow neverShown = new(OverlayTestThread.OffScreenMonitor(-20000), () => { });
        Assert.Contains("topmost", Assert.Throws<Win32Exception>(neverShown.RaiseWithoutActivating).Message);

        CursorOverlayWindow closed = new(OverlayTestThread.OffScreenMonitor(-20000), () => { });
        closed.Show();
        closed.Close();
        Assert.Throws<Win32Exception>(closed.RaiseWithoutActivating);
    });

    [Fact]
    public void TheHighlightTrail_IsDrawnInTheMonitorsDips() => OverlayTestThread.Run(() =>
    {
        DisplayMonitor displayMonitor = new("TESTDISPLAY", new PixelRect(-2000, 0, -1000, 800), new PixelRect(-2000, 0, -1000, 800), 192, 192, false);
        CursorOverlayWindow cursorOverlayWindow = new(displayMonitor, () => { });

        cursorOverlayWindow.SetHighlightTrail([new Point(-1900, 100), new Point(-1800, 300)]);

        Polyline trail = cursorOverlayWindow.ScreenDrawingLayer.Children.OfType<Polyline>().Single();
        Assert.Equal([new Point(50, 50), new Point(100, 150)], trail.Points);
        cursorOverlayWindow.Close();
    });

    // --- CursorOverlayManager: the foreground hook ---------------------------------------------------------------------

    [Fact]
    public void WithoutAForegroundHook_TheManagerWarns_AndNeverTriesToRemoveOne() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new() { Hook = IntPtr.Zero };
        rig.Start(isCursorAlwaysVisible: false);

        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("Could not watch foreground changes"));
        rig.Manager.Dispose();
        Assert.Empty(rig.RemovedHooks);
    });

    [Fact]
    public void AHookWindowsWontRemove_IsReportedOnce() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new() { RemoveSucceeds = false };
        rig.Start(isCursorAlwaysVisible: false);

        rig.Manager.Dispose();
        rig.Manager.Dispose();

        Assert.Equal([rig.Hook], rig.RemovedHooks);
        Assert.Single(rig.TraceCapture.Messages, message => message.Contains("Could not remove the Pointling foreground event hook"));
    });

    [Fact]
    public void AForegroundChange_PutsShownOverlaysBackOnTop() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();
        List<IntPtr> windowHandles = rig.CreatedWindows.Select(window => new WindowInteropHelper(window).Handle).ToList();
        foreach (IntPtr windowHandle in windowHandles) OverlayTestThread.DemoteFromTopmost(windowHandle);
        Assert.All(windowHandles, windowHandle => Assert.False(OverlayTestThread.IsTopmost(windowHandle)));
        int otherAppsForward = 0;
        rig.Manager.OtherAppCameForward += () => otherAppsForward++;

        rig.ForegroundChanged!(IntPtr.Zero, 3, IntPtr.Zero, 0, 0, 0, 0);
        StaTestThread.DrainDispatcher();

        Assert.All(windowHandles, windowHandle => Assert.True(OverlayTestThread.IsTopmost(windowHandle)));
        Assert.Equal(1, otherAppsForward); // The guide hears it too.
    });

    [Fact]
    public void AnOverlayThatCantBeRaised_IsReported_AndTheOthersStillRise() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();
        rig.CreatedWindows[0].Close(); // Its HWND is gone; raising it fails.
        IntPtr secondWindow = new WindowInteropHelper(rig.CreatedWindows[1]).Handle;
        OverlayTestThread.DemoteFromTopmost(secondWindow);

        rig.ForegroundChanged!(IntPtr.Zero, 3, IntPtr.Zero, 0, 0, 0, 0);
        StaTestThread.DrainDispatcher();

        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("Could not restore the Pointling overlay's topmost position"));
        Assert.True(OverlayTestThread.IsTopmost(secondWindow));
    });

    [Fact]
    public void AForegroundChange_WhileHiddenOrAfterDispose_RaisesNothing() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);

        // Hidden overlays have no HWND yet: raising them would fail and warn.
        rig.ForegroundChanged!(IntPtr.Zero, 3, IntPtr.Zero, 0, 0, 0, 0);
        StaTestThread.DrainDispatcher();

        // Queued, then disposed before it runs; and one arriving after the dispose.
        rig.Manager.ShowTransiently();
        rig.ForegroundChanged(IntPtr.Zero, 3, IntPtr.Zero, 0, 0, 0, 0);
        rig.Manager.Dispose();
        rig.ForegroundChanged(IntPtr.Zero, 3, IntPtr.Zero, 0, 0, 0, 0);
        StaTestThread.DrainDispatcher();

        Assert.DoesNotContain(rig.TraceCapture.Messages, message => message.Contains("topmost"));
        Assert.All(rig.CreatedWindows, window => Assert.False(window.IsVisible));
    });

    // --- CursorOverlayManager: showing, rebuilding ---------------------------------------------------------------------

    [Fact]
    public void OverlaysThatFailToWarmUp_AreReported_AndStayHidden() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new() { FailToShow = true };
        rig.Start(isCursorAlwaysVisible: false);

        rig.Manager.WarmUp();
        StaTestThread.DrainDispatcher();

        Assert.Equal(2, rig.TraceCapture.Messages.Count(message => message.Contains("Could not warm up a Pointling overlay")));
        Assert.False(rig.Manager.IsOverlayVisible);
    });

    [Fact]
    public void OverlaysThatFailToShowForAPress_AreReported() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new() { FailToShow = true };
        rig.Start(isCursorAlwaysVisible: false);

        rig.Manager.ShowTransiently();

        Assert.Equal(2, rig.TraceCapture.Messages.Count(message => message.Contains("Could not show a Pointling overlay")));
        Assert.True(rig.Manager.IsOverlayVisible); // The buddy's state still follows the press; only the windows are missing.
    });

    [Fact]
    public void WarmUpWithShowClickyOn_LeavesTheFadingInOverlaysUp() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: true);

        rig.Manager.WarmUp();
        StaTestThread.DrainDispatcher();

        Assert.True(rig.Manager.IsOverlayVisible);
        Assert.All(rig.CreatedWindows, window => Assert.True(window.IsVisible));
    });

    [Fact]
    public void TheTransientHide_WaitsForAPointingFlightToLand() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        Point mouse = rig.MiddleOf(0), target = rig.MiddleOf(1);
        rig.Manager.ShowTransiently();
        rig.Manager.PointAt(target.X, target.Y, null);
        rig.Manager.ScheduleTransientHide();

        for (int frame = 0; frame < 10; frame++) rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 0.15);
        Assert.True(rig.Manager.IsPointing);
        Assert.True(rig.Manager.IsOverlayVisible); // 1.5 s passed, but the buddy is still out pointing.

        for (int frame = 0; frame < 200 && rig.Manager.IsOverlayVisible; frame++) rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 0.05);
        Assert.False(rig.Manager.IsOverlayVisible); // Back at the mouse, then a second, then the fade.
    });

    [Fact]
    public void VoiceAndReplyUpdates_ReachEveryOverlay() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        Point mouse = rig.MiddleOf(0);
        rig.Manager.ShowTransiently();

        rig.Manager.SetVoiceState(Clicky.Windows.Companion.CompanionVoiceState.Listening); // No one subscribed to the status: fine.
        rig.Manager.SetAudioPowerLevel(1);
        for (int frame = 0; frame < 30; frame++) rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 1.0 / 60);
        double middleBarHeight = ((Rectangle)rig.CreatedWindows[0].BlueCursorView.ListeningWaveform.Children[2]).Height;
        Assert.InRange(middleBarHeight, 12.9, 14.5); // Loud speech: tall bars.

        rig.Manager.ShowResponseText("hello");
        Assert.True(rig.Manager.IsShowingResponse);
        rig.Manager.HideResponse();
        Assert.False(rig.Manager.IsShowingResponse);
        rig.Manager.RebuildOverlayWindows();
        Assert.All(rig.CreatedWindows.Skip(2), window => Assert.False(window.IsShowingResponse)); // Nothing to bring back.
    });

    [Fact]
    public void WarmUpWhileShown_LeavesTheOverlaysUp() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();

        rig.Manager.WarmUp();
        StaTestThread.DrainDispatcher();

        Assert.True(rig.Manager.IsOverlayVisible);
        Assert.All(rig.CreatedWindows, window => Assert.True(window.IsVisible));
    });

    [Fact]
    public void ARebuildThatFails_ClosesTheNewOverlays_AndKeepsTheOldOnes() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();
        List<CursorOverlayWindow> previousWindows = [.. rig.CreatedWindows];

        rig.FailToShow = true;
        rig.Manager.RebuildOverlayWindows();

        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("keeping the previous windows"));
        Assert.All(previousWindows, window => Assert.True(window.IsVisible));
        CursorOverlayWindow failedWindow = rig.CreatedWindows[2];
        Assert.Null(PresentationSource.FromVisual(failedWindow)); // Closed.
        Assert.Equal(3, rig.CreatedWindows.Count); // It stopped at the first window that failed.
    });

    [Fact]
    public void ARebuildMidFadeIn_StartsWhereTheOldOverlaysWere_WithTheReplyStillShowing() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: true); // The first appearance fades in over 2 s.
        Point mouse = rig.MiddleOf(0);
        rig.Manager.ShowResponseText("still talking");

        rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 1.0);
        Assert.Equal(0.25, rig.CreatedWindows[0].Opacity, 6); // Eased in: (1/2)^2.

        rig.Monitors = [rig.Monitors[0]]; // A monitor was unplugged.
        rig.Manager.RebuildOverlayWindows();

        CursorOverlayWindow newWindow = rig.CreatedWindows[^1];
        Assert.Equal(3, rig.CreatedWindows.Count);
        Assert.True(newWindow.IsVisible);
        Assert.Equal(0.25, newWindow.Opacity, 6);
        Assert.Equal("still talking", newWindow.BlueCursorView.ResponseBubbleText.Text);
        Assert.All(rig.CreatedWindows.Take(2), oldWindow => Assert.Null(PresentationSource.FromVisual(oldWindow)));

        rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 1.5); // Past the 2 s: fully in, and the fade is over.
        Assert.Equal(1, newWindow.Opacity);
        newWindow.Opacity = 0.5;
        rig.Manager.AdvanceFrame(mouse.X, mouse.Y, 0.1);
        Assert.Equal(0.5, newWindow.Opacity); // Nothing fades any more.
    });

    [Fact]
    public void ARebuildWithNoOverlaysYet_ShowsTheNewOnesFullyOpaque() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new() { FailToCreate = true };
        rig.Start(isCursorAlwaysVisible: false);
        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("Could not rebuild Pointling overlays"));
        Assert.Empty(rig.CreatedWindows);
        rig.Manager.ShowTransiently(); // Visible, with nothing to show yet.

        rig.FailToCreate = false;
        rig.Manager.RebuildOverlayWindows();

        Assert.Equal(2, rig.CreatedWindows.Count);
        Assert.All(rig.CreatedWindows, window => { Assert.True(window.IsVisible); Assert.Equal(1, window.Opacity); });
    });

    // --- CursorOverlayManager: drawing and pointing across monitors ----------------------------------------------------

    [Fact]
    public void MarksAndPointsOnNoMonitor_AreSkippedWithAWarning() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();

        rig.Manager.Draw(new ScreenMark(ScreenMarkKind.Ring, [new Point(5_000_000, 5_000_000)]) { Radius = 20 });
        rig.Manager.PointAt(5_000_000, 5_000_000, "nowhere");

        Assert.False(rig.Manager.HasDrawing);
        Assert.False(rig.Manager.IsPointing);
        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("can't draw a Ring"));
        Assert.Contains(rig.TraceCapture.Messages, message => message.Contains("can't point at"));
    });

    [Fact]
    public void PointingOnAnotherMonitor_DropsTheFirstOnesPointing() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();
        Point first = rig.MiddleOf(0), second = rig.MiddleOf(1);

        rig.Manager.PointAt(first.X, first.Y, "here");
        Assert.True(rig.CreatedWindows[0].IsPointing);
        rig.Manager.PointAt(second.X, second.Y, "there");

        Assert.False(rig.CreatedWindows[0].IsPointing);
        Assert.True(rig.CreatedWindows[1].IsPointing);
    });

    [Fact]
    public void TheHighlightTrail_ShowsOnTheMonitorItStartsOn_AndHidesEverywhere() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        Point second = rig.MiddleOf(1);
        int TrailCount(int windowIndex) => rig.CreatedWindows[windowIndex].ScreenDrawingLayer.Children.OfType<Polyline>().Count();

        rig.Manager.ShowHighlightTrail([second]);
        Assert.Equal(0, TrailCount(1)); // Hidden overlays draw nothing.

        rig.Manager.ShowTransiently();
        rig.Manager.ShowHighlightTrail([]);
        rig.Manager.ShowHighlightTrail([new Point(5_000_000, 5_000_000), second]); // Starts on no monitor.
        Assert.Equal(0, TrailCount(0) + TrailCount(1));

        rig.Manager.ShowHighlightTrail([second, new Point(second.X + 10, second.Y)]);
        Assert.Equal((0, 1), (TrailCount(0), TrailCount(1)));
        Assert.False(rig.Manager.HasDrawing); // A trail is not a mark: it doesn't hold the overlay up.

        rig.Manager.HideHighlightTrail();
        Assert.Equal(0, TrailCount(1));
    });

    [Fact]
    public void RemoveMarks_TakesOnlyThatKindOffEveryMonitor() => OverlayTestThread.Run(() =>
    {
        using ManagerRig rig = new();
        rig.Start(isCursorAlwaysVisible: false);
        rig.Manager.ShowTransiently();
        Point first = rig.MiddleOf(0), second = rig.MiddleOf(1);
        rig.Manager.Draw(new ScreenMark(ScreenMarkKind.TargetRing, [first]) { Radius = 20 });
        rig.Manager.Draw(new ScreenMark(ScreenMarkKind.TargetRing, [second]) { Radius = 20 });
        rig.Manager.Draw(new ScreenMark(ScreenMarkKind.Label, [second]) { Text = "stays" });

        rig.Manager.RemoveMarks(ScreenMarkKind.TargetRing);

        Assert.False(rig.CreatedWindows[0].ScreenDrawingLayer.HasMarks);
        Assert.Single(rig.CreatedWindows[1].ScreenDrawingLayer.Children);
        Assert.True(rig.Manager.HasDrawing);
    });

    [Fact]
    public void BlueCursorView_LoadsItsXamlOnce() => StaTestThread.Run(() =>
    {
        BlueCursorView blueCursorView = new();
        object firstContent = blueCursorView.Content;

        blueCursorView.InitializeComponent();

        Assert.Same(firstContent, blueCursorView.Content);
    });

    // --- PointingTestTour ----------------------------------------------------------------------------------------------

    [Fact]
    public void TheTour_VisitsEverySpotInOrder_ThenLetsTheBuddyGo() => StaTestThread.Run(() =>
    {
        using TourRig rig = new(isCursorAlwaysVisible: false);
        List<string> targetLabels = PointingTestTour.BuildTargets(rig.Catalog.Monitors).Select(target => target.Label).ToList();
        List<string> visitedLabels = [];
        PointingTestTour tour = rig.Tour(() =>
        {
            // The bubble types its label out letter by letter; count a stop once it is fully written.
            string pointingLabel = rig.PointingBubbleText();
            if (targetLabels.Contains(pointingLabel) && (visitedLabels.Count == 0 || visitedLabels[^1] != pointingLabel)) visitedLabels.Add(pointingLabel);
            rig.Step(0.1);
            return Task.CompletedTask;
        });

        tour.Run();

        Assert.Equal(targetLabels, visitedLabels);
        Assert.True(rig.Manager.IsOverlayVisible);
        rig.Step(1.1);
        rig.Step(0.5);
        Assert.False(rig.Manager.IsOverlayVisible); // The transient hide was scheduled at the end.
    });

    [Fact]
    public void ClicksWhileTheTourRuns_AreIgnored() => StaTestThread.Run(() =>
    {
        using TourRig rig = new(isCursorAlwaysVisible: false);
        int waitDepth = 0, deepestWait = 0, waits = 0;
        PointingTestTour tour = null!;
        tour = rig.Tour(() =>
        {
            waitDepth++;
            deepestWait = Math.Max(deepestWait, waitDepth);
            if (waits++ == 0) tour.Run(); // A second click: it must not start a second tour inside this one.
            rig.Step(0.1);
            waitDepth--;
            return Task.CompletedTask;
        });

        tour.Run();

        Assert.Equal(1, deepestWait);
        Assert.False(rig.Manager.IsPointing);
    });

    [Fact]
    public void HidingClickyMidTour_StopsTheTour_AndItCanRunAgain() => StaTestThread.Run(() =>
    {
        using TourRig rig = new(isCursorAlwaysVisible: true);
        int waits = 0;
        PointingTestTour tour = rig.Tour(() =>
        {
            waits++;
            rig.Manager.SetCursorAlwaysVisible(true);
            rig.Manager.SetCursorAlwaysVisible(false); // "Show Clicky" off: the overlays hide and pointing stops.
            return Task.CompletedTask;
        });

        tour.Run();
        Assert.Equal(1, waits);
        Assert.False(rig.Manager.IsOverlayVisible);

        tour.Run(); // Not stuck as "running".
        Assert.Equal(2, waits);
    });

    [Fact]
    public void AnErrorMidTour_IsReported_AndTheTourCanRunAgain() => StaTestThread.Run(() =>
    {
        using TourRig rig = new(isCursorAlwaysVisible: false);
        using ThreadTraceCapture traceCapture = new();
        int waits = 0;
        PointingTestTour tour = rig.Tour(() =>
        {
            waits++;
            rig.Manager.SetCursorAlwaysVisible(true);
            rig.Manager.SetCursorAlwaysVisible(false); // Ends the second run quietly.
            throw new InvalidOperationException("the overlay went away");
        });

        tour.Run();
        Assert.Contains(traceCapture.Messages, message => message.Contains("Pointling pointing test stopped: the overlay went away"));
        tour.Run();
        Assert.Equal(2, waits);
    });

    [Fact]
    public void TheAppsTour_WaitsATenthOfASecondBetweenChecks() => StaTestThread.Run(() =>
    {
        using TourRig rig = new(isCursorAlwaysVisible: true);
        PointingTestTour tour = new(rig.Manager, rig.Catalog);

        tour.Run();
        Assert.True(rig.Manager.IsPointing); // Now waiting on Task.Delay(100).
        rig.Manager.SetCursorAlwaysVisible(false);

        // Once the wait is over the tour sees the hidden overlay and stops; a new click then starts a new tour.
        Assert.True(OverlayTestThread.PumpUntil(() =>
        {
            tour.Run();
            return rig.Manager.IsOverlayVisible;
        }, TimeSpan.FromSeconds(10)));
    });
}

/// <summary>A manager on the real monitors (the tour's targets come from the catalog) with fake hooks, its windows kept.</summary>
file sealed class TourRig : IDisposable
{
    public readonly DisplayMonitorCatalog Catalog = new();
    public readonly CursorOverlayManager Manager;
    private readonly List<CursorOverlayWindow> createdWindows = [];

    public TourRig(bool isCursorAlwaysVisible)
    {
        Manager = new CursorOverlayManager(Catalog, isCursorAlwaysVisible, () => Catalog.Monitors,
            (displayMonitor, requestMonitorRefresh) =>
            {
                CursorOverlayWindow window = new(displayMonitor, requestMonitorRefresh);
                createdWindows.Add(window);
                return window;
            },
            _ => new IntPtr(1), _ => true);
    }

    public PointingTestTour Tour(Func<Task> waitBeforeCheckingAgain) => new(Manager, Catalog, waitBeforeCheckingAgain);

    /// <summary>One frame, with the mouse resting in the first monitor's top-left corner.</summary>
    public void Step(double elapsedSeconds)
    {
        PixelRect bounds = Catalog.Monitors[0].Bounds;
        Manager.AdvanceFrame(bounds.Left + 5, bounds.Top + 5, elapsedSeconds);
    }

    public string PointingBubbleText() =>
        createdWindows.Where(window => window.IsPointing).Select(window => window.BlueCursorView.PointingBubbleText.Text).FirstOrDefault() ?? "";

    public void Dispose()
    {
        Manager.Dispose();
        Catalog.Dispose();
    }
}

/// <summary>A manager on two small off-screen monitors side by side, with fake hooks and a window factory that can fail.</summary>
file sealed class ManagerRig : IDisposable
{
    public readonly DisplayMonitorCatalog Catalog = new();
    public readonly ThreadTraceCapture TraceCapture = new();
    public IReadOnlyList<DisplayMonitor> Monitors = [OverlayTestThread.OffScreenMonitor(-20000), OverlayTestThread.OffScreenMonitor(-19800)];
    public readonly List<CursorOverlayWindow> CreatedWindows = [];
    public readonly List<IntPtr> RemovedHooks = [];
    public bool FailToCreate { get; set; }
    public bool FailToShow { get; set; }
    public IntPtr Hook { get; init; } = new(0x5EED);
    public bool RemoveSucceeds { get; init; } = true;
    public CursorOverlayManager.WinEventCallback? ForegroundChanged;
    public CursorOverlayManager Manager = null!;

    public void Start(bool isCursorAlwaysVisible) =>
        Manager = new CursorOverlayManager(Catalog, isCursorAlwaysVisible, () => Monitors, CreateWindow,
            callback => { ForegroundChanged = callback; return Hook; },
            hook => { RemovedHooks.Add(hook); return RemoveSucceeds; });

    public Point MiddleOf(int monitorIndex)
    {
        PixelRect bounds = Monitors[monitorIndex].Bounds;
        return new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
    }

    private CursorOverlayWindow CreateWindow(DisplayMonitor displayMonitor, Action requestMonitorRefresh)
    {
        if (FailToCreate) throw new Win32Exception(5, "No window for this monitor.");
        CursorOverlayWindow window = new(displayMonitor, requestMonitorRefresh,
            FailToShow ? OverlayTestThread.FailingCalls("affinity") : OverlayTestThread.WorkingCalls);
        CreatedWindows.Add(window);
        return window;
    }

    public void Dispose()
    {
        Manager?.Dispose();
        foreach (CursorOverlayWindow window in CreatedWindows) OverlayTestThread.CloseQuietly(window);
        Catalog.Dispose();
        TraceCapture.Dispose();
    }
}

/// <summary>Records the trace messages written on the thread that made it (other tests trace in parallel).</summary>
internal sealed class ThreadTraceCapture : TraceListener
{
    private readonly int threadId = Environment.CurrentManagedThreadId;
    private readonly List<string> messages = [];

    public ThreadTraceCapture() => Trace.Listeners.Add(this);

    public IReadOnlyList<string> Messages
    {
        get { lock (messages) return [.. messages]; }
    }

    public override void Write(string? message) => Record(message);

    public override void WriteLine(string? message) => Record(message);

    private void Record(string? message)
    {
        if (message is null || Environment.CurrentManagedThreadId != threadId) return;
        lock (messages) messages.Add(message);
    }

    protected override void Dispose(bool disposing)
    {
        Trace.Listeners.Remove(this);
        base.Dispose(disposing);
    }
}

/// <summary>An STA thread that sees physical pixels (PerMonitorV2, as the app does), plus Win32 helpers for overlay tests.</summary>
file static class OverlayTestThread
{
    public static void Run(Action testAction) => StaTestThread.Run(() =>
    {
        IntPtr previousDpiContext = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try { testAction(); }
        finally { SetThreadDpiAwarenessContext(previousDpiContext); }
    });

    /// <summary>A 200x150 monitor far outside any real desktop, so test overlays are never seen.</summary>
    public static DisplayMonitor OffScreenMonitor(int left)
    {
        PixelRect bounds = new(left, -20000, left + 200, -19850);
        return new DisplayMonitor("TESTDISPLAY" + left, bounds, bounds, 96, 96, false);
    }

    public static readonly CursorOverlayWindow.NativeWindowCalls WorkingCalls = new(SetWindowLong, SetWindowDisplayAffinity, SetWindowPos);

    public static CursorOverlayWindow.NativeWindowCalls FailingCalls(string failingCall) => failingCall switch
    {
        "style" => WorkingCalls with { SetWindowLong = (_, _, _) => Fail(0) },
        "affinity" => WorkingCalls with { SetWindowDisplayAffinity = (_, _) => Fail(false) },
        _ => WorkingCalls with { SetWindowPos = (_, _, _, _, _, _, _) => Fail(false) },
    };

    private static T Fail<T>(T failedResult)
    {
        Marshal.SetLastPInvokeError((int)5);
        return failedResult;
    }

    /// <summary>Closes a window that may be closed already or half-created by a failed Show.</summary>
    public static void CloseQuietly(Window window)
    {
        try { window.Close(); }
        catch (InvalidOperationException) { }
    }

    public static bool PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) return false;
            System.Windows.Threading.DispatcherFrame frame = new();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        return true;
    }

    public static void DemoteFromTopmost(IntPtr windowHandle) => Assert.True(SetWindowPos(windowHandle, new IntPtr(-2), 0, 0, 0, 0, 0x0013));

    public static bool IsTopmost(IntPtr windowHandle) => (GetWindowLong(windowHandle, -20) & 0x00000008) != 0;

    public static PixelRect ReadWindowBounds(IntPtr windowHandle)
    {
        Assert.True(GetWindowRect(windowHandle, out NativeRect windowRect));
        return new PixelRect(windowRect.Left, windowRect.Top, windowRect.Right, windowRect.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr windowHandle, int index, int newValue);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr windowHandle, uint displayAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr windowHandle, IntPtr insertAfter, int left, int top, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect windowRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr windowHandle);
}
