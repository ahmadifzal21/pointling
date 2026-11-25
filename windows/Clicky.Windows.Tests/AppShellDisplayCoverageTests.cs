using System.ComponentModel;
using Clicky.Windows.Display;

namespace Clicky.Windows.Tests;

/// <summary>Monitor enumeration with fake Win32 calls, and how the catalog refreshes on display messages.</summary>
public sealed class AppShellDisplayCoverageTests
{
    private const int DisplayChangeMessage = 0x007E;
    private const int SettingChangeMessage = 0x001A;
    private const int DpiChangedMessage = 0x02E0;
    private const int CloseMessage = 0x0010;

    private static readonly DisplayMonitor PrimaryMonitor = new("DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 96, 96, true);
    private static readonly DisplayMonitor SecondMonitor = new("DISPLAY2", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1080), 144, 144, false);

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    public void EmptyBounds_AreRejected(int right, int bottom) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayMonitor("DISPLAY1", new PixelRect(0, 0, right, bottom), new PixelRect(0, 0, 1, 1), 96, 96, true));

    /// <summary>One fake monitor per handle: its name, flags and DPI, or a failure.</summary>
    private sealed record FakeMonitor(string DeviceName, int Left, uint Flags, int DpiResult = 0, uint DpiX = 96, uint DpiY = 96, bool InfoFails = false);

    private static IReadOnlyList<DisplayMonitor> Enumerate(IReadOnlyList<FakeMonitor> fakeMonitors, bool enumerationReportsFailure = false) =>
        DisplayMonitorCatalog.EnumerateMonitors(
            (deviceContext, clipRect, callback, callbackData) =>
            {
                for (int monitorIndex = 0; monitorIndex < fakeMonitors.Count; monitorIndex++)
                {
                    DisplayMonitorCatalog.NativeRect monitorRect = default;
                    if (!callback(monitorIndex, IntPtr.Zero, ref monitorRect, IntPtr.Zero)) return false;
                }
                return !enumerationReportsFailure;
            },
            (IntPtr monitorHandle, ref DisplayMonitorCatalog.NativeMonitorInfo monitorInfo) =>
            {
                FakeMonitor fakeMonitor = fakeMonitors[(int)monitorHandle];
                if (fakeMonitor.InfoFails) return false;
                monitorInfo.DeviceName = fakeMonitor.DeviceName;
                monitorInfo.Flags = fakeMonitor.Flags;
                monitorInfo.MonitorRect = new DisplayMonitorCatalog.NativeRect { Left = fakeMonitor.Left, Top = 0, Right = fakeMonitor.Left + 1920, Bottom = 1080 };
                monitorInfo.WorkRect = new DisplayMonitorCatalog.NativeRect { Left = fakeMonitor.Left, Top = 0, Right = fakeMonitor.Left + 1920, Bottom = 1040 };
                return true;
            },
            (IntPtr monitorHandle, int dpiType, out uint dpiX, out uint dpiY) =>
            {
                FakeMonitor fakeMonitor = fakeMonitors[(int)monitorHandle];
                (dpiX, dpiY) = (fakeMonitor.DpiX, fakeMonitor.DpiY);
                return fakeMonitor.DpiResult;
            });

    [Fact]
    public void Enumeration_ListsThePrimaryFirst_ThenByName()
    {
        IReadOnlyList<DisplayMonitor> monitors = Enumerate([new("DISPLAY3", 3840, 0), new("display2", -1920, 0, DpiX: 120, DpiY: 144), new("DISPLAY9", 0, 1)]);

        Assert.Equal(["DISPLAY9", "display2", "DISPLAY3"], monitors.Select(monitor => monitor.DeviceName));
        Assert.Equal([true, false, false], monitors.Select(monitor => monitor.IsPrimary));
        Assert.Equal((new PixelRect(-1920, 0, 0, 1080), new PixelRect(-1920, 0, 0, 1040), 120u, 144u),
            (monitors[1].Bounds, monitors[1].WorkArea, monitors[1].DpiX, monitors[1].DpiY));
    }

    [Theory]
    [InlineData(-2147024809, 96u, 96u)] // E_INVALIDARG
    [InlineData(0, 0u, 96u)]
    [InlineData(0, 96u, 0u)]
    public void UnreadableDpi_FailsTheWholeEnumeration(int dpiResult, uint dpiX, uint dpiY)
    {
        Win32Exception failure = Assert.Throws<Win32Exception>(() =>
            Enumerate([new("DISPLAY1", 0, 1), new("DISPLAY2", 1920, 0, dpiResult, dpiX, dpiY)]));

        Assert.Equal($"Could not read DPI for DISPLAY2 (0x{dpiResult:X8}).", failure.Message);
    }

    [Fact]
    public void FailedMonitorInfo_FailsTheWholeEnumeration() =>
        Assert.Throws<Win32Exception>(() => Enumerate([new("DISPLAY1", 0, 1, InfoFails: true), new("DISPLAY2", 1920, 0)]));

    [Fact]
    public void EnumerationThatFailsOnItsOwn_OrFindsNoMonitor_Throws()
    {
        Assert.Throws<Win32Exception>(() => Enumerate([new("DISPLAY1", 0, 1)], enumerationReportsFailure: true));
        Win32Exception noMonitors = Assert.Throws<Win32Exception>(() => Enumerate([]));
        Assert.Equal("Windows reported no connected monitors.", noMonitors.Message);
    }

    [Fact]
    public void DisplayMessages_RefreshOnceOnTheDispatcher_AndReportOnlyRealChanges() => StaTestThread.Run(() =>
    {
        Queue<Func<IReadOnlyList<DisplayMonitor>>> enumerations = new();
        enumerations.Enqueue(() => [PrimaryMonitor]);
        int enumerationCount = 0;
        using DisplayMonitorCatalog catalog = new(() => { enumerationCount++; return enumerations.Dequeue()(); });
        int changeCount = 0;
        catalog.MonitorsChanged += () => changeCount++;
        bool handled = false;

        // A monitor plugged in: the display, settings and DPI broadcasts that follow coalesce into one refresh.
        enumerations.Enqueue(() => [PrimaryMonitor, SecondMonitor]);
        catalog.HandleWindowMessage(IntPtr.Zero, DisplayChangeMessage, IntPtr.Zero, IntPtr.Zero, ref handled);
        catalog.HandleWindowMessage(IntPtr.Zero, SettingChangeMessage, IntPtr.Zero, IntPtr.Zero, ref handled);
        StaTestThread.DrainDispatcher();
        Assert.Equal((2, 1), (enumerationCount, changeCount));
        Assert.Equal([PrimaryMonitor, SecondMonitor], catalog.Monitors);

        // The same layout again: no change reported.
        enumerations.Enqueue(() => [PrimaryMonitor, SecondMonitor]);
        catalog.HandleWindowMessage(IntPtr.Zero, DpiChangedMessage, IntPtr.Zero, IntPtr.Zero, ref handled);
        StaTestThread.DrainDispatcher();
        Assert.Equal((3, 1), (enumerationCount, changeCount));

        // A failed read mid-change keeps the last good snapshot.
        enumerations.Enqueue(() => throw new Win32Exception("handle went away"));
        catalog.RequestRefresh();
        StaTestThread.DrainDispatcher();
        Assert.Equal((4, 1), (enumerationCount, changeCount));
        Assert.Equal(2, catalog.Monitors.Count);

        // Other messages are not display changes.
        catalog.HandleWindowMessage(IntPtr.Zero, CloseMessage, IntPtr.Zero, IntPtr.Zero, ref handled);
        StaTestThread.DrainDispatcher();
        Assert.Equal(4, enumerationCount);
        Assert.False(handled);
    });

    [Fact]
    public void AChangedLayout_IsTakenUp_EvenWithNobodyListening() => StaTestThread.Run(() =>
    {
        Queue<IReadOnlyList<DisplayMonitor>> enumerations = new([[PrimaryMonitor], [PrimaryMonitor, SecondMonitor]]);
        using DisplayMonitorCatalog catalog = new(enumerations.Dequeue);

        catalog.RequestRefresh();
        StaTestThread.DrainDispatcher();

        Assert.Equal([PrimaryMonitor, SecondMonitor], catalog.Monitors);
    });

    [Fact]
    public void Dispose_DropsAPendingRefresh_AndIgnoresLaterRequests() => StaTestThread.Run(() =>
    {
        int enumerationCount = 0;
        DisplayMonitorCatalog catalog = new(() => { enumerationCount++; return [PrimaryMonitor]; });

        catalog.RequestRefresh();
        catalog.Dispose();
        catalog.Dispose();
        catalog.RequestRefresh();
        StaTestThread.DrainDispatcher();

        Assert.Equal(1, enumerationCount);
    });

    [Fact]
    public void RealCatalog_ReadsTheMonitorsOfThisPc() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog catalog = new();

        Assert.NotEmpty(catalog.Monitors);
        Assert.True(catalog.Monitors[0].IsPrimary);
    });
}
