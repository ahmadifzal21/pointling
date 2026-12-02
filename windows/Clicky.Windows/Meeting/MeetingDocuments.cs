using System.IO;
using System.Text;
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
    private static readonly HashSet<string> SupportedExtensions = new([".txt", ".md", ".pdf", ".docx", ".pptx"], StringComparer.OrdinalIgnoreCase);

    public static MeetingDocumentSet Load(string folderPath, int maxCharacters)
    {
        List<string> used = [];
        List<MeetingDocumentSkip> skipped = [];
        StringBuilder combined = new();
        if (!Directory.Exists(folderPath)) return new("", used, skipped);

        // Name order keeps the text identical between calls, which the prompt cache needs.
        foreach (string path in Directory.GetFiles(folderPath).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(path);
            if (!SupportedExtensions.Contains(Path.GetExtension(path)))
            {
                skipped.Add(new(fileName, "unsupported file type"));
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

            string separator = combined.Length == 0 ? "" : "\n\n";
            string header = $"=== {fileName} ===\n";
            int room = maxCharacters - combined.Length - separator.Length - header.Length;
            if (room <= 0)
            {
                skipped.Add(new(fileName, "over the character budget, not included"));
                continue;
            }

            if (text.Length > room)
            {
                skipped.Add(new(fileName, $"over the character budget, trimmed to {room} of {text.Length} characters"));
                text = text[..room];
            }

            combined.Append(separator).Append(header).Append(text);
            used.Add(fileName);
        }

        return new(combined.ToString(), used, skipped);
    }

    private static string ReadText(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => ReadPdf(path),
        ".docx" => ReadDocx(path),
        ".pptx" => ReadPptx(path),
        _ => File.ReadAllText(path),
    };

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
