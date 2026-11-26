namespace Clicky.Windows.Overlay;

internal enum HoverDwellState
{
    /// <summary>Nothing shown; the peek lets clicks through.</summary>
    Hidden,

    /// <summary>The pointer rests in the hot zone; <see cref="HoverDwellStep.Progress"/> fills the pill.</summary>
    Arming,

    Open
}

internal readonly record struct HoverDwellStep(HoverDwellState State, double Progress);

/// <summary>
/// When the history peek opens and closes. The pointer must rest in the hot zone for <paramref name="revealTime"/>, without a
/// mouse button held (window drags reach Snap Layouts there) and without a fullscreen app in front. Once open, it stays open
/// while the pointer is in the zone or on the panel, and closes <paramref name="hideDelay"/> after it has left both. Opened
/// from the keyboard, it ignores the pointer until <see cref="Close"/>. Pure, so the timings are testable.
/// </summary>
internal sealed class HoverDwell(TimeSpan revealTime, TimeSpan hideDelay)
{
    private TimeSpan armedAt;
    private TimeSpan lastInsideAt;

    public HoverDwellState State { get; private set; }

    public bool IsOpenedByKeyboard { get; private set; }

    public TimeSpan RevealTime { get; set; } = revealTime;

    public TimeSpan HideDelay { get; set; } = hideDelay;

    public HoverDwellStep Tick(TimeSpan now, bool isInZone, bool isOnPanel, bool isBlocked)
    {
        switch (State)
        {
            case HoverDwellState.Hidden when isInZone && !isBlocked:
                State = HoverDwellState.Arming;
                armedAt = now;
                break;
            case HoverDwellState.Arming when !isInZone || isBlocked:
                State = HoverDwellState.Hidden;
                break;
            case HoverDwellState.Arming when now - armedAt >= RevealTime:
                State = HoverDwellState.Open;
                lastInsideAt = now;
                break;
            case HoverDwellState.Open when IsOpenedByKeyboard:
                break;
            case HoverDwellState.Open when isInZone || isOnPanel:
                lastInsideAt = now;
                break;
            case HoverDwellState.Open when now - lastInsideAt >= HideDelay:
                State = HoverDwellState.Hidden;
                break;
        }
        double progress = State switch
        {
            HoverDwellState.Arming => RevealTime <= TimeSpan.Zero ? 1 : Math.Clamp((now - armedAt) / RevealTime, 0, 1),
            HoverDwellState.Open => 1,
            _ => 0
        };
        return new HoverDwellStep(State, progress);
    }

    /// <summary>The tray's "Show conversation": open now, until <see cref="Close"/>.</summary>
    public void OpenByKeyboard()
    {
        State = HoverDwellState.Open;
        IsOpenedByKeyboard = true;
    }

    public void Close()
    {
        State = HoverDwellState.Hidden;
        IsOpenedByKeyboard = false;
    }
}
