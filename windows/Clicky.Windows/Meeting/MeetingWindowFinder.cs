using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Meeting;

/// <summary>One top-level window as Win32 reports it; Width and Height are physical pixels from GetWindowRect.</summary>
internal sealed record TopLevelWindow(IntPtr Handle, string ProcessName, string Title, bool IsVisible, bool IsMinimized, int Width, int Height);

/// <summary>The window that shows the call, and which app it is ("Microsoft Teams", "Zoom", "Webex", "Slack", "Google Meet").</summary>
internal sealed record MeetingWindowCandidate(TopLevelWindow Window, string Platform);

/// <summary>
/// Finds the meeting app's window so the attendee reader screenshots only the call, never the rest of the desktop.
/// Recognised by process name and title: the Teams, Zoom, Webex and Slack desktop apps, and browser tabs of Google Meet,
/// Teams, Zoom and Webex (a browser window's title is its active tab's).
/// </summary>
internal static partial class MeetingWindowFinder
{
    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "arc",
    };

    /// <summary>
    /// The best meeting window, or null when no meeting app is open. Order: visible, then a title that names a meeting or call
    /// (Teams' main chat window loses to its meeting window), then not minimized, then the largest.
    /// </summary>
    public static MeetingWindowCandidate? PickMeetingWindow(IEnumerable<TopLevelWindow> windows) =>
        windows
            .Select(window => (Window: window, Match: RecognizeMeetingWindow(window)))
            // Only a window that is clearly a call goes to Claude: never a chat window or a page that merely names an app.
            .Where(candidate => candidate.Match is { IsClearlyInACall: true } && candidate.Window.IsVisible && !candidate.Window.IsMinimized)
            .OrderByDescending(candidate => candidate.Window.IsVisible)
            .ThenByDescending(candidate => candidate.Match!.Value.IsClearlyInACall)
            .ThenByDescending(candidate => !candidate.Window.IsMinimized)
            .ThenByDescending(candidate => (long)candidate.Window.Width * candidate.Window.Height)
            .Select(candidate => new MeetingWindowCandidate(candidate.Window, candidate.Match!.Value.Platform))
            .FirstOrDefault();

    /// <summary>The platform when this window can show a call, and whether its title says it is one.</summary>
    internal static (string Platform, bool IsClearlyInACall)? RecognizeMeetingWindow(TopLevelWindow window)
    {
        string title = window.Title;
        if (string.IsNullOrWhiteSpace(title)) return null;
        string processName = window.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? window.ProcessName[..^4]
            : window.ProcessName;
        bool titleNamesACall = MeetingOrCallWord().IsMatch(title);

        if (processName.Equals("ms-teams", StringComparison.OrdinalIgnoreCase) || processName.Equals("Teams", StringComparison.OrdinalIgnoreCase))
            return ("Microsoft Teams", titleNamesACall || IsTeamsCallWindowTitle(title));
        if (processName.Equals("Zoom", StringComparison.OrdinalIgnoreCase))
        {
            // The home window ("Zoom Workplace", "Zoom Cloud Meetings") never shows a call; the meeting window says so.
            bool isMeetingWindow = title.Contains("Zoom Meeting", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Zoom Webinar", StringComparison.OrdinalIgnoreCase)
                || (title.Contains("Zoom Workplace", StringComparison.OrdinalIgnoreCase) && titleNamesACall);
            return isMeetingWindow ? ("Zoom", true) : null;
        }
        if (processName.Equals("webex", StringComparison.OrdinalIgnoreCase) || processName.Equals("CiscoCollabHost", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("atmgr", StringComparison.OrdinalIgnoreCase))
            return ("Webex", titleNamesACall);
        if (processName.Equals("slack", StringComparison.OrdinalIgnoreCase))
            return title.Contains("Huddle", StringComparison.OrdinalIgnoreCase) ? ("Slack", true) : null;
        if (!BrowserProcessNames.Contains(processName)) return null;

        // A Meet call's tab is "Meet - abc-defg-hij"; the Meet home page ("Google Meet") isn't a call.
        if (title.StartsWith("Meet - ", StringComparison.Ordinal)) return ("Google Meet", true);
        if (title.Contains("Microsoft Teams", StringComparison.OrdinalIgnoreCase)) return ("Microsoft Teams", titleNamesACall);
        if (title.Contains("Zoom", StringComparison.OrdinalIgnoreCase)) return ("Zoom", titleNamesACall);
        if (title.Contains("Webex", StringComparison.OrdinalIgnoreCase)) return ("Webex", titleNamesACall);
        return null;
    }

    /// <summary>Teams' own tabs, which head its main window's title ("Chat | Ana | Microsoft Teams").</summary>
    private static readonly HashSet<string> TeamsTabNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Activity", "Chat", "Teams", "Calendar", "Calls", "OneDrive", "Apps", "Files", "Assignments", "Approvals", "Shifts",
        "Communities", "Copilot", "Meet", "People", "Search", "Settings", "Notifications",
    };

    /// <summary>
    /// New Teams titles a call's own window "{meeting subject} | Microsoft Teams" (seen 2 Dec 2026), while the main window leads
    /// with a tab ("Chat | Ana | Microsoft Teams"). shortcut: a chat popped out into its own window may look the same; a
    /// screenshot of it reads as no call. Revisit with Teams' window class if that shows up.
    /// </summary>
    internal static bool IsTeamsCallWindowTitle(string title)
    {
        string[] parts = title.Split('|', StringSplitOptions.TrimEntries);
        return parts is [{ Length: > 0 } subject, "Microsoft Teams"] && !TeamsTabNames.Contains(subject);
    }

    // Whole words, so Teams' "Calls" tab and Zoom's old "Zoom Cloud Meetings" home window don't count as a call.
    [GeneratedRegex(@"\b(meeting|call)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingOrCallWord();

    /// <summary>Every titled top-level window with its process name, visibility, minimized state and size.</summary>
    [ExcludeFromCodeCoverage(Justification = "Enumerates the real desktop's windows through Win32; the choice among them is PickMeetingWindow, tested with fixed lists.")]
    public static IReadOnlyList<TopLevelWindow> EnumerateTopLevelWindows()
    {
        List<TopLevelWindow> windows = [];
        Dictionary<uint, string> processNamesById = [];
        EnumWindows([ExcludeFromCodeCoverage(Justification = "Win32 callback of EnumerateTopLevelWindows.")] (windowHandle, _) =>
        {
            int titleLength = GetWindowTextLength(windowHandle);
            if (titleLength == 0) return true;
            StringBuilder titleBuilder = new(titleLength + 1);
            GetWindowText(windowHandle, titleBuilder, titleBuilder.Capacity);
            GetWindowThreadProcessId(windowHandle, out uint processId);
            if (!processNamesById.TryGetValue(processId, out string? processName))
            {
                try
                {
                    using Process process = Process.GetProcessById((int)processId);
                    processName = process.ProcessName;
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    processName = ""; // The process exited while we looked.
                }
                processNamesById[processId] = processName;
            }
            GetWindowRect(windowHandle, out NativeRect windowRect);
            windows.Add(new TopLevelWindow(windowHandle, processName, titleBuilder.ToString(), IsWindowVisible(windowHandle),
                IsIconic(windowHandle), windowRect.Right - windowRect.Left, windowRect.Bottom - windowRect.Top));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private delegate bool EnumWindowsCallback(IntPtr windowHandle, IntPtr callbackParameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr callbackParameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr windowHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr windowHandle, StringBuilder title, int maximumCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect rect);
}
