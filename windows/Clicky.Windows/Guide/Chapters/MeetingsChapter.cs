using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 3, meeting notes: a practice run with no call. Start from the tray, see your own words, then stop and save. The
/// second step hides while no meeting panel is open.
/// </summary>
internal static class MeetingsChapter
{
    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) =>
    [
        new("3.1", "Try meeting notes", "Right-click Pointling in the tray and choose Start meeting notes. No call needed: this is a practice run.")
        {
            Target = GuideTarget.MenuItem(Tray.TrayContextMenu.StartMeetingText),
            Bubble = "Click here",
            Action = new GuideAction("Show me", GuideActionIds.ShowTrayMenu),
            IsDone = signal => signal is GuideSignal.MeetingRunning { IsRunning: true }
        },
        new("3.2", "Say a sentence, then stop", "Your words appear as Me. In a real call, paste the consent note in the chat first. Then press Stop & save.")
        {
            Target = GuideTarget.Element(GuideMeetingPanel.StopId),
            RequiresTarget = true,
            IsDone = signal => signal is GuideSignal.MeetingRunning { IsRunning: false }
        }
    ];
}
