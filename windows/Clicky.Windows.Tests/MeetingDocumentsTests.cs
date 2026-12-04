using System.IO;
using Clicky.Windows.Meeting;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Clicky.Windows.Tests;

/// <summary>Fixture documents are built in a temp folder at test time (no binary files in the repo).</summary>
public sealed class MeetingDocumentsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("clicky-meeting-docs-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private string PathOf(string fileName) => Path.Combine(folder, fileName);

    [Fact]
    public void Load_MissingFolder_IsEmpty()
    {
        MeetingDocumentSet documents = MeetingDocuments.Load(PathOf("not-there"), 10_000);

        Assert.Equal("", documents.Text);
        Assert.Empty(documents.UsedFiles);
        Assert.Empty(documents.Skipped);
    }

    [Fact]
    public void Load_ReadsTextAndMarkdown_InNameOrder_WithHeaders()
    {
        File.WriteAllText(PathOf("b-agenda.md"), "# Agenda\r\n\r\n- pricing\r\n");
        File.WriteAllText(PathOf("A-brief.txt"), "  Client wants SSO.  ");
        Directory.CreateDirectory(PathOf("subfolder"));
        File.WriteAllText(PathOf("subfolder/ignored.txt"), "not read: folders aren't searched");

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal("=== A-brief.txt ===\nClient wants SSO.\n\n=== b-agenda.md ===\n# Agenda\n\n- pricing", documents.Text);
        Assert.Equal(["A-brief.txt", "b-agenda.md"], documents.UsedFiles);
        Assert.Empty(documents.Skipped);
    }

    [Fact]
    public void Load_ReportsUnsupportedUnreadableAndEmptyFiles()
    {
        File.WriteAllBytes(PathOf("photo.png"), [1, 2, 3]);
        File.WriteAllText(PathOf("broken.docx"), "this is not a zip package");
        File.WriteAllText(PathOf("broken.pdf"), "this is not a pdf");
        File.WriteAllText(PathOf("empty.txt"), "   \r\n ");
        WritePdf(PathOf("scan.pdf"), [null]); // one page, no text: what a scanned page looks like without OCR

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal("", documents.Text);
        Assert.Empty(documents.UsedFiles);
        Assert.Equal(["broken.docx", "broken.pdf", "empty.txt", "photo.png", "scan.pdf"], documents.Skipped.Select(skip => skip.FileName));
        Assert.StartsWith("unreadable: ", documents.Skipped[0].Reason);
        Assert.StartsWith("unreadable: ", documents.Skipped[1].Reason);
        Assert.Equal("no text (empty, or only images)", documents.Skipped[2].Reason);
        Assert.Equal("unsupported file type", documents.Skipped[3].Reason);
        Assert.Equal("no text (empty, or only images)", documents.Skipped[4].Reason);
    }

    [Fact]
    public void Load_TrimsTheFileThatCrossesTheBudget_AndLeavesOutTheRest()
    {
        File.WriteAllText(PathOf("a.txt"), "Alpha notes");      // "=== a.txt ===\n" + 11 = 25 characters
        File.WriteAllText(PathOf("b.md"), "Bravo text here");   // separator 2 + "=== b.md ===\n" 13 leaves 5 of 45
        File.WriteAllText(PathOf("c.txt"), "Charlie");

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 45);

        Assert.Equal("=== a.txt ===\nAlpha notes\n\n=== b.md ===\nBravo", documents.Text);
        Assert.Equal(45, documents.Text.Length);
        Assert.Equal(["a.txt", "b.md"], documents.UsedFiles);
        Assert.Equal(
            [
                new MeetingDocumentSkip("b.md", "over the character budget, trimmed to 5 of 15 characters"),
                new MeetingDocumentSkip("c.txt", "over the character budget, not included"),
            ],
            documents.Skipped);
    }

    [Fact]
    public void Load_ReadsPdfPagesWithPageTags_SkippingBlankPages()
    {
        WritePdf(PathOf("deck.pdf"), ["Quarterly revenue", null, "Churn fell"]);

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal("=== deck.pdf ===\n[page 1]\nQuarterly revenue\n\n[page 3]\nChurn fell", documents.Text);
    }

    [Fact]
    public void Load_ReadsDocxParagraphs()
    {
        using (WordprocessingDocument document = WordprocessingDocument.Create(PathOf("proposal.docx"), WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = document.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(
                new W.Paragraph(new W.Run(new W.Text("Scope: "), new W.Text("phase one"))),
                new W.Paragraph(),
                new W.Paragraph(new W.Run(new W.Text("Price: 40k")))));
        }

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal("=== proposal.docx ===\nScope: phase one\nPrice: 40k", documents.Text);
    }

    [Fact]
    public void Load_ReadsPptxSlidesInDeckOrder_WithSpeakerNotesOnly()
    {
        using (PresentationDocument document = PresentationDocument.Create(PathOf("pitch.pptx"), PresentationDocumentType.Presentation))
        {
            PresentationPart presentation = document.AddPresentationPart();
            // Parts are added in a different order from the deck, so the deck's slide list has to decide.
            SlidePart second = AddSlide(presentation, ["Pricing", "  ", "Team plan 12 per seat"], notes: null);
            SlidePart first = AddSlide(presentation, ["Welcome"], notes: "Mention the pilot");
            SlidePart third = AddSlide(presentation, [], notes: "Only notes here");
            presentation.Presentation = new P.Presentation(new P.SlideIdList(
                new P.SlideId { Id = 256U, RelationshipId = presentation.GetIdOfPart(first) },
                new P.SlideId { Id = 257U, RelationshipId = presentation.GetIdOfPart(second) },
                new P.SlideId { Id = 258U, RelationshipId = presentation.GetIdOfPart(third) }));
        }

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal(
            "=== pitch.pptx ===\n[slide 1]\nWelcome\n\n[slide 1 notes]\nMention the pilot\n\n[slide 2]\nPricing\nTeam plan 12 per seat\n\n[slide 3 notes]\nOnly notes here",
            documents.Text);
    }

    [Fact]
    public void Load_PptxWithoutSlides_HasNoText()
    {
        using (PresentationDocument document = PresentationDocument.Create(PathOf("blank.pptx"), PresentationDocumentType.Presentation))
            document.AddPresentationPart().Presentation = new P.Presentation();

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal([new MeetingDocumentSkip("blank.pptx", "no text (empty, or only images)")], documents.Skipped);
    }

    private static void WritePdf(string path, IReadOnlyList<string?> pageTexts)
    {
        PdfDocumentBuilder builder = new();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (string? pageText in pageTexts)
        {
            PdfPageBuilder page = builder.AddPage(PageSize.A4);
            if (pageText is not null) page.AddText(pageText, 12, new PdfPoint(25, 700), font);
        }

        File.WriteAllBytes(path, builder.Build());
    }

    private static SlidePart AddSlide(PresentationPart presentation, IReadOnlyList<string> lines, string? notes)
    {
        SlidePart slide = presentation.AddNewPart<SlidePart>();
        slide.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(TextShape(2, null, lines))));
        if (notes is not null)
        {
            NotesSlidePart notesPart = slide.AddNewPart<NotesSlidePart>();
            // A real notes page: the slide picture, a slide number, an untyped placeholder, then the notes body.
            notesPart.NotesSlide = new P.NotesSlide(new P.CommonSlideData(new P.ShapeTree(
                TextShape(2, P.PlaceholderValues.SlideImage, []),
                TextShape(3, P.PlaceholderValues.SlideNumber, ["7"]),
                TextShape(4, null, ["not notes"], placeholderWithoutType: true),
                TextShape(5, P.PlaceholderValues.Body, [notes]))));
        }

        return slide;
    }

    private static P.Shape TextShape(uint id, P.PlaceholderValues? placeholderType, IReadOnlyList<string> lines, bool placeholderWithoutType = false)
    {
        P.ApplicationNonVisualDrawingProperties applicationProperties = new();
        if (placeholderType is { } type) applicationProperties.Append(new P.PlaceholderShape { Type = type });
        else if (placeholderWithoutType) applicationProperties.Append(new P.PlaceholderShape());

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = $"Shape {id}" },
                new P.NonVisualShapeDrawingProperties(),
                applicationProperties),
            new P.ShapeProperties(),
            new P.TextBody(new OpenXmlElement[] { new A.BodyProperties() }
                .Concat(lines.Select(line => new A.Paragraph(new A.Run(new A.Text(line)))))));
    }
}
