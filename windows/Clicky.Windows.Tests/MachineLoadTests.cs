using Clicky.Windows.Logging;

namespace Clicky.Windows.Tests;

public class MachineLoadTests
{
    [Fact]
    public void BusyPercent_IsTheNonIdleShareOfKernelPlusUserTime_AndZeroWhenNoTimePassed()
    {
        MachineLoad.CpuTimes windowStart = new(IdleTicks: 1_000, KernelTicks: 2_000, UserTicks: 3_000);
        // 100 kernel (50 of it idle) + 100 user = 200 ticks, 150 of them busy.
        MachineLoad.CpuTimes windowEnd = new(IdleTicks: 1_050, KernelTicks: 2_100, UserTicks: 3_100);

        Assert.Equal(75, MachineLoad.GetBusyPercent(windowStart, windowEnd));
        Assert.Equal(0, MachineLoad.GetBusyPercent(windowStart, windowStart));
    }

    [Fact]
    public void Describe_ReadsThisPcsFreeMemoryAndCpuLoad()
    {
        MachineLoad.CpuTimes windowStart = MachineLoad.ReadCpuTimes();

        Assert.True(windowStart.KernelTicks > windowStart.IdleTicks, "kernel time includes idle time, and the PC has been busy since boot");
        Assert.True(MachineLoad.ReadAvailableMegabytes() > 0);
        Assert.Matches(@"^availMB=[1-9]\d* cpu=(\d|[1-9]\d|100)%$", MachineLoad.Describe(windowStart));
    }

    [Fact]
    public void DescribeMemory_GivesClickysCommitAndHeap_AndThePcsFreeMemoryAndCommitCharge()
    {
        Assert.Matches(@"^memory: private=[1-9]\d* gcHeap=\d+ availMB=[1-9]\d* commit=\d{1,3}\.\d%$", MachineLoad.DescribeMemory());
    }
}
