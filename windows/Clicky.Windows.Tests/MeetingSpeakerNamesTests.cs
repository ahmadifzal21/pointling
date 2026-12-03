using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingSpeakerNamesTests
{
    private static MeetingAttendeeSnapshot Snapshot(string[] speaking, string[]? names = null, int? attendeeCount = null,
        string countSource = "unknown", string? selfName = null) =>
        new(TimeSpan.FromMinutes(5), "Zoom", "gallery", attendeeCount, countSource, names ?? speaking, speaking, selfName);

    private static void Vote(MeetingSpeakerNames speakerNames, string talkingLabel, string highlightedName, int times = 1)
    {
        for (int vote = 0; vote < times; vote++) speakerNames.AddSnapshot(Snapshot([highlightedName]), [talkingLabel]);
    }

    [Fact]
    public void Empty_HasNothing()
    {
        MeetingSpeakerNames speakerNames = new();

        Assert.Empty(speakerNames.NamesBySpeaker);
        Assert.Empty(speakerNames.AllNames);
        Assert.Null(speakerNames.AttendeeCount);
        Assert.Null(speakerNames.SelfName);
    }

    [Fact]
    public void OneHighlightedWhileOneSpeakerTalks_NamesThatSpeaker()
    {
        MeetingSpeakerNames speakerNames = new();

        Vote(speakerNames, "Speaker 2", "Bob Smith");

        Assert.Equal(new Dictionary<int, string> { [2] = "Bob Smith" }, speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void AmbiguousMoments_DoNotVote()
    {
        MeetingSpeakerNames speakerNames = new();

        speakerNames.AddSnapshot(Snapshot(["Ana", "Bob"]), ["Speaker 1"]);
        speakerNames.AddSnapshot(Snapshot(["Ana"]), ["Speaker 1", "Speaker 3"]);
        speakerNames.AddSnapshot(Snapshot([]), ["Speaker 1"]);
        speakerNames.AddSnapshot(Snapshot(["Ana"]), []);
        speakerNames.AddSnapshot(Snapshot(["Ana"]), ["Them"]);
        speakerNames.AddSnapshot(Snapshot(["Ana"]), ["Speaker two"]);

        Assert.Empty(speakerNames.NamesBySpeaker);
        Assert.Equal(["Ana", "Bob"], speakerNames.AllNames);
    }

    [Fact]
    public void HighlightedWhileMeTalks_IsTheSelfName_NeverASpeaker()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 1", "Ahmad"); // before Clicky knew Ahmad is the user

        Vote(speakerNames, "Me", "Ahmad");
        Vote(speakerNames, "Speaker 3", "Ahmad"); // after: ignored

        Assert.Equal("Ahmad", speakerNames.SelfName);
        Assert.Empty(speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void TheScreensYouMarker_WinsOverTheVoiceGuess()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Me", "Bob");
        Assert.Equal("Bob", speakerNames.SelfName);

        speakerNames.AddSnapshot(Snapshot([], names: ["Ana", "Bob"], selfName: "Ana"), ["Me"]);

        Assert.Equal("Ana", speakerNames.SelfName);
        Assert.Equal(["Bob", "Ana"], speakerNames.AllNames);
    }

    [Fact]
    public void ANameClaimedByTwoSpeakers_GoesToTheOneWithMoreVotes()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 2", "Ana");
        Vote(speakerNames, "Speaker 1", "Ana", times: 3);
        Vote(speakerNames, "Speaker 2", "Bob");

        Assert.Equal(new Dictionary<int, string> { [1] = "Ana", [2] = "Bob" }, speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void ASpeakerWhoseOnlyNameWasTaken_StaysUnnamed()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 1", "Ana", times: 2);
        Vote(speakerNames, "Speaker 4", "Ana");

        Assert.Equal(new Dictionary<int, string> { [1] = "Ana" }, speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void Ties_GoToTheEarliestVote()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 3", "Ana");
        Vote(speakerNames, "Speaker 1", "Ana");
        Vote(speakerNames, "Speaker 5", "Cy");
        Vote(speakerNames, "Speaker 5", "Dee");

        Assert.Equal(new Dictionary<int, string> { [3] = "Ana", [5] = "Cy" }, speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void AMostVotedName_BeatsAnEarlierOne()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 1", "Ana");
        Vote(speakerNames, "Speaker 1", "Bob", times: 2);

        Assert.Equal("Bob", speakerNames.NamesBySpeaker[1]);
    }

    [Fact]
    public void GenericAndDuplicateNames_CountAndAreKeptAsShown()
    {
        MeetingSpeakerNames speakerNames = new();
        speakerNames.AddSnapshot(Snapshot(["Guest"], names: ["Guest", "Guest", "iPhone", "JD", "Conference Room 4B"]), ["Speaker 2"]);
        Vote(speakerNames, "Speaker 3", "iPhone");
        Vote(speakerNames, "Speaker 4", "JD");
        Vote(speakerNames, "Speaker 5", "Guest");

        Assert.Equal(new Dictionary<int, string> { [2] = "Guest", [3] = "iPhone", [4] = "JD" }, speakerNames.NamesBySpeaker);
        Assert.Equal(["Guest", "iPhone", "JD", "Conference Room 4B"], speakerNames.AllNames);
    }

    [Fact]
    public void MergingSpeakers_KeepsTheKeptSpeakersName_OrGivesItTheMergedOnesVotes()
    {
        MeetingSpeakerNames speakerNames = new();
        Vote(speakerNames, "Speaker 1", "Priya");
        Vote(speakerNames, "Speaker 2", "Sam");
        Vote(speakerNames, "Speaker 4", "Omar", times: 3);
        Vote(speakerNames, "Speaker 3", "Omar"); // Omar is Speaker 4's, so 3 and 5 are unnamed.
        Vote(speakerNames, "Speaker 5", "Omar");
        Vote(speakerNames, "Speaker 7", "Lee");

        speakerNames.MergeSpeakers(2, 1); // Both named: the kept speaker keeps its name.
        speakerNames.MergeSpeakers(5, 3); // Neither named: the votes add up, to 2 for Omar...
        Vote(speakerNames, "Speaker 3", "Omar", times: 2); // ...so 2 more beat Speaker 4's 3.
        speakerNames.MergeSpeakers(7, 8); // Only the merged one named: the kept one takes the name.

        Assert.Equal(new Dictionary<int, string> { [1] = "Priya", [3] = "Omar", [8] = "Lee" }, speakerNames.NamesBySpeaker);
    }

    [Fact]
    public void AttendeeCount_IsTheHighestSeen_PreferringTheParticipantsList()
    {
        MeetingSpeakerNames speakerNames = new();
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 4, countSource: "tiles"), []);
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: null, countSource: "participants-list"), []);
        Assert.Equal(4, speakerNames.AttendeeCount);
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 6, countSource: "unknown"), []);
        Assert.Equal(6, speakerNames.AttendeeCount);

        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 3, countSource: "participants-list"), []);
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 5, countSource: "participants-list"), []);
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 2, countSource: "participants-list"), []);
        speakerNames.AddSnapshot(Snapshot([], attendeeCount: 9, countSource: "tiles"), []);

        Assert.Equal(5, speakerNames.AttendeeCount);
    }
}
