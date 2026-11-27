using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>
/// The mouse hook's leases, its hook thread and its event decoding, driven through fake hook calls: no real system-wide hook
/// is installed, the test calls the hook callback itself.
/// </summary>
public sealed class InputMouseHookCoverageTests
{
    private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207, WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
    private static readonly TimeSpan NoReinstall = TimeSpan.FromHours(1);

    [Fact]
    public void Leases_InstallTheHookOnceOnItsOwnThread_AndTheLastOneRemovesIt()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);

        IDisposable firstLease = mouseHook.Acquire();
        Assert.True(mouseHook.IsInstalled);
        Assert.NotEqual(MouseHookTestNative.GetCurrentThreadId(), nativeMethods.HookThreadId);
        IDisposable secondLease = mouseHook.Acquire();
        Assert.Equal(1, nativeMethods.InstallCount);

        firstLease.Dispose();
        firstLease.Dispose(); // A lease released twice counts once.
        Assert.True(mouseHook.IsInstalled);
        Assert.Empty(nativeMethods.RemovedHandles);

        secondLease.Dispose();
        Assert.False(mouseHook.IsInstalled);
        Assert.Equal(new IntPtr[] { 1 }, nativeMethods.RemovedHandles.ToArray());

        using (mouseHook.Acquire()) Assert.Equal(2, nativeMethods.InstallCount); // A new lease installs a fresh hook.
        Assert.Equal(new IntPtr[] { 1, 2 }, nativeMethods.RemovedHandles.ToArray());

        mouseHook.Acquire();
        mouseHook.Dispose(); // Takes the hook off even with a lease still out.
        mouseHook.Dispose();
        Assert.False(mouseHook.IsInstalled);
        Assert.Equal(new IntPtr[] { 1, 2, 3 }, nativeMethods.RemovedHandles.ToArray());
        Assert.Throws<ObjectDisposedException>(() => mouseHook.Acquire());
    }

    [Fact]
    public void ANeverUsedHook_DisposesWithoutInstallingAnything()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        new GlobalMouseHook(nativeMethods, NoReinstall).Dispose();
        Assert.Equal(0, nativeMethods.InstallCount);

        using GlobalMouseHook realHook = new(); // The app's constructor installs nothing until someone takes a lease.
        Assert.False(realHook.IsInstalled);
    }

    [Fact]
    public void AHookWindowsRefuses_LeavesNothingInstalled_AndTheLeaseStillReleases()
    {
        FakeMouseHookNativeMethods nativeMethods = new() { InstallResult = _ => IntPtr.Zero };
        using GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);

        IDisposable lease = mouseHook.Acquire();
        Assert.False(mouseHook.IsInstalled);
        lease.Dispose();

        Assert.Equal(1, nativeMethods.InstallCount);
        Assert.Empty(nativeMethods.RemovedHandles);
    }

    [Theory]
    [InlineData(WM_MOUSEMOVE, "Move")]
    [InlineData(WM_LBUTTONDOWN, "LeftDown")]
    [InlineData(WM_LBUTTONUP, "LeftUp")]
    [InlineData(WM_RBUTTONDOWN, "RightDown")]
    [InlineData(WM_MBUTTONDOWN, "MiddleDown")]
    [InlineData(WM_MOUSEWHEEL, "Wheel")]
    [InlineData(WM_MOUSEHWHEEL, "Wheel")]
    public void EachMouseMessage_IsReportedWithItsPhysicalPosition_AndPassedOn(int mouseMessage, string expectedKindName)
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        using GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);
        ConcurrentQueue<LowLevelMouseEvent> observedEvents = new();
        mouseHook.MouseEventObserved += observedEvents.Enqueue;
        using IDisposable lease = mouseHook.Acquire();

        long before = Environment.TickCount64;
        IntPtr chainedResult = nativeMethods.SendMouseMessage(hookCode: 0, mouseMessage, pointX: -1200, pointY: 340);
        long after = Environment.TickCount64;

        Assert.Equal(MouseHookTestNative.ChainedResult, chainedResult);
        LowLevelMouseEvent observed = Assert.Single(observedEvents);
        Assert.Equal((Enum.Parse<LowLevelMouseEventKind>(expectedKindName), -1200, 340), (observed.Kind, observed.X, observed.Y));
        Assert.InRange(observed.TimestampMilliseconds, before, after);
        Assert.Equal((IntPtr)1, Assert.Single(nativeMethods.ChainedHookHandles)); // Chained through the installed hook.
    }

    [Fact]
    public void OtherMessagesAndNegativeHookCodes_AreOnlyPassedOn()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        using GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);
        ConcurrentQueue<LowLevelMouseEvent> observedEvents = new();
        mouseHook.MouseEventObserved += observedEvents.Enqueue;
        using IDisposable lease = mouseHook.Acquire();

        Assert.Equal(MouseHookTestNative.ChainedResult, nativeMethods.SendMouseMessage(hookCode: 0, WM_LBUTTONDBLCLK, 1, 2));
        Assert.Equal(MouseHookTestNative.ChainedResult, nativeMethods.SendMouseMessage(hookCode: -1, WM_LBUTTONDOWN, 1, 2));

        Assert.Empty(observedEvents);
        Assert.Equal(2, nativeMethods.ChainedHookHandles.Count);
    }

    [Fact]
    public void AHookCallThatThrows_IsTraced_AndStillPassedOn()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        using GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);
        using IDisposable lease = mouseHook.Acquire();
        using ThreadTraceCapture traceCapture = new();

        // No mouse data to read: reading it throws, as running out of memory would.
        Assert.Equal(MouseHookTestNative.ChainedResult, nativeMethods.SendMouseMessageWithoutData(WM_MOUSEMOVE));

        Assert.Single(nativeMethods.ChainedHookHandles);
        Assert.Single(traceCapture.Messages, message => message.Contains("Mouse hook handler failed"));
    }

    [Fact]
    public void AFailingHandler_OrNoHandler_NeverStopsTheMouse()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        using GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);
        using IDisposable lease = mouseHook.Acquire();

        Assert.Equal(MouseHookTestNative.ChainedResult, nativeMethods.SendMouseMessage(hookCode: 0, WM_MOUSEMOVE, 5, 5)); // No handler yet.
        int handlerCalls = 0;
        mouseHook.MouseEventObserved += _ => { handlerCalls++; throw new InvalidOperationException("handler bug"); };
        Assert.Equal(MouseHookTestNative.ChainedResult, nativeMethods.SendMouseMessage(hookCode: 0, WM_LBUTTONDOWN, 5, 5));

        Assert.Equal(1, handlerCalls);
        Assert.Equal(2, nativeMethods.ChainedHookHandles.Count);
    }

    [Fact]
    public void TheReinstallTimer_ReplacesTheHook_AndKeepsTheOldOneWhenWindowsRefusesANewOne()
    {
        // Call 2 is refused: the old hook (1) must stay until call 3 replaces it.
        FakeMouseHookNativeMethods nativeMethods = new() { InstallResult = callNumber => callNumber == 2 ? IntPtr.Zero : callNumber };
        using GlobalMouseHook mouseHook = new(nativeMethods, TimeSpan.FromMilliseconds(10));

        using (mouseHook.Acquire())
        {
            Assert.True(SpinWait.SpinUntil(() => nativeMethods.RemovedHandles.Count >= 2, TimeSpan.FromSeconds(10)), "the hook was never reinstalled");
            Assert.True(mouseHook.IsInstalled);
        }

        IntPtr[] removed = nativeMethods.RemovedHandles.ToArray();
        Assert.Equal(new IntPtr[] { 1, 3 }, removed[..2]); // 1 was only removed once 3 took over; the refused call removed nothing.
        Assert.DoesNotContain(IntPtr.Zero, removed);
        Assert.False(mouseHook.IsInstalled);
    }

    [Fact]
    public void StrayThreadMessages_AreDispatched_AndNeitherReinstallNorStopTheHook()
    {
        FakeMouseHookNativeMethods nativeMethods = new();
        GlobalMouseHook mouseHook = new(nativeMethods, NoReinstall);
        using (mouseHook.Acquire())
        {
            Assert.True(MouseHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, MouseHookTestNative.WM_TIMER, 12345, IntPtr.Zero));
            Assert.True(MouseHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, MouseHookTestNative.WM_APP + 7, IntPtr.Zero, IntPtr.Zero));
        } // The lease's WM_QUIT is queued behind them, so both were handled once this returns.
        mouseHook.Dispose();

        Assert.Equal(1, nativeMethods.InstallCount);
        Assert.Equal(new IntPtr[] { 1 }, nativeMethods.RemovedHandles.ToArray());
    }

    [Theory]
    [InlineData("Move", false)]
    [InlineData("LeftDown", true)]
    [InlineData("LeftUp", false)]
    [InlineData("RightDown", true)]
    [InlineData("MiddleDown", true)]
    [InlineData("Wheel", false)]
    public void OnlyButtonPresses_CountAsButtonDown(string kindName, bool isButtonDown) =>
        Assert.Equal(isButtonDown, new LowLevelMouseEvent(Enum.Parse<LowLevelMouseEventKind>(kindName), 0, 0, 0).IsButtonDown);

    [Fact]
    public void TheWin32Calls_RemoveAndChainWithoutAHook()
    {
        GlobalMouseHook.Win32MouseHookNativeMethods win32 = new();
        Assert.False(win32.RemoveMouseHook(IntPtr.Zero)); // No such hook: Windows says so instead of failing.
        Assert.Equal(IntPtr.Zero, win32.CallNextHook(IntPtr.Zero, -1, IntPtr.Zero, IntPtr.Zero));
    }
}

file sealed class FakeMouseHookNativeMethods : GlobalMouseHook.IMouseHookNativeMethods
{
    private int installCount;
    private GlobalMouseHook.LowLevelMouseProc? callback;

    /// <summary>The handle returned by install call N (1-based); a call's number by default.</summary>
    public Func<int, IntPtr> InstallResult { get; init; } = callNumber => callNumber;
    public int InstallCount => Volatile.Read(ref installCount);
    public uint HookThreadId { get; private set; }
    public ConcurrentQueue<IntPtr> RemovedHandles { get; } = new();
    public ConcurrentQueue<IntPtr> ChainedHookHandles { get; } = new();

    public IntPtr InstallMouseHook(GlobalMouseHook.LowLevelMouseProc mouseCallback)
    {
        callback = mouseCallback;
        HookThreadId = MouseHookTestNative.GetCurrentThreadId();
        return InstallResult(Interlocked.Increment(ref installCount));
    }

    public bool RemoveMouseHook(IntPtr hookHandle)
    {
        RemovedHandles.Enqueue(hookHandle);
        return true;
    }

    public IntPtr CallNextHook(IntPtr hookHandle, int hookCode, IntPtr mouseMessage, IntPtr mouseHookStructPointer)
    {
        ChainedHookHandles.Enqueue(hookHandle);
        return MouseHookTestNative.ChainedResult;
    }

    public IntPtr SendMouseMessageWithoutData(int mouseMessage) => callback!(0, mouseMessage, IntPtr.Zero);

    /// <summary>Calls the hook callback the way Windows would, with an MSLLHOOKSTRUCT holding the point.</summary>
    public IntPtr SendMouseMessage(int hookCode, int mouseMessage, int pointX, int pointY)
    {
        IntPtr hookStruct = Marshal.AllocHGlobal(32);
        try
        {
            for (int offset = 0; offset < 32; offset += 4) Marshal.WriteInt32(hookStruct, offset, 0);
            Marshal.WriteInt32(hookStruct, 0, pointX);
            Marshal.WriteInt32(hookStruct, 4, pointY);
            return callback!(hookCode, mouseMessage, hookStruct);
        }
        finally { Marshal.FreeHGlobal(hookStruct); }
    }
}

file static class MouseHookTestNative
{
    public static readonly IntPtr ChainedResult = 42;
    public const uint WM_TIMER = 0x0113, WM_APP = 0x8000;

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, IntPtr lParam);
}
