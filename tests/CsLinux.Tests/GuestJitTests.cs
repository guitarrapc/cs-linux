using System.Diagnostics;
using CsLinux.Jit;
using Xunit;
using Xunit.Abstractions;

namespace CsLinux.Tests;

public sealed class GuestJitTests(ITestOutputHelper output)
{
    /// <summary>Programs whose output depends only on themselves (go-linux's guestWorkloads).</summary>
    private static readonly (string Name, string Script)[] s_workloads =
    [
        ("shell arithmetic", "i=0; s=0; while [ $i -lt 20000 ]; do s=$(( (s * 31 + i) % 1000003 )); i=$((i+1)); done; echo $s"),
        ("sort", "seq 1 30000 | awk '{ print ($1 * 7919) % 100003 }' | sort -n | md5sum"),
        ("sha256", "dd if=/dev/zero bs=64k count=64 2>/dev/null | tr '\\0' 'a' | sha256sum"),
        ("awk", "awk 'BEGIN { s = 0; for (i = 0; i < 100000; i++) { s = (s + i * i) % 2147483647; if (i % 10 == 0) x = x i % 10 } print s, length(x) }'"),
        ("gzip", "seq 1 50000 | gzip -c | gzip -dc | md5sum; seq 1 50000 | gzip -c | wc -c"),
        ("text", "seq 1 20000 | sed 's/1/one/g' | grep -c one; seq 1 5000 | tr '0-9' 'a-j' | sort -r | head -3 | od -c | md5sum"),
        ("processes", "i=0; while [ $i -lt 40 ]; do sh -c 'exit 3'; s=$((s+$?)); i=$((i+1)); done; echo $s"),
        ("files", "mkdir -p /tmp/d && i=0; while [ $i -lt 200 ]; do echo $i > /tmp/d/f$i; i=$((i+1)); done; cat /tmp/d/* | sort -n | tail -1; ls /tmp/d | wc -l; rm -r /tmp/d"),
    ];

    private async Task<(List<ExecResult> Results, GuestJitStats Stats, int Installed)> RunAsync(GuestJit jit)
    {
        using var m = new Machine(new MachineConfig { Jit = jit });
        _ = m.RunAsync();
        var results = new List<ExecResult>();
        foreach (var (name, script) in s_workloads)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var sw = Stopwatch.StartNew();
            var jit0 = System.Runtime.JitInfo.GetCompilationTime();
            results.Add(await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token));
            output.WriteLine($"{name} ({jit}): {sw.Elapsed.TotalSeconds:F2}s, .NET JIT {(System.Runtime.JitInfo.GetCompilationTime() - jit0).TotalSeconds:F2}s");
        }
        return (results, m.JitStats, m.Jit.Installed);
    }

    [Fact]
    public async Task TheJitPrintsWhatTheInterpreterPrints()
    {
        var (want, off, _) = await RunAsync(GuestJit.None);
        Assert.False(off.Enabled);
        Assert.Equal(0, off.Compiled);
        for (int i = 0; i < want.Count; i++)
            Assert.True(want[i].ExitCode == 0 && want[i].Stdout != "", $"{s_workloads[i].Name}: {want[i].ExitCode} {want[i].Stderr}");

        var (got, stats, installed) = await RunAsync(GuestJit.Region);
        output.WriteLine($"{stats}, {installed} installed");
        Assert.True(stats.Enabled);
        Assert.True(stats.Compiled > 0, "the JIT compiled nothing");
        // Compiled off the guest's thread, the code goes in its slot when the region next runs.
        Assert.True(installed > 0, "no compiled code ran");
        for (int i = 0; i < want.Count; i++)
        {
            Assert.Equal(want[i].ExitCode, got[i].ExitCode);
            Assert.Equal(want[i].Stdout, got[i].Stdout);
        }
    }

    /// <summary>go-linux's TestUnknownJITIsRefused.</summary>
    [Fact]
    public void AnUnknownJitIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Machine(new MachineConfig { Jit = (GuestJit)3 }).Dispose());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Machine(new MachineConfig { Jit = (GuestJit)(-1) }).Dispose());
    }

    [Fact]
    public async Task BasicBlocksPrintWhatTheInterpreterPrints()
    {
        var (want, _, _) = await RunAsync(GuestJit.None);
        var (got, stats, _) = await RunAsync(GuestJit.BasicBlock);
        output.WriteLine($"{stats}");
        Assert.True(stats.Enabled);
        Assert.True(stats.Compiled > 0, "no block was compiled");
        Assert.True(stats.NativeInstructions > stats.InterpretedInstructions, $"{stats}");
        for (int i = 0; i < want.Count; i++)
        {
            Assert.True(want[i].ExitCode == 0 && want[i].Stdout != "", $"{s_workloads[i].Name}: {want[i].ExitCode} {want[i].Stderr}");
            Assert.Equal(want[i].ExitCode, got[i].ExitCode);
            Assert.Equal(want[i].Stdout, got[i].Stdout);
        }
    }

    [Fact]
    public async Task BasicBlocksRunLoopsOfProcesses()
    {
        // Each process starts from code translated for an earlier one; the shells' locks (exclusive
        // loads and stores) run in translated code and on kwemu.
        using var m = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock });
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c",
            "for k in 1 2 3; do sh -c 'i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo $i'; done"), cts.Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("20000\n20000\n20000\n", r.Stdout);
    }

    [Theory]
    [InlineData("atomics", "d8b5607f129ce689\n")]
    [InlineData("simd", "f4dd75c2cb76300c\n")]
    [InlineData("simd2", "229b4e7d94307c97\n")]
    [InlineData("crypto", "9f79161dc29d74d4\n")]
    [InlineData("minmax", "0836d459f488a718\n")]
    [InlineData("fpsr", "5b70db539b308e0f\n")]
    [InlineData("fpfz", "12ea5bf6a7c9076d\n")]
    [InlineData("flags", "a5e5697c693a8756\n")]
    [InlineData("tbi", "tbi ok 6000\n")]
    [InlineData("tbidata", "tbidata ok 16008\n")]
    [InlineData("fjcvtzs", "80898e86cb7e8627\n")]
    [InlineData("group", "fb7bba389a4979e6\n")]
    [InlineData("excl", "e368035954c2cb91\n")]
    [InlineData("spaces", "722d7a0163c57960\n")]
    [InlineData("smc", "3e25cf3b340a2260\n")]
    [InlineData("badpc", "badpc ok 122880\n")]
    public async Task BasicBlocksRunGuestProgramsAsTheInterpreterDoes(string program, string want)
    {
        // Guest/<program> (from <program>.c): each run's loop is hot enough to be translated, and
        // which iterations run translated depends on timing, so each run must print the same.
        string dir = Path.Combine(AppContext.BaseDirectory, "Guest");
        var outputs = new List<string>();
        foreach (var jit in new[] { GuestJit.None, GuestJit.BasicBlock })
        {
            var config = new MachineConfig { Jit = jit };
            config.Mounts.Add(new Mount(dir, "/g", readOnly: true));
            using var m = new Machine(config);
            _ = m.RunAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var r = await m.ExecAsync(new GuestCommand("sh", "-c", $"for i in 1 2 3 4; do /g/{program}; done | sort -u"), cts.Token);
            Assert.Equal(0, r.ExitCode);
            outputs.Add(r.Stdout);
        }
        Assert.Equal(want, outputs[0]);
        Assert.Equal(outputs[0], outputs[1]);
    }

    /// <summary>
    /// Reads of CNTVCT_EL0 are made in translated code (go-linux's TestCounterReads): each is later than
    /// the one before, also past a skipped instruction, around a loop and into a register kept in memory.
    /// </summary>
    [Theory]
    [InlineData(1, GuestJit.None, false)]
    [InlineData(1, GuestJit.BasicBlock, false)]
    [InlineData(2, GuestJit.BasicBlock, false)]
    [InlineData(1, GuestJit.BasicBlock, true)]
    public async Task TheCounterOnlyGrows(int cpus, GuestJit jit, bool deterministic) =>
        Assert.Equal(0UL, await CounterProgramAsync(cpus, jit, deterministic,
            // x0 counts the reads that are not greater than the one before (x2).
            r => [0xd53be040 | r, 0xeb02001f | r << 5, 0x9a808400, 0xaa0003e2 | r << 16])); // mrs xr; cmp xr, x2; csinc x0, x0, x0, hi; mov x2, xr

    /// <summary>In a deterministic run a read is the same number whether the code is translated or not.</summary>
    [Fact]
    public async Task TheCounterIsTheInterpretersInDeterministicRuns()
    {
        // x0 = the difference to the read before ^ ror(x0, 7).
        static uint[] Mix(uint r) => [0xd53be040 | r, 0xcb020004 | r << 5, 0xcac01c80, 0xaa0003e2 | r << 16];
        ulong want = await CounterProgramAsync(1, GuestJit.None, true, Mix);
        Assert.NotEqual(0UL, want);
        Assert.Equal(want, await CounterProgramAsync(1, GuestJit.BasicBlock, true, Mix));
    }

    private static async Task<ulong> CounterProgramAsync(int cpus, GuestJit jit, bool deterministic, Func<uint, uint[]> read)
    {
        var code = new List<uint>
        {
            0xd2800000, // mov x0, #0
            0xd53be042, // mrs x2, cntvct_el0
            0xd2a00061, // mov x1, #3 << 16
        };
        int loop = code.Count;
        code.AddRange(read(3));
        code.Add(0x36000041); // tbz w1, #0, over the next
        code.Add(0xd503201f); // nop
        code.AddRange(read(3));
        code.AddRange(read(24));
        code.Add(0xf1000421); // subs x1, x1, #1
        code.Add(0x54000001 | (uint)(loop - code.Count & 0x7ffff) << 5); // b.ne loop
        code.AddRange(GuestElf.WriteX0AndExit);
        // More programs than CPUs, so that some move from one to another.
        int programs = cpus == 1 ? 1 : 16 * cpus;
        string dir = Directory.CreateTempSubdirectory("cslinux-counter-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "counter"), GuestElf.Of(code));
            var config = new MachineConfig { Cpus = cpus, Jit = jit, Deterministic = deterministic, ExecTimeout = TimeSpan.FromMinutes(3) };
            if (deterministic) config.Sandbox = MachineSandbox.None; // the engine's process has no deterministic runs (CSLINUX_SANDBOX=process)
            config.Mounts.Add(new Mount(dir, "/c", readOnly: true));
            using var m = new Machine(config);
            _ = m.RunAsync();
            string run = string.Join(" & ", Enumerable.Repeat("/tmp/counter | od -An -tx8 -N8", programs));
            var r = await m.ExecAsync(new GuestCommand("sh", "-c", $"cp /c/counter /tmp/counter; chmod +x /tmp/counter; ({run}; wait)"));
            Assert.Equal(0, r.ExitCode);
            var lines = r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(programs, lines.Length);
            return lines.Select(l => Convert.ToUInt64(l, 16)).Aggregate((a, b) => a | b);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// An empty entry of the jump caches has the tag 0 and a block's is its pc XOR the epoch, so no
    /// untagged pc may equal an epoch: a jump there would take the empty entry for a block's.
    /// </summary>
    [Fact]
    public void NoProgramCounterEqualsAnEpoch()
    {
        int n = 0;
        var seen = new HashSet<ulong>();
        for (ulong e = CsLinux.Jit.Block.BlockCpu.FirstEpoch; e != 0; e = CsLinux.Jit.Block.BlockCpu.NextEpoch(e), n++)
        {
            Assert.True(seen.Add(e));
            Assert.Equal(0UL, e & (1UL << 48) - 1);
            // What a branch to e goes to is e without its tag, never e.
            Assert.NotEqual(e, CsLinux.Jit.Block.A64.Untag(e));
        }
        Assert.Equal(255 * 128, n);
    }

    [Fact]
    public async Task TheHypervisorPrintsWhatTheInterpreterPrints()
    {
        // macOS on Apple silicon, and a test host signed with the hypervisor entitlement
        // (dotnet test runs under the dotnet muxer: a copy of it signed with codesign --force --sign -
        // --entitlements src/CsLinux.Cli/hypervisor.entitlements, as DOTNET_HOST_PATH or on PATH);
        // elsewhere the machine says why it has none and this test has nothing to check.
        if (!CsLinux.Jit.Hv.HvCpu.Supported) return;
        string dir = Path.Combine(AppContext.BaseDirectory, "Guest");
        string[] programs = ["atomics", "simd", "simd2", "crypto", "minmax", "fpsr", "flags", "tbi", "fjcvtzs", "group", "excl"];
        var outputs = new List<List<ExecResult>>();
        foreach (bool hv in new[] { false, true })
        {
            var config = new MachineConfig { Jit = GuestJit.None, Hypervisor = hv };
            config.Mounts.Add(new Mount(dir, "/g", readOnly: true));
            using var m = new Machine(config);
            if (hv && !m.RunsInHypervisor)
            {
                output.WriteLine("no virtual machine here: nothing to compare");
                return;
            }
            _ = m.RunAsync();
            var results = new List<ExecResult>();
            foreach (var script in s_workloads.Select(w => w.Script).Concat(programs.Select(p => $"/g/{p}")))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var sw = Stopwatch.StartNew();
                results.Add(await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token));
                output.WriteLine($"{(hv ? "hypervisor" : "interpreter")} {sw.Elapsed.TotalSeconds:F2}s: {script}");
            }
            outputs.Add(results);
        }
        for (int i = 0; i < outputs[0].Count; i++)
        {
            Assert.Equal(0, outputs[0][i].ExitCode);
            Assert.Equal(outputs[0][i].ExitCode, outputs[1][i].ExitCode);
            Assert.Equal(outputs[0][i].Stdout, outputs[1][i].Stdout);
        }
    }

    [Fact]
    public void TheHypervisorSaysWhyAHostHasNone()
    {
        var hv = CsLinux.Jit.Hv.Hypervisor.ForHost(out var lack);
        string why = lack?.ToString() ?? "";
        output.WriteLine(hv?.Name ?? why);
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
        {
            Assert.Null(hv);
            Assert.Contains("arm64", why);
        }
        else if (OperatingSystem.IsLinux() && !File.Exists("/dev/kvm"))
        {
            Assert.Null(hv);
            Assert.Contains("/dev/kvm", why);
        }
        else if (OperatingSystem.IsWindows()) Assert.Null(hv);
    }

    [Fact]
    public unsafe void TheKvmStubLeavesByTheDoorbell()
    {
        // Without HVC (KVM's own), the stub's exits are stores to the doorbell: none of its words is an HVC.
        byte* p = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(0x1000);
        try
        {
            CsLinux.Jit.Hv.HvStub.Write(p, hvc: false);
            uint* w = (uint*)p;
            for (int i = 0; i < 0x1000 / 4; i++) Assert.False((w[i] & 0xffe0001f) == 0xd4000002, $"hvc at {i * 4:x}");
            // save's end: ldr x1, [x2, #56]; str x0, [x1]; b enter.
            int end = Array.FindLastIndex(Enumerable.Range(0, 0x400).Select(i => w[i]).ToArray(), x => x != 0);
            Assert.Equal(0xf9401c41u, w[end - 2]);
            Assert.Equal(0xf9000020u, w[end - 1]);
            int target = end + ((int)(w[end] << 6) >> 6);
            Assert.Equal(CsLinux.Jit.Hv.HvStub.Enter / 4, target);
            CsLinux.Jit.Hv.HvStub.Write(p, hvc: true);
            Assert.Equal(0xd4000002u, w[end - 2]);
        }
        finally
        {
            System.Runtime.InteropServices.NativeMemory.Free(p);
        }
    }

    [Fact]
    public void BasicBlocksRefuseAKernelWithoutItsSlots()
    {
        // The slots come from the kernel build (LinuxWasm2Cs.Kernel.KwRunSlot); a kernel whose
        // functions are elsewhere must not quietly run interpreted.
        using var m = new Machine(new MachineConfig());
        var table = m.Kernel.__indirect_function_table;
        Assert.Throws<InvalidOperationException>(() => CsLinux.Jit.Block.BlockCpu.Install(m, table, CsLinux.Jit.Block.BlockCpu.KwRunSlot - 1, null));
    }

    [Fact]
    public async Task ARestoredMachineCompilesAgain()
    {
        const string script = "awk 'BEGIN { s = 0; for (i = 0; i < 100000; i++) s = (s + i * i) % 2147483647; print s }'";
        MachineSnapshot snapshot;
        string want;
        using (var m = new Machine(new MachineConfig { Jit = GuestJit.Region }))
        {
            _ = m.RunAsync();
            want = (await m.ExecAsync(new GuestCommand("sh", "-c", script))).Stdout;
            Assert.True(m.JitStats.Live > 0);
            // The snapshot holds the guest CPU's record of its compiled regions, not the code.
            snapshot = await m.SnapshotAsync();
        }
        foreach (var jit in new[] { GuestJit.Region, GuestJit.None })
        {
            using var r = Machine.Restore(snapshot, new MachineConfig { Jit = jit });
            _ = r.RunAsync();
            Assert.Equal(want, (await r.ExecAsync(new GuestCommand("sh", "-c", script))).Stdout);
            Assert.Equal(jit == GuestJit.Region, r.JitStats.Compiled > 0);
        }
    }

    [Fact]
    public async Task AStoppedMachineLeavesCompiledLoops()
    {
        var m = new Machine(new MachineConfig { Jit = GuestJit.Region });
        var run = m.RunAsync();
        // A loop that never ends: compiled, it runs in the host's code until the machine stops.
        _ = m.ExecAsync(new GuestCommand("sh", "-c", "awk 'BEGIN { for (;;) i++ }'"));
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (m.JitStats.Compiled == 0 && DateTime.UtcNow < deadline) await Task.Delay(100);
        Assert.True(m.JitStats.Compiled > 0);
        m.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// A module of the shape kwemu emits: (x, cpu, irqp, jl i64) -> i64 importing env.memory
    /// (memory64) and, with <paramref name="table"/>, env.table (table64), exporting "f".
    /// </summary>
    internal static byte[] Module(byte[] locals, byte[] body, bool table = false)
    {
        static byte[] Leb(int n)
        {
            var b = new List<byte>();
            do
            {
                byte x = (byte)(n & 0x7f);
                n >>= 7;
                b.Add(n != 0 ? (byte)(x | 0x80) : x);
            } while (n != 0);
            return [.. b];
        }
        static byte[] Section(byte id, byte[] content) => [id, .. Leb(content.Length), .. content];
        byte[] type = [1, 0x60, 4, 0x7e, 0x7e, 0x7e, 0x7e, 1, 0x7e];
        byte[] memory = [3, (byte)'e', (byte)'n', (byte)'v', 6, (byte)'m', (byte)'e', (byte)'m', (byte)'o', (byte)'r', (byte)'y', 2, 0x04, 0];
        byte[] tableImport = [3, (byte)'e', (byte)'n', (byte)'v', 5, (byte)'t', (byte)'a', (byte)'b', (byte)'l', (byte)'e', 1, 0x70, 0x04, 0];
        byte[] import = table ? [2, .. memory, .. tableImport] : [1, .. memory];
        byte[] func = [1, 0];
        byte[] export = [1, 1, (byte)'f', 0, 0];
        byte[] fn = [.. locals, .. body, 0x0b];
        byte[] code = [1, .. Leb(fn.Length), .. fn];
        return [0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0, .. Section(1, type), .. Section(2, import), .. Section(3, func), .. Section(7, export), .. Section(10, code)];
    }

    [Fact]
    public void AModuleTooBigToOptimizeIsRefused()
    {
        // 15000 times local.get 0; local.set 1 (in a loop, which flushes nothing): too many IL instructions
        // for .NET to optimize the method, so the guest CPU is better off interpreting it.
        var body = new List<byte>();
        for (int i = 0; i < 15000; i++) body.AddRange([0x20, 0, 0x21, 1]);
        body.AddRange([0x20, 1]);
        var f = JitModule.Parse(Module([0], [.. body]), 64);
        Assert.Throws<JitRefusedException>(() => JitCompiler.Compile(f, 64, 0, 0, "test"));
    }

    private static unsafe long Call(byte[] module, byte[] memory, long x = 0, long cpu = 0, long irqp = 0, long jl = 0, Wasm2Cs.Runtime.Table? table = null)
    {
        var f = JitModule.Parse(module, (ulong)memory.Length);
        // The code has the memory's address built in: it stays pinned from compile to call.
        fixed (byte* p = memory)
        {
            var code = new JitCode(JitCompiler.Compile(f, (ulong)memory.Length, 0, (nint)p, "test"), null, table);
            long viaDelegate = code.Invoke(x, cpu, irqp, jl);
            // What the kernel's table calls: the entry point, with the code's object first.
            long viaEntry = ((delegate*<object, long, long, long, long, long>)code.Entry)(code, x, cpu, irqp, jl);
            Assert.Equal(viaDelegate, viaEntry);
            Assert.True(JitCode.Direct, "the table calls compiled code through a trampoline");
            return viaEntry;
        }
    }

    [Fact]
    public void CompiledCodeComputesAsWasmDoes()
    {
        var mem = new byte[64];
        // local.get 0; local.get 1; i64.add; i64.const 3; i64.mul
        Assert.Equal(21, Call(Module([0], [0x20, 0, 0x20, 1, 0x7c, 0x42, 3, 0x7e]), mem, 3, 4));
        // i64.store (local.get 1) (local.get 0); i64.load offset=0 (local.get 1)
        Assert.Equal(-2, Call(Module([0], [0x20, 1, 0x20, 0, 0x37, 3, 0, 0x20, 1, 0x29, 3, 0]), mem, -2, 8));
        Assert.Equal(-2L, BitConverter.ToInt64(mem, 8));
        // A loop summing 1..x: (local 4 i64) block loop ... br_if 0 end end local.get 4
        byte[] sum =
        [
            0x02, 0x40, 0x03, 0x40,
            0x20, 0, 0x50, 0x0d, 1, // br_if 1 when x == 0
            0x20, 4, 0x20, 0, 0x7c, 0x21, 4, // s += x
            0x20, 0, 0x42, 1, 0x7d, 0x21, 0, // x--
            0x0c, 0, // br 0
            0x0b, 0x0b, 0x20, 4,
        ];
        Assert.Equal(5050, Call(Module([1, 1, 0x7e], sum), mem, 100));
        // i32: (i32.wrap x) >>u 1, rotl, clz, extended back.
        Assert.Equal(31, Call(Module([0], [0x20, 0, 0xa7, 0x67, 0xad]), mem, 1));
        Assert.Equal(-1, Call(Module([0], [0x20, 0, 0xa7, 0x41, 1, 0x75, 0xac]), mem, -1));
    }

    [Fact]
    public void CompiledCodeTraps()
    {
        var mem = new byte[64];
        // i64.load at x: one past the end traps.
        var load = Module([0], [0x20, 0, 0x29, 3, 0]);
        Assert.Equal(0, Call(load, mem, 56));
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(load, mem, 57));
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(load, mem, -1));
        // i64.div_s by zero and unreachable.
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(Module([0], [0x20, 0, 0x20, 1, 0x7f]), mem, 1, 0));
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(Module([0], [0x00]), mem));
    }

    private static long Callee(object self, long x, long cpu, long irqp, long jl) => ((string)self).Length * 1000 + x * 100 + cpu * 10 + jl;

    /// <summary>A table with, at index 2, <see cref="Callee"/> as the kernel's table holds a function of type (i64 x 4) -> i64.</summary>
    private static unsafe Wasm2Cs.Runtime.Table CalleeTable()
    {
        var t = new Wasm2Cs.Runtime.Table(4, null);
        t.Set(2, new Wasm2Cs.Runtime.FuncRef((nint)(delegate*<object, long, long, long, long, long>)&Callee, "self", Wasm2Cs.Runtime.TypeRegistry.Get("llll_l")));
        return t;
    }

    [Fact]
    public void CompiledCodeCallsThroughTheKernelsTable()
    {
        var mem = new byte[64];
        var table = CalleeTable();
        // call_indirect (type 0, table 0) of entry 2 with (x, cpu, irqp, jl), plus one.
        byte[] args = [0x20, 0, 0x20, 1, 0x20, 2, 0x20, 3];
        Assert.Equal(4 * 1000 + 5 * 100 + 6 * 10 + 7 + 1, Call(Module([0], [.. args, 0x42, 2, 0x11, 0, 0, 0x42, 1, 0x7c], table: true), mem, 5, 6, 0, 7, table));
        // return_call_indirect: what the callee returns is the result.
        Assert.Equal(4 * 1000 + 5 * 100 + 6 * 10 + 7, Call(Module([0], [.. args, 0x42, 2, 0x13, 0, 0], table: true), mem, 5, 6, 0, 7, table));
        // An entry with no function, or past the table's end (also past 32 bits), traps.
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(Module([0], [.. args, 0x42, 1, 0x13, 0, 0], table: true), mem, table: table));
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(Module([0], [.. args, 0x42, 4, 0x13, 0, 0], table: true), mem, table: table));
        Assert.Throws<Wasm2Cs.Runtime.WasmTrap>(() => Call(Module([0], [.. args, 0x42, 0x82, 0x80, 0x80, 0x80, 0x10, 0x13, 0, 0], table: true), mem, table: table));
    }

    [Fact]
    public void ModulesOutsideTheSubsetAreRefused()
    {
        // f64.const is not in it.
        Assert.Throws<JitRefusedException>(() => JitModule.Parse(Module([0], [0x44, 0, 0, 0, 0, 0, 0, 0, 0, 0x1a, 0x42, 0]), 64));
        // An access whose offset reaches past the memory.
        var f = JitModule.Parse(Module([0], [0x20, 0, 0x29, 3, 100]), 1 << 20);
        Assert.Throws<JitRefusedException>(() => JitCompiler.Compile(f, 64, 0, 0, "test"));
        Assert.Throws<JitRefusedException>(() => JitModule.Parse([0, 1, 2], 64));
        // A call through a table the module does not import, or through a table other than 0.
        byte[] args = [0x20, 0, 0x20, 1, 0x20, 2, 0x20, 3, 0x42, 2];
        Assert.Throws<JitRefusedException>(() => JitModule.Parse(Module([0], [.. args, 0x11, 0, 0]), 64));
        Assert.Throws<JitRefusedException>(() => JitModule.Parse(Module([0], [.. args, 0x11, 0, 1], table: true), 64));
    }
}
