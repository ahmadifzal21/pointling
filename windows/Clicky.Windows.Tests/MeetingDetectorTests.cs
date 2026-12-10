using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

/// <summary>Noticing a call from the apps using the microphone, and offering notes once per call.</summary>
public sealed class MeetingDetectorTests
{
    private static readonly TopLevelWindow MeetTab = new(1, "chrome", "Meet - abc-defg-hij", true, false, 1200, 800);
    private static readonly TopLevelWindow OtherTab = new(2, "chrome", "Inbox - Gmail", true, false, 1200, 800);

    [Theory]
    [InlineData("MSTeams_8wekyb3d8bbwe", "Microsoft Teams")]
    [InlineData("Microsoft.Teams.SlimCoreVdiHost.win-x64_8wekyb3d8bbwe", "Microsoft Teams")]
    [InlineData(@"C:#Users#Ana#AppData#Roaming#Zoom#bin#Zoom.exe", "Zoom")]
    [InlineData(@"C:#Program Files#Zoom#bin#CptHost.exe", "Zoom")]
    [InlineData(@"C:#Users#Ana#AppData#Local#slack#app-4.41#slack.exe", "Slack")]
    [InlineData(@"C:#Users#Ana#AppData#Local#Discord#app-1.0#Discord.exe", "Discord")]
    [InlineData(@"C:#Program Files#Webex#webex.exe", "Webex")]
    [InlineData(@"C:#Program Files#Teams#ms-teams.exe", "Microsoft Teams")]
    [InlineData(@"C:#Program Files#Teams#Teams.exe", "Microsoft Teams")]
    [InlineData(@"C:#Program Files#Webex#CiscoCollabHost.exe", "Webex")]
    [InlineData(@"C:#Program Files#Webex#atmgr.exe", "Webex")]
    [InlineData(@"C:#Program Files#WhatsApp#WhatsApp.exe", "WhatsApp")]
    [InlineData("5319275A.WhatsAppDesktop_cv1g1gvanyjgm", "WhatsApp")]
    [InlineData(@"C:#Program Files#Google#Chrome#Application#chrome.exe", "Google Meet")] // With a Meet call window open.
    [InlineData(@"C:#Users#Ana#AppData#Local#PointlingApp#current#Pointling.exe", null)] // Pointling's own microphone.
    [InlineData("Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe", null)]
    public void ACallApp_UsingTheMicrophone_IsNamed(string user, string? expected) =>
        Assert.Equal(expected, MeetingDetector.CallApp([user], () => [OtherTab, MeetTab]));

    [Fact]
    public void ABrowser_CountsOnlyWithACallWindowOpen()
    {
        int windowReads = 0;
        Assert.Null(MeetingDetector.CallApp([@"C:#Program Files#Google#Chrome#Application#chrome.exe"], () => { windowReads++; return [OtherTab]; }));
        Assert.Equal(1, windowReads);
        Assert.Null(MeetingDetector.CallApp([], () => [MeetTab]));
        Assert.Equal("Slack", MeetingDetector.CallApp(["Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe", @"C:#slack#slack.exe"], () => []));
    }

    [Fact]
    public void AnEntry_IsInUse_OnlyWhenStartedAndNotStopped()
    {
        Assert.True(MeetingDetector.IsInUse(134351532335135743L, 0L));
        Assert.False(MeetingDetector.IsInUse(134351532335135743L, 134351537502414360L));
        Assert.False(MeetingDetector.IsInUse(0L, 0L));
        Assert.False(MeetingDetector.IsInUse(null, 0L));
        Assert.False(MeetingDetector.IsInUse(134351532335135743L, null));
        Assert.False(MeetingDetector.IsInUse("1", 0L));
    }

    private sealed class Rig
    {
        public List<string> Users = [];
        public readonly MeetingSettings Settings = new();
        public bool IsBusy;
        public readonly List<string> Offers = [];
        public readonly MeetingDetector Detector;

        public Rig()
        {
            Detector = new MeetingDetector(() => Users, () => [], () => Settings, () => IsBusy);
            Detector.MeetingNoticed += Offers.Add;
        }

        public void Poll(int times = 1)
        {
            for (int poll = 0; poll < times; poll++) Detector.Poll();
        }
    }

    [Fact]
    public void ACall_IsOfferedOnItsSecondPoll_OncePerCall()
    {
        Rig rig = new();
        rig.Poll();
        Assert.Empty(rig.Offers);
        rig.Users = [@"C:#Zoom#Zoom.exe"];
        rig.Poll();
        Assert.Empty(rig.Offers); // Seen once: could be a blip.
        rig.Poll(3);
        Assert.Equal(["Zoom"], rig.Offers);

        rig.Users = [];
        rig.Poll();
        rig.Users = [@"C:#Zoom#Zoom.exe"];
        rig.Poll(2);
        Assert.Equal(["Zoom", "Zoom"], rig.Offers); // A new call is offered again.
    }

    [Fact]
    public void ACallDuringNotesOrTheTour_OrAnIgnoredApp_OrWithAutoDetectOff_IsNeverOffered()
    {
        Rig rig = new() { IsBusy = true, Users = [@"C:#Zoom#Zoom.exe"] };
        rig.Poll(2);
        rig.IsBusy = false;
        rig.Poll(2); // The notes stopped mid-call: this call was already handled.
        Assert.Empty(rig.Offers);

        rig.Users = ["MSTeams_8wekyb3d8bbwe"];
        rig.Settings.IgnoredApps.Add("microsoft teams");
        rig.Poll(3);
        Assert.Empty(rig.Offers);

        rig.Users = [@"C:#slack#slack.exe"];
        rig.Settings.AutoDetect = false;
        rig.Poll(3);
        Assert.Empty(rig.Offers);
        rig.Settings.AutoDetect = true;
        rig.Poll(2);
        Assert.Equal(["Slack"], rig.Offers);

        MeetingDetector unheard = new(() => [@"C:#slack#slack.exe"], () => [], () => new MeetingSettings(), () => false);
        unheard.Poll();
        unheard.Poll(); // Offered with nobody listening: nothing happens.
    }

    [Fact]
    public void TheOffer_StartsNotes_SaysNotNow_OrNeverAsksForThatApp()
    {
        List<string> done = [];
        (string title, string body, (string Label, Action Run)[] choices) = MeetingDetector.Offer("Zoom", () => done.Add("start"), () => done.Add("never"));
        Assert.Equal("Take notes for this Zoom call?", title);
        Assert.Contains("Nothing is recorded until you press Start notes.", body);
        Assert.Equal(["Start notes", "Not now", "Never for Zoom"], choices.Select(choice => choice.Label));
        foreach ((_, Action run) in choices) run();
        Assert.Equal(["start", "never"], done);
    }
}
