using System.Collections.Concurrent;
using System.IO;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Guide;

namespace Clicky.Windows.Tests;

/// <summary>guide.json, the opt-in JSONL event log, and the hub that turns Clicky's own events into guide signals.</summary>
public sealed class GuideProgressAndEventsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-" + Guid.NewGuid().ToString("N"));

    public GuideProgressAndEventsTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static GuideRunner TwoChapterRunner() => new(chapter => chapter switch
    {
        GuideChapterId.Welcome => [new GuideStep("w1", "Welcome", "body") { IsDone = signal => signal is GuideSignal.ReplyReady }],
        GuideChapterId.Talk => [new GuideStep("t1", "Talk", "body") { IsDone = signal => signal is GuideSignal.ReplyReady }],
        _ => []
    }, _ => true, () => null, () => new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero), () => new GuideContext(new ClickyConfiguration(), null));

    [Fact]
    public void Progress_LivesBesideTheConfig_AndAMissingUnreadableOrEmptyFileIsAFreshStart()
    {
        string path = GuideProgress.PathNextTo(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
        Assert.Equal(Path.Combine(folder, "guide.json"), path);
        Assert.Equal("guide.json", GuideProgress.PathNextTo(Path.GetPathRoot(folder)!)); // A root has no folder above it.
        Assert.False(GuideProgress.Load(path).FirstRunOffered); // Missing.
        File.WriteAllText(path, "{ not json");
        Assert.False(GuideProgress.Load(path).FirstRunOffered);
        File.WriteAllText(path, "null");
        Assert.Empty(GuideProgress.Load(path).ChaptersDone);
        Assert.False(GuideProgress.Load(folder).FirstRunOffered); // A folder: access denied.

        new GuideProgress { FirstRunOffered = true, ChaptersDone = [GuideChapterId.Talk] }.Save(path);
        GuideProgress loaded = GuideProgress.Load(path);
        Assert.True(loaded.FirstRunOffered);
        Assert.Equal([GuideChapterId.Talk], loaded.ChaptersDone);
        Assert.Contains("\"chaptersDone\": [\n    \"talk\"", File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AFailedSave_IsLoggedNotThrown()
    {
        using ConsoleCapture console = new();
        new GuideProgress().Save(Path.Combine(folder, "missing", "guide.json"));
        Directory.CreateDirectory(Path.Combine(folder, "guide.json.tmp"));
        new GuideProgress().Save(Path.Combine(folder, "guide.json"));
        Assert.True(console.Text.Split("Couldn't save the guide's progress").Length - 1 >= 2);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)] // Someone upgrading: they have history already.
    [InlineData(true, true, false)]
    public void TheLauncher_OpensOnlyOnAFirstLaunch(bool offered, bool isHistoryEmpty, bool shouldOffer) =>
        Assert.Equal(shouldOffer, new GuideProgress { FirstRunOffered = offered }.ShouldOfferFirstRun(isHistoryEmpty));

    [Fact]
    public void ShowMeAround_ResumesAtTheFirstUnfinishedChapter_ElseSetUp()
    {
        GuideProgress progress = new();
        Assert.Equal(GuideChapterId.SetUp, progress.ResumeChapter());
        progress.ChaptersDone = [GuideChapterId.SetUp, GuideChapterId.Talk];
        Assert.Equal(GuideChapterId.Dictate, progress.ResumeChapter());
        progress.ChaptersDone = [.. Enum.GetValues<GuideChapterId>()];
        Assert.Equal(GuideChapterId.SetUp, progress.ResumeChapter());
    }

    [Fact]
    public void AnOlderGuideJson_KeepsItsProgress_AndSignInCountsAsSetUp()
    {
        string path = Path.Combine(folder, "guide.json");
        File.WriteAllText(path, """{"firstRunOffered":true,"chaptersDone":["welcome","talk","dictate","meetings","keys","signIn"]}""");

        GuideProgress progress = GuideProgress.Load(path);

        Assert.True(progress.FirstRunOffered);
        Assert.Equal([GuideChapterId.Welcome, GuideChapterId.Talk, GuideChapterId.Dictate, GuideChapterId.Meetings, GuideChapterId.Keys, GuideChapterId.SetUp],
            progress.ChaptersDone);
        Assert.Equal(GuideChapterId.SetUp, progress.ResumeChapter());
        Assert.Empty(GuideChapters.Steps(GuideChapterId.Keys, new ClickyConfiguration())); // Kept so the old id loads, never walked.
        progress.Save(path);
        Assert.Contains("\"signIn\"", File.ReadAllText(path)); // An older build reads it too.
    }

    [Fact]
    public void Tracking_SavesFinishedChaptersOnce_AndMarksTheLauncherOfferedWhenItIsLeftOrClosed()
    {
        string path = Path.Combine(folder, "guide.json");
        GuideProgress progress = new();
        GuideRunner runner = TwoChapterRunner();
        progress.Track(runner, path);

        runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        Assert.False(File.Exists(path)); // Showing it isn't enough: the user must do something with it.
        runner.Handle(new GuideSignal.ReplyReady());
        Assert.True(GuideProgress.Load(path).FirstRunOffered);
        Assert.Equal([GuideChapterId.Welcome], GuideProgress.Load(path).ChaptersDone);
        runner.Start(GuideChapterId.Welcome, GuideTrigger.Tray);
        runner.Next();
        runner.Next();
        Assert.Equal([GuideChapterId.Welcome, GuideChapterId.Talk], GuideProgress.Load(path).ChaptersDone);

        GuideProgress later = new();
        GuideRunner laterRunner = TwoChapterRunner();
        later.Track(laterRunner, Path.Combine(folder, "later.json"));
        laterRunner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        laterRunner.Close(); // "Later"
        Assert.True(GuideProgress.Load(Path.Combine(folder, "later.json")).FirstRunOffered);
    }

    [Fact]
    public void TheEventLog_WritesNothingUnlessTheEnvironmentAsks()
    {
        string path = Path.Combine(folder, "events.jsonl");
        Assert.Null(GuideEventLog.CreateIfEnabled(null, path, () => DateTimeOffset.Now));
        Assert.Null(GuideEventLog.CreateIfEnabled("0", path, () => DateTimeOffset.Now));
        Assert.NotNull(GuideEventLog.CreateIfEnabled("1", path, () => DateTimeOffset.Now));
        Assert.Equal("CLICKY_GUIDE_EVENTS", GuideEventLog.EnvironmentVariableName);
        Assert.EndsWith(Path.Combine("Clicky", "guide", "events.jsonl"), GuideEventLog.DefaultFilePath);
    }

    [Fact]
    public void TheEventLog_RecordsIdsMethodsAndTimes_AndTheFirstRealSuccessOnce()
    {
        string path = Path.Combine(folder, "guide", "events.jsonl");
        GuideRunner runner = TwoChapterRunner();
        GuideEventLog.CreateIfEnabled("1", path, () => new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero))!.Attach(runner);

        runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        runner.Handle(new GuideSignal.ReplyReady());
        runner.Back();
        runner.Next();
        runner.Handle(new GuideSignal.ReplyReady());
        runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        runner.Close();

        Assert.Equal(
        [
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"guide_shown","chapter":"welcome","trigger":"firstRun"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_viewed","chapter":"welcome","step":"w1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_completed","step":"w1","method":"action"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"first_success","step":"w1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_viewed","chapter":"talk","step":"t1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_completed","step":"t1","method":"back"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_viewed","chapter":"welcome","step":"w1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_completed","step":"w1","method":"next"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_viewed","chapter":"talk","step":"t1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_completed","step":"t1","method":"action"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_closed","step":"t1","dwellMs":0}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"guide_shown","chapter":"talk","trigger":"tray"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_viewed","chapter":"talk","step":"t1"}""",
            """{"at":"2026-12-04T09:00:00.0000000+00:00","event":"step_closed","step":"t1","dwellMs":0}"""
        ], File.ReadAllLines(path));
    }

    [Fact]
    public void AnEventLogThatCantBeWritten_IsLoggedNotThrown()
    {
        using ConsoleCapture console = new();
        File.WriteAllText(Path.Combine(folder, "blocker"), "");
        GuideRunner runner = TwoChapterRunner();
        new GuideEventLog(Path.Combine(folder, "blocker", "events.jsonl"), () => DateTimeOffset.Now).Attach(runner); // A file where the folder goes.
        new GuideEventLog(folder, () => DateTimeOffset.Now).Attach(runner); // A folder where the file goes.
        runner.Start(GuideChapterId.Welcome, GuideTrigger.Tray);
        Assert.True(console.Text.Split("Couldn't write the guide event log").Length - 1 >= 4);
    }

    [Fact]
    public void TurnEvents_BecomeSignals_AndATurnEndedSaysWhetherItWasAnswered()
    {
        GuideSignalHub hub = new();
        hub.Publish(new GuideSignal.ReplyReady()); // Nobody listening yet: nothing happens.
        GuideSignal? Map(int turnId, CompanionTurnEventKind kind, string text = "") => hub.ToSignal(new CompanionTurnEvent(1, turnId, kind, text, TimeSpan.Zero));

        Assert.Equal(new GuideSignal.TranscriptReady("hi"), Map(1, CompanionTurnEventKind.TranscriptReady, "hi"));
        Assert.Equal(new GuideSignal.PointerLanded(), Map(1, CompanionTurnEventKind.PointerLanded));
        Assert.Equal(new GuideSignal.TurnEnded(Answered: false), Map(1, CompanionTurnEventKind.TurnEnded));
        Assert.Equal(new GuideSignal.ReplyReady(), Map(1, CompanionTurnEventKind.ReplyReady));
        Assert.Equal(new GuideSignal.TurnEnded(Answered: true), Map(1, CompanionTurnEventKind.TurnEnded));
        Assert.Equal(new GuideSignal.TurnFailed("no"), Map(2, CompanionTurnEventKind.Failed, "no"));
        Assert.Equal(new GuideSignal.TurnEnded(Answered: false), Map(2, CompanionTurnEventKind.TurnEnded));
        Assert.Null(Map(2, CompanionTurnEventKind.CaptureDone));
        // A typed question's turn starts at "question"; a voice turn's at "release".
        Assert.Equal(new GuideSignal.TypedTurnStarted(), Map(3, CompanionTurnEventKind.TurnStarted, "question"));
        Assert.Null(Map(4, CompanionTurnEventKind.TurnStarted, "release"));
    }

    [Fact]
    public async Task TheHub_FollowsTheTurnLog_UntilTheFollowEnds()
    {
        GuideSignalHub hub = new();
        ConcurrentQueue<GuideSignal> published = new();
        hub.Published += published.Enqueue;
        CompanionTurnEventLog turnLog = new();
        int turnId = turnLog.StartTurn("release");
        turnLog.Append(turnId, CompanionTurnEventKind.TranscriptReady, "before");
        using CancellationTokenSource stopFollowing = new();

        Task following = hub.FollowTurnsAsync(turnLog.Follow(0, stopFollowing.Token));
        await Task.Delay(50);
        turnLog.Append(turnId, CompanionTurnEventKind.PointerLanded);
        Assert.True(SpinWait.SpinUntil(() => published.Count == 2, TimeSpan.FromSeconds(5)));
        stopFollowing.Cancel();
        await following.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([new GuideSignal.TranscriptReady("before"), new GuideSignal.PointerLanded()], published);
    }

    [Fact]
    public void TheHub_SaysWhichSettingsASaveChanged()
    {
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
        GuideSignalHub hub = new();
        List<GuideSignal> published = [];
        hub.Published += published.Add;
        hub.WatchConfiguration(store);

        store.UpdateAndSave(_ => { });
        Assert.Empty(published);
        store.UpdateAndSave(configuration => configuration.PushToTalkShortcut = "ctrl+shift");
        store.UpdateAndSave(configuration => configuration.StartWithWindows = !configuration.StartWithWindows);

        Assert.Equal([new GuideSignal.ConfigChanged("pushToTalkShortcut"), new GuideSignal.ConfigChanged("startWithWindows")], published);
    }
}
