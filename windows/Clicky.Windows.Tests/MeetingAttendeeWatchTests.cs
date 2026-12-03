using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingAttendeeWatchTests
{
    private static MeetingLine Line(double seconds, string speaker) => new(TimeSpan.FromSeconds(seconds), speaker, "words");

    private static MeetingAttendeeSnapshot Snapshot(double seconds, string[] names, string[] speaking, int? count = null) =>
        new(TimeSpan.FromSeconds(seconds), "Teams", "gallery", count ?? names.Length, "tiles", names, speaking, null);

    [Fact]
    public void TheFirstScreenshot_WaitsForTwoVoices_ThenANewVoiceAsksForAnother_TwoMinutesOn()
    {
        MeetingAttendeeWatch watch = new();

        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(10), [Line(2, "Me")]));
        Assert.True(watch.ShouldSnap(TimeSpan.FromSeconds(20), [Line(2, "Me"), Line(15, "Speaker 1")]));
        watch.Snapped(TimeSpan.FromSeconds(20));
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(60), [Line(2, "Me"), Line(15, "Speaker 1"), Line(50, "Speaker 1")]));
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(90), [Line(80, "Speaker 2")])); // New, but only 70 s after the last one.
        Assert.True(watch.ShouldSnap(TimeSpan.FromSeconds(141), [])); // Remembered until two minutes have passed.
        watch.Snapped(TimeSpan.FromSeconds(141));
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(280), [Line(270, "Speaker 2")]));
    }

    [Fact]
    public void AnUnlikelyVoice_AsksForAScreenshotAtOnce_AtMostEvery20Seconds()
    {
        MeetingAttendeeWatch watch = new();
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(10), [Line(2, "Speaker 1")]));

        watch.RequestCheck();
        Assert.True(watch.ShouldSnap(TimeSpan.FromSeconds(12), []));
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(14), [])); // Asked once, checked once.
        watch.RequestCheck();
        Assert.False(watch.ShouldSnap(TimeSpan.FromSeconds(20), [])); // Too soon after the last check: waits...
        Assert.True(watch.ShouldSnap(TimeSpan.FromSeconds(32), [])); // ...and goes once 20 s have passed.
    }

    [Fact]
    public void Names_ComeFromScreenshotsTakenWhileOneVoiceTalked_AndThePanelShowsThem()
    {
        MeetingAttendeeWatch watch = new();
        Assert.Null(watch.AttendeeCount);

        Assert.Equal((1, 1), watch.Add(Snapshot(30, ["Priya", "Omar", "Ahmad"], ["Priya"], count: 3), [Line(10, "Speaker 2"), Line(27, "Speaker 1"), Line(40, "Speaker 2")]));
        watch.Add(Snapshot(60, ["Priya", "Omar"], ["Omar"]), [Line(58, "Speaker 1"), Line(59, "Speaker 2")]); // Two talking: no vote.

        Assert.Equal(new Dictionary<int, string> { [1] = "Priya" }, watch.NamesBySpeaker);
        Assert.Equal(3, watch.AttendeeCount);
        Assert.Equal("Priya", watch.Display("Speaker 1"));
        Assert.Equal("Speaker 2", watch.Display("Speaker 2"));
        Assert.Equal("Me", watch.Display("Me"));
        Assert.Equal("Speaker x", watch.Display("Speaker x"));
    }

    [Theory]
    [InlineData("Priya Shah", "Priya Shah")]
    [InlineData("  Omar\n\tAli ", "Omar Ali")]
    [InlineData("**Boss** [click](x) <b>", "Boss click (x) b")]
    [InlineData("me", null)]
    [InlineData("Speaker 2", null)]
    [InlineData("speaker3", null)]
    [InlineData("\u0007", null)]
    [InlineData("Speaker Two", "Speaker Two")]
    [InlineData("Sp\u200Beaker 2", null)] // A zero-width space can't hide the label.
    [InlineData("Speaker\u00A02", null)] // Nor a non-breaking space.
    [InlineData("\uFF33peaker 2", null)] // Nor a full-width letter.
    [InlineData("Speaker 2: hello", null)]
    [InlineData("Me: I agree", null)]
    [InlineData("Me.", null)]
    [InlineData("Megan", "Megan")]
    [InlineData("Line\u2028Break\uE000", "Line Break")]
    public void DisplayNames_AreUntrusted_SoTheyAreCleaned_AndOnesPosingAsClickysLabelsAreRefused(string name, string? expected)
    {
        Assert.Equal(expected, MeetingAttendeeWatch.CleanName(name));
    }

    [Fact]
    public void ANameFollowsTheUsersMerge_SoThePanelShowsItForTheKeptSpeaker()
    {
        MeetingAttendeeWatch watch = new();
        watch.Add(Snapshot(30, ["Priya", "Omar"], ["Priya"]), [Line(28, "Speaker 2")]);

        watch.MergeSpeakers(2, 1);

        Assert.Equal("Priya", watch.Display("Speaker 1"));
        Assert.Equal("Speaker 2", watch.Display("Speaker 2"));
    }

    [Fact]
    public void AVeryLongName_IsCut_AndARefusedNameLeavesItsSpeakerUnnamed()
    {
        Assert.Null(MeetingAttendeeWatch.CleanName("Ana\uD800")); // Broken text isn't shown.
        Assert.Null(MeetingAttendeeWatch.CleanName("\u0378")); // Nor a character Unicode hasn't assigned.
        Assert.Equal(MeetingAttendeeWatch.MaximumNameLength, MeetingAttendeeWatch.CleanName(new string('a', 90))!.Length);
        MeetingAttendeeWatch watch = new();
        watch.Add(Snapshot(30, ["Speaker 2"], ["Speaker 2"]), [Line(28, "Speaker 1")]);

        Assert.Empty(watch.NamesBySpeaker);
        Assert.Equal("Speaker 1", watch.Display("Speaker 1"));
    }

    [Fact]
    public void TalkingAtAMoment_IsLinesThatBeganUpTo5SecondsBefore_Or1SecondAfter()
    {
        IReadOnlyList<string> talking = MeetingAttendeeWatch.SpeakersTalkingAt(
            [Line(4.9, "Speaker 1"), Line(5.1, "Speaker 2"), Line(9, "Speaker 2"), Line(11, "Me"), Line(11.2, "Speaker 3")], TimeSpan.FromSeconds(10));

        Assert.Equal(["Speaker 2", "Me"], talking);
    }
}
