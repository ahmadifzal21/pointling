namespace Clicky.Windows.Meeting;

/// <summary>
/// When to screenshot the meeting window for the attendee reader. Due: the first snap as soon as two distinct voices were
/// heard ("Me" counts); then at 5, 15, 25, 45 and 60 minutes and every 30 minutes after that (each once, at or after its time,
/// whether or not anyone has spoken); and an extra snap when a new voice appears, at most every 2 minutes after the last snap.
/// <para>
/// Calling: ask <see cref="ShouldSnap"/> on a timer, and while a true one's capture and read run, don't ask again. On success
/// call <see cref="MarkSnapped"/> with the time the screenshot was taken. Without it (the capture or read gave null) the same
/// due snap is offered again 30 s after the true answer.
/// </para>
/// </summary>
internal sealed class MeetingAttendeeSchedule
{
    private static readonly TimeSpan[] FixedSnapTimes = [.. new[] { 5, 15, 25, 45, 60 }.Select(minutes => TimeSpan.FromMinutes(minutes))];
    internal static readonly TimeSpan LateSnapInterval = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan NewVoiceSnapSpacing = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private TimeSpan nextFixedSnapTime = FixedSnapTimes[0];
    private TimeSpan? lastSnapTime;
    private TimeSpan? lastOfferedTime;

    /// <summary>
    /// True when a snap is due now. A true answer counts as an attempt: until <see cref="MarkSnapped"/>, the next true comes
    /// 30 s later at the earliest.
    /// </summary>
    /// <param name="distinctVoicesHeard">Distinct transcript speakers so far, "Me" included.</param>
    /// <param name="newVoiceSinceLastSnap">A speaker label first heard after the last successful snap.</param>
    public bool ShouldSnap(TimeSpan meetingTime, int distinctVoicesHeard, bool newVoiceSinceLastSnap)
    {
        if (lastOfferedTime is { } offeredTime && meetingTime - offeredTime < RetryDelay) return false;
        bool isDue = lastSnapTime is not { } snappedTime
            ? distinctVoicesHeard >= 2 || meetingTime >= nextFixedSnapTime
            : meetingTime >= nextFixedSnapTime || (newVoiceSinceLastSnap && meetingTime - snappedTime >= NewVoiceSnapSpacing);
        if (isDue) lastOfferedTime = meetingTime;
        return isDue;
    }

    /// <summary>A screenshot taken at <paramref name="meetingTime"/> was read: every snap due by then is done.</summary>
    public void MarkSnapped(TimeSpan meetingTime)
    {
        lastSnapTime = meetingTime;
        lastOfferedTime = null;
        while (nextFixedSnapTime <= meetingTime) nextFixedSnapTime = FollowingFixedSnapTime(nextFixedSnapTime);
    }

    private static TimeSpan FollowingFixedSnapTime(TimeSpan fixedSnapTime)
    {
        int index = Array.IndexOf(FixedSnapTimes, fixedSnapTime);
        return index >= 0 && index < FixedSnapTimes.Length - 1 ? FixedSnapTimes[index + 1] : fixedSnapTime + LateSnapInterval;
    }
}
