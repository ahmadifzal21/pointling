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
    public void Load_ReadsHtmlAsText_WithoutTagsScriptsStylesOrComments()
    {
        File.WriteAllText(PathOf("page.html"), """
            <html><head><title>Pricing</title><style>p { color: red; }</style>
            <script>var hidden = "<p>not text</p>";</script></head>
            <body><!-- a note
            for editors --><h1>Team&nbsp;plan</h1><p>12 &amp; up <b>per   seat</b></p><ul><li>SSO</li><li>Audit log</li></ul></body></html>
            """);
        File.WriteAllText(PathOf("old.HTM"), "<p>Legacy tier</p>");

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal("=== old.HTM ===\nLegacy tier\n\n=== page.html ===\nPricing\nTeam plan\n12 & up per seat\nSSO\nAudit log", documents.Text);
    }

    [Fact]
    public void Load_ReadsPointlingsOwnNotesLast_NewestFirst_SoTheyCantPushTheRealDocumentsOutOfTheBudget()
    {
        File.WriteAllText(PathOf("2026-12-01 0900 meeting.md"), new string('o', 60));
        File.WriteAllText(PathOf("2026-12-08 0900 meeting.md"), "last week's notes");
        File.WriteAllText(PathOf("2026-12-08 0900 meeting (2).md"), "same minute, saved second");
        File.WriteAllText(PathOf("brief.md"), "Price list");
        File.WriteAllText(PathOf("2026 plan.md"), "Roadmap"); // Starts with a year, but isn't a notes file.

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 217); // The oldest notes get 3 characters.

        Assert.Equal(["2026 plan.md", "brief.md", "2026-12-08 0900 meeting (2).md", "2026-12-08 0900 meeting.md", "2026-12-01 0900 meeting.md"],
            documents.UsedFiles);
        Assert.StartsWith("=== 2026 plan.md ===\nRoadmap\n\n=== brief.md ===\nPrice list", documents.Text);
        Assert.Contains("last week's notes", documents.Text);
        Assert.Equal(new MeetingDocumentSkip("2026-12-01 0900 meeting.md", "over the character budget, trimmed to 3 of 60 characters"),
            Assert.Single(documents.Skipped)); // The oldest notes are the ones cut.
    }

    [Fact]
    public void Load_CountsAWideCharacterAsFour_SinceItIsAboutAToken()
    {
        File.WriteAllText(PathOf("a-plan.md"), "日本語の計画"); // 6 wide characters cost 24.
        File.WriteAllText(PathOf("b-more.md"), "続き");

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 18 + 12); // "=== a-plan.md ===\n" is 18.

        Assert.Equal("=== a-plan.md ===\n日本語", documents.Text);
        Assert.Equal(
            [
                new MeetingDocumentSkip("a-plan.md", "over the character budget, trimmed to 3 of 6 characters"),
                new MeetingDocumentSkip("b-more.md", "over the character budget, not included"),
            ],
            documents.Skipped);
        Assert.Equal(3 + 2 * 2 + 4 * 3, MeetingDocuments.Cost("abcΩЖ日本語")); // Greek and Cyrillic about 2 a token, CJK about 1.
    }

    [Fact]
    public void Load_TrimsByWhatEachCharacterCosts_SoWideTextAtTheStartCantOverrunTheBudget_AndNeverSplitsAnEmoji()
    {
        File.WriteAllText(PathOf("a-mixed.md"), "日本" + new string('e', 40)); // Wide first: a share by length would keep 10, costing 16.
        Directory.CreateDirectory(PathOf("chat"));
        File.WriteAllText(PathOf("chat/b-chat.md"), "ab😀cd"); // The emoji is a surrogate pair, 4 for each half.

        MeetingDocumentSet mixed = MeetingDocuments.Load(folder, 19 + 12); // "=== a-mixed.md ===\n" is 19.
        MeetingDocumentSet chat = MeetingDocuments.Load(PathOf("chat"), 18 + 6); // "ab" and the emoji's first half fit, not its second.

        Assert.Equal("=== a-mixed.md ===\n日本eeee", mixed.Text);
        Assert.Equal(new MeetingDocumentSkip("a-mixed.md", "over the character budget, trimmed to 6 of 42 characters"), Assert.Single(mixed.Skipped));
        Assert.Equal("=== b-chat.md ===\nab", chat.Text);
        Assert.Equal(new MeetingDocumentSkip("b-chat.md", "over the character budget, trimmed to 2 of 6 characters"), Assert.Single(chat.Skipped));
    }

    [Fact]
    public void Load_LeavesOutAFileWhoseFirstCharacterDoesntFit_ButASmallerOneAfterItStillGoesIn()
    {
        File.WriteAllText(PathOf("a-plan.md"), "日本語"); // 18 + 12 = 30 spent.
        File.WriteAllText(PathOf("b-more.md"), "続き"); // 2 + 18 leaves 3, less than one wide character's 4.
        File.WriteAllText(PathOf("c-last.txt"), "x"); // 2 + 19 leaves 2 for its 1.

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 53);

        Assert.Equal("=== a-plan.md ===\n日本語\n\n=== c-last.txt ===\nx", documents.Text);
        Assert.Equal(new MeetingDocumentSkip("b-more.md", "over the character budget, not included"), Assert.Single(documents.Skipped));
    }

    [Fact]
    public void Load_ReadsOneCopyOfADocumentSavedInSeveralFormats_PreferringMarkdown_ButFallsBackWhenThatCopyHasNoText()
    {
        File.WriteAllText(PathOf("report.html"), "<p>Report from html</p>");
        File.WriteAllText(PathOf("Report.md"), "Report from markdown");
        File.WriteAllText(PathOf("report.txt"), "Report from text");
        File.WriteAllText(PathOf("guide.md"), "  ");
        File.WriteAllText(PathOf("guide.htm"), "<p>Guide from htm</p>");

        MeetingDocumentSet documents = MeetingDocuments.Load(folder, 10_000);

        Assert.Equal(["guide.htm", "Report.md"], documents.UsedFiles);
        Assert.Equal("=== guide.htm ===\nGuide from htm\n\n=== Report.md ===\nReport from markdown", documents.Text);
        Assert.Equal(
            [
                new MeetingDocumentSkip("guide.md", "no text (empty, or only images)"),
                new MeetingDocumentSkip("report.txt", "same name as Report.md, which was read instead"),
                new MeetingDocumentSkip("report.html", "same name as Report.md, which was read instead"),
            ],
            documents.Skipped);
    }

    [Theory]
    [InlineData("<meta charset=\"windows-1252\">")]
    [InlineData("<meta http-equiv=Content-Type content='text/html; charset=windows-1252'>")]
    [InlineData("")] // Not valid UTF-8 and no charset named: windows-1252, what Windows editors save.
    [InlineData("<meta charset=\"no-such-charset\">")] // A charset Windows doesn't know: windows-1252 as well.
    public void ReadHtmlText_NotValidUtf8_UsesTheCharsetThePageNames_ElseWindows1252(string meta)
    {
        byte[] bytes = [.. System.Text.Encoding.ASCII.GetBytes($"<html><head>{meta}</head><p>Team plan: "), 0xA3, 0x31, 0x32, 0x20, 0x96, 0x20, .. "yearly</p>"u8];

        Assert.EndsWith("<p>Team plan: \u00A312 \u2013 yearly</p>", MeetingDocuments.ReadHtmlText(bytes));
    }

    [Fact]
    public void ReadHtmlText_ReadsUtf8_WithOrWithoutAByteOrderMark_AndUtf16ByItsMark()
    {
        const string page = "<p>Team plan: \u00A312 \u2013 \u20AC14</p>";

        Assert.Equal(page, MeetingDocuments.ReadHtmlText(System.Text.Encoding.UTF8.GetBytes(page)));
        Assert.Equal(page, MeetingDocuments.ReadHtmlText([.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(page)]));
        Assert.Equal(page, MeetingDocuments.ReadHtmlText([.. System.Text.Encoding.Unicode.Preamble, .. System.Text.Encoding.Unicode.GetBytes(page)]));
        Assert.Equal(page, MeetingDocuments.ReadHtmlText([.. System.Text.Encoding.BigEndianUnicode.Preamble, .. System.Text.Encoding.BigEndianUnicode.GetBytes(page)]));
    }

    [Fact]
    public void CountReadableFiles_CountsWhatAMeetingCanRead_AndIsZeroForAFolderThatIsGone()
    {
        File.WriteAllText(PathOf("brief.md"), "text");
        File.WriteAllText(PathOf("page.html"), "<p>text</p>");
        File.WriteAllBytes(PathOf("photo.png"), [1]);

        Assert.Equal(2, MeetingDocuments.CountReadableFiles(folder));
        Assert.Equal(0, MeetingDocuments.CountReadableFiles(PathOf("not-there")));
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
