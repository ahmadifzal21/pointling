using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingCallDeviceTests
{
    [Fact]
    public void TheCall_IsWhereAMeetingAppPlaysNow_ThoughWindowsDefaultsPointElsewhere()
    {
        // As seen on 2 Dec 2026: both Windows defaults on a tablet, Teams' call on the laptop speakers.
        PlaybackSession[] sessions =
        [
            new("tablet", "ms-teams", IsActive: false), new("tablet", "chrome", IsActive: true),
            new("speakers", "ms-teams", IsActive: true)
        ];

        Assert.Equal("speakers", MeetingCallDevice.Choose(sessions, defaultOutputId: "tablet", communicationsOutputId: "tablet"));
    }

    [Fact]
    public void AnAppWithItsSoundOpenButSilent_StillShowsWhereTheCallWillPlay()
    {
        Assert.Equal("headset", MeetingCallDevice.Choose([new("headset", "Zoom", IsActive: false)], "speakers", null));
    }

    [Fact]
    public void OnTheDefaultOutput_NothingMoreIsNeeded_AndWithoutAMeetingAppTheCommunicationsDeviceIsUsed()
    {
        Assert.Null(MeetingCallDevice.Choose([new("speakers", "Teams", IsActive: true)], "speakers", "headset"));
        Assert.Equal("headset", MeetingCallDevice.Choose([new("speakers", "spotify", IsActive: true)], "speakers", "headset"));
        Assert.Null(MeetingCallDevice.Choose([], "speakers", "speakers"));
        Assert.Null(MeetingCallDevice.Choose([], "speakers", null));
    }
}
