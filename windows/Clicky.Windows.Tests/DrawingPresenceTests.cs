using System.Windows;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// How long Clicky's drawings stay on screen when nothing happens: the overlay is stepped frame by frame (60 fps of virtual time)
/// and each kind of mark is timed until it is gone. To tune it, change CursorOverlayManager.DrawingLifetimeSeconds /
/// DrawingFadeSeconds; the measured times are printed (dotnet test --logger "console;verbosity=detailed").
/// </summary>
public sealed class DrawingPresenceTests(ITestOutputHelper output)
{
    private const double FrameSeconds = 1.0 / 60;

    [Theory]
    [InlineData("Ring")]
    [InlineData("Box")]
    [InlineData("TargetRing")] // A guided step's circle fades too; it doesn't wait for the click.
    public void AMarkLeavesTheScreenAtTheDrawingLifetime(string kindName) => StaTestThread.Run(() =>
    {
        ScreenMarkKind kind = Enum.Parse<ScreenMarkKind>(kindName);
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        DisplayMonitor monitor = displayMonitorCatalog.Monitors[0];
        Point middle = new(monitor.Bounds.Left + monitor.Bounds.Width / 2, monitor.Bounds.Top + monitor.Bounds.Height / 2);
        cursorOverlayManager.ShowTransiently();
        cursorOverlayManager.Draw(new ScreenMark(kind, kind == ScreenMarkKind.Box ? [middle, new Point(middle.X + 60, middle.Y + 30)] : [middle])
            { Radius = 30 });

        double presentSeconds = 0;
        while (cursorOverlayManager.HasDrawing && presentSeconds < 600)
        {
            cursorOverlayManager.AdvanceFrame(middle.X, middle.Y, FrameSeconds);
            presentSeconds += FrameSeconds;
        }

        output.WriteLine($"{kind}: on screen {presentSeconds:F2} s (lifetime {CursorOverlayManager.DrawingLifetimeSeconds} s, " +
            $"fading over the last {CursorOverlayManager.DrawingFadeSeconds} s)");
        Assert.InRange(presentSeconds, CursorOverlayManager.DrawingLifetimeSeconds - FrameSeconds, CursorOverlayManager.DrawingLifetimeSeconds + 2 * FrameSeconds);
    });

    [Fact]
    public void AMarkLeavesTheScreenAtTheConfiguredDrawingTime() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false)
        {
            GetOverlaySettings = () => new OverlaySettings { DrawingSeconds = 5 } // overlay.drawingSeconds
        };
        DisplayMonitor monitor = displayMonitorCatalog.Monitors[0];
        Point middle = new(monitor.Bounds.Left + monitor.Bounds.Width / 2, monitor.Bounds.Top + monitor.Bounds.Height / 2);
        cursorOverlayManager.ShowTransiently();
        cursorOverlayManager.Draw(new ScreenMark(ScreenMarkKind.Ring, [middle]) { Radius = 30 });

        cursorOverlayManager.AdvanceFrame(middle.X, middle.Y, 4.9);
        Assert.True(cursorOverlayManager.HasDrawing);
        cursorOverlayManager.AdvanceFrame(middle.X, middle.Y, 0.2);
        Assert.False(cursorOverlayManager.HasDrawing);
    });

    [Fact]
    public void ANewMarkRestartsTheClock() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        DisplayMonitor monitor = displayMonitorCatalog.Monitors[0];
        Point middle = new(monitor.Bounds.Left + monitor.Bounds.Width / 2, monitor.Bounds.Top + monitor.Bounds.Height / 2);
        cursorOverlayManager.ShowTransiently();
        cursorOverlayManager.Draw(new ScreenMark(ScreenMarkKind.Ring, [middle]) { Radius = 30 });

        cursorOverlayManager.AdvanceFrame(middle.X, middle.Y, CursorOverlayManager.DrawingLifetimeSeconds - 1);
        cursorOverlayManager.Draw(new ScreenMark(ScreenMarkKind.Ring, [middle]) { Radius = 40 });
        cursorOverlayManager.AdvanceFrame(middle.X, middle.Y, CursorOverlayManager.DrawingLifetimeSeconds - 1);

        Assert.True(cursorOverlayManager.HasDrawing);
    });

    [Fact]
    public void TheDrawingFadesOut_ThenANewMarkBringsItBackToFull() => StaTestThread.Run(() =>
    {
        ScreenDrawingLayer layer = new();
        layer.Add(new ScreenMark(ScreenMarkKind.Box, [new Point(10, 10), new Point(50, 30)]));
        layer.Add(new ScreenMark(ScreenMarkKind.TargetRing, [new Point(100, 100)]) { Radius = 20 });

        layer.SetMarksOpacity(0.5);
        Assert.All(layer.Children.Cast<UIElement>(), mark => Assert.Equal(0.5, mark.Opacity));
        layer.SetMarksOpacity(1);
        Assert.All(layer.Children.Cast<UIElement>(), mark => Assert.Equal(1, mark.Opacity));
    });
}
