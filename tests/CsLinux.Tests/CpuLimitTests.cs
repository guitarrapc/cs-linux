using System.Diagnostics;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The limit of a machine's processor time (<see cref="MachineConfig.CpuLimit"/>): go-linux's cpu_test.go and cpulimit_test.go.</summary>
public sealed class CpuLimitTests
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    internal static async Task<string> OutputAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    private static long Ns(double ms) => (long)(ms * 1e6);
    private static long At(long start, double ms) => start + (long)(ms * Stopwatch.Frequency / 1000);

    /// <summary>What was used is owed by the limit, and an allowance not used is kept for 100 ms at most.</summary>
    [Fact]
    public void TimeUsedIsMadeUpFor()
    {
        long start = Stopwatch.GetTimestamp();
        var half = new CpuTimeLimit(0.5, start);
        Assert.Equal(0, half.Use(At(start, 0), 0));
        // 50 ms at half a processor are the 100 ms kept.
        Assert.InRange(half.Use(At(start, 0), Ns(50)), 0, 1000);
        Assert.InRange(half.Use(At(start, 0), Ns(10)), Ns(19.9), Ns(20.1));
        Assert.InRange(half.Use(At(start, 5), 0), Ns(14.9), Ns(15.1));
        Assert.Equal(0, half.Use(At(start, 21), 0));
        // A second later only 100 ms of it are kept.
        Assert.InRange(half.Use(At(start, 1021), Ns(60)), Ns(19.9), Ns(20.1));
        var two = new CpuTimeLimit(2, start);
        Assert.InRange(two.Use(At(start, 0), Ns(300)), Ns(49.9), Ns(50.1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Machine.MinCpuLimit / 2)]
    [InlineData(Machine.MaxCpus + 0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void LimitsOutOfRangeAreRefused(double limit) =>
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { CpuLimit = limit }));

    [Fact]
    public void DeterministicRunsHaveNoLimit() =>
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { CpuLimit = 0.5, Deterministic = true }));

    /// <summary>As many CPUs as the machine has is no limit.</summary>
    [Fact]
    public void ALimitOfEveryCpuIsNone()
    {
        Assert.Null(CpuTimeLimit.For(null, 1));
        Assert.Null(CpuTimeLimit.For(1, 1));
        Assert.Null(CpuTimeLimit.For(2, 1));
        Assert.NotNull(CpuTimeLimit.For(1.5, 2));
    }

    /// <summary>A machine that owes time still takes its interrupts: input reaches it, its timers run, and it stops.</summary>
    [Fact]
    public async Task AStoppedMachineTakesInterrupts()
    {
        using var m = new Machine(new MachineConfig { Cpus = 2, CpuLimit = 0.3, ExecTimeout = Timeout });
        var run = m.RunAsync();
        await OutputAsync(m, "(while :; do :; done) & (while :; do :; done) & echo busy");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 3; i++) Assert.Equal("yes\n", await OutputAsync(m, "sleep 0.1; echo yes"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"{watch.Elapsed}");
        watch.Restart();
        m.Dispose();
        await run;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"disposed in {watch.Elapsed}");
    }

    /// <summary>A restored machine has its snapshot's processors and a limit of its own.</summary>
    [Fact]
    public async Task ARestoredMachineHasALimitOfItsOwn()
    {
        MachineSnapshot snapshot;
        using (var m = new Machine(new MachineConfig { Cpus = 2, CpuLimit = 1.5, Sandbox = MachineSandbox.None, ExecTimeout = Timeout }))
        {
            _ = m.RunAsync();
            await OutputAsync(m, "true");
            snapshot = await m.SnapshotAsync();
        }
        foreach (double? limit in new double?[] { null, 0.5, 4 })
        {
            using var m = Machine.Restore(snapshot, new MachineConfig { CpuLimit = limit, Sandbox = MachineSandbox.None, ExecTimeout = Timeout });
            Assert.Equal(limit == 0.5, m.CpuLimit != null);
            _ = m.RunAsync();
            Assert.Equal("2\n", await OutputAsync(m, "i=0; while [ $(nproc) != 2 ] && [ $i -lt 100 ]; do sleep 0.1; i=$((i+1)); done; nproc"));
        }
    }
}

/// <summary>
/// What a limit leaves of a host's processors, beside a machine without one. No other test runs
/// meanwhile: a host with more to run than it has processors slows the machine without a limit to
/// what the limit gives the other.
/// </summary>
[Collection(nameof(CpuLimitShareTests))]
public sealed class CpuLimitShareTests
{
    /// <summary>
    /// A busy process for each CPU gets as much done as the limit gives it, on every engine: rounds of a
    /// loop in seconds of the guest's clock, beside a machine without a limit.
    /// </summary>
    [Theory]
    [InlineData(1, 0.25, GuestJit.BasicBlock, MachineSandbox.None)]
    [InlineData(1, 0.25, GuestJit.None, MachineSandbox.None)]
    [InlineData(2, 0.5, GuestJit.BasicBlock, MachineSandbox.None)]
    [InlineData(1, 0.25, GuestJit.BasicBlock, MachineSandbox.Process)]
    public async Task ABusyMachineKeepsToItsLimit(int cpus, double limit, GuestJit jit, MachineSandbox sandbox)
    {
        if (sandbox == MachineSandbox.Process && !OperatingSystem.IsLinux()) return;
        using var m = new Machine(new MachineConfig { Cpus = cpus, CpuLimit = limit, Jit = jit, Sandbox = sandbox, ExecTimeout = CpuLimitTests.Timeout });
        _ = m.RunAsync();
        const string Loop = "n=0; e=$(($(date +%s) + 3)); while [ $(date +%s) -lt $e ]; do i=0; while [ $i -lt 500 ]; do i=$((i+1)); done; n=$((n+1)); done; echo $n";
        string run = string.Concat(Enumerable.Repeat($"( {Loop} ) & ", cpus)) + "wait";
        using var free = new Machine(new MachineConfig { Cpus = cpus, Jit = jit, Sandbox = sandbox, ExecTimeout = CpuLimitTests.Timeout });
        _ = free.RunAsync();
        await CpuLimitTests.OutputAsync(m, run); // what is new is translated
        await CpuLimitTests.OutputAsync(free, run);
        string seen = "";
        for (int i = 0; i < 5; i++)
        {
            long limited = Sum(await CpuLimitTests.OutputAsync(m, run));
            long all = Sum(await CpuLimitTests.OutputAsync(free, run));
            seen += $"{limited} of {all} rounds; ";
            // More than one try: what else the host runs may slow either. A limit that does nothing gives nearly all, each time.
            if (limited > 0 && limited < 0.7 * all) return;
        }
        Assert.Fail(seen);
    }

    private static long Sum(string lines) => lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(long.Parse);
}

[CollectionDefinition(nameof(CpuLimitShareTests), DisableParallelization = true)]
public sealed class CpuLimitShareCollection;
