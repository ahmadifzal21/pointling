using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Clicky.Windows.Companion;

/// <summary>
/// The app in front: process id, process name and window title (E11 T11.19). Clicky's own windows never count as the front
/// app, since the user is always really working in something else.
/// </summary>
internal sealed record ForegroundAppInfo(int ProcessId, string ProcessName, string WindowTitle)
{
    /// <summary>The foreground window's app, or null when there is none or it is Clicky's own.</summary>
    public static ForegroundAppInfo? Read() => Read(GetForegroundWindow());

    /// <summary>The app that owns <paramref name="windowHandle"/>, or null for no window or one of Clicky's own.</summary>
    internal static ForegroundAppInfo? Read(IntPtr windowHandle)
    {
        int processId = ProcessIdOf(windowHandle);
        if (processId == 0 || processId == Environment.ProcessId) return null;
        StringBuilder title = new(512);
        GetWindowText(windowHandle, title, title.Capacity);
        return new ForegroundAppInfo(processId, ProcessNameOf(processId), title.ToString());
    }

    /// <summary>The process's name, or "unknown" once it has gone or can't be read.</summary>
    internal static string ProcessNameOf(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unknown";
        }
    }

    /// <summary>The foreground window's process id (cheap; for polling), or 0.</summary>
    public static int ReadProcessId() => ProcessIdOf(GetForegroundWindow());

    /// <summary>True when the window under a physical-pixel point is one of Clicky's (the panel, a result card).</summary>
    public static bool IsClickyWindowAt(int physicalX, int physicalY) =>
        ProcessIdOf(WindowFromPoint(new NativePoint { X = physicalX, Y = physicalY })) == Environment.ProcessId;

    /// <summary>The process that owns <paramref name="windowHandle"/>, or 0 for no window.</summary>
    internal static int ProcessIdOf(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(windowHandle, out uint processId);
        return (int)processId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr windowHandle, StringBuilder text, int maximumCount);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
}
