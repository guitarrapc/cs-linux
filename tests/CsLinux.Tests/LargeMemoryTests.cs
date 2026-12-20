using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// The wasm64 kernel (LinuxWasm2Cs 0.20.0 on, as linuxwasm2go v0.3.0): a machine may have more than
/// 4 GiB of memory, up to the kernel's memory maximum of 64 GiB. The memory is only reserved, so a
/// 5 GiB machine costs the host what the guest touches. go-linux's TestMoreThan4GiBOfMemory.
/// The guest runs with the block JIT: under `dotnet test` the interpreter took longer than the
/// timeout on CI to write gigabytes (the JIT's accesses go through the same memory).
/// </summary>
public sealed class LargeMemoryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(300);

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
    public async Task MoreThan4GiBOfMemory(int cpus)
    {
        using var m = new Machine(new MachineConfig { Cpus = cpus, MemoryBytes = 5UL << 30, Jit = GuestJit.BasicBlock, ExecTimeout = Timeout });
        _ = m.RunAsync();
        ulong kib = ulong.Parse(await ShAsync(m, "awk '/^MemTotal:/ { print $2 }' /proc/meminfo"));
        Assert.True(kib << 10 > 4UL << 30 && kib << 10 <= 5UL << 30, $"MemTotal is {kib} KiB; want more than 4 GiB and at most the 5 GiB given");
        Assert.Equal("33554432", (await ShAsync(m, "mount -t tmpfs -o size=128m tmpfs /mnt && dd if=/dev/urandom of=/mnt/x bs=1M count=32 2>/dev/null && cp /mnt/x /mnt/y && cmp /mnt/x /mnt/y && wc -c < /mnt/y")).Trim());
    }

    /// <summary>Pages past 4 GiB hold what the guest wrote there: 4.25 GiB of tmpfs in a 5 GiB
    /// machine, then a checksum of the first and the last copy.</summary>
    [Fact]
    public async Task PagesPast4GiBKeepTheirData()
    {
        using var m = new Machine(new MachineConfig { MemoryBytes = 5UL << 30, Jit = GuestJit.BasicBlock, ExecTimeout = Timeout });
        _ = m.RunAsync();
        string sums = await ShAsync(m, "mkdir -p /t && mount -t tmpfs -o size=4500m t /t && dd if=/dev/urandom of=/t/a bs=1M count=256 2>/dev/null"
            + " && i=0; while [ $i -lt 16 ]; do i=$((i+1)); cat /t/a > /t/b$i; done; md5sum /t/a /t/b1 /t/b16 | cut -d' ' -f1 | sort -u | wc -l");
        Assert.Equal("1", sums.Trim());
    }

    [Fact]
    public void MoreThanTheKernelsMaximumIsRefused() =>
        Assert.ThrowsAny<ArgumentException>(() => new Machine(new MachineConfig { MemoryBytes = 65UL << 30 }).Dispose());
}
