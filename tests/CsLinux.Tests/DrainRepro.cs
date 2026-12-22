using System.Diagnostics;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// Hunts for the terminal-output-drain-at-exit loss in a REAL, unmodified guest: a program on a
/// pty whose last write comes right before it exits can lose that last line (kwtty sends EXIT once
/// DRAIN_MS has passed since the child was reaped, without waiting for the pty's final bytes). The
/// loss showed up in CI when many machines ran at once, so this runs the two-line program (the
/// shape of ImageMachineTests.ProgramOnATerminal) in several concurrent loops to recreate that
/// contention. Reading stdout to EOF only ends at the EXIT frame, so a run that reaches EOF with
/// the final line missing proves kwtty sent EXIT before (without) that line.
///
/// Skipped unless CSLINUX_DRAIN_REPRO is set, so it never runs in normal CI. Evidence-gathering
/// only; this file is not meant to merge.
/// </summary>
public class DrainRepro
{
    [Fact]
    public async Task HuntForTheLostTail()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_DRAIN_REPRO") is null) return;
        int budgetSeconds = Env("CSLINUX_DRAIN_SECONDS", 1500);
        int concurrency = Env("CSLINUX_DRAIN_CONCURRENCY", Math.Max(2, Environment.ProcessorCount * 2));
        int burners = Env("CSLINUX_DRAIN_BURN", 0);

        static int Env(string name, int dflt) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : dflt;

        var burn = true;
        var load = new List<Task>();
        for (int c = 0; c < burners; c++)
            load.Add(Task.Run(() => { long x = 0; while (Volatile.Read(ref burn)) x = unchecked(x * 1103515245 + 12345); }));

        long ran = 0, losses = 0, errors = 0;
        string? firstLoss = null;
        var deadline = Stopwatch.StartNew();

        async Task Worker()
        {
            while (deadline.Elapsed.TotalSeconds < budgetSeconds)
            {
                try
                {
                    using var vm = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(90) });
                    _ = vm.RunAsync();
                    await using var p = await vm.StartProcessAsync(
                        new GuestCommand("sh", "-c", "[ -t 1 ] && echo \"a terminal of $(stty size)\"; echo to stderr >&2")
                        { Terminal = new GuestTerminal(40, 132, "vt100") });
                    string got = await new StreamReader(p.Stdout).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2));
                    var st = await p.Exited.WaitAsync(TimeSpan.FromMinutes(2));
                    Interlocked.Increment(ref ran);
                    // The program always writes "to stderr\r\n" last and exits 0; losing it is the bug.
                    if (st.ExitCode == 0 && !got.EndsWith("to stderr\r\n", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref losses);
                        Interlocked.CompareExchange(ref firstLoss,
                            $"exit={st.ExitCode} got={System.Text.Json.JsonSerializer.Serialize(got)}", null);
                    }
                }
                catch (Exception)
                {
                    // A starved VM that cannot boot or start the process is noise, not the loss we hunt.
                    Interlocked.Increment(ref errors);
                }
            }
        }

        try
        {
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(Worker)));
        }
        finally
        {
            Volatile.Write(ref burn, false);
            await Task.WhenAll(load);
        }

        Console.WriteLine($"[drain-repro] concurrency={concurrency} burners={burners} ran={Interlocked.Read(ref ran)} losses={Interlocked.Read(ref losses)} errors={Interlocked.Read(ref errors)}");
        Assert.True(Interlocked.Read(ref losses) == 0,
            $"TAIL LOST in {Interlocked.Read(ref losses)} of {Interlocked.Read(ref ran)} clean runs (reading to EOF ends at the EXIT frame, so the final line was never sent). First loss:\n{firstLoss}");
    }
}
