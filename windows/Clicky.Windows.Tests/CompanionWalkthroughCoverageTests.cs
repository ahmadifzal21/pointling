using System.Windows;
using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>A clock that only moves when the test moves it.</summary>
file sealed class WalkthroughManualClock : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => ticks;
    public void Advance(TimeSpan duration) => ticks += duration.Ticks;
}

/// <summary>A mouse hook the test can fire, counting the leases it hands out.</summary>
file sealed class WalkthroughFiringMouse : IMouseEventSource
{
    public event Action<LowLevelMouseEvent>? MouseEventObserved;
    public int ActiveLeases { get; private set; }

    public void Fire(LowLevelMouseEvent mouseEvent) => MouseEventObserved?.Invoke(mouseEvent);

    public IDisposable Acquire()
    {
        ActiveLeases++;
        return new WalkthroughLease(() => ActiveLeases--);
    }
}

file sealed class WalkthroughLease(Action release) : IDisposable
{
    private bool isReleased;

    public void Dispose()
    {
        if (isReleased) return;
        isReleased = true;
        release();
    }
}

/// <summary>The screen as whatever picture the test says it is right now.</summary>
file sealed class WalkthroughScreen : IScreenSampler
{
    public Func<byte[]?> Picture { get; set; } = () => null;
    public byte[]? Sample(PixelRect area) => Picture();
}

/// <summary>The walkthrough with a fake clock, a fake mouse, a fake screen and a settle wait that answers at once.</summary>
file sealed class WalkthroughRig
{
    public WalkthroughManualClock Clock { get; } = new();
    public WalkthroughFiringMouse Mouse { get; } = new();
    public WalkthroughScreen Screen { get; } = new();
    public List<ScreenMark> DrawnTargets { get; } = [];
    public List<TurnTrigger> FollowUps { get; } = [];
    public int TargetRemovals { get; private set; }
    public int Clears { get; private set; }
    public int Interrupts { get; private set; }
    public int SettleWaits { get; private set; }
    public bool HasDrawing { get; set; } = true;
    public int ForegroundProcess { get; set; } = 4242;
    public Point Cursor { get; set; }
    public bool ScreenChangesWhileSettling { get; set; } = true;

    /// <summary>Runs inside the settle wait, i.e. while the walkthrough is checking the screen.</summary>
    public Action? DuringSettle { get; set; }

    public double DrawingSeconds { get; set; } = CursorOverlayManager.DrawingLifetimeSeconds;
    public Func<bool> TalkKeyHeld { get; set; } = () => false;

    public GuidedWalkthrough Walkthrough { get; }

    public WalkthroughRig()
    {
        Walkthrough = new GuidedWalkthrough(Mouse, new ScreenSettleWaiter(Screen), new GuidedWalkthroughHost
        {
            DrawTarget = DrawnTargets.Add,
            RemoveTarget = () => TargetRemovals++,
            ClearDrawing = () => Clears++,
            HasDrawing = () => HasDrawing,
            InterruptTurn = () => Interrupts++,
            StartFollowUp = trigger => { FollowUps.Add(trigger); return Task.CompletedTask; },
            IsTalkKeyHeld = () => TalkKeyHeld(),
            ForegroundProcessId = () => ForegroundProcess,
            IsClickyWindowAt = (_, _) => false,
            CursorPosition = () => Cursor,
            DrawingLifetimeSeconds = () => DrawingSeconds
        }, Clock, (_, _, _) =>
        {
            SettleWaits++;
            DuringSettle?.Invoke();
            return Task.FromResult((ScreenChangesWhileSettling, TimeSpan.FromMilliseconds(5)));
        });
    }

    public void Tick(int count)
    {
        for (int tick = 0; tick < count; tick++) Walkthrough.Tick();
    }
}

/// <summary>E11 T11.11-T11.17: the walkthrough's timing, hover, stale-drawing and race paths, run on a fake clock.</summary>
public sealed class CompanionWalkthroughCoverageTests
{
    private static readonly PixelRect Monitor = new(0, 0, 1920, 1080);
    private static readonly PixelRect OtherMonitor = new(1920, 0, 3840, 1080);

    private static GuidedTarget SaveTarget(int step = 1, bool isHover = false) => new(new Rect(100, 100, 60, 30), "save", isHover, step, Monitor, 1);

    private static LowLevelMouseEvent Click(int x, int y) => new(LowLevelMouseEventKind.LeftDown, x, y, 0);

    private static LowLevelMouseEvent Wheel(int x, int y) => new(LowLevelMouseEventKind.Wheel, x, y, 0);

    [Fact]
    public void TheAppsCursorReader_ReportsAPointOnTheVirtualScreen()
    {
        GuidedWalkthroughHost host = new()
        {
            DrawTarget = _ => { }, RemoveTarget = () => { }, ClearDrawing = () => { }, HasDrawing = () => false, InterruptTurn = () => { },
            StartFollowUp = _ => Task.CompletedTask, IsTalkKeyHeld = () => false
        };

        Point cursor = host.CursorPosition();
        Assert.Equal(CursorOverlayManager.DrawingLifetimeSeconds, host.DrawingLifetimeSeconds());

        System.Drawing.Rectangle virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
        Assert.InRange(cursor.X, virtualScreen.Left, virtualScreen.Right);
        Assert.InRange(cursor.Y, virtualScreen.Top, virtualScreen.Bottom);
    }

    [Fact]
    public void TheWalkthroughStopsWaitingWhenItsCircleHasFaded_FollowingTheDrawingTime()
    {
        WalkthroughRig rig = new() { DrawingSeconds = 10 };

        Assert.Equal(TimeSpan.FromSeconds(10), rig.Walkthrough.StepWatchLifetime);
        Assert.Equal(GuidedWalkthrough.RingDelay + TimeSpan.FromSeconds(10), rig.Walkthrough.TargetLifetime); // The ring is drawn after RingDelay.
    }

    [Fact]
    public void TheRing_AppearsOnceAfterItsDelay_AndTheTargetExpiresWhenItHasFaded() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.ArmTarget(SaveTarget());

        rig.Tick(1);
        Assert.Empty(rig.DrawnTargets); // Before the ring delay.

        rig.Clock.Advance(GuidedWalkthrough.RingDelay);
        rig.Tick(2);
        ScreenMark ring = Assert.Single(rig.DrawnTargets); // Drawn once, not again on the next tick.
        Assert.Equal(ScreenMarkKind.TargetRing, ring.Kind);
        Assert.Equal(SaveTarget().RingRadius, ring.Radius);

        rig.Clock.Advance(rig.Walkthrough.TargetLifetime);
        rig.Tick(1);

        Assert.False(rig.Walkthrough.HasTarget);
        Assert.Equal(1, rig.TargetRemovals);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void RestingOnAHoverTarget_ForTwoSeconds_StartsTheNextStep_AndMovingOffStartsTheRestOver() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new() { Cursor = new Point(130, 115), ScreenChangesWhileSettling = false };
        rig.Walkthrough.ArmTarget(SaveTarget(step: 4, isHover: true));

        rig.Tick(10); // 1.2 s on the target.
        rig.Cursor = new Point(900, 900);
        rig.Tick(1); // Off it: the rest starts over.
        rig.Cursor = new Point(130, 115);
        rig.Tick(16);
        Assert.Empty(rig.FollowUps); // 1.92 s since it came back.

        rig.Tick(1);

        TurnTrigger trigger = Assert.Single(rig.FollowUps);
        Assert.Equal(TurnTriggerKind.HoverRested, trigger.Kind);
        Assert.Equal(5, trigger.WalkthroughStep);
        Assert.Contains("They rested the mouse on \"save\"", trigger.AppFact);
        Assert.Contains("hasn't visibly changed", trigger.AppFact);
        Assert.False(rig.Walkthrough.HasTarget);
        Assert.Equal(1, rig.Interrupts);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void AStepWatch_IsNotArmedOverATarget_OrAtTheLastStep_AndExpiresOnItsOwn() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.ArmTarget(SaveTarget());
        rig.Walkthrough.ArmStepWatch(Monitor, step: 2);
        rig.Walkthrough.ContinueAfterOpen(Monitor, step: 2, "The Settings page");
        Assert.False(rig.Walkthrough.IsWatchingForAStep);
        Assert.Equal(0, rig.SettleWaits);

        rig.Walkthrough.DisarmTarget("test");
        rig.Walkthrough.ArmStepWatch(Monitor, step: GuidedWalkthrough.MaximumSteps);
        rig.Walkthrough.ContinueAfterOpen(Monitor, step: GuidedWalkthrough.MaximumSteps, "The Settings page");
        Assert.False(rig.Walkthrough.IsWatchingForAStep);
        Assert.Equal(0, rig.SettleWaits);

        rig.Walkthrough.ArmStepWatch(Monitor, step: 2);
        rig.Tick(1);
        Assert.True(rig.Walkthrough.IsWatchingForAStep);
        rig.Clock.Advance(rig.Walkthrough.StepWatchLifetime);
        rig.Tick(1);

        Assert.False(rig.Walkthrough.IsWatchingForAStep);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void ADrawing_IsClearedWhenAClickChangesTheScreenUnderIt_ButNotWhenItDoesnt() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new() { ScreenChangesWhileSettling = false };
        rig.Walkthrough.WatchDrawing(Monitor);
        Assert.Equal(1, rig.Mouse.ActiveLeases);

        rig.Walkthrough.HandleMouseEvent(Wheel(500, 500)); // Scrolling isn't checked for a drawing.
        Assert.Equal(0, rig.SettleWaits);

        rig.Walkthrough.HandleMouseEvent(Click(500, 500));
        Assert.Equal(1, rig.SettleWaits);
        Assert.Equal(0, rig.Clears);
        Assert.Equal(1, rig.Mouse.ActiveLeases); // Still watching.

        rig.ScreenChangesWhileSettling = true;
        rig.Walkthrough.HandleMouseEvent(Click(500, 500));

        Assert.Equal(1, rig.Clears);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void ADrawing_StoppedWhileTheScreenSettles_IsLeftAlone() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.WatchDrawing(Monitor);
        rig.DuringSettle = rig.Walkthrough.StopAll;

        rig.Walkthrough.HandleMouseEvent(Click(500, 500));

        Assert.Equal(0, rig.Clears);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void ATickWhileTheScreenIsBeingChecked_LeavesTheDrawingWatchAlone() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new() { HasDrawing = false };
        rig.Walkthrough.WatchDrawing(Monitor);
        rig.DuringSettle = () => rig.Walkthrough.Tick(); // Would drop the watch (no drawing left) if it weren't checking.

        rig.Walkthrough.HandleMouseEvent(Click(500, 500));

        Assert.Equal(1, rig.Clears); // The watch survived the tick, so the changed screen cleared the drawing.
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void ADrawingThatIsGone_StopsBeingWatched() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.WatchDrawing(Monitor);
        rig.HasDrawing = false;

        rig.Tick(1);

        Assert.Equal(0, rig.Clears);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void ADrawing_IsClearedOnlyWhenAnotherRealAppComesToTheFront() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.WatchDrawing(Monitor);

        rig.ForegroundProcess = 0; // No front window on the 4th tick.
        rig.Tick(4);
        rig.ForegroundProcess = 4242; // Still the app it was drawn over on the 8th.
        rig.Tick(4);
        rig.ForegroundProcess = Environment.ProcessId; // Clicky's own window on the 12th.
        rig.Tick(4);
        rig.ForegroundProcess = 777;
        rig.Tick(3); // Another app, but between checks.
        Assert.Equal(0, rig.Clears);

        rig.Tick(1);

        Assert.Equal(1, rig.Clears);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void StopAll_TakesDownTheTargetAndEveryWatch() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.ArmTarget(SaveTarget());
        rig.Clock.Advance(GuidedWalkthrough.RingDelay);
        rig.Tick(1);
        rig.Walkthrough.WatchDrawing(Monitor);

        rig.Walkthrough.StopAll();

        Assert.False(rig.Walkthrough.HasTarget);
        Assert.Null(rig.Walkthrough.Target);
        Assert.Equal(1, rig.TargetRemovals);
        Assert.Equal(0, rig.Mouse.ActiveLeases);
    });

    [Fact]
    public void HookEvents_OnlyClicksAndScrollsReachTheUiThread_AndNoneAfterDispose() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        rig.Walkthrough.ArmTarget(SaveTarget());

        rig.Mouse.Fire(new LowLevelMouseEvent(LowLevelMouseEventKind.Move, 800, 600, 0));
        rig.Mouse.Fire(Wheel(800, 600)); // Reaches the UI thread, but a scroll isn't a click elsewhere.
        StaTestThread.DrainDispatcher();
        Assert.True(rig.Walkthrough.HasTarget);

        rig.Mouse.Fire(Click(800, 600));
        StaTestThread.DrainDispatcher();
        Assert.False(rig.Walkthrough.HasTarget);
        Assert.Single(rig.Walkthrough.TakeNotes());

        rig.Walkthrough.ArmTarget(SaveTarget());
        rig.Walkthrough.Dispose();
        rig.Walkthrough.Dispose(); // A second dispose has no lease left to release.
        Assert.Equal(0, rig.Mouse.ActiveLeases);

        rig.Mouse.Fire(Click(800, 600));
        StaTestThread.DrainDispatcher();
        Assert.True(rig.Walkthrough.HasTarget); // Unsubscribed: the click never arrived.
    });

    [Fact]
    public void AStepCheck_GivesUp_WhenItsWatchWasStoppedOrReplacedMeanwhile() => StaTestThread.Run(() =>
    {
        // Each replacement differs from the watch being checked in one part: gone, monitor, baseline, step, armed time.
        byte[] sharedPicture = [1, 2, 3];
        List<(string Name, Action<WalkthroughRig> Replace)> replacements =
        [
            ("stopped", rig => rig.Walkthrough.StopAll()),
            ("other monitor", rig => rig.Walkthrough.ArmStepWatch(OtherMonitor, step: 3)),
            ("new baseline", rig => { rig.Screen.Picture = () => [1, 2, 3]; rig.Walkthrough.ArmStepWatch(Monitor, step: 3); }),
            ("other step", rig => rig.Walkthrough.ArmStepWatch(Monitor, step: 4)),
            ("re-armed later", rig => { rig.Clock.Advance(TimeSpan.FromSeconds(1)); rig.Walkthrough.ArmStepWatch(Monitor, step: 3); })
        ];

        foreach ((string name, Action<WalkthroughRig> replace) in replacements)
        {
            WalkthroughRig rig = new();
            rig.Screen.Picture = () => sharedPicture;
            rig.Walkthrough.ArmStepWatch(Monitor, step: 3);
            // The screen then changes, so only the replaced watch keeps the click from counting as a step.
            rig.DuringSettle = () => { replace(rig); rig.Screen.Picture = () => [200, 200, 200]; };

            rig.Walkthrough.HandleMouseEvent(Click(500, 500));

            Assert.True(rig.FollowUps.Count == 0, name);
            Assert.True(rig.Interrupts == 0, name);
        }
    });

    [Fact]
    public void AClick_WhileTheTalkKeyIsHeldAndTheMicrophoneIsStillOpening_IsNotAStep() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        CompanionInteractionStateMachine interactionStateMachine = new(cursorOverlayManager.SetVoiceState);
        using ManualResetEventSlim openGate = new();
        using MicrophoneRecorder microphoneRecorder = new(() => new FakeWaveIn { StartGate = openGate }, () => 1);
        PushToTalkDictation pushToTalkDictation = new(cursorOverlayManager, new FakeSpeechToTextTranscriber(_ => Task.FromResult("")),
            _ => { }, Dispatcher.CurrentDispatcher, microphoneRecorder, interactionStateMachine);
        // The same check OnStartup wires up.
        WalkthroughRig rig = new() { TalkKeyHeld = () => interactionStateMachine.CurrentState == CompanionVoiceState.Listening };
        byte[] sharedPicture = [1, 2, 3];
        rig.Screen.Picture = () => sharedPicture;
        rig.Walkthrough.ArmStepWatch(Monitor, step: 3);
        rig.DuringSettle = () => rig.Screen.Picture = () => [200, 200, 200];

        Task press = pushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
        rig.Walkthrough.HandleMouseEvent(Click(500, 500));
        StaTestThread.DrainDispatcher();

        Assert.Equal(0, rig.SettleWaits); // Not checked as a step: the user is talking.
        Assert.Empty(rig.FollowUps);
        openGate.Set();
        StaTestThread.WaitFor(press);
        StaTestThread.WaitFor(pushToTalkDictation.DiscardRecording());
    });

    [Fact]
    public void AStepCheck_MovesOn_WhenTheScreenCantBeReadAfterwards() => StaTestThread.Run(() =>
    {
        WalkthroughRig rig = new();
        byte[] sharedPicture = [1, 2, 3];
        rig.Screen.Picture = () => sharedPicture;
        rig.Walkthrough.ArmStepWatch(Monitor, step: 3);
        rig.DuringSettle = () => rig.Screen.Picture = () => null;

        rig.Walkthrough.HandleMouseEvent(Click(500, 500));

        TurnTrigger trigger = Assert.Single(rig.FollowUps);
        Assert.Equal(TurnTriggerKind.DidStep, trigger.Kind);
        Assert.Contains("They clicked on the screen", trigger.AppFact);
    });
}
