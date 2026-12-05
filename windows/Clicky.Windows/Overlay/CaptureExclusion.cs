using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clicky.Windows.Overlay;

/// <summary>Keeps Pointling's own windows out of the screenshots the model sees (like the Mac's SCContentFilter).</summary>
internal static class CaptureExclusion
{
    private const uint WdaExcludeFromCapture = 0x00000011;

    /// <summary>The Win32 call; tests stand in one that fails.</summary>
    internal static Func<IntPtr, uint, bool> SetDisplayAffinity = SetWindowDisplayAffinity;

    /// <summary>Best effort: older Windows shows the window in captures. A failure is logged, so a screenshot that shows it is explained.</summary>
    internal static void Exclude(IntPtr windowHandle, string windowName)
    {
        if (!SetDisplayAffinity(windowHandle, WdaExcludeFromCapture))
            Trace.TraceWarning($"Could not exclude the {windowName} from screen capture: it may show in screenshots the model sees.");
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
}
