using System.Diagnostics;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// Hunts for the terminal-output-drain-at-exit loss in a REAL, unmodified guest: a program on a
/// pty whose last write comes right before it exits can lose that last line (the kwtty session
/// service sends EXIT once DRAIN_MS has passed since the child was reaped, without waiting for the
/// pty's final bytes). The loss only shows under load, so this runs the two-line program (the same
/// shape as ImageMachineTests.ProgramOnATerminal) many times under host CPU pressure. When it
/// catches a loss it reports the exact frame sequence the host received, which shows whether the
/// final line ever arrived as a DATA frame before the EXIT frame — i.e. whether kwtty dropped it.
///
/// Skipped unless CSLINUX_DRAIN_REPRO is set, so it never runs in normal CI. Evidence-gathering
/// only; this file is not meant to merge.
/// </summary>
public class DrainRepro
{
    private const byte FrameData = 2, FrameExit = 4, FrameStderr = 8;

    [Fact]
    public async Task HuntForTheLostTail()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_DRAIN_REPRO") is null) return;
        int iterations = int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_DRAIN_ITERS"), out var n) ? n : 400;
        int budgetSeconds = int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_DRAIN_SECONDS"), out var s) ? s : 1500;

        // Host CPU pressure so the guest's tty flip work can lag past DRAIN_MS after the child is reaped.
        var burn = true;
        var load = new List<Task>();
        for (int c = 0; c < Environment.ProcessorCount * 2; c++)
            load.Add(Task.Run(() => { long x = 0; while (Volatile.Read(ref burn)) x = unchecked(x * 1103515245 + 12345); }));

        // Record the frames the host reads, per iteration, with timestamps.
        var frames = new List<string>();
        var sw = Stopwatch.StartNew();
        GuestProcess.FrameSeen = (type, payload) =>
        {
            string kind = type switch { FrameData => "DATA", FrameStderr => "STDERR", FrameExit => "EXIT", _ => $"T{type}" };
            string text = Encoding.UTF8.GetString(payload).Replace("\r", "\\r").Replace("\n", "\\n");
            lock (frames) frames.Add($"+{sw.ElapsedMilliseconds,6}ms {kind} len={payload.Length} {(type == FrameExit ? "" : $"\"{text}\"")}");
        };

        int losses = 0, ran = 0;
        var deadline = Stopwatch.StartNew();
        string? firstLossReport = null;
        try
        {
            for (int i = 0; i < iterations && deadline.Elapsed.TotalSeconds < budgetSeconds; i++)
            {
                lock (frames) frames.Clear();
                sw.Restart();
                using var vm = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(90) });
                _ = vm.RunAsync();
                // The exact shape of ImageMachineTests.ProgramOnATerminal's first command, on the base system.
                await using var p = await vm.StartProcessAsync(
                    new GuestCommand("sh", "-c", "[ -t 1 ] && echo \"a terminal of $(stty size)\"; echo to stderr >&2")
                    { Terminal = new GuestTerminal(40, 132, "vt100") });
                string got = await new StreamReader(p.Stdout).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
                _ = await p.Exited.WaitAsync(TimeSpan.FromMinutes(1));
                ran++;
                if (!got.EndsWith("to stderr\r\n", StringComparison.Ordinal))
                {
                    losses++;
                    string report;
                    lock (frames) report = string.Join("\n", frames);
                    firstLossReport ??= $"iteration {i}: got {System.Text.Json.JsonSerializer.Serialize(got)}\nframes the host received:\n{report}";
                }
            }
        }
        finally
        {
            GuestProcess.FrameSeen = null;
            Volatile.Write(ref burn, false);
            await Task.WhenAll(load);
        }

        Assert.True(losses == 0, $"TAIL LOST in {losses} of {ran} runs. The frame log of the first loss shows whether the final line ever arrived before EXIT:\n\n{firstLossReport}");
        // A pass still prints how many ran, so the CI log records the attempt.
        Console.WriteLine($"[drain-repro] {ran} runs, 0 losses.");
    }
}
