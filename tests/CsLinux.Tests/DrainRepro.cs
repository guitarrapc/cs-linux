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
    // EXPERIMENT ONLY (do NOT merge): dump the base initramfs cs-linux ships so a modified
    // kwbox can be swapped in and fed back via MachineConfig.Initrd.
    [Fact]
    public void DumpInitrd()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_DUMP_INITRD") is not { } path || path.Length == 0)
            return;
        File.WriteAllBytes(path, LinuxWasm2Cs.KernelBundle.Initrd);
    }

    // EXPERIMENT ONLY: confirm the guest kernel console (printk) reaches MachineConfig.Console,
    // so a kernel pr_warn trace can reach the host.
    [Fact]
    public async Task ProbeConsole()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_PROBE_CONSOLE") is null) return;
        var console = new MemoryStream();
        using var vm = new Machine(new MachineConfig { Console = console, Cmdline = "loglevel=8 ignore_loglevel" });
        _ = vm.RunAsync();
        await using (var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "echo hi")))
            await new StreamReader(p.Stdout).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        var text = System.Text.Encoding.UTF8.GetString(console.ToArray());
        File.WriteAllText("/tmp/console-probe.txt", $"captured {text.Length} bytes:\n{text}");
    }

    [Fact]
    public async Task HuntForTheLostTail()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_DRAIN_REPRO") is null) return;
        int budgetSeconds = Env("CSLINUX_DRAIN_SECONDS", 1500);
        int concurrency = Env("CSLINUX_DRAIN_CONCURRENCY", Math.Max(2, Environment.ProcessorCount * 2));
        int burners = Env("CSLINUX_DRAIN_BURN", 0);

        static int Env(string name, int dflt) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : dflt;

        // EXPERIMENT ONLY: swap in a custom initramfs (e.g. a kwbox built with a raised DRAIN_MS).
        byte[]? initrd = Environment.GetEnvironmentVariable("CSLINUX_DRAIN_INITRD") is { Length: > 0 } ip
            ? File.ReadAllBytes(ip) : null;
        // EXPERIMENT ONLY: --jit split and boot-template on/off to localize the race.
        var jit = Environment.GetEnvironmentVariable("CSLINUX_DRAIN_JIT")?.ToLowerInvariant() switch
        {
            "region" => GuestJit.Region,
            "block" or "basicblock" => GuestJit.BasicBlock,
            _ => GuestJit.None,
        };
        bool bootTemplate = Environment.GetEnvironmentVariable("CSLINUX_DRAIN_NOTEMPLATE") is not { Length: > 0 };
        // EXPERIMENT ONLY: cpus>1 selects the SMP kernel, which (unlike the UP kernel) is translated
        // with --ordered-memory. If the loss vanishes on SMP, the UP kernel's missing memory ordering
        // under cs-linux's multi-host-thread execution is the cause.
        int cpus = Env("CSLINUX_DRAIN_CPUS", 1);
        Console.WriteLine($"[drain-repro] jit={jit} bootTemplate={bootTemplate} initrd={(initrd is null ? "default" : "custom")} cpus={cpus}");

        var burn = true;
        var load = new List<Task>();
        for (int c = 0; c < burners; c++)
            load.Add(Task.Run(() => { long x = 0; while (Volatile.Read(ref burn)) x = unchecked(x * 1103515245 + 12345); }));

        long ran = 0, losses = 0, errors = 0;
        string? firstLoss = null;
        // DIAG: an instrumented kwbox appends "[[KWDIAG cond=... reap_ms=... ...]]" to stdout at
        // EXIT; tally the end-of-drain condition over all runs and keep the losing runs' lines.
        var condCounts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var lossDiags = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var deadline = Stopwatch.StartNew();

        async Task Worker()
        {
            while (deadline.Elapsed.TotalSeconds < budgetSeconds)
            {
                try
                {
                    using var vm = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(90), Initrd = initrd, Jit = jit, BootTemplate = bootTemplate, Cpus = cpus });
                    _ = vm.RunAsync();
                    await using var p = await vm.StartProcessAsync(
                        new GuestCommand("sh", "-c", "[ -t 1 ] && echo \"a terminal of $(stty size)\"; echo to stderr >&2")
                        { Terminal = new GuestTerminal(40, 132, "vt100") });
                    string got = await new StreamReader(p.Stdout).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2));
                    var st = await p.Exited.WaitAsync(TimeSpan.FromMinutes(2));
                    Interlocked.Increment(ref ran);
                    // Split off the KWDIAG marker (instrumented build only) before judging the tail.
                    string diag = "";
                    int di = got.IndexOf("\n[[KWDIAG", StringComparison.Ordinal);
                    if (di >= 0) { diag = got[(di + 1)..].TrimEnd('\r', '\n'); got = got[..di]; }
                    if (diag.Length > 0)
                    {
                        int c0 = diag.IndexOf("cond=", StringComparison.Ordinal);
                        int c1 = c0 >= 0 ? diag.IndexOf(' ', c0) : -1;
                        string cond = c0 >= 0 && c1 > c0 ? diag[(c0 + 5)..c1] : "?";
                        condCounts.AddOrUpdate(cond, 1, (_, n) => n + 1);
                    }
                    // The program always writes "to stderr\r\n" last and exits 0; losing it is the bug.
                    if (st.ExitCode == 0 && !got.EndsWith("to stderr\r\n", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref losses);
                        lossDiags.Enqueue(diag.Length > 0 ? diag : $"(no diag) got={System.Text.Json.JsonSerializer.Serialize(got)}");
                        Interlocked.CompareExchange(ref firstLoss,
                            $"exit={st.ExitCode} got={System.Text.Json.JsonSerializer.Serialize(got)} diag={diag}", null);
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

        string condSummary = string.Join(", ", condCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}"));
        string lossSummary = string.Join("\n  ", lossDiags.Take(40));
        Console.WriteLine($"[drain-repro] concurrency={concurrency} burners={burners} ran={Interlocked.Read(ref ran)} losses={Interlocked.Read(ref losses)} errors={Interlocked.Read(ref errors)} conds[{condSummary}]");
        if (Environment.GetEnvironmentVariable("CSLINUX_DRAIN_SUMMARY") is { Length: > 0 } sf)
            File.AppendAllText(sf, $"concurrency={concurrency} burners={burners} ran={Interlocked.Read(ref ran)} losses={Interlocked.Read(ref losses)} errors={Interlocked.Read(ref errors)} conds[{condSummary}]\n");
        Assert.True(Interlocked.Read(ref losses) == 0,
            $"TAIL LOST in {Interlocked.Read(ref losses)} of {Interlocked.Read(ref ran)} clean runs. conds[{condSummary}]\nloss diagnostics:\n  {lossSummary}");
    }
}
