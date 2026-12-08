using Clicky.Windows.Configuration;
using Clicky.Windows.Guide;

namespace Clicky.Windows.Tests;

/// <summary>Every transition of the guide's state machine, on made-up chapters and a hand-moved clock.</summary>
public sealed class GuideRunnerTests
{
    private static GuideStep Step(string id, bool requiresTarget = false) => new(id, id, "body")
    {
        IsDone = signal => signal is GuideSignal.ButtonClicked { Name: var name } && name == id,
        RequiresTarget = requiresTarget,
        Target = GuideTarget.Named(id)
    };

    private sealed class Rig
    {
        public readonly Dictionary<GuideChapterId, IReadOnlyList<GuideStep>> Chapters = new()
        {
            [GuideChapterId.Welcome] = [Step("w1")],
            [GuideChapterId.Talk] = [Step("t1"), Step("t2", requiresTarget: true), Step("t3")],
            [GuideChapterId.Meetings] = [Step("m1")],
            [GuideChapterId.SetUp] = [Step("s1"), Step("s2")]
        };
        public readonly HashSet<string> FoundTargets = [];
        public readonly List<string> Events = [];
        public GuideStep? Finish = new("done", "All set", "body");
        public DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        public GuideContext Context = new(new ClickyConfiguration(), null);
        public readonly GuideRunner Runner;

        public Rig()
        {
            Runner = new GuideRunner(chapter => Chapters.TryGetValue(chapter, out IReadOnlyList<GuideStep>? steps) ? steps : [],
                target => FoundTargets.Contains(target.Name!), () => Finish, () => Now, () => Context);
            Runner.Shown += (chapter, trigger) => Events.Add($"shown {chapter} {trigger}");
            Runner.StepViewed += (chapter, step) => Events.Add($"viewed {chapter} {step.Id}");
            Runner.StepCompleted += (step, method) => Events.Add($"left {step.Id} {method}");
            Runner.ChapterFinished += chapter => Events.Add($"finished {chapter}");
            Runner.Closed += (step, dwell) => Events.Add($"closed {step.Id} {dwell.TotalSeconds}s");
            Runner.Changed += () => Events.Add("changed");
        }

        public string Current => Runner.CurrentStep?.Id ?? "closed";

        public void Do(string name) => Runner.Handle(new GuideSignal.ButtonClicked(name));
    }

    [Fact]
    public void ShowWhen_IsReadLive_SoAChoiceReplansTheStepsAfterIt_AndBackSkipsTheHiddenOnes()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Talk] =
        [
            Step("t1") with { IsDone = signal => signal is GuideSignal.ChoiceMade { StepId: "t1" } },
            Step("t2") with { ShowWhen = context => context.Choices.TryGetValue("t1", out string? choice) && choice == "b" },
            Step("t3") with { ShowWhen = context => context.Configuration.ModelsFolder is null }
        ];
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Assert.Equal(2, rig.Runner.StepCount); // t2 waits for its choice.

        rig.Runner.Handle(new GuideSignal.ChoiceMade("t1", "a"));
        Assert.Equal("t3", rig.Current);
        rig.Runner.Back();
        Assert.Equal("t1", rig.Current);
        rig.Runner.Handle(new GuideSignal.ChoiceMade("t1", "b")); // A new choice: t2 now shows.
        Assert.Equal(("t2", "b"), (rig.Current, rig.Runner.Context.Choices["t1"]));

        rig.Context = new GuideContext(new ClickyConfiguration { ModelsFolder = "D:\\models" }, null);
        rig.Runner.Next(); // t3 no longer shows: on to the next chapter.
        Assert.Equal("m1", rig.Current);

        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray); // A fresh start forgets the choices.
        Assert.Empty(rig.Runner.Context.Choices);
        Assert.Equal(1, rig.Runner.StepCount);
    }

    [Fact]
    public void Start_ShowsTheFirstStep_AndTheVeryFirstStepHasNoBack()
    {
        Rig rig = new();
        Assert.False(rig.Runner.IsOpen);
        Assert.Null(rig.Runner.CurrentStep);
        Assert.False(rig.Runner.CanGoBack);

        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);

        Assert.Equal(["shown Welcome FirstRun", "viewed Welcome w1", "changed"], rig.Events);
        Assert.True(rig.Runner.IsOpen);
        Assert.Equal((1, 1), (rig.Runner.StepNumber, rig.Runner.StepCount));
        Assert.False(rig.Runner.CanGoBack);
        rig.Runner.Back(); // Nothing before the very first step.
        Assert.Equal("w1", rig.Current);
    }

    [Fact]
    public void DoingTheThing_CompletesTheStep_AndEmptyChaptersAndMissingTargetsAreSkipped()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.SetUp] = []; // Empty: from Welcome straight to Talk.
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        rig.Events.Clear();

        rig.Do("nothing");
        Assert.Empty(rig.Events);
        rig.Do("w1");

        Assert.Equal(["left w1 Action", "finished Welcome", "viewed Talk t1", "changed"], rig.Events);
        Assert.Equal((1, 2), (rig.Runner.StepNumber, rig.Runner.StepCount)); // t2's target isn't on screen.
        Assert.True(rig.Runner.CanGoBack);
        rig.Runner.Next();
        Assert.Equal("t3", rig.Current);
        Assert.Equal((2, 2), (rig.Runner.StepNumber, rig.Runner.StepCount));

        rig.FoundTargets.Add("t2");
        rig.Runner.Back();
        Assert.Equal("t2", rig.Current);
        Assert.Equal((2, 3), (rig.Runner.StepNumber, rig.Runner.StepCount));
        rig.Runner.Next();
        rig.Runner.Next(); // Dictate is empty: on to Meetings.
        Assert.Equal((GuideChapterId.Meetings, "m1"), (rig.Runner.CurrentChapter, rig.Current));
    }

    [Fact]
    public void TheWalk_FollowsTheChapterOrder_SetUpBeforeTalk_AndNeverEntersKeys()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Keys] = [Step("k1")];
        rig.FoundTargets.Add("t2");
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        List<string> walked = [rig.Current];
        while (rig.Runner.IsOpen && !rig.Runner.IsOnFinishStep)
        {
            rig.Runner.Next();
            walked.Add(rig.Current);
        }

        Assert.Equal(["w1", "s1", "s2", "t1", "t2", "t3", "m1", "done"], walked);
        rig.Runner.Back();
        Assert.Equal("m1", rig.Current);
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.Back();
        Assert.Equal("s2", rig.Current);
    }

    [Fact]
    public void Back_FromAChaptersFirstStep_GoesToTheLastStepThatShowsOfTheChapterBefore()
    {
        Rig rig = new();
        rig.Runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        rig.Events.Clear();

        rig.Runner.Back();

        Assert.Equal(["left m1 Back", "viewed Talk t3", "changed"], rig.Events);
        rig.Chapters[GuideChapterId.Talk] = [Step("t1"), Step("t2", requiresTarget: true)];
        rig.Runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        rig.Runner.Back();
        Assert.Equal("t1", rig.Current); // t2's target is missing.
        rig.Runner.Back();
        Assert.Equal("s2", rig.Current); // Set up comes before Talk.
    }

    [Fact]
    public void AHint_ShowsUnderTheStep_OnlyWhenItChanges()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Welcome] = [Step("w1") with { StuckHint = signal => signal is GuideSignal.ButtonClicked { Name: "stuck" } ? "Keep holding." : null }];
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        rig.Events.Clear();

        rig.Do("other");
        rig.Do("stuck");
        rig.Do("stuck");

        Assert.Equal("Keep holding.", rig.Runner.CurrentHint);
        Assert.Equal(["changed"], rig.Events);
        rig.Do("w1");
        Assert.Null(rig.Runner.CurrentHint); // A new step starts clean.
    }

    [Fact]
    public void ADivert_RunsAnotherChapter_ThenComesBackToTheStepThatDiverted()
    {
        Rig rig = new();
        GuideStep diverting = Step("t1") with
        {
            DivertTo = signal => signal switch
            {
                GuideSignal.ButtonClicked { Name: "signin" } => GuideChapterId.SetUp,
                GuideSignal.ButtonClicked { Name: "dictate" } => GuideChapterId.Dictate, // Empty: no detour.
                GuideSignal.ButtonClicked { Name: "self" } => GuideChapterId.Talk,
                _ => null
            },
            StuckHint = signal => signal is GuideSignal.ButtonClicked { Name: "dictate" } ? "Not signed in." : null
        };
        rig.Chapters[GuideChapterId.Talk] = [diverting, Step("t3")];
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);

        rig.Do("self");
        rig.Do("dictate");
        Assert.Equal(("t1", "Not signed in."), (rig.Current, rig.Runner.CurrentHint));
        rig.Events.Clear();
        rig.Do("signin");

        Assert.Equal(["shown SetUp Divert", "viewed SetUp s1", "changed"], rig.Events);
        Assert.True(rig.Runner.IsDiverted);
        Assert.True(rig.Runner.Context.IsDiverted); // The steps see it, so a divert's rerun can skip what was chosen.
        Assert.True(rig.Runner.CanGoBack);
        rig.Do("s1");
        rig.Do("s2");
        Assert.Equal(("t1", false, false), (rig.Current, rig.Runner.IsDiverted, rig.Runner.Context.IsDiverted));
        Assert.Contains("finished SetUp", rig.Events);

        rig.Do("signin");
        rig.Runner.Back(); // Back from the detour's first step: home again.
        Assert.Equal(("t1", false), (rig.Current, rig.Runner.IsDiverted));
        rig.Do("signin");
        rig.Runner.SkipChapter(); // So does skipping the detour.
        Assert.Equal(("t1", false), (rig.Current, rig.Runner.IsDiverted));
    }

    [Fact]
    public void SkipChapter_MovesOnWithoutFinishingIt_AndTheFinishCardEndsTheGuide()
    {
        Rig rig = new();
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Runner.SkipChapter();
        Assert.Equal("m1", rig.Current);
        Assert.DoesNotContain("finished Talk", rig.Events);
        rig.Runner.SkipChapter();

        Assert.True(rig.Runner.IsOnFinishStep);
        Assert.Equal(("done", 1, 1), (rig.Current, rig.Runner.StepNumber, rig.Runner.StepCount));
        Assert.True(rig.Runner.CanGoBack);
        rig.Runner.Back();
        Assert.Equal(("m1", false), (rig.Current, rig.Runner.IsOnFinishStep));
        rig.Runner.Next();
        Assert.True(rig.Runner.IsOnFinishStep);
        rig.Now += TimeSpan.FromSeconds(3);
        rig.Runner.SkipChapter();

        Assert.False(rig.Runner.IsOpen);
        Assert.Equal("closed done 3s", rig.Events[^2]);
    }

    [Fact]
    public void NextOnTheFinishCard_ClosesTheGuide_AndWithoutOneTheLastChapterCloses()
    {
        Rig rig = new();
        rig.Runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        rig.Runner.Next();
        rig.Runner.Next();
        Assert.Equal(["left done Next", "closed done 0s", "changed"], rig.Events[^3..]);
        Assert.False(rig.Runner.IsOnFinishStep);

        rig.Finish = null;
        rig.Runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        rig.Runner.SkipChapter();
        Assert.False(rig.Runner.IsOpen);
    }

    [Fact]
    public void Start_WithNothingLeftToShow_ShowsTheFinishCard_OrNothing()
    {
        Rig rig = new();
        rig.Chapters.Clear();
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Assert.Equal("done", rig.Current);
        Assert.False(rig.Runner.CanGoBack); // No chapter before it has a step.

        rig.Runner.Close();
        rig.Finish = null;
        rig.Events.Clear();
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Assert.Equal(["shown Talk Tray"], rig.Events);
        Assert.False(rig.Runner.IsOpen);
    }

    [Fact]
    public void Close_ReportsHowLongTheStepShowed_AndAClosedGuideIgnoresEverything()
    {
        Rig rig = new();
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Do("signin");
        rig.Now += TimeSpan.FromSeconds(12.5);

        rig.Runner.Close();

        Assert.Equal(["closed t1 12.5s", "changed"], rig.Events[^2..]);
        rig.Events.Clear();
        rig.Runner.Close();
        rig.Runner.Next();
        rig.Runner.Back();
        rig.Runner.SkipChapter();
        rig.Do("t1");
        Assert.Empty(rig.Events);
        Assert.False(rig.Runner.CanGoBack);
    }

    [Fact]
    public void Start_WhileOpen_RestartsAndForgetsADetour()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Talk] = [Step("t1") with { DivertTo = _ => GuideChapterId.SetUp }];
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        rig.Do("anything");
        Assert.True(rig.Runner.IsDiverted);

        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.Tray);

        Assert.Equal(("w1", false), (rig.Current, rig.Runner.IsDiverted));
    }

    [Fact]
    public void ARunnerNobodyListensTo_StillMoves_AndSkipsStepsWhoseTargetIsMissing()
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Meetings] = [Step("m0", requiresTarget: true), Step("m1")];
        rig.Chapters[GuideChapterId.Talk] = [Step("t1") with
        {
            DivertTo = signal => signal is GuideSignal.ButtonClicked { Name: "signin" } ? GuideChapterId.SetUp : null,
            StuckHint = _ => "Hint."
        }, Step("t2", requiresTarget: true), Step("t3")];
        GuideRunner runner = new(chapter => rig.Chapters.TryGetValue(chapter, out IReadOnlyList<GuideStep>? steps) ? steps : [], _ => false,
            () => null, () => DateTimeOffset.Now, () => rig.Context);

        runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        runner.Handle(new GuideSignal.ReplyReady());
        Assert.Equal("Hint.", runner.CurrentHint);
        runner.Handle(new GuideSignal.ButtonClicked("signin"));
        Assert.True(runner.IsDiverted);
        runner.Back();
        runner.Next();
        Assert.Equal("t3", runner.CurrentStep!.Id);
        runner.Back();
        Assert.Equal("t1", runner.CurrentStep!.Id); // t2's target is missing.
        runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        Assert.Equal("m1", runner.CurrentStep!.Id);
        runner.Close();
        Assert.False(runner.IsOpen);
    }

    [Fact]
    public void AStepsDefaults_NeverFinishDivertOrHint()
    {
        GuideStep plain = new("x", "Title", "Body");
        GuideSignal signal = new GuideSignal.ReplyReady();
        Assert.False(plain.IsDone(signal));
        Assert.Null(plain.DivertTo(signal));
        Assert.Null(plain.StuckHint(signal));
        Assert.Equal(("Next", null, GuideTargetKind.None), (plain.NextLabel, plain.CloseLabel, plain.Target.Kind));
        Assert.Equal(new GuideTarget(GuideTargetKind.OwnElement, AutomationId: "Setting.voice"), GuideTarget.Element("Setting.voice"));
    }
}
