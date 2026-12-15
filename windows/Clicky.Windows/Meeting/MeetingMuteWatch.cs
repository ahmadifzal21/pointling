using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Whether the user is muted in the meeting app, read from its mute button's accessible name: Teams shows "Mute mic" while the
/// mic is live and "Unmute mic" while muted (seen 2 Dec 2026), Zoom "Mute audio" / "Unmute audio", Meet "Turn off
/// microphone" / "Turn on microphone". Muting in the app only stops the app sending; Windows still hears the mic, so Clicky
/// leaves out what it hears while muted.
/// </summary>
internal static partial class MeetingMuteWatch
{
    /// <summary>True when a button offers to unmute, false when one offers to mute, null when there's no mute button.</summary>
    public static bool? IsMuted(IEnumerable<string> buttonNames)
    {
        bool offersToMute = false;
        foreach (string name in buttonNames)
        {
            if (OffersToUnmute().IsMatch(name)) return true;
            if (OffersToMute().IsMatch(name)) offersToMute = true;
        }
        return offersToMute ? false : null;
    }

    /// <summary>
    /// True when a button offers to stop sharing the screen: Teams and Chrome's sharing bar say "Stop sharing", Zoom "Stop
    /// Share", Meet "Stop presenting".
    /// </summary>
    public static bool IsSharing(IEnumerable<string> buttonNames) => buttonNames.Any(name => OffersToStopSharing().IsMatch(name));

    /// <summary>
    /// The meeting app's other small windows, where its sharing toolbar is (Teams, Zoom and Chrome put it in a window of its
    /// own, and Teams may minimize the call window while sharing). Bigger windows are left out: reading every button of every
    /// browser window each second would be slow.
    /// </summary>
    public static IEnumerable<TopLevelWindow> SharingBars(IEnumerable<TopLevelWindow> windows, string processName, IntPtr callWindow) =>
        windows.Where(window => window.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase) && window.Handle != callWindow
            && window.IsVisible && !window.IsMinimized && window.Height <= SharingBarMaximumHeight);

    internal const int SharingBarMaximumHeight = 400;

    [GeneratedRegex(@"^\s*stop (shar(e|ing)|present(ing|ation)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OffersToStopSharing();

    [GeneratedRegex(@"^\s*(unmute|turn on (the )?mic(rophone)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OffersToUnmute();

    [GeneratedRegex(@"^\s*(mute|turn off (the )?mic(rophone)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OffersToMute();

    /// <summary>The names of the buttons in one window (its accessibility tree; about 0.2 s for a Teams call window).</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads a real window through UI Automation; the decision is IsMuted, tested with fixed names.")]
    public static IReadOnlyList<string> ReadButtonNames(IntPtr windowHandle)
    {
        AutomationElement window = AutomationElement.FromHandle(windowHandle);
        AutomationElementCollection buttons = window.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        List<string> names = [];
        foreach (AutomationElement button in buttons) names.Add(button.Current.Name);
        return names;
    }
}
