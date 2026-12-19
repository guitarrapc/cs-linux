using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// Free page reporting with a kernel that has the virtio_balloon driver. The release kernel has none
/// yet (#235): the test then returns at once. It passed with the release's commit built with
/// CONFIG_VIRTIO_BALLOON=y (linuxwasm2cs kernel workflow, 2026-12-19).
/// </summary>
public sealed class FreePageReportingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    private static async Task<long> FreeAndWaitAsync(Machine m, long before)
    {
        await ShAsync(m, "dd if=/dev/zero of=/dev/shm/big bs=1048576 count=96 2>/dev/null; rm /dev/shm/big");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (m.FreePageReporting!.Value.DiscardedBytes - before < 64L << 20 && DateTime.UtcNow < deadline) await Task.Delay(100);
        return m.FreePageReporting!.Value.DiscardedBytes - before;
    }

    [Fact]
    public async Task FreedMemoryGoesBackWithoutATrimAndAfterARestore()
    {
        using var m = new Machine(new MachineConfig { MemoryBytes = 512UL << 20, ExecTimeout = Timeout });
        _ = m.RunAsync();
        string kept = await ShAsync(m, "head -c 4194304 /dev/urandom > /tmp/kept; md5sum < /tmp/kept");
        if (!(await ShAsync(m, "ls /sys/bus/virtio/drivers")).Contains("virtio_balloon")) return;
        Assert.True(await FreeAndWaitAsync(m, 0) >= 64L << 20);
        Assert.Equal(0, m.TrimStatistics.Trims);
        Assert.Equal(kept, await ShAsync(m, "md5sum < /tmp/kept"));

        var snap = await m.SnapshotAsync();
        using var ms = new MemoryStream();
        snap.WriteTo(ms);
        ms.Position = 0;
        using var r = Machine.Restore(MachineSnapshot.Read(ms), new MachineConfig { ExecTimeout = Timeout });
        _ = r.RunAsync();
        Assert.Equal(kept, await ShAsync(r, "md5sum < /tmp/kept"));
        Assert.True(await FreeAndWaitAsync(r, 0) >= 64L << 20);
    }
}
