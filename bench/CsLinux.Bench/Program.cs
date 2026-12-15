// The guest's speed on go-linux's BenchmarkGuest scripts (guest_bench_test.go), each run in one
// machine until its time per run settles, as Go's b.Loop does: compiled code is warm by then.
// It prints the median time of the runs after that (with their 10th and 90th percentiles and mean).
// Usage: CsLinux.Bench [--jit | --jit=block] [--seconds N] [name...]
// CSLINUX_BENCH_TRACE=1 prints each run on stderr: its time, and what .NET and the guest JIT compiled
// and ran during it.
using System.Diagnostics;
using CsLinux;

(string Name, string Script)[] benchmarks =
[
    ("loop", "i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done"),
    ("clock", "i=0; while [ $i -lt 20000 ]; do read -t 0 x < /proc/uptime; i=$((i+1)); done"),
    ("spawn", "i=0; while [ $i -lt 300 ]; do /bin/true; i=$((i+1)); done"),
    ("file", "dd if=/dev/zero of=/tmp/f bs=64k count=512 2>/dev/null; cat /tmp/f > /dev/null; rm /tmp/f"),
    ("sort", "seq 100000 | sort -r > /dev/null"),
    ("sha256", "dd if=/dev/zero bs=64k count=256 2>/dev/null | sha256sum > /dev/null"),
];

var jit = GuestJit.None;
// CSLINUX_BENCH_TRACE=1: each run's time and the methods .NET compiled during it, on stderr.
bool trace = Environment.GetEnvironmentVariable("CSLINUX_BENCH_TRACE") == "1";
double seconds = 3;
var only = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--jit" or "--jit=region": jit = GuestJit.Region; break;
        case "--jit=block": jit = GuestJit.BasicBlock; break;
        case "--seconds": seconds = double.Parse(args[++i]); break;
        default: only.Add(args[i]); break;
    }
}

using var m = new Machine(new MachineConfig { Jit = jit });
_ = m.RunAsync();
foreach (var (name, script) in benchmarks)
{
    if (only.Count > 0 && !only.Contains(name)) continue;
    int run = 0;
    async Task<TimeSpan> RunOnce()
    {
        long methods = System.Runtime.JitInfo.GetCompiledMethodCount();
        var js = m.JitStats;
        var sw = Stopwatch.StartNew();
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script));
        if (r.ExitCode != 0) throw new InvalidOperationException($"{name}: exit {r.ExitCode}: {r.Stderr}");
        var t = sw.Elapsed;
        if (trace) Console.Error.WriteLine($"{name} {++run} {t.TotalMilliseconds:F1} ms, at {Stopwatch.GetTimestamp()}, {System.Runtime.JitInfo.GetCompiledMethodCount() - methods} methods, {m.JitStats.Compiled - js.Compiled} compiles, native {(m.JitStats.NativeInstructions - js.NativeInstructions) / 1000}k interpreted {(m.JitStats.InterpretedInstructions - js.InterpretedInstructions) / 1000}k instructions");
        return t;
    }
    var first = await RunOnce();
    // Warm up until the runs stop getting faster: .NET recompiles the kernel's and the emulator's
    // hot methods in tiers for many seconds (spawn's first runs take three times its last). Settled:
    // the best run of the last few (at least 3, and 3 seconds' worth) is no better than the best
    // before them, or a minute has gone.
    var warm = new List<double> { first.TotalMilliseconds };
    var warming = Stopwatch.StartNew();
    while (warming.Elapsed.TotalSeconds < 60)
    {
        warm.Add((await RunOnce()).TotalMilliseconds);
        int recent = 0;
        for (double ms = 0; recent < warm.Count - 1 && (recent < 3 || ms < 3000); recent++) ms += warm[^(recent + 1)];
        if (recent == warm.Count - 1) continue;
        double best = warm.Take(warm.Count - recent).Min(), now = warm.TakeLast(recent).Min();
        if (now > best * 0.97) break;
    }
    var before = m.JitStats;
    var jitTime = System.Runtime.JitInfo.GetCompilationTime();
    int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
    var total = TimeSpan.Zero;
    var runs = new List<double>();
    while (runs.Count < 3 || total.TotalSeconds < seconds)
    {
        var t = await RunOnce();
        total += t;
        runs.Add(t.TotalMilliseconds);
    }
    int n = runs.Count;
    runs.Sort();
    // The median: this machine's runs vary a lot (other load), and a few slow ones move the mean.
    double median = n % 2 == 1 ? runs[n / 2] : (runs[n / 2 - 1] + runs[n / 2]) / 2;
    // The spread: on a shared host, memory latency can change twofold for tens of seconds (another
    // tenant's load), and compiled code, which waits on memory more than the interpreter, with it.
    double p10 = runs[(int)(0.1 * (n - 1))], p90 = runs[(int)Math.Ceiling(0.9 * (n - 1))];
    var after = m.JitStats;
    Console.WriteLine($"{name,-8} {median,10:F1} ms/op  (median; p10 {p10:F1}, p90 {p90:F1}, mean {total.TotalMilliseconds / n:F1} ms, first {first.TotalMilliseconds:F0} ms, {warm.Count} warm-up and {n} runs{(after.Enabled ? $", {(after.Compiled - before.Compiled) / (double)n:F1} compiles/op, .NET JIT {(System.Runtime.JitInfo.GetCompilationTime() - jitTime).TotalMilliseconds / n:F0} ms/op" : "")}, GC {(GC.CollectionCount(0) - gen0) / (double)n:F1} gen0 {(GC.CollectionCount(2) - gen2) / (double)n:F2} gen2 /op)");
}
var s = m.JitStats;
if (s.Enabled) Console.WriteLine($"jit: {s} guest insns {s.GuestInstructions}, native {s.NativeInstructions}, interpreted {s.InterpretedInstructions}");
