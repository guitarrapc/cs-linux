using Xunit;

namespace CsLinux.Tests;

/// <summary>Giving the host memory behind the guest's free pages back (<see cref="Machine.TrimMemoryAsync"/>).</summary>
public sealed class TrimTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FreedGuestMemoryGoesBackAndTheGuestRunsOn(int cpus)
    {
        using var m = new Machine(new MachineConfig { Cpus = cpus, MemoryBytes = 512UL << 20, ExecTimeout = Timeout });
        _ = m.RunAsync();
        // A file that stays, and 96 MiB that the guest touches and frees.
        string kept = await ShAsync(m, "head -c 4194304 /dev/urandom > /tmp/kept; md5sum < /tmp/kept");
        await ShAsync(m, "dd if=/dev/zero of=/tmp/big bs=1048576 count=96 2>/dev/null; rm /tmp/big");
        var trim = await m.TrimMemoryAsync();
        Assert.True(trim.FreeBytes > 96L << 20, $"free {trim.FreeBytes}");
        Assert.True(trim.DiscardedBytes >= 64L << 20, $"discarded {trim.DiscardedBytes}");
        Assert.Equal(1, m.TrimStatistics.Trims);
        // What the guest holds is untouched, and the freed memory is used again.
        Assert.Equal(kept, await ShAsync(m, "md5sum < /tmp/kept"));
        Assert.Equal("ok\n", await ShAsync(m, "dd if=/dev/zero of=/tmp/big bs=1048576 count=96 2>/dev/null && rm /tmp/big && echo ok"));
        var again = await m.TrimMemoryAsync();
        Assert.True(again.DiscardedBytes > 0);
        Assert.Equal(2, m.TrimStatistics.Trims);
    }

    [Fact]
    public async Task TrimIntervalTrimsByItself()
    {
        using var m = new Machine(new MachineConfig { TrimInterval = TimeSpan.FromMilliseconds(500), ExecTimeout = Timeout });
        _ = m.RunAsync();
        await ShAsync(m, "true");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (m.TrimStatistics.Trims == 0 && DateTime.UtcNow < deadline) await Task.Delay(100);
        Assert.True(m.TrimStatistics.Trims > 0);
        Assert.Equal("1\n", await ShAsync(m, "echo 1"));
    }
}
