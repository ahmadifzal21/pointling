using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

public class CursorOverlayWarmUpTests
{
    [Fact]
    public void WarmUp_ShowsTheHiddenOverlaysOnce_AndHidesThemAfterTheRender() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        int statusChanges = 0;
        cursorOverlayManager.CompanionStatusChanged += (_, _) => statusChanges++;

        cursorOverlayManager.WarmUp();
        Assert.True(cursorOverlayManager.IsAnyOverlayWindowShown);
        StaTestThread.DrainDispatcher();

        Assert.False(cursorOverlayManager.IsAnyOverlayWindowShown);
        Assert.False(cursorOverlayManager.IsOverlayVisible);
        Assert.Equal(0, statusChanges); // Nobody (the panel) hears about it.
    });

    [Fact]
    public void APressDuringTheWarmUp_KeepsTheOverlaysShown() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);

        cursorOverlayManager.WarmUp();
        cursorOverlayManager.ShowTransiently();
        StaTestThread.DrainDispatcher();

        Assert.True(cursorOverlayManager.IsOverlayVisible);
        Assert.True(cursorOverlayManager.IsAnyOverlayWindowShown);
    });
}
