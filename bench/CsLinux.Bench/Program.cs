// The guest's speed on go-linux's BenchmarkGuest scripts (guest_bench_test.go), each run in one
// machine until its time per run settles, as Go's b.Loop does: compiled code is warm by then.
// Usage: CsLinux.Bench [--jit] [--seconds N] [name...]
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
    async Task<TimeSpan> RunOnce()
    {
        var sw = Stopwatch.StartNew();
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script));
        if (r.ExitCode != 0) throw new InvalidOperationException($"{name}: exit {r.ExitCode}: {r.Stderr}");
        return sw.Elapsed;
    }
    var first = await RunOnce();
    // Warm up until a run is no faster than the one before (the JIT has compiled what it will).
    var last = first;
    for (int w = 0; w < 20; w++)
    {
        var t = await RunOnce();
        bool settled = t.TotalMilliseconds > last.TotalMilliseconds * 0.95;
        last = t;
        if (settled) break;
    }
    var before = m.JitStats;
    var jitTime = System.Runtime.JitInfo.GetCompilationTime();
    int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
    var total = TimeSpan.Zero;
    int n = 0;
    while (n < 3 || total.TotalSeconds < seconds)
    {
        total += await RunOnce();
        n++;
    }
    var after = m.JitStats;
    Console.WriteLine($"{name,-8} {total.TotalMilliseconds / n,10:F1} ms/op  (first {first.TotalMilliseconds:F0} ms, {n} runs{(after.Enabled ? $", {(after.Compiled - before.Compiled) / (double)n:F1} compiles/op, .NET JIT {(System.Runtime.JitInfo.GetCompilationTime() - jitTime).TotalMilliseconds / n:F0} ms/op" : "")}, GC {(GC.CollectionCount(0) - gen0) / (double)n:F1} gen0 {(GC.CollectionCount(2) - gen2) / (double)n:F2} gen2 /op)");
}
var s = m.JitStats;
if (s.Enabled) Console.WriteLine($"jit: {s} guest insns {s.GuestInstructions}, native {s.NativeInstructions}, interpreted {s.InterpretedInstructions}");
