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
}
