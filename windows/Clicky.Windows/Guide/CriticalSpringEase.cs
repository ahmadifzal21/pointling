using System.Windows;
using System.Windows.Media.Animation;

namespace Clicky.Windows.Guide;

/// <summary>
/// A critically damped spring (damping 1, response 0.35 s) as a WPF easing: fast start, no overshoot, a soft settle, the way
/// Apple's interface springs move. x(t) = 1 − (1 + ωt)·e^(−ωt), ω = 2π / response, run over <see cref="Duration"/> and scaled
/// to end exactly at 1. Every guide motion uses it with that duration.
/// </summary>
internal sealed class CriticalSpringEase : EasingFunctionBase
{
    public const double ResponseSeconds = 0.35;

    /// <summary>By 0.4 s the spring is within 1 % of rest; the scaling hides the rest.</summary>
    public static readonly Duration Duration = new(TimeSpan.FromSeconds(0.4));

    private static readonly double EndValue = SpringValue(Duration.TimeSpan.TotalSeconds);

    // EaseIn hands EaseInCore the plain normalized time; the default EaseOut would mirror the curve.
    public CriticalSpringEase() => EasingMode = EasingMode.EaseIn;

    /// <summary>The spring's position after <paramref name="seconds"/>, from 0 towards 1.</summary>
    public static double SpringValue(double seconds)
    {
        double angularFrequencyTimesTime = 2 * Math.PI / ResponseSeconds * seconds;
        return 1 - (1 + angularFrequencyTimesTime) * Math.Exp(-angularFrequencyTimesTime);
    }

    /// <summary>Progress from 0 to 1 at <paramref name="normalizedTime"/> (0 to 1) of <see cref="Duration"/>.</summary>
    public static double Progress(double normalizedTime) => SpringValue(normalizedTime * Duration.TimeSpan.TotalSeconds) / EndValue;

    protected override double EaseInCore(double normalizedTime) => Progress(normalizedTime);

    protected override Freezable CreateInstanceCore() => new CriticalSpringEase();
}
