using Clicky.Windows.Display;
using Clicky.Windows.Guide;

namespace Clicky.Windows.Tests;

/// <summary>Where the guide card goes around its target (physical pixels), and the spring every guide motion runs on.</summary>
public sealed class GuideCardPlacementTests
{
    private static readonly PixelRect WorkArea = new(0, 0, 1920, 1032);
    private const int CardWidth = 340;
    private const int CardHeight = 200;
    private const int Gap = 12;

    private static (int Left, int Top, GuideCardSide? Side) Place(PixelRect target, GuideCardSide preferredSide = GuideCardSide.Above) =>
        GuideCardPlacement.Place(WorkArea, target, CardWidth, CardHeight, preferredSide, Gap);

    private static bool Overlaps((int Left, int Top, GuideCardSide? Side) card, PixelRect target) =>
        card.Left < target.Right && target.Left < card.Left + CardWidth && card.Top < target.Bottom && target.Top < card.Top + CardHeight;

    [Fact]
    public void NoTarget_GoesToTheBottomRightCorner()
    {
        Assert.Equal((1920 - CardWidth - Gap, 1032 - CardHeight - Gap, (GuideCardSide?)null),
            GuideCardPlacement.Place(WorkArea, null, CardWidth, CardHeight, GuideCardSide.Above, Gap));
    }

    [Fact]
    public void ATrayIconBelowTheWorkArea_GetsTheCardAboveIt_CentredAndKeptInside()
    {
        PixelRect trayIcon = new(1800, 1040, 1832, 1072);
        (int left, int top, GuideCardSide? side) = Place(trayIcon);
        Assert.Equal((1920 - CardWidth - Gap, 1040 - Gap - CardHeight, GuideCardSide.Above), (left, top, side));

        PixelRect middle = new(900, 500, 1000, 540);
        Assert.Equal((780, 500 - Gap - CardHeight, GuideCardSide.Above), Place(middle));
    }

    [Theory]
    [InlineData((int)GuideCardSide.Above, 900, 100, 1000, 140, (int)GuideCardSide.Below)] // No room above: the opposite side.
    [InlineData((int)GuideCardSide.Below, 900, 900, 1000, 940, (int)GuideCardSide.Above)]
    [InlineData((int)GuideCardSide.Left, 100, 500, 140, 540, (int)GuideCardSide.Right)]
    [InlineData((int)GuideCardSide.Right, 1800, 500, 1840, 540, (int)GuideCardSide.Left)]
    [InlineData((int)GuideCardSide.Below, 900, 500, 1000, 540, (int)GuideCardSide.Below)]
    [InlineData((int)GuideCardSide.Left, 900, 500, 1000, 540, (int)GuideCardSide.Left)]
    [InlineData((int)GuideCardSide.Right, 900, 500, 1000, 540, (int)GuideCardSide.Right)]
    public void EachSide_IsTriedFirstWhenPreferred_ThenItsOpposite(int preferredSide, int left, int top, int right, int bottom, int expectedSide)
    {
        PixelRect target = new(left, top, right, bottom);
        (int Left, int Top, GuideCardSide? Side) card = Place(target, (GuideCardSide)preferredSide);
        Assert.Equal((GuideCardSide)expectedSide, card.Side);
        Assert.False(Overlaps(card, target));
        Assert.InRange(card.Left, WorkArea.Left, WorkArea.Right - CardWidth);
        Assert.InRange(card.Top, WorkArea.Top, WorkArea.Bottom - CardHeight);
    }

    [Fact]
    public void ATallTarget_PushesTheCardToTheSides_ThenAWideOneToACorner()
    {
        Assert.Equal(GuideCardSide.Left, Place(new PixelRect(1500, 0, 1600, 1032)).Side);
        Assert.Equal(GuideCardSide.Right, Place(new PixelRect(200, 0, 300, 1032), GuideCardSide.Below).Side);

        // Nothing fits around a target that fills the screen: the corner farthest from its centre.
        Assert.Equal((Gap, Gap, (GuideCardSide?)null), Place(new PixelRect(100, 100, 1910, 1020)));
        Assert.Equal((1920 - CardWidth - Gap, 1032 - CardHeight - Gap, (GuideCardSide?)null), Place(new PixelRect(10, 10, 1800, 930)));
    }

    [Fact]
    public void ACardBiggerThanTheWorkArea_FitsNowhere_AndStillGetsACorner()
    {
        (int left, int top, GuideCardSide? side) = GuideCardPlacement.Place(new PixelRect(0, 0, 300, 150), new PixelRect(100, 100, 120, 120),
            CardWidth, CardHeight, GuideCardSide.Above, Gap);
        Assert.Equal((300 - CardWidth - Gap, Gap, (GuideCardSide?)null), (left, top, side));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(150)]
    [InlineData(200)]
    public void AtEveryScale_TheCardStaysOffItsTarget(int scalePercent)
    {
        double scale = scalePercent / 100.0;
        PixelRect workArea = new(1920, 0, 1920 + (int)(1920 * scale), (int)(1032 * scale));
        PixelRect target = new(workArea.Right - (int)(120 * scale), workArea.Bottom + 4, workArea.Right - (int)(88 * scale), workArea.Bottom + (int)(36 * scale));
        (int left, int top, GuideCardSide? side) = GuideCardPlacement.Place(workArea, target, (int)(CardWidth * scale), (int)(CardHeight * scale),
            GuideCardSide.Above, (int)(Gap * scale));
        Assert.Equal(GuideCardSide.Above, side);
        Assert.True(top + (int)(CardHeight * scale) <= target.Top);
        Assert.True(left + (int)(CardWidth * scale) <= workArea.Right);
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
