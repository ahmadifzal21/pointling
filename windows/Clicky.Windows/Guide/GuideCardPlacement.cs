using Clicky.Windows.Display;

namespace Clicky.Windows.Guide;

/// <summary>
/// The guide card's one home, in physical pixels: the work area's bottom-right corner, where the first card appears by the
/// tray. It never moves to its target; the buddy points instead, and the tray menu and flyout open in front of it.
/// </summary>
internal static class GuideCardPlacement
{
    public static (int Left, int Top) Corner(PixelRect workArea, int cardWidth, int cardHeight, int gap) =>
        (workArea.Right - cardWidth - gap, workArea.Bottom - cardHeight - gap);
}
