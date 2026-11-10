using System.Diagnostics;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Companion;

/// <summary>
/// E12 T12.4: pays the first press's one-time costs at startup instead. Measured before: the first press after launch took 0.3–0.4 s
/// of UI work before Listening was drawn, and its microphone 1.4 s to record, against ≤ 11 ms and 0.35–0.9 s later on.
/// Nothing captured here leaves the PC; the screenshot is thrown away.
/// </summary>
internal static class StartupWarmUp
{
    /// <summary>Runs on the UI thread, after the window and models have started loading.</summary>
    public static async Task RunAsync(CursorOverlayManager cursorOverlayManager, DisplayMonitorCatalog displayMonitorCatalog,
        MicrophoneRecorder microphoneRecorder)
    {
        try
        {
            await WarmUpAsync(cursorOverlayManager, displayMonitorCatalog, microphoneRecorder);
        }
        catch (Exception exception)
        {
            // Started from the dispatcher, which drops the task: without this a failure would vanish. The press still works.
            Console.WriteLine($"Startup warm-up failed: {exception.Message}");
        }
    }

    private static async Task WarmUpAsync(CursorOverlayManager cursorOverlayManager, DisplayMonitorCatalog displayMonitorCatalog,
        MicrophoneRecorder microphoneRecorder)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        cursorOverlayManager.WarmUp();
        double overlaysMs = stopwatch.Elapsed.TotalMilliseconds;

        // The capture path (and the cached Direct3D device, and the borderless-capture request) as the press runs it.
        stopwatch.Restart();
        try
        {
            await CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync(displayMonitorCatalog.Monitors, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"Startup warm-up capture failed: {exception.Message}"); // The press reports capture problems itself.
        }
        double captureMs = stopwatch.Elapsed.TotalMilliseconds;

        stopwatch.Restart();
        await microphoneRecorder.WarmUpAsync();
        Console.WriteLine($"Startup warm-up: overlays {overlaysMs:F0} ms, capture {captureMs:F0} ms, microphone {stopwatch.Elapsed.TotalMilliseconds:F0} ms");
    }
}
