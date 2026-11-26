using Clicky.Windows.Configuration;
using Clicky.Windows.Display;

namespace Clicky.Windows.ScreenCapture;

/// <summary>
/// The window-free parts of CompanionScreenCaptureUtility.swift: screenshot size, cursor-screen-first order and the
/// labels the model sees. Kept identical to the Mac so prompts and [POINT] coordinates mean the same thing.
/// </summary>
internal static class CompanionScreenCaptureLayout
{
    private static readonly ScreenSettings DefaultScreenSettings = new();

    /// <summary>The screen settings in force; the app reads the live config (like ScreenTextReader.ShouldRead), tests keep the defaults.</summary>
    public static Func<ScreenSettings> GetScreenSettings { get; set; } = () => DefaultScreenSettings;

    /// <summary>Longest side of every screenshot sent to the model (screen.maxDimension; Mac: maxDimension = 1280).</summary>
    public static int ScreenshotMaximumDimensionPixels => GetScreenSettings().GetMaxDimension();

    /// <summary>JPEG quality (screen.jpegQuality; the Mac's compressionFactor 0.8).</summary>
    public static float JpegQuality => GetScreenSettings().GetJpegQuality();

    /// <summary>
    /// Mac sizing: the longest side becomes 1280 and the other side is truncated from the aspect ratio, so a
    /// 1920x1080 monitor gives 1280x720 and a 1080x1920 portrait monitor gives 720x1280.
    /// </summary>
    public static (int WidthPixels, int HeightPixels) ComputeScreenshotSize(int monitorWidthPixels, int monitorHeightPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(monitorWidthPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(monitorHeightPixels);
        double aspectRatio = (double)monitorWidthPixels / monitorHeightPixels;
        int maximumDimension = ScreenshotMaximumDimensionPixels;
        if (monitorWidthPixels >= monitorHeightPixels)
        {
            return (maximumDimension, Math.Max(1, (int)(maximumDimension / aspectRatio)));
        }

        return (Math.Max(1, (int)(maximumDimension * aspectRatio)), maximumDimension);
    }

    /// <summary>The monitor under the cursor first, the rest in catalog order (the Mac's stable sort).</summary>
    public static IReadOnlyList<DisplayMonitor> OrderCursorScreenFirst(IReadOnlyList<DisplayMonitor> monitors,
        double cursorPhysicalX, double cursorPhysicalY) =>
        monitors.OrderBy(monitor => monitor.Contains(cursorPhysicalX, cursorPhysicalY) ? 0 : 1).ToList();

    /// <summary>Label text copied verbatim from the Mac, including its em dashes.</summary>
    public static string BuildScreenLabel(int screenIndex, int screenCount, bool isCursorScreen)
    {
        if (screenCount == 1) return "user's screen (cursor is here)";
        if (isCursorScreen) return $"screen {screenIndex + 1} of {screenCount} — cursor is on this screen (primary focus)";
        return $"screen {screenIndex + 1} of {screenCount} — secondary screen";
    }
}
