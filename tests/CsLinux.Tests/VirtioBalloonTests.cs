using CsLinux.Virtio;
using Wasm2Cs.Runtime;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The free page reporting balloon on its own: a driver's report, as kwvirtio leaves it in memory.</summary>
public sealed unsafe class VirtioBalloonTests
{
    private const ulong Desc = 0x1000, Avail = 0x2000, Used = 0x3000;
    private const int Num = 128;

    private static void Descriptor(LinearMemory mem, int i, ulong addr, uint len, ushort flags, ushort next)
    {
        byte* d = mem.Base + Desc + 16 * (ulong)i;
        *(ulong*)d = addr;
        *(uint*)(d + 8) = len;
        *(ushort*)(d + 12) = flags;
        *(ushort*)(d + 14) = next;
    }

    private static void Offer(LinearMemory mem, ushort slot, ushort head)
    {
        *(ushort*)(mem.Base + Avail + 4 + 2 * (ulong)(slot % Num)) = head;
        *(ushort*)(mem.Base + Avail + 2) = (ushort)(slot + 1);
    }

    [Fact]
    public void AReportGivesItsRunsBackAndReturnsAtOnce()
    {
        using var mem = new LinearMemory(64); // 4 MiB
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        var discarded = new List<(ulong, ulong)>();
        var balloon = new VirtioBalloon((a, l) => { discarded.Add((a, l)); return l; });
        host.Add(balloon);
        Assert.Equal(VirtioBalloon.Id, host.Init(0));
        Assert.Equal(0, host.SetFeatures(0, (long)(VirtioBalloon.FeatureReporting | 1UL << 32)));
        Assert.Equal(128, host.QueueMax(0, 2));
        Assert.Equal(0, host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used));
        host.SetStatus(0, 15);

        // Two runs of free pages, 256 KiB each, writable as the driver sends them.
        Descriptor(mem, 0, 0x100000, 0x40000, 2 | 1, 1);
        Descriptor(mem, 1, 0x200000, 0x40000, 2, 0);
        Offer(mem, 0, 0);
        host.Notify(0, 2);

        Assert.Equal([(0x100000UL, 0x40000UL), (0x200000UL, 0x40000UL)], discarded);
        Assert.Equal(new FreePageReportingStatistics(1, 0x80000, 0x80000), balloon.Statistics);
        // The chain is back in the used ring.
        Assert.Equal(1, *(ushort*)(mem.Base + Used + 2));
        Assert.Equal(0u, *(uint*)(mem.Base + Used + 4));

        // The transport's state comes back in another host (a restored machine).
        var saved = host.Save(balloon);
        var other = new VirtioHost(new LinearMemoryView(mem), () => { });
        var again = new VirtioBalloon((a, l) => l);
        other.Add(again);
        other.Restore(again, saved);
        Descriptor(mem, 2, 0x300000, 0x40000, 2, 0);
        Offer(mem, 1, 2);
        other.Notify(0, 2);
        Assert.Equal(1, again.Statistics.Reports);
        Assert.Equal(2, *(ushort*)(mem.Base + Used + 2));
    }

    [Fact]
    public void RingsThatOverlapAreRefused()
    {
        using var mem = new LinearMemory(64);
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        host.Add(new VirtioBalloon((a, l) => l));
        // A used ring over the available ring would make a chain available for each one returned.
        Assert.Equal(-22, host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Avail));
        Assert.Equal(-22, host.QueueSet(0, 2, Num, (long)Desc, (long)Desc + 0x100, (long)Used));
        Assert.Equal(-22, host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Desc + 0x7f0));
        Assert.Equal(0, host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used));
    }

    [Fact]
    public void AWritableBufferOverTheAvailableRingNeedsAReset()
    {
        using var mem = new LinearMemory(64);
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        var balloon = new VirtioBalloon((a, l) => l);
        host.Add(balloon);
        host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used);
        host.SetStatus(0, 15);
        Descriptor(mem, 0, Avail, 0x1000, 2, 0);
        Offer(mem, 0, 0);
        host.Notify(0, 2);
        Assert.Equal(0, balloon.Statistics.Reports);
        Assert.NotEqual(0, host.Save(balloon).Status & 0x40);
    }

    [Fact]
    public void AReportWithAReadableBufferNeedsAReset()
    {
        using var mem = new LinearMemory(64);
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        var balloon = new VirtioBalloon((a, l) => throw new InvalidOperationException("nothing is given back"));
        host.Add(balloon);
        host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used);
        host.SetStatus(0, 15);
        Descriptor(mem, 0, 0x100000, 0x1000, 0, 0);
        Offer(mem, 0, 0);
        host.Notify(0, 2);
        Assert.Equal(0, balloon.Statistics.Reports);
        Assert.NotEqual(0, host.Save(balloon).Status & 0x40);
    }

    // Rings the host would follow with acquire and release accesses at addresses that are not
    // aligned, which fault on arm64 (tests/CsLinux.Fuzz found it on an arm64 runner): refused.
    [Theory]
    [InlineData(Desc + 8, Avail, Used)]
    [InlineData(Desc, Avail + 1, Used)]
    [InlineData(Desc, Avail, Used + 2)]
    public void MisalignedRingsAreRefused(ulong desc, ulong avail, ulong used)
    {
        using var mem = new LinearMemory(64);
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        host.Add(new VirtioBalloon((a, l) => l));
        Assert.Equal(-22, host.QueueSet(0, 2, Num, (long)desc, (long)avail, (long)used));
        Assert.Equal(0, host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used));
    }

    // An available index more than a queue's size ahead is no driver's: the device needs a reset,
    // rather than taking 65,535 chains for it.
    [Fact]
    public void MoreChainsThanTheQueueHoldsNeedAReset()
    {
        using var mem = new LinearMemory(64);
        var host = new VirtioHost(new LinearMemoryView(mem), () => { });
        var balloon = new VirtioBalloon((a, l) => l);
        host.Add(balloon);
        host.QueueSet(0, 2, Num, (long)Desc, (long)Avail, (long)Used);
        host.SetStatus(0, 15);
        Descriptor(mem, 0, 0x100000, 0x1000, 2, 0);
        *(ushort*)(mem.Base + Avail + 2) = Num + 1;
        host.Notify(0, 2);
        Assert.Equal(0, balloon.Statistics.Reports);
        Assert.NotEqual(0, host.Save(balloon).Status & 0x40);
    }

    [Fact]
    public void TheCommandLineReportsAsKakujiDoes()
    {
        Assert.Contains("page_reporting.page_reporting_order=6", Host.FreePageReportingArgs);
        Assert.Contains("page_reporting.page_reporting_delay_ms=500", Host.FreePageReportingArgs);
    }
}
