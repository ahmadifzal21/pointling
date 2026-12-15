using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Drawing = DocumentFormat.OpenXml.Drawing;
using Presentation = DocumentFormat.OpenXml.Presentation;
using Wordprocessing = DocumentFormat.OpenXml.Wordprocessing;

namespace Clicky.Windows.Meeting;

/// <summary>A meeting file that was left out (or cut short), and why.</summary>
public sealed record MeetingDocumentSkip(string FileName, string Reason);

/// <summary>
/// The text of a meeting's documents for the live-answer prompt. <see cref="Skipped"/> also lists a file that was used but
/// trimmed to fit the budget, so the user hears about every file that isn't there in full.
/// </summary>
public sealed record MeetingDocumentSet(string Text, IReadOnlyList<string> UsedFiles, IReadOnlyList<MeetingDocumentSkip> Skipped);

/// <summary>
/// Reads the documents added for a meeting (one folder, not its subfolders) as plain text. No retrieval: a deck and a couple
/// of past notes fit in the cached prompt whole. Neither PdfPig nor the Open XML SDK does OCR, so a scanned PDF reads as empty
/// and is reported as such.
/// </summary>
public static class MeetingDocuments
{
    private static readonly HashSet<string> SupportedExtensions = new([".txt", ".md", ".html", ".htm", ".pdf", ".docx", ".pptx"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Of copies sharing a name (report.md, report.html), the first format here is read and the others skipped.</summary>
    private static readonly string[] FormatPreference = [".md", ".txt", ".docx", ".pptx", ".pdf", ".html", ".htm"];

    /// <summary>How many files in the folder a meeting can read, for the panel's folder list; 0 when the folder can't be read.</summary>
    public static int CountReadableFiles(string folderPath)
    {
        try
        {
            return Directory.EnumerateFiles(folderPath).Count(path => SupportedExtensions.Contains(Path.GetExtension(path)));
        }
        catch (Exception) // Gone, or not ours to read.
        {
            return 0;
        }
    }

    /// <param name="maxCharacters">The budget, in characters with each wide one counted as 4 (<see cref="Cost"/>).</param>
    public static MeetingDocumentSet Load(string folderPath, int maxCharacters)
    {
        List<string> used = [];
        List<MeetingDocumentSkip> skipped = [];
        StringBuilder combined = new();
        if (!Directory.Exists(folderPath)) return new("", used, skipped);

        // Name order keeps the text identical between calls, which the prompt cache needs. Pointling's own notes from earlier
        // meetings in this folder come last, newest first, so a long transcript can't push the folder's real documents out of
        // the budget, and last week's notes go before last year's.
        Dictionary<string, string> readByName = new(StringComparer.OrdinalIgnoreCase);
        int spent = 0;
        foreach (string path in Directory.GetFiles(folderPath).OrderBy(IsMeetingNotesFile)
            .ThenByDescending(path => IsMeetingNotesFile(path) ? Path.GetFileNameWithoutExtension(path) : "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase).ThenBy(FormatRank).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(path);
            if (!SupportedExtensions.Contains(Path.GetExtension(path)))
            {
                skipped.Add(new(fileName, "unsupported file type"));
                continue;
            }

            if (readByName.TryGetValue(Path.GetFileNameWithoutExtension(path), out string? copyRead))
            {
                skipped.Add(new(fileName, $"same name as {copyRead}, which was read instead"));
                continue;
            }

            // Before reading: once the budget is full, the rest of a big folder isn't parsed only to be left out.
            string separator = combined.Length == 0 ? "" : "\n\n";
            string header = $"=== {fileName} ===\n";
            int room = maxCharacters - spent - separator.Length - Cost(header);
            if (room <= 0)
            {
                skipped.Add(new(fileName, "over the character budget, not included"));
                continue;
            }

            string text;
            try
            {
                text = ReadText(path).ReplaceLineEndings("\n").Trim();
            }
            catch (Exception exception)
            {
                skipped.Add(new(fileName, $"unreadable: {exception.Message}"));
                continue;
            }

            if (text.Length == 0)
            {
                skipped.Add(new(fileName, "no text (empty, or only images)"));
                continue;
            }

            int cost = Cost(text);
            if (cost > room)
            {
                int kept = 0; // The whole text costs more than room, so this stops before its end.
                for (int keptCost = 0; keptCost + Cost(text[kept]) <= room; kept++) keptCost += Cost(text[kept]);
                // Half of a surrogate pair (an emoji, say) can't be written to the prompt file: the encoder throws.
                if (kept > 0 && char.IsHighSurrogate(text[kept - 1])) kept--;
                if (kept == 0)
                {
                    skipped.Add(new(fileName, "over the character budget, not included"));
                    continue;
                }
                skipped.Add(new(fileName, $"over the character budget, trimmed to {kept} of {text.Length} characters"));
                text = text[..kept];
                cost = Cost(text);
            }

            combined.Append(separator).Append(header).Append(text);
            spent += separator.Length + Cost(header) + cost;
            used.Add(fileName);
            readByName[Path.GetFileNameWithoutExtension(path)] = fileName;
        }

        return new(combined.ToString(), used, skipped);
    }

    /// <summary>
    /// What a text costs of the budget, which stands for tokens at about 4 English letters each: a character from U+0800 on
    /// (Chinese, Japanese, Korean and other wide scripts) counts as 4, since one is about a token; one from U+0370 (Greek,
    /// Cyrillic, Hebrew, Arabic) as 2, at about 2 a token; the rest as 1.
    /// </summary>
    internal static int Cost(string text) => text.Sum(character => Cost(character));

    private static int Cost(char character) => character >= '\u0800' ? 4 : character >= '\u0370' ? 2 : 1;

    private static string ReadText(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => ReadPdf(path),
        ".docx" => ReadDocx(path),
        ".pptx" => ReadPptx(path),
        ".html" or ".htm" => ReadHtml(path),
        _ => File.ReadAllText(path),
    };

    private static int FormatRank(string path)
    {
        int rank = Array.FindIndex(FormatPreference, extension => extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
        return rank < 0 ? FormatPreference.Length : rank;
    }

    /// <summary>A notes file a meeting saved: "2026-12-14 1030 meeting.md", or "… meeting (2).md" beside one of the same minute.</summary>
    internal static bool IsMeetingNotesFile(string path) =>
        Regex.IsMatch(Path.GetFileName(path), @"^\d{4}-\d{2}-\d{2} \d{4} meeting( \(\d+\))?\.md$", RegexOptions.IgnoreCase);

    // shortcut: tags are taken out with patterns, not parsed, so text inside a broken or unclosed tag can be lost; use an HTML parser if pages read wrong.
    private static string ReadHtml(string path)
    {
        string html = ReadHtmlText(File.ReadAllBytes(path));
        html = Regex.Replace(html, @"<(script|style)\b.*?</\1\s*>|<!--.*?-->", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        // The tags that end a line on the page end one in the text too.
        html = Regex.Replace(html, @"</?(p|div|br|li|tr|h[1-6]|title|table|section|article|ul|ol|blockquote|pre)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, "<[^>]+>", " ");
        return JoinLines(WebUtility.HtmlDecode(html).Split('\n').Select(line => Regex.Replace(line, @"[ \t\r\u00A0]+", " ")));
    }

    /// <summary>
    /// A page's text in the encoding it was saved in: a byte order mark, else UTF-8 when the bytes are valid UTF-8, else the
    /// charset the page names (Word saves windows-1252), else windows-1252. Read as UTF-8 regardless, "£" and "–" became "�".
    /// </summary>
    internal static string ReadHtmlText(byte[] bytes)
    {
        ReadOnlySpan<byte> start = bytes;
        if (start.StartsWith(Encoding.UTF8.Preamble) || start.StartsWith(Encoding.Unicode.Preamble) || start.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            using StreamReader byteOrderMarkReader = new(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
            return byteOrderMarkReader.ReadToEnd();
        }
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // windows-1252 and the other code pages; registering again does nothing.
            string asWindows1252 = Encoding.GetEncoding(1252).GetString(bytes);
            Match declared = Regex.Match(asWindows1252, @"<meta[^>]+charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase);
            try
            {
                return declared.Success ? Encoding.GetEncoding(declared.Groups[1].Value).GetString(bytes) : asWindows1252;
            }
            catch (ArgumentException) // A charset Windows doesn't know.
            {
                return asWindows1252;
            }
        }
    }

    // Page tags let an answer point at "[page 4]".
    private static string ReadPdf(string path)
    {
        using PdfDocument document = PdfDocument.Open(path);
        return JoinBlocks(document.GetPages().Select(page => (page.Number, Text: ContentOrderTextExtractor.GetText(page).Trim()))
            .Where(page => page.Text.Length > 0)
            .Select(page => $"[page {page.Number}]\n{page.Text}"));
    }

    private static string ReadDocx(string path)
    {
        using WordprocessingDocument document = WordprocessingDocument.Open(path, isEditable: false);
        return JoinLines(document.MainDocumentPart!.Document!.Descendants<Wordprocessing.Paragraph>().Select(paragraph => paragraph.InnerText));
    }

    // Slides in the deck's order (not part order), each slide's text then its speaker notes.
    private static string ReadPptx(string path)
    {
        using PresentationDocument document = PresentationDocument.Open(path, isEditable: false);
        PresentationPart presentation = document.PresentationPart!;
        IEnumerable<Presentation.SlideId> slideIds = presentation.Presentation!.SlideIdList?.Elements<Presentation.SlideId>() ?? [];
        return JoinBlocks(slideIds.Select((slideId, index) =>
        {
            SlidePart slide = (SlidePart)presentation.GetPartById(slideId.RelationshipId!.Value!);
            string slideText = JoinLines(slide.Slide!.Descendants<Drawing.Paragraph>().Select(paragraph => paragraph.InnerText));
            string notesText = slide.NotesSlidePart is { } notes ? NotesText(notes) : "";
            string block = slideText.Length > 0 ? $"[slide {index + 1}]\n{slideText}" : "";
            return notesText.Length > 0 ? JoinBlocks([block, $"[slide {index + 1} notes]\n{notesText}"]) : block;
        }));
    }

    // A notes page also holds the slide picture and the slide number; only the body placeholder is the speaker's notes.
    private static string NotesText(NotesSlidePart notes) =>
        JoinLines(notes.NotesSlide!.Descendants<Presentation.Shape>()
            .Where(shape => shape.Descendants<Presentation.PlaceholderShape>().Any(placeholder => placeholder.Type?.Value == Presentation.PlaceholderValues.Body))
            .SelectMany(shape => shape.Descendants<Drawing.Paragraph>())
            .Select(paragraph => paragraph.InnerText));

    private static string JoinLines(IEnumerable<string> lines) =>
        string.Join("\n", lines.Select(line => line.Trim()).Where(line => line.Length > 0));

    private static string JoinBlocks(IEnumerable<string> blocks) =>
        string.Join("\n\n", blocks.Where(block => block.Length > 0));
}
