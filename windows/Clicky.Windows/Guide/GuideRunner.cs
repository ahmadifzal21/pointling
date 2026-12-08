namespace Clicky.Windows.Guide;

/// <summary>
/// The guide's state machine: which chapter and step is showing, and how signals, Next, Back, Skip chapter and Close move
/// it. No WPF and no timers (the clock is passed in), so every transition is tested. Nothing advances or expires by itself
/// (WCAG 2.2.1): a step ends only when the user does the thing or presses a button. Empty chapters and steps whose required
/// target can't be found, or whose <see cref="GuideStep.ShowWhen"/> doesn't hold, are skipped. A divert (e.g. a failed first answer sending the user to sign in) runs another
/// chapter and then comes back to the step that diverted.
/// </summary>
internal sealed class GuideRunner
{
    private readonly Func<GuideChapterId, IReadOnlyList<GuideStep>> chapterSteps;
    private readonly Func<GuideTarget, bool> canFindTarget;
    private readonly Func<GuideStep?> finishStep;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<GuideContext> context;
    private readonly Dictionary<string, string> choices = [];
    private readonly Stack<(GuideChapterId Chapter, int StepIndex)> diverts = new();
    private IReadOnlyList<GuideStep> steps = [];
    private int stepIndex;
    private DateTimeOffset stepShownAt;

    /// <param name="chapterSteps">A chapter's steps, read each time the runner enters it.</param>
    /// <param name="canFindTarget">Whether a <see cref="GuideStep.RequiresTarget"/> step's target is on screen now.</param>
    /// <param name="finishStep">The card after the last chapter (null: the guide just closes).</param>
    /// <param name="context">The configuration and CLI report now, for <see cref="GuideStep.ShowWhen"/> and choice states.</param>
    public GuideRunner(Func<GuideChapterId, IReadOnlyList<GuideStep>> chapterSteps, Func<GuideTarget, bool> canFindTarget,
        Func<GuideStep?> finishStep, Func<DateTimeOffset> clock, Func<GuideContext> context)
    {
        this.chapterSteps = chapterSteps;
        this.canFindTarget = canFindTarget;
        this.finishStep = finishStep;
        this.clock = clock;
        this.context = context;
    }

    /// <summary>The guide (or a diverted chapter) started.</summary>
    public event Action<GuideChapterId, GuideTrigger>? Shown;

    /// <summary>A step's card is now showing.</summary>
    public event Action<GuideChapterId, GuideStep>? StepViewed;

    /// <summary>The user left a step: by doing it, or with Next or Back.</summary>
    public event Action<GuideStep, GuideCompletionMethod>? StepCompleted;

    /// <summary>A chapter's last step was done (by action or Next), not skipped.</summary>
    public event Action<GuideChapterId>? ChapterFinished;

    /// <summary>The guide closed on this step, after it showed for this long.</summary>
    public event Action<GuideStep, TimeSpan>? Closed;

    /// <summary>Anything the card shows changed: the step, its hint, or the guide closed.</summary>
    public event Action? Changed;

    public bool IsOpen { get; private set; }
    public bool IsOnFinishStep { get; private set; }
    public GuideChapterId CurrentChapter { get; private set; }
    public GuideStep? CurrentStep => !IsOpen ? null : IsOnFinishStep ? steps[0] : steps[stepIndex];
    public string? CurrentHint { get; private set; }
    public bool IsDiverted => diverts.Count > 0;

    /// <summary>What the steps are read against now, with the choices clicked since the guide started and whether a divert is running.</summary>
    public GuideContext Context => context() with { Choices = choices, IsDiverted = IsDiverted };

    /// <summary>"Step n of N" within the chapter, counting only the steps that will show.</summary>
    public int StepNumber => IsOnFinishStep ? 1 : Enumerable.Range(0, stepIndex + 1).Count(index => IsShowable(steps[index]));
    public int StepCount => IsOnFinishStep ? 1 : steps.Count(IsShowable);

    /// <summary>Back works everywhere except the very first step of the guide.</summary>
    public bool CanGoBack => IsOpen && (PreviousShowable(stepIndex) >= 0 || IsDiverted
        || ChaptersWithStepsBefore(IsOnFinishStep ? GuideChapters.Order.Count : PositionOf(CurrentChapter)).Any());

    /// <summary>Opens the guide at the first step that will show, from <paramref name="chapter"/> on (any open guide restarts).</summary>
    public void Start(GuideChapterId chapter, GuideTrigger trigger)
    {
        diverts.Clear();
        choices.Clear();
        Shown?.Invoke(chapter, trigger);
        if (!EnterFirstChapterFrom(PositionOf(chapter))) ShowFinishOrClose();
    }

    public void Handle(GuideSignal signal)
    {
        if (CurrentStep is not { } step) return;
        if (signal is GuideSignal.ChoiceMade made) choices[made.StepId] = made.ChoiceId;
        if (step.IsDone(signal))
        {
            Leave(step, GuideCompletionMethod.Action);
            Advance();
            return;
        }
        if (step.DivertTo(signal) is { } divertChapter && divertChapter != CurrentChapter && FirstShowable(StepsOf(divertChapter)) >= 0)
        {
            diverts.Push((CurrentChapter, stepIndex));
            Shown?.Invoke(divertChapter, GuideTrigger.Divert);
            EnterFirstChapterFrom(PositionOf(divertChapter));
            return;
        }
        if (step.StuckHint(signal) is { } hint && hint != CurrentHint)
        {
            CurrentHint = hint;
            Changed?.Invoke();
        }
    }

    public void Next()
    {
        if (CurrentStep is not { } step) return;
        Leave(step, GuideCompletionMethod.Next);
        Advance();
    }

    public void Back()
    {
        if (CurrentStep is not { } step || !CanGoBack) return;
        Leave(step, GuideCompletionMethod.Back);
        if (IsOnFinishStep)
        {
            IsOnFinishStep = false;
            EnterLastChapterBefore(GuideChapters.Order.Count);
            return;
        }
        int previousIndex = PreviousShowable(stepIndex);
        if (previousIndex >= 0) Enter(CurrentChapter, steps, previousIndex);
        else if (diverts.TryPop(out (GuideChapterId Chapter, int StepIndex) returnTo)) Return(returnTo);
        else EnterLastChapterBefore(PositionOf(CurrentChapter));
    }

    /// <summary>Leaves the chapter without finishing it: back to where a divert came from, or on to the next chapter.</summary>
    public void SkipChapter()
    {
        if (!IsOpen) return;
        if (IsOnFinishStep) Close();
        else LeaveChapter();
    }

    public void Close()
    {
        if (CurrentStep is not { } step) return;
        IsOpen = false;
        IsOnFinishStep = false;
        diverts.Clear();
        Closed?.Invoke(step, clock() - stepShownAt);
        Changed?.Invoke();
    }

    private void Leave(GuideStep step, GuideCompletionMethod method) => StepCompleted?.Invoke(step, method);

    private void Advance()
    {
        if (IsOnFinishStep)
        {
            Close();
            return;
        }
        int nextIndex = NextShowable(stepIndex);
        if (nextIndex >= 0)
        {
            Enter(CurrentChapter, steps, nextIndex);
            return;
        }
        ChapterFinished?.Invoke(CurrentChapter);
        LeaveChapter();
    }

    private void LeaveChapter()
    {
        if (diverts.TryPop(out (GuideChapterId Chapter, int StepIndex) returnTo)) Return(returnTo);
        else if (!EnterFirstChapterFrom(PositionOf(CurrentChapter) + 1)) ShowFinishOrClose();
    }

    /// <summary>Back to the step that diverted, so the user can try it again.</summary>
    private void Return((GuideChapterId Chapter, int StepIndex) returnTo) => Enter(returnTo.Chapter, StepsOf(returnTo.Chapter), returnTo.StepIndex);

    /// <summary>Where a chapter comes in <see cref="GuideChapters.Order"/>; one missing from it counts as after the last.</summary>
    private static int PositionOf(GuideChapterId chapter) => GuideChapters.Order.TakeWhile(each => each != chapter).Count();

    private bool EnterFirstChapterFrom(int position)
    {
        foreach (GuideChapterId chapter in GuideChapters.Order.Skip(position))
        {
            IReadOnlyList<GuideStep> chapterStepList = StepsOf(chapter);
            int firstIndex = FirstShowable(chapterStepList);
            if (firstIndex < 0) continue;
            Enter(chapter, chapterStepList, firstIndex);
            return true;
        }
        return false;
    }

    /// <summary>Back across chapters: the last step that will show of the nearest earlier chapter that has one.</summary>
    private void EnterLastChapterBefore(int position)
    {
        GuideChapterId chapter = ChaptersWithStepsBefore(position).Last();
        Enter(chapter, StepsOf(chapter), LastShowable(chapter));
    }

    private IEnumerable<GuideChapterId> ChaptersWithStepsBefore(int position) =>
        GuideChapters.Order.Take(position).Where(chapter => LastShowable(chapter) >= 0);

    private void ShowFinishOrClose()
    {
        if (finishStep() is { } finish)
        {
            IsOnFinishStep = true;
            Enter(GuideChapterId.Welcome, [finish], 0);
            return;
        }
        Close();
    }

    private void Enter(GuideChapterId chapter, IReadOnlyList<GuideStep> chapterStepList, int index)
    {
        CurrentChapter = chapter;
        steps = chapterStepList;
        stepIndex = index;
        CurrentHint = null;
        IsOpen = true;
        stepShownAt = clock();
        StepViewed?.Invoke(chapter, steps[index]);
        Changed?.Invoke();
    }

    private IReadOnlyList<GuideStep> StepsOf(GuideChapterId chapter) => chapterSteps(chapter);

    private bool IsShowable(GuideStep step) => (!step.RequiresTarget || canFindTarget(step.Target)) && step.ShowWhen(Context);

    private int FirstShowable(IReadOnlyList<GuideStep> chapterStepList)
    {
        for (int index = 0; index < chapterStepList.Count; index++) if (IsShowable(chapterStepList[index])) return index;
        return -1;
    }

    private int LastShowable(GuideChapterId chapter)
    {
        IReadOnlyList<GuideStep> chapterStepList = StepsOf(chapter);
        for (int index = chapterStepList.Count - 1; index >= 0; index--) if (IsShowable(chapterStepList[index])) return index;
        return -1;
    }

    private int NextShowable(int afterIndex)
    {
        for (int index = afterIndex + 1; index < steps.Count; index++) if (IsShowable(steps[index])) return index;
        return -1;
    }

    private int PreviousShowable(int beforeIndex)
    {
        if (IsOnFinishStep) return -1;
        for (int index = beforeIndex - 1; index >= 0; index--) if (IsShowable(steps[index])) return index;
        return -1;
    }
}
