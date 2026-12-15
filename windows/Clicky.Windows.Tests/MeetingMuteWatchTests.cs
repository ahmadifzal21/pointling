using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingMuteWatchTests
{
    [Theory]
    [InlineData(new[] { "Turn camera off", "Mute mic", "Share", "Leave" }, false)] // Teams, live mic (seen 2 Dec 2026).
    [InlineData(new[] { "Turn camera off", "Unmute mic", "Share", "Leave" }, true)] // Teams, muted.
    [InlineData(new[] { "Unmute audio" }, true)] // Zoom.
    [InlineData(new[] { "Mute audio", "Mute all" }, false)]
    [InlineData(new[] { "Turn on microphone (ctrl + d)" }, true)] // Meet.
    [InlineData(new[] { "Turn off microphone (ctrl + d)" }, false)]
    [InlineData(new[] { "Mute all", "Unmute" }, true)] // An offer to unmute wins, wherever it is.
    [InlineData(new[] { "Share", "Muted chats", "Community" }, null)] // No mute button: not known.
    [InlineData(new string[0], null)]
    public void TheMuteButtonsName_SaysWhetherTheUserIsMuted(string[] buttonNames, bool? muted)
    {
        Assert.Equal(muted, MeetingMuteWatch.IsMuted(buttonNames));
    }

    [Theory]
    [InlineData(new[] { "Mute mic", "Stop sharing", "Leave" }, true)] // Teams' sharing bar, and Chrome's.
    [InlineData(new[] { "Stop Share", "Pause Share" }, true)] // Zoom.
    [InlineData(new[] { "Stop presenting" }, true)] // Meet.
    [InlineData(new[] { "Share", "Share content", "Stop video", "Stopwatch sharing tips" }, false)]
    [InlineData(new string[0], false)]
    public void AStopSharingButton_SaysTheUserIsSharingTheirScreen(string[] buttonNames, bool sharing)
    {
        Assert.Equal(sharing, MeetingMuteWatch.IsSharing(buttonNames));
    }

    [Fact]
    public void SharingBars_AreTheCallAppsOtherSmallVisibleWindows()
    {
        TopLevelWindow call = new(1, "ms-teams", "Meeting | Microsoft Teams", true, false, 1200, 800);
        TopLevelWindow bar = new(2, "MS-Teams", "Sharing control bar", true, false, 600, 60);
        TopLevelWindow tallestBar = new(3, "ms-teams", "Compact view", true, false, 300, MeetingMuteWatch.SharingBarMaximumHeight);
        TopLevelWindow[] others =
        [
            new(4, "ms-teams", "Chat", true, false, 900, MeetingMuteWatch.SharingBarMaximumHeight + 1), // A full window: too slow to read.
            new(5, "ms-teams", "Hidden", false, false, 600, 60),
            new(6, "ms-teams", "Minimized", true, true, 600, 60),
            new(7, "zoom", "Other app's bar", true, false, 600, 60),
        ];

        Assert.Equal([bar, tallestBar], MeetingMuteWatch.SharingBars([call, bar, tallestBar, .. others], "ms-teams", call.Handle));
    }
}
