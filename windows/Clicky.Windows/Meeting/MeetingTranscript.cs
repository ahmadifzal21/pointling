using System.Globalization;

namespace Clicky.Windows.Meeting;

/// <summary>One finished utterance: when it started (from the start of the call), who said it ("Me" or "Speaker N"), and the words.</summary>
public sealed record MeetingLine(TimeSpan Start, string Speaker, string Text)
{
    /// <summary>The session's number for the line (from 1), kept when its speaker is corrected, so the panel can point at it.</summary>
    public int Id { get; init; }
}

/// <summary>
/// The call's transcript as it grows. Both channels (mic and loopback) add lines from their own threads, so every read takes
/// a copy under the lock. Lines keep the order they were added in (so <see cref="Since"/> indexes stay stable); the formatted
/// text is in time order.
/// </summary>
public sealed class MeetingTranscript
{
    private readonly List<MeetingLine> lines = [];
    private readonly Lock gate = new();

    public int Count
    {
        get { lock (gate) return lines.Count; }
    }

    public void Add(MeetingLine line)
    {
        lock (gate) lines.Add(line);
    }

    /// <summary>Swaps every line for <paramref name="newLines"/>: the tidy-up after the call.</summary>
    internal void ReplaceAll(IEnumerable<MeetingLine> newLines)
    {
        lock (gate)
        {
            lines.Clear();
            lines.AddRange(newLines);
        }
    }

    public IReadOnlyList<MeetingLine> Snapshot()
    {
        lock (gate) return lines.ToArray();
    }

    /// <summary>The lines that started within <paramref name="window"/> of the latest line (the live answer's last few minutes).</summary>
    public IReadOnlyList<MeetingLine> Recent(TimeSpan window)
    {
        lock (gate)
        {
            if (lines.Count == 0) return [];
            TimeSpan cutoff = lines.Max(line => line.Start) - window;
            return lines.Where(line => line.Start >= cutoff).ToArray();
        }
    }

    /// <summary>The lines added at or after <paramref name="lineIndex"/>, for a reader that keeps its own position.</summary>
    public IReadOnlyList<MeetingLine> Since(int lineIndex)
    {
        lock (gate) return lines.Skip(Math.Max(lineIndex, 0)).ToArray();
    }

    /// <summary>Every line as <c>**[mm:ss] Speaker 1:** text</c>, for the saved notes file.</summary>
    public string ToMarkdown() => FormatLines(Snapshot(), markdown: true);

    /// <summary>
    /// Lines in time order, one per row: <c>**[mm:ss] Speaker:** text</c> for the notes file, or <c>[mm:ss] Speaker: text</c>
    /// for prompts. The sort is stable, so two lines with the same start keep the order they were added in.
    /// </summary>
    internal static string FormatLines(IEnumerable<MeetingLine> lines, bool markdown) =>
        string.Join("\n", lines.OrderBy(line => line.Start).Select(line => markdown
            ? $"**[{FormatTime(line.Start)}] {line.Speaker}:** {line.Text}"
            : $"[{FormatTime(line.Start)}] {line.Speaker}: {line.Text}"));

    /// <summary>mm:ss under an hour, hh:mm:ss from an hour on (hours past 24 keep counting).</summary>
    internal static string FormatTime(TimeSpan time) => time.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}")
        : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes:00}:{time.Seconds:00}");
}
