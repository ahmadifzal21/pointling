using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Clicky.Windows.ScreenCapture;
using Windows.Graphics.Imaging;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Screenshots only the meeting app's window (Windows Graphics Capture, CreateForWindow), so the attendee reader never sees the
/// rest of the desktop. Same encoding as the screen captures: long side 1280, JPEG 0.8. Clicky's own windows are excluded
/// from capture already (WDA_EXCLUDEFROMCAPTURE).
/// </summary>
internal static class MeetingWindowCapture
{
    /// <summary>
    /// One JPEG of the window, or null when it is minimized or gone, Windows Graphics Capture is unavailable (or can't hide its
    /// yellow border, as on Windows 10), or the capture failed. Only cancellation throws.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Plugs the real Win32 check and Windows Graphics Capture into the tested overload.")]
    public static Task<byte[]?> CaptureWindowAsJpegAsync(IntPtr windowHandle, CancellationToken cancellationToken) =>
        CaptureWindowAsJpegAsync(windowHandle, IsCapturableWindow, CaptureWindowBitmapAsync, cancellationToken);

    internal static async Task<byte[]?> CaptureWindowAsJpegAsync(IntPtr windowHandle, Func<IntPtr, bool> isCapturableWindow,
        Func<IntPtr, CancellationToken, Task<SoftwareBitmap?>> captureWindowBitmapAsync, CancellationToken cancellationToken)
    {
        if (!isCapturableWindow(windowHandle)) return null;
        try
        {
            using SoftwareBitmap? windowBitmap = await captureWindowBitmapAsync(windowHandle, cancellationToken);
            if (windowBitmap is null) return null;
            (int screenshotWidth, int screenshotHeight) =
                CompanionScreenCaptureLayout.ComputeScreenshotSize(windowBitmap.PixelWidth, windowBitmap.PixelHeight);
            return await CompanionScreenCaptureUtility.EncodeDownscaledJpegAsync(windowBitmap, screenshotWidth, screenshotHeight);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.TraceWarning($"Couldn't capture the meeting window: {exception.Message}");
            return null;
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Asks Win32 about a real window; the null path is tested through the seam.")]
    private static bool IsCapturableWindow(IntPtr windowHandle) => IsWindow(windowHandle) && !MeetingWindowFinder.IsIconic(windowHandle);

    [ExcludeFromCodeCoverage(Justification = "Captures a real window with Windows Graphics Capture; encoding and failures are tested through the seam.")]
    private static async Task<SoftwareBitmap?> CaptureWindowBitmapAsync(IntPtr windowHandle, CancellationToken cancellationToken)
    {
        // The shared device the screen captures use; null where the yellow border can't be hidden, so no border flashes round the call.
        WindowsGraphicsMonitorCapture? windowsGraphicsCapture =
            await CompanionScreenCaptureUtility.GetWindowsGraphicsMonitorCaptureAsync(WindowsGraphicsMonitorCapture.CanHideCaptureBorderAsync);
        return windowsGraphicsCapture is null ? null : await windowsGraphicsCapture.CaptureWindowAsync(windowHandle, cancellationToken);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr windowHandle);
}
