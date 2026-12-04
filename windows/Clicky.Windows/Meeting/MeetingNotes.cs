using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Meeting;

/// <summary>
/// One action item from the notes pass. <see cref="QuoteVerified"/> is false when its quote is not in the transcript, the
/// cheapest check that the model didn't make the task up.
/// </summary>
public sealed record MeetingActionItem(string Owner, string Task, string? Due, string Quote, string At, bool QuoteVerified);

/// <summary>
/// The notes pass's reply (see <see cref="MeetingPrompts.NotesSystemPrompt"/>), read tolerantly, and the Markdown file saved
/// after the call. Only this text is saved, never audio.
/// </summary>
public sealed record MeetingNotes(
    string Title,
    IReadOnlyList<string> Summary,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<string> OpenQuestions,
    IReadOnlyList<MeetingActionItem> ActionItems)
{
    public const string Unassigned = "Unassigned";

    private static readonly JsonDocumentOptions TolerantJson = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>
    /// Reads the reply's JSON object, ignoring a code fence or text around it, and checks every action item's quote against
    /// <paramref name="transcript"/>. Null when there is no readable object (the notes file then uses the fallback).
    /// </summary>
    public static MeetingNotes? Parse(string reply, IReadOnlyList<MeetingLine> transcript)
    {
        int start = reply.IndexOf('{');
        int end = reply.LastIndexOf('}');
        if (start < 0 || end < start) return null;

        JsonElement root;
        try
        {
            using JsonDocument document = JsonDocument.Parse(reply[start..(end + 1)], TolerantJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        string spokenText = Normalize(string.Join(" ", transcript.Select(line => line.Text)));
        List<MeetingActionItem> actionItems = [];
        foreach (JsonElement item in Items(root, "actionItems"))
        {
            string task = Text(item, "task");
            if (task.Length == 0) continue;
            string quote = Text(item, "quote");
            string due = Text(item, "due");
            actionItems.Add(new(OwnerLabel(Text(item, "owner")), task, due.Length > 0 ? due : null, quote, Text(item, "at"),
                quote.Length > 0 && spokenText.Contains(Normalize(quote), StringComparison.Ordinal)));
        }

        string title = Text(root, "title");
        return new(title.Length > 0 ? title : "Meeting notes", Strings(root, "summary"), Strings(root, "decisions"),
            Strings(root, "openQuestions"), actionItems);
    }

    /// <summary>
    /// The saved notes file: title, when and how long, who, summary, decisions, open questions, action items by owner, then
    /// the full transcript. With <paramref name="notes"/> null (the notes pass failed) the transcript is still all there.
    /// </summary>
    public static string RenderMarkdown(MeetingNotes? notes, IReadOnlyList<MeetingLine> transcript, DateTimeOffset startedAt, TimeSpan duration)
    {
        StringBuilder markdown = new();
        markdown.Append("# ").Append(notes?.Title ?? "Meeting notes").Append("\n\n");
        markdown.Append("- **Date:** ").Append(startedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
        markdown.Append("- **Duration:** ").Append(MeetingTranscript.FormatTime(duration)).Append('\n');
        markdown.Append("- **Participants:** ")
            .Append(string.Join(", ", transcript.Select(line => line.Speaker).Prepend("Me").Distinct().OrderBy(SpeakerOrder).ThenBy(speaker => speaker.Length)
                .ThenBy(speaker => speaker, StringComparer.Ordinal)))
            .Append("\n\n## Summary\n\n");

        if (notes is null)
        {
            markdown.Append("The notes pass failed, so there is no summary or action items. The full transcript is below.\n\n");
        }
        else
        {
            AppendBullets(markdown, notes.Summary);
            markdown.Append("## Decisions\n\n");
            AppendBullets(markdown, notes.Decisions);
            markdown.Append("## Open questions\n\n");
            AppendBullets(markdown, notes.OpenQuestions);
            markdown.Append("## Action items\n\n");
            if (notes.ActionItems.Count == 0) markdown.Append("- None.\n\n");
            foreach (IGrouping<string, MeetingActionItem> owner in notes.ActionItems.GroupBy(item => item.Owner)
                .OrderBy(group => SpeakerOrder(group.Key)).ThenBy(group => group.Key.Length).ThenBy(group => group.Key, StringComparer.Ordinal))
            {
                markdown.Append("### ").Append(owner.Key).Append("\n\n");
                foreach (MeetingActionItem item in owner)
                {
                    markdown.Append("- [ ] ").Append(item.Task);
                    if (item.Due is not null) markdown.Append(" (due: ").Append(item.Due).Append(')');
                    if (item.QuoteVerified) markdown.Append(" — ").Append(item.At.Length > 0 ? $"[{item.At}] " : "").Append('"').Append(item.Quote).Append('"');
                    else markdown.Append(" (quote not found)");
                    markdown.Append('\n');
                }

                markdown.Append('\n');
            }
        }

        markdown.Append("## Transcript\n\n").Append(MeetingTranscript.FormatLines(transcript, markdown: true)).Append('\n');
        return markdown.ToString();
    }

    // Me first, then the speakers, then names the model used anyway, Unassigned last; "Speaker 10" after "Speaker 9" by length.
    private static int SpeakerOrder(string speaker) => speaker switch
    {
        "Me" => 0,
        Unassigned => 3,
        _ when speaker.StartsWith("Speaker ", StringComparison.Ordinal) => 1,
        _ => 2,
    };

    private static string OwnerLabel(string owner) =>
        owner.Length == 0 || owner.Equals("unassigned", StringComparison.OrdinalIgnoreCase) ? Unassigned
        : owner.Equals("me", StringComparison.OrdinalIgnoreCase) ? "Me"
        : owner;

    private static void AppendBullets(StringBuilder markdown, IReadOnlyList<string> bullets)
    {
        if (bullets.Count == 0) markdown.Append("- None.\n");
        foreach (string bullet in bullets) markdown.Append("- ").Append(bullet).Append('\n');
        markdown.Append('\n');
    }

    // Case and runs of whitespace (line breaks, double spaces) don't count against a quote.
    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim().ToLowerInvariant();

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
            : [];

    // A list the model wrote as one string still counts as one bullet.
    private static IReadOnlyList<string> Strings(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement value)) return [];
        IEnumerable<JsonElement> elements = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
        return elements.Where(element => element.ValueKind == JsonValueKind.String).Select(element => element.GetString()!.Trim())
            .Where(text => text.Length > 0).ToArray();
    }

    private static string Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
}
