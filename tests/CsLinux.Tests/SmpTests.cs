using Xunit;

namespace CsLinux.Tests;

/// <summary>Machines of several CPUs (the SMP kernel, <see cref="MachineConfig.Cpus"/>).</summary>
public sealed class SmpTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>The kernel brings up the other CPUs once boot first idles: waits for them.</summary>
    private static async Task WaitForCpusAsync(Machine m, int n)
    {
        await ShAsync(m, $"i=0; while [ \"$(nproc)\" != {n} ] && [ $i -lt 200 ]; do sleep 0.1; i=$((i+1)); done; [ \"$(nproc)\" = {n} ]");
    }

    [Fact]
    public async Task EveryCpuComesUpAndRunsGuestCode()
    {
        using var m = new Machine(new MachineConfig { Cpus = 4, ExecTimeout = Timeout });
        Assert.Equal(4, m.Cpus);
        _ = m.RunAsync();
        await WaitForCpusAsync(m, 4);
        Assert.Equal("0-3\n", await ShAsync(m, "cat /sys/devices/system/cpu/online"));
        // Four busy processes, then each CPU has run user code.
        string stat = await ShAsync(m,
            "for i in 1 2 3 4; do (i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done) & done; wait; grep '^cpu[0-9]' /proc/stat");
        var lines = stat.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        foreach (var line in lines)
        {
            long user = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            Assert.True(user > 0, $"no user time on {line}");
        }
    }

    [Fact]
    public async Task EveryCpuRunsTranslatedCode()
    {
        // Guest/smp (from smp.c): four processes on a shared page count with exclusives and LSE
        // atomics, pass messages with store-release and load-acquire, and one rewrites code
        // (IC IVAU) that another runs: without the other CPUs' code changes the runner never sees
        // the last version and the run times out.
        var config = new MachineConfig { Cpus = 4, Jit = GuestJit.BasicBlock, ExecTimeout = Timeout };
        config.Mounts.Add(new Mount(Path.Combine(AppContext.BaseDirectory, "Guest"), "/g", readOnly: true));
        using var m = new Machine(config);
        _ = m.RunAsync();
        await WaitForCpusAsync(m, 4);
        Assert.Equal("200000 200000 0 0\n200000 200000 0 0\n", await ShAsync(m, "/g/smp; /g/smp"));
        Assert.Equal("4\n4\n4\n4\n", await ShAsync(m,
            "for i in 1 2 3 4; do (i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo 4) & done; wait"));
        var stats = m.JitStats;
        Assert.True(stats.Enabled);
        Assert.True(stats.NativeInstructions > stats.InterpretedInstructions, $"{stats}");
    }

    [Fact]
    public async Task ProcessesOnSeveralCpusShareMemoryAndFiles()
    {
        using var m = new Machine(new MachineConfig { Cpus = 2, ExecTimeout = Timeout });
        _ = m.RunAsync();
        await WaitForCpusAsync(m, 2);
        // Pipes, signals and files between processes the scheduler spreads over the CPUs.
        string got = await ShAsync(m,
            "seq 1 20000 | while read n; do echo $((n * 2)); done | tail -n 1; " +
            "for i in $(seq 1 8); do (echo $i > /tmp/f$i) & done; wait; cat /tmp/f* | sort -n | tr '\\n' ' '");
        Assert.Equal("40000\n1 2 3 4 5 6 7 8 ", got);
    }

    [Fact]
    public async Task AMachineOfSeveralCpusStopsCleanly()
    {
        for (int i = 0; i < 2; i++)
        {
            var m = new Machine(new MachineConfig { Cpus = 2, ExecTimeout = Timeout });
            var run = m.RunAsync();
            await WaitForCpusAsync(m, 2);
            await ShAsync(m, "(while :; do :; done) & sleep 0.2");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            m.Dispose();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Dispose took {watch.Elapsed}");
            var exit = await run.WaitAsync(Timeout);
            Assert.Equal(ExitKind.Stopped, exit.Kind);
        }
    }

    [Fact]
    public async Task PowerOffEndsAMachineOfSeveralCpus()
    {
        using var m = new Machine(new MachineConfig { Cpus = 2, ExecTimeout = Timeout });
        var run = m.RunAsync();
        await WaitForCpusAsync(m, 2);
        using var cts = new CancellationTokenSource(Timeout);
        _ = m.ExecAsync(new GuestCommand("poweroff", "-f"), cts.Token);
        var exit = await run.WaitAsync(Timeout);
        Assert.Equal(ExitKind.Halt, exit.Kind);
    }

    [Fact]
    public void CpusAreOneToMaxCpus()
    {
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Cpus = 0 }));
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Cpus = Machine.MaxCpus + 1 }));
    }
}
