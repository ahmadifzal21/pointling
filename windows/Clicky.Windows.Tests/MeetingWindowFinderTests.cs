using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingWindowFinderTests
{
    private static int nextHandle = 100;

    private static TopLevelWindow Window(string processName, string title, bool isVisible = true, bool isMinimized = false,
        int width = 800, int height = 600) =>
        new(Interlocked.Increment(ref nextHandle), processName, title, isVisible, isMinimized, width, height);

    [Theory]
    [InlineData("ms-teams", "Meeting with Bob | Microsoft Teams", "Microsoft Teams", true)]
    [InlineData("Teams", "Call with Bob | Microsoft Teams", "Microsoft Teams", true)]
    [InlineData("ms-teams.exe", "Chat | Bob | Microsoft Teams", "Microsoft Teams", false)]
    [InlineData("ms-teams", "Calls | Microsoft Teams", "Microsoft Teams", false)]
    [InlineData("Zoom", "Zoom Meeting", "Zoom", true)]
    [InlineData("Zoom.exe", "Zoom Webinar", "Zoom", true)]
    [InlineData("zoom", "Zoom Workplace - Meeting", "Zoom", true)]
    [InlineData("webex", "Webex", "Webex", false)]
    [InlineData("CiscoCollabHost", "Weekly sync - Meeting", "Webex", true)]
    [InlineData("atmgr", "Cisco Webex Meetings", "Webex", false)]
    [InlineData("slack", "Huddle with Ana - Slack", "Slack", true)]
    [InlineData("chrome", "Meet - abc-defg-hij - Google Chrome", "Google Meet", true)]
    [InlineData("firefox", "Meeting with Bob | Microsoft Teams — Mozilla Firefox", "Microsoft Teams", true)]
    [InlineData("brave", "Zoom Meeting - Brave", "Zoom", true)]
    [InlineData("opera", "Zoom - Opera", "Zoom", false)]
    [InlineData("arc", "Webex Meeting", "Webex", true)]
    [InlineData("Arc", "Webex", "Webex", false)]
    public void RecognizeMeetingWindow_KnowsEachPlatform(string processName, string title, string platform, bool isClearlyInACall)
    {
        Assert.Equal((platform, isClearlyInACall), MeetingWindowFinder.RecognizeMeetingWindow(Window(processName, title)));
    }

    [Theory]
    [InlineData("Weekly sync | Microsoft Teams", true)] // A call's own window.
    [InlineData("Chat | Ana Ruiz | Microsoft Teams", false)] // The main window, on the Chat tab.
    [InlineData("Calendar | Microsoft Teams", false)]
    [InlineData(" | Microsoft Teams", false)]
    [InlineData("Weekly sync | Microsoft Teams | extra", false)]
    [InlineData("Weekly sync - Zoom", false)]
    public void ATeamsCallWindow_IsItsSubjectThenMicrosoftTeams_NotATab(string title, bool isCall)
    {
        Assert.Equal(isCall, MeetingWindowFinder.IsTeamsCallWindowTitle(title));
        Assert.Equal(isCall, MeetingWindowFinder.RecognizeMeetingWindow(Window("ms-teams", title))!.Value.IsClearlyInACall);
    }

    [Theory]
    [InlineData("ms-teams", "")]
    [InlineData("ms-teams", "   ")]
    [InlineData("Zoom", "Zoom Workplace")]
    [InlineData("Zoom", "Zoom Cloud Meetings")]
    [InlineData("slack", "general - Acme - Slack")]
    [InlineData("chrome", "Inbox - Gmail - Google Chrome")]
    [InlineData("notepad", "Meeting notes - Notepad")]
    [InlineData("msedge", "Google Meet - Work - Microsoft Edge")] // Meet's home page, not a call: only a "Meet - " tab is one.
    public void RecognizeMeetingWindow_IgnoresWindowsThatCannotShowACall(string processName, string title)
    {
        Assert.Null(MeetingWindowFinder.RecognizeMeetingWindow(Window(processName, title)));
    }

    [Fact]
    public void Pick_NothingRecognised_IsNull()
    {
        Assert.Null(MeetingWindowFinder.PickMeetingWindow([]));
        Assert.Null(MeetingWindowFinder.PickMeetingWindow([Window("explorer", "Documents"), Window("Zoom", "Zoom Workplace")]));
    }

    [Fact]
    public void Pick_PrefersTheTeamsMeetingWindowOverTheBiggerMainWindow()
    {
        TopLevelWindow mainWindow = Window("ms-teams", "Chat | Microsoft Teams", width: 1900, height: 1000);
        TopLevelWindow meetingWindow = Window("ms-teams", "Meeting with Bob | Microsoft Teams", width: 600, height: 400);

        MeetingWindowCandidate? picked = MeetingWindowFinder.PickMeetingWindow([mainWindow, meetingWindow]);

        Assert.Equal(new MeetingWindowCandidate(meetingWindow, "Microsoft Teams"), picked);
    }

    [Fact]
    public void Pick_TakesOnlyAVisibleWindowThatIsClearlyACall_TheLargest()
    {
        TopLevelWindow hidden = Window("Zoom", "Zoom Meeting", isVisible: false, width: 3000, height: 2000);
        TopLevelWindow minimized = Window("Zoom", "Zoom Meeting", isMinimized: true, width: 2000, height: 1500);
        TopLevelWindow small = Window("chrome", "Meet - abc - Google Chrome", width: 400, height: 300);
        TopLevelWindow large = Window("msedge", "Meet - xyz - Microsoft Edge", width: 1200, height: 900);

        TopLevelWindow teamsChat = Window("ms-teams", "Chat | Microsoft Teams", width: 3000, height: 2000);
        TopLevelWindow zoomTab = Window("opera", "Zoom - Opera", width: 3000, height: 2000);

        Assert.Same(large, MeetingWindowFinder.PickMeetingWindow([hidden, minimized, small, large, teamsChat, zoomTab])!.Window);
        Assert.Equal("Google Meet", MeetingWindowFinder.PickMeetingWindow([hidden, small])!.Platform);
        // Hidden, minimised, a chat window and a page that only names an app are never sent to Claude.
        Assert.Null(MeetingWindowFinder.PickMeetingWindow([hidden, minimized, teamsChat, zoomTab]));
    }
}
