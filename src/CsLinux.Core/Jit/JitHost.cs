using System.Diagnostics;
using System.Runtime.CompilerServices;
using Wasm2Cs.Runtime;

namespace CsLinux.Jit;

/// <summary>A compiled function as the kernel's table holds it: the code and the machine it runs in.</summary>
internal sealed unsafe class JitCode(JitEntry entry, Machine machine)
{
    private readonly JitEntry _entry = entry;
    private readonly Machine _machine = machine;

    /// <summary>What the table calls: the type of kwemu's stubs, (x, cpu, irqp, jl) -> i64.</summary>
    public static long Call(object self, long x, long cpu, long irqp, long jl)
    {
        var code = Unsafe.As<JitCode>(self);
        return code._entry(code, (nint)code._machine.Memory.Base, x, cpu, irqp, jl);
    }

    /// <summary>
    /// Runs each time compiled code has spent its loop budget: a machine that has stopped unwinds
    /// the kernel's stack here, even from a loop that never ends.
    /// </summary>
    public static void Yield(JitCode self)
    {
        if (self?._machine.Exited == true) throw StackDropped.Instance;
    }
}

/// <summary>
/// The host side of the guest CPU's JIT (kwemu's "host contract", go-linux's internal/kernel/jit.go):
/// kwemu translates hot regions of guest code into small wasm modules and asks the host to compile
/// each into a slot of the kernel's function table; the host compiles it to IL, or refuses it and
/// kwemu interprets that region.
/// </summary>
/// <remarks>
/// The kernel has one CPU and only kernel code (on whichever thread runs it) calls these, so they
/// run one at a time. Compiled code calls nothing, and kwemu frees a slot only between calls of it.
/// </remarks>
internal sealed unsafe class JitHost(Machine machine, bool requested)
{
    /// <summary>kw_host_jit_caps: the host compiles; 64-bit memory, no function table, no SIMD.</summary>
    private const int CapAvailable = 1;

    /// <summary>kwemu's slot pool: the last entries of the table kwemu was linked with.</summary>
    internal const int Slots = 1024;

    /// <summary>The index after kwemu's last slot: where the guest CPU's own slots begin.</summary>
    internal const int SlotsEnd = 8622;

    private readonly Dictionary<int, (FuncRef Stub, JitCode Code)> _slots = [];
    private GuestJitStats _stats = new(requested && RuntimeFeature.IsDynamicCodeSupported, 0, 0, 0, 0, 0, TimeSpan.Zero);

    public GuestJitStats Stats => _stats;

    public int Caps() => _stats.Enabled ? CapAvailable : 0;

    /// <summary>Compiles the module at [ptr, ptr+n) of the kernel's memory into slot: 0, or -1 to refuse it.</summary>
    public int Compile(long ptr, long n, int slot)
    {
        if (!_stats.Enabled) return Refuse();
        long start = Stopwatch.GetTimestamp();
        var memory = machine.Memory;
        ulong size = memory.Size;
        if (ptr < 0 || n <= 0 || n > JitModule.MaxModuleBytes || (ulong)ptr > size || (ulong)n > size - (ulong)ptr) return Refuse();
        if (!SlotUsable(slot, out var stub)) return Refuse();
        // A copy: what is compiled is what was validated.
        var module = new ReadOnlySpan<byte>(memory.Base + ptr, (int)n).ToArray();
        JitCode code;
        if (!RuntimeFeature.IsDynamicCodeSupported) return Refuse();
        try
        {
            var f = JitModule.Parse(module, size);
            code = new JitCode(JitCompiler.Compile(f, size, memory.Guarded ? 4UL << 30 : 0, "kwemu.slot" + slot), machine);
        }
        catch (JitRefusedException)
        {
            return Refuse();
        }
        bool replaced = _slots.ContainsKey(slot);
        _slots[slot] = (stub, code);
        Table().Set((uint)slot, new FuncRef((nint)(delegate*<object, long, long, long, long, long>)&JitCode.Call, code, stub.TypeId, "jit.slot" + slot));
        _stats = _stats with
        {
            Compiled = _stats.Compiled + 1,
            // kw_cpu_init forgets slots without freeing them: a compile into an installed slot replaces its code.
            Freed = _stats.Freed + (replaced ? 1 : 0),
            Live = _slots.Count,
            WasmBytes = _stats.WasmBytes + n,
            CompileTime = _stats.CompileTime + Stopwatch.GetElapsedTime(start),
        };
        return 0;
    }

    /// <summary>Puts back the stub of a slot that has compiled code.</summary>
    public void Free(int slot)
    {
        if (!_slots.Remove(slot, out var s))
        {
            Refuse();
            return;
        }
        Table().Set((uint)slot, s.Stub);
        _stats = _stats with { Freed = _stats.Freed + 1, Live = _slots.Count };
    }

    private Table Table() => machine.Kernel.__indirect_function_table;

    /// <summary>
    /// Whether slot is one of kwemu's: among the <see cref="Slots"/> entries before
    /// <see cref="SlotsEnd"/>, holding a stub of the compiled functions' type or code of ours.
    /// </summary>
    private bool SlotUsable(int slot, out FuncRef stub)
    {
        stub = null!;
        var table = Table();
        if (slot < SlotsEnd - Slots || slot >= Math.Min(SlotsEnd, (int)table.Size)) return false;
        if (_slots.TryGetValue(slot, out var s))
        {
            stub = s.Stub;
            return true;
        }
        if (table.Get((uint)slot) is not FuncRef f || f.TypeId != StubType || f.Name?.StartsWith(".Lemu.jitcore.Stub(", StringComparison.Ordinal) != true) return false;
        stub = f;
        return true;
    }

    private static readonly int StubType = TypeRegistry.Get("llll_l");

    private int Refuse()
    {
        _stats = _stats with { Refused = _stats.Refused + 1 };
        return -1;
    }
}
