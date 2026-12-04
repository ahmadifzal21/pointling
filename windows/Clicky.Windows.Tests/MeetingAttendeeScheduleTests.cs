using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingAttendeeScheduleTests
{
    private static TimeSpan At(int minutes, int seconds = 0) => new(0, minutes, seconds);

    [Fact]
    public void FirstSnap_WaitsForTwoVoices()
    {
        MeetingAttendeeSchedule schedule = new();

        Assert.False(schedule.ShouldSnap(At(0, 5), distinctVoicesHeard: 0, newVoiceSinceLastSnap: false));
        Assert.False(schedule.ShouldSnap(At(0, 10), distinctVoicesHeard: 1, newVoiceSinceLastSnap: true));
        Assert.True(schedule.ShouldSnap(At(0, 20), distinctVoicesHeard: 2, newVoiceSinceLastSnap: true));
        schedule.MarkSnapped(At(0, 20));

        Assert.False(schedule.ShouldSnap(At(1), distinctVoicesHeard: 2, newVoiceSinceLastSnap: false));
    }

    [Fact]
    public void AFailedSnap_IsOfferedAgainAfter30Seconds()
    {
        MeetingAttendeeSchedule schedule = new();

        Assert.True(schedule.ShouldSnap(At(0, 20), 2, false));
        Assert.False(schedule.ShouldSnap(At(0, 25), 2, false));
        Assert.False(schedule.ShouldSnap(At(0, 49), 2, false));
        Assert.True(schedule.ShouldSnap(At(0, 50), 2, false));
        Assert.False(schedule.ShouldSnap(At(1, 0), 2, false));
        schedule.MarkSnapped(At(1, 0));

        Assert.False(schedule.ShouldSnap(At(1, 1), 2, false));
    }

    [Fact]
    public void FixedTimes_FireOnceEachAtOrAfterTheirTime_ThenEvery30Minutes()
    {
        MeetingAttendeeSchedule schedule = new();
        List<int> snappedMinutes = [];

        for (int second = 0; second <= 150 * 60; second += 10)
        {
            TimeSpan meetingTime = TimeSpan.FromSeconds(second);
            if (!schedule.ShouldSnap(meetingTime, distinctVoicesHeard: 1, newVoiceSinceLastSnap: false)) continue;
            snappedMinutes.Add((int)meetingTime.TotalMinutes);
            schedule.MarkSnapped(meetingTime);
        }

        Assert.Equal([5, 15, 25, 45, 60, 90, 120, 150], snappedMinutes);
    }

    [Fact]
    public void ALateFirstSnap_CoversTheFixedTimesAlreadyPassed()
    {
        MeetingAttendeeSchedule schedule = new();

        Assert.True(schedule.ShouldSnap(At(16), 2, false));
        schedule.MarkSnapped(At(16));

        Assert.False(schedule.ShouldSnap(At(24, 59), 2, false));
        Assert.True(schedule.ShouldSnap(At(25), 2, false));
    }

    [Fact]
    public void ANewVoice_SnapsAtMostEveryTwoMinutesAfterTheLastSnap()
    {
        MeetingAttendeeSchedule schedule = new();
        Assert.True(schedule.ShouldSnap(At(1), 2, true));
        schedule.MarkSnapped(At(1));

        Assert.False(schedule.ShouldSnap(At(2), 3, newVoiceSinceLastSnap: true));
        Assert.False(schedule.ShouldSnap(At(2, 59), 3, newVoiceSinceLastSnap: true));
        Assert.False(schedule.ShouldSnap(At(3, 30), 3, newVoiceSinceLastSnap: false));
        Assert.True(schedule.ShouldSnap(At(3, 30), 3, newVoiceSinceLastSnap: true));
        schedule.MarkSnapped(At(3, 30));

        Assert.False(schedule.ShouldSnap(At(4, 30), 4, newVoiceSinceLastSnap: true));
        Assert.True(schedule.ShouldSnap(At(5), 4, newVoiceSinceLastSnap: false)); // the 5-minute snap
    }
}
