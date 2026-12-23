using System.Collections.Concurrent;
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

    /// <summary>The kernel's function table, which compiled code calls through (call_indirect, return_call_indirect).</summary>
    internal readonly Table? KernelTable;
    private readonly Func<long, long, long, long, long> _fn;
    private readonly Func<object?, long, long, long, long, long> _open;

    /// <summary>Binds compiled code to the machine it runs in.</summary>
    /// <param name="table">The table it calls through: the kernel's, if not given.</param>
    [RequiresDynamicCode("binds compiled code")]
    public JitCode(DynamicMethod method, Machine? machine, Table? table = null)
    {
        _machine = machine;
        KernelTable = table ?? machine?.Kernel.__indirect_function_table;
        // A delegate closed over this object calls the method with this object first, as the
        // kernel's table calls its functions with their instance first: its entry point can go in
        // the table as is.
        _fn = method.CreateDelegate<Func<long, long, long, long, long>>(this);
        _open = method.CreateDelegate<Func<object?, long, long, long, long, long>>();
        Entry = s_direct ? DirectEntry(_fn) : (nint)(delegate*<object, long, long, long, long, long>)&Call;
    }

    /// <summary>What the table calls with this object first: the method itself, or <see cref="Call"/>.</summary>
    public nint Entry { get; }

    /// <summary>Runs the code, as the table would.</summary>
    public long Invoke(long x, long cpu, long irqp, long jl) => _fn(x, cpu, irqp, jl);

    /// <summary>
    /// Has .NET compile the method now, on this thread: called with no object first, compiled code
    /// returns at once (<see cref="JitCompiler.Compile"/>).
    /// </summary>
    public void Prepare() => _open(null, 0, 0, 0, 0);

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
    internal static nint DirectEntry(Delegate d) => (nint)s_methodPtr!.GetValue(d)!;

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
/// The host compiles each module to IL at once (and refuses it then, if it does), but .NET compiles
/// the IL to native code on a thread of the pool, not the guest's: kwemu keeps forming regions (each
/// process it starts brings new ones), and .NET can take tens of milliseconds over one. Until the
/// code is ready the slot holds kwemu's own stub, which has kwemu interpret the region from its
/// start, as it does before a region is compiled; the first call after that puts the code in the
/// slot. Only the guest's thread writes the table. The parser keeps one buffer for its instructions:
/// a region's would otherwise go to the large object heap, whose collections stop every thread.
/// </remarks>
internal sealed unsafe class JitHost(Machine machine, bool requested)
{
    /// <summary>kw_host_jit_caps: the host compiles; 64-bit memory, no SIMD.</summary>
    private const int CapAvailable = 1;

    /// <summary>
    /// kw_host_jit_caps: modules may import the kernel's function table (env.table) and call kwemu's
    /// functions through it (the ops kwemu would otherwise hand back), tail calls are cheap, and a
    /// module that leaves for a compiled block enters that block's code itself (chaining), not
    /// through kw_run.
    /// </summary>
    private const int CapTable = 16, CapTail = 128, CapChain = 512;

    /// <summary>kwemu's slot pool: the last entries of the table kwemu was linked with.</summary>
    internal const int Slots = 1024;

    /// <summary>The index after kwemu's last slot: where the guest CPU's own slots begin.</summary>
    internal const int SlotsEnd = (int)LinuxWasm2Cs.Kernel.TableCallSlotsStart;

    private readonly Dictionary<int, (FuncRef Stub, Pending? Pending)> _slots = [];

    /// <summary>The instructions of the module being compiled: one compiles at a time.</summary>
    private readonly InstBuffer _code = new();

    /// <summary>Compiled code .NET has yet to compile to native code, oldest first.</summary>
    private readonly ConcurrentQueue<Pending> _queue = new();

    /// <summary>1 while a thread of the pool works through <see cref="_queue"/>.</summary>
    private int _working;

    /// <summary>Time .NET spent compiling to native code (TimeSpan ticks), off the guest's thread.</summary>
    private long _compileTicks;


    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only where dynamic code runs.")]
    private JitCode Bind(DynamicMethod method) => new(method, machine);

    /// <summary>Why this program cannot compile the guest's regions, or null where it can.</summary>
    public static HostFeatureLack? WhyNot() => RuntimeFeature.IsDynamicCodeSupported ? null
        : HostFeatureLack.Unsupported("it needs .NET's JIT, and this program is built without it (NativeAOT)");

    private GuestJitStats _stats = new(requested && WhyNot() is null, 0, 0, 0, 0, 0, TimeSpan.Zero);

    public GuestJitStats Stats => _stats with
    {
        CompileTime = _stats.CompileTime + TimeSpan.FromTicks(Interlocked.Read(ref _compileTicks)),
    };

    public int Caps() => !_stats.Enabled ? 0 : s_chain ? CapAvailable | CapTable | CapTail | CapChain : CapAvailable;

    private static readonly bool s_chain = Environment.GetEnvironmentVariable("CSLINUX_JIT_CHAIN") != "0";

    /// <summary>
    /// Compiles the module at [ptr, ptr+n) of the kernel's memory to IL for slot: 0, or -1 to refuse
    /// it. What to refuse is decided here, so that kwemu knows (it may form another region); .NET
    /// compiles the IL to native code off the guest's thread.
    /// </summary>
    public int Compile(long ptr, long n, int slot)
    {
        if (!_stats.Enabled) return Refuse();
        var memory = machine.Memory;
        ulong size = memory.Size;
        if (ptr < 0 || n <= 0 || n > JitModule.MaxModuleBytes || (ulong)ptr > size || (ulong)n > size - (ulong)ptr) return Refuse();
        if (!SlotUsable(slot, out var stub)) return Refuse();
        if (!RuntimeFeature.IsDynamicCodeSupported) return Refuse();
        // A copy: what is compiled is what was validated.
        var module = new ReadOnlySpan<byte>(memory.Base + ptr, (int)n).ToArray();
        long start = Stopwatch.GetTimestamp();
        JitCode code;
        try
        {
            var f = JitModule.Parse(module, size, _code);
            code = Bind(JitCompiler.Compile(f, size, memory.Guarded ? 4UL << 30 : 0, (nint)memory.Base, "kwemu.region"));
        }
        catch (JitRefusedException)
        {
            return Refuse();
        }
        var pending = new Pending(this, slot, stub, code);
        // kw_cpu_init forgets slots without freeing them: a compile into an installed slot replaces its code.
        bool replaced = _slots.TryGetValue(slot, out var old);
        if (old.Pending != null) old.Pending.Dropped = true;
        _stats = _stats with
        {
            Compiled = _stats.Compiled + 1,
            Freed = _stats.Freed + (replaced ? 1 : 0),
            WasmBytes = _stats.WasmBytes + n,
            CompileTime = _stats.CompileTime + Stopwatch.GetElapsedTime(start),
        };
        // The stub until the code is ready.
        _slots[slot] = (stub, pending);
        _stats = _stats with { Live = _slots.Count };
        Table().Set((uint)slot, new FuncRef((nint)(delegate*<object, long, long, long, long, long>)&Pending.Call, pending, stub.TypeId, "jit.pending" + slot));
        _queue.Enqueue(pending);
        if (Interlocked.CompareExchange(ref _working, 1, 0) == 0) ThreadPool.UnsafeQueueUserWorkItem(static h => h.Work(), this, preferLocal: false);
        return 0;
    }

    /// <summary>Compiled code put in slots so far.</summary>
    internal int Installed { get; private set; }

    /// <summary>Puts compiled code in a slot; on the guest's thread.</summary>
    private void Install(int slot, FuncRef stub, JitCode code)
    {
        Installed++;
        _slots[slot] = (stub, null);
        _stats = _stats with { Live = _slots.Count };
        Table().Set((uint)slot, new FuncRef(code.Entry, code, stub.TypeId, "jit.slot" + slot));
    }

    /// <summary>Has .NET compile the queued code to native code, on a thread of the pool, one at a time.</summary>
    private void Work()
    {
        while (true)
        {
            while (_queue.TryDequeue(out var p))
            {
                // Code kwemu has dropped, or of a machine that has stopped, is not compiled.
                if (p.Dropped || machine.Exited) continue;
                long start = Stopwatch.GetTimestamp();
                p.Code.Prepare();
                Interlocked.Add(ref _compileTicks, Stopwatch.GetElapsedTime(start).Ticks);
                p.Ready = true;
            }
            Volatile.Write(ref _working, 0);
            // Queued after the queue was seen empty, before the flag was cleared: this thread takes it.
            if (_queue.IsEmpty || Interlocked.CompareExchange(ref _working, 1, 0) != 0) return;
        }
    }

    /// <summary>
    /// A module kwemu has put in a slot, and what the slot holds until its code is ready: kwemu's
    /// stub, then the code, which the first call after that puts in the slot.
    /// </summary>
    private sealed class Pending(JitHost host, int slot, FuncRef stub, JitCode code)
    {
        private readonly JitHost _host = host;
        private readonly int _slot = slot;
        private readonly FuncRef _stub = stub;
        public readonly JitCode Code = code;

        /// <summary>.NET has compiled <see cref="Code"/>.</summary>
        public volatile bool Ready;

        /// <summary>The slot no longer holds this: kwemu freed or replaced it, or the code is in it.</summary>
        public volatile bool Dropped;

        public static long Call(object self, long x, long cpu, long irqp, long jl)
        {
            var p = Unsafe.As<Pending>(self);
            if (p.Ready && !p.Dropped)
            {
                p.Dropped = true;
                p._host.Install(p._slot, p._stub, p.Code);
                return p.Code.Invoke(x, cpu, irqp, jl);
            }
            return ((delegate*<object, long, long, long, long, long>)p._stub.Fn)(p._stub.Instance, x, cpu, irqp, jl);
        }
    }

    /// <summary>Puts back the stub of a slot that has compiled code.</summary>
    public void Free(int slot)
    {
        if (!_slots.Remove(slot, out var s))
        {
            Refuse();
            return;
        }
        if (s.Pending != null) s.Pending.Dropped = true;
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
