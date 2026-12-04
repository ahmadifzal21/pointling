using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Security.Authorization.AppCapabilityAccess;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace Clicky.Windows.ScreenCapture;

/// <summary>
/// Grabs one frame of a whole monitor with Windows Graphics Capture. WGC reads what the compositor shows, so
/// GPU-drawn apps and HDR monitors come out right where GDI BitBlt can return black or washed-out frames.
/// WinRT has no way to make a D3D device or a capture item for a monitor, so those two steps go through the
/// documented interop entry points (d3d11.dll and IGraphicsCaptureItemInterop).
/// </summary>
internal sealed class WindowsGraphicsMonitorCapture : IDisposable
{
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(2);
    private readonly IDirect3DDevice direct3DDevice;

    public WindowsGraphicsMonitorCapture() : this(CreateDeviceWithDriver)
    {
    }

    /// <summary>D3D11CreateDevice for one driver type; a test can make the hardware one fail.</summary>
    internal delegate int Direct3DDeviceFactory(int driverType, out IntPtr device, out IntPtr immediateContext);

    internal WindowsGraphicsMonitorCapture(Direct3DDeviceFactory createDevice)
    {
        direct3DDevice = CreateDirect3DDevice(createDevice);
    }

    public static bool IsSupportedOnThisMachine => GraphicsCaptureSession.IsSupported();

    /// <summary>
    /// Captures the monitor's current contents without the mouse pointer, and without the yellow capture border where
    /// Windows allows it (Windows 11 / Server 2022+; Windows 10 always draws it).
    /// </summary>
    public Task<SoftwareBitmap> CaptureMonitorAsync(IntPtr monitorHandle, CancellationToken cancellationToken) =>
        CaptureItemAsync(CreateCaptureItem((IGraphicsCaptureItemInterop captureItemInterop, ref Guid interfaceId) =>
            captureItemInterop.CreateForMonitor(monitorHandle, ref interfaceId)), cancellationToken);

    /// <summary>
    /// One frame of a single top-level window (the meeting app's), even when other windows cover it. A minimized window
    /// sends no frames (this then times out), so callers check IsIconic first.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Captures a real top-level window; the monitor path through the same CaptureItemAsync is tested for real.")]
    public Task<SoftwareBitmap> CaptureWindowAsync(IntPtr windowHandle, CancellationToken cancellationToken) =>
        CaptureItemAsync(CreateCaptureItem([ExcludeFromCodeCoverage(Justification = "Part of CaptureWindowAsync.")]
            (IGraphicsCaptureItemInterop captureItemInterop, ref Guid interfaceId) =>
            captureItemInterop.CreateForWindow(windowHandle, ref interfaceId)), cancellationToken);

    private async Task<SoftwareBitmap> CaptureItemAsync(GraphicsCaptureItem captureItem, CancellationToken cancellationToken)
    {
        using Direct3D11CaptureFramePool framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            direct3DDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, numberOfBuffers: 1, captureItem.Size);
        using GraphicsCaptureSession captureSession = framePool.CreateCaptureSession(captureItem);
        captureSession.IsCursorCaptureEnabled = false;
        // If access was denied, Windows ignores this and keeps the border; it never fails the capture.
        if (await BorderlessAccess.Value) captureSession.IsBorderRequired = false;

        TaskCompletionSource firstFrameArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        framePool.FrameArrived += (_, _) => firstFrameArrived.TrySetResult();
        captureSession.StartCapture();
        await firstFrameArrived.Task.WaitAsync(FirstFrameTimeout, cancellationToken);

        using Direct3D11CaptureFrame capturedFrame = RequireFrame(framePool.TryGetNextFrame());
        // Copies the GPU texture into CPU memory before the frame (and its texture) goes back to the pool.
        return await SoftwareBitmap.CreateCopyFromSurfaceAsync(capturedFrame.Surface, BitmapAlphaMode.Premultiplied);
    }

    internal static Direct3D11CaptureFrame RequireFrame(Direct3D11CaptureFrame? capturedFrame) =>
        capturedFrame ?? throw new InvalidOperationException("Windows Graphics Capture signalled a frame but returned none.");

    /// <summary>False on Windows 10 (before build 20348), where WGC always draws the yellow border, or when access was denied.</summary>
    public static Task<bool> CanHideCaptureBorderAsync() => BorderlessAccess.Value;

    /// <summary>Asked once per run, shared by the parallel per-monitor captures.</summary>
    private static readonly Lazy<Task<bool>> BorderlessAccess = new(() => RequestBorderlessAccessAsync(
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348),
        () => GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask()));

    internal static async Task<bool> RequestBorderlessAccessAsync(bool windowsCanHideTheBorder, Func<Task<AppCapabilityAccessStatus>> requestAccessAsync)
    {
        if (!windowsCanHideTheBorder) return false;
        try
        {
            AppCapabilityAccessStatus status = await requestAccessAsync();
            Trace.WriteLine($"Borderless screen capture: {status}.");
            return status == AppCapabilityAccessStatus.Allowed;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"Couldn't ask for borderless screen capture, the yellow border stays: {exception.Message}");
            return false;
        }
    }

    /// <summary>CreateForMonitor or CreateForWindow on the interop interface.</summary>
    private delegate IntPtr CaptureItemPointerFactory(IGraphicsCaptureItemInterop captureItemInterop, ref Guid interfaceId);

    private static GraphicsCaptureItem CreateCaptureItem(CaptureItemPointerFactory createCaptureItemPointer)
    {
        IObjectReference activationFactory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        IGraphicsCaptureItemInterop captureItemInterop =
            (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(activationFactory.ThisPtr);
        Guid graphicsCaptureItemInterfaceId = GraphicsCaptureItemInterfaceId;
        IntPtr captureItemPointer = createCaptureItemPointer(captureItemInterop, ref graphicsCaptureItemInterfaceId);
        try
        {
            return GraphicsCaptureItem.FromAbi(captureItemPointer);
        }
        finally
        {
            Marshal.Release(captureItemPointer);
        }
    }

    internal static int CreateDeviceWithDriver(int driverType, out IntPtr device, out IntPtr immediateContext) =>
        D3D11CreateDevice(IntPtr.Zero, driverType, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
            out device, out _, out immediateContext);

    private static IDirect3DDevice CreateDirect3DDevice(Direct3DDeviceFactory createDevice)
    {
        // Hardware first; WARP (software rasterizer) keeps capture working on machines without a usable GPU driver.
        int createDeviceResult = createDevice(D3D_DRIVER_TYPE_HARDWARE, out IntPtr d3d11DevicePointer, out IntPtr immediateContextPointer);
        if (createDeviceResult < 0)
        {
            createDeviceResult = createDevice(D3D_DRIVER_TYPE_WARP, out d3d11DevicePointer, out immediateContextPointer);
        }

        Marshal.ThrowExceptionForHR(createDeviceResult);
        IntPtr dxgiDevicePointer = IntPtr.Zero;
        IntPtr winrtDevicePointer = IntPtr.Zero;
        try
        {
            Guid dxgiDeviceInterfaceId = DxgiDeviceInterfaceId;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d11DevicePointer, in dxgiDeviceInterfaceId, out dxgiDevicePointer));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePointer, out winrtDevicePointer));
            return MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevicePointer);
        }
        finally
        {
            if (winrtDevicePointer != IntPtr.Zero) Marshal.Release(winrtDevicePointer);
            if (dxgiDevicePointer != IntPtr.Zero) Marshal.Release(dxgiDevicePointer);
            Marshal.Release(immediateContextPointer);
            Marshal.Release(d3d11DevicePointer);
        }
    }

    public void Dispose() => direct3DDevice.Dispose();

    private static readonly Guid GraphicsCaptureItemInterfaceId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiDeviceInterfaceId = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow([In] IntPtr windowHandle, [In] ref Guid interfaceId);
        IntPtr CreateForMonitor([In] IntPtr monitorHandle, [In] ref Guid interfaceId);
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr softwareModule, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int chosenFeatureLevel,
        out IntPtr immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}
