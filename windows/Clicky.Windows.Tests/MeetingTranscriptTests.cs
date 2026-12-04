using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public class MeetingTranscriptTests
{
    private static MeetingLine Line(int seconds, string speaker, string text) => new(TimeSpan.FromSeconds(seconds), speaker, text);

    [Fact]
    public void Add_CountsLines_AndSnapshotIsACopy()
    {
        MeetingTranscript transcript = new();
        transcript.Add(Line(1, "Me", "Hi."));
        IReadOnlyList<MeetingLine> snapshot = transcript.Snapshot();
        transcript.Add(Line(2, "Speaker 1", "Hello."));

        Assert.Equal(2, transcript.Count);
        Assert.Single(snapshot);
        Assert.Equal([Line(1, "Me", "Hi."), Line(2, "Speaker 1", "Hello.")], transcript.Snapshot());
    }

    [Fact]
    public void Recent_IsEmptyForAnEmptyTranscript()
    {
        Assert.Empty(new MeetingTranscript().Recent(TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void Recent_KeepsLinesWithinTheWindowOfTheLatestLine_EvenWhenAddedOutOfOrder()
    {
        MeetingTranscript transcript = new();
        transcript.Add(Line(10, "Me", "old"));
        transcript.Add(Line(400, "Speaker 1", "latest"));
        transcript.Add(Line(220, "Me", "on the edge")); // the mic channel finished later than the loopback one
        transcript.Add(Line(219, "Speaker 2", "just outside"));

        Assert.Equal(["latest", "on the edge"], transcript.Recent(TimeSpan.FromMinutes(3)).Select(line => line.Text));
    }

    [Theory]
    [InlineData(-5, 3)]
    [InlineData(0, 3)]
    [InlineData(1, 2)]
    [InlineData(3, 0)]
    [InlineData(10, 0)]
    public void Since_ReturnsLinesFromTheIndexOn(int lineIndex, int expectedCount)
    {
        MeetingTranscript transcript = new();
        transcript.Add(Line(1, "Me", "one"));
        transcript.Add(Line(2, "Me", "two"));
        transcript.Add(Line(3, "Me", "three"));

        IReadOnlyList<MeetingLine> lines = transcript.Since(lineIndex);

        Assert.Equal(expectedCount, lines.Count);
        if (expectedCount > 0) Assert.Equal("three", lines[^1].Text);
    }

    [Fact]
    public void ToMarkdown_WritesBoldStampedLinesInTimeOrder()
    {
        MeetingTranscript transcript = new();
        transcript.Add(Line(65, "Speaker 1", "Can you share the deck?"));
        transcript.Add(Line(5, "Me", "Morning all."));
        transcript.Add(Line(3725, "Me", "Sure, one sec."));

        Assert.Equal(
            "**[00:05] Me:** Morning all.\n**[01:05] Speaker 1:** Can you share the deck?\n**[01:02:05] Me:** Sure, one sec.",
            transcript.ToMarkdown());
    }

    [Fact]
    public void FormatLines_PlainForPrompts_KeepsAddOrderForTheSameStart()
    {
        Assert.Equal("[00:07] Me: first\n[00:07] Speaker 1: second",
            MeetingTranscript.FormatLines([Line(7, "Me", "first"), Line(7, "Speaker 1", "second")], markdown: false));
        Assert.Equal("", new MeetingTranscript().ToMarkdown());
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(59, "00:59")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "01:00:00")]
    [InlineData(90061, "25:01:01")]
    public void FormatTime_SwitchesToHoursFromAnHour(int seconds, string expected)
    {
        Assert.Equal(expected, MeetingTranscript.FormatTime(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Add_FromManyThreads_KeepsEveryLine()
    {
        MeetingTranscript transcript = new();
        Parallel.For(0, 2000, index =>
        {
            transcript.Add(Line(index, index % 2 == 0 ? "Me" : "Speaker 1", $"line {index}"));
            _ = transcript.Recent(TimeSpan.FromSeconds(30));
        });

        Assert.Equal(2000, transcript.Count);
        Assert.Equal(2000, transcript.Snapshot().Select(line => line.Text).Distinct().Count());
    }
}
