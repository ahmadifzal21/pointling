using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

public class HoverDwellTests
{
    private static readonly TimeSpan Reveal = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(0.5);

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Opens_OnlyAfterThePointerRestsInTheZoneForTheRevealTime()
    {
        HoverDwell dwell = new(Reveal, HideDelay);

        Assert.Equal(HoverDwellState.Arming, dwell.Tick(Seconds(0), isInZone: true, isOnPanel: false, isBlocked: false).State);
        HoverDwellStep halfway = dwell.Tick(Seconds(0.75), true, false, false);
        Assert.Equal(HoverDwellState.Arming, halfway.State);
        Assert.Equal(0.5, halfway.Progress, precision: 3);
        Assert.Equal(HoverDwellState.Arming, dwell.Tick(Seconds(1.4), true, false, false).State);
        Assert.Equal(new HoverDwellStep(HoverDwellState.Open, 1), dwell.Tick(Seconds(1.5), true, false, false));
    }

    [Fact]
    public void LeavingTheZone_ResetsTheCountdown()
    {
        HoverDwell dwell = new(Reveal, HideDelay);
        dwell.Tick(Seconds(0), true, false, false);
        dwell.Tick(Seconds(1.0), true, false, false);

        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(1.1), false, false, false).State);
        dwell.Tick(Seconds(1.2), true, false, false);

        Assert.Equal(HoverDwellState.Arming, dwell.Tick(Seconds(2.6), true, false, false).State);
        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(2.7), true, false, false).State);
    }

    [Fact]
    public void AHeldButtonOrFullscreenApp_KeepsItFromOpening()
    {
        HoverDwell dwell = new(Reveal, HideDelay);

        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(0), true, false, isBlocked: true).State);
        dwell.Tick(Seconds(0.1), true, false, false);
        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(1.0), true, false, isBlocked: true).State);
    }

    [Fact]
    public void StaysOpenOnThePanel_AndClosesHalfASecondAfterThePointerLeavesBoth()
    {
        HoverDwell dwell = new(Reveal, HideDelay);
        dwell.Tick(Seconds(0), true, false, false);
        dwell.Tick(Seconds(1.5), true, false, false);

        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(5), isInZone: false, isOnPanel: true, isBlocked: false).State);
        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(5.4), false, false, false).State);
        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(5.5), false, false, false).State);
    }

    [Fact]
    public void AZeroRevealTime_ShowsAFullBarAndOpensOnTheNextLook()
    {
        HoverDwell dwell = new(TimeSpan.Zero, HideDelay);
        Assert.Equal(new HoverDwellStep(HoverDwellState.Arming, 1), dwell.Tick(Seconds(0), true, false, false));
        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(0.1), true, false, false).State);

        dwell.RevealTime = Seconds(1);
        Assert.Equal(Seconds(1), dwell.RevealTime);
    }

    [Fact]
    public void Open_ClosesAfterTheHideDelayInForceNow()
    {
        HoverDwell dwell = new(TimeSpan.Zero, HideDelay) { HideDelay = Seconds(2) }; // history.hideSeconds
        dwell.Tick(Seconds(0), true, false, false);
        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(0), true, false, false).State);
        dwell.Tick(Seconds(0), true, false, false);

        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(1.9), false, false, false).State);
        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(2), false, false, false).State);
    }

    [Fact]
    public void Hidden_StaysHiddenWhileThePointerIsElsewhere()
    {
        HoverDwell dwell = new(Reveal, HideDelay);
        Assert.Equal(new HoverDwellStep(HoverDwellState.Hidden, 0), dwell.Tick(Seconds(0), false, false, false));
        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(1), false, isOnPanel: true, false).State); // The panel isn't shown yet.
    }

    [Fact]
    public void OpenedByKeyboard_IgnoresThePointerUntilClosed()
    {
        HoverDwell dwell = new(Reveal, HideDelay);
        dwell.OpenByKeyboard();

        Assert.Equal(HoverDwellState.Open, dwell.Tick(Seconds(10), false, false, false).State);
        Assert.True(dwell.IsOpenedByKeyboard);

        dwell.Close();
        Assert.False(dwell.IsOpenedByKeyboard);
        Assert.Equal(HoverDwellState.Hidden, dwell.Tick(Seconds(11), false, false, false).State);
    }
}
