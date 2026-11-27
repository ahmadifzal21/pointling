using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clicky.Windows.Logging;

/// <summary>
/// The whole PC's free memory and CPU load, for log lines that should explain their own speed (the Kokoro first-sound lines
/// and the periodic memory line). Two Win32 calls, a few microseconds each, instead of PerformanceCounter's slow first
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
    public static long ReadAvailableMegabytes() => (long)(ReadMemoryStatus().AvailablePhysicalBytes / Megabyte);

    /// <summary>
    /// "memory: private=&lt;MB&gt; gcHeap=&lt;MB&gt; availMB=&lt;n&gt; commit=&lt;%&gt;": Clicky's own commit and managed heap, then the
    /// PC's free memory and how much of its commit limit is used (26 Nov's crash came at 99.6%).
    /// </summary>
    public static string DescribeMemory()
    {
        MemoryStatusEx memoryStatus = ReadMemoryStatus();
        using Process clickyProcess = Process.GetCurrentProcess();
        double commitPercent = 100.0 * (1 - (double)memoryStatus.AvailablePageFileBytes / memoryStatus.TotalPageFileBytes);
        return $"memory: private={clickyProcess.PrivateMemorySize64 / Megabyte} gcHeap={GC.GetGCMemoryInfo().HeapSizeBytes / Megabyte} " +
            $"availMB={memoryStatus.AvailablePhysicalBytes / Megabyte} commit={commitPercent:F1}%";
    }

    private const int Megabyte = 1024 * 1024;

    private static MemoryStatusEx ReadMemoryStatus()
    {
        MemoryStatusEx memoryStatus = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref memoryStatus);
        return memoryStatus;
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
