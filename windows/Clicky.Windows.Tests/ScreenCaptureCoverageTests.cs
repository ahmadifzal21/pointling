using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Authorization.AppCapabilityAccess;
using Windows.Storage.Streams;

namespace Clicky.Windows.Tests;

/// <summary>
/// Settle waiting on a stepped clock, the capture fallbacks (no WGC, WGC failing, a monitor nothing can read), the screen
/// text reader's budget and OCR failures, and the debug screenshot folder, without opening anything on the desktop.
/// </summary>
public sealed class ScreenCaptureCoverageTests
{
    /// <summary>A clock that only moves when a timer is started: each Task.Delay jumps it forward by its own length.</summary>
    internal sealed class SteppingTimeProvider : TimeProvider
    {
        private long elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref elapsedTicks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Add(ref elapsedTicks, dueTime.Ticks);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Hands out the pictures in order, then keeps repeating the last one (null: the screen can't be read).</summary>
    private sealed class ScriptedSampler(params byte[]?[] pictures) : IScreenSampler
    {
        private int sampleCount;

        public byte[]? Sample(PixelRect area) => pictures[Math.Min(sampleCount++, pictures.Length - 1)];
    }

    private static byte[] Picture(byte greyLevel) => Enumerable.Repeat(greyLevel, 64).ToArray();

    private static readonly PixelRect SampleArea = new(0, 0, 400, 300);

    private static Task<(bool Changed, TimeSpan Waited)> Settle(IScreenSampler sampler, byte[]? baseline, TimeSpan fallback) =>
        new ScreenSettleWaiter(sampler, new SteppingTimeProvider()).WaitAsync(SampleArea, baseline, fallback, CancellationToken.None);

    [Fact]
    public async Task Settle_AChangeThatHoldsStill_IsWaitedOutToTheMinimumAfterAChange()
    {
        // Samples at 250, 400, 550, 700, 850 and 1000 ms: stable from 400, but a change is given until 900 ms to finish.
        var (changed, waited) = await Settle(new ScriptedSampler(Picture(200)), Picture(10), TimeSpan.FromSeconds(2));

        Assert.True(changed);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), waited);
    }

    [Fact]
    public async Task Settle_NothingChanging_GivesUpAfterASecondAndAHalf()
    {
        // No baseline passed: the first sample is it. The first sample at or past 1.5 s is the one at 1600 ms.
        var (changed, waited) = await Settle(new ScriptedSampler(Picture(10)), null, TimeSpan.FromSeconds(2));

        Assert.False(changed);
        Assert.Equal(TimeSpan.FromMilliseconds(1600), waited);
    }

    [Fact]
    public async Task Settle_AScreenThatNeverHoldsStill_StopsAtTheFourSecondCap()
    {
        byte[]?[] flickering = Enumerable.Range(0, 40).Select(index => (byte[]?)Picture(index % 2 == 0 ? (byte)0 : (byte)255)).ToArray();

        var (changed, waited) = await Settle(new ScriptedSampler(flickering), Picture(128), TimeSpan.FromSeconds(2));

        Assert.True(changed);
        Assert.Equal(TimeSpan.FromSeconds(4), waited);
    }

    [Fact]
    public async Task Settle_AnUnreadableScreen_WaitsTheFallback()
    {
        var (changed, waited) = await Settle(new ScriptedSampler([null]), null, TimeSpan.FromSeconds(2));

        Assert.False(changed);
        Assert.Equal(TimeSpan.FromSeconds(2), waited);
    }

    [Fact]
    public async Task Settle_AScreenThatStopsBeingReadable_WaitsOutWhatIsLeftOfTheFallback()
    {
        var (changed, waited) = await Settle(new ScriptedSampler(Picture(200), null), Picture(10), TimeSpan.FromSeconds(1));
        Assert.True(changed); // The first sample had already changed.
        Assert.Equal(TimeSpan.FromSeconds(1), waited);

        // A fallback shorter than the head start is already used up: no more waiting.
        (changed, waited) = await Settle(new ScriptedSampler([null]), Picture(10), TimeSpan.FromMilliseconds(100));
        Assert.False(changed);
        Assert.Equal(TimeSpan.FromMilliseconds(250), waited);
    }

    [Fact]
    public void ChangedFraction_CountsPixelsThatMovedMoreThanTwelveLevels_AndTreatsIncomparablePicturesAsAllChanged()
    {
        Assert.Equal(0.25, ScreenSettleWaiter.ChangedFraction([10, 10, 10, 10], [23, 22, 10, 0]));
        Assert.Equal(1, ScreenSettleWaiter.ChangedFraction([1, 2], [1, 2, 3]));
        Assert.Equal(1, ScreenSettleWaiter.ChangedFraction([], []));
    }

    [Fact]
    public void SettleWaiter_SamplesWithGdiUnlessGivenASampler()
    {
        Assert.IsType<GdiScreenSampler>(new ScreenSettleWaiter().Sampler);
        ScriptedSampler sampler = new(Picture(1));
        Assert.Same(sampler, new ScreenSettleWaiter(sampler).Sampler);
    }

    [Fact]
    public void GdiSampler_ScalesTheAreaTo192PixelsWide_AndRefusesAnEmptyArea()
    {
        GdiScreenSampler sampler = new();

        byte[]? sample = sampler.Sample(new PixelRect(0, 0, 384, 96)); // Read-only: a tiny copy of the top-left of the screen.

        Assert.NotNull(sample);
        Assert.Equal(ScreenSettleWaiter.SampleWidth * 48, sample.Length);
        Assert.Null(sampler.Sample(new PixelRect(10, 10, 10, 50)));
        Assert.Null(sampler.Sample(new PixelRect(10, 50, 60, 10)));
    }

    [Fact]
    public void DuringTheFirstTour_TheSettleSampleAndTheScreenCapture_HidePointlingFirst() => StaTestThread.Run(() =>
    {
        List<uint> affinities = [];
        System.Windows.Window card = OverlayCaptureExclusionTests.OffScreenWindow();
        try
        {
            CaptureExclusion.Register(card, "card", (_, affinity) => { affinities.Add(affinity); return true; });
            CaptureExclusion.SetFirstTourShowing(true);
            affinities.Clear();

            Assert.NotNull(new GdiScreenSampler().Sample(new PixelRect(0, 0, 384, 96)));
            Task<IReadOnlyList<CompanionScreenCapture>> noMonitors =
                CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync([], CancellationToken.None);
            Assert.Throws<InvalidOperationException>(() => StaTestThread.WaitFor(noMonitors));

            Assert.Equal([0x11u, 0u, 0x11u, 0u], affinities);
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            card.Close();
        }
    });

    [Fact]
    public void GdiSampler_ToGrey_WeighsGreenMostAndBlueLeast()
    {
        byte[] bgraPixels = [255, 0, 0, 0, /**/ 0, 255, 0, 0, /**/ 0, 0, 255, 0, /**/ 255, 255, 255, 0];

        Assert.Equal(new byte[] { 28, 149, 76, 255 }, GdiScreenSampler.ToGrey(bgraPixels, 4));
    }

    // ---- CompanionScreenCaptureUtility -----------------------------------------------------------------------------------

    private static DisplayMonitor SmallMonitorAtTheTopLeft() =>
        new("TEST-TOP-LEFT", new PixelRect(0, 0, 64, 48), new PixelRect(0, 0, 64, 48), 96, 96, isPrimary: true);

    /// <summary>Far outside every real monitor (no HMONITOR), and too big for a GDI bitmap: nothing can capture it.</summary>
    private static DisplayMonitor UnreachableMonitor() =>
        new("TEST-NOWHERE", new PixelRect(1_000_000_000, 0, 2_000_000_000, 1_000_000_000),
            new PixelRect(1_000_000_000, 0, 2_000_000_000, 1_000_000_000), 96, 96, isPrimary: false);

    [Fact]
    public async Task CaptureAll_WithNoMonitors_SaysThereIsNoDisplay()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync([], CancellationToken.None));
        Assert.Equal("No display available for capture.", exception.Message);
    }

    [Fact]
    public async Task CaptureAll_WhenNoMonitorCanBeCaptured_Fails()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync([UnreachableMonitor()], CancellationToken.None));
        Assert.Equal("Failed to capture any screen.", exception.Message);
    }

    [Fact]
    public async Task WindowsGraphicsCapture_IsNotUsed_WhereTheBorderCantBeHidden()
    {
        Assert.Null(await CompanionScreenCaptureUtility.GetWindowsGraphicsMonitorCaptureAsync(() => Task.FromResult(false)));
    }

    [Fact]
    public void WindowsGraphicsCapture_IsSkipped_WhenUnsupportedOrItsSetupFails()
    {
        Func<WindowsGraphicsMonitorCapture> mustNotBeCreated = () => throw new InvalidOperationException("created anyway");

        Assert.Null(CompanionScreenCaptureUtility.CreateWindowsGraphicsMonitorCapture(() => false, mustNotBeCreated));
        Assert.Null(CompanionScreenCaptureUtility.CreateWindowsGraphicsMonitorCapture(() => true, () => throw new COMException("no GPU")));
        Assert.Null(CompanionScreenCaptureUtility.CreateWindowsGraphicsMonitorCapture(() => throw new COMException("no WinRT"), mustNotBeCreated));
        using WindowsGraphicsMonitorCapture created = new();
        Assert.Same(created, CompanionScreenCaptureUtility.CreateWindowsGraphicsMonitorCapture(() => true, () => created));
    }

    [Fact]
    public async Task OneScreen_WithoutWindowsGraphicsCapture_IsCapturedWithGdi()
    {
        CompanionScreenCapture? capture = await CompanionScreenCaptureUtility.TryCaptureOneScreenAsync(
            null, SmallMonitorAtTheTopLeft(), screenIndex: 1, screenCount: 2, isCursorScreen: false, CancellationToken.None);

        Assert.NotNull(capture);
        Assert.Equal(ScreenCaptureMethod.GdiBitBlt, capture.CaptureMethod);
        Assert.Equal("screen 2 of 2 — secondary screen", capture.Label);
        Assert.Equal(CompanionScreenCaptureLayout.ComputeScreenshotSize(64, 48), (capture.ScreenshotWidthPixels, capture.ScreenshotHeightPixels));
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, capture.JpegImageBytes.Take(2)); // A JPEG.
    }

    [Fact]
    public async Task OneScreen_WithWindowsGraphicsCapture_IsCapturedWithIt()
    {
        using WindowsGraphicsMonitorCapture windowsGraphicsMonitorCapture = new();

        CompanionScreenCapture? capture = await CompanionScreenCaptureUtility.TryCaptureOneScreenAsync(
            windowsGraphicsMonitorCapture, SmallMonitorAtTheTopLeft(), screenIndex: 0, screenCount: 1, isCursorScreen: true, CancellationToken.None);

        Assert.NotNull(capture);
        Assert.Equal(ScreenCaptureMethod.WindowsGraphicsCapture, capture.CaptureMethod);
        Assert.True(capture.IsCursorScreen);
    }

    [Fact]
    public async Task OneScreen_CancelledDuringWindowsGraphicsCapture_IsCancelledNotFallenBack()
    {
        using WindowsGraphicsMonitorCapture windowsGraphicsMonitorCapture = new();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompanionScreenCaptureUtility.TryCaptureOneScreenAsync(
            windowsGraphicsMonitorCapture, SmallMonitorAtTheTopLeft(), 0, 1, true, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task AFailingSharedCapture_IsDroppedSoTheNextCaptureMakesANewOne_ButAnotherFailingOneLeavesItAlone()
    {
        Func<Task<bool>> borderCanBeHidden = () => Task.FromResult(true);
        WindowsGraphicsMonitorCapture? shared = await CompanionScreenCaptureUtility.GetWindowsGraphicsMonitorCaptureAsync(borderCanBeHidden);
        Assert.NotNull(shared); // WGC works on this machine (the real-capture tests rely on it too).

        using (WindowsGraphicsMonitorCapture unshared = new())
        {
            Assert.Null(await CompanionScreenCaptureUtility.TryCaptureOneScreenAsync(unshared, UnreachableMonitor(), 0, 1, false, CancellationToken.None));
        }
        Assert.Same(shared, await CompanionScreenCaptureUtility.GetWindowsGraphicsMonitorCaptureAsync(borderCanBeHidden));

        Assert.Null(await CompanionScreenCaptureUtility.TryCaptureOneScreenAsync(shared, UnreachableMonitor(), 0, 1, false, CancellationToken.None));
        Assert.NotSame(shared, await CompanionScreenCaptureUtility.GetWindowsGraphicsMonitorCaptureAsync(borderCanBeHidden));
    }

    // ---- WindowsGraphicsMonitorCapture ------------------------------------------------------------------------------------

    [Fact]
    public async Task BorderlessCapture_IsOnlyAskedForWhereWindowsCanHideTheBorder_AndOnlyAllowedIsYes()
    {
        Func<Task<AppCapabilityAccessStatus>> mustNotAsk = () => throw new InvalidOperationException("asked anyway");
        Assert.False(await WindowsGraphicsMonitorCapture.RequestBorderlessAccessAsync(false, mustNotAsk));
        Assert.True(await WindowsGraphicsMonitorCapture.RequestBorderlessAccessAsync(true, () => Task.FromResult(AppCapabilityAccessStatus.Allowed)));
        Assert.False(await WindowsGraphicsMonitorCapture.RequestBorderlessAccessAsync(true, () => Task.FromResult(AppCapabilityAccessStatus.DeniedByUser)));
        Assert.False(await WindowsGraphicsMonitorCapture.RequestBorderlessAccessAsync(true, () => throw new COMException("no capability broker")));
    }

    [Fact]
    public void AFrameSignalledButMissing_IsAnError()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => WindowsGraphicsMonitorCapture.RequireFrame(null));
        Assert.Contains("returned none", exception.Message);
    }

    [Fact]
    public void Direct3DDevice_FallsBackToWarp_WhenTheHardwareDeviceCantBeMade_AndFailsWhenNeitherCan()
    {
        const int hardwareDriver = 1, warpDriver = 5, genericFailure = unchecked((int)0x80004005);
        List<int> requestedDrivers = [];
        using (WindowsGraphicsMonitorCapture warpCapture = new((int driverType, out IntPtr device, out IntPtr immediateContext) =>
               {
                   requestedDrivers.Add(driverType);
                   if (driverType == hardwareDriver)
                   {
                       device = immediateContext = IntPtr.Zero;
                       return genericFailure;
                   }
                   return WindowsGraphicsMonitorCapture.CreateDeviceWithDriver(driverType, out device, out immediateContext);
               }))
        {
            Assert.Equal([hardwareDriver, warpDriver], requestedDrivers);
        }

        Assert.Throws<COMException>(() => new WindowsGraphicsMonitorCapture((int _, out IntPtr device, out IntPtr immediateContext) =>
        {
            device = immediateContext = IntPtr.Zero;
            return genericFailure;
        }));
    }

    // ---- ScreenTextReader -------------------------------------------------------------------------------------------------

    private static byte[] JpegWithText(string text)
    {
        using System.Drawing.Bitmap bitmap = new(1200, 240);
        using (System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(bitmap))
        using (System.Drawing.Font font = new("Arial", 48, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel))
        {
            graphics.Clear(System.Drawing.Color.White);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString(text, font, System.Drawing.Brushes.Black, 20, 40);
        }
        using MemoryStream jpegStream = new();
        bitmap.Save(jpegStream, System.Drawing.Imaging.ImageFormat.Jpeg);
        return jpegStream.ToArray();
    }

    private static readonly TimeSpan GenerousBudget = TimeSpan.FromSeconds(30);

    /// <summary>The full-resolution pixels OCR gets at capture (SN-1), here decoded from a JPEG with the text drawn on it.</summary>
    private static async Task<SoftwareBitmap> BitmapWithTextAsync(string text)
    {
        using InMemoryRandomAccessStream stream = new();
        await stream.WriteAsync(JpegWithText(text).AsBuffer());
        stream.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
    }

    [Fact]
    public async Task ScreenText_IsReadFromTheFullResolutionPixels_AndTheBitmapIsFreed()
    {
        SoftwareBitmap bitmap = await BitmapWithTextAsync("OPEN THE FILE MENU");

        IReadOnlyList<string> lines = await ScreenTextReader.StartReadingLines(bitmap, GenerousBudget, OcrEngine.TryCreateFromUserProfileLanguages);

        if (OcrEngine.TryCreateFromUserProfileLanguages() is null) Assert.Empty(lines); // No OCR language on this PC.
        else Assert.Equal(["OPEN THE FILE MENU"], lines);
        Assert.ThrowsAny<Exception>(() => bitmap.LockBuffer(BitmapBufferAccessMode.Read)); // the read owned the bitmap and closed it
    }

    [Fact]
    public async Task ScreenText_IsNothing_WithoutAnOcrLanguage()
    {
        Assert.Empty(await ScreenTextReader.StartReadingLines(await BitmapWithTextAsync("Hello"), GenerousBudget, () => null));
    }

    [Fact]
    public async Task ScreenText_IsNothing_WhenOcrThrows()
    {
        Assert.Empty(await ScreenTextReader.StartReadingLines(await BitmapWithTextAsync("Hello"), GenerousBudget,
            () => throw new COMException("OCR broke")));
    }

    [Fact]
    public async Task ScreenText_OverBudget_IsSkipped()
    {
        // The budget is spent before the recognise step finishes (with no OCR language it ends at the missing engine instead).
        Assert.Empty(await ScreenTextReader.StartReadingLines(await BitmapWithTextAsync("Hello"), TimeSpan.Zero,
            OcrEngine.TryCreateFromUserProfileLanguages));
    }

    // ---- DebugScreenshotWriter --------------------------------------------------------------------------------------------

    [Fact]
    public async Task DebugScreenshots_AreWrittenWithACaptureLog_CursorScreenMarked()
    {
        string debugFoldersPath = Directory.CreateTempSubdirectory("clicky-debug-shots-").FullName;
        try
        {
            DisplayMonitor secondMonitor = new(@"\\.\DISPLAY2", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1040), 144, 144, false);
            CompanionScreenCapture[] captures =
            [
                new([1, 2, 3], "screen 1 of 2 — cursor is on this screen (primary focus)", true, SmallMonitorAtTheTopLeft(), 1280, 960,
                    ScreenCaptureMethod.WindowsGraphicsCapture, TimeSpan.FromMilliseconds(42)),
                new(new byte[3072], "screen 2 of 2 — secondary screen", false, secondMonitor, 1280, 720, ScreenCaptureMethod.GdiBitBlt,
                    TimeSpan.FromMilliseconds(7))
            ];
            IReadOnlyList<DisplayMonitor>? requestedMonitors = null;

            string debugFolderPath = await DebugScreenshotWriter.SaveAsync([SmallMonitorAtTheTopLeft(), secondMonitor], (monitors, _) =>
            {
                requestedMonitors = monitors;
                return Task.FromResult<IReadOnlyList<CompanionScreenCapture>>(captures);
            }, debugFoldersPath);

            Assert.Equal(2, requestedMonitors!.Count);
            Assert.Equal(debugFoldersPath, Path.GetDirectoryName(debugFolderPath));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(debugFolderPath, "screen1-cursor.jpg")));
            Assert.Equal(3072, new FileInfo(Path.Combine(debugFolderPath, "screen2.jpg")).Length);
            string captureLog = File.ReadAllText(Path.Combine(debugFolderPath, "capture-log.txt"));
            Assert.StartsWith("Captured 2 of 2 monitors in ", captureLog);
            Assert.Contains("screen1-cursor.jpg: screen 1 of 2 — cursor is on this screen (primary focus)", captureLog);
            Assert.Contains(@"monitor \\.\DISPLAY2, 1920x1080 px at (1920, 0), 144 dpi", captureLog);
            Assert.Contains("screenshot 1280x720 px, 3 KB", captureLog);
            Assert.Contains("method GdiBitBlt, 7 ms", captureLog);
        }
        finally
        {
            Directory.Delete(debugFoldersPath, recursive: true);
        }
    }
}
