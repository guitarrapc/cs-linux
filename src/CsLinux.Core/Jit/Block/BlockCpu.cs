using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wasm2Cs.Runtime;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// The guest CPU with basic blocks translated to IL (go-linux's internal/translate, its
/// BasicBlockJIT): <see cref="Run"/> takes kwemu's kw_run in the kernel's function table, and
/// the TLB hooks follow kw_set_pgd, kw_flush_tlb_all and kw_flush_tlb_range. A block (straight-line
/// code up to a branch) that has started <see cref="Threshold"/> times is translated to IL, which
/// .NET compiles on a thread of the pool (to native code after <see cref="NativeThreshold"/>); until then,
/// and for what the translator does not take, kwemu runs the guest's code.
/// </summary>
/// <remarks>
/// <para>
/// The kernel has one CPU and calls these from one task at a time. Translated code reads and
/// writes guest memory through a TLB of its own, filled from the guest's page tables with kwemu's
/// permission checks; it never holds a write entry for a page that holds translated code, so that
/// a store into code goes to kwemu, after the page's translations are dropped. kwemu's own stores
/// are checked before it runs them (<see cref="InvalidateStoreTarget"/>). A page whose code may
/// have changed without a store the CPU saw (written by the kernel, or mapped again after a flush)
/// is compared with what its translations were made from before they run again.
/// </para>
/// <para>
/// On the SMP kernel each CPU (an instance of its own) has a BlockCpu of its own, with its own
/// translations, arena and TLB; each runs on its CPU's threads only. The kernel runs the TLB hooks
/// on every CPU that uses the mm, as on hardware. Code another CPU changes reaches this one through
/// IC IVAU, which goes to kwemu and is passed on (<see cref="SharedCode"/>). Exclusives and atomics
/// are host atomics already; the code also orders memory accesses for the other CPUs
/// (<see cref="NativeCode.Smp"/>).
/// </para>
/// </remarks>
internal sealed unsafe partial class BlockCpu
{
    // The kernel's function table: kwslots (wasm2cs --table-calls) put these four functions there.
    // The generated constants follow the kernel build (they moved from 8622 with unkernel 261208).
    public const int KwRunSlot = (int)LinuxWasm2Cs.Kernel.KwRunSlot, KwSetPgdSlot = (int)LinuxWasm2Cs.Kernel.KwSetPgdSlot,
        KwFlushTlbAllSlot = (int)LinuxWasm2Cs.Kernel.KwFlushTlbAllSlot, KwFlushTlbRangeSlot = (int)LinuxWasm2Cs.Kernel.KwFlushTlbRangeSlot;

    // struct kw_cpu (public fields) and struct kw_regs.
    private const ulong CpuPhysBase = 0, CpuPgd = 8, CpuIrq = 16, CpuBudget = 24, CpuICount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const ulong RegsPC = 256, RegsNzcv = 264, RegsTpidr = 280, RegsV = 288;

    private const int EvBudget = 0, EvSyscall = 1, EvFault = 2, EvInterrupt = 6;

    /// <summary>The most instructions translated code runs before the dispatcher looks at the machine.</summary>
    private const long MaxRun = 1 << 16;

    internal const int MaxBlock = 64, PageSize = 4096;

    /// <summary>How many times a block starts on kwemu before it is translated to IL (.NET compiles it).</summary>
    public const int Threshold = 16;

    /// <summary>
    /// How many times before it is translated to native code (x64 or arm64): until then the block
    /// runs on the first tier (Interp; a call into kw_run cost about 2 us the first time, 1 us
    /// after, mostly cache misses, before there was one), and native links do not end when code is
    /// dropped (entries are guarded), so more code costs less than it did. The SDK's new and build took 10-15% less on x64 than with
    /// <see cref="Threshold"/>; 2 was no better. On arm64 8 (<see cref="Arm64NativeThreshold"/>).
    /// CSLINUX_BBJIT_THRESHOLD sets another.
    /// </summary>
    public const int NativeThreshold = 4;

    /// <summary>
    /// <see cref="NativeThreshold"/> on arm64 hosts: on an M4 the SDK's build took 3% less with 8
    /// than with 4 (the workers' cycles 4.5% fewer, the guest thread's 1.8%), and 2 was 6% worse.
    /// On x64 8 was within the noise.
    /// </summary>
    public const int Arm64NativeThreshold = 8;

    /// <summary>CSLINUX_BBJIT_WARMUP: replaces <see cref="MachineConfig.JitWarmup"/> (-1: not set).</summary>
    private static readonly long s_warmup =
        long.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_WARMUP"), out long w) && w >= 0 ? w : -1;

    /// <summary>Guest instructions left to kwemu before this CPU translates (<see cref="MachineConfig.JitWarmup"/>).</summary>
    private long _warmup;

    private static readonly int s_nativeThreshold =
        int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_THRESHOLD"), out int t) && t is >= 1 and <= 255 ? t
        : System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? Arm64NativeThreshold : NativeThreshold;

    /// <summary>This CPU's threshold: <see cref="NativeThreshold"/> with native code, else <see cref="Threshold"/>.</summary>
    private readonly int _threshold = Threshold;

    /// <summary>Blocks before every translation is dropped (their methods are collected).</summary>
    // Guest dotnet new/build/run translates about a million blocks: fewer, and it starts over.
    private const int MaxBlocks = 1 << 20;

    private const ulong InvalidTag = ulong.MaxValue;

    private const int JumpBits = L.JumpBits, CountBits = 16, FetchEntries = 1024;

    private readonly Machine _machine;
    private readonly byte* _base;
    private readonly ulong _size;
    private readonly byte* _s;
    /// <summary>The jump cache translated code reads: {tag, entry point} of the blocks in <see cref="_jump"/> that are ready. Null where no block is compiled to IL (<see cref="IlBackEnd"/>).</summary>
    private readonly ulong* _native;
    /// <summary>The native code (x64), if this host runs it, and its jump cache: {tag, code, page's cell} as <see cref="_native"/>.</summary>
    private NativeCode? _nc;

    /// <summary>The shared arena's number this CPU makes and runs code in (<see cref="SharedCode.ArenaNo"/>).</summary>
    private int _arenaSeen;
    private readonly ulong* _xjump;
    private GCHandle _self;

    private readonly FuncRef _run, _setPgd, _flushAll, _flushRange;

    /// <summary>The last regions the dispatcher entered and this CPU's slot in the crash handler's table (<see cref="JitCrash"/>).</summary>
    private readonly ulong* _ring;
    private int _crashSlot = -1;

    private readonly Dictionary<ulong, Block> _byPc = [];
    private readonly Dictionary<ulong, CodePage> _pages = [];
    private readonly Dictionary<ulong, VPage> _vpages = [];
    /// <summary>The dispatcher's jump cache (<see cref="Lookup"/>): the block at an entry holds while its <see cref="Block.Cached"/> is this epoch.</summary>
    private readonly Block?[] _jump = new Block?[1 << JumpBits];
    /// <summary>
    /// What the tags of the jump caches are made with: tag = pc XOR epoch. An empty entry's tag is 0,
    /// so no pc may equal an epoch. A pc is untagged (<see cref="A64.Untag"/>): bit 55 is set or the
    /// top byte is 0, and an epoch has bit 55 clear and a top byte that is not 0 (<see cref="NextEpoch"/>).
    /// </summary>
    private ulong _epoch = FirstEpoch;

    internal const ulong FirstEpoch = 1UL << 56;

    /// <summary>The epoch after e: bits 48 to 54 and 56 to 63 count, bit 55 stays clear; 0 after the last one.</summary>
    internal static ulong NextEpoch(ulong e) => ((e | 1UL << 55) + (1UL << 48)) & ~(1UL << 55);

    /// <summary>The other CPUs' code changes on an SMP machine (null: one CPU), how many of them this one has applied, and a list for them.</summary>
    private readonly SharedCode? _shared;
    private long _sharedSeen;

    /// <summary>
    /// Blocks the native back end refuses (or that wait long for it without one) go to IL, which .NET compiles:
    /// only with one CPU, since its exclusive store is a plain compare and store, not a host atomic.
    /// </summary>
    private bool IlBackEnd => RuntimeFeature.IsDynamicCodeSupported && _shared == null && !s_deterministic;
    private readonly List<ulong> _sharedPages = [];
    private readonly FetchWalk[] _fetch = new FetchWalk[FetchEntries];
    private readonly byte[] _counts = new byte[1 << CountBits];
    private readonly List<ushort> _filled = [];

    /// <summary>Region's and Cycle's collections, kept between calls by the thread that makes regions.</summary>
    private sealed class RegionScratch
    {
        public readonly List<(ulong Vpn, ulong Lin)> Pages = [];
        public readonly List<(ulong Pc, Insn[] Code)> More = [];
        public readonly Queue<(ulong Pc, Insn[] Code)> Queue = new();
        public readonly HashSet<ulong> Seen = [];
        public readonly List<(ulong Pc, Insn[] Code)> Nodes = [];
        public readonly Dictionary<ulong, int> Index = [];
        public readonly List<(int From, int To)> Edges = [];
        public readonly HashSet<ulong> Cycle = [];
    }

    /// <summary>The dispatcher's (this CPU's thread).</summary>
    private readonly RegionScratch _scratch = new();

    /// <summary>A native worker's (<see cref="s_lateRegion"/>).</summary>
    [ThreadStatic] private static RegionScratch? t_scratch;

    /// <summary>
    /// The native worker makes a block's region (<see cref="Region"/>)
    /// before it compiles it, not the dispatcher when it translates the block; the dispatcher takes
    /// the region in when it first finds the code ready (<see cref="TakeLate"/>). Only for regions
    /// in one page (CSLINUX_BBJIT_PAGES=0), workers of the CPU's own (not a shared arena), and not
    /// with shadow runs. CSLINUX_BBJIT_LATEREGION=0: the dispatcher makes it, in Lookup.
    /// </summary>
    /// <summary>Late regions in an SMP guest's shared arena too (CSLINUX_BBJIT_LATESHARED=0 turns them off there).</summary>
    private static readonly bool s_lateShared = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_LATESHARED") != "0";

    private static readonly bool s_lateRegion = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_LATEREGION") != "0";

    /// <summary>
    /// The pcs the dispatcher translated, for a worker's <see cref="Region"/> (which cannot read
    /// <see cref="_byPc"/>): direct-mapped by pc, never cleared. A pc wrongly taken as known or
    /// not only changes the region's shape. Made at the first late region (512 KB), before a
    /// worker can read it.
    /// </summary>
    private ulong[]? _known;

    private const int KnownBits = 16;

    private static ulong[] NewKnown()
    {
        var t = new ulong[1 << KnownBits];
        Array.Fill(t, ulong.MaxValue);
        return t;
    }

    private static int KnownIndex(ulong pc) => (int)((pc >> 2) * 0x9E3779B97F4A7C15UL >> (64 - KnownBits));

    /// <summary>
    /// A bit per page of guest memory: set once the write TLB took the page (<see cref="SetTlb"/>),
    /// cleared when <see cref="Protect"/> drops its write entries. A page whose bit is clear has
    /// no write entry or line, so a page that comes to hold code (most never had one: program text)
    /// does not need both ways of the write TLB looked through.
    /// </summary>
    private readonly ulong[] _wrote;
    /// <summary>The sets in <see cref="_filled"/> (each listed once), by bit.</summary>
    private readonly ulong[] _filledBits = new ulong[L.TlbSets / 64];
    private ulong _gen = 1, _flushes = 1;

    /// <summary>The struct kw_cpu of the current run, and the guest pc.</summary>
    private ulong _cpu, _pc;

    private readonly ConcurrentQueue<Block> _queue = new();
    /// <summary>Blocks the guest keeps reaching while they wait: compiled first.</summary>
    private readonly ConcurrentQueue<Block> _hot = new();
    private int _working;
    private long _compileTicks;

    private Counters _c;

    private struct Counters
    {
        public int Translated, Refused, Dropped, Resets, Misses, LookupFails;
        public long GuestInsns, Native, Kwemu, Guards;
        public long TlbFullClears, TlbClears;
        public long Wakes, FirstTier, ColdWaiting, PgdReturns, Restored, Parked, Unparked, Native2, Adopted, Calls, KwemuCalls, ColdCalls, ExitKwemu, ExitBudget, ExitNext, LateDropped, LateTaken;
    }

    private struct FetchWalk
    {
        public ulong Vpn, Lin, Flushes;
    }

    private sealed class CodePage(byte[] copy, ulong flushes)
    {
        public readonly List<Block> Blocks = [];
        public readonly byte[] Copy = copy;
        public ulong Checked = flushes;
        /// <summary>Taken out of the pages (DropPage, a reset): a block that names it looks its page up again.</summary>
        public bool Dropped;
        /// <summary>The 64-byte lines its translations were made from (bit i: bytes 64i to 64i+63): those it compares.</summary>
        public ulong Lines;
    }

    /// <summary>
    /// Adds the lines of n instructions at pc (and the 16 after, which an exclusive load's
    /// translation looks at) to the lines page p compares, taking a new copy of those it did not.
    /// </summary>
    private void Mark(CodePage p, ulong lin, ulong pc, int n)
    {
        int first = (int)(pc & 0xfff) >> 6, last = (int)Math.Min((pc & 0xfff) + 4 * (ulong)(n + 16), PageSize) - 1 >> 6;
        ulong lines = (ulong.MaxValue >> (63 - last + first)) << first, add = lines & ~p.Lines;
        p.Lines |= lines;
        for (; add != 0; add &= add - 1)
        {
            int i = BitOperations.TrailingZeroCount(add);
            new ReadOnlySpan<byte>(_base + lin + 64 * (ulong)i, 64).CopyTo(p.Copy.AsSpan(64 * i, 64));
        }
    }

    /// <summary>The translation of the code at a pc.</summary>
    /// <summary>The blocks of a virtual page, and the linear page it was last found to map and when.</summary>
    private sealed class VPage(ulong* cell)
    {
        public readonly List<Block> Blocks = [];
        /// <summary>Unmanaged, for translated code: <see cref="Gen"/>.</summary>
        public ulong* Cell = cell;
        /// <summary>The flush generation <see cref="Lin"/> was checked in (0: none): its blocks from Lin run until the next.</summary>
        public ulong Gen { get => *Cell; set => *Cell = value; }
        public ulong Lin;
        /// <summary>Its virtual page number.</summary>
        public ulong Vpn;
        /// <summary>Counts the kernel's flushes of the page (in any address space): a check kept from before one is not taken again.</summary>
        public uint Flushed;
    }

    // The cells of the pages: one that a page no longer uses can be in jump cache entries until the
    // next epoch; then it is used again.
    private const int CellChunk = 4096;
    private readonly List<nint> _cellChunks = [];
    private readonly Stack<nint> _freeCells = [], _retiredCells = [];
    private int _cellsUsed = CellChunk;

    private ulong* NewCell()
    {
        if (_freeCells.TryPop(out nint c)) return (ulong*)c;
        if (_cellsUsed == CellChunk)
        {
            _cellChunks.Add((nint)NativeMemory.AllocZeroed(CellChunk * sizeof(ulong)));
            _cellsUsed = 0;
        }
        return (ulong*)_cellChunks[^1] + _cellsUsed++;
    }

    private void RetireCell(ulong* cell)
    {
        *cell = 0;
        _retiredCells.Push((nint)cell);
    }

    /// <summary>The regions over more than one page, by the other virtual pages they are in.</summary>
    private readonly Dictionary<ulong, List<Block>> _extra = [];

    /// <summary>Whether the other pages of b's region map the linear pages it was translated from, as they were.</summary>
    private bool PagesHold(ulong cpu, Block b)
    {
        foreach (var (vpn, lin) in b.Pages!)
            if (!FetchPage(cpu, vpn << 12, out ulong l) || l != lin || !Unchanged(lin)) return false;
        return b.Gen != Dead;
    }

    private sealed class Block(ulong pc, ulong lin, Insn[]? code)
    {
        public readonly ulong Pc = pc;
        /// <summary>The linear address of the page the code is in.</summary>
        public readonly ulong Lin = lin;
        /// <summary>Its instructions; null: kwemu runs the first.</summary>
        public Insn[]? Code = code;
        /// <summary>The other blocks of its region (in its page, reached from it by direct branches), compiled with it.</summary>
        public (ulong Pc, Insn[] Code)[]? More;
        /// <summary>The instructions of the first block.</summary>
        public readonly int N = code?.Length ?? 0;
        /// <summary><see cref="Dead"/> once dropped.</summary>
        public ulong Gen;
        /// <summary>The epoch it was last put in the dispatcher's jump cache in (<see cref="Cache"/>).</summary>
        public ulong Cached;
        public VPage? VP;
        /// <summary>The page of translations its code is in (Lin's), while it has code.</summary>
        public CodePage? Page;
        /// <summary>Its generation cell: its page's (<see cref="VPage.Cell"/>), or its own if its region spans pages.</summary>
        public ulong* Cell;
        /// <summary>The other pages its region's code is in (virtual page, linear page), if any.</summary>
        public (ulong Vpn, ulong Lin)[]? Pages;
        public volatile bool Ready;
        /// <summary>1 once a thread compiles it (it may be in both queues).</summary>
        public int Claimed;
        /// <summary>Times it was found not ready.</summary>
        public int Waits;
        public nint Fn;
        /// <summary>Its x64 code (<see cref="NativeEmitter"/>), if it has some.</summary>
        public nint Native;
        /// <summary>
        /// x64 code only: where its entry jumps once guarded (<see cref="Guard"/>), and the arena's
        /// generation the code is in.
        /// </summary>
        public nint Stale;
        public int ArenaGen;
        /// <summary>Its entry jumps to <see cref="Stale"/>: links to it stop there.</summary>
        public bool Guarded;
        public object? Target;
        public Func<nint, ulong>? Del;
        /// <summary>No instruction writes memory or ends in an SVC (<see cref="Shadow"/> checks only these on an SMP machine).</summary>
        public bool Pure = code != null && Array.TrueForAll(code, i => !i.Stores && i.Op != Op.Svc);
        public uint[]? Words;
        /// <summary>The words of the region's other blocks (<see cref="More"/> goes once the code is made), for a divergence bundle.</summary>
        public (ulong Pc, uint[] Words)[]? MoreWords;
        /// <summary>A shadow run checked it (sampled mode checks each translation's first run).</summary>
        public bool Shadowed;
        /// <summary>The <see cref="_resetGen"/> it was made in: the native worker drops it after a reset.</summary>
        public int ResetGen;
        /// <summary>
        /// Its region is made by the native worker (<see cref="s_lateRegion"/>), and the dispatcher
        /// has not taken it in yet (<see cref="TakeLate"/>).
        /// </summary>
        public bool Late;
        /// <summary>
        /// The region's other blocks (<see cref="Late"/>): their instructions, and the words the
        /// worker read for them, which run on past the block where <see cref="Mark"/>'s lines do
        /// (an exclusive load's translation looks at the 16 after: <see cref="Rerunnable"/>).
        /// </summary>
        public (ulong Pc, int N, uint[] Words)[]? LateWords;
    }

    private const ulong Dead = ulong.MaxValue;

    /// <summary>
    /// size zeroed bytes on a cache line's boundary. Not AlignedAlloc and Clear, which would write
    /// every page: a large block from calloc is fresh zero pages, which cost nothing until used.
    /// </summary>
    private static byte* Zeroed(nuint size)
    {
        byte* block = (byte*)NativeMemory.AllocZeroed(size + 64);
        byte* p = (byte*)((nuint)block + 64 & ~(nuint)63);
        ((nint*)p)[-1] = (nint)block;
        return p;
    }

    private static void FreeZeroed(void* p)
    {
        if (p != null) NativeMemory.Free((void*)((nint*)p)[-1]);
    }

    private BlockCpu(Machine machine, FuncRef run, FuncRef setPgd, FuncRef flushAll, FuncRef flushRange, SharedCode? shared, bool interp = false)
    {
        _machine = machine;
        _interp = interp;
        if (interp)
        {
            _slots = NewSlots();
            _links = (Link*)NativeMemory.AllocZeroed((nuint)SlotBytes << (SlotBits + 1));
            _slotLin = new ulong[1 << SlotBits];
            _slotUsed = new ulong[1 << SlotBits];
            _slotChecked = new ulong[1 << SlotBits];
            Array.Fill(_slotLin, InvalidTag);
            _hits = new PageHit[Hits];
        }
        _warmup = s_warmup >= 0 ? s_warmup : Math.Max(0, machine.Config.JitWarmup);
        _shared = shared;
        _base = machine.Memory.Base;
        _size = machine.Memory.Size;
        _wrote = new ulong[(_size / PageSize + 63) / 64];
        _run = run;
        _setPgd = setPgd;
        _flushAll = flushAll;
        _flushRange = flushRange;
        // x64 code in the shared arena's form finds this CPU's jump cache and link slots past the
        // state (L.XJump): zeroed pages, touched only as used.
        nuint size = shared != null && s_tablesInState ? (nuint)L.SizeWithTables : L.Size;
        _s = Zeroed(size);
        if (IlBackEnd) _native = (ulong*)Zeroed(32 << JumpBits);
        if (NativeCode.Supported && !interp)
        {
            bool one = shared != null && s_sharedArena;
            if (one) (_nc, _arenaSeen) = shared!.Arena(MakeShared);
            else _nc = new NativeCode((long)(delegate* unmanaged<nint, ulong, int, nint>)&MissNative, (long)(delegate* unmanaged<nint, uint, int, int>)&HelperNative, NativeCode.SizeFor(machine.Config.JitCodeBytes), (long)(delegate* unmanaged<nint, nint, nint>)&FailNative)
            {
                Smp = shared != null,
            };
            _xjump = _nc.Shared ? (ulong*)(_s + L.XJump) : (ulong*)Zeroed(32 << JumpBits);
            if (!_nc.Shared) _nc.AddStaleStub((long)_xjump);
            _ring = JitCrash.NewRing();
            UseArena();
            if (Environment.GetEnvironmentVariable("CSLINUX_BBJIT_INJECT") == "nre") JitCrash.TestRuntimeFault();
            _threshold = s_nativeThreshold;
        }
        *(ulong*)(_s + L.Gen) = _gen;
        *(ulong*)(_s + L.LinkGen) = 1;
        *(nint*)(_s + L.Jump) = (nint)_native;
        *(ulong*)(_s + L.Epoch) = _epoch;
        _self = GCHandle.Alloc(this, GCHandleType.Weak);
        *(nint*)(_s + L.Self) = GCHandle.ToIntPtr(_self);
        ClearTlb();
    }

    /// <summary>
    /// Why <see cref="Install(Machine)"/> would leave the guest's code to the interpreter on this host, or null:
    /// asked by making the memory for code and giving it back. <paramref name="detail"/>: what is made of the guest's code.
    /// </summary>
    public static HostFeatureLack? WhyNot(out string? detail)
    {
        detail = null;
        if (NativeCode.WhyNot() is { } lack)
        {
            if (!RuntimeFeature.IsDynamicCodeSupported)
                return lack.Status == HostFeatureStatus.NotImplemented ? lack with { Reason = lack.Reason + ", so the guest's CPU is interpreted, which is slower" } : lack;
            detail = $"through .NET's JIT, with one guest CPU only: {lack.Reason}";
            return null;
        }
        try
        {
            new NativeCode((long)(delegate* unmanaged<nint, ulong, int, nint>)&MissNative, (long)(delegate* unmanaged<nint, uint, int, int>)&HelperNative, NativeCode.SizeFor(NativeCode.DefaultSize), (long)(delegate* unmanaged<nint, nint, nint>)&FailNative).Dispose();
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("bbjit:", StringComparison.Ordinal))
        {
            return HostFeatureLack.NeedsSetup($"the system refuses memory for machine code ({e.Message})",
                OperatingSystem.IsMacOS() ? "sign the executable with the com.apple.security.cs.allow-jit entitlement"
                : OperatingSystem.IsWindows() ? "let the process make code (Arbitrary Code Guard forbids it), and give it 1 GiB of address space"
                : "let the process map executable memory (SELinux's execmem, vm.memfd_noexec) and 1 GiB of address space (ulimit -v)");
        }
        detail = NativeCode.IsArm64 ? "arm64 machine code" : "x64 machine code";
        return null;
    }

    /// <summary>
    /// Puts the CPU in the kernel's table, in place of kwemu's functions; null where this runtime
    /// cannot generate code. Throws when the kernel has no such functions at its slots.
    /// </summary>
    public static BlockCpu? Install(Machine machine) =>
        Install(machine, machine.Kernel.__indirect_function_table, KwRunSlot, null);

    /// <summary>
    /// As <see cref="Install(Machine)"/>, for the kernel instance whose table is given, with kw_run at
    /// <paramref name="runSlot"/> and the other three after it. shared: the machine's other CPUs'
    /// code changes (an SMP machine has one CPU per instance, each with its own translations); also
    /// makes the code order its memory accesses for other CPUs (barriers, LDAR/STLR).
    /// </summary>
    public static BlockCpu? Install(Machine machine, Table table, int runSlot, SharedCode? shared) =>
        Install(machine, table, runSlot, shared, interp: false);

    private static BlockCpu? Install(Machine machine, Table table, int runSlot, SharedCode? shared, bool interp)
    {
        // Under NativeAOT only the native code path runs: blocks it refuses stay with the guest CPU.
        if (!interp && !RuntimeFeature.IsDynamicCodeSupported && !NativeCode.Supported) return null;
        // The IL back end has no barriers: other CPUs need native code.
        if (shared != null && !NativeCode.Supported) return null;
        uint KwRunSlot = (uint)runSlot, KwSetPgdSlot = KwRunSlot + 1, KwFlushTlbAllSlot = KwRunSlot + 2, KwFlushTlbRangeSlot = KwRunSlot + 3;
        if (table.Size <= KwFlushTlbRangeSlot) throw new InvalidOperationException($"the kernel's table ends before slot {KwFlushTlbRangeSlot}");
        FuncRef? Slot(uint slot, string name) => table.Get(slot) is FuncRef f && f.Name == name ? f : null;
        var run = Slot(KwRunSlot, "kw_run");
        var setPgd = Slot(KwSetPgdSlot, "kw_set_pgd");
        var flushAll = Slot(KwFlushTlbAllSlot, "kw_flush_tlb_all");
        var flushRange = Slot(KwFlushTlbRangeSlot, "kw_flush_tlb_range");
        // The slots are the generated constants of the kernel build: a kernel whose functions are
        // not there was built differently from the package, and running it interpreted would hide that.
        if (run == null || setPgd == null || flushAll == null || flushRange == null)
            throw new InvalidOperationException($"the kernel's table has no kw_run, kw_set_pgd, kw_flush_tlb_all and kw_flush_tlb_range at slots {KwRunSlot}..{KwFlushTlbRangeSlot}");
        BlockCpu cpu;
        try
        {
            cpu = new BlockCpu(machine, run, setPgd, flushAll, flushRange, shared, interp);
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("bbjit:", StringComparison.Ordinal))
        {
            // The host refuses executable memory (SELinux execmem, vm.memfd_noexec, Windows ACG, a
            // macOS app without the allow-jit entitlement): the guest CPU interprets instead.
            Console.Error.WriteLine($"cslinux: no block JIT, the guest CPU interprets ({e.Message})");
            return null;
        }
        table.Set(KwRunSlot, interp
            ? new FuncRef((nint)(delegate*<object, long, long, int>)&RunInterpEntry, cpu, run.TypeId, "interp.kw_run")
            : new FuncRef((nint)(delegate*<object, long, long, int>)&RunEntry, cpu, run.TypeId, "bbjit.kw_run"));
        if (shared != null)
        {
            // The SMP kernel's hooks name the CPU (its struct kw_cpu) first: kw_set_pgd(cpu, pgd),
            // kw_flush_tlb_all(cpu). The one-CPU entries would drop pgd (and the CPU), and the
            // kernel would take whatever its argument registers held (a host address under the
            // .NET JIT on arm64).
            table.Set(KwSetPgdSlot, new FuncRef((nint)(delegate*<object, long, long, void>)&SetPgdEntrySmp, cpu, setPgd.TypeId, "bbjit.kw_set_pgd"));
            table.Set(KwFlushTlbAllSlot, new FuncRef((nint)(delegate*<object, long, void>)&FlushAllEntrySmp, cpu, flushAll.TypeId, "bbjit.kw_flush_tlb_all"));
        }
        else
        {
            table.Set(KwSetPgdSlot, new FuncRef((nint)(delegate*<object, long, void>)&SetPgdEntry, cpu, setPgd.TypeId, "bbjit.kw_set_pgd"));
            table.Set(KwFlushTlbAllSlot, new FuncRef((nint)(delegate*<object, void>)&FlushAllEntry, cpu, flushAll.TypeId, "bbjit.kw_flush_tlb_all"));
        }
        table.Set(KwFlushTlbRangeSlot, new FuncRef((nint)(delegate*<object, long, long, long, void>)&FlushRangeEntry, cpu, flushRange.TypeId, "bbjit.kw_flush_tlb_range"));
        return cpu;
    }

    // ---- with host processes that run the guest's code too (Jit/Direct) ------------------

    /// <summary>The pages those may write, which are not translated (several CPUs only), or null.</summary>
    public Direct.CodePages? CodePages { get; private set; }

    /// <summary>Processes run the guest's code too: a run ends before an IC IVAU, with EvBudget and <see cref="Refused"/>.</summary>
    public bool WithProcesses { get; private set; }

    /// <summary>Has processes run the guest's code too; <paramref name="pages"/> with several CPUs.</summary>
    public void ShareWithProcesses(Direct.CodePages? pages)
    {
        WithProcesses = true;
        CodePages = pages;
        // kwemu alone would run an IC IVAU among the first instructions without a word to anyone.
        _warmup = 0;
    }

    /// <summary>The program met something that it has to go on in a process for; whoever asks clears it.</summary>
    public bool Refused { get; set; }

    private bool _freed;

    /// <summary>Gives back the state's memory; the CPU must not run again.</summary>
    public void Free()
    {
        // A machine may be disposed of more than once.
        if (_freed) return;
        _freed = true;
        NativeEmitter.WriteCounts();
        if (s_trace)
            foreach (var (pc, n) in _coldHist.OrderByDescending(p => p.Value).Take(40))
                Console.Error.WriteLine($"bbjit: cold {pc:x} {n} [{(_coldWords.TryGetValue(pc, out var w) ? $"{w.Item1:x8} {w.Item2:x8} {w.Item3:x8} {w.Item4:x8} {w.Item5:x8} {w.Item6:x8}" : "?")}]");
        if (s_trace && _nc != null && NativeCode.IsArm64) Console.Error.WriteLine($"bbjit: arm64 sites {_nc.SiteCount} linked {_nc.Links} far {_nc.FarLinks}");
        else if (s_trace && _nc != null) Console.Error.WriteLine($"bbjit: x64 {(BlockEmitter.s_count ? $"static exits {*(long*)(_s + L.Entries)} relinked {*(long*)(_s + L.Entries + 8)} dynamic {*(long*)(_s + L.Entries + 16)} missed {*(long*)(_s + L.Entries + 24)} tlb {*(long*)(_s + L.Entries + 48)} " : "")}sites {_nc.SiteCount} linked {_nc.Links} unaligned {_nc.UnalignedLinks} guards {_nc.UnalignedGuards}");
        if (s_trace && _nc != null) Console.Error.WriteLine($"bbjit: {(NativeCode.IsArm64 ? "arm64" : "x64")} code {_nc.Used} bytes for {_c.GuestInsns} guest instructions translated ({(double)_nc.Used / Math.Max(1, _c.GuestInsns):F1} a guest instruction), {TimeSpan.FromTicks(_compileTicks).TotalMilliseconds:F0} ms to emit, {CodeCheck.Checked} regions checked ({CodeCheck.Refused} refused, {TimeSpan.FromTicks(CodeCheck.Ticks).TotalMilliseconds:F0} ms)");
        // What the process allocated and how long collections stopped every thread (the guest's too).
        if (s_trace) Console.Error.WriteLine($"bbjit: gc allocated {GC.GetTotalAllocatedBytes() >> 20} MB, collections {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, paused {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms");
        if (s_trace)
        {
            // Why collections came often, if they did: a high memory load (the GC then collects
            // gen2 aggressively) or a large object heap that keeps filling its budget.
            var gi = GC.GetGCMemoryInfo(GCKind.Any);
            Console.Error.WriteLine($"bbjit: gc last gen{gi.Generation} heap {gi.HeapSizeBytes >> 20} MB (loh {gi.GenerationInfo[3].SizeAfterBytes >> 20} MB) committed {gi.TotalCommittedBytes >> 20} MB load {gi.MemoryLoadBytes >> 20}/{gi.HighMemoryLoadThresholdBytes >> 20} MB available {gi.TotalAvailableMemoryBytes >> 20} MB");
        }
        if (s_trace) Console.Error.WriteLine($"bbjit: guards {_c.Guards} unlinks " + string.Join(' ', _unlinks.Select(kv => $"{kv.Key} {kv.Value}")));
        if (s_trace) Console.Error.WriteLine($"bbjit: {(BlockEmitter.s_count ? $"entries {*(long*)(_s + L.Entries)} loops {*(long*)(_s + L.Entries + 8)} out-other {*(long*)(_s + L.Entries + 16)} out-dyn {*(long*)(_s + L.Entries + 24)} out-cond {*(long*)(_s + L.Entries + 32)} out-bl {*(long*)(_s + L.Entries + 40)} " : "")}calls {_c.Calls} next {_c.ExitNext} kwemu-exits {_c.ExitKwemu} budget {_c.ExitBudget} cold {_c.ColdCalls} waiting {_c.ColdWaiting} pgd-returns {_c.PgdReturns} restored {_c.Restored} parked {_c.Parked} unparked {_c.Unparked} kwemu-calls {_c.KwemuCalls} native {_c.Native} interp {_c.Kwemu} first-tier {_c.FirstTier} resets {_c.Resets} misses {_c.Misses} lookup-fails {_c.LookupFails} tlb-clears {_c.TlbClears} full {_c.TlbFullClears} translated {_c.Translated} x64 {_c.Native2} adopted {_c.Adopted} late-taken {_c.LateTaken} late-dropped {_c.LateDropped} wakes {_c.Wakes}");
        if (s_shadow) Console.Error.WriteLine($"bbjit: shadow runs {ShadowRuns} divergences {Divergences}{(_quarantine is { Count: > 0 } q ? " quarantined " + string.Join(' ', q.Select(p => p.ToString("x"))) : "")}");
        StopNative();
        JitCrash.Unregister(_crashSlot);
        if (_ring != null) NativeMemory.Free(_ring);
        if (_self.IsAllocated) _self.Free();
        // Another CPU's workers write the link slots of every CPU on a shared arena (ZeroCells):
        // this one's go from its list before the state that holds them is freed.
        if (_nc is { Shared: true }) _nc.DropCpuSlots((ulong*)(_s + L.Slots));
        FreeZeroed(_s);
        FreeZeroed(_native);
        if (_nc != null)
        {
            if (!_nc.Shared) _nc.Dispose();
            if (!_nc.Shared) FreeZeroed(_xjump);
        }
        foreach (nint chunk in _cellChunks) NativeMemory.Free((void*)chunk);
        _cellChunks.Clear();
        if (_slots != null) NativeMemory.AlignedFree(_slots);
        if (_links != null) NativeMemory.Free(_links);
    }

    /// <summary>Whether the code is in an arena of this CPU's own (else in one with the machine's other CPUs).</summary>
    public bool OwnCode => _nc is { Shared: false };

    public GuestJitStats Stats(bool enabled) => new(
        enabled,
        _c.Translated,
        _byPc.Count,
        _c.Dropped,
        _c.Refused,
        0,
        TimeSpan.FromTicks(Interlocked.Read(ref _compileTicks)))
    {
        GuestInstructions = _c.GuestInsns,
        NativeInstructions = _c.Native,
        InterpretedInstructions = _c.Kwemu,
        FirstTierInstructions = _c.FirstTier,
        CodeBytes = _freed ? 0 : _nc?.Used ?? 0,
        Resets = _c.Resets,
    };

    // ---- the table's entries ---------------------------------------------------

    private static int RunEntry(object self, long cpu, long regs) => (int)Unsafe.As<BlockCpu>(self).Run((ulong)cpu, (ulong)regs);

    private static void SetPgdEntry(object self, long pgd)
    {
        var c = Unsafe.As<BlockCpu>(self);
        ((delegate*<object, long, void>)c._setPgd.Fn)(c._setPgd.Instance, pgd);
        c.FlushAll(pgd);
    }

    private static void FlushAllEntry(object self)
    {
        var c = Unsafe.As<BlockCpu>(self);
        ((delegate*<object, void>)c._flushAll.Fn)(c._flushAll.Instance);
        c.FlushAll();
    }

    private static void SetPgdEntrySmp(object self, long cpu, long pgd)
    {
        var c = Unsafe.As<BlockCpu>(self);
        ((delegate*<object, long, long, void>)c._setPgd.Fn)(c._setPgd.Instance, cpu, pgd);
        c.FlushAll(pgd);
    }

    private static void FlushAllEntrySmp(object self, long cpu)
    {
        var c = Unsafe.As<BlockCpu>(self);
        ((delegate*<object, long, void>)c._flushAll.Fn)(c._flushAll.Instance, cpu);
        c.FlushAll();
    }

    private static void FlushRangeEntry(object self, long cpu, long start, long end)
    {
        var c = Unsafe.As<BlockCpu>(self);
        ((delegate*<object, long, long, long, void>)c._flushRange.Fn)(c._flushRange.Instance, cpu, start, end);
        c.FlushRange((ulong)start, (ulong)end);
    }

    private int Kwemu(ulong cpu, ulong regs) => ((delegate*<object, long, long, int>)_run.Fn)(_run.Instance, (long)cpu, (long)regs);

    // ---- memory ------------------------------------------------------------------

    private ulong Le64(ulong a) => *(ulong*)(_base + a);
    private uint Le32(ulong a) => *(uint*)(_base + a);
    private void Put64(ulong a, ulong v) => *(ulong*)(_base + a) = v;
    private void Put32(ulong a, uint v) => *(uint*)(_base + a) = v;

    private ref long Budget => ref *(long*)(_s + L.Budget);
    private ref int Reason => ref *(int*)(_s + L.Reason);
    private ulong* X => (ulong*)(_s + L.X);

    // ---- the run loop --------------------------------------------------------------

    /// <summary>kw_run(cpu, regs): runs guest code from regs until an event, and returns its kind.</summary>
    public uint Run(ulong cpu, ulong regs)
    {
        if (cpu > _size - 64 || regs > _size - (RegsV + 512) || (regs & 15) != 0)
            throw new InvalidOperationException($"bbjit: struct kw_cpu at {cpu:x} or kw_regs at {regs:x} is outside the memory");
        _cpu = cpu;
        if (_shared != null && _shared.Seq != _sharedSeen) CatchUp();
        if (_nc != null && _nc.Shared && _shared!.ArenaNo != _arenaSeen) Reset();
        // The entry reads the pc as a branch does (LoadRegs), kwemu's also before it stops at once
        // for the budget or an interrupt: struct kw_regs never holds a tagged pc after kw_run.
        ulong pc0 = Le64(regs + RegsPC);
        if (A64.Untag(pc0) != pc0) Put64(regs + RegsPC, A64.Untag(pc0));
        ulong left = Le64(cpu + CpuBudget);
        if (left == 0) return Event(cpu, EvBudget, 0);
        int* irq = IrqWord(cpu);
        if (*irq != 0) return Event(cpu, EvInterrupt, left);
        *(nint*)(_s + L.Irq) = (nint)irq;
        *(nint*)(_s + L.VRegs) = (nint)(_base + regs + RegsV);
        LoadRegs(regs);
        _linkSite = 0;
        if (_warmup > 0)
        {
            // The first instructions of a machine (its boot, a short command) run on kwemu alone.
            ulong before = left;
            bool more = KwemuRun(cpu, regs, ref left, (int)Math.Min(Math.Min(left, (ulong)_warmup), int.MaxValue), out uint wev);
            _warmup -= (long)(before - left);
            if (!more) return wev;
        }
        int turns = 0;
        while (true)
        {
            if (left == 0)
            {
                StoreRegs(regs);
                return Event(cpu, EvBudget, 0);
            }
            if ((++turns & 255) == 0 && _machine.Exited) throw StackDropped.Instance;
            // Code another CPU changed (IC IVAU) is taken here: at every return to the dispatcher,
            // which an ISB is (Translate), as a context synchronization event takes it on hardware.
            if (_shared != null && _shared.Seq != _sharedSeen) CatchUp();
            if (_nc != null && _nc.Shared && _shared!.ArenaNo != _arenaSeen) Reset();
            if (s_trace && (++_watch & ((1 << 22) - 1)) == 0) Console.Error.WriteLine($"bbjit: watch pc {_pc:x} cold {_c.ColdCalls} kwemu {_c.KwemuCalls} calls {_c.Calls} exits {_c.ExitKwemu} native {_c.Native}");
            var b = Lookup(cpu, _pc);
            // The exit that came here asked to be linked to the code for _pc.
            int site = _linkPc == _pc ? _linkSite : 0;
            _linkSite = 0;
            if (b == null || !b.Ready)
            {
                if (b != null && b.N > 0 && ++b.Waits == Impatient)
                {
                    // To the front: of the native worker's queue if there is one (IL would keep the
                    // block from native code for good: a claimed block is made once), else of IL's.
                    if (_nc != null && s_async) NativeEnqueue(b, hot: true);
                    else if (IlBackEnd) Enqueue(b, hot: true);
                }
                // Made but not ready yet (queued for native code): kwemu runs it meanwhile.
                if (b != null) _c.ColdWaiting++;
                if (!Cold(cpu, regs, ref left, out uint ev)) return ev;
                continue;
            }
            if (b.Late && !TakeLate(b))
            {
                // Translated again at the next lookup, from the page as it is now (a block that
                // is out of its page's lists already is still found by pc, and run again if its
                // page holds what it held: Lookup).
                if (_byPc.TryGetValue(b.Pc, out var cur) && cur == b) _byPc.Remove(b.Pc);
                Forget(b);
                _c.LateDropped++;
                continue;
            }
            int ji = JumpIndex(_pc);
            if (b.Native != 0)
            {
                // Code the native worker added since this thread last ran new code: made visible.
                int published = Volatile.Read(ref _published);
                if (published != _synced)
                {
                    _synced = published;
                    _nc!.Synchronize();
                }
                if (_nc!.Shared && (NativeCode.IsArm64 ? *(uint*)b.Native != Arm64Emitter.GuardNop : *(byte*)b.Native != NativeEmitter.GuardNop[0]))
                {
                    // Another CPU found the code it was made from changed (DropPage): made again
                    // here from the page as it is now.
                    if (_byPc.TryGetValue(b.Pc, out var cur) && cur == b) _byPc.Remove(b.Pc);
                    Forget(b);
                    continue;
                }
                // It holds (Lookup found it so): links into it run it again.
                Unguard(b);
                if (_xjump[4 * ji] != (_pc ^ _epoch)) CacheX(b, ji);
                if (site != 0) LinkSite(site - 1, b);
            }
            else if (b.Fn != 0 && _native[4 * ji] != (_pc ^ _epoch)) CacheNative(b, ji);
            if (ShadowDue(b))
            {
                // Run both ways and compared (BlockCpu.Shadow.cs): kwemu's result stands.
                if (!Shadow(b, cpu, regs, ref left)) return Le32(cpu + CpuEvKind);
                if (*irq != 0)
                {
                    StoreRegs(regs);
                    return Event(cpu, EvInterrupt, left);
                }
                continue;
            }
            long lim = (long)Math.Min(left, (ulong)MaxRun);
            Budget = lim;
            *(ulong*)(_s + L.Counter) = Le64(cpu + CpuICount) + (ulong)lim;
            if (_ring != null) JitCrash.Record(_ring, _pc, b.Native);
            if (s_injectCrash && b.Native != 0 && b.Words != null && Array.Exists(b.Words, w => (w & ~31u) == InjectWord))
                ((delegate* unmanaged<void>)_nc!.FaultForTest())();
            ulong next = Invoke(b);
            _linesDirty = true;
            int reason = Reason;
            Reason = 0;
            if (*(int*)(_s + L.LinkSite) is int ls and not 0)
            {
                *(int*)(_s + L.LinkSite) = 0;
                if (reason == Exit.Next)
                {
                    _linkSite = ls;
                    _linkPc = next;
                    _linkArena = _nc!.Generation;
                }
            }
            _c.Calls++;
            if (reason == Exit.Kwemu) _c.ExitKwemu++; else if (reason == Exit.Budget) _c.ExitBudget++; else if (reason == Exit.Next) _c.ExitNext++;
            // Blocks that only charge their instructions (NativeEmitter.BudgetChecks) may take the
            // budget below zero: what they ran past it is spent, the slice is over.
            ulong ran = (ulong)(lim - Budget);
            left = ran >= left ? 0 : left - ran;
            _c.Native += (long)ran;
            Put64(cpu + CpuICount, Le64(cpu + CpuICount) + ran);
            _pc = next;
            switch (reason)
            {
                case Exit.Next:
                    if (*irq != 0)
                    {
                        StoreRegs(regs);
                        return Event(cpu, EvInterrupt, left);
                    }
                    break;
                case Exit.Budget:
                    // The block charges more than the budget left (its own instructions, or on x64 a
                    // way on through others, NativeEmitter.BudgetCharges): the first tier or kwemu
                    // runs what fits, so the slice goes on to its end.
                    if (left != 0 && !Cold(cpu, regs, ref left, out uint ev)) return ev;
                    break;
                case Exit.Syscall:
                    StoreRegs(regs);
                    return Event(cpu, EvSyscall, left);
                case Exit.Kwemu:
                    if (!KwemuRun(cpu, regs, ref left, ExclusiveRun(cpu), out ev)) return ev;
                    break;
                default:
                    throw new InvalidOperationException("bbjit: exit reason " + reason);
            }
        }
    }

    /// <summary>*cpu->irq_pending, or a zero word when there is none.</summary>
    private int* IrqWord(ulong cpu)
    {
        ulong p = Le64(cpu + CpuIrq);
        if (p == 0 || p > _size - 4 || (p & 3) != 0) return (int*)(_s + L.Zero);
        return (int*)(_base + p);
    }

    private uint Event(ulong cpu, uint kind, ulong left)
    {
        Put64(cpu + CpuBudget, left);
        Put32(cpu + CpuEvKind, kind);
        Put32(cpu + CpuEvAccess, 0);
        Put64(cpu + CpuEvAddr, 0);
        Put64(cpu + CpuEvInsn, 0);
        return kind;
    }

    private void LoadRegs(ulong regs)
    {
        Buffer.MemoryCopy(_base + regs, _s + L.X, 256, 256);
        _pc = A64.Untag(Le64(regs + RegsPC));
        *(uint*)(_s + L.Nzcv) = Le32(regs + RegsNzcv);
        *(int*)(_s + L.FlagKind) = 0;
        // kwemu may have run anything since: the translated code's monitor is clear.
        *(ulong*)(_s + L.ExAddr) = ulong.MaxValue;
        *(ulong*)(_s + L.Tpidr) = Le64(regs + RegsTpidr);
    }

    private void StoreRegs(ulong regs)
    {
        Buffer.MemoryCopy(_s + L.X, _base + regs, 256, 256);
        BlockOps.LoadFlags((nint)_s);
        Put64(regs + RegsPC, _pc);
        Put32(regs + RegsNzcv, *(uint*)(_s + L.Nzcv) & 0xf0000000);
        Put64(regs + RegsTpidr, *(ulong*)(_s + L.Tpidr));
    }

    /// <summary>
    /// Runs the block at pc, which has no translation (yet), up to its end as it would be
    /// translated: on the first tier (Interp) and kwemu for each instruction the first tier does
    /// not take, or (CSLINUX_BBJIT_INTERP=0, shadow runs) on kwemu alone, in stretches that end before each instruction that may store (whose
    /// target is known only once the instructions before it ran). False: that ended in an event.
    /// </summary>
    /// <summary>Blocks the first tier runs one after another before it goes back to the dispatcher (CSLINUX_BBJIT_INTERP=only).</summary>
    private const int Hops = 4096;

    /// <summary>
    /// Counts a run of the block at _pc (page lin) on the first tier for the trace. Apart from
    /// <see cref="Cold"/>: its lambda's closure would be made at every call there.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceCold(ulong lin)
    {
        ref int cc = ref CollectionsMarshal.GetValueRefOrAddDefault(_coldHist, _pc, out bool had);
        cc++;
        // The words as numbers: formatting them here allocated a string for every new pc, which
        // made a traced run's collections (that the trace reports) much more frequent.
        ulong at = lin + (_pc & 0xfff);
        if (!had) _coldWords[_pc] = (Le32(at), Le32(at + 4), Le32(at + 8), Le32(at + 12), Le32(at + 16), Le32(at + 20));
    }

    private bool Cold(ulong cpu, ulong regs, ref ulong left, out uint ev)
    {
        _c.ColdCalls++;
        if ((_pc & 3) != 0 || !FetchPage(cpu, _pc, out ulong lin)) return KwemuRun(cpu, regs, ref left, 1, out ev);
        if (s_trace) TraceCold(lin);
        uint* code = (uint*)(_base + lin + (_pc & 0xfff));
        int n = (int)Math.Min((PageSize - (_pc & 0xfff)) / 4, MaxBlock);
        int k = 0;
        if (s_interp && !s_shadow)
        {
            // The first tier (Interp), with kwemu for each instruction it does not take: only that
            // one, so its target is the only one InvalidateStoreTarget has to find.
            ev = 0;
            // With nothing translated (CSLINUX_BBJIT_INTERP=only) the first tier goes on from block
            // to block itself, without the dispatcher's look-ups, for up to Hops blocks.
            int hops = s_interpOnly ? Hops : 0;
            while (true)
            {
                ulong start = _pc;
                ulong before = left;
                bool ended = Interp(lin, n - k, ref left, ref hops);
                // kwemu counts what it runs itself; CNTVCT_EL0 goes by this count.
                Put64(cpu + CpuICount, Le64(cpu + CpuICount) + (before - left));
                if (!ended)
                {
                    k += (int)((_pc - start) / 4);
                    if (left == 0) return true;
                    if (k < n)
                    {
                        uint w = code[k];
                        if (!KwemuRun(cpu, regs, ref left, 1, out ev)) return false;
                        k++;
                        ended = k >= n || A64.BranchOrSvc(w);
                        if (!ended) continue;
                    }
                }
                if (--hops < 0 || left == 0) return true;
                if (*(int*)*(nint*)(_s + L.Irq) != 0)
                {
                    StoreRegs(regs);
                    ev = Event(cpu, EvInterrupt, left);
                    return false;
                }
                if ((_pc >> 12) != (start >> 12) || k >= n)
                {
                    if ((_pc & 3) != 0 || !FetchPage(cpu, _pc, out lin)) return true;
                }
                code = (uint*)(_base + lin + (_pc & 0xfff));
                n = (int)((PageSize - (_pc & 0xfff)) / 4);
                k = 0;
            }
        }
        while (k < n)
        {
            int j = k;
            while (true)
            {
                uint w = code[j++];
                if (j == n || A64.BranchOrSvc(w))
                {
                    n = j;
                    break;
                }
                if (MayStore(code[j])) break;
            }
            if (!KwemuRun(cpu, regs, ref left, j - k, out ev)) return false;
            k = j;
        }
        ev = 0;
        return true;
    }

    /// <summary>Has kwemu run n instructions from pc (fewer if the budget ends first). False: that ended in an event.</summary>
    private bool KwemuRun(ulong cpu, ulong regs, ref ulong left, int n, out uint ev)
    {
        ev = 0;
        ulong m = Math.Min((ulong)n, left);
        if (m == 0) return true;
        _c.KwemuCalls++;
        if (s_fallbacks != null) CountFallbacks(cpu, m);
        StoreRegs(regs);
        if (WithProcesses && (_pc & 3) == 0 && FetchPage(cpu, _pc, out ulong at) && A64.IsIcIvau(Le32(at + (_pc & 0xfff))))
        {
            Refused = true;
            ev = Event(cpu, EvBudget, left);
            return false;
        }
        InvalidateStoreTarget(cpu);
        Put64(cpu + CpuBudget, m);
        ev = (uint)Kwemu(cpu, regs);
        ulong retired = m - Le64(cpu + CpuBudget);
        left -= retired;
        _c.Kwemu += (long)retired;
        if (ev != EvBudget || retired != m)
        {
            Put64(cpu + CpuBudget, left);
            return false;
        }
        LoadRegs(regs);
        return true;
    }

    // ---- page tables -------------------------------------------------------------

    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128;
    private const int AccRead = 0, AccWrite = 1, AccExec = 2;

    /// <summary>
    /// Translates va for an access as kwemu's page walker does: the linear address of its page, or
    /// false where kwemu would fault (or the tables are outside memory): kwemu runs the access.
    /// </summary>
    private bool Walk(ulong cpu, ulong va, int access, out ulong lin)
    {
        lin = 0;
        va = A64.Untag(va);
        if (va >> 48 != 0) return false;
        ulong physBase = Le64(cpu + CpuPhysBase), table = Le64(cpu + CpuPgd), pte = 0;
        for (int level = 3; ; level--)
        {
            ulong idx = va >> (12 + 9 * level) & 511;
            ulong a = physBase + table + idx * 8;
            if (a < physBase || a > _size - 8) return false;
            ulong e = Le64(a);
            if ((e & PteV) == 0) return false;
            if ((e & (PteR | PteW | PteX)) != 0)
            {
                if (level != 0) return false;
                pte = e;
                break;
            }
            if (level == 0) return false;
            table = (e >> 10 & ((1UL << 44) - 1)) << 12;
        }
        ulong need = access switch
        {
            AccRead => PteR | PteU | PteA,
            AccWrite => PteW | PteU | PteA | PteD,
            _ => PteX | PteU | PteA,
        };
        if ((pte & need) != need || (pte & (PteW | PteR)) == PteW) return false;
        lin = physBase + ((pte >> 10 & ((1UL << 44) - 1)) << 12);
        if (((ulong)_base | lin) % PageSize != 0) return false;
        if (lin < physBase || lin > _size - PageSize) return false;
        return true;
    }

    /// <summary>A TLB miss of translated code: the host address of the access, or 0 to have kwemu run the instruction.</summary>
    internal static nint Miss(nint state, ulong va, int info)
    {
        var c = Unsafe.As<BlockCpu>(GCHandle.FromIntPtr(*(nint*)(state + L.Self)).Target!);
        return c.Fill(va, info & 0xffff, info >> 16 != 0);
    }

    private nint Fill(ulong va, int bytes, bool write)
    {
        ulong vpn = va >> 12;
        if ((va + (ulong)bytes - 1) >> 12 != vpn) return 0;
        int set = (int)(vpn & (L.TlbSets - 1)), h = write ? 16 : 0;
        ulong* first = (ulong*)(_s + L.Tlb + set * L.TlbEntry + h);
        ulong* second = (ulong*)(_s + L.Tlb2 + set * L.TlbEntry + h);
        if (second[0] == vpn)
        {
            (first[0], first[1], second[0], second[1]) = (second[0], second[1], first[0], first[1]);
            return (nint)(first[1] + (va & 0xfff));
        }
        _c.Misses++;
        if (!Walk(_cpu, va, write ? AccWrite : AccRead, out ulong lin)) return 0;
        if (write && _pages.ContainsKey(lin))
        {
            // A store into translated code: its translations go, and kwemu makes the store.
            DropPage(lin);
            return 0;
        }
        if (_snaps != null && !Snapshot(va, lin, write)) return 0;
        // A store into a page with forms of the interpreter: they are unmade, and the page gets no write entry.
        if (write && _interp && StoreOps(lin, va, bytes)) return (nint)(_base + lin + (va & 0xfff));
        SetTlb(vpn, (ulong)_base + lin, write);
        return (nint)(_base + lin + (va & 0xfff));
    }

    private void SetTlb(ulong vpn, ulong page, bool write)
    {
        int set = (int)(vpn & (L.TlbSets - 1)), h = write ? 16 : 0;
        ref ulong bits = ref _filledBits[set >> 6];
        if ((bits & 1UL << set) == 0)
        {
            bits |= 1UL << set;
            if (_filled.Count <= L.TlbSets / 8) _filled.Add((ushort)set);
        }
        if (write)
        {
            ulong n = (page - (ulong)_base) / PageSize;
            _wrote[n / 64] |= 1UL << (int)(n % 64);
        }
        ulong* first = (ulong*)(_s + L.Tlb + set * L.TlbEntry + h);
        ulong* second = (ulong*)(_s + L.Tlb2 + set * L.TlbEntry + h);
        if (first[0] != InvalidTag && first[0] != vpn)
        {
            second[0] = first[0];
            second[1] = first[1];
        }
        first[0] = vpn;
        first[1] = page;
    }

    private void ClearSet(int set)
    {
        foreach (int way in (ReadOnlySpan<int>)[L.Tlb, L.Tlb2])
        {
            ulong* e = (ulong*)(_s + way + set * L.TlbEntry);
            e[0] = InvalidTag;
            e[1] = 0;
            e[2] = InvalidTag;
            e[3] = 0;
        }
    }

    private void ClearTlb()
    {
        for (int i = 0; i < L.TlbSets; i++) ClearSet(i);
        _filled.Clear();
        Array.Clear(_filledBits);
        DropStack();
        _c.TlbFullClears++;
    }

    /// <summary>Drops the native code's stack page (<see cref="L.StackVa"/>) with the TLB entries.</summary>
    private void DropStack()
    {
        *(ulong*)(_s + L.StackVa) = InvalidTag;
        for (int i = 0; i < L.PageLines; i++) *(ulong*)(_s + L.Pages + 16 * i) = InvalidTag;
    }

    /// <summary>
    /// CSLINUX_BBJIT_PGDGEN=1: a return to an address space this CPU left with no flush since takes
    /// its old generation back (<see cref="_pgdGens"/>). Off by default: the kernel reports only the
    /// flushes of the address space loaded on the CPU (arch/wasm mm/tlb.c: flush_tlb_range() and the
    /// others return when vma->vm_mm is not kw_loaded_mm, since kw_set_pgd() drops everything). So a
    /// change to the page tables of an address space that is not loaded (reclaim or migration of its
    /// pages while another runs) comes with no flush here, and its old translations would run
    /// unchecked. Every switch starts a new generation instead, at no measured cost: an SDK
    /// `dotnet run` with the MSBuild server alive and a two-process pipe ping-pong took as long.
    /// </summary>
    private static readonly bool s_pgdGens = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_PGDGEN") == "1";

    /// <summary>
    /// The generation each address space (page table) was left in, while no flush came since: back
    /// in it, its pages' translations run again without being checked (their mappings are as they
    /// were). Any flush clears these (a range flush may be another address space's). One CPU only;
    /// only with CSLINUX_BBJIT_PGDGEN=1 (<see cref="s_pgdGens"/>).
    /// </summary>
    private readonly Dictionary<long, ulong> _pgdGens = [];
    private long _pgd = -1;
    private ulong _genNext = 1;

    private static readonly bool s_pgdCheck = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_PGDCHECK") == "1";

    /// <summary>CSLINUX_BBJIT_PGDCHECK=1: the pages of the generation returned to map what they did.</summary>
    private void CheckPgdReturn()
    {
        foreach (var (vpn, vp) in _vpages)
            if (vp.Gen == _gen && (!Walk(_cpu, vpn << 12, AccExec, out ulong lin) || lin != vp.Lin))
                Console.Error.WriteLine($"bbjit: pgd return: page {vpn << 12:x} no longer maps {vp.Lin:x}");
    }

    /// <summary>
    /// Back in an address space (kw_set_pgd), the pages it checked in its last turns run again
    /// without all their lines being compared (only the first and the last), where a walk of its
    /// page tables finds them mapping what they did and no flush of the virtual page came since (in any address space, <see
    /// cref="VPage.Flushed"/>): pages still mapped where they were are not freed, so their code
    /// changes only by stores, which translated code takes (<see cref="Protect"/>) and an IC IVAU
    /// reports (CTR_EL0.DIC is 0: a program that changes code says so). Walking is what
    /// CSLINUX_BBJIT_PGDGEN=1 lacks: an address space that is not loaded may change with no flush
    /// here. Pages of other address spaces at the same virtual address (one cell each) are taken
    /// back too. A flush of all clears what each kept. One CPU only. CSLINUX_BBJIT_RESTORE=0: off (each
    /// page is compared again at its next run, as for any flush).
    /// </summary>
    private static readonly bool s_restore = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_RESTORE") != "0";
    /// <summary>The pages each address space (page table) left checked, with their flush counts then.</summary>
    private readonly Dictionary<long, List<(VPage Vp, uint Flushed, int Age)>> _spaces = [];
    /// <summary>The pages checked in the loaded address space's turn (and those taken on, by age).</summary>
    private List<(VPage Vp, uint Flushed, int Age)> _seen = [];
    /// <summary>A list <see cref="RestoreSpace"/> reads from and gives back, held in neither <see cref="_seen"/> nor <see cref="_spaces"/>.</summary>
    private List<(VPage Vp, uint Flushed, int Age)> _spare = [];

    /// <summary>
    /// Returns a page is taken on for without a check of its own (CSLINUX_BBJIT_RESTOREAGE, 4):
    /// one that runs then is not seen by the dispatcher, so the pages kept would only grow. After
    /// that it is compared again when it runs, and kept again.
    /// </summary>
    private static readonly int s_restoreAge = int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_RESTOREAGE"), out int a) ? a : 4;
    private long _space = -1;

    /// <summary>Takes the pages kept for the address space now loaded (<see cref="_seen"/>) on in this generation where they hold (<see cref="s_restore"/>).</summary>
    private void RestoreSpace()
    {
        // The list read is kept as the next one written (_spare): a new list at every switch of
        // address space, grown as it filled, was a tenth of what the guest thread allocated.
        var list = _seen;
        _seen = _spare;
        _seen.Clear();
        _spare = list;
        foreach (var (vp, flushed, age) in list)
        {
            if (vp.Flushed != flushed || !_vpages.TryGetValue(vp.Vpn, out var cur) || cur != vp || vp.Gen == _gen) continue;
            if (!_pages.TryGetValue(vp.Lin, out var p) || p.Lines == 0) continue;
            if (!Walk(_cpu, vp.Vpn << 12, AccExec, out ulong lin) || lin != vp.Lin) continue;
            // The first and last lines it was made from as they were: a page used again for other
            // contents differs there (the others are compared when anything is found changed).
            if (!LineHolds(p, lin, BitOperations.TrailingZeroCount(p.Lines)) || !LineHolds(p, lin, 63 - BitOperations.LeadingZeroCount(p.Lines))) continue;
            vp.Gen = _gen;
            if (age + 1 < s_restoreAge) _seen.Add((vp, flushed, age + 1));
            _c.Restored++;
        }
    }

    private bool LineHolds(CodePage p, ulong lin, int i) =>
        new ReadOnlySpan<byte>(_base + lin + 64 * (ulong)i, 64).SequenceEqual(p.Copy.AsSpan(64 * i, 64));

    private void NewGen()
    {
        _gen = ++_genNext;
        *(ulong*)(_s + L.Gen) = _gen;
    }

    /// <summary>Follows kw_set_pgd and kw_flush_tlb_all.</summary>
    private void FlushAll(long pgd = -1)
    {
        _opsFlushes++;
        _hitGen++;
        ClearFilled();
        Unlink("all");
        _flushes++;
        if (s_restore && _shared == null)
        {
            if (pgd < 0)
            {
                _spaces.Clear();
                _seen.Clear();
            }
            else
            {
                if (_space >= 0 && _seen.Count > 0)
                {
                    _spaces[_space] = _seen;
                    _seen = _spaces.Remove(pgd, out var back) ? back : [];
                }
                else
                {
                    _seen.Clear();
                    if (_spaces.Remove(pgd, out var back)) _seen = back;
                }
                _space = pgd;
                NewGen();
                RestoreSpace();
                return;
            }
        }
        // A new generation: the blocks of each page are checked again before they run (Lookup);
        // or, back in an address space, the one it was left in.
        if (pgd >= 0 && s_pgdGens && _shared == null)
        {
            if (_pgd >= 0) _pgdGens[_pgd] = _gen;
            _pgd = pgd;
            if (_pgdGens.Remove(pgd, out ulong g))
            {
                _gen = g;
                *(ulong*)(_s + L.Gen) = _gen;
                _c.PgdReturns++;
                if (s_pgdCheck) CheckPgdReturn();
                return;
            }
        }
        else
        {
            _pgdGens.Clear();
        }
        NewGen();
    }

    /// <summary>Drops the stack page and the base registers' pages of the guest pages first to last.</summary>
    private void DropPages(ulong first, ulong last)
    {
        // The kernel flushes each page it maps (fault-around maps many): most hold no line.
        if (last - first < 256 && !LinesMayHold(first, last)) return;
        ulong stack = PageOf(*(ulong*)(_s + L.StackVa));
        if (stack >= first && stack <= last) *(ulong*)(_s + L.StackVa) = InvalidTag;
        for (int i = 0; i < L.PageLines; i++)
        {
            ulong* line = (ulong*)(_s + L.Pages + 16 * i);
            ulong vpn = PageOf(line[0]);
            if (vpn >= first && vpn <= last) line[0] = InvalidTag;
        }
    }

    /// <summary>
    /// The pages the lines held when translated code last ran, by the low 8 bits of their numbers
    /// (a superset of what they hold: only translated code fills them).
    /// </summary>
    private readonly ulong[] _lineBits = new ulong[4];
    private bool _linesDirty = true;

    private bool LinesMayHold(ulong first, ulong last)
    {
        if (_linesDirty)
        {
            Array.Clear(_lineBits);
            ulong stack = *(ulong*)(_s + L.StackVa);
            if (stack != InvalidTag) SetLineBit(stack >> 12);
            for (int i = 0; i < L.PageLines; i++)
            {
                ulong va = *(ulong*)(_s + L.Pages + 16 * i);
                if (va != InvalidTag) SetLineBit(va >> 12);
            }
            _linesDirty = false;
        }
        for (ulong vpn = first; ; vpn++)
        {
            if ((_lineBits[(vpn >> 6) & 3] >> (int)(vpn & 63) & 1) != 0) return true;
            if (vpn == last) return false;
        }
    }

    private void SetLineBit(ulong vpn) => _lineBits[(vpn >> 6) & 3] |= 1UL << (int)(vpn & 63);

    /// <summary>
    /// The page number of a data address without its tag (TBI, <see cref="A64.Untag"/>). The TLB's
    /// entries and the pages' lines keep the tag of the access that filled them, so tagged pointers
    /// (Android's whole heap) hit them as others do, and what flushes them takes it off.
    /// </summary>
    private static ulong PageOf(ulong va) => A64.Untag(va) >> 12;

    /// <summary>Follows kw_flush_tlb_range(start, end).</summary>
    private void FlushRange(ulong start, ulong end)
    {
        if (end <= start) return;
        _opsFlushes++;
        _hitGen++;
        _pgdGens.Clear();
        ulong first = start >> 12, last = (end - 1) >> 12;
        if (last - first >= L.TlbSets)
        {
            FlushAll();
            return;
        }
        DropPages(first, last);
        for (ulong vpn = first; ; vpn++)
        {
            int set = (int)(vpn & (L.TlbSets - 1));
            foreach (int way in (ReadOnlySpan<int>)[L.Tlb, L.Tlb2])
            {
                ulong* e = (ulong*)(_s + way + set * L.TlbEntry);
                if (PageOf(e[0] << 12) == vpn) (e[0], e[1]) = (InvalidTag, 0);
                if (PageOf(e[2] << 12) == vpn) (e[2], e[3]) = (InvalidTag, 0);
            }
            if (vpn == last) break;
        }
        // The blocks of a page whose mapping changed are checked again before they run (Lookup): one
        // unmapped here may be freed, filled again and mapped again without a flush.
        // A flush follows each change of a valid entry (break-before-make): one that finds the
        // page mapped as it was (an access flag set, say) leaves them as they are. Only pages with
        // translations are walked: a long range (an exiting process's) goes by the pages that have.
        // A page with translations whose mapping changed may be freed and come back with other
        // code: then pages are compared with their copies again (Unchanged). Other flushes (most:
        // the kernel flushes each page it maps) only end the cached fetch walks of their pages.
        bool hit = false;
        if (last - first >= (ulong)(_vpages.Count + _extra.Count))
        {
            foreach (ulong vpn in _vpages.Keys) if (vpn >= first && vpn <= last) _rangeHits.Add(vpn);
            foreach (ulong vpn in _extra.Keys) if (vpn >= first && vpn <= last && !_vpages.ContainsKey(vpn)) _rangeHits.Add(vpn);
            foreach (ulong vpn in _rangeHits) hit |= RecheckPage(vpn);
            _rangeHits.Clear();
        }
        else
        {
            for (ulong vpn = first; ; vpn++)
            {
                hit |= RecheckPage(vpn);
                if (vpn == last) break;
            }
        }
        if (hit || last - first >= FetchEntries)
        {
            _flushes++;
        }
        else
        {
            for (ulong vpn = first; ; vpn++)
            {
                ref var f = ref _fetch[vpn & (FetchEntries - 1)];
                if (f.Vpn == vpn) f.Flushes = 0;
                if (vpn == last) break;
            }
        }
    }

    private readonly List<ulong> _rangeHits = [];

    /// <summary>
    /// Ends the translations mapped at vpn if it no longer maps the page they came from; whether
    /// it had any so ended (or that could run again from a page changed since).
    /// </summary>
    private bool RecheckPage(ulong vpn)
    {
        bool known = _vpages.TryGetValue(vpn, out var vp);
        if (known) vp!.Flushed++;
        if (!_extra.TryGetValue(vpn, out var regions) && !known) return false;
        bool mapped = Walk(_cpu, vpn << 12, AccExec, out ulong lin), changed = false;
        if (known && !(mapped && lin == vp!.Lin))
        {
            changed = true;
            // Native links into what this ends end too (only these: links lead to translated pages).
            if (vp!.Gen == _gen)
            {
                vp.Gen = 0;
                Unlink("range");
            }
        }
        if (regions != null)
            foreach (var b in regions)
                if (!mapped || (vpn == b.Pc >> 12 ? b.Lin : PageLin(b.Pages!, vpn)) != lin)
                {
                    changed = true;
                    *b.Cell = 0;
                    Unlink("range");
                }
        return changed;
    }

    /// <summary>The linear page that pages (a region's other pages) has for virtual page vpn, 0 if none.</summary>
    private static ulong PageLin((ulong Vpn, ulong Lin)[] pages, ulong vpn)
    {
        foreach (var (v, l) in pages)
            if (v == vpn) return l;
        return 0;
    }

    /// <summary>Drops the write entries of a page that now holds translated code.</summary>
    private void Protect(ulong lin)
    {
        ulong n = lin / PageSize;
        ref ulong bits = ref _wrote[n / 64];
        if ((bits >> (int)(n % 64) & 1) == 0) return;
        bits &= ~(1UL << (int)(n % 64));
        DropStack();
        ulong host = (ulong)_base + lin;
        foreach (int way in (ReadOnlySpan<int>)[L.Tlb, L.Tlb2])
        {
            for (int i = 0; i < L.TlbSets; i++)
            {
                ulong* e = (ulong*)(_s + way + i * L.TlbEntry);
                if (e[2] != InvalidTag && e[3] == host) (e[2], e[3]) = (InvalidTag, 0);
            }
        }
    }

    // ---- blocks --------------------------------------------------------------------

    /// <summary>
    /// Stops the links to b's x64 code at its entry, which jumps on to the jump cache's code for its
    /// pc instead (or out): a link generation for one translation. False where b's code has no such
    /// entry (arm64), and the links have to end (<see cref="Unlink()"/>).
    /// </summary>
    private bool Guard(Block b)
    {
        if (b.Stale == 0 || b.ArenaGen != _nc!.Generation) return false;
        if (!b.Guarded)
        {
            _nc.Guard(b.Native, b.Stale);
            b.Guarded = true;
            _c.Guards++;
        }
        return true;
    }

    /// <summary>Lets links into b's x64 code run it again: b holds (it is cached or about to run).</summary>
    private void Unguard(Block b)
    {
        if (!b.Guarded || _nc!.Shared) return;
        if (b.ArenaGen == _nc.Generation) _nc.Unguard(b.Native);
        b.Guarded = false;
    }

    /// <summary>Ends the native code's links (<see cref="L.LinkGen"/>): their targets are looked up again.</summary>
    private void Unlink() => ++*(ulong*)(_s + L.LinkGen);

    private void Unlink(string why)
    {
        Unlink();
        if (s_trace) _unlinks[why] = _unlinks.GetValueOrDefault(why) + 1;
    }

    private readonly Dictionary<string, long> _unlinks = [];

    private void NewEpoch()
    {
        Unlink("epoch");
        _epoch = NextEpoch(_epoch);
        if (_epoch == 0)
        {
            Array.Clear(_jump);
            if (_native != null) NativeMemory.Clear(_native, 32 << JumpBits);
            if (_nc != null)
                NativeMemory.Clear(_xjump, 32 << JumpBits);
            _epoch = FirstEpoch;
        }
        *(ulong*)(_s + L.Epoch) = _epoch;
        while (_retiredCells.TryPop(out nint c)) _freeCells.Push(c);
    }

    private static int JumpIndex(ulong pc) => L.JumpIndex(pc);

    private void Cache(Block b)
    {
        int i = JumpIndex(b.Pc);
        b.Cached = _epoch;
        _jump[i] = b;
        if (_native != null) _native[4 * i] = 0;
        if (_nc != null) _xjump[4 * i] = 0;
        if (b.Ready && b.Fn != 0) CacheNative(b, i);
        if (b.Ready && b.Native != 0) CacheX(b, i);
    }

    /// <summary>Runs a ready block from the dispatcher: the guest pc to go on at (the reason in the state).</summary>
    private ulong Invoke(Block b)
    {
        if (b.Native != 0)
        {
            // The arm64 code keeps NZCV in the host's flags, from the state's (not lazy ones).
            if (NativeCode.IsArm64 && *(int*)(_s + L.FlagKind) != 0) BlockOps.LoadFlags((nint)_s);
            return ((delegate* unmanaged<nint, nint, ulong>)_nc!.Entry)((nint)_s, b.Native);
        }
        return JitCode.Direct ? ((delegate*<object, nint, ulong>)b.Fn)(b.Target!, (nint)_s) : b.Del!((nint)_s);
    }

    /// <summary>An exit to link (<see cref="L.LinkSite"/>): its number plus one, and the arena's generation it is from.</summary>
    private int _linkSite, _linkArena;
    /// <summary>The pc that exit goes to: what runs next may be something else (an interrupt's handler).</summary>
    private ulong _linkPc;

    /// <summary>Points link site n of this arena generation at b's code (<see cref="NativeCode.Link"/>).</summary>
    private void LinkSite(int n, Block b)
    {
        // Not under the worker's lock (held while it makes a region): only this thread empties the arena.
        if (_verifyAll || _linkArena != _nc!.Generation || b.ArenaGen != _linkArena || b.Gen == Dead) return;
        _nc.Link(n, b.Cell, b.Native);
    }

    /// <summary>Puts a block with native code in the jump cache native code reads.</summary>
    private void CacheX(Block b, int i)
    {
        Unguard(b);
        if (_verifyAll) return;
        _xjump[4 * i + 1] = (ulong)b.Native;
        _xjump[4 * i + 2] = (ulong)b.Cell;
        _xjump[4 * i] = b.Pc ^ _epoch;
    }

    /// <summary>A TLB miss of native code (<see cref="Miss"/>).</summary>
    [UnmanagedCallersOnly]
    private static nint MissNative(nint state, ulong va, int info)
    {
        try
        {
            return Miss(state, va, info);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Where x64 code goes on whose look-up call, returning to an address, found no page.</summary>
    [UnmanagedCallersOnly]
    private static nint FailNative(nint state, nint returns)
    {
        nint exit = 0;
        try
        {
            var c = Unsafe.As<BlockCpu>(GCHandle.FromIntPtr(*(nint*)(state + L.Self)).Target!);
            c._c.LookupFails++;
            exit = c._nc!.FailureExit(returns);
        }
        catch
        {
        }
        // Every such call has its exit recorded with the code (the checker refuses it else).
        if (exit == 0) Environment.FailFast("bbjit: a look-up call without its exit");
        return exit;
    }

    /// <summary>An instruction of native code's run by <see cref="SimdFp"/>: 0, or 1 for kwemu to run it.</summary>
    [UnmanagedCallersOnly]
    private static int HelperNative(nint state, uint w, int group)
    {
        try
        {
            return SimdFp.Exec(state, w, group);
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>Puts a block that is ready in the jump cache translated code reads.</summary>
    private void CacheNative(Block b, int i)
    {
        if (_verifyAll) return; // Shadow runs one block at a time.
        _native[4 * i + 1] = (ulong)b.Fn;
        _native[4 * i + 2] = (ulong)b.Cell;
        _native[4 * i] = b.Pc ^ _epoch;
    }

    /// <summary>exec walks that found their page, until the next flush.</summary>
    private bool FetchPage(ulong cpu, ulong pc, out ulong lin)
    {
        ulong vpn = pc >> 12;
        ref var f = ref _fetch[vpn & (FetchEntries - 1)];
        if (f.Flushes == _flushes && f.Vpn == vpn)
        {
            lin = f.Lin;
            return true;
        }
        if (!Walk(cpu, pc, AccExec, out lin)) return false;
        f = new FetchWalk { Vpn = vpn, Lin = lin, Flushes = _flushes };
        return true;
    }

    /// <summary>
    /// The translation of the code at pc, translating it once it has started often enough; null
    /// while it has not, or where the fetch would fault (kwemu raises the fault).
    /// </summary>
    private Block? Lookup(ulong cpu, ulong pc)
    {
        if (_disabled || _quarantine != null && _quarantine.Contains(pc)) return null;
        Block? b = _jump[JumpIndex(pc)];
        bool known;
        if (b != null && b.Pc == pc && b.Cached == _epoch)
        {
            // The jump cache holds a translation only while it is pc's (Forget takes it out).
            if (*b.Cell == _gen) return b;
            known = true;
        }
        else known = _byPc.TryGetValue(pc, out b);
        if (known && *b!.Cell == _gen && b.VP!.Lin == b.Lin)
        {
            Cache(b);
            return b;
        }
        if ((pc & 3) != 0 || !FetchPage(cpu, pc, out ulong lin)) return null;
        if (known && b!.Lin == lin && (b.Page is { Dropped: false } bp ? Unchanged(bp, lin) : Unchanged(lin)))
        {
            // The page is as it was translated: its blocks mapped at this virtual page run again (a
            // region over other pages too if they are as they were).
            if ((b.Pages == null || b.Gen != Dead && PagesHold(cpu, b)) && (!Parking || CurrentVPage(pc >> 12, lin) == b.VP))
            {
                Recheck(b.VP!, lin);
                if (b.Pages != null) *b.Cell = _gen;
                Cache(b);
                return b;
            }
            if (b.Gen != Dead)
            {
                _byPc.Remove(pc);
                Forget(b);
            }
        }
        // Looked up again only if it was there: what took it out (above) adds nothing.
        if (known) known = _byPc.TryGetValue(pc, out b);
        if (known && b!.Lin != lin && _parked.Remove((pc, lin), out var pb))
        {
            // Code another mapping of this virtual page had here (another address space's, most
            // often: two programs at one address), kept since: it runs again if its page is as it was.
            if (pb.Gen != Dead && pb.Page is { Dropped: false } pp && Unchanged(pp, lin)
                && (pb.Pages == null || PagesHold(cpu, pb)) && CurrentVPage(pc >> 12, lin) == pb.VP)
            {
                if (!Park(b)) Forget(b);
                Recheck(pb.VP!, lin);
                if (pb.Pages != null) *pb.Cell = _gen;
                _byPc[pc] = pb;
                _c.Unparked++;
                Cache(pb);
                return pb;
            }
            if (pb.Gen != Dead) Forget(pb);
        }
        if (!known)
        {
            ref byte count = ref _counts[(int)((pc * 0x9E3779B97F4A7C15UL) >> (64 - CountBits))];
            if (s_interpOnly) return null;
            if (count < _threshold - 1 && !(s_adoptNow && _nc != null && _nc.Shared && _shared!.Has(_nc, pc, lin)))
            {
                count++;
                return null;
            }
            count = 0;
        }
        if (_nc != null && _nc.Shared && _nc.Full)
        {
            // A new arena for every CPU; each drops its translations and moves to it at its next dispatch.
            if (s_trace) Console.Error.WriteLine($"bbjit: shared arena full: {_nc.FullWhy}");
            _shared!.Full(_nc, MakeShared);
            Reset();
            return null;
        }
        if (_byPc.Count >= MaxBlocks || _nc != null && _nc.Full)
        {
            if (s_trace) Console.Error.WriteLine($"bbjit: full: blocks {_byPc.Count} {_nc?.FullWhy}");
            Reset();
            known = false;
        }
        if (CodePages != null && !CodePages.Translate(lin >> 12))
        {
            // A host process may write this code unseen: kwemu and the first tier, which read it each time, run it here.
            Refused = true;
            return null;
        }
        var code = Translate(pc, lin);
        if (s_trace2) Console.Error.WriteLine($"bbjit: translate {pc:x} lin {lin:x} n {code?.Length ?? 0}");
        var nb = new Block(pc, lin, code);
        if ((s_shadow || s_injectCrash) && code != null) nb.Words = new ReadOnlySpan<uint>(_base + lin + (pc & 0xfff), code.Length).ToArray();
        if (code != null)
        {
            if (_pages.TryGetValue(lin, out var p) && !Unchanged(lin))
            {
                p = null;
                known = _byPc.ContainsKey(pc);
            }
            if (p == null)
            {
                p = new CodePage(new ReadOnlySpan<byte>(_base + lin, PageSize).ToArray(), _flushes);
                _pages[lin] = p;
                Protect(lin);
            }
            p.Blocks.Add(nb);
            nb.Page = p;
            Mark(p, lin, pc, code.Length);
            if (s_lateRegion && !s_verifyBlocksOnly && _nc != null && s_async && (!_nc.Shared || s_lateShared) && !s_shadow && MaxRegionPages == 0)
            {
                nb.Late = true;
                _known ??= NewKnown();
            }
            else if (!s_verifyBlocksOnly) nb.More = Region(cpu, pc, lin, code, out nb.Pages);
            if (s_shadow && nb.More != null) nb.MoreWords = Array.ConvertAll(nb.More, m => (m.Pc, Array.ConvertAll(m.Code, i => i.W)));
            // Verify runs only what writes no memory: a region's other blocks too.
            if (nb.More != null && !Array.TrueForAll(nb.More, m => Array.TrueForAll(m.Code, i => !i.Stores && i.Op != Op.Svc))) nb.Pure = false;
            if (nb.More != null)
                foreach (var (mpc, mcode) in nb.More)
                    if (mpc >> 12 == pc >> 12) Mark(p, lin, mpc, mcode.Length);
            if (nb.Pages != null)
            {
                foreach (var (vpn, plin) in nb.Pages)
                {
                    if (!_pages.TryGetValue(plin, out var q) || !Unchanged(plin))
                    {
                        q = new CodePage(new ReadOnlySpan<byte>(_base + plin, PageSize).ToArray(), _flushes);
                        _pages[plin] = q;
                        Protect(plin);
                    }
                    q.Blocks.Add(nb);
                    foreach (var (mpc, mcode) in nb.More!)
                        if (mpc >> 12 == vpn) Mark(q, plin, mpc, mcode.Length);
                    ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_extra, vpn, out _);
                    (list ??= []).Add(nb);
                }
                ref var own = ref CollectionsMarshal.GetValueRefOrAddDefault(_extra, pc >> 12, out _);
                (own ??= []).Add(nb);
                nb.Cell = NewCell();
                *nb.Cell = _gen;
            }
            _c.Translated++;
            _c.GuestInsns += code.Length;
            if (nb.More != null) foreach (var (_, c) in nb.More) _c.GuestInsns += c.Length;
            if (_nc != null && _nc.Shared && Adopt(nb, lin, p))
            {
            }
            else if (_nc != null && s_async)
            {
                nb.ResetGen = _resetGen;
                NativeEnqueue(nb);
            }
            else if (!TryNative(nb) && IlBackEnd)
            {
                Enqueue(nb);
            }
        }
        if (known)
        {
            if (s_trace) Console.Error.WriteLine($"bbjit: retranslate {pc:x} lin {_byPc[pc].Lin:x} -> {lin:x}");
            var old = _byPc[pc];
            if (Park(old)) { }
            else if (Parking) Forget(old);
            else DropVPage(pc >> 12, old.Lin);
        }
        var page = CurrentVPage(pc >> 12, lin);
        Recheck(page, lin);
        page.Blocks.Add(nb);
        nb.VP = page;
        if (nb.Pages == null) nb.Cell = page.Cell;
        _byPc[pc] = nb;
        if (_known != null) Volatile.Write(ref _known[KnownIndex(pc)], pc);
        Cache(nb);
        return nb;
    }

    /// <summary>Points the state at the arena's stubs (and a shared one's link slots for this CPU), and the crash handler at the arena.</summary>
    private void UseArena()
    {
        if (_nc!.Shared) _nc.CpuSlots((ulong*)(_s + L.Slots));
        *(long*)(_s + L.A64Exit) = _nc.Exit;
        *(long*)(_s + L.A64Miss) = _nc.MissStub[0];
        *(long*)(_s + L.A64MissW) = _nc.MissStub[1];
        *(long*)(_s + L.A64Helper) = _nc.HelperStub;
        *(long*)(_s + L.A64Stale) = _nc.StaleStub;
        if (_crashSlot >= 0) JitCrash.Unregister(_crashSlot);
        _crashSlot = JitCrash.Register(_nc.ArenaStart, _nc.ArenaBytes, _s, _ring, _nc);
    }

    /// <summary>Whether CPUs' states carry their jump cache and link slots (L.SizeWithTables).</summary>
    private static bool s_tablesInState => NativeCode.Supported && s_sharedArena;


    private NativeCode MakeShared()
    {
        var nc = new NativeCode((long)(delegate* unmanaged<nint, ulong, int, nint>)&MissNative, (long)(delegate* unmanaged<nint, uint, int, int>)&HelperNative, NativeCode.SizeFor(_machine.Config.JitCodeBytes), (long)(delegate* unmanaged<nint, nint, nint>)&FailNative)
        {
            Smp = true,
            Shared = true,
        };
        nc.AddStaleStub(0);
        return nc;
    }

    /// <summary>
    /// x64 SMP, unless CSLINUX_BBJIT_ARENA=cpu: the CPUs make their code into one arena and each runs
    /// what another made for the same code (<see cref="Adopt"/>).
    /// </summary>
    private static readonly bool s_sharedArena = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_ARENA") != "cpu";

    /// <summary>CSLINUX_BBJIT_ADOPTNOW=0: code another CPU made waits for the threshold here too.</summary>
    private static readonly bool s_adoptNow = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_ADOPTNOW") != "0";

    /// <summary>
    /// Takes the code another CPU made for the region at pc in page lin, if its instructions are
    /// still those in the page (marked as translated here, in p, so that a change drops it).
    /// </summary>
    private bool Adopt(Block nb, ulong lin, CodePage p)
    {
        _adoptBlocks.Clear();
        if (!_shared!.TryAdopt(_nc!, nb.Pc, lin, _base + lin, _adoptBlocks, out nint code, out nint stale)) return false;
        foreach (var (bpc, len) in _adoptBlocks) Mark(p, lin, bpc, len);
        nb.Stale = stale;
        nb.ArenaGen = _nc!.Generation;
        nb.Native = code;
        nb.Code = null;
        nb.More = null;
        Interlocked.Increment(ref _published);
        nb.Ready = true;
        _c.Adopted++;
        return true;
    }

    private readonly List<(ulong Pc, int Length)> _adoptBlocks = [];

    /// <summary>Translates a new block (and its region) to native code now, if the emitter takes all of it.</summary>
    private bool TryNative(Block b)
    {
        if (_nc == null) return false;
        if (b.Late && b.LateWords == null)
        {
            b.More = Region(0, b.Pc, b.Lin, b.Code!, out _, worker: true);
            b.LateWords = b.More == null ? [] : Array.ConvertAll(b.More, m => (m.Pc, m.Code.Length, LateRead(b.Lin, m.Pc, m.Code.Length)));
            // The words were read after the blocks were decoded: a block they do not decode to
            // the same way (a store between) leaves the region with the head alone.
            foreach (var (mpc, n, w) in b.LateWords)
                if (!SameBlock(Scan(w, _shared != null, mpc), b.More!, mpc))
                {
                    b.More = null;
                    b.LateWords = [];
                    break;
                }
        }
        (ulong Pc, Insn[] Code)[] blocks = [(b.Pc, b.Code!), .. b.More ?? []];
        if (!(NativeCode.IsArm64 ? Arm64Emitter.Handles(blocks, out uint refused) : NativeEmitter.Handles(blocks, out refused)))
        {
            if (s_trace) Console.Error.WriteLine($"bbjit: not native {b.Pc:x}: {refused:x8}");
            return false;
        }
        long start = Stopwatch.GetTimestamp();
        if (s_a64Dry && !NativeCode.IsArm64 && Arm64Emitter.Handles(blocks, out _)) Arm64Emitter.Emit(_nc, (long)_xjump, blocks, dry: true);
        nint stale = 0;
        nint code = NativeCode.IsArm64 ? Arm64Emitter.Emit(_nc, (long)_xjump, blocks, out stale) : NativeEmitter.Emit(_nc, (long)_xjump, blocks, out stale);
        b.Stale = stale;
        b.ArenaGen = _nc.Generation;
        Interlocked.Add(ref _compileTicks, Stopwatch.GetElapsedTime(start).Ticks);
        if (code == 0) return false;
        if (_nc.Shared) _shared!.Made(_nc, b.Pc, b.Lin, code, stale, blocks);
        b.Native = code;
        b.Code = null;
        b.More = null;
        // Counted before it is ready: a dispatcher that sees it ready sees the count too, and so
        // synchronizes (ISB) before it runs code it may have fetched before it was written.
        Interlocked.Increment(ref _published);
        // Last: the dispatcher runs the code once it sees it ready (volatile: the rest before).
        b.Ready = true;
        Interlocked.Increment(ref _c.Native2);
        return true;
    }

    /// <summary>
    /// Takes in the region a worker made for b (<see cref="Block.Late"/>), before its code first
    /// runs: false if the words it was made from are not in the page any more (a store the page's
    /// protection did not see: the lines were not marked yet). Then marks them, as
    /// <see cref="Lookup"/> does for a region it makes itself.
    /// </summary>
    private bool TakeLate(Block b)
    {
        b.Late = false;
        if (b.Page == null) return false;
        var words = b.LateWords ?? [];
        foreach (var (mpc, _, w) in words)
            if (!new ReadOnlySpan<uint>(_base + b.Lin + (mpc & 0xfff), w.Length).SequenceEqual(w)) return false;
        foreach (var (mpc, n, _) in words)
        {
            Mark(b.Page, b.Lin, mpc, n);
            _c.GuestInsns += n;
        }
        if (words.Length > 0) _c.LateTaken++;
        return true;
    }

    private static bool SameBlock(Insn[]? again, (ulong Pc, Insn[] Code)[] more, ulong pc)
    {
        var code = Array.Find(more, m => m.Pc == pc).Code;
        if (again == null || again.Length != code.Length) return false;
        for (int k = 0; k < code.Length; k++)
            if (again[k].W != code[k].W || again[k].Op != code[k].Op) return false;
        return true;
    }

    /// <summary>The words of the n instructions at pc in page lin and the 16 after (to the page's end), as <see cref="Mark"/> takes their lines.</summary>
    private uint[] LateRead(ulong lin, ulong pc, int n)
        => new ReadOnlySpan<uint>(_base + lin + (pc & 0xfff), (int)Math.Min((ulong)(n + 16), (PageSize - (pc & 0xfff)) / 4)).ToArray();

    /// <summary>The instructions of the block at pc, in page lin: null where kwemu runs the first.</summary>
    private Insn[]? Translate(ulong pc, ulong lin)
        => Scan((uint*)(_base + lin + (pc & 0xfff)), (int)Math.Min((PageSize - (pc & 0xfff)) / 4, MaxBlock), _shared != null, pc);

    /// <summary>
    /// The instructions of the block of the n words at words (at most to the end of its page), at
    /// pc: null where kwemu runs the first. shared: the CPUs share their code, so an ISB ends the
    /// block before it.
    /// </summary>
    internal static Insn[]? Scan(ReadOnlySpan<uint> words, bool shared, ulong pc = 0)
    {
        fixed (uint* w = words) return Scan(w, words.Length, shared, pc);
    }

    // The buffer is not cleared first (64 instructions, ~4 KB, at every block translated): only
    // the instructions written into it are read.
    [SkipLocalsInit]
    internal static Insn[]? Scan(uint* words, int n, bool shared, ulong pc = 0)
    {
        n = Math.Min(n, MaxBlock);
        Span<Insn> buf = stackalloc Insn[MaxBlock];
        int k = 0;
        while (k < n)
        {
            var i = A64.Decode(s_inject && (words[k] & ~31u) == InjectWord ? words[k] ^ 0x20 : words[k]);
            if (i.Op == Op.LoadStore && i.Excl == 1 && (!i.Load || !Rerunnable(words + k, n - k)))
                i.Op = Op.Fallback; // kwemu runs it, with its own monitor
            else if (shared && A64.IsIsb(words[k]))
                i.Op = Op.Fallback; // back to the dispatcher, which takes the other CPUs' code changes
            if (i.Op == Op.Fallback)
            {
                if (s_trace2) Console.Error.WriteLine($"bbjit: fallback {words[k]:x8} at {pc + 4 * (ulong)k:x} k {k}");
                break;
            }
            buf[k++] = i;
            if (i.EndsBlock) break;
            if (i.Op == Op.LoadStore && i.Excl == 1 && i.Load) // its store and the register work between follow
            {
                for (; ; )
                {
                    var j = A64.Decode(words[k]);
                    if (j.Op == Op.LoadStore && j.Excl == 1)
                    {
                        buf[k++] = j;
                        break;
                    }
                    buf[k++] = j;
                }
            }
        }
        return k == 0 ? null : buf[..k].ToArray();
    }

    /// <summary>
    /// The instructions kwemu runs for an exit at pc: 1, or, at an exclusive load (whose store could
    /// not be made in its block), the sequence through the store, which a code page it writes drops.
    /// </summary>
    private int ExclusiveRun(ulong cpu)
    {
        if (!FetchPage(cpu, _pc, out ulong lin)) return 1;
        uint* words = (uint*)(_base + lin + (_pc & 0xfff));
        int n = (int)((PageSize - (_pc & 0xfff)) / 4);
        var ld = A64.Decode(words[0]);
        if (ld.Op != Op.LoadStore || ld.Excl != 1 || !ld.Load || !Rerunnable(words, n)) return 1;
        int k = 1;
        while (!(A64.Decode(words[k]) is { Op: Op.LoadStore, Excl: 1 })) k++;
        ulong pc = _pc;
        _pc += 4 * (ulong)k;
        InvalidateStoreTarget(cpu);
        _pc = pc;
        return k + 1;
    }

    /// <summary>
    /// Whether the exclusive load at words[0] is followed, within n words, by an exclusive store with
    /// only register work and conditional branches out between, that can run again from the load: none
    /// reads a register (or the flags) that it or a later one writes before the load or an earlier one
    /// has written it. Where the store cannot be made in the block, kwemu runs the sequence again.
    /// </summary>
    internal static bool Rerunnable(uint* words, int n) => Rerunnable(words, n, out _);

    /// <summary>
    /// As <see cref="Rerunnable(uint*, int)"/>; written: the registers (bit 32: the flags) the
    /// sequence writes, the store's status register too. Translated code that leaves at the load for
    /// kwemu to run the sequence again may have left them changed: kwemu writes them before it reads them.
    /// </summary>
    private static bool Rerunnable(uint* words, int n, out ulong written)
    {
        const ulong Flags = 1UL << 32;
        written = 0;
        var ld = A64.Decode(words[0]);
        if (ld.Rn == ld.Rt) return false;
        written = 1UL << ld.Rt;
        ulong readFirst = 1UL << ld.Rn;
        for (int k = 1; k < n && k < 16; k++)
        {
            var i = A64.Decode(words[k]);
            uint w = i.W;
            ulong reads, writes = 0;
            if (i.Op == Op.LoadStore && i.Excl == 1)
            {
                if (i.Load || i.Size != ld.Size) return false;
                reads = 1UL << i.Rt | 1UL << i.Rn;
                readFirst |= reads & ~written;
                written |= 1UL << (int)(w >> 16 & 31);
                return (readFirst & written & ~(1UL << ld.Rt)) == 0;
            }
            switch (i.Op)
            {
                case Op.Nop:
                    continue;
                case Op.BCond:
                    reads = Flags;
                    break;
                case Op.CB or Op.TB:
                    reads = 1UL << (int)(w & 31);
                    break;
                case Op.AddSubImm or Op.LogicImm or Op.Bitfield or Op.Extract or Op.LogicReg or Op.AddSubReg
                    or Op.AddSubExt or Op.DataProc1 or Op.DataProc2 or Op.DataProc3 or Op.MovWide or Op.Adr:
                    reads = 1UL << (int)(w >> 5 & 31) | 1UL << (int)(w >> 16 & 31) | 1UL << (int)(w >> 10 & 31);
                    if (i.Op == Op.MovWide) reads |= 1UL << (int)(w & 31); // MOVK
                    writes = 1UL << (int)(w & 31);
                    if (i.Op is Op.AddSubImm or Op.AddSubReg or Op.AddSubExt or Op.LogicImm or Op.LogicReg) writes |= Flags;
                    break;
                default:
                    return false;
            }
            readFirst |= reads & ~written;
            written |= writes;
        }
        return false;
    }

    /// <summary>
    /// How far a region goes (tuning knobs, read from the environment): blocks and instructions in
    /// one method, and pages besides the entry's (0, the default: regions on other pages measured no
    /// faster, and cost more to compile).
    /// </summary>
    internal static readonly int MaxRegionBlocks = Env("CSLINUX_BBJIT_BLOCKS", 32), MaxRegionInsns = Env("CSLINUX_BBJIT_INSNS", 512), MaxRegionPages = Env("CSLINUX_BBJIT_PAGES", 0);
    private static int Env(string name, int value) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : value;

    /// <summary>
    /// The blocks to compile with the block at pc: those of its page that the region's direct branches
    /// (and fall-throughs) reach and that have run (they are translated, or counted half way), so that
    /// a loop over them runs in one method with the guest registers in locals.
    /// </summary>
    private (ulong Pc, Insn[] Code)[]? Region(ulong cpu, ulong pc, ulong lin, Insn[] code, out (ulong Vpn, ulong Lin)[]? pages, bool worker = false)
    {
        var sc = worker ? t_scratch ??= new RegionScratch() : _scratch;
        // The collections are the thread's own, kept from one region to the next (a region is made
        // for each block translated: new ones made several objects each time). A worker's region
        // stays in the block's page: FetchPage is the dispatcher's.
        var other = sc.Pages;
        var more = sc.More;
        var queue = sc.Queue;
        var seen = sc.Seen;
        other.Clear();
        more.Clear();
        queue.Clear();
        seen.Clear();
        seen.Add(pc);
        queue.Enqueue((pc, code));
        int total = code.Length;
        Span<ulong> next = stackalloc ulong[2];
        // A block that branches back in its page ends a loop (its latch): the region takes the loop.
        ulong top = pc + 4 * (ulong)(code.Length - 1) + (ulong)code[^1].Off;
        var cycle = s_loopRegions && code[^1] is { Op: Op.B or Op.BCond or Op.CB or Op.TB } last && A64.Bits(last.W, 31, 31) == 0 | last.Op != Op.B
            && last.Off <= 0 && top >> 12 == pc >> 12 ? Cycle(pc, lin, code, top, sc) : null;
        while (queue.TryDequeue(out var blk))
        {
            int nn = Successors(blk.Pc, blk.Code, next);
            foreach (ulong t in next[..nn])
            {
                if ((t & 3) != 0 || !seen.Add(t)) continue;
                if (_quarantine != null && _quarantine.Contains(t)) continue;
                // A block with a translation of its own is linked to, not taken in again: regions
                // that took every known successor translated the same code about five times over.
                // Except on a way back to the region's start (a loop through it): its blocks reach
                // the threshold one after another (the first one an iteration reaches before the
                // others), and each took the next as known, which made one region of each block
                // and a region entry, with the registers it keeps apart, at every block of the loop.
                if (cycle?.Contains(t) != true && ((worker ? Volatile.Read(ref _known![KnownIndex(t)]) == t : _byPc.ContainsKey(t))
                    || Volatile.Read(ref _counts[(int)((t * 0x9E3779B97F4A7C15UL) >> (64 - CountBits))]) < _threshold / 2)) continue;
                ulong tlin = lin;
                if (t >> 12 != pc >> 12)
                {
                    if (worker) continue;
                    int known = -1;
                    for (int q = 0; q < other.Count; q++)
                        if (other[q].Vpn == t >> 12) known = q;
                    if (known >= 0) tlin = other[known].Lin;
                    else if (!FetchPage(cpu, t, out tlin) || other.Count >= MaxRegionPages) continue;
                    else other.Add((t >> 12, tlin));
                }
                var c = Translate(t, tlin);
                if (c == null || total + c.Length > MaxRegionInsns || more.Count + 1 >= MaxRegionBlocks) continue;
                total += c.Length;
                more.Add((t, c));
                queue.Enqueue((t, c));
            }
        }
        pages = null;
        if (more.Count == 0) return null;
        // Only the pages that blocks were taken from.
        if (other.Count > 0)
        {
            List<(ulong Vpn, ulong Lin)>? used = null;
            foreach (var q in other)
                foreach (var m in more)
                    if (m.Pc >> 12 == q.Vpn)
                    {
                        (used ??= []).Add(q);
                        break;
                    }
            if (used != null) pages = [.. used];
        }
        return [.. more];
    }

    /// <summary>CSLINUX_BBJIT_LOOPS=0: a region takes no block for being on a loop through its start (<see cref="Cycle"/>).</summary>
    private static readonly bool s_loopRegions = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_LOOPS") != "0";

    /// <summary>The blocks a region may go on to after blk (code): into next, how many.</summary>
    private static int Successors(ulong pc, Insn[] code, Span<ulong> next)
    {
        var last = code[^1];
        ulong end = pc + 4 * (ulong)code.Length, at = end - 4;
        int nn = 0;
        switch (last.Op)
        {
            case Op.B:
                // A call goes on at its return too, which a return in the method can reach.
                next[nn++] = at + (ulong)last.Off;
                if (A64.Bits(last.W, 31, 31) == 1) next[nn++] = end;
                break;
            case Op.BCond or Op.CB or Op.TB:
                next[nn++] = at + (ulong)last.Off;
                next[nn++] = end;
                break;
            case Op.BR or Op.Svc:
                break;
            default:
                // Ended at the block's size limit, not before an instruction kwemu runs.
                if (code.Length == MaxBlock) next[nn++] = end;
                break;
        }
        return nn;
    }

    /// <summary>
    /// The blocks between top (the target of the branch back that ends the block at pc) and pc on a
    /// way by direct branches (and fall-throughs) from the block at pc back to it, among the first
    /// <see cref="MaxRegionBlocks"/> it reaches; null if none. Only those between: the loop's body
    /// as compilers lay it out, and few blocks to decode for each block that ends a loop.
    /// </summary>
    private HashSet<ulong>? Cycle(ulong pc, ulong lin, Insn[] code, ulong top, RegionScratch sc)
    {
        // The blocks reached, and the edges between them, breadth first.
        var nodes = sc.Nodes;
        var index = sc.Index;
        var edges = sc.Edges;
        nodes.Clear();
        index.Clear();
        edges.Clear();
        nodes.Add((pc, code));
        index[pc] = 0;
        Span<ulong> next = stackalloc ulong[2];
        bool back = false;
        for (int i = 0; i < nodes.Count; i++)
        {
            int nn = Successors(nodes[i].Pc, nodes[i].Code, next);
            foreach (ulong t in next[..nn])
            {
                if ((t & 3) != 0 || t < top || t > pc) continue;
                if (!index.TryGetValue(t, out int j))
                {
                    if (nodes.Count >= MaxRegionBlocks) continue;
                    var c = Translate(t, lin);
                    if (c == null) continue;
                    j = nodes.Count;
                    index[t] = j;
                    nodes.Add((t, c));
                }
                edges.Add((i, j));
                back |= j == 0;
            }
        }
        if (!back) return null;
        // Those that reach the start again: backwards from it along the edges.
        Span<bool> reaches = nodes.Count <= 64 ? stackalloc bool[nodes.Count] : new bool[nodes.Count];
        reaches.Clear();
        reaches[0] = true;
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (from, to) in edges)
                if (reaches[to] && !reaches[from]) changed = reaches[from] = true;
        }
        var cycle = sc.Cycle;
        cycle.Clear();
        for (int i = 1; i < nodes.Count; i++)
            if (reaches[i]) cycle.Add(nodes[i].Pc);
        return cycle.Count > 0 ? cycle : null;
    }

    /// <summary>Whether the code page lin holds what its translations were made from; if not, they are dropped.</summary>
    private bool Unchanged(ulong lin)
    {
        if (!_pages.TryGetValue(lin, out var p)) return false;
        return Unchanged(p, lin);
    }

    /// <summary><see cref="Unchanged(ulong)"/> for p, lin's page in <see cref="_pages"/>.</summary>
    private bool Unchanged(CodePage p, ulong lin)
    {
        if (p.Checked == _flushes) return true;
        // Only the lines translations were made from: a page is compared again after each flush
        // (each switch of address space too), most of it often not code that ran.
        // A run of lines at a time: one compare of more bytes each.
        for (ulong lines = p.Lines; lines != 0;)
        {
            int i = BitOperations.TrailingZeroCount(lines);
            int end = i + BitOperations.TrailingZeroCount(~(lines >> i));
            if (!new ReadOnlySpan<byte>(_base + lin + 64 * (ulong)i, 64 * (end - i)).SequenceEqual(p.Copy.AsSpan(64 * i, 64 * (end - i))))
            {
                DropPage(lin);
                return false;
            }
            lines = end >= 64 ? 0 : lines & ~0UL << end;
        }
        p.Checked = _flushes;
        return true;
    }

    /// <summary>Drops the code pages other CPUs said changed since this one last looked (<see cref="SharedCode"/>).</summary>
    private void CatchUp()
    {
        _sharedPages.Clear();
        if (!_shared!.Since(ref _sharedSeen, this, _sharedPages))
        {
            Reset();
            return;
        }
        foreach (ulong lin in _sharedPages)
        {
            if (lin == SharedCode.All) FlushAll();
            else DropPage(lin, publish: false);
        }
    }

    /// <summary>Forgets the translations of the code in page lin.</summary>
    private void DropPage(ulong lin, bool publish = true)
    {
        if (!_pages.Remove(lin, out var p)) return;
        p.Dropped = true;
        _c.Dropped++;
        if (_nc?.Shared == true)
        {
            // The other CPUs drop it too, at their next dispatch: its code here is guarded below.
            _shared!.DropArena(lin);
            if (publish) _shared.Publish(lin, this);
        }
        foreach (var b in p.Blocks)
        {
            if (_byPc.TryGetValue(b.Pc, out var cur) && cur == b)
            {
                _byPc.Remove(b.Pc);
                Forget(b, changed: true);
            }
        }
    }

    /// <summary>
    /// Gives a virtual page that now maps another linear page a cell of its own. In a shared arena
    /// the code made from the page it mapped before is not guarded when this CPU forgets it (another
    /// CPU may run it for its own mapping), so this CPU's link slots that still name that code must
    /// fail their check: they name the old cell, which is retired (zero) until the next epoch, and a
    /// reset unlinks the slots before that (<see cref="NativeCode.UnlinkCpuSlots"/>).
    /// </summary>
    private void NewPageCell(VPage vp)
    {
        ulong* old = vp.Cell;
        vp.Cell = NewCell();
        foreach (var b in vp.Blocks)
        {
            if (b.Cell != old) continue;
            b.Cell = vp.Cell;
            // Its jump cache entries name the old cell: they miss once and are filled again.
            int i = JumpIndex(b.Pc);
            if (_jump[i] == b) _jump[i] = null;
            if (_native != null) _native[4 * i] = 0;
            _xjump[4 * i] = 0;
        }
        RetireCell(old);
    }

    /// <summary>Forgets the blocks of virtual page vpn translated from linear page lin.</summary>
    /// <summary>
    /// Marks a virtual page as checked in this generation, mapping lin. Its cell says only that:
    /// blocks of the page made from another physical page (another process's code at the same
    /// address) must not run through it, so they leave the jump caches and the links.
    /// </summary>
    private void Recheck(VPage vp, ulong lin)
    {
        if (s_restore && vp.Gen != _gen) _seen.Add((vp, vp.Flushed, 0));
        if (vp.Lin != lin)
        {
            bool dropped = false;
            foreach (var b in vp.Blocks)
            {
                if (b.Lin == lin || b.Pages != null) continue;
                int i = JumpIndex(b.Pc);
                if (_jump[i] == b)
                {
                    _jump[i] = null;
                    if (_native != null) _native[4 * i] = 0;
                    if (_nc != null) _xjump[4 * i] = 0;
                }
                // Only native code links to native code; its entry guard stops links there.
                if (b.Native != 0 && !Guard(b)) dropped = true;
            }
            if (dropped) Unlink("vpage");
            if (_nc?.Shared == true && vp.Gen != 0) NewPageCell(vp);
        }
        (vp.Gen, vp.Lin) = (_gen, lin);
    }

    /// <summary>
    /// Forgets the blocks of virtual page vpn (mapping lin) whose first instruction kwemu runs: they
    /// hold no code, so no page of translations drops them, and the jump cache would keep sending
    /// that pc to kwemu after the guest wrote new code there (a JIT reusing its code memory).
    /// </summary>
    private void ForgetUntranslated(ulong vpn, ulong lin)
    {
        if (!_vpages.TryGetValue(vpn, out var vp) && !_parkedPages.TryGetValue((vpn, lin), out vp)) return;
        if (vp.Lin != lin && _parkedPages.TryGetValue((vpn, lin), out var pv)) ForgetUntranslated(pv, lin);
        ForgetUntranslated(vp, lin);
    }

    private void ForgetUntranslated(VPage vp, ulong lin)
    {
        foreach (var b in vp.Blocks.ToArray())
        {
            if (b.N != 0 || b.Lin != lin) continue;
            if (_byPc.TryGetValue(b.Pc, out var cur) && cur == b) _byPc.Remove(b.Pc);
            Forget(b);
        }
    }

    private static readonly bool s_park = NativeCode.Supported && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_PARK") != "0";
    private const int MaxParked = 1 << 16;
    /// <summary>
    /// Translations whose virtual page maps another linear page now, by (pc, linear page): kept
    /// (their <see cref="VPage"/> put aside) until that mapping returns (<see cref="Lookup"/>), their page changes, or a reset.
    /// </summary>
    private readonly Dictionary<(ulong Pc, ulong Lin), Block> _parked = [];

    /// <summary>
    /// Keeps b, the translation at its pc for a mapping that is not current now, for when it is
    /// again; false where it is not kept (the caller drops it).
    /// </summary>
    private bool Park(Block b)
    {
        if (!Parking || b.Gen == Dead || b.Native == 0 || b.Page is not { Dropped: false } || b.VP == null || b.VP.Lin != b.Lin) return false;
        if (_parked.Count >= MaxParked)
        {
            DropParked();
            // b's page may have been one of them: dropped already.
            if (b.Gen == Dead) return true;
        }
        int ji = JumpIndex(b.Pc);
        if (_jump[ji] == b) _jump[ji] = null;
        ulong tag = b.Pc ^ _epoch;
        if (_native != null && _native[4 * ji] == tag) _native[4 * ji] = 0;
        if (_xjump[4 * ji] == tag) _xjump[4 * ji] = 0;
        if (_parked.Remove((b.Pc, b.Lin), out var was) && was != b && was.Gen != Dead) Forget(was);
        _parked[(b.Pc, b.Lin)] = b;
        _c.Parked++;
        return true;
    }

    /// <summary>Whether translations of other mappings are kept (<see cref="Park"/>): each linear page a virtual page maps has its own <see cref="VPage"/>.</summary>
    private bool Parking => s_park && _nc is { Shared: false };

    /// <summary>
    /// Virtual pages of other mappings (vpn, linear page): their cells hold 0, so nothing runs
    /// their blocks (links and jump caches compare the cell) until <see cref="CurrentVPage"/> takes one back.
    /// </summary>
    private readonly Dictionary<(ulong Vpn, ulong Lin), VPage> _parkedPages = [];

    /// <summary>
    /// The virtual page vpn as it maps lin, made the one its translations are looked up in. With
    /// <see cref="Parking"/> that is the one of lin (the other mapping's is put aside); else the
    /// one of vpn, whose blocks of another mapping <see cref="Recheck"/> guards.
    /// </summary>
    private VPage CurrentVPage(ulong vpn, ulong lin)
    {
        ref var cur = ref CollectionsMarshal.GetValueRefOrAddDefault(_vpages, vpn, out _);
        if (cur == null)
        {
            if (!Parking || !_parkedPages.Remove((vpn, lin), out cur)) cur = new VPage(NewCell()) { Vpn = vpn, Lin = lin };
            return cur;
        }
        if (cur.Lin == lin || !Parking) return cur;
        if (cur.Blocks.Count == 0)
        {
            // Nothing to keep of it (Recheck takes it to lin), unless lin's is kept.
            if (_parkedPages.Remove((vpn, lin), out var back))
            {
                RetireCell(cur.Cell);
                cur = back;
            }
            return cur;
        }
        var old = cur;
        if (!_parkedPages.Remove((vpn, lin), out cur)) cur = new VPage(NewCell()) { Vpn = vpn, Lin = lin };
        // Nothing of it runs from now on: its cell (its blocks') and its regions' cells end.
        old.Gen = 0;
        foreach (var b in old.Blocks) if (b.Pages != null && b.Gen != Dead) *b.Cell = 0;
        if (_parkedPages.Remove((vpn, old.Lin), out var was)) DropBlocks(was);
        _parkedPages[(vpn, old.Lin)] = old;
        return cur;
    }

    /// <summary>Forgets the blocks of vp (no longer current).</summary>
    private void DropBlocks(VPage vp)
    {
        foreach (var b in vp.Blocks.ToArray())
        {
            if (_byPc.TryGetValue(b.Pc, out var c) && c == b) _byPc.Remove(b.Pc);
            Forget(b);
        }
    }

    /// <summary>Forgets every translation kept for other mappings.</summary>
    private void DropParked()
    {
        var pages = _parkedPages.Values.ToArray();
        foreach (var vp in pages) DropBlocks(vp);
        foreach (var b in _parked.Values.ToArray()) if (b.Gen != Dead) Forget(b);
        _parked.Clear();
        foreach (var vp in _parkedPages.Values) RetireCell(vp.Cell);
        _parkedPages.Clear();
    }

    private void DropVPage(ulong vpn, ulong lin)
    {
        if (_parkedPages.TryGetValue((vpn, lin), out var pv)) DropBlocks(pv);
        if (!_vpages.TryGetValue(vpn, out var vp)) return;
        foreach (var b in vp.Blocks.ToArray())
        {
            if (b.Lin != lin) continue;
            if (_byPc.TryGetValue(b.Pc, out var cur) && cur == b) _byPc.Remove(b.Pc);
            Forget(b);
        }
    }

    /// <summary>
    /// Drops a translation: from the jump caches (its own entry: a jump cache holds a translation
    /// only at its pc's index) and, by a new link generation, from every link to it.
    /// </summary>
    private void Forget(Block b, bool changed = false)
    {
        // A shared arena's code is guarded only when the code it was made from changed: another
        // CPU may run it for its own mapping of the page (the others take the change at their next
        // dispatch, SharedCode.Publish).
        if (b.Native != 0 && (changed || _nc?.Shared != true) && !Guard(b)) Unlink("forget");
        int ji = JumpIndex(b.Pc);
        if (_jump[ji] == b) _jump[ji] = null;
        ulong tag = b.Pc ^ _epoch;
        if (_native != null && _native[4 * ji] == tag) _native[4 * ji] = 0;
        if (_nc != null && _xjump[4 * ji] == tag) _xjump[4 * ji] = 0;
        ulong vpn = b.Pc >> 12;
        bool current = _vpages.TryGetValue(vpn, out var vp) && (b.VP == null || b.VP == vp);
        if (!current && b.VP != null && _parkedPages.TryGetValue((vpn, b.VP.Lin), out var pv) && pv == b.VP) vp = pv;
        else if (!current) vp = null;
        if (vp != null)
        {
            vp.Blocks.Remove(b);
            if (vp.Blocks.Count == 0)
            {
                if (current) _vpages.Remove(vpn);
                else _parkedPages.Remove((vpn, vp.Lin));
                RetireCell(vp.Cell);
            }
        }
        if (b.Pages != null && b.Gen != Dead)
        {
            foreach (ulong pvpn in b.Pages.Select(q => q.Vpn).Append(vpn))
                if (_extra.TryGetValue(pvpn, out var list))
                {
                    list.Remove(b);
                    if (list.Count == 0) _extra.Remove(pvpn);
                }
            RetireCell(b.Cell);
        }
        if (_parked.Count != 0 && _parked.TryGetValue((b.Pc, b.Lin), out var parked) && parked == b) _parked.Remove((b.Pc, b.Lin));
        b.Gen = Dead;
    }

    private void Reset()
    {
        // The native worker is not adding code meanwhile; what it has queued is dropped.
        _nlock.EnterWriteLock();
        try
        {
            _resetGen++;
            ResetLocked();
        }
        finally
        {
            _nlock.ExitWriteLock();
        }
    }

    private void ResetLocked()
    {
        _c.Resets++;
        _pgdGens.Clear();
        _spaces.Clear();
        _seen.Clear();
        _byPc.Clear();
        _parked.Clear();
        foreach (var vp in _parkedPages.Values) RetireCell(vp.Cell);
        _parkedPages.Clear();
        foreach (var p in _pages.Values) p.Dropped = true;
        _pages.Clear();
        foreach (var vp in _vpages.Values) RetireCell(vp.Cell);
        _vpages.Clear();
        foreach (var list in _extra.Values)
            foreach (var b in list)
                if (b.Gen != Dead)
                {
                    RetireCell(b.Cell);
                    b.Gen = Dead;
                }
        _extra.Clear();
        Array.Clear(_jump);
        if (_nc != null)
        {
            // No native code runs now (Lookup is the dispatcher's): the arena empties.
            if (!_nc.Shared) _nc.Clear();
            else if (_shared!.ArenaNo != _arenaSeen)
            {
                // This CPU's link slots are the new arena's from now on (the old one's workers
                // no longer write them), emptied of the old one's links.
                int used = _nc.DropCpuSlots((ulong*)(_s + L.Slots));
                NativeMemory.Clear(_s + L.Slots, (nuint)used * 16);
                (_nc, _arenaSeen) = _shared.Switch(_nc);
                UseArena();
                _linkSite = 0;
            }
            else
            {
                // The arena stays, and its code is not guarded when this CPU forgets it, so a link
                // slot could pass its check with a cell that the next epoch gives to another page.
                _nc.UnlinkCpuSlots((ulong*)(_s + L.Slots));
            }
            NativeMemory.Clear(_xjump, 32 << JumpBits);
        }
        NewEpoch();
    }

    // ---- compiling ------------------------------------------------------------------

    /// <summary>
    /// Native code is made on threads of its own (<see cref="NativeWorkers"/>) (CSLINUX_BBJIT_ASYNC=0: on the guest's, when the
    /// block is translated): the guest runs the block on kwemu meanwhile, and the making and the
    /// checking of the code (<see cref="CodeCheck"/>) stay off its path.
    /// </summary>
    private static readonly bool s_asyncEnv = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_ASYNC") != "0" && Environment.ProcessorCount > 1;
    private static bool s_async => s_asyncEnv && !s_deterministic;

    private readonly ConcurrentQueue<Block> _nqueue = new(), _nhot = new();
    private readonly SemaphoreSlim _nsignal = new(0);
    /// <summary>Held (shared) while a worker makes code, and (alone) by <see cref="Reset"/>.</summary>
    private readonly ReaderWriterLockSlim _nlock = new();
    private readonly List<Thread> _nthreads = [];
    private volatile bool _nstop;
    /// <summary>Workers about to wait or waiting: only then does a new block signal one.</summary>
    private int _nidle;
    private int _resetGen;
    /// <summary>Blocks the workers made code for, and how many of those this thread has synchronized with.</summary>
    private int _published, _synced;

    /// <summary>
    /// Threads that make native code (CSLINUX_BBJIT_WORKERS): three where the host has four CPUs or
    /// more and the guest one (the guest's thread runs kwemu while blocks wait in the queue: in an
    /// SDK build two thirds of the blocks kwemu ran had been queued; 100 runs of ls -l in Debian
    /// took 1.50 s with two, 1.40 s with three and 1.45 s with four on four x64 CPUs; arm64 keeps
    /// two until it is measured there), else one. Each CPU of an SMP guest has its own on x64 too
    /// (each translates the code it runs itself, so a process that moves to a CPU that has not
    /// run its code waits for all of it again: five node runs under --cpus 4 took 11% less time
    /// with three than with one, and four parallel jobs no longer); arm64 keeps one there.
    /// </summary>
    private int NativeWorkers => int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_WORKERS"), out int n) && n > 0
        ? Math.Min(n, 8) : Environment.ProcessorCount < 4 ? 1 : _shared == null ? (NativeCode.IsArm64 ? 2 : 3) : NativeCode.IsArm64 ? 1 : 3;

    private void NativeEnqueue(Block b, bool hot = false)
    {
        (hot ? _nhot : _nqueue).Enqueue(b);
        if (_nmax == 0)
        {
            _nmax = NativeWorkers;
            _npoll = PollTicks;
        }
        // A release on every block contends with the workers for the semaphore's lock: only for
        // an idle one. The enqueue above is interlocked, so this read comes after it (a worker's
        // side is the increment below and its second look at the queue).
        // A wake costs the guest's thread a system call that waits on the sleeper's CPU (about 3%
        // of a dotnet build's guest-thread time, 570k wakes per SDK console session): at most one
        // every s_wakeTicks while a worker that took a block lately waits only a millisecond
        // (_nshort; it looks at the queues again then), except for a block the guest waits on (hot).
        if (Volatile.Read(ref _npolling) == 0 && Volatile.Read(ref _nidle) > 0)
        {
            long now = s_wakeTicks > 0 ? Stopwatch.GetTimestamp() : 0;
            if (hot || Volatile.Read(ref _nshort) == 0 || now - _nwokeAt >= s_wakeTicks)
            {
                _nwokeAt = now;
                _c.Wakes++;
                _nsignal.Release();
            }
        }
        // No worker free to take it: start the missing ones (blocks come in bursts; a worker that
        // has had nothing to do for a while exits, NativeWork). Read after the enqueue, as a
        // leaving worker's count.
        else if (Volatile.Read(ref _npolling) == 0)
        {
            Volatile.Write(ref _nbusyAt, Environment.TickCount64);
            // All at the first block (a guest's first code comes in a burst); later one at a time,
            // for code that comes after the workers left.
            int live = Volatile.Read(ref _nlive), want = _nstarted ? live + 1 : _nmax;
            if (live < _nmax && Interlocked.CompareExchange(ref _nlive, want, live) == live)
            {
                _nstarted = true;
                for (int i = live; i < want; i++) StartNativeWorker();
            }
        }
    }

    /// <summary>Workers running or starting (<see cref="NativeWorkers"/> at most, one more briefly).</summary>
    private int _nlive;
    /// <summary>NativeWorkers and PollTicks, read at the first block.</summary>
    private int _nmax;
    private long _npoll;
    private bool _nstarted;

    /// <summary>
    /// How long the workers wait with less to do than they are before one exits
    /// (CSLINUX_BBJIT_IDLE_MS, 2 s): all but one go once no block has found every worker busy for
    /// that long, the last once no block came at all. A guest that runs code it has translated
    /// keeps no threads for translating.
    /// </summary>
    private static readonly long s_nidleMs =
        int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_IDLE_MS"), out int ms) && ms > 0 ? ms : 2000;

    /// <summary>When (Environment.TickCount64) a block last found no worker free, and a worker last took one.</summary>
    private long _nbusyAt, _ntookAt;

    private void StartNativeWorker()
    {
        var t = new Thread(NativeWork) { IsBackground = true, Name = "bbjit native" };
        lock (_nthreads)
        {
            if (_nstop)
            {
                Interlocked.Decrement(ref _nlive);
                return;
            }
            _nthreads.RemoveAll(w => (w.ThreadState & System.Threading.ThreadState.Stopped) != 0);
            _nthreads.Add(t);
            t.Start();
        }
    }

    /// <summary>
    /// How long a worker with nothing to do looks at the queues before it sleeps
    /// (CSLINUX_BBJIT_POLL, microseconds; 0, the default, sleeps at once). Polling took host CPU
    /// for nothing: on a cloud x64 box (4 CPUs, three workers) an SDK `dotnet new` + `build` used
    /// 107-111 s of user CPU polling 500 µs, 53-55 s sleeping at once, and ran 39-41 s instead of
    /// 43-45; two such machines side by side 42-47 s instead of 52-53 s (the workers of an SMP
    /// guest's CPUs polling had already taken the host CPUs from the guest's: four parallel jobs
    /// under --cpus 4 ran twice as long). Five node starts and a JSON run took a third less CPU in the same time.
    /// </summary>
    private long PollTicks => (int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_POLL"), out int us) && us >= 0
        ? us : 0) * Stopwatch.Frequency / 1_000_000;

    /// <summary>Workers polling the queues: while one is, a new block needs no signal (it looks again after it stops).</summary>
    private int _npolling;
    /// <summary>When the last idle worker was signaled (<see cref="NativeEnqueue"/>).</summary>
    private long _nwokeAt;

    /// <summary>
    /// CSLINUX_BBJIT_WAKE_US (200): the least time between two signals to idle workers; 0 signals
    /// at every block as before.
    /// </summary>
    private static readonly long s_wakeTicks = (int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_WAKE_US"), out int wu) && wu >= 0 ? wu : 200) * Stopwatch.Frequency / 1_000_000;

    /// <summary>
    /// Idle workers waiting a millisecond at a time (<see cref="NativeEnqueue"/> may leave them
    /// unsignaled): those that took a block in the last ShortMs. The others wait for a signal, so
    /// that a guest that stopped translating keeps no worker waking up.
    /// </summary>
    private int _nshort;
    private const int ShortMs = 20;

    /// <summary>Whether a block came into a queue within ticks (<see cref="PollTicks"/>).</summary>
    private bool Poll(long ticks)
    {
        if (ticks == 0) return false;
        Interlocked.Increment(ref _npolling);
        long end = Stopwatch.GetTimestamp() + ticks;
        bool got = false;
        while (!_nstop)
        {
            if (!_nqueue.IsEmpty || !_nhot.IsEmpty)
            {
                got = true;
                break;
            }
            if (Stopwatch.GetTimestamp() > end) break;
            Thread.SpinWait(8);
        }
        // A block queued while the count was up was not signaled: the second look below (or the
        // caller's dequeue) finds it.
        Interlocked.Decrement(ref _npolling);
        return got;
    }

    private void NativeWork()
    {
        long poll = _npoll;
        while (true)
        {
            if (_nqueue.IsEmpty && _nhot.IsEmpty && !Poll(poll))
            {
                Interlocked.Increment(ref _nidle);
                // A block queued before the count was seen: look again before waiting. A short
                // wait bounds how long a block left unsignaled waits (_nshort, read by the
                // enqueue after its interlocked enqueue, like _nidle); a long one only the cost of
                // a missed signal, which the protocol rules out.
                if (s_wakeTicks > 0 && Environment.TickCount64 - Volatile.Read(ref _ntookAt) < ShortMs)
                {
                    Interlocked.Increment(ref _nshort);
                    if (_nqueue.IsEmpty && _nhot.IsEmpty) _nsignal.Wait(1);
                    Interlocked.Decrement(ref _nshort);
                }
                else if (_nqueue.IsEmpty && _nhot.IsEmpty) _nsignal.Wait(100);
                Interlocked.Decrement(ref _nidle);
                if (_nstop) return;
                // Nothing came (a signal can be left from a block another worker took).
                if (_nqueue.IsEmpty && _nhot.IsEmpty && Quiet())
                {
                    // Leave; a block queued after this count was seen starts another
                    // (NativeEnqueue), and one queued before it is seen here.
                    Interlocked.Decrement(ref _nlive);
                    if (_nqueue.IsEmpty && _nhot.IsEmpty) return;
                    Interlocked.Increment(ref _nlive);
                }
            }
            if (_nstop) return;
            while (_nhot.TryDequeue(out var b) || _nqueue.TryDequeue(out b))
            {
                Volatile.Write(ref _ntookAt, Environment.TickCount64);
                if (_nstop) return;
                if (b.Gen == Dead || _machine.Exited || Interlocked.Exchange(ref b.Claimed, 1) != 0) continue;
                bool made, live;
                // Workers make code at once (NativeCode places it under its own lock); a reset waits.
                _nlock.EnterReadLock();
                try
                {
                    live = b.ResetGen == _resetGen && b.Gen != Dead;
                    made = live && TryNative(b);
                }
                finally
                {
                    _nlock.ExitReadLock();
                }
                if (!made && live && IlBackEnd)
                {
                    Volatile.Write(ref b.Claimed, 0);
                    Enqueue(b);
                }
            }
        }
    }

    /// <summary>Whether a worker waiting with nothing to do is one too many (<see cref="s_nidleMs"/>).</summary>
    private bool Quiet()
    {
        long now = Environment.TickCount64;
        return now - Volatile.Read(ref _nbusyAt) > s_nidleMs
            && (Volatile.Read(ref _nlive) > 1 || now - Volatile.Read(ref _ntookAt) > s_nidleMs);
    }

    /// <summary>Stops the native worker (before the arena goes).</summary>
    private void StopNative()
    {
        Thread[] threads;
        lock (_nthreads)
        {
            _nstop = true;
            threads = [.. _nthreads];
        }
        if (threads.Length == 0) return;
        _nsignal.Release(threads.Length);
        foreach (var t in threads) t.Join();
    }

    /// <summary>Threads of the pool that compile at once.</summary>
    private static readonly int s_workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Times a block is found not ready yet before it goes to the front of the compile queue.</summary>
    private const int Impatient = 32;

    private void Enqueue(Block b, bool hot = false)
    {
        (hot ? _hot : _queue).Enqueue(b);
        StartWorker();
    }

    private void StartWorker()
    {
        int n = Volatile.Read(ref _working);
        while (n < s_workers)
        {
            int seen = Interlocked.CompareExchange(ref _working, n + 1, n);
            if (seen == n)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static c => c.Work(), this, preferLocal: false);
                return;
            }
            n = seen;
        }
    }

    private void Work()
    {
        // With a limit of the machine's processor time, what translates for it counts too.
        if (_machine.CpuLimit is not { } limit)
        {
            Translate(null);
            return;
        }
        long before = ThreadTime.Now();
        Translate(() =>
        {
            long now = ThreadTime.Now();
            limit.Use(now - before);
            before = now;
        });
    }

    private void Translate(Action? charge)
    {
        while (true)
        {
            while (_hot.TryDequeue(out var b) || _queue.TryDequeue(out b))
            {
                if (b.Gen == Dead || _machine.Exited || Interlocked.Exchange(ref b.Claimed, 1) != 0) continue;
                long start = Stopwatch.GetTimestamp();
                try
                {
                    Compile(b);
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _c.Refused);
                    if (s_trace) Console.Error.WriteLine($"bbjit: {b.Pc:x}: {e.Message}");
                }
                Interlocked.Add(ref _compileTicks, Stopwatch.GetElapsedTime(start).Ticks);
                charge?.Invoke();
            }
            Interlocked.Decrement(ref _working);
            // Queued after the queues were seen empty, before this worker left: take it if no other does.
            if (_hot.IsEmpty && _queue.IsEmpty) return;
            int n = Volatile.Read(ref _working);
            if (n >= s_workers || Interlocked.CompareExchange(ref _working, n + 1, n) != n) return;
        }
    }

    private readonly Dictionary<ulong, int> _coldHist = [];

    /// <summary>
    /// CSLINUX_BBJIT_FALLBACKS=file: counts the instructions kwemu runs that the translator does not
    /// take, by word, and writes them to the file (most run first) when the process exits.
    /// </summary>
    private static readonly string? s_fallbackFile = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_FALLBACKS");
    private static readonly Dictionary<uint, long>? s_fallbacks = s_fallbackFile != null ? [] : null;

    static BlockCpu()
    {
        if (s_fallbacks != null)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                lock (s_fallbacks)
                    File.WriteAllLines(s_fallbackFile!, s_fallbacks.OrderByDescending(p => p.Value).Select(p => $"{p.Key:x8} {p.Value}"));
            };
    }

    private void CountFallbacks(ulong cpu, ulong n)
    {
        if ((_pc & 3) != 0 || !FetchPage(cpu, _pc, out ulong lin)) return;
        lock (s_fallbacks!)
            for (ulong q = 0; q < n && (_pc & 0xfff) + 4 * q < PageSize; q++)
            {
                uint w = Le32(lin + (_pc & 0xfff) + 4 * q);
                if (A64.Decode(w) is { Op: Op.Fallback } or { Op: Op.Simd, Sop: SimdOp.None })
                    CollectionsMarshal.GetValueRefOrAddDefault(s_fallbacks, w, out _)++;
            }
    }
    private readonly Dictionary<ulong, (uint, uint, uint, uint, uint, uint)> _coldWords = [];
    private long _watch;
    private static readonly bool s_trace2 = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_TRACE") == "2";
    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_TRACE") == "1";

    /// <summary>Testing on x64: also translates every region to arm64 code and checks it (never runs it).</summary>
    private static readonly bool s_a64Dry = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_A64DRY") == "1";

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Install checks that dynamic code runs.")]
    private static void Compile(Block b)
    {
        DynamicMethod method = new BlockEmitter(b.Pc, b.Code!, b.More).Emit();
        // Compiled now, on this thread: with no object first, the method returns at once.
        method.CreateDelegate<Func<object?, nint, ulong>>()(null, 0);
        var del = method.CreateDelegate<Func<nint, ulong>>(b);
        b.Target = b;
        b.Del = del;
        b.Fn = JitCode.Direct ? JitCode.DirectEntry(del) : 0;
        b.Code = null;
        b.More = null;
        b.Ready = true;
    }

    // ---- stores of kwemu ---------------------------------------------------------------

    /// <summary>Whether w writes memory (or says code changed, IC IVAU): what <see cref="InvalidateStoreTarget"/> looks at.</summary>
    private bool MayStore(uint w)
    {
        if (A64.IsIcIvau(w)) return true;
        if ((w & 0x0a000000) != 0x08000000 && (w & 0xffffffe0) != 0xd50b7420) return false;
        return StoreRange(w, out _, out _);
    }

    /// <summary>
    /// Drops the translations a store kwemu is about to make could change: for a store or DC ZVA,
    /// the pages it may write; for IC IVAU, the page of its address.
    /// </summary>
    private void InvalidateStoreTarget(ulong cpu)
    {
        if (_pages.Count == 0 && _shared == null && !_interp || !FetchPage(cpu, _pc, out ulong lin) || (_pc & 3) != 0) return;
        uint w = Le32(lin + (_pc & 0xfff));
        if (A64.IsIcIvau(w))
        {
            int g = (int)(w & 31);
            if (g == 31) return;
            if (Walk(cpu, X[g], AccRead, out ulong page) || Walk(cpu, X[g], AccExec, out page))
            {
                _shared?.Publish(page, this);
                if (_interp) DropOps(page);
                if (_pages.ContainsKey(page)) DropPage(page);
                ForgetUntranslated(PageOf(X[g]), page);
            }
            return;
        }
        if (!StoreRange(w, out ulong lo, out ulong hi)) return;
        for (ulong va = lo & ~0xfffUL; va < hi; va += PageSize)
        {
            if (Walk(cpu, va, AccWrite, out ulong page))
            {
                if (_interp) StoreOps(page, Math.Max(va, lo), (int)(Math.Min(va + PageSize, hi) - Math.Max(va, lo)));
                if (_pages.ContainsKey(page)) DropPage(page);
            }
            if (va + PageSize < va) break;
        }
    }

    /// <summary>The guest addresses the instruction w may write, from the current registers.</summary>
    private bool StoreRange(uint w, out ulong lo, out ulong hi)
    {
        lo = hi = 0;
        ulong Xz(uint g) => g == 31 ? 0 : X[g];
        if ((w & 0xffffffe0) == 0xd50b7420)
        {
            lo = Xz(w & 31) & ~63UL;
            hi = lo + 64;
            return true;
        }
        if ((w & 0x0a000000) != 0x08000000) return false;
        ulong b = X[A64.Bits(w, 9, 5)];
        bool simd = A64.Bits(w, 26, 26) == 1;
        if ((w & 0x3f000000) == 0x08000000)
        {
            if (A64.Bits(w, 22, 22) == 1 && A64.Bits(w, 21, 21) == 0 && A64.Bits(w, 23, 23) == 0) return false;
            (lo, hi) = (b, b + 16);
            return true;
        }
        if ((w & 0xbe000000) == 0x0c000000)
        {
            if (A64.Bits(w, 22, 22) == 1) return false;
            (lo, hi) = (b, b + 64);
            return true;
        }
        if ((w & 0x3b000000) == 0x18000000) return false;
        if ((w & 0x38000000) == 0x28000000)
        {
            if (A64.Bits(w, 22, 22) == 1) return false;
            uint opc = A64.Bits(w, 31, 30);
            int scale = simd ? 2 + (int)opc : opc == 2 ? 3 : 2;
            ulong va = A64.Bits(w, 25, 23) == 1 ? b : b + (ulong)(A64.Sext(A64.Bits(w, 21, 15), 7) << scale);
            (lo, hi) = (va, va + (2UL << scale));
            return true;
        }
        if ((w & 0x38000000) == 0x38000000)
        {
            if (A64.Bits(w, 24, 24) == 0 && A64.Bits(w, 21, 21) == 1 && A64.Bits(w, 11, 10) == 0)
            {
                (lo, hi) = (b, b + 8);
                return true;
            }
            uint size = A64.Bits(w, 31, 30), opc = A64.Bits(w, 23, 22);
            int scale = (int)size;
            if (simd)
            {
                if ((opc & 1) == 1) return false;
                if (opc >= 2) scale = 4;
            }
            else if (opc != 0)
            {
                return false;
            }
            ulong va;
            if (A64.Bits(w, 24, 24) == 1) va = b + ((ulong)A64.Bits(w, 21, 10) << scale);
            else if (A64.Bits(w, 21, 21) == 1) va = b + A64.ExtendReg(Xz(A64.Bits(w, 20, 16)), (int)A64.Bits(w, 15, 13), A64.Bits(w, 12, 12) == 1 ? scale : 0);
            else if (A64.Bits(w, 11, 10) == 1) va = b;
            else va = b + (ulong)A64.Sext(A64.Bits(w, 20, 12), 9);
            (lo, hi) = (va, va + (1UL << scale));
            return true;
        }
        return false;
    }
}
