using Clicky.Windows.Display;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>Picking Pointling's tray icon (or the ^) from Explorer's tray buttons, and following it while the guide asks.</summary>
public sealed class TrayIconLocatorTests
{
    private static readonly PixelRect ChevronRect = new(1939, 1504, 2003, 1600);
    private static readonly PixelRect FlyoutIcon = new(1931, 1310, 2011, 1390);
    private static readonly TrayButton Chevron = new("Show Hidden Icons", false, ChevronRect);
    private static readonly TrayButton Clock = new("Clock 01:20 AM", false, new PixelRect(2349, 1504, 2488, 1600));

    [Fact]
    public void TheIcon_IsFoundByItsTooltip_InTheOpenFlyoutOrOnTheTaskbar_ElseTheChevron()
    {
        TrayButton inFlyout = new("Pointling 1.3.0", true, FlyoutIcon);
        Assert.Equal(new TrayIconLocation(FlyoutIcon, null), TrayIconLocator.Choose([Chevron, Clock], [new(" tl;dv", true, default), inFlyout], "Pointling 1.3.0"));

        PixelRect onTaskbar = new(1800, 1504, 1848, 1600);
        Assert.Equal(new TrayIconLocation(onTaskbar, null),
            TrayIconLocator.Choose([Chevron, new(" Pointling 1.3.0 ", true, onTaskbar), Clock], [], "Pointling 1.3.0"));

        // Closed flyout: the ^ (Windows' first own button). An app or system button with no place on screen is skipped.
        Assert.Equal(new TrayIconLocation(null, ChevronRect),
            TrayIconLocator.Choose([new("Pointling 1.3.0", true, default), new("Hidden", false, default), Chevron, Clock], [], "Pointling 1.3.0"));
        Assert.Equal(new TrayIconLocation(null, null), TrayIconLocator.Choose([new("Pointling", true, onTaskbar)], [], "Pointling 1.3.0"));
        Assert.Equal(new TrayIconLocation(null, ChevronRect), TrayIconLocator.Choose([Chevron, new("Clicky", false, onTaskbar)], [], "Pointling 1.3.0"));
    }

    [Fact]
    public void Tracking_ReadsAtOnce_FollowsChanges_AndForgetsWhenStopped()
    {
        TrayIconLocation where = new(null, ChevronRect);
        int reads = 0;
        bool isExplorerRestarting = false;
        TrayIconLocator locator = new(() => { reads++; return isExplorerRestarting ? throw new InvalidOperationException("Explorer restarting") : where; },
            TimeSpan.FromMilliseconds(10));
        Assert.Null(locator.Latest); // Not tracking.
        locator.Track(false); // Off while off: nothing to stop.

        locator.Track(true);
        Assert.Equal(where, locator.Latest); // Read at once.
        locator.Track(true); // Already on: no second loop.
        // Reads keep failing until the null is seen: a single failed read lasts only one 10 ms interval, which a busy test thread can miss.
        isExplorerRestarting = true;
        Assert.True(SpinWait.SpinUntil(() => locator.Latest is null, TimeSpan.FromSeconds(5)), "a failed read should give null");
        isExplorerRestarting = false;
        where = new TrayIconLocation(FlyoutIcon, null);
        Assert.True(SpinWait.SpinUntil(() => locator.Latest == where, TimeSpan.FromSeconds(5)), "the change was never seen");

        locator.Track(false);
        Assert.Null(locator.Latest);
        int readsWhenStopped = reads;
        Thread.Sleep(100);
        Assert.InRange(reads, readsWhenStopped, readsWhenStopped + 1); // At most a read already under way.
        Assert.Null(locator.Latest); // ...which isn't kept.
    }

    [Fact]
    public void TheResolver_RingsTheIconOrTheChevron_WhereExplorerSaysTheyAre()
    {
        DisplayMonitor monitor = new("M", new PixelRect(0, 0, 2560, 1600), new PixelRect(0, 0, 2560, 1504), 192, 192, true);
        TrayIconLocation where = new(null, ChevronRect);
        TrayIconLocator locator = new(() => where, TimeSpan.FromHours(1));
        Guide.GuideTargetResolver resolver = new(() => [], () => [monitor], trayIconLocator: locator);
        Guide.GuideTargetSpot estimate = resolver.Resolve(Guide.GuideTarget.TrayIcon)!; // Not tracking: the estimate.
        Assert.Null(estimate.Bubble);

        resolver.TrackTrayIcon(true);
        Assert.Equal(new Guide.GuideTargetSpot(ChevronRect, monitor, "Click here"), resolver.Resolve(Guide.GuideTarget.TrayIcon));
        Assert.Equal("Click here", resolver.Resolve(Guide.GuideTarget.MenuItem("Start meeting notes"))!.Bubble); // The ^ first, still.
        resolver.TrackTrayIcon(false);

        where = new TrayIconLocation(FlyoutIcon, null);
        resolver.TrackTrayIcon(true);
        Assert.Equal(new Guide.GuideTargetSpot(FlyoutIcon, monitor), resolver.Resolve(Guide.GuideTarget.TrayIcon));
        Assert.Equal("Right-click me", resolver.Resolve(Guide.GuideTarget.MenuItem("Start meeting notes"))!.Bubble);
        resolver.TrackTrayIcon(false);

        foreach (TrayIconLocation nowhere in new TrayIconLocation[] { new(new PixelRect(-500, -500, -400, -400), new PixelRect(-300, -300, -200, -200)), new(null, null) })
        {
            where = nowhere; // On no monitor, or nothing found.
            resolver.TrackTrayIcon(true);
            Assert.Equal(estimate, resolver.Resolve(Guide.GuideTarget.TrayIcon));
            resolver.TrackTrayIcon(false);
        }
        Guide.GuideTargetResolver withoutLocatorOrMenu = new(() => [], () => [monitor]);
        withoutLocatorOrMenu.TrackTrayIcon(true); // No locator: nothing to track.
        withoutLocatorOrMenu.BringIntoView(Guide.GuideTarget.MenuItem("Start meeting notes")); // No menu: nothing to open.
    }
}
