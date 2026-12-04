using System.IO;
using WpfBitmapDecoder = System.Windows.Media.Imaging.BitmapDecoder;
using WpfBitmapFrame = System.Windows.Media.Imaging.BitmapFrame;
using System.Windows.Media.Imaging;
using Clicky.Windows.Meeting;
using Windows.Graphics.Imaging;

namespace Clicky.Windows.Tests;

public sealed class MeetingWindowCaptureTests
{
    private static readonly IntPtr MeetingWindowHandle = 4242;

    [Fact]
    public async Task AWindowThatCannotBeCaptured_GivesNullWithoutCapturing()
    {
        Func<IntPtr, CancellationToken, Task<SoftwareBitmap?>> mustNotCapture = (_, _) => throw new InvalidOperationException("captured anyway");

        Assert.Null(await MeetingWindowCapture.CaptureWindowAsJpegAsync(MeetingWindowHandle, _ => false, mustNotCapture, CancellationToken.None));
    }

    [Fact]
    public async Task NoCaptureOrAFailedOne_GivesNull()
    {
        Assert.Null(await MeetingWindowCapture.CaptureWindowAsJpegAsync(MeetingWindowHandle, _ => true,
            (_, _) => Task.FromResult<SoftwareBitmap?>(null), CancellationToken.None));
        Assert.Null(await MeetingWindowCapture.CaptureWindowAsJpegAsync(MeetingWindowHandle, _ => true,
            (_, _) => throw new TimeoutException("no frame"), CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowed()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MeetingWindowCapture.CaptureWindowAsJpegAsync(MeetingWindowHandle, _ => true,
            (_, cancellationToken) => Task.FromCanceled<SoftwareBitmap?>(cancellationToken), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task TheWindow_IsEncodedAsADownscaledJpeg()
    {
        IntPtr capturedHandle = IntPtr.Zero;

        byte[]? jpegImageBytes = await MeetingWindowCapture.CaptureWindowAsJpegAsync(MeetingWindowHandle, _ => true, (windowHandle, _) =>
        {
            capturedHandle = windowHandle;
            return Task.FromResult<SoftwareBitmap?>(new SoftwareBitmap(BitmapPixelFormat.Bgra8, 1920, 1080, BitmapAlphaMode.Premultiplied));
        }, CancellationToken.None);

        Assert.Equal(MeetingWindowHandle, capturedHandle);
        WpfBitmapFrame frame = WpfBitmapDecoder.Create(new MemoryStream(jpegImageBytes!), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal((1280, 720), (frame.PixelWidth, frame.PixelHeight));
        Assert.IsType<JpegBitmapDecoder>(frame.Decoder);
    }
}
