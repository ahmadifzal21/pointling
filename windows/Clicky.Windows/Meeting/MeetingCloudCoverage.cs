namespace Clicky.Windows.Meeting;

/// <summary>
/// For one audio source while a cloud service transcribes it: which of the pieces the local pause cutter makes still need
/// local Parakeet. While the service is up, each piece is held until the service's lines reach past it, then dropped; one still held after
/// the hold is handed back to decode. When the
/// service goes down, the held pieces it never covered are handed back to decode, and so is every piece until it is up again
/// (a piece that began before it came back, too: the service never got that audio). So the transcript has no hole and no
/// line twice. Starts down: until the service connects, local hears everything.
/// </summary>
internal sealed class MeetingCloudCoverage(TimeSpan holdFor)
{
    /// <summary>
    /// A piece counts as covered when the service's lines reach this close to its end: a piece runs on past its last word
    /// by the pause that ended it, which the service's word times don't include.
    /// </summary>
    internal static readonly TimeSpan CoveredMargin = TimeSpan.FromSeconds(1);

    private readonly List<MeetingAudioPiece> held = [];
    private readonly object gate = new();
    private bool isCloudUp;
    private TimeSpan cloudUpSince;
    private TimeSpan coveredUntil;

    /// <summary>
    /// The pieces to decode locally now: this one when the service can't cover it (else it is held), and every held piece no
    /// service line reached within the hold (connected, yet it missed them).
    /// </summary>
    public IReadOnlyList<MeetingAudioPiece> PieceReady(MeetingAudioPiece piece)
    {
        lock (gate)
        {
            if (!isCloudUp || piece.Start < cloudUpSince) return [piece];
            TimeSpan heldTooLong = piece.End - holdFor;
            MeetingAudioPiece[] missed = [.. held.Where(heldPiece => heldPiece.End < heldTooLong)]; // Covered ones already left as the service's lines came in.
            held.RemoveAll(heldPiece => heldPiece.End < heldTooLong);
            if (!IsCovered(piece)) held.Add(piece);
            return missed;
        }
    }

    /// <summary>The service finished a line that ends at <paramref name="end"/> on the meeting clock.</summary>
    public void CloudLineFinished(TimeSpan end)
    {
        lock (gate)
        {
            if (end > coveredUntil) coveredUntil = end;
            held.RemoveAll(IsCovered);
        }
    }

    /// <summary>The service connected (again); audio from <paramref name="meetingTime"/> on reaches it.</summary>
    public void CloudUp(TimeSpan meetingTime)
    {
        lock (gate)
        {
            isCloudUp = true;
            cloudUpSince = meetingTime;
        }
    }

    /// <summary>The service dropped: the held pieces it never covered, to decode locally now.</summary>
    public IReadOnlyList<MeetingAudioPiece> CloudDown()
    {
        lock (gate)
        {
            isCloudUp = false;
            MeetingAudioPiece[] uncovered = [.. held]; // Covered ones already left as the service's lines came in.
            held.Clear();
            return uncovered;
        }
    }

    private bool IsCovered(MeetingAudioPiece piece) => piece.End <= coveredUntil + CoveredMargin;
}
