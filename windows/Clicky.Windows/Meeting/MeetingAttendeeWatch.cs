using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Meeting;

/// <summary>
/// One meeting's attendee reading, apart from the screenshots themselves: when to take one (the schedule, fed by the voices
/// heard so far), who was talking when it was taken, and the names found, for the panel and the notes. Thread-safe: the
/// meeting controller's reading loop writes, the decode thread and the UI read.
/// </summary>
internal sealed partial class MeetingAttendeeWatch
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
    private TimeSpan? lastRequestedCheck;
    private bool checkRequested;

    /// <summary>A screenshot asked for by an unlikely voice goes at most this often.</summary>
    internal static readonly TimeSpan RequestedCheckSpacing = TimeSpan.FromSeconds(20);

    /// <summary>An unlikely voice was heard: check the meeting window for someone new at the next tick (any thread).</summary>
    public void RequestCheck()
    {
        lock (gate) checkRequested = true;
    }

    /// <summary>Called every few seconds with the transcript so far: whether to take a screenshot now.</summary>
    public bool ShouldSnap(TimeSpan meetingTime, IReadOnlyList<MeetingLine> lines)
    {
        lock (gate)
        {
            foreach (MeetingLine line in lines)
                if (voicesHeard.Add(line.Speaker) && voicesHeard.Count > 1) newVoiceSinceLastSnap = true;
            if (checkRequested && (lastRequestedCheck is not { } last || meetingTime - last >= RequestedCheckSpacing))
            {
                checkRequested = false;
                lastRequestedCheck = meetingTime;
                return true;
            }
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

    /// <summary>
    /// A read screenshot, with the transcript once its lines for that moment have arrived. Returns how many tiles were
    /// highlighted and how many voices were talking then, for the log: a name is matched only when both are one.
    /// </summary>
    public (int Highlighted, int Talking) Add(MeetingAttendeeSnapshot snapshot, IReadOnlyList<MeetingLine> lines)
    {
        IReadOnlyList<string> talking = SpeakersTalkingAt(lines, snapshot.MeetingTime);
        lock (gate) names.AddSnapshot(snapshot, talking);
        return (snapshot.Speaking.Count, talking.Count);
    }

    /// <summary>The user merged two speakers from the panel: names follow (see <see cref="MeetingSpeakerNames.MergeSpeakers"/>).</summary>
    public void MergeSpeakers(int merged, int kept)
    {
        lock (gate)
        {
            names.MergeSpeakers(merged, kept);
            voicesHeard.Remove($"Speaker {merged}");
        }
    }

    /// <summary>The names found, cleaned (see <see cref="CleanName"/>); a name that could pass for another label is left out.</summary>
    public IReadOnlyDictionary<int, string> NamesBySpeaker
    {
        get
        {
            lock (gate)
                return names.NamesBySpeaker.Select(pair => (pair.Key, Name: CleanName(pair.Value)))
                    .Where(pair => pair.Name is not null).ToDictionary(pair => pair.Key, pair => pair.Name!);
        }
    }

    /// <summary>The longest name kept; meeting apps cut display names shorter than this anyway.</summary>
    internal const int MaximumNameLength = 60;

    /// <summary>
    /// A display name is typed by whoever joined, so it is untrusted text going into the transcript and the notes prompt. It is
    /// normalised (NFKC, so full-width or styled letters become plain ones), invisible, format and private-use characters are
    /// dropped, every kind of space or line break becomes one plain space, markdown and HTML marks are dropped, and it is cut
    /// to <see cref="MaximumNameLength"/>. Only then is it checked: a name that starts like one of Clicky's own labels ("Me",
    /// "Me:", "Speaker 3.") is refused.
    /// </summary>
    internal static string? CleanName(string name)
    {
        string normalized;
        try
        {
            normalized = name.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return null; // Broken text (a lone surrogate): not a name to show.
        }
        StringBuilder kept = new();
        foreach (char character in normalized)
        {
            UnicodeCategory category = char.GetUnicodeCategory(character);
            if (category is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            // IsWhiteSpace includes every space, and the line and paragraph separators.
            bool isBreak = char.IsWhiteSpace(character) || char.IsControl(character) || "*_`[]#|<>\\".Contains(character);
            kept.Append(isBreak ? ' ' : character);
        }
        string cleaned = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length > MaximumNameLength) cleaned = cleaned[..MaximumNameLength].TrimEnd();
        return cleaned.Length == 0 || LooksLikeALabel().IsMatch(cleaned) ? null : cleaned;
    }

    // "Me" alone or before punctuation, or "Speaker" and a number: what Clicky itself writes in the transcript.
    [GeneratedRegex(@"^(me(\W|$)|speaker\W*\d)", RegexOptions.IgnoreCase)]
    private static partial Regex LooksLikeALabel();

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
