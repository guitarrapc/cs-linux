using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Wasm2Cs.Runtime;

namespace CsLinux.Jit;

/// <summary>A compiled function as the kernel's table holds it: the code and the machine it runs in.</summary>
internal sealed unsafe class JitCode
{
    private readonly Machine? _machine;
    private readonly Func<long, long, long, long, long> _fn;

    /// <summary>Binds compiled code to the machine it runs in.</summary>
    [RequiresDynamicCode("binds compiled code")]
    public JitCode(DynamicMethod method, Machine? machine)
    {
        _machine = machine;
        // A delegate closed over this object calls the method with this object first, as the
        // kernel's table calls its functions with their instance first: its entry point can go in
        // the table as is.
        _fn = method.CreateDelegate<Func<long, long, long, long, long>>(this);
        Entry = s_direct ? DirectEntry(_fn) : (nint)(delegate*<object, long, long, long, long, long>)&Call;
    }

    /// <summary>What the table calls with this object first: the method itself, or <see cref="Call"/>.</summary>
    public nint Entry { get; }

    /// <summary>Runs the code, as the table would.</summary>
    public long Invoke(long x, long cpu, long irqp, long jl) => _fn(x, cpu, irqp, jl);

    /// <summary>Calls the method through its delegate: where its entry point cannot be had.</summary>
    private static long Call(object self, long x, long cpu, long irqp, long jl) => Unsafe.As<JitCode>(self)._fn(x, cpu, irqp, jl);

    /// <summary>
    /// Runs each time compiled code has spent its loop budget: a machine that has stopped unwinds
    /// the kernel's stack here, even from a loop that never ends.
    /// </summary>
    public static void Yield(object self)
    {
        if (Unsafe.As<JitCode>(self)?._machine?.Exited == true) throw StackDropped.Instance;
    }

    private static readonly FieldInfo? s_methodPtr = typeof(Delegate).GetField("_methodPtr", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>
    /// The entry point a delegate closed over its first argument calls (the runtime's own field: no
    /// API gives a dynamic method's). <see cref="s_direct"/> checks it once, by calling through it.
    /// </summary>
    private static nint DirectEntry(Delegate d) => (nint)s_methodPtr!.GetValue(d)!;

    private static readonly bool s_direct = CheckDirect();

    /// <summary>Whether the table calls compiled code directly, not through <see cref="Call"/>.</summary>
    internal static bool Direct => s_direct;

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only where dynamic code runs.")]
    private static bool CheckDirect()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || s_methodPtr == null) return false;
        try
        {
            var dm = new DynamicMethod("jit.check", typeof(long), [typeof(object), typeof(long), typeof(long), typeof(long), typeof(long)], typeof(JitCode).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            // (self == this ? 1 : 0) + x * 3 + jl
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, typeof(string));
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Cgt_Un);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I8, 3L);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldarg, (short)4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);
            const string target = "target";
            var d = dm.CreateDelegate<Func<long, long, long, long, long>>(target);
            nint p = DirectEntry(d);
            long r = ((delegate*<object, long, long, long, long, long>)p)(target, 5, 0, 0, 7);
            GC.KeepAlive(d);
            return r == 1 + 15 + 7;
        }
        catch (Exception)
        {
            return false;
        }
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

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only where dynamic code runs.")]
    private JitCode Bind(DynamicMethod method) => new(method, machine);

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
        if (!RuntimeFeature.IsDynamicCodeSupported) return Refuse();
        JitCode code;
        try
        {
            var f = JitModule.Parse(module, size);
            code = Bind(JitCompiler.Compile(f, size, memory.Guarded ? 4UL << 30 : 0, (nint)memory.Base, "kwemu.region"));
        }
        catch (JitRefusedException)
        {
            return Refuse();
        }
        bool replaced = _slots.ContainsKey(slot);
        _slots[slot] = (stub, code);
        Table().Set((uint)slot, new FuncRef(code.Entry, code, stub.TypeId, "jit.slot" + slot));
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
