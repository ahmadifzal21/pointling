using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Clicky.Windows.Overlay;

/// <summary>
/// Owns whether Pointling's windows show in screen captures (like the Mac's SCContentFilter): registered windows are hidden,
/// except while the very first tour is open, when they show in screen shares; even then Pointling's own captures hide them first.
/// </summary>
internal static class CaptureExclusion
{
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    // A window's setting changes only on its own thread; all of Pointling's windows, the guide and its captures run on its
    // one UI thread, so the state is per thread (each test thread gets its own).
    [ThreadStatic] private static List<RegisteredWindow>? registeredWindows;
    [ThreadStatic] private static bool isFirstTourShowing;
    [ThreadStatic] private static int ownCapturesInProgress;

    /// <summary>The Win32 call; tests stand in one that fails.</summary>
    internal static Func<IntPtr, uint, bool> SetDisplayAffinity = SetWindowDisplayAffinity;

    private static List<RegisteredWindow> WindowsOfThisThread => registeredWindows ??= [];

    /// <summary>
    /// Hidden for good, the first tour included (the meeting window). Best effort: older Windows shows the window in
    /// captures. A failure is logged, so a screenshot that shows it is explained.
    /// </summary>
    internal static void Exclude(IntPtr windowHandle, string windowName)
    {
        if (!SetDisplayAffinity(windowHandle, WdaExcludeFromCapture))
            LogCouldNotExclude(windowName);
    }

    /// <summary>
    /// Hides every WPF context menu and tooltip of the app, the first tour included: each is a window of its own, so the
    /// meeting window's devices or speakers would otherwise show in a screen share. Call once, at start-up. A submenu opens
    /// in a popup of its own that this doesn't reach, so Pointling's menus have none.
    /// </summary>
    internal static void ExcludeMenusAndTooltips()
    {
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(ExcludeOpenedPopup), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler(ExcludeOpenedPopup), handledEventsToo: true);
    }

    private static void ExcludeOpenedPopup(object sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual((Visual)sender) is HwndSource popup)
            Exclude(popup.Handle, "menu or tooltip");
    }

    /// <summary>
    /// Applies the current setting to a window that has its handle, then switches it with the first tour until it closes.
    /// A window that can't be hidden is logged and left alone.
    /// </summary>
    internal static void Register(Window window, string windowName, Func<IntPtr, uint, bool>? setDisplayAffinity = null)
    {
        RegisteredWindow entry = new(new WindowInteropHelper(window).Handle, windowName, setDisplayAffinity);
        if (!Apply(entry, CurrentDisplayAffinity()))
            return;
        List<RegisteredWindow> windows = WindowsOfThisThread;
        windows.Add(entry);
        window.Closed += (_, _) => windows.Remove(entry);
    }

    /// <summary>While the very first tour is open, registered windows show in screen shares.</summary>
    internal static void SetFirstTourShowing(bool isShowing)
    {
        if (isFirstTourShowing == isShowing)
            return;
        isFirstTourShowing = isShowing;
        ApplyToAll();
    }

    /// <summary>
    /// Hides the registered windows before one of Pointling's own captures and shows them again when disposed; null when
    /// they're hidden already (outside the first tour).
    /// </summary>
    internal static IDisposable? HideDuringOwnCapture()
    {
        // shortcut: a capture already running when the first tour opens isn't hidden (only the start-up warm-up can be, and it throws its picture away); count every capture if a real one ever can.
        if (!isFirstTourShowing)
            return null;
        ownCapturesInProgress++;
        ApplyToAll();
        WaitForTwoDesktopFrames();
        return new ShownAgainWhenDisposed();
    }

    private static uint CurrentDisplayAffinity() => isFirstTourShowing && ownCapturesInProgress == 0 ? WdaNone : WdaExcludeFromCapture;

    private static void ApplyToAll()
    {
        uint affinity = CurrentDisplayAffinity();
        foreach (RegisteredWindow window in WindowsOfThisThread)
            Apply(window, affinity);
    }

    private static bool Apply(RegisteredWindow window, uint affinity)
    {
        if ((window.OwnSetDisplayAffinity ?? SetDisplayAffinity)(window.Handle, affinity))
            return true;
        if (affinity == WdaExcludeFromCapture)
            LogCouldNotExclude(window.Name);
        else
            Trace.TraceWarning($"Could not show the {window.Name} in screen shares.");
        return false;
    }

    private static void LogCouldNotExclude(string windowName) =>
        Trace.TraceWarning($"Could not exclude the {windowName} from screen capture: it may show in screenshots the model sees.");

    // Two flushes because the frame being drawn when the setting changed may not include it; the cap because this runs on
    // the UI thread and DwmFlush has no timeout.
    [ExcludeFromCodeCoverage(Justification = "Waits on the real desktop compositor.")]
    private static void WaitForTwoDesktopFrames() =>
        Task.Run([ExcludeFromCodeCoverage] static () => { DwmFlush(); DwmFlush(); }).Wait(TimeSpan.FromMilliseconds(200));

    private sealed record RegisteredWindow(IntPtr Handle, string Name, Func<IntPtr, uint, bool>? OwnSetDisplayAffinity);

    private sealed class ShownAgainWhenDisposed : IDisposable
    {
        public void Dispose()
        {
            ownCapturesInProgress--;
            ApplyToAll();
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
