using System.Windows;
using System.Windows.Automation;
using Clicky.Windows.Display;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>Where a step's target is on screen, in physical virtual-screen pixels, and the monitor it is on.</summary>
/// <param name="Bubble">What the buddy says there instead of the step's own bubble (the ^ asks to be clicked first).</param>
internal sealed record GuideTargetSpot(PixelRect Bounds, DisplayMonitor Monitor, string? Bubble = null)
{
    public Point Center => new((Bounds.Left + Bounds.Right) / 2.0, (Bounds.Top + Bounds.Bottom) / 2.0);
}

/// <summary>
/// Finds a step's target. Clicky's own elements are looked up by AutomationId or accessible Name in its open windows, and
/// <see cref="UIElement.PointToScreen"/> gives physical pixels under PerMonitorV2. NotifyIcon keeps its icon id private, so
/// the tray icon is where the user last clicked it on the taskbar, else the notification-area end of the taskbar on the main monitor
/// (worked out like the companion panel's placement). Null when nothing is found.
/// </summary>
internal sealed class GuideTargetResolver
{
    /// <summary>The side of the square drawn around a point target, in DIPs.</summary>
    private const int PointTargetSizeDips = 32;

    private readonly Func<IEnumerable<Window>> openWindows;
    private readonly Func<IReadOnlyList<DisplayMonitor>> monitors;
    private readonly GuideTrayMenu? trayMenu;
    private readonly Tray.TrayIconLocator? trayIconLocator;
    private (int X, int Y)? lastTrayClick;

    public GuideTargetResolver(Func<IEnumerable<Window>> openWindows, Func<IReadOnlyList<DisplayMonitor>> monitors, GuideTrayMenu? trayMenu = null,
        Tray.TrayIconLocator? trayIconLocator = null)
    {
        this.trayIconLocator = trayIconLocator;
        this.openWindows = openWindows;
        this.monitors = monitors;
        this.trayMenu = trayMenu;
    }

    /// <summary>Remembers where the tray icon was clicked: the only reliable way to know where the icon is.</summary>
    public void Observe(GuideSignal signal)
    {
        if (signal is GuideSignal.TrayClicked trayClicked) lastTrayClick = (trayClicked.X, trayClicked.Y);
    }

    public GuideTargetSpot? Resolve(GuideTarget target) => target.Kind switch
    {
        GuideTargetKind.TrayIcon => ResolveTrayIcon(),
        GuideTargetKind.TrayMenuItem => ResolveTrayMenuItem(target.Name!) ?? (ResolveTrayIcon() is { } icon ? icon with { Bubble = icon.Bubble ?? "Right-click me" } : null),
        GuideTargetKind.OwnElement => ResolveOwnElement(target),
        _ => null
    };

    /// <summary>
    /// Scrolls one of Clicky's own elements into view (a Settings row below the fold) and lays it out, so its ring lands on it;
    /// a tray menu item's menu is opened at the tray icon.
    /// </summary>
    public void BringIntoView(GuideTarget target)
    {
        if (target.Kind == GuideTargetKind.TrayMenuItem && ResolveTrayIcon() is { } icon)
            trayMenu?.Open(new System.Drawing.Point((int)icon.Center.X, (int)icon.Center.Y));
        if (target.Kind != GuideTargetKind.OwnElement) return;
        foreach (Window window in openWindows())
        {
            if (!window.IsVisible || FindElement(window, target) is not { } element) continue;
            element.BringIntoView();
            element.UpdateLayout();
            return;
        }
    }

    /// <summary>Follows the tray icon exactly (through UI Automation) while a step points at it or its menu.</summary>
    public void TrackTrayIcon(bool isOn) => trayIconLocator?.Track(isOn);

    /// <summary>Closes the tray menu if the guide opened it.</summary>
    public void CloseTrayMenu() => trayMenu?.Close();

    /// <summary>The main monitor, else the first: where a card with no target goes.</summary>
    public DisplayMonitor? PrimaryMonitor => monitors().FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors().FirstOrDefault();

    /// <summary>A square the height of the item's row at its left end, so the ring is item-sized however wide the menu is.</summary>
    private GuideTargetSpot? ResolveTrayMenuItem(string text)
    {
        if (trayMenu?.ItemBounds(text) is not { } row || MonitorAt(row.Left, (row.Top + row.Bottom) / 2.0) is not { } monitor) return null;
        return new GuideTargetSpot(new PixelRect(row.Left, row.Top, row.Left + row.Height, row.Bottom), monitor);
    }

    /// <summary>
    /// The icon where Explorer says it is; while it hides in the closed flyout, the ^ that opens it ("Click here"); without
    /// UI Automation's answer, the last click on the taskbar strip, else the estimated notification-area end of the taskbar.
    /// </summary>
    private GuideTargetSpot? ResolveTrayIcon()
    {
        if (trayIconLocator?.Latest is { } location)
        {
            if (location.Icon is { } icon && MonitorAt(icon.Left, icon.Top) is { } iconMonitor) return new GuideTargetSpot(icon, iconMonitor);
            if (location.Chevron is { } chevron && MonitorAt(chevron.Left, chevron.Top) is { } chevronMonitor)
                return new GuideTargetSpot(chevron, chevronMonitor, "Click here");
        }
        // A click inside the work area was in the hidden-icons flyout, which closes again: nothing stays there.
        // shortcut: an overflowed or auto-hidden icon gets the estimate; upgrade to Shell_NotifyIconGetRect if that is not close enough.
        if (lastTrayClick is { } click && MonitorAt(click.X, click.Y) is { } clickMonitor && !IsInside(clickMonitor.WorkArea, click.X, click.Y))
            return new GuideTargetSpot(SquareAround(click.X, click.Y, clickMonitor), clickMonitor);
        if (PrimaryMonitor is not { } monitor) return null;

        PixelRect bounds = monitor.Bounds;
        PixelRect workArea = monitor.WorkArea;
        int size = (int)Math.Round(PointTargetSizeDips * monitor.DpiScaleX);
        // The tray sits at the bottom-right end of a horizontal taskbar and the bottom of a vertical one, about three icons
        // from the corner; an auto-hidden taskbar has no strip, so the point goes just inside the edge.
        (int x, int y) = CompanionPanelPlacement.DetectTaskbarEdge(bounds, workArea, bounds.Right - 1, bounds.Bottom - 1) switch
        {
            TaskbarEdge.Bottom => (bounds.Right - 3 * size, Middle(workArea.Bottom, bounds.Bottom, bounds.Bottom - size / 2)),
            TaskbarEdge.Top => (bounds.Right - 3 * size, Middle(bounds.Top, workArea.Top, bounds.Top + size / 2)),
            TaskbarEdge.Left => (Middle(bounds.Left, workArea.Left, bounds.Left + size / 2), bounds.Bottom - 3 * size),
            _ => (Middle(workArea.Right, bounds.Right, bounds.Right - size / 2), bounds.Bottom - 3 * size)
        };
        return new GuideTargetSpot(SquareAround(x, y, monitor), monitor);
    }

    private static bool IsInside(PixelRect rect, int x, int y) => x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;

    /// <summary>The middle of a taskbar strip, or <paramref name="whenEmpty"/> when there is no strip.</summary>
    private static int Middle(int stripStart, int stripEnd, int whenEmpty) => stripEnd > stripStart ? (stripStart + stripEnd) / 2 : whenEmpty;

    private static PixelRect SquareAround(int x, int y, DisplayMonitor monitor)
    {
        int halfSize = (int)Math.Round(PointTargetSizeDips * monitor.DpiScaleX / 2);
        return new PixelRect(x - halfSize, y - halfSize, x + halfSize, y + halfSize);
    }

    private GuideTargetSpot? ResolveOwnElement(GuideTarget target)
    {
        foreach (Window window in openWindows())
        {
            if (!window.IsVisible || !window.IsHitTestVisible || window.WindowState == WindowState.Minimized || FindElement(window, target) is not { } element) continue; // Not hit-testable: closing; minimized: on the taskbar, not on screen.
            Point topLeft = element.PointToScreen(new Point(0, 0));
            Point bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            PixelRect bounds = new((int)topLeft.X, (int)topLeft.Y, (int)Math.Ceiling(bottomRight.X), (int)Math.Ceiling(bottomRight.Y));
            if (MonitorAt((bounds.Left + bounds.Right) / 2.0, (bounds.Top + bounds.Bottom) / 2.0) is { } monitor) return new GuideTargetSpot(bounds, monitor);
        }
        return null;
    }

    /// <summary>The first shown element in the window's logical tree with the target's AutomationId or Name.</summary>
    private static FrameworkElement? FindElement(DependencyObject parent, GuideTarget target)
    {
        if (parent is FrameworkElement { IsVisible: true } element
            && ((target.AutomationId is not null && AutomationProperties.GetAutomationId(element) == target.AutomationId)
                || (target.Name is not null && AutomationProperties.GetName(element) == target.Name)))
            return element;
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (FindElement(child, target) is { } found) return found;
        }
        return null;
    }

    private DisplayMonitor? MonitorAt(double x, double y) => monitors().FirstOrDefault(monitor => monitor.Contains(x, y));
}
