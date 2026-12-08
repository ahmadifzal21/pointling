using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Input;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// Chapters 2 and 3: what finishes each step, and every control they point at, found in a real notepad and a real meeting
/// panel on STA, so a wording change in either window fails here (the notepad's picker: DictationNotepadWindowTests).
/// </summary>
public sealed class GuideDictateAndMeetingsTests
{
    private static readonly ClickyConfiguration DefaultConfiguration = new();
    private static readonly DisplayMonitor Everywhere = new("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 40000), 96, 96, true);

    private static GuideStep Step(IReadOnlyList<GuideStep> steps, string id) => steps.Single(step => step.Id == id);

    [Fact]
    public void Dictate_PicksABox_TypesIntoIt_AndSaysWhyANoteDidntLand()
    {
        IReadOnlyList<GuideStep> steps = DictateChapter.Steps(DefaultConfiguration);
        Assert.Equal(["2.1", "2.2", "2.3"], steps.Select(step => step.Id));

        GuideStep pick = steps[0];
        Assert.Equal(new GuideAction("Open Notepad", GuideActionIds.OpenNotepad), pick.Action);
        Assert.True(pick.IsDone(new GuideSignal.OtherAppFocused()));
        Assert.False(pick.IsDone(new GuideSignal.TrayClicked(0, 0)));

        GuideStep speak = steps[1];
        Assert.Equal(["Ctrl", "Alt", "Space"], speak.Keys);
        Assert.StartsWith("Press Ctrl + Alt + Space, talk,", speak.Body);
        Assert.True(speak.IsDone(new GuideSignal.DictationFinished(TextInsertionResult.Inserted)));
        Assert.False(speak.IsDone(new GuideSignal.DictationFinished(TextInsertionResult.FocusMoved)));
        Assert.False(speak.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal(DictationNotepadSession.FailureText(TextInsertionResult.WindowIsElevated) + " Then try again.",
            speak.StuckHint(new GuideSignal.DictationFinished(TextInsertionResult.WindowIsElevated)));
        Assert.Equal(DictationNotepadSession.FailureText(TextInsertionResult.Failed), speak.StuckHint(new GuideSignal.DictationFinished(TextInsertionResult.Failed)));
        Assert.Null(speak.StuckHint(new GuideSignal.ReplyReady()));

        GuideStep models = steps[2];
        Assert.Equal((GuideTarget.Named("Dictation model"), true), (models.Target, models.RequiresTarget));
        Assert.True(models.IsDone(new GuideSignal.ConfigChanged("dictation.speechModel")));
        Assert.False(models.IsDone(new GuideSignal.ConfigChanged("dictation.polish")));
        Assert.False(models.IsDone(new GuideSignal.ReplyReady()));
    }

    [Theory]
    [InlineData("ctrl+shift+d", "Ctrl + Shift + D")]
    [InlineData("", null)]
    [InlineData("ctrl+alt", null)] // No key besides the modifiers: the app turns dictation off.
    [InlineData("nonsense", null)]
    public void Dictate_FollowsTheDictationShortcut_AndIsEmptyWhileItIsOff(string shortcut, string? shown)
    {
        ClickyConfiguration configuration = new() { Dictation = { Shortcut = shortcut } };
        IReadOnlyList<GuideStep> steps = DictateChapter.Steps(configuration);
        if (shown is null) Assert.Empty(steps);
        else Assert.Equal(shown, string.Join(" + ", steps[1].Keys));
    }

    [Fact]
    public void Meetings_IsAPracticeRun_FromTheTrayToSavedNotes()
    {
        IReadOnlyList<GuideStep> steps = MeetingsChapter.Steps(DefaultConfiguration);
        Assert.Equal(["3.1", "3.2", "3.3", "3.4", "3.5", "3.6", "3.7"], steps.Select(step => step.Id));
        Assert.All(steps.Skip(1), step => Assert.True(step.RequiresTarget)); // Every panel step hides while no panel is open.

        GuideStep start = Step(steps, "3.1");
        Assert.Equal(GuideTarget.TrayIcon, start.Target);
        Assert.True(start.IsDone(new GuideSignal.MeetingRunning(true)));
        Assert.False(start.IsDone(new GuideSignal.MeetingRunning(false)));
        Assert.False(start.IsDone(new GuideSignal.ReplyReady()));

        GuideStep heard = Step(steps, "3.2");
        Assert.Equal((GuideTarget.Element(GuideMeetingPanel.TranscriptId), "I see my words"), (heard.Target, heard.NextLabel));
        Assert.False(heard.IsDone(new GuideSignal.MeetingRunning(true)));

        GuideStep consent = Step(steps, "3.3");
        Assert.True(consent.IsDone(new GuideSignal.ButtonClicked("Copy consent note")));
        Assert.False(consent.IsDone(new GuideSignal.ButtonClicked("Stop & save")));
        Assert.False(consent.IsDone(new GuideSignal.ReplyReady()));

        GuideStep devices = Step(steps, "3.4");
        Assert.True(devices.IsDone(new GuideSignal.ConfigChanged("meeting.microphoneDevice")));
        Assert.True(devices.IsDone(new GuideSignal.ConfigChanged("meeting.outputDevice")));
        Assert.False(devices.IsDone(new GuideSignal.ConfigChanged("meeting.transcription.provider")));
        Assert.False(devices.IsDone(new GuideSignal.ReplyReady()));

        Assert.Equal(GuideTarget.Element(GuideMeetingPanel.CallHeardOnId), Step(steps, "3.5").Target);

        GuideStep transcriber = Step(steps, "3.6");
        Assert.True(transcriber.IsDone(new GuideSignal.ConfigChanged("meeting.transcription.provider")));
        Assert.False(transcriber.IsDone(new GuideSignal.ConfigChanged("meeting.outputDevice")));
        Assert.False(transcriber.IsDone(new GuideSignal.ReplyReady()));

        GuideStep stop = Step(steps, "3.7");
        Assert.True(stop.IsDone(new GuideSignal.MeetingRunning(false)));
        Assert.False(stop.IsDone(new GuideSignal.MeetingRunning(true)));
        Assert.False(stop.IsDone(new GuideSignal.ReplyReady()));
    }

    private static MeetingPanelWindow ShowPanel(List<string> copied)
    {
        MeetingPanelWindow panel = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, text => { copied.Add(text); return true; }, _ => { },
            TranscriberChoices: () => [], ChooseTranscriber: _ => { }), _ => true, _ => { }, (_, _) => { }) { Opacity = 0 };
        panel.Show();
        return panel;
    }

    [Fact] public void StopAndSave_InAMinimizedPanel_IsNotFound() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = ShowPanel([]);
        GuideMeetingPanel.Watch(panel, _ => { }); // (Task C10 drops the second argument.)
        GuideTargetResolver resolver = new(() => [panel], () => [Everywhere]);
        GuideTarget stop = GuideTarget.Element(GuideMeetingPanel.StopId);
        Assert.NotNull(resolver.Resolve(stop));
        Descendants<Button>(panel).Single(button => AutomationProperties.GetName(button) == "Minimize meeting notes").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Null(resolver.Resolve(stop));
        panel.Close();
    });

    [Fact]
    public void EveryMeetingStepsTarget_IsFoundInARealPanel_AndTheConsentClickIsHeard() => StaTestThread.Run(() =>
    {
        List<string> copied = [];
        MeetingPanelWindow panel = ShowPanel(copied);
        panel.AddLine(new MeetingLine(TimeSpan.Zero, "Me", "Hello there.")); // A line's words are in the panel's tree too.
        GuideTargetResolver resolver = new(() => [panel], () => [Everywhere]);
        IReadOnlyList<GuideStep> panelSteps = MeetingsChapter.Steps(DefaultConfiguration).Skip(1).ToArray();
        Assert.All(panelSteps.Where(step => step.Id is "3.2" or "3.3" or "3.5" or "3.7"), step => Assert.Null(resolver.Resolve(step.Target))); // Not watched yet.

        List<GuideSignal> signals = [];
        GuideMeetingPanel.Watch(panel, signals.Add);
        Assert.All(panelSteps, step => Assert.NotNull(resolver.Resolve(step.Target)));

        Button consent = Descendants<Button>(panel).Single(button => AutomationProperties.GetAutomationId(button) == GuideMeetingPanel.ConsentNoteId);
        consent.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Single(copied); // The panel's own click still copies the note.
        Assert.Equal([new GuideSignal.ButtonClicked("Copy consent note")], signals);

        // The speakers step hides once the call is known to play on headphones, and comes back on speakers.
        GuideTarget heardOn = Step(panelSteps, "3.5").Target;
        panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Headphones, "Headset"));
        Assert.Null(resolver.Resolve(heardOn));
        panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Speakers, "Laptop speakers"));
        Assert.NotNull(resolver.Resolve(heardOn));
        panel.Close();
    });

    [Fact]
    public void FollowingTheMeeting_WatchesItsPanelOnceItIsUp_AndPublishesStartAndSave() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow? panel = null;
        List<GuideSignal> signals = [];
        Action<bool> runningChanged = GuideMeetingPanel.Follow(() => panel, signals.Add, System.Windows.Threading.Dispatcher.CurrentDispatcher);

        runningChanged(true); // The controller raises it before the panel exists.
        panel = ShowPanel([]);
        StaTestThread.DrainDispatcher();
        Assert.Equal([new GuideSignal.MeetingRunning(true)], signals);
        Assert.Contains(Descendants<Button>(panel), button => AutomationProperties.GetAutomationId(button) == GuideMeetingPanel.StopId);

        panel.Close();
        panel = null;
        runningChanged(true); // A meeting whose panel is already gone: nothing to watch.
        runningChanged(false);
        StaTestThread.DrainDispatcher();
        Assert.Equal([new GuideSignal.MeetingRunning(true), new GuideSignal.MeetingRunning(true), new GuideSignal.MeetingRunning(false)], signals);
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }
}
