using Clicky.Windows.Display;
using Clicky.Windows.Guide;

namespace Clicky.Windows.Tests;

/// <summary>The guide card's fixed corner (physical pixels), and the spring every guide motion runs on.</summary>
public sealed class GuideCardPlacementTests
{
    [Fact]
    public void TheCard_LivesInTheBottomRightCornerOfTheWorkArea()
    {
        Assert.Equal((1920 - 340 - 12, 1032 - 200 - 12), GuideCardPlacement.Corner(new PixelRect(0, 0, 1920, 1032), 340, 200, 12));
    }

    [Fact]
    public void TheSpring_StartsAtRest_EndsExactlyAtOne_AndNeverOvershoots()
    {
        Assert.Equal(0, CriticalSpringEase.Progress(0), 6);
        Assert.Equal(1, CriticalSpringEase.Progress(1), 9);
        double previous = 0;
        for (int step = 1; step <= 100; step++)
        {
            double progress = CriticalSpringEase.Progress(step / 100.0);
            Assert.True(progress >= previous && progress <= 1.000000001, $"Not monotonic or overshooting at {step}%.");
            previous = progress;
        }
        Assert.True(CriticalSpringEase.Progress(0.25) > 0.5, "A spring moves fast at first.");
        Assert.Equal(1 - 2 * Math.Exp(-1), CriticalSpringEase.SpringValue(CriticalSpringEase.ResponseSeconds / (2 * Math.PI)), 9);
    }

    [Fact]
    public void TheSpring_IsAWpfEasing_ThatKeepsItsCurveWhenCopied()
    {
        CriticalSpringEase ease = new();
        Assert.Equal(System.Windows.Media.Animation.EasingMode.EaseIn, ease.EasingMode);
        Assert.Equal(CriticalSpringEase.Progress(0.3), ease.Ease(0.3), 9);
        CriticalSpringEase copy = (CriticalSpringEase)ease.Clone();
        Assert.Equal(CriticalSpringEase.Progress(0.6), copy.Ease(0.6), 9);
    }
}
