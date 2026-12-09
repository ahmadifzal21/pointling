using System.Diagnostics.CodeAnalysis;
using System.Windows.Automation;
using Clicky.Windows.Display;

namespace Clicky.Windows.Tray;

/// <summary>One button of the notification area as UI Automation lists it: an app's icon, or one of Windows' own (the ^ first).</summary>
internal sealed record TrayButton(string Name, bool IsAppIcon, PixelRect Bounds);

/// <summary>Where Pointling's tray icon is (on the taskbar or in the open hidden-icons flyout), else where the ^ that opens the flyout is.</summary>
internal sealed record TrayIconLocation(PixelRect? Icon, PixelRect? Chevron);

/// <summary>
/// Finds Pointling's tray icon exactly through UI Automation, the interface screen readers use: Explorer lists each tray icon
/// as a button named by its tooltip, with its place on screen. While the icon sits in the closed hidden-icons flyout, the ^
/// button is found instead. Read on a worker thread every half second while the guide asks (<see cref="Track"/>), so the guide
/// can follow the user opening the flyout; <see cref="Latest"/> is null while not tracking or when Explorer can't be read.
/// </summary>
internal sealed class TrayIconLocator(Func<TrayIconLocation?> read, TimeSpan interval)
{
    private CancellationTokenSource? tracking;
    private volatile TrayIconLocation? latest;

    public TrayIconLocation? Latest => latest;

    /// <summary>Starts (with one read at once, so the first ring is right) or stops following the icon.</summary>
    public void Track(bool isOn)
    {
        if (isOn == (tracking is not null)) return;
        if (!isOn)
        {
            tracking!.Cancel();
            tracking = null;
            latest = null;
            return;
        }
        tracking = new CancellationTokenSource();
        latest = SafeRead();
        _ = FollowAsync(tracking.Token);
    }

    private async Task FollowAsync(CancellationToken cancellation)
    {
        while (true)
        {
            try
            {
                await Task.Delay(interval, cancellation);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            TrayIconLocation? found = await Task.Run(SafeRead);
            if (!cancellation.IsCancellationRequested) latest = found;
        }
    }

    private TrayIconLocation? SafeRead()
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null; // Explorer restarting or the flyout closing mid-read (UIA throws several kinds): the guide falls back to its estimate.
        }
    }

    /// <summary>The icon named <paramref name="iconName"/> (open flyout first, then the taskbar), else the ^ (Windows' first tray button).</summary>
    internal static TrayIconLocation Choose(IReadOnlyList<TrayButton> taskbar, IReadOnlyList<TrayButton> flyout, string iconName)
    {
        PixelRect? icon = flyout.Concat(taskbar).FirstOrDefault(button => button.IsAppIcon && button.Bounds.Width > 0 && button.Name.Trim() == iconName)?.Bounds;
        PixelRect? chevron = icon is null ? taskbar.FirstOrDefault(button => !button.IsAppIcon && button.Bounds.Width > 0)?.Bounds : null;
        return new TrayIconLocation(icon, chevron);
    }

    /// <summary>Reads the main taskbar's tray buttons and the hidden-icons flyout's (when open) from Explorer.</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the real taskbar through UI Automation; the choice is Choose, tested with fixed lists.")]
    public static TrayIconLocation ReadFromTaskbar(string iconName)
    {
        AutomationElement root = AutomationElement.RootElement;
        AutomationElement? taskbar = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
        AutomationElement? flyout = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "TopLevelWindowForOverflowXamlIsland"));
        return Choose(Buttons(taskbar), Buttons(flyout), iconName);
    }

    [ExcludeFromCodeCoverage(Justification = "Part of ReadFromTaskbar.")]
    private static List<TrayButton> Buttons(AutomationElement? parent)
    {
        if (parent is null) return [];
        // Apps' icons are "NotifyItemIcon"; Windows' own (^, network, volume, clock) are "SystemTrayIcon".
        OrCondition trayButton = new(new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon"));
        List<TrayButton> buttons = [];
        foreach (AutomationElement element in parent.FindAll(TreeScope.Descendants, trayButton))
        {
            System.Windows.Rect bounds = element.Current.BoundingRectangle;
            PixelRect pixels = bounds.IsEmpty ? default : new((int)bounds.Left, (int)bounds.Top, (int)bounds.Right, (int)bounds.Bottom);
            buttons.Add(new TrayButton(element.Current.Name ?? "", element.Current.AutomationId == "NotifyItemIcon", pixels));
        }
        return buttons;
    }
}
