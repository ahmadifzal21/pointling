using System.Windows;
using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Guide;

/// <summary>The overlay calls the guide makes (the app passes <see cref="CursorOverlayManager"/>'s; tests record them).</summary>
internal sealed record GuideOverlay(Action ShowTransiently, Action<double, double, string?> PointAt, Action<ScreenMark> Draw,
    Action<ScreenMarkKind> RemoveMarks, Action ClearDrawing, Action ScheduleTransientHide);

/// <summary>
/// Puts the runner's steps on screen: for each step the buddy flies to the target with a short bubble and rings it (a
/// <see cref="ScreenMarkKind.TargetRing"/>, sized like a guided walkthrough's), and the card is placed beside it. Drawings fade
/// after overlay.drawingSeconds, so the ring is drawn again every 20 s while the step waits. Closing the guide clears the
/// drawing. With Windows animations off the buddy doesn't fly: the ring alone marks the target.
/// </summary>
internal sealed class GuidePresenter
{
    /// <summary>The space between the card and its target, in DIPs.</summary>
    private const int CardGapDips = 12;

    private readonly GuideRunner runner;
    private readonly GuideTargetResolver resolver;
    private readonly GuideOverlay overlay;
    private readonly Func<GuideCardWindow> createCard;
    private readonly Func<bool> areAnimationsOn;
    private readonly DispatcherTimer redrawTimer;
    private readonly DispatcherTimer followTimer;
    private GuideTargetSpot? spot;
    private string? shownHint;
    private IReadOnlyList<GuideChoiceState> shownChoiceStates = [];
    private string? latestModelStatus;
    private string? shownModelStatus;
    private bool celebrateNextStep;

    public GuidePresenter(GuideRunner runner, GuideTargetResolver resolver, GuideOverlay overlay, Func<GuideCardWindow> createCard,
        Func<bool> areAnimationsOn, Dispatcher dispatcher)
    {
        this.runner = runner;
        this.resolver = resolver;
        this.overlay = overlay;
        this.createCard = createCard;
        this.areAnimationsOn = areAnimationsOn;
        redrawTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        redrawTimer.Tick += (_, _) => MarkTarget(flyThere: false);
        followTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        followTimer.Tick += (_, _) => FollowTrayTarget();
        runner.StepCompleted += (_, method) => celebrateNextStep = method == GuideCompletionMethod.Action;
        runner.StepViewed += (_, _) => ShowCurrentStep();
        runner.Changed += ShowChange;
    }

    /// <summary>The card's action button was clicked, with the step's action id.</summary>
    public event Action<string>? ActionRequested;

    /// <summary>One of the step's choices was clicked, with its id.</summary>
    public event Action<string>? ChoiceRequested;

    internal GuideCardWindow? Card { get; private set; }
    internal bool IsRedrawing => redrawTimer.IsEnabled;

    /// <summary>How often a tray step looks for its target moving on (^ opened, icon right-clicked, menu closed); tests shorten it.</summary>
    internal TimeSpan FollowInterval
    {
        get => followTimer.Interval;
        set => followTimer.Interval = value;
    }

    internal bool IsFollowingTray => followTimer.IsEnabled;

    /// <summary>The user moved a tray step on (opened the ^ flyout, right-clicked the icon, closed the menu): fly to the new target.</summary>
    private void FollowTrayTarget()
    {
        GuideTargetSpot? now = resolver.Resolve(runner.CurrentStep!.Target); // Runs only while open: closing stops the timer.
        if (now?.Bounds == spot?.Bounds && now?.Bubble == spot?.Bubble) return;
        MarkTarget(flyThere: areAnimationsOn());
        PlaceCard();
    }

    /// <summary>How often a waiting step's ring is drawn again (20 s, inside the default 30 s drawing lifetime); tests shorten it.</summary>
    internal TimeSpan RedrawInterval
    {
        get => redrawTimer.Interval;
        set => redrawTimer.Interval = value;
    }

    /// <summary>
    /// Every signal comes through here: the resolver learns where the tray icon is, key caps follow the shortcut, the speech
    /// model's status is kept (even while the guide is closed), then the runner; a step still showing gets the model's line
    /// and its choices' states again (a CLI report or a saved setting may have changed them).
    /// </summary>
    public void HandleSignal(GuideSignal signal)
    {
        resolver.Observe(signal);
        if (signal is GuideSignal.ShortcutHeld shortcutHeld) Card?.SetKeysLit(shortcutHeld.IsHeld);
        if (signal is GuideSignal.ModelProgress modelProgress) latestModelStatus = modelProgress.Status;
        runner.Handle(signal);
        if (!runner.IsOpen) return;
        string? modelStatus = ModelStatusToShow();
        if (modelStatus != shownModelStatus)
        {
            shownModelStatus = modelStatus;
            Card!.SetModelStatus(modelStatus);
            PlaceCard();
        }
        IReadOnlyList<GuideChoiceState> states = ChoiceStates(runner.CurrentStep!);
        if (states.SequenceEqual(shownChoiceStates)) return;
        shownChoiceStates = states;
        Card!.SetChoiceStates(states); // Open means a step was shown, which made the card.
        PlaceCard(); // A choice's detail can grow the card; keep it inside the work area.
    }

    /// <summary>Only the Set up cards show the speech model's status, and only until it is ready.</summary>
    private string? ModelStatusToShow() =>
        runner.CurrentChapter == GuideChapterId.SetUp && latestModelStatus is { } status && !status.EndsWith("ready.", StringComparison.Ordinal) ? status : null;

    private IReadOnlyList<GuideChoiceState> ChoiceStates(GuideStep step)
    {
        GuideContext context = runner.Context;
        return [.. step.Choices.Select(choice => step.ChoiceState(choice.Id, context))];
    }

    /// <summary>
    /// Finds the target again now (an action just opened the window it is in, or "Show me" the tray menu), scrolls it into view
    /// and rings it; the buddy flies there only if the target is somewhere new.
    /// </summary>
    public void MarkTargetAgain()
    {
        if (!runner.IsOpen) return;
        GuideTarget target = runner.CurrentStep!.Target;
        resolver.BringIntoView(target);
        MarkTarget(flyThere: resolver.Resolve(target)?.Bounds is { } bounds && bounds != spot?.Bounds && areAnimationsOn());
        PlaceCard();
    }

    private void ShowCurrentStep()
    {
        GuideStep step = runner.CurrentStep!;
        spot = null;
        resolver.CloseTrayMenu();
        bool isTrayStep = step.Target.Kind is GuideTargetKind.TrayIcon or GuideTargetKind.TrayMenuItem;
        resolver.TrackTrayIcon(isTrayStep);
        if (isTrayStep) followTimer.Start();
        else followTimer.Stop();
        MarkTarget(flyThere: areAnimationsOn());
        redrawTimer.Stop();
        redrawTimer.Start();
        if (Card is null)
        {
            Card = createCard();
            Card.BackRequested += runner.Back;
            Card.NextRequested += runner.Next;
            Card.SkipRequested += runner.SkipChapter;
            Card.CloseRequested += runner.Close;
            Card.ActionRequested += id => ActionRequested?.Invoke(id);
            Card.ChoiceRequested += id => ChoiceRequested?.Invoke(id);
        }
        shownHint = runner.CurrentHint;
        shownChoiceStates = ChoiceStates(step);
        shownModelStatus = ModelStatusToShow();
        string chapterName = runner.IsOnFinishStep ? "Done" : GuideChapters.Name(runner.CurrentChapter);
        Card.ShowStep(new GuideCardContent(chapterName, step, shownHint, runner.StepNumber, runner.StepCount, runner.CanGoBack)
            { ChoiceStates = shownChoiceStates, ModelStatus = shownModelStatus }, celebrateNextStep);
        celebrateNextStep = false;
        PlaceCard();
    }

    /// <summary>A new hint (the step stays), or the guide closed.</summary>
    private void ShowChange()
    {
        if (!runner.IsOpen)
        {
            redrawTimer.Stop();
            followTimer.Stop();
            resolver.TrackTrayIcon(false);
            resolver.CloseTrayMenu();
            overlay.ClearDrawing();
            Card!.Dismiss(); // Only an open guide closes, and opening it made the card.
            Card = null;
            spot = null;
            return;
        }
        if (runner.CurrentHint == shownHint) return;
        shownHint = runner.CurrentHint;
        Card!.SetHint(shownHint);
        PlaceCard();
    }

    /// <summary>Rings the step's target (found again, in case its window moved) and, for a new step, flies the buddy there.</summary>
    private void MarkTarget(bool flyThere)
    {
        overlay.RemoveMarks(ScreenMarkKind.TargetRing);
        GuideStep step = runner.CurrentStep!; // Called only while the guide is open: the timer stops when it closes.
        if (resolver.Resolve(step.Target) is not { } targetSpot) return;
        spot = targetSpot;
        overlay.ShowTransiently(); // Pointing and drawing need the buddy's overlay up, even with "Show Clicky" off.
        if (flyThere) overlay.PointAt(targetSpot.Center.X, targetSpot.Center.Y, targetSpot.Bubble ?? step.Bubble ?? step.Title);
        PixelRect bounds = targetSpot.Bounds;
        GuidedTarget ringSize = new(new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height), step.Title, IsHover: false, Step: 0,
            targetSpot.Monitor.Bounds, targetSpot.Monitor.DpiScaleX);
        overlay.Draw(new ScreenMark(ScreenMarkKind.TargetRing, [targetSpot.Center]) { Radius = ringSize.RingRadius });
        overlay.ScheduleTransientHide(); // The buddy fades once its flight is back; the ring keeps the overlay up until it fades.
    }

    private void PlaceCard()
    {
        if ((spot?.Monitor ?? resolver.PrimaryMonitor) is not { } monitor) return;
        double scale = monitor.DpiScaleX;
        Size cardSize = Card!.CardSize;
        // Beside an open tray menu, not over it.
        GuideCardSide preferred = runner.CurrentStep!.Target.Kind == GuideTargetKind.TrayMenuItem ? GuideCardSide.Left : GuideCardSide.Above;
        (int left, int top, GuideCardSide? side) = GuideCardPlacement.Place(monitor.WorkArea, spot?.Bounds,
            (int)Math.Ceiling(cardSize.Width * scale), (int)Math.Ceiling(cardSize.Height * scale), preferred, (int)Math.Round(CardGapDips * scale));
        Card.MoveTo(left - (int)Math.Round(Card.ShadowMargin.Left * scale), top - (int)Math.Round(Card.ShadowMargin.Top * scale), side);
    }
}
