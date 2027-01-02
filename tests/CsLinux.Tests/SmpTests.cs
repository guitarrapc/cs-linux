using System.Diagnostics;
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
    private static async Task WaitForCpusAsync(Machine m, int n, Task<MachineExit>? run = null)
    {
        try
        {
            await ShAsync(m, $"i=0; while [ \"$(nproc)\" != {n} ] && [ $i -lt 200 ]; do sleep 0.1; i=$((i+1)); done; [ \"$(nproc)\" = {n} ]");
        }
        catch (Exception e) when (run is { IsCompleted: true })
        {
            // The machine's run ended first: say how, not only that the command was cancelled.
            throw new InvalidOperationException($"the machine's run ended: {(run.IsFaulted ? run.Exception!.InnerException : run.Result)}", e);
        }
    }

    [Fact]
    public async Task EveryCpuComesUpAndRunsGuestCode()
    {
        using var m = new Machine(new MachineConfig { Cpus = 4, ExecTimeout = Timeout });
        Assert.Equal(4, m.Cpus);
        _ = m.RunAsync();
        await WaitForCpusAsync(m, 4);
        Assert.Equal("0-3\n", await ShAsync(m, "cat /sys/devices/system/cpu/online"));
        // Four busy processes until each CPU has run user code. Not a fixed amount of work: a fast
        // host does it before the kernel has moved a process to the last CPU, or sampled one there.
        string stat = await ShAsync(m,
            "for i in 1 2 3 4; do (while :; do :; done) & p=\"$p $!\"; done; i=0; "
            + "while [ $(grep -c '^cpu[0-9]* [1-9]' /proc/stat) -lt 4 ] && [ $i -lt 100 ]; do sleep 0.1; i=$((i+1)); done; kill $p; grep '^cpu[0-9]' /proc/stat");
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
        var run = m.RunAsync();
        await WaitForCpusAsync(m, 4, run);
        Assert.Equal("200000 200000 0 0\n200000 200000 0 0\n", await ShAsync(m, "/g/smp; /g/smp"));
        Assert.Equal("4\n4\n4\n4\n", await ShAsync(m,
            "for i in 1 2 3 4; do (i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo 4) & done; wait"));
        if (m.Direct != null) return; // CSLINUX_DIRECT=1: the processor runs it, nothing is translated.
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

    private static MachineSnapshot RoundTrip(MachineSnapshot snapshot)
    {
        var buffer = new MemoryStream();
        snapshot.WriteTo(buffer);
        buffer.Position = 0;
        return MachineSnapshot.Read(buffer);
    }

    [Theory]
    [InlineData(GuestJit.None)]
    [InlineData(GuestJit.BasicBlock)]
    public async Task AMachineOfSeveralCpusIsSavedAndRestored(GuestJit jit)
    {
        MachineSnapshot snapshot;
        using (var m = new Machine(new MachineConfig { Cpus = 4, Jit = jit, ExecTimeout = Timeout }))
        {
            var run = m.RunAsync();
            await WaitForCpusAsync(m, 4, run);
            // A process per CPU that runs through the snapshot (its count replaced whole, so a read never sees it half written), and one that sleeps.
            await ShAsync(m, "echo saved > /tmp/note; " +
                "for i in 1 2 3 4; do (n=0; while :; do n=$((n+1)); [ $((n % 200)) = 0 ] && echo $n > /tmp/s$i && mv /tmp/s$i /tmp/spin$i; done) >/dev/null 2>&1 & done; " +
                "(while :; do echo x >> /tmp/ticks; sleep 1; done) >/dev/null 2>&1 & " +
                "until [ -f /tmp/spin1 ] && [ -f /tmp/spin2 ] && [ -f /tmp/spin3 ] && [ -f /tmp/spin4 ]; do sleep 0.1; done");
            snapshot = RoundTrip(await m.SnapshotAsync());
            Assert.Equal(4, snapshot.Cpus);
            Assert.True((ulong)snapshot.StoredBytes < snapshot.MemoryBytes);
            await ShAsync(m, "echo later > /tmp/note");
        }

        for (int i = 0; i < 2; i++)
        {
            // A config left at one CPU takes the snapshot's.
            using var r = Machine.Restore(snapshot, new MachineConfig { Jit = jit, ExecTimeout = Timeout });
            Assert.Equal(4, r.Cpus);
            _ = r.RunAsync();
            Assert.Equal("saved\n", await ShAsync(r, "cat /tmp/note"));
            Assert.Equal("4\n0-3\n", await ShAsync(r, "nproc; cat /sys/devices/system/cpu/online"));
            int ticks = (await ShAsync(r, "cat /tmp/ticks")).Length;
            string before = await ShAsync(r, "cat /tmp/spin1 /tmp/spin2 /tmp/spin3 /tmp/spin4");
            await ShAsync(r, $"echo mine-{i} > /tmp/note; sleep 2");
            Assert.Equal($"mine-{i}\n", await ShAsync(r, "cat /tmp/note"));
            // The processes of the saved machine run on, on every CPU, and so does the one that sleeps. On a busy host
            // each may take seconds to come round; one on a CPU that stopped, or whose timer was lost, never does.
            var was = before.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var t = Stopwatch.StartNew(); ; await Task.Delay(100))
            {
                int now = (await ShAsync(r, "cat /tmp/ticks")).Length;
                var after = (await ShAsync(r, "cat /tmp/spin1 /tmp/spin2 /tmp/spin3 /tmp/spin4")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (now > ticks && Enumerable.Range(0, 4).All(p => long.Parse(after[p]) > long.Parse(was[p]))) break;
                if (t.Elapsed > TimeSpan.FromMinutes(1))
                    Assert.Fail($"not all go on: spinners {string.Join(' ', was)} -> {string.Join(' ', after)}, ticks {ticks} -> {now}\n{await ShAsync(r, "ps -o pid,stat,args; cat /proc/uptime")}");
            }
            string stat = await ShAsync(r,
                "for i in 1 2 3 4; do (i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done) & done; wait; grep '^cpu[0-9]' /proc/stat");
            Assert.Equal(4, stat.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            // A restored machine of several CPUs is saved again.
            var again = await r.SnapshotAsync();
            Assert.Equal(4, again.Cpus);
        }
    }

    [Fact]
    public async Task ARestoreKeepsTheSnapshotsCpus()
    {
        using var m = new Machine(new MachineConfig { Cpus = 2, ExecTimeout = Timeout });
        _ = m.RunAsync();
        await WaitForCpusAsync(m, 2);
        var snapshot = await m.SnapshotAsync();
        Assert.Throws<ArgumentException>(() => Machine.Restore(snapshot, new MachineConfig { Cpus = 4 }));
        var config = new MachineConfig { Cpus = 2, ExecTimeout = Timeout };
        using var r = Machine.Restore(snapshot, config);
        Assert.Equal(2, r.Cpus);
        _ = r.RunAsync();
        Assert.Equal("2\n", await ShAsync(r, "nproc"));
    }

    [Fact]
    public void CpusAreOneToMaxCpus()
    {
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Cpus = 0 }));
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Cpus = Machine.MaxCpus + 1 }));
    }
}
