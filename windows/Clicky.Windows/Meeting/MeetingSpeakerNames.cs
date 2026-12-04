using System.Globalization;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Puts names to the voice-based speaker numbers ("Speaker 2") from the attendee snapshots. A snapshot votes only when it
/// is unambiguous: exactly one person highlighted as speaking while exactly one transcript label was talking. "Me" talking
/// names the user (never a Speaker); "Speaker N" talking gives that name one vote for N. Names are kept as shown, generic ones
/// ("Guest", "iPhone", initials) included.
/// </summary>
internal sealed partial class MeetingSpeakerNames
{
    private const string MicrophoneSpeakerLabel = "Me";
    private const string ParticipantsListCountSource = "participants-list";

    private readonly Dictionary<(int SpeakerNumber, string Name), (int Votes, int FirstVoteOrder)> votesBySpeakerAndName = [];
    private readonly List<string> allNames = [];
    private readonly HashSet<string> seenNames = new(StringComparer.Ordinal);
    private int voteCount;
    private int? highestParticipantsListCount;
    private int? highestOtherCount;
    private string? selfNameFromScreen;
    private string? selfNameFromVoice;

    /// <param name="speakersTalkingAtThatMoment">Transcript speaker labels whose lines overlap the screenshot time ("Me", "Speaker 2").</param>
    public void AddSnapshot(MeetingAttendeeSnapshot snapshot, IReadOnlyList<string> speakersTalkingAtThatMoment)
    {
        foreach (string name in snapshot.Names.Concat(snapshot.Speaking).Append(snapshot.SelfName).OfType<string>())
        {
            if (seenNames.Add(name)) allNames.Add(name);
        }
        if (snapshot.SelfName is { } screenSelfName) selfNameFromScreen = screenSelfName;
        if (snapshot.AttendeeCount is { } attendeeCount)
        {
            if (snapshot.CountSource == ParticipantsListCountSource) highestParticipantsListCount = Math.Max(highestParticipantsListCount ?? 0, attendeeCount);
            else highestOtherCount = Math.Max(highestOtherCount ?? 0, attendeeCount);
        }

        if (snapshot.Speaking.Count != 1 || speakersTalkingAtThatMoment.Count != 1) return;
        string highlightedName = snapshot.Speaking[0];
        string talkingLabel = speakersTalkingAtThatMoment[0];
        if (talkingLabel == MicrophoneSpeakerLabel)
        {
            selfNameFromVoice = highlightedName;
            return;
        }
        Match speakerLabelMatch = SpeakerLabel().Match(talkingLabel);
        if (!speakerLabelMatch.Success || highlightedName == SelfName) return;
        int speakerNumber = int.Parse(speakerLabelMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        votesBySpeakerAndName[(speakerNumber, highlightedName)] =
            votesBySpeakerAndName.TryGetValue((speakerNumber, highlightedName), out (int Votes, int FirstVoteOrder) tally)
                ? (tally.Votes + 1, tally.FirstVoteOrder)
                : (1, voteCount);
        voteCount++;
    }

    /// <summary>
    /// Each speaker's most-voted name. A name goes to one speaker only, the one where it has most votes, so the strongest
    /// pairings are taken first; ties go to the earliest vote. The user's own name is never a Speaker's.
    /// </summary>
    public IReadOnlyDictionary<int, string> NamesBySpeaker
    {
        get
        {
            Dictionary<int, string> namesBySpeaker = [];
            HashSet<string> assignedNames = new(StringComparer.Ordinal);
            foreach (KeyValuePair<(int SpeakerNumber, string Name), (int Votes, int FirstVoteOrder)> pairing in votesBySpeakerAndName
                .OrderByDescending(pairing => pairing.Value.Votes).ThenBy(pairing => pairing.Value.FirstVoteOrder))
            {
                (int speakerNumber, string name) = pairing.Key;
                if (name == SelfName || namesBySpeaker.ContainsKey(speakerNumber) || !assignedNames.Add(name)) continue;
                namesBySpeaker[speakerNumber] = name;
            }
            return namesBySpeaker;
        }
    }

    /// <summary>
    /// The user merged speaker <paramref name="merged"/> into <paramref name="kept"/>: the kept speaker keeps its name if it
    /// has one; otherwise the merged one's votes become its votes, so it takes that name.
    /// </summary>
    public void MergeSpeakers(int merged, int kept)
    {
        bool keptIsNamed = NamesBySpeaker.ContainsKey(kept);
        foreach (KeyValuePair<(int SpeakerNumber, string Name), (int Votes, int FirstVoteOrder)> pairing in votesBySpeakerAndName.ToArray())
        {
            if (pairing.Key.SpeakerNumber != merged) continue;
            votesBySpeakerAndName.Remove(pairing.Key);
            if (keptIsNamed) continue;
            (int SpeakerNumber, string Name) keptKey = (kept, pairing.Key.Name);
            votesBySpeakerAndName[keptKey] = votesBySpeakerAndName.TryGetValue(keptKey, out (int Votes, int FirstVoteOrder) tally)
                ? (tally.Votes + pairing.Value.Votes, Math.Min(tally.FirstVoteOrder, pairing.Value.FirstVoteOrder))
                : pairing.Value;
        }
    }

    /// <summary>The highest count from a participants list; without one, the highest from tiles (or unknown).</summary>
    public int? AttendeeCount => highestParticipantsListCount ?? highestOtherCount;

    /// <summary>Every name seen, first-seen order.</summary>
    public IReadOnlyList<string> AllNames => allNames;

    /// <summary>The name the screen marks "(You)", else the name highlighted while only "Me" was talking.</summary>
    public string? SelfName => selfNameFromScreen ?? selfNameFromVoice;

    [GeneratedRegex(@"^Speaker (\d{1,6})$")]
    private static partial Regex SpeakerLabel();
}
