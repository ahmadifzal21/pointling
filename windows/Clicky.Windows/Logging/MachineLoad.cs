using System.Runtime.InteropServices;

namespace Clicky.Windows.Logging;

/// <summary>
/// The whole PC's free memory and CPU load, for log lines that should explain their own speed (the Kokoro first-sound lines;
/// a periodic memory line can reuse it). Two Win32 calls, a few microseconds each, instead of PerformanceCounter's slow first
/// read. Machine-wide on purpose: other programs' load is what slows Kokoro down.
/// </summary>
internal static class MachineLoad
{
    /// <summary>All CPUs' idle, kernel (which includes idle) and user time since boot, in 100 ns units, as GetSystemTimes gives them.</summary>
    internal readonly record struct CpuTimes(ulong IdleTicks, ulong KernelTicks, ulong UserTicks);

    public static CpuTimes ReadCpuTimes()
    {
        GetSystemTimes(out ulong idleTicks, out ulong kernelTicks, out ulong userTicks);
        return new CpuTimes(idleTicks, kernelTicks, userTicks);
    }

    /// <summary>The percentage of all CPUs that was busy between two readings; 0 when no CPU time passed.</summary>
    internal static int GetBusyPercent(CpuTimes windowStart, CpuTimes windowEnd)
    {
        ulong totalTicks = windowEnd.KernelTicks - windowStart.KernelTicks + (windowEnd.UserTicks - windowStart.UserTicks);
        if (totalTicks == 0) return 0;
        ulong busyTicks = totalTicks - (windowEnd.IdleTicks - windowStart.IdleTicks);
        return (int)Math.Round(100.0 * busyTicks / totalTicks);
    }

    /// <summary>Physical memory free for use right now, in MB.</summary>
    public static long ReadAvailableMegabytes()
    {
        MemoryStatusEx memoryStatus = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref memoryStatus);
        return (long)(memoryStatus.AvailablePhysicalBytes / (1024 * 1024));
    }

    /// <summary>"availMB=&lt;n&gt; cpu=&lt;%&gt;", the CPU load since <paramref name="windowStart"/>.</summary>
    public static string Describe(CpuTimes windowStart) =>
        $"availMB={ReadAvailableMegabytes()} cpu={GetBusyPercent(windowStart, ReadCpuTimes())}%";

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoadPercent;
        public ulong TotalPhysicalBytes;
        public ulong AvailablePhysicalBytes;
        public ulong TotalPageFileBytes;
        public ulong AvailablePageFileBytes;
        public ulong TotalVirtualBytes;
        public ulong AvailableVirtualBytes;
        public ulong AvailableExtendedVirtualBytes;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx memoryStatus);
}
