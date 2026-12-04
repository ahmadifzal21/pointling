using Clicky.Windows.Display;

namespace Clicky.Windows.Guide;

/// <summary>Which side of its target the guide card sits on.</summary>
internal enum GuideCardSide
{
    Above,
    Below,
    Left,
    Right
}

/// <summary>
/// Pure placement for the guide card, in physical pixels, tested like <see cref="Tray.CompanionPanelPlacement"/>. TeachingTip's
/// model: the preferred side, then the opposite one, then the other two; centred on the target along that side and kept in
/// the work area. A card never covers its target (WCAG 2.4.11): when no side has room it goes to the work-area corner
/// farthest from the target. With no target it sits in the bottom-right corner.
/// </summary>
internal static class GuideCardPlacement
{
    public static (int Left, int Top, GuideCardSide? Side) Place(PixelRect workArea, PixelRect? target, int cardWidth, int cardHeight,
        GuideCardSide preferredSide, int gap)
    {
        if (target is not { } targetBounds)
            return (workArea.Right - cardWidth - gap, workArea.Bottom - cardHeight - gap, null);

        int centeredLeft = Clamp((targetBounds.Left + targetBounds.Right - cardWidth) / 2, workArea.Left + gap, workArea.Right - cardWidth - gap);
        int centeredTop = Clamp((targetBounds.Top + targetBounds.Bottom - cardHeight) / 2, workArea.Top + gap, workArea.Bottom - cardHeight - gap);
        foreach (GuideCardSide side in SidesToTry(preferredSide))
        {
            (int left, int top) = side switch
            {
                GuideCardSide.Above => (centeredLeft, targetBounds.Top - gap - cardHeight),
                GuideCardSide.Below => (centeredLeft, targetBounds.Bottom + gap),
                GuideCardSide.Left => (targetBounds.Left - gap - cardWidth, centeredTop),
                _ => (targetBounds.Right + gap, centeredTop)
            };
            if (left >= workArea.Left && top >= workArea.Top && left + cardWidth <= workArea.Right && top + cardHeight <= workArea.Bottom)
                return (left, top, side);
        }

        // No side has room: the corner farthest from the target's centre.
        bool targetIsOnTheLeft = targetBounds.Left + targetBounds.Right < workArea.Left + workArea.Right;
        bool targetIsAtTheTop = targetBounds.Top + targetBounds.Bottom < workArea.Top + workArea.Bottom;
        return (targetIsOnTheLeft ? workArea.Right - cardWidth - gap : workArea.Left + gap,
            targetIsAtTheTop ? workArea.Bottom - cardHeight - gap : workArea.Top + gap, null);
    }

    private static IEnumerable<GuideCardSide> SidesToTry(GuideCardSide preferredSide) => preferredSide switch
    {
        GuideCardSide.Above => [GuideCardSide.Above, GuideCardSide.Below, GuideCardSide.Left, GuideCardSide.Right],
        GuideCardSide.Below => [GuideCardSide.Below, GuideCardSide.Above, GuideCardSide.Left, GuideCardSide.Right],
        GuideCardSide.Left => [GuideCardSide.Left, GuideCardSide.Right, GuideCardSide.Above, GuideCardSide.Below],
        _ => [GuideCardSide.Right, GuideCardSide.Left, GuideCardSide.Above, GuideCardSide.Below]
    };

    /// <summary>A card larger than the work area is pinned to its start rather than throwing.</summary>
    private static int Clamp(int value, int smallest, int largest) => largest < smallest ? smallest : Math.Clamp(value, smallest, largest);
}
