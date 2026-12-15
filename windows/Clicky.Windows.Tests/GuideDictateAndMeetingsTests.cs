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
/// Chapters 2 and 3: what finishes each step, and the Stop & save the meeting card points at, found in a real meeting panel on
/// STA, so a wording change there fails here.
/// </summary>
public sealed class GuideDictateAndMeetingsTests
{
    private static readonly ClickyConfiguration DefaultConfiguration = new();
    private static readonly DisplayMonitor Everywhere = new("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 40000), 96, 96, true);

    [Fact]
    public void Dictate_IsOneCard_ThatOpensNotepad_AndSaysWhyANoteDidntLand()
    {
        GuideStep dictate = Assert.Single(DictateChapter.Steps(DefaultConfiguration));
        Assert.Equal(("2.1", "Dictate anywhere", "Press Open Notepad. Then press Ctrl + Alt + Space, talk, and press it again. Your words land in Notepad."), (dictate.Id, dictate.Title, dictate.Body));
        Assert.Equal(new GuideAction("Open Notepad", GuideActionIds.OpenNotepad), dictate.Action);
        Assert.Equal(["Ctrl", "Alt", "Space"], dictate.Keys);
        Assert.True(dictate.IsDone(new GuideSignal.DictationFinished(TextInsertionResult.Inserted)));
        Assert.False(dictate.IsDone(new GuideSignal.DictationFinished(TextInsertionResult.FocusMoved)));
        Assert.False(dictate.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal(DictationNotepadSession.FailureText(TextInsertionResult.WindowIsElevated) + " Then try again.",
            dictate.StuckHint(new GuideSignal.DictationFinished(TextInsertionResult.WindowIsElevated)));
        Assert.Equal(DictationNotepadSession.FailureText(TextInsertionResult.Failed), dictate.StuckHint(new GuideSignal.DictationFinished(TextInsertionResult.Failed)));
        Assert.Null(dictate.StuckHint(new GuideSignal.ReplyReady()));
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
        else Assert.Equal((shown, $"Press Open Notepad. Then press {shown}, talk, and press it again. Your words land in Notepad."), (string.Join(" + ", steps[0].Keys), steps[0].Body));
    }

    [Fact]
    public void Meetings_IsAPracticeRun_FromTheTrayToSavedNotes()
    {
        IReadOnlyList<GuideStep> meetings = MeetingsChapter.Steps(DefaultConfiguration);
        Assert.Equal(["3.1", "3.2"], meetings.Select(s => s.Id));

        GuideStep start = meetings[0];
        Assert.Equal(GuideTarget.MenuItem("Start meeting notes"), start.Target);
        Assert.Equal(("Click here", GuideActionIds.ShowTrayMenu), (start.Bubble, start.Action!.Id));
        Assert.True(start.IsDone(new GuideSignal.MeetingRunning(true)));
        Assert.False(start.IsDone(new GuideSignal.MeetingRunning(false)));
        Assert.False(start.IsDone(new GuideSignal.ReplyReady()));

        Assert.Equal(("Say a sentence, then stop", "Your words appear as Me. In a real call, paste the consent note in the chat first. Then press Stop & save."), (meetings[1].Title, meetings[1].Body));
        Assert.Equal((GuideTarget.Element(GuideMeetingPanel.StopId), true), (meetings[1].Target, meetings[1].RequiresTarget)); // Hidden while no panel is open.
        Assert.True(meetings[1].IsDone(new GuideSignal.MeetingRunning(false)));
        Assert.False(meetings[1].IsDone(new GuideSignal.MeetingRunning(true)));
        Assert.False(meetings[1].IsDone(new GuideSignal.ReplyReady()));
    }

    private static MeetingPanelWindow ShowPanel(List<string> copied)
    {
        MeetingPanelWindow panel = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, text => { copied.Add(text); return true; }, _ => { },
            TranscriberChoices: () => [], ChooseTranscriber: _ => { }), _ => true, _ => { }) { Opacity = 0 };
        panel.Show();
        return panel;
    }

    [Fact] public void StopAndSave_InAHiddenOrMinimizedPanel_IsNotFound() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = ShowPanel([]);
        GuideMeetingPanel.Watch(panel);
        GuideTargetResolver resolver = new(() => [panel], () => [Everywhere]);
        GuideTarget stop = GuideTarget.Element(GuideMeetingPanel.StopId);
        Assert.NotNull(resolver.Resolve(stop));
        Descendants<Button>(panel).Single(button => AutomationProperties.GetName(button) == "Hide meeting notes").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Null(resolver.Resolve(stop));
        panel.ShowAgain();
        Assert.NotNull(resolver.Resolve(stop));
        panel.WindowState = WindowState.Minimized; // Win+D or Win+M.
        Assert.Null(resolver.Resolve(stop));
        panel.Close();
    });

    [Fact]
    public void StopAndSave_IsFoundInARealPanel_OnlyOnceItIsWatched() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = ShowPanel([]);
        panel.AddLine(new MeetingLine(TimeSpan.Zero, "Me", "Hello there.")); // A line's words are in the panel's tree too.
        GuideTargetResolver resolver = new(() => [panel], () => [Everywhere]);
        GuideTarget stop = MeetingsChapter.Steps(DefaultConfiguration)[1].Target;
        Assert.Null(resolver.Resolve(stop));
        GuideMeetingPanel.Watch(panel);
        Assert.NotNull(resolver.Resolve(stop));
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
