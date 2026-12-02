namespace Clicky.Windows.Meeting;

/// <summary>
/// One meeting's attendee reading, apart from the screenshots themselves: when to take one (the schedule, fed by the voices
/// heard so far), who was talking when it was taken, and the names found, for the panel and the notes. Thread-safe: the
/// meeting controller's reading loop writes, the decode thread and the UI read.
/// </summary>
internal sealed class MeetingAttendeeWatch
{
    /// <summary>
    /// A line that began this long before a screenshot may still be being said in it: cloud lines run a few seconds, so the
    /// window catches the one being spoken without reaching back to the previous speaker as a rule.
    /// </summary>
    internal static readonly TimeSpan TalkingBefore = TimeSpan.FromSeconds(5);

    /// <summary>A line that began just after the screenshot was already being said (the highlight is a little behind the voice).</summary>
    internal static readonly TimeSpan TalkingAfter = TimeSpan.FromSeconds(1);

    private readonly MeetingAttendeeSchedule schedule = new();
    private readonly MeetingSpeakerNames names = new();
    private readonly HashSet<string> voicesHeard = [];
    private readonly object gate = new();
    private bool newVoiceSinceLastSnap;

    /// <summary>Called every few seconds with the transcript so far: whether to take a screenshot now.</summary>
    public bool ShouldSnap(TimeSpan meetingTime, IReadOnlyList<MeetingLine> lines)
    {
        lock (gate)
        {
            foreach (MeetingLine line in lines)
                if (voicesHeard.Add(line.Speaker) && voicesHeard.Count > 1) newVoiceSinceLastSnap = true;
            return schedule.ShouldSnap(meetingTime, voicesHeard.Count, newVoiceSinceLastSnap);
        }
    }

    /// <summary>A screenshot was read; until this is called a due one is offered again after 30 s.</summary>
    public void Snapped(TimeSpan meetingTime)
    {
        lock (gate)
        {
            schedule.MarkSnapped(meetingTime);
            newVoiceSinceLastSnap = false;
        }
    }

    /// <summary>A read screenshot, with the transcript once its lines for that moment have arrived.</summary>
    public void Add(MeetingAttendeeSnapshot snapshot, IReadOnlyList<MeetingLine> lines)
    {
        lock (gate) names.AddSnapshot(snapshot, SpeakersTalkingAt(lines, snapshot.MeetingTime));
    }

    public IReadOnlyDictionary<int, string> NamesBySpeaker
    {
        get
        {
            lock (gate) return new Dictionary<int, string>(names.NamesBySpeaker);
        }
    }

    /// <summary>People on the call (the user included) as the meeting window showed them, or null before any was read.</summary>
    public int? AttendeeCount
    {
        get
        {
            lock (gate) return names.AttendeeCount;
        }
    }

    /// <summary>"Speaker N" as its name once one is known, for the panel; anything else as it is.</summary>
    public string Display(string speaker)
    {
        if (!speaker.StartsWith("Speaker ", StringComparison.Ordinal) || !int.TryParse(speaker["Speaker ".Length..], out int number)) return speaker;
        return NamesBySpeaker.TryGetValue(number, out string? name) ? name : speaker;
    }

    /// <summary>The speakers whose lines were being said at <paramref name="time"/>, each once.</summary>
    internal static IReadOnlyList<string> SpeakersTalkingAt(IEnumerable<MeetingLine> lines, TimeSpan time) =>
        [.. lines.Where(line => line.Start > time - TalkingBefore && line.Start <= time + TalkingAfter).Select(line => line.Speaker).Distinct()];
}
