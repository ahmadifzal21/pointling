using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public class MeetingNotesTests
{
    private static readonly IReadOnlyList<MeetingLine> Transcript =
    [
        new(TimeSpan.FromSeconds(5), "Me", "Morning, thanks for making time."),
        new(TimeSpan.FromSeconds(62), "Speaker 1", "I'll send   the revised\nquote by Friday."),
        new(TimeSpan.FromSeconds(130), "Speaker 2", "Can someone check the SSO setup?"),
        new(TimeSpan.FromSeconds(190), "Me", "I can take the SSO check."),
    ];

    private static readonly DateTimeOffset StartedAt = new(2026, 12, 2, 14, 5, 0, TimeSpan.FromHours(5));

    [Fact]
    public void Parse_ReadsAFencedReplyWithTextAround_AndChecksQuotes()
    {
        string reply = """
            Here are the notes:
            ```json
            {
              "title": "Pilot pricing call",
              "summary": ["Agreed the pilot scope.", "  ", "Pricing still open."],
              "decisions": ["Run a 4-week pilot"],
              "openQuestions": [],
              "actionItems": [
                {"owner": "Speaker 1", "task": "Send the revised quote", "due": "Friday", "quote": "i'll send the REVISED quote by friday", "at": "01:02"},
                {"owner": "me", "task": "Check the SSO setup", "due": null, "quote": "I can take the SSO check.", "at": "03:10"},
                {"owner": "Speaker 2", "task": "Book the follow-up", "due": "", "quote": "Let's book a follow-up", "at": "02:10"},
              ],
            }
            ```
            """;

        MeetingNotes notes = MeetingNotes.Parse(reply, Transcript)!;

        Assert.Equal("Pilot pricing call", notes.Title);
        Assert.Equal(["Agreed the pilot scope.", "Pricing still open."], notes.Summary);
        Assert.Equal(["Run a 4-week pilot"], notes.Decisions);
        Assert.Empty(notes.OpenQuestions);
        Assert.Equal(
            [
                new MeetingActionItem("Speaker 1", "Send the revised quote", "Friday", "i'll send the REVISED quote by friday", "01:02", QuoteVerified: true),
                new MeetingActionItem("Me", "Check the SSO setup", null, "I can take the SSO check.", "03:10", QuoteVerified: true),
                new MeetingActionItem("Speaker 2", "Book the follow-up", null, "Let's book a follow-up", "02:10", QuoteVerified: false),
            ],
            notes.ActionItems);
    }

    [Fact]
    public void Parse_ToleratesOddShapes()
    {
        string reply = """
            {
              "summary": "One line summary.",
              "decisions": [1, "Keep the date", null],
              "openQuestions": {"not": "a list"},
              "actionItems": [
                "not an object",
                {"owner": "", "task": "Owner left blank"},
                {"owner": "UNASSIGNED", "task": "Owner unassigned", "quote": 42},
                {"task": "  "},
                {"owner": "Sarah", "task": "Named owner", "due": 3}
              ]
            }
            """;

        MeetingNotes notes = MeetingNotes.Parse(reply, Transcript)!;

        Assert.Equal("Meeting notes", notes.Title);
        Assert.Equal(["One line summary."], notes.Summary);
        Assert.Equal(["Keep the date"], notes.Decisions);
        Assert.Empty(notes.OpenQuestions);
        Assert.Equal(
            [
                new MeetingActionItem(MeetingNotes.Unassigned, "Owner left blank", null, "", "", QuoteVerified: false),
                new MeetingActionItem(MeetingNotes.Unassigned, "Owner unassigned", null, "", "", QuoteVerified: false),
                new MeetingActionItem("Sarah", "Named owner", null, "", "", QuoteVerified: false),
            ],
            notes.ActionItems);
    }

    [Fact]
    public void Parse_WithoutActionItemsOrLists_GivesEmptyLists()
    {
        MeetingNotes notes = MeetingNotes.Parse("""{"title": "  Short  ", "actionItems": "none"}""", Transcript)!;

        Assert.Equal("Short", notes.Title);
        Assert.Empty(notes.Summary);
        Assert.Empty(notes.Decisions);
        Assert.Empty(notes.ActionItems);
    }

    [Theory]
    [InlineData("")]
    [InlineData("The notes pass timed out.")]
    [InlineData("} before {")]
    [InlineData("{ \"title\": ")]
    [InlineData("{ \"title\": \"x\", oops }")]
    public void Parse_ReturnsNullWithoutAReadableObject(string reply)
    {
        Assert.Null(MeetingNotes.Parse(reply, Transcript));
    }

    [Fact]
    public void RenderMarkdown_WritesTheNotesFile()
    {
        MeetingNotes notes = new(
            "Pilot pricing call",
            ["Agreed the pilot scope."],
            [],
            ["Who signs off on security?"],
            [
                new("Unassigned", "Update the wiki", null, "", "", false),
                new("Speaker 10", "Late joiner task", null, "ok", "", true),
                new("Sarah", "Named owner", null, "", "", false),
                new("Speaker 2", "Book the follow-up", "next week", "Let's book a follow-up", "02:10", false),
                new("Me", "Check the SSO setup", null, "I can take the SSO check.", "03:10", true),
                new("Speaker 1", "Send the revised quote", "Friday", "I'll send the revised quote by Friday.", "01:02", true),
            ]);

        string markdown = MeetingNotes.RenderMarkdown(notes, Transcript, StartedAt, TimeSpan.FromSeconds(3725));

        Assert.Equal(
            """
            # Pilot pricing call

            - **Date:** 2026-12-02 14:05
            - **Duration:** 01:02:05
            - **Participants:** Me, Speaker 1, Speaker 2

            ## Summary

            - Agreed the pilot scope.

            ## Decisions

            - None.

            ## Open questions

            - Who signs off on security?

            ## Action items

            ### Me

            - [ ] Check the SSO setup — [03:10] "I can take the SSO check."

            ### Speaker 1

            - [ ] Send the revised quote (due: Friday) — [01:02] "I'll send the revised quote by Friday."

            ### Speaker 2

            - [ ] Book the follow-up (due: next week) (quote not found)

            ### Speaker 10

            - [ ] Late joiner task — "ok"

            ### Sarah

            - [ ] Named owner (quote not found)

            ### Unassigned

            - [ ] Update the wiki (quote not found)

            ## Transcript

            **[00:05] Me:** Morning, thanks for making time.
            **[01:02] Speaker 1:** I'll send   the revised
            quote by Friday.
            **[02:10] Speaker 2:** Can someone check the SSO setup?
            **[03:10] Me:** I can take the SSO check.

            """.ReplaceLineEndings("\n"),
            markdown);
    }

    [Fact]
    public void RenderMarkdown_WithNoActionItems_SaysNone()
    {
        MeetingNotes notes = new("Quick sync", ["Nothing much."], ["Ship it"], [], []);

        string markdown = MeetingNotes.RenderMarkdown(notes, Transcript, StartedAt, TimeSpan.FromMinutes(4));

        Assert.Contains("## Open questions\n\n- None.\n\n## Action items\n\n- None.\n\n## Transcript", markdown);
        Assert.Contains("- **Duration:** 04:00", markdown);
    }

    [Fact]
    public void RenderMarkdown_Fallback_KeepsTheTranscriptWhenTheNotesPassFailed()
    {
        IReadOnlyList<MeetingLine> onlyThem = [new(TimeSpan.FromSeconds(1), "Speaker 1", "Hello?")];

        string markdown = MeetingNotes.RenderMarkdown(null, onlyThem, StartedAt, TimeSpan.FromSeconds(30));

        Assert.Equal(
            """
            # Meeting notes

            - **Date:** 2026-12-02 14:05
            - **Duration:** 00:30
            - **Participants:** Me, Speaker 1

            ## Summary

            The notes pass failed, so there is no summary or action items. The full transcript is below.

            ## Transcript

            **[00:01] Speaker 1:** Hello?

            """.ReplaceLineEndings("\n"),
            markdown);
    }
}
