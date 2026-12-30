using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wasm2Cs.Runtime;

namespace CsLinux.Jit.Direct;

/// <summary>
/// An experiment (CSLINUX_DIRECT=1): the guest CPU on an arm64 Linux host's own, without a
/// hypervisor. The guest's EL0 code runs unchanged in host processes that have only the guest's
/// pages mapped (stub.c), one for each guest address space. It takes kwemu's kw_run and TLB hooks in
/// the kernel's function table, as <see cref="Hv.HvCpu"/> does.
/// </summary>
/// <remarks>
/// <para>
/// The guest's memory is a memfd that this process and the stubs share. A stub's mappings are a TLB
/// of the guest's page tables: made as accesses fault, dropped as the kernel flushes, and looked up
/// again when the kernel comes back to an address space after a flush of another.
/// </para>
/// <para>
/// A system call (SIGSYS, by seccomp) or a fault (SIGSEGV) stops the stub in its signal handler,
/// whose frame holds the guest's registers. The frame is in the stub's mailbox, which this class
/// has mapped too: it reads and writes the registers there, lists the mappings to make, and gives
/// the turn back. As with <see cref="Hv.HvCpu"/>, a nanosecond counts as an instruction and what the
/// processor refuses for another reason than the guest's page tables is kwemu's, one instruction at
/// a time.
/// </para>
/// </remarks>
internal sealed unsafe class DirectCpu
{
    private const ulong CpuPhysBase = 0, CpuPgd = 8, CpuIrq = 16, CpuBudget = 24, CpuICount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const uint EvBudget = 0, EvSyscall = 1, EvFault = 2, EvUndefined = 3, EvInterrupt = 6;
    private const ulong ExactBudget = 256, MinSlice = 1_000_000, MaxSlice = 2_000_000;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128;
    private const int AccRead = 0, AccWrite = 1, AccExec = 2;

    // struct mail and struct list (stub.c) and the layout of a mailbox.
    internal const int SlotSize = 65536, ListOff = 4096, OpsOff = ListOff + 64, AltStackOff = 24576, MaxOps = (AltStackOff - OpsOff) / 32, Slots = 65;
    internal const int MailTurn = 0, MailStubWaits = 8, MailSig = 12, MailFrame = 16, MailFailed = 24, MailPid = 28, MailError = 32, MailTpidr = 40;
    internal const int ListNumber = ListOff, ListCount = ListOff + 8, ListAgain = ListOff + 16, ListSpin = ListOff + 24, ListAttest = ListOff + 28, ListHostWaits = ListOff + 32;
    /// <summary>The attest words: one of each slot, a cache line apart.</summary>
    internal const int AttestStride = 64;
    /// <summary>The files' sizes.</summary>
    internal const int AttestSize = 8192, MailSize = SlotSize * Slots;
    /// <summary>Where the stub has its mailbox, and the addresses it keeps for itself.</summary>
    internal const ulong StubBase = 0x5a5a_0000_0000, StubMail = StubBase + 0x10_0000, StubEnd = StubBase + 0x20_0000;
    /// <summary>The addresses no guest page is mapped at (seccomp refuses it): the stub's 4 GiB and the 4 GiB before.</summary>
    private const ulong KeepBase = StubBase - (1UL << 32), KeepSize = 2UL << 32;
    private const int SIGILL = 4, SIGSEGV = 11, SIGKILL = 9, SIGURG = 23, SIGSYS = 31;

    // The signal frame's ucontext on arm64: fault_address, x0-x30, sp, pc, pstate, then records.
    internal const int UcFault = 176, UcX = 184, UcSp = 432, UcPc = 440, UcPstate = 448, UcRecords = 464, UcEnd = UcRecords + 4096;
    private const uint FpsimdMagic = 0x46508001, EsrMagic = 0x45535201;

    // struct kw_regs.
    private const int RegsSp = 248, RegsPc = 256, RegsNzcv = 264, RegsFpcr = 268, RegsFpsr = 272, RegsTpidr = 280, RegsV = 288;

    /// <summary>The mappings a stub may have before all go (vm.max_map_count is 65,530 by default).</summary>
    private const int MaxMaps = 60_000;

    private struct MapOp
    {
        public ulong Va, Off, Len, Prot;
    }

    /// <summary>A guest address space (by its page table's pgd) and the process that runs it.</summary>
    private sealed class Space
    {
        public ulong Pgd;
        /// <summary>Process: its pidfd.</summary>
        public int Slot, Pid, Process;
        public byte* Mail, Attest;
        /// <summary>The list's number: the guest is stopped while the attest word is the same.</summary>
        public int Number;
        public long Seq, LastUse;
        /// <summary>What of its processor time <see cref="TakeProcessorTime"/> has told.</summary>
        public long Charged;
        /// <summary>At most this many mappings are in the process.</summary>
        public int Maps;
        /// <summary>What it has mapped, by 2 MiB region: offset in the guest's memory | PROT_*, or 0.</summary>
        public readonly Dictionary<ulong, ulong[]> Regions = [];
        /// <summary>Mappings to make or drop before it runs again.</summary>
        public readonly List<MapOp> Ops = [];
        /// <summary>Ops drops a page after an op that maps some: the stub must not be left with that list (see Go).</summary>
        public bool Mixed;
        /// <summary>Ops has one that maps.</summary>
        public bool HasMap;
    }

    private readonly Machine _machine;
    private readonly byte* _base;
    private readonly ulong _size;
    private readonly FuncRef _run, _setPgd, _flushAll, _flushRange;
    private readonly int _number, _ram, _mailFd, _attestFd;
    private readonly bool _smp, _ownsRam;
    /// <summary>With several CPUs: the kernel took another address space since _cur's was last run.</summary>
    private bool _left;
    private readonly byte* _mail, _attest;
    private readonly Space?[] _spaces = new Space?[Slots];
    /// <summary>The process that was killed in a slot (<see cref="Kill"/>), until it is gone; or -1.</summary>
    private readonly int[] _dying = new int[Slots];
    /// <summary>The last list number used in each slot.</summary>
    private readonly int[] _numbers = new int[Slots];
    private readonly Zygote _zygote;
    private Space? _cur;
    private long _seq, _useClock;
    /// <summary>Where the guest's memory begins in the machine's.</summary>
    private ulong _physBase;
    private ulong _lastFaultPc = ulong.MaxValue, _lastFaultPage;
    private bool _guestFault, _freed;
    private ulong _pendingVa = ulong.MaxValue, _pendingPgd;
    private int _pendingAccess;

    /// <summary>Pages of the guest's tables looked up for one fault (as Linux's fault_around_bytes: 64 KiB).</summary>
    private const int Around = 16;
    /// <summary>How long each side spins for the other before it sleeps: here in microseconds, in the stub in rounds.</summary>
    private const int SpinUs = 20, StubSpin = 5000;
    /// <summary>What has run guest code lately (see Crowded), in this whole process.</summary>
    private static DirectCpu[] s_cpus = [];
    private static readonly Lock s_cpusLock = new();
    private long _lastRun, _crowdedRuns;
    private int _look;
    private bool _crowded;

    /// <summary>
    /// Whether as many of the guest's CPUs are at work as the host has cores. A side that spins then keeps
    /// a core from another CPU's side that has work, and all of them wait: four pipelines on four CPUs took
    /// eight times as long as on one. Looked up now and then, as the guest's CPUs come and go in milliseconds.
    /// </summary>
    private bool Crowded(long now)
    {
        Volatile.Write(ref _lastRun, now);
        if ((++_look & 15) != 0) return _crowded;
        int busy = 0;
        foreach (var c in Volatile.Read(ref s_cpus))
            if (now - Volatile.Read(ref c._lastRun) < Stopwatch.Frequency / 5000) busy++;
        return _crowded = busy >= Environment.ProcessorCount;
    }

    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSLINUX_DIRECT_TRACE") is not (null or "" or "0");
    private long _runs, _syscalls, _faults, _fills, _pages, _guestFaults, _prefills, _kwemuSteps, _slices, _spawns, _reuses, _switches, _revalidations, _resets, _refaults, _violations, _sleeps, _kicks, _ops, _batches, _inGuest;
    private readonly Dictionary<uint, long> _steps = [];
    /// <summary>For the trace: runs, their time, and mappings made, by whether the stub slept (1), had mappings to make (2) and stopped at a fault (4).</summary>
    private readonly long[] _kindRuns = new long[8], _kindTime = new long[8], _kindOps = new long[8];
    private long _takeTime;

    /// <summary>Why this host cannot run the guest's code in processes, or null (starting the stub may still fail).</summary>
    public static HostFeatureLack? WhyNot()
    {
        if (!OperatingSystem.IsLinux()) return HostFeatureLack.NotImplemented("cs-linux has it on Linux only");
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            return HostFeatureLack.Unavailable($"needs an arm64 host, as the guest is arm64; this one is {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}");
        if (Environment.SystemPageSize != 4096) return HostFeatureLack.Unavailable($"needs a kernel with 4 KiB pages; this one's have {Environment.SystemPageSize >> 10} KiB");
        // What stub.c sets, asked for: the guest's reads of the counter must trap.
        const int PR_GET_TSC = 25;
        int tsc;
        return prctl(PR_GET_TSC, &tsc, 0, 0, 0) == 0 ? null : HostFeatureLack.NeedsSetup("needs Linux 6.12 or later", "boot a newer kernel");
    }

    public static readonly bool Enabled = Environment.GetEnvironmentVariable("CSLINUX_DIRECT") == "1";

    /// <summary>
    /// Takes the UP kernel's kw_run and TLB hooks, or says on stderr why it cannot and returns null. With
    /// <paramref name="jit"/>, <paramref name="blocks"/> is the block JIT, installed first: it runs what is new
    /// (see <see cref="OnJit"/>), and everything when null is returned.
    /// </summary>
    public static DirectCpu? Install(Machine machine, bool jit, out Block.BlockCpu? blocks) =>
        Install(machine, machine.Kernel.__indirect_function_table, (uint)Block.BlockCpu.KwRunSlot, 0, null, smp: false, jit, out blocks);

    /// <summary>
    /// The same for CPU <paramref name="number"/> of the SMP kernel (its hooks name the CPU), in its instance's
    /// table. Each CPU has processes of its own for the address spaces it runs, as each has a TLB; they
    /// map the one file of the guest's memory, CPU 0's (<paramref name="first"/>).
    /// </summary>
    /// <remarks><paramref name="shared"/>: the CPUs have a block JIT each too (<see cref="OnJit"/>), <paramref name="blocks"/>; null: they do not.</remarks>
    public static DirectCpu? InstallSmp(Machine machine, Table table, uint slot, int number, DirectCpu? first, Block.SharedCode? shared, out Block.BlockCpu? blocks) =>
        Install(machine, table, slot, number, first, smp: true, jit: shared != null, out blocks, shared);

    private static DirectCpu? Install(Machine machine, Table table, uint slot, int number, DirectCpu? first, bool smp, bool jit, out Block.BlockCpu? blocks, Block.SharedCode? shared = null)
    {
        blocks = null;
        if ((Zygote.Prepared ? Zygote.PreparedError : WhyNot()?.ToString()) is { } why)
        {
            Console.Error.WriteLine($"cslinux: CSLINUX_DIRECT: {why}; the guest's code runs as without it");
            return null;
        }
        FuncRef Slot(uint s, string name) => table.Get(s) is FuncRef f && f.Name == name ? f : throw new InvalidOperationException($"the kernel's table has no {name} at slot {s}");
        try
        {
            var kwemu = Slot(slot, "kw_run");
            if (jit) blocks = Block.BlockCpu.Install(machine, table, (int)slot, shared);
            string by = blocks != null ? "bbjit." : "";
            var cpu = new DirectCpu(machine, number, smp, first, kwemu, Slot(slot + 1, by + "kw_set_pgd"), Slot(slot + 2, by + "kw_flush_tlb_all"), Slot(slot + 3, by + "kw_flush_tlb_range"));
            if (blocks != null)
            {
                cpu._jit = Slot(slot, "bbjit.kw_run");
                cpu._blocks = blocks;
                if (first != null) cpu._jitTimes = first._jitTimes;
                if (smp) cpu._codePages = first?._codePages ?? new CodePages(shared!, machine.Memory.Size);
                cpu._codePages?.Add(cpu);
                blocks.ShareWithProcesses(cpu._codePages);
            }
            table.Set(slot, new FuncRef((nint)(cpu._codePages != null ? (delegate*<object, long, long, int>)&RunEntryShared : &RunEntry), cpu, cpu._run.TypeId, "direct.kw_run"));
            if (smp)
            {
                table.Set(slot + 1, new FuncRef((nint)(delegate*<object, long, long, void>)&SetPgdEntrySmp, cpu, cpu._setPgd.TypeId, "direct.kw_set_pgd"));
                table.Set(slot + 2, new FuncRef((nint)(delegate*<object, long, void>)&FlushAllEntrySmp, cpu, cpu._flushAll.TypeId, "direct.kw_flush_tlb_all"));
            }
            else table.Set(slot + 2, new FuncRef((nint)(delegate*<object, void>)&FlushAllEntry, cpu, cpu._flushAll.TypeId, "direct.kw_flush_tlb_all"));
            table.Set(slot + 3, new FuncRef((nint)(delegate*<object, long, long, long, void>)&FlushRangeEntry, cpu, cpu._flushRange.TypeId, "direct.kw_flush_tlb_range"));
            lock (s_cpusLock) s_cpus = [.. s_cpus, cpu];
            return cpu;
        }
        // (Not for a later CPU: kwemu alone there would not see the code that the others' processors changed.)
        catch (Exception e) when (number == 0 && e is (InvalidOperationException or System.ComponentModel.Win32Exception))
        {
            Console.Error.WriteLine($"cslinux: CSLINUX_DIRECT: {e.Message}; the guest's code runs as without it");
            return null;
        }
    }

    private DirectCpu(Machine machine, int number, bool smp, DirectCpu? first, FuncRef run, FuncRef setPgd, FuncRef flushAll, FuncRef flushRange)
    {
        _machine = machine;
        _ended = () => machine.Exited;
        (_number, _smp, _ownsRam) = (number, smp, first == null);
        _base = machine.Memory.Base;
        _size = machine.Memory.Size;
        (_run, _setPgd, _flushAll, _flushRange) = (run, setPgd, flushAll, flushRange);
        Array.Fill(_dying, -1);
        _zygote = Zygote.Take(first?._ram ?? -1);
        (_ram, _mailFd, _attestFd) = (_zygote.Ram, _zygote.Mail, _zygote.Attest);
        if (_ownsRam && ftruncate(_ram, (nint)_size) != 0) throw Failed("memfd");
        _mail = (byte*)mmap(null, MailSize, PROT_READ | PROT_WRITE, MAP_SHARED, _mailFd, 0);
        _attest = (byte*)mmap(null, AttestSize, PROT_READ, MAP_SHARED, _attestFd, 0);
        if (_mail == (byte*)-1 || _attest == (byte*)-1) throw Failed("mmap");
        if (!WaitTurn(_mail)) throw new InvalidOperationException("the stub did not start");
    }

    private static InvalidOperationException Failed(string what) => new($"{what}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

    /// <summary>
    /// Puts the memfd in the place of the guest's memory: called once, before anything but the kernel's
    /// image is in it. Its first <paramref name="used"/> bytes are kept, the rest is zeros.
    /// </summary>
    public void TakeMemory(ulong used)
    {
        const ulong Chunk = 65536;
        byte* view = used == 0 ? null : (byte*)mmap(null, (nuint)used, PROT_READ | PROT_WRITE, MAP_SHARED, _ram, 0);
        if (view == (byte*)-1) throw Failed("mmap");
        for (ulong a = 0; a < used; a += Chunk)
        {
            var from = new ReadOnlySpan<byte>(_base + a, (int)Math.Min(Chunk, used - a));
            if (from.ContainsAnyExcept((byte)0)) from.CopyTo(new Span<byte>(view + a, from.Length));
        }
        if (used != 0) munmap(view, (nuint)used);
        if (mmap(_base, (nuint)_size, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, _ram, 0) != _base) throw Failed("mmap");
        // MADV_DONTNEED does not zero a shared mapping: the runtime must write large zero fills.
        SetFromImage(_machine.Memory, true);
    }

    /// <summary>
    /// Copies [at, at + length) of a file to the guest's memory at <paramref name="offset"/>; false when it cannot
    /// (the caller then writes the memory). Written to the memfd, it takes no fault for each page, and half the time.
    /// </summary>
    public bool Load(int file, long at, ulong offset, ulong length)
    {
        long skip = at & 4095;
        nuint size = (nuint)length + (nuint)skip;
        byte* from = (byte*)mmap(null, size, PROT_READ, MAP_PRIVATE, file, (nint)(at - skip));
        if (from == (byte*)-1) return false;
        bool done = lseek(_ram, (nint)offset, 0) == (nint)offset;
        for (ulong n = 0; done && n < length;)
        {
            nint wrote = write(_ram, from + skip + n, (nuint)(length - n));
            if (wrote <= 0) done = false;
            else n += (ulong)wrote;
        }
        munmap(from, size);
        return done;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_FromImage")]
    private static extern void SetFromImage(LinearMemory memory, bool value);

    /// <summary>The guest's free pages [addr, addr + length) go back to the host: they read as zeros.</summary>
    public void Discarded(ulong addr, ulong length)
    {
        ulong start = (addr + 4095) & ~4095UL, end = Math.Min(addr + length, _size) & ~4095UL;
        // (As fallocate's FALLOC_FL_PUNCH_HOLE, which an engine's process may not call.)
        if (end > start) madvise(_base + start, (nuint)(end - start), 9 /* MADV_REMOVE */);
    }

    public void Free()
    {
        if (_freed) return;
        _freed = true;
        lock (s_cpusLock) s_cpus = [.. s_cpus.Where(c => c != this)];
        if (s_trace)
        {
            Console.Error.WriteLine($"direct: {(_smp ? $"cpu {_number} " : "")}runs {_runs} syscalls {_syscalls} faults {_faults} (guest's {_guestFaults}) fills {_fills} pages {_pages} prefills {_prefills} refaults {_refaults} kwemu-steps {_kwemuSteps} slices {_slices} kicks {_kicks} sleeps {_sleeps} crowded {_crowdedRuns} violations {_violations} spawns {_spawns} reuses {_reuses} switches {_switches} revalidations {_revalidations} resets {_resets} ops {_ops} batches {_batches} jit-runs {_jitRuns} {Stopwatch.GetElapsedTime(0, _jitTime).TotalSeconds:F2} s moved {_moved} refused {_refused} stale-looks {_staleLooks} back {_back} in guest {Stopwatch.GetElapsedTime(0, _inGuest).TotalSeconds:F2} s");
            Console.Error.WriteLine($"direct:   finding address spaces {Stopwatch.GetElapsedTime(0, _takeTime).TotalMilliseconds:F0} ms");
            for (int k = 0; k < 8; k++)
                if (_kindRuns[k] != 0) Console.Error.WriteLine($"direct:   {((k & 1) != 0 ? "asleep" : "awake"),-6} {((k & 2) != 0 ? "maps" : "no maps"),-7} to {((k & 4) != 0 ? "a fault" : "a call"),-7} {_kindRuns[k]} runs, {_kindOps[k]} ops, {Stopwatch.GetElapsedTime(0, _kindTime[k]).TotalMilliseconds:F0} ms, {Stopwatch.GetElapsedTime(0, _kindTime[k]).TotalMicroseconds / _kindRuns[k]:F1} us each");
            foreach (var (insn, n) in _steps.OrderByDescending(s => s.Value).Take(8)) Console.Error.WriteLine($"direct:   {n} steps of {insn:x8}");
        }
        foreach (var s in _spaces)
            if (s != null)
            {
                Signal(s.Process, SIGKILL);
                close(s.Process);
            }
        foreach (int process in _dying) if (process >= 0) close(process);
        _zygote.Kill();
        munmap(_mail, MailSize);
        munmap(_attest, AttestSize);
        close(_mailFd);
        close(_attestFd);
        if (_ownsRam) close(_ram);
        if (_ownsRam) _codePages?.Dispose();
    }

    // ---- the kernel's hooks ---------------------------------------------------------

    private static int RunEntry(object self, long cpu, long regs) => (int)Unsafe.As<DirectCpu>(self).Run((ulong)cpu, (ulong)regs);

    /// <summary>With <see cref="_codePages"/>: another CPU may look at this one's spaces while it does not run.</summary>
    private static int RunEntryShared(object self, long cpu, long regs)
    {
        var c = Unsafe.As<DirectCpu>(self);
        c.Enter();
        try
        {
            if (c._stale)
            {
                Volatile.Write(ref c._stale, false);
                c.DropStale();
            }
            return (int)c.Run((ulong)cpu, (ulong)regs);
        }
        finally { c.Leave(); }
    }

    private static void FlushAllEntry(object self)
    {
        var c = Unsafe.As<DirectCpu>(self);
        ((delegate*<object, void>)c._flushAll.Fn)(c._flushAll.Instance);
        c._seq++;
        c._lastFaultPc = ulong.MaxValue;
    }

    private static void SetPgdEntrySmp(object self, long cpu, long pgd)
    {
        var c = Unsafe.As<DirectCpu>(self);
        ((delegate*<object, long, long, void>)c._setPgd.Fn)(c._setPgd.Instance, cpu, pgd);
        // From here to its return, this CPU is not told of the other CPUs' flushes of the address space it leaves.
        if (c._cur is { } sp && sp.Pgd != (ulong)pgd) c._left = true;
    }

    private static void FlushAllEntrySmp(object self, long cpu)
    {
        var c = Unsafe.As<DirectCpu>(self);
        ((delegate*<object, long, void>)c._flushAll.Fn)(c._flushAll.Instance, cpu);
        c._seq++;
        c._lastFaultPc = ulong.MaxValue;
    }

    private static void FlushRangeEntry(object self, long cpu, long start, long end)
    {
        var c = Unsafe.As<DirectCpu>(self);
        ((delegate*<object, long, long, long, void>)c._flushRange.Fn)(c._flushRange.Instance, cpu, start, end);
        if (c._codePages == null) c.FlushRange((ulong)start, (ulong)end);
        else
        {
            c.Enter();
            try { c.FlushRange((ulong)start, (ulong)end); }
            finally { c.Leave(); }
        }
    }

    /// <summary>
    /// The last few instructions of a budget, on kwemu: false before an IC IVAU, which is to run in the
    /// process (kwemu's would not reach the host's instruction caches), and at an instruction kwemu does not have.
    /// </summary>
    private bool Exact(ulong cpu, ulong regs, ref ulong left, out uint ev)
    {
        FlushKwemu(cpu);
        for (; left > 0; left--)
        {
            ev = 0;
            if (Block.A64.IsIcIvau(Word(cpu, Le64(regs + RegsPc)))) return false;
            Put64(cpu + CpuBudget, 1);
            ev = (uint)((delegate*<object, long, long, int>)_run.Fn)(_run.Instance, (long)cpu, (long)regs);
            if (ev == EvUndefined)
            {
                // The processor may have what kwemu has not: it says what is undefined (OnJit).
                Put64(cpu + CpuBudget, left);
                return false;
            }
            if (ev != EvBudget)
            {
                Put64(cpu + CpuBudget, left - 1 + Le64(cpu + CpuBudget));
                return true;
            }
        }
        ev = Event(cpu, EvBudget, 0);
        return true;
    }

    private uint Kwemu(ulong cpu, ulong regs)
    {
        FlushKwemu(cpu);
        return (uint)((delegate*<object, long, long, int>)_run.Fn)(_run.Instance, (long)cpu, (long)regs);
    }

    private void FlushKwemu(ulong cpu)
    {
        // With several CPUs, code another CPU changed (its IC IVAU ran in the processor, which kwemu
        // does not see) may be in kwemu's decoded blocks: a flush has it check them before they run.
        if (_smp) ((delegate*<object, long, void>)_flushAll.Fn)(_flushAll.Instance, (long)cpu);
    }

    // ---- memory ------------------------------------------------------------------

    private ulong Le64(ulong a) => *(ulong*)(_base + a);
    private void Put64(ulong a, ulong v) => *(ulong*)(_base + a) = v;
    private void Put32(ulong a, uint v) => *(uint*)(_base + a) = v;

    // ---- new address spaces: the block JIT --------------------------------------------

    /// <summary>
    /// How long a new address space may run on the block JIT, in microseconds. A process costs its start
    /// and a hand-over for each page the program touches first; a small program is over by then.
    /// </summary>
    private const int JitUs = 2000;
    /// <summary>
    /// What a hand-over for a system call and for a fault costs a process, in nanoseconds: each such event
    /// on the JIT adds that much to the time the address space may stay, up to MostUs in all. One that
    /// mostly asks the kernel (a shell that starts programs) has nothing to gain from a process, and one
    /// long run (a pause of the host's) does not send it there. With no core to spare (Crowded) both sides of a
    /// hand-over sleep and are woken, which costs far more, whatever it is for.
    /// </summary>
    private const int SyscallNs = 4000, FaultNs = 40_000, CrowdedNs = 80_000, MostUs = 10_000;

    /// <summary>The block JIT's kw_run, or null: then all runs in processes.</summary>
    private FuncRef? _jit;
    private Block.BlockCpu? _blocks;
    /// <summary>With the JIT on several CPUs: what keeps its code apart from the pages the processes write.</summary>
    private CodePages? _codePages;
    /// <summary>All CPUs' (an address space is on the JIT or in processes on all of them).</summary>
    private JitTimes _jitTimes = new();
    private ulong _timePgd = ulong.MaxValue;
    private JitTime? _time;
    private readonly Func<bool> _ended;

    private JitTime TimeOf(ulong pgd)
    {
        if (_timePgd != pgd) (_timePgd, _time) = (pgd, _jitTimes.Of(pgd, JitUs * 1000));
        return _time!;
    }

    /// <summary>
    /// With no core to spare, a program in a process that makes a system call after <paramref name="ns"/>, the
    /// hand-over included: one that mostly asks the kernel goes back to the JIT once that would have
    /// saved it MostUs. Its balance counts down from 0 for that.
    /// </summary>
    private void TowardsJit(JitTime time, long ns)
    {
        long had = Volatile.Read(ref time.Left);
        if (had > 0 || had is JitTime.ForGood or JitTime.Undecided) return;
        long now = Math.Min(had - CrowdedNs + ns, 0);
        if (now > -MostUs * 1000) Interlocked.CompareExchange(ref time.Left, now, had);
        else if (time.ToJit(MostUs * 1000)) _back++;
    }

    // ---- pages that a process kept --------------------------------------------------

    // With CodePages: whoever looks at the spaces has it, most often this CPU (Run); another one only tries.
    private int _held;
    /// <summary>Another CPU found this one's spaces in use: they are to be looked at (<see cref="DropStale"/>).</summary>
    private bool _stale;

    private bool TryEnter() => Interlocked.CompareExchange(ref _held, 1, 0) == 0;

    private void Enter()
    {
        while (!TryEnter()) Thread.SpinWait(20);
    }

    private void Leave() => Volatile.Write(ref _held, 0);

    /// <summary>
    /// The JIT was refused a page that some process has for writing. Most often no program has it so any more: a
    /// process keeps what it had mapped until it runs again, also when its program is over and the page holds
    /// another one's code by now. So all CPUs' processes give up what the guest's tables no longer say.
    /// </summary>
    private void DropAllStale()
    {
        if (!_codePages!.StaleDue()) return;
        foreach (var c in _codePages.Cpus)
        {
            if (c == this) DropStale();
            else if (c.TryEnter())
            {
                try { c.DropStale(); }
                finally { c.Leave(); }
            }
            else Volatile.Write(ref c._stale, true);
        }
    }

    private void DropStale()
    {
        _staleLooks++;
        foreach (var sp in _spaces)
            if (sp != null) Revalidate(sp, dropOnly: true);
    }

    /// <summary>A process ran last, not the JIT (one CPU).</summary>
    private bool _inProcess;
    private long _jitRuns, _jitTime, _moved, _refused, _staleLooks, _back, _undefined;

    /// <summary>For tests: runs on the JIT, and address spaces that went on in a process.</summary>
    internal (long Runs, long Moved) JitUse => (_jitRuns, _moved);

    /// <summary>Runs the guest's code on the JIT if its address space is new; false if it is to run in a process.</summary>
    private bool OnJit(ulong cpu, ulong regs, out uint ev)
    {
        ev = 0;
        var time = TimeOf(Le64(cpu + CpuPgd));
        if (!time.EnterJit())
        {
            _inProcess = true;
            return false;
        }
        try { return OnJit(time, cpu, regs, out ev); }
        finally { time.LeaveJit(); }
    }

    private bool OnJit(JitTime time, ulong cpu, ulong regs, out uint ev)
    {
        long had = Volatile.Read(ref time.Left);
        // The JIT did not see what code the guest changed in a process: after a flush it compares before it runs any.
        // (Several CPUs: CodePages.)
        if (_inProcess && _codePages == null) ((delegate*<object, void>)_flushAll.Fn)(_flushAll.Instance);
        _inProcess = false;
        _pendingVa = ulong.MaxValue;
        _jitRuns++;
        long start = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastRun, start);
        ev = (uint)((delegate*<object, long, long, int>)_jit!.Fn)(_jit.Instance, (long)cpu, (long)regs);
        long end = Stopwatch.GetTimestamp(), took = end - start;
        _jitTime += took;
        bool crowded = Crowded(end);
        bool refused = _blocks!.Refused;
        _blocks.Refused = false;
        // An instruction the emulators do not have may be one the processor has (they tell the guest of
        // fewer features than most hosts have): the processor says what is undefined, here as in a
        // process, or a program that had found such an instruction to work in a process would lose it
        // on the JIT. The address space stays in processes, where kwemu raises what the processor refuses.
        bool undefined = ev == EvUndefined;
        if (undefined)
        {
            _undefined++;
            if (Le64(cpu + CpuBudget) == 0) ev = Event(cpu, EvBudget, 0);
        }
        // Before an IC IVAU, and at such an instruction, it goes on in a process at once.
        bool goOn = (refused && ev == EvBudget || undefined) && Le64(cpu + CpuBudget) != 0;
        if (refused || undefined)
        {
            Volatile.Write(ref time.Left, JitTime.ForGood);
            if (refused && !goOn && _codePages != null)
            {
                _refused++;
                DropAllStale();
            }
        }
        else if (had <= 0) { } // Another CPU moved it just now.
        else if (ev == EvSyscall && Exits(regs)) Interlocked.CompareExchange(ref time.Left, JitUs * 1000, had);
        else
        {
            long events = crowded ? CrowdedNs : ev == EvFault ? FaultNs : SyscallNs;
            // (Unless another CPU changed it meanwhile, most of all to 0.)
            Interlocked.CompareExchange(ref time.Left, Math.Clamp(had + events - (long)(took * (1_000_000_000.0 / Stopwatch.Frequency)), 0, MostUs * 1000), had);
        }
        if (Volatile.Read(ref time.Left) <= 0)
        {
            // Code it wrote here may be made known by an IC IVAU in a process, which the JITs do not see.
            _moved++;
            _codePages?.Recheck();
        }
        return !goOn;
    }

    /// <summary>
    /// The system call is exit_group: the page table's address is another program's before long, which
    /// starts on the JIT again. (One that a signal ends leaves its time to the next: that only costs speed.)
    /// </summary>
    private bool Exits(ulong regs) => Le64(regs + 8 * 8) == 94;

    // ---- the run loop --------------------------------------------------------------

    /// <summary>kw_run(cpu, regs): runs guest code from regs until an event, and returns its kind.</summary>
    private uint Run(ulong cpu, ulong regs)
    {
        if (cpu > _size - 64 || regs > _size - (RegsV + 512) || (regs & 15) != 0)
            throw new InvalidOperationException($"direct: struct kw_cpu at {cpu:x} or kw_regs at {regs:x} is outside the memory");
        _physBase = Le64(cpu + CpuPhysBase);
        ulong left = Le64(cpu + CpuBudget);
        if (left == 0) return Event(cpu, EvBudget, 0);
        ulong irqAt = Le64(cpu + CpuIrq);
        int zero = 0;
        int* irq = irqAt == 0 || irqAt > _size - 4 || (irqAt & 3) != 0 ? &zero : (int*)(_base + irqAt);
        if (Volatile.Read(ref *irq) != 0) return Event(cpu, EvInterrupt, left);
        if (_jit == null) return RunInProcess(cpu, regs, irq, left);
        while (true)
        {
            if (OnJit(cpu, regs, out uint ev)) return ev;
            var time = TimeOf(Le64(cpu + CpuPgd));
            if (time.EnterProcess(_ended))
            {
                try { return RunInProcess(cpu, regs, irq, Le64(cpu + CpuBudget)); }
                finally { time.LeaveProcess(); }
            }
            if (_machine.Exited) throw StackDropped.Instance;
        }
    }

    /// <summary>The processor time (ns) of the processes of this CPU since the last call, for a limit of it.</summary>
    public long TakeProcessorTime()
    {
        CountTime();
        long t = _used;
        _used = 0;
        return t;
    }

    private long _used;

    /// <summary>With a limit of the processor time: before another process than _cur's runs.</summary>
    private void CountTime()
    {
        if (_machine.CpuLimit == null || _cur is not { } sp) return;
        long now = ThreadTime.OfProcess(sp.Pid);
        if (now <= sp.Charged) return;
        _used += now - sp.Charged;
        sp.Charged = now;
    }

    private uint RunInProcess(ulong cpu, ulong regs, int* irq, ulong left)
    {
        uint ev;
        if (left < ExactBudget && Exact(cpu, regs, ref left, out ev)) return ev;
        _runs++;
        long taking = s_trace ? Stopwatch.GetTimestamp() : 0;
        var sp = TakeSpace(cpu);
        if (s_trace) _takeTime += Stopwatch.GetTimestamp() - taking;
        if (_pendingVa != ulong.MaxValue)
        {
            // The page the kernel mapped for the last fault it was given is mapped now, instead of after another fault.
            ulong va = _pendingVa;
            _pendingVa = ulong.MaxValue;
            if (_pendingPgd == sp.Pgd && Walk(cpu, va, out ulong table, out ulong pte) && Allows(pte, _pendingAccess))
            {
                _prefills++;
                Fill(cpu, sp, va, table, pte);
            }
        }
        byte* g = _base + regs;
        PutRegs(sp, g);
        while (true)
        {
            if (_machine.Exited) throw StackDropped.Instance;
            ulong slice = Math.Min(Math.Max(left, MinSlice), MaxSlice);
            int kind = (Volatile.Read(ref *(int*)(sp.Mail + MailStubWaits)) != 0 ? 1 : 0) | (sp.Ops.Count != 0 ? 2 : 0), listed = sp.Ops.Count;
            long t0 = Stopwatch.GetTimestamp();
            // The process reads this when it stops next.
            bool crowded = Crowded(t0);
            if (crowded) _crowdedRuns++;
            *(int*)(sp.Mail + ListSpin) = crowded ? 0 : StubSpin;
            bool sane = Go(sp, irq, slice);
            Volatile.Write(ref _lastRun, Stopwatch.GetTimestamp());
            long took = Stopwatch.GetTimestamp() - t0;
            _inGuest += took;
            int sig = *(int*)(sp.Mail + MailSig);
            if (sig == SIGSEGV) kind |= 4;
            _kindRuns[kind]++;
            _kindTime[kind] += took;
            _kindOps[kind] += listed;
            byte* uc = Frame(sp);
            sane = sane && uc != null && Record(uc, FpsimdMagic) != null;
            ulong pc = sane ? *(ulong*)(uc + UcPc) : StubBase;
            // At least one instruction is left for the one that stopped it (see HvCpu).
            ulong ns = (ulong)(took * (1_000_000_000.0 / Stopwatch.Frequency));
            ulong ran = sig == SIGURG && slice >= left ? left : Math.Min(Math.Max(ns, 1), sig == SIGURG ? left : left - 1);
            left -= ran;
            Put64(cpu + CpuICount, Le64(cpu + CpuICount) + ran);
            if (pc - StubBase < StubEnd - StubBase)
            {
                // The guest's code went into the stub, or broke it. What it did there may not be
                // undone: the process goes, and the guest gets the fault of a jump to an address
                // it has nothing at.
                _violations++;
                if (sane) TakeRegs(sp, g);
                Kill(sp);
                return FaultEvent(cpu, AccExec, pc, left);
            }
            if (sig == SIGURG)
            {
                _slices++;
                _lastFaultPc = ulong.MaxValue;
                bool raised = Volatile.Read(ref *irq) != 0;
                if (!raised && left != 0) continue;
                TakeRegs(sp, g);
                return raised && left != 0 ? Event(cpu, EvInterrupt, left) : Event(cpu, EvBudget, 0);
            }
            if (sig == SIGSYS)
            {
                // pc is past the SVC, as kwemu leaves it.
                _syscalls++;
                _lastFaultPc = ulong.MaxValue;
                TakeRegs(sp, g);
                if (_jit != null)
                {
                    if (Exits(regs)) TimeOf(sp.Pgd).ToJit(JitUs * 1000);
                    else if (crowded) TowardsJit(TimeOf(sp.Pgd), (long)ns);
                }
                return Event(cpu, EvSyscall, left);
            }
            ulong esr = 0, far = Block.A64.Untag(*(ulong*)(uc + UcFault));
            uint ec = 0;
            if (sig == SIGSEGV && Record(uc, EsrMagic) is var e && e != null)
            {
                esr = *(ulong*)(e + 8);
                ec = (uint)(esr >> 26) & 63;
            }
            // A counter read the host refuses (PR_SET_TSC) is SIGSEGV too, with the last fault's record.
            if (ec == 0x20 || ec == 0x24 && (Word(cpu, pc) & 0xffffff00) != 0xd53be000)
            {
                int access = ec == 0x20 ? AccExec : (esr & 1 << 6) != 0 && (esr & 1 << 8) == 0 ? AccWrite : AccRead;
                if (Fault(cpu, sp, pc, far, access))
                {
                    if (Volatile.Read(ref *irq) == 0) continue;
                    TakeRegs(sp, g);
                    return Event(cpu, EvInterrupt, left);
                }
                if (_guestFault)
                {
                    _guestFaults++;
                    _lastFaultPc = ulong.MaxValue;
                    TakeRegs(sp, g);
                    return FaultEvent(cpu, access, far, left);
                }
            }
            // Everything else is kwemu's, one instruction: it gives the kernel the event.
            TakeRegs(sp, g);
            if (left == 0) return Event(cpu, EvBudget, 0);
            _kwemuSteps++;
            if (s_trace && Word(cpu, pc) is var insn) _steps[insn] = _steps.GetValueOrDefault(insn) + 1;
            ulong steps = Math.Min((ulong)ExclusiveSteps(cpu, regs), left);
            Put64(cpu + CpuBudget, steps);
            ev = Kwemu(cpu, regs);
            ulong retired = steps - Le64(cpu + CpuBudget);
            left -= Math.Min(retired, left);
            if (ev != EvBudget || retired != steps)
            {
                Put64(cpu + CpuBudget, left);
                return ev;
            }
            if (Volatile.Read(ref *irq) != 0) return Event(cpu, EvInterrupt, left);
            if (left == 0) return Event(cpu, EvBudget, 0);
            PutRegs(sp, g);
        }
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

    private uint FaultEvent(ulong cpu, int access, ulong va, ulong left)
    {
        (_pendingVa, _pendingAccess, _pendingPgd) = (va, access, Le64(cpu + CpuPgd));
        Put64(cpu + CpuBudget, left);
        Put32(cpu + CpuEvKind, EvFault);
        Put32(cpu + CpuEvAccess, (uint)access);
        Put64(cpu + CpuEvAddr, va);
        Put64(cpu + CpuEvInsn, 0);
        return EvFault;
    }

    // ---- the stub's signal frame ------------------------------------------------------

    /// <summary>The frame's ucontext in the mailbox, or null: the guest can write its own mailbox, so the address is checked.</summary>
    private static byte* Frame(Space sp)
    {
        ulong off = *(ulong*)(sp.Mail + MailFrame) - StubMail;
        if (off < AltStackOff || off > SlotSize - UcEnd || (off & 15) != 0) return null;
        return sp.Mail + off;
    }

    /// <summary>The record of the frame with this magic number, or null.</summary>
    private static byte* Record(byte* uc, uint magic)
    {
        byte* end = uc + UcEnd;
        for (byte* p = uc + UcRecords; p <= end - 16;)
        {
            uint m = *(uint*)p, size = *(uint*)(p + 4);
            if (m == 0 || size < 16 || (size & 15) != 0 || size > end - p) return null;
            if (m == magic) return magic == FpsimdMagic && size < 528 ? null : p;
            p += size;
        }
        return null;
    }

    /// <summary>The guest's registers, struct kw_regs to the frame.</summary>
    private static void PutRegs(Space sp, byte* g)
    {
        byte* uc = Frame(sp), fp = uc != null ? Record(uc, FpsimdMagic) : null;
        if (fp == null) return; // the guest's code wrote over it: the next stop finds that (Run)
        Unsafe.CopyBlockUnaligned(uc + UcX, g, 32 * 8 + 8); // x0-x30, sp, pc
        *(ulong*)(uc + UcPstate) = *(uint*)(g + RegsNzcv) & 0xf000_0000;
        *(uint*)(fp + 8) = *(uint*)(g + RegsFpsr);
        *(uint*)(fp + 12) = *(uint*)(g + RegsFpcr);
        Unsafe.CopyBlockUnaligned(fp + 16, g + RegsV, 512);
        *(ulong*)(sp.Mail + MailTpidr) = *(ulong*)(g + RegsTpidr);
    }

    private static void TakeRegs(Space sp, byte* g)
    {
        byte* uc = Frame(sp), fp = uc != null ? Record(uc, FpsimdMagic) : null;
        if (fp == null) return; // the guest's code wrote over it: the next stop finds that (Run)
        Unsafe.CopyBlockUnaligned(g, uc + UcX, 32 * 8 + 8);
        *(uint*)(g + RegsNzcv) = (uint)*(ulong*)(uc + UcPstate) & 0xf000_0000;
        *(uint*)(g + RegsFpsr) = *(uint*)(fp + 8);
        *(uint*)(g + RegsFpcr) = *(uint*)(fp + 12);
        Unsafe.CopyBlockUnaligned(g + RegsV, fp + 16, 512);
        *(ulong*)(g + RegsTpidr) = *(ulong*)(sp.Mail + MailTpidr);
    }

    // ---- turns ------------------------------------------------------------------------

    /// <summary>
    /// Makes sp's mappings and lets it run until it stops: by itself, for an interrupt, or at the
    /// slice's end. False when the process is gone or its answer makes no sense: the guest's code did that to it.
    /// </summary>
    private bool Go(Space sp, int* irq, ulong slice)
    {
        byte* m = sp.Mail;
        while (true)
        {
            var ops = CollectionsMarshal.AsSpan(sp.Ops);
            _ops += ops.Length;
            int done = 0;
            bool failed = false;
            do
            {
                int n = Math.Min(ops.Length - done, MaxOps);
                ops.Slice(done, n).CopyTo(new Span<MapOp>(m + OpsOff, MaxOps));
                bool last = done == ops.Length;
                done += n;
                // The guest's code can have the last list's mappings made again (stub.c): after a list
                // that also takes one back, an empty one comes last.
                bool more = done < ops.Length || sp.Mixed && !last;
                *(ulong*)(m + ListCount) = (ulong)n;
                *(int*)(m + ListAgain) = more ? 1 : 0;
                if (more) _batches++;
                Resume(sp);
                if (!Wait(sp, irq, more ? MoreSlice : slice)) return false;
                failed = *(int*)(m + MailFailed) != 0;
                if (!more) break;
            } while (!failed);
            sp.Ops.Clear();
            sp.Mixed = sp.HasMap = false;
            if (!failed) return true;
            int error = *(int*)(m + MailFailed);
            if (error != 12 /* ENOMEM: too many mappings */) return false;
            Reset(sp);
        }
    }

    /// <summary>The time a new process has to start: it is killed by a signal sent before it handles them.</summary>
    private const ulong StartSlice = ulong.MaxValue;

    /// <summary>The time for a list that another follows: it only makes and drops mappings.</summary>
    private const ulong MoreSlice = 1_000_000_000;

    /// <summary>Ends the stop of sp, with the list's next number: its process does what the list says and the guest goes on.</summary>
    private static void Resume(Space sp)
    {
        byte* m = sp.Mail;
        Volatile.Write(ref *(int*)(m + ListNumber), ++sp.Number);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref *(int*)(m + MailStubWaits)) != 0) syscall(NR_futex, (nint)(m + ListNumber), FUTEX_WAKE, 1, 0, 0, 0);
    }

    /// <summary>
    /// Waits for sp's process to stop: its attest word gets the list's number. False when it is gone,
    /// or does not stop when it is told to.
    /// </summary>
    private bool Wait(Space sp, int* irq, ulong slice)
    {
        byte* m = sp.Mail;
        ref int attest = ref *(int*)sp.Attest;
        long start = Stopwatch.GetTimestamp(), spin = _crowded ? start : start + SpinUs * Stopwatch.Frequency / 1_000_000;
        for (int i = 1; ; i++)
        {
            if (Volatile.Read(ref attest) == sp.Number) return true;
            if (Volatile.Read(ref *irq) != 0) break;
            Thread.SpinWait(1);
            if ((i & 15) == 0 && Stopwatch.GetTimestamp() >= spin) break;
        }
        _sleeps++;
        // 50 us at a time, to see an interrupt and the slice's end.
        var ts = new Timespec { Nsec = 50_000 };
        bool dead = false;
        long kicked = 0;
        if (Volatile.Read(ref *irq) != 0)
        {
            _kicks++;
            kicked = Stopwatch.GetTimestamp();
            dead = !Signal(sp.Process, SIGURG);
        }
        while (true)
        {
            Volatile.Write(ref *(int*)(m + ListHostWaits), 1);
            Interlocked.MemoryBarrier();
            int seen = Volatile.Read(ref attest);
            if (seen != sp.Number) syscall(NR_futex, (nint)sp.Attest, FUTEX_WAIT, seen, (nint)(&ts), 0, 0);
            if (Volatile.Read(ref attest) == sp.Number) break;
            if (dead) return false;
            long now = Stopwatch.GetTimestamp();
            if (Volatile.Read(ref *irq) != 0 || (ulong)Stopwatch.GetElapsedTime(start, now).Ticks * 100 >= slice)
            {
                _kicks++;
                if (kicked == 0) kicked = now;
                dead = !Signal(sp.Process, SIGURG) || now - kicked > 5 * Stopwatch.Frequency;
            }
            else if (slice == StartSlice) dead = !Signal(sp.Process, 0);
        }
        *(int*)(m + ListHostWaits) = 0;
        return true;
    }

    /// <summary>Waits for a mailbox's turn without a slice (the zygote's, a new stub's); false after 5 s.</summary>
    private static bool WaitTurn(byte* m)
    {
        long end = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
        while (Volatile.Read(ref *(int*)(m + MailTurn)) == 0)
        {
            if (Stopwatch.GetTimestamp() > end) return false;
            Thread.Sleep(0);
        }
        return true;
    }

    // ---- address spaces ------------------------------------------------------------------

    /// <summary>The address space of cpu's page table, with a process that has nothing the guest's tables no longer say.</summary>
    private Space TakeSpace(ulong cpu)
    {
        ulong pgd = Le64(cpu + CpuPgd);
        var c = _cur;
        if (c == null || c.Pgd != pgd || _left)
        {
            _left = false;
            _switches++;
            _lastFaultPc = ulong.MaxValue;
            c = null;
            int oldest = 0;
            for (int i = 1; i < Slots; i++)
            {
                if (_spaces[i] is not { } s) continue;
                if (s.Pgd == pgd) c = s;
                if (oldest == 0 || s.LastUse < _spaces[oldest]!.LastUse) oldest = i;
            }
            if (_smp && c != null)
            {
                // Another CPU flushes only the CPUs that run the address space: what this one kept of it may be
                // older. The kernel has this CPU among them by now, so what changes after this look is flushed here.
                Interlocked.MemoryBarrier();
                Revalidate(c);
            }
            c ??= Spawn(pgd);
            if (c == null)
            {
                if (oldest == 0) throw new InvalidOperationException("direct: the guest's processes do not end");
                _reuses++;
                c = _spaces[oldest]!;
                Reset(c);
                c.Pgd = pgd;
                c.Seq = _seq;
            }
            c.LastUse = ++_useClock;
            CountTime();
            _cur = c;
        }
        if (c.Seq != _seq) Revalidate(c);
        return c;
    }

    /// <summary>A process with nothing of the guest's mapped, for pgd's address space; null when no slot is free.</summary>
    private Space? Spawn(ulong pgd)
    {
        int slot = FreeSlot();
        if (slot == 0) return null;
        _spawns++;
        byte* m = _mail + slot * (long)SlotSize;
        new Span<byte>(m, OpsOff).Clear();
        // Never a number the slot's last process may have attested.
        *(int*)(m + ListNumber) = ++_numbers[slot];
        *(int*)(m + ListAttest) = slot * AttestStride;
        *(int*)(m + ListSpin) = StubSpin;
        *(int*)(_mail + MailSig) = slot;
        Volatile.Write(ref *(int*)(_mail + MailTurn), 0);
        syscall(NR_futex, (nint)(_mail + MailTurn), FUTEX_WAKE, 1, 0, 0, 0);
        if (!WaitTurn(_mail)) throw new InvalidOperationException("direct: the stub does not answer");
        int pid = *(int*)(_mail + MailPid);
        if (pid == 0) throw new InvalidOperationException($"direct: cannot start a process for the guest: {Marshal.GetPInvokeErrorMessage(*(int*)(_mail + MailError))}");
        // By a file, not by its number, which another process of the host's may have once this one is gone.
        // It is the right process: it answers below, after this.
        int process = (int)syscall(NR_pidfd_open, pid, 0, 0, 0, 0, 0);
        if (process < 0) throw new InvalidOperationException("direct: a process for the guest did not start (or the host refuses pidfd_open)");
        var sp = new Space { Pgd = pgd, Slot = slot, Pid = pid, Process = process, Mail = m, Attest = _attest + slot * AttestStride, Number = _numbers[slot], Seq = _seq };
        _spaces[slot] = sp;
        int none = 0;
        if (!Wait(sp, &none, StartSlice) || *(int*)(m + MailSig) != SIGILL)
            throw new InvalidOperationException("direct: a process for the guest did not start (Linux 6.12 or later and seccomp are needed)");
        return sp;
    }

    /// <summary>A slot with no process, or 0.</summary>
    private int FreeSlot()
    {
        for (int i = 1; i < Slots; i++)
        {
            if (_spaces[i] != null) continue;
            if (_dying[i] >= 0)
            {
                if (Signal(_dying[i], 0)) continue;
                close(_dying[i]);
                _dying[i] = -1;
            }
            return i;
        }
        return 0;
    }

    /// <summary>The processes that run the guest's code now, for a test.</summary>
    internal int[] Processes => [.. _spaces.Where(s => s != null).Select(s => s!.Pid)];

    /// <summary>Sends sig (0: none) to a process; false when it is gone.</summary>
    private static bool Signal(int process, int sig) => syscall(NR_pidfd_send_signal, process, sig, 0, 0, 0, 0) == 0;

    /// <summary>Ends sp's process: the address space gets a new one when it runs again.</summary>
    private void Kill(Space sp)
    {
        if (_cur == sp) CountTime();
        Signal(sp.Process, SIGKILL);
        // The slot is free once the process is gone: until then it may write its mailbox (and the pages it
        // had for writing, which stay counted as such: CodePages).
        _spaces[sp.Slot] = null;
        _numbers[sp.Slot] = sp.Number;
        _dying[sp.Slot] = sp.Process;
        if (_cur == sp) _cur = null;
        _pendingVa = ulong.MaxValue;
        _lastFaultPc = ulong.MaxValue;
    }

    /// <summary>Everything sp has mapped goes.</summary>
    private void Reset(Space sp)
    {
        _resets++;
        if (_codePages != null)
            foreach (var entries in sp.Regions.Values)
                foreach (ulong e in entries)
                    if ((e & PROT_WRITE) != 0) _codePages.NotWritable(e >> 12);
        sp.Regions.Clear();
        sp.Ops.Clear();
        sp.Mixed = sp.HasMap = false;
        sp.Ops.Add(default); // a length of 0
        sp.Maps = 0;
        _lastFaultPc = ulong.MaxValue;
    }

    /// <summary>
    /// Looks up again what sp has mapped. With <paramref name="dropOnly"/> the program may be over and its page
    /// table be anything by now: what does not agree with it goes, and nothing is mapped from it.
    /// </summary>
    private void Revalidate(Space sp, bool dropOnly = false)
    {
        _revalidations++;
        ulong physBase = _physBase;
        foreach (var (region, entries) in sp.Regions)
        {
            ulong t = GuestLeafTable(physBase, sp.Pgd, region);
            ulong* pte = t != ulong.MaxValue && physBase + t <= _size - 4096 ? (ulong*)(_base + physBase + t) : null;
            int kept = 0;
            for (int k = 0; k < 512; k++)
            {
                ulong e = entries[k];
                if (e == 0) continue;
                ulong d = pte != null ? Leaf(physBase, pte[k]) : 0;
                if (d == 0 || dropOnly && d != e)
                {
                    Drop(sp, entries, region, k);
                    continue;
                }
                kept++;
                if (d == e) continue;
                // Another page or permission (fork's write protection, a copy): mapped so at once, without a fault.
                sp.Mixed |= sp.HasMap;
                Map(ref entries[k], d);
                Add(sp, new MapOp { Va = region + (ulong)k * 4096, Off = d & ~0xfffUL, Len = 4096, Prot = d & 7 });
            }
            if (kept == 0) sp.Regions.Remove(region);
        }
        if (!dropOnly) sp.Seq = _seq;
    }

    /// <summary>A stopped process is to have d (<see cref="Leaf"/>; 0: nothing) where it had entry.</summary>
    private void Map(ref ulong entry, ulong d)
    {
        ulong old = entry;
        entry = d;
        if (_codePages == null) return;
        if ((d & PROT_WRITE) != 0) _codePages.Writable(d >> 12);
        if ((old & PROT_WRITE) != 0) _codePages.NotWritable(old >> 12);
    }

    private void Drop(Space sp, ulong[] entries, ulong region, int k)
    {
        Map(ref entries[k], 0);
        sp.Mixed |= sp.HasMap;
        Add(sp, new MapOp { Va = region + (ulong)k * 4096, Len = 4096 });
    }

    /// <summary>Lists op for sp, as part of the last one where it goes on from it.</summary>
    private static void Add(Space sp, MapOp op)
    {
        sp.HasMap |= op.Prot != 0;
        var ops = CollectionsMarshal.AsSpan(sp.Ops);
        if (ops.Length != 0)
        {
            ref var last = ref ops[^1];
            if (last.Len != 0 && last.Va + last.Len == op.Va && last.Prot == op.Prot && (op.Prot == 0 || last.Off + last.Len == op.Off))
            {
                last.Len += op.Len;
                return;
            }
        }
        sp.Ops.Add(op);
        sp.Maps += op.Prot == 0 ? 1 : 2; // at most: it may split a mapping
    }

    private void FlushRange(ulong start, ulong end)
    {
        start &= ~0xfffUL;
        if (end <= start) return;
        long before = _seq++;
        _lastFaultPc = ulong.MaxValue;
        if (_cur is not { } sp) return;
        if (sp.Seq == before) sp.Seq = _seq;
        void Region(ulong region, ulong[] entries)
        {
            ulong lo = Math.Max(region, start), hi = Math.Min(region + (1UL << 21), end);
            for (ulong va = lo; va < hi; va += 4096)
                if (entries[va >> 12 & 511] != 0) Drop(sp, entries, region, (int)(va >> 12 & 511));
        }
        if ((end - start) >> 21 < (ulong)sp.Regions.Count)
        {
            for (ulong r = start & ~((1UL << 21) - 1); r < end; r += 1UL << 21)
                if (sp.Regions.TryGetValue(r, out var entries)) Region(r, entries);
        }
        else foreach (var (r, entries) in sp.Regions) Region(r, entries);
    }

    // ---- faults ---------------------------------------------------------------------

    /// <summary>
    /// An access of the guest's its process has no mapping for: mapped if the guest's tables allow it, and
    /// true returned to run it again; false with _guestFault when it is the guest kernel's, and
    /// without when it is kwemu's.
    /// </summary>
    private bool Fault(ulong cpu, Space sp, ulong pc, ulong va, int access)
    {
        _faults++;
        _guestFault = false;
        if (pc == _lastFaultPc && va >> 12 == _lastFaultPage)
        {
            _refaults++;
            return false;
        }
        if (va - KeepBase < KeepSize) return false; // the guest's page there cannot be mapped
        if (!Walk(cpu, va, out ulong table, out ulong pte))
        {
            _guestFault = true;
            return false;
        }
        if (!Allows(pte, access))
        {
            // The A and D bits are set, as a processor that manages them does (see HvCpu).
            ulong ad = PteA | (access == AccWrite ? PteD : 0);
            if ((pte & ad) == ad || !Allows(pte | ad, access))
            {
                _guestFault = true;
                return false;
            }
            ulong* entry = (ulong*)(_base + Le64(cpu + CpuPhysBase) + table + (va >> 12 & 511) * 8);
            if (Interlocked.CompareExchange(ref *entry, pte | ad, pte) != pte) return false;
            pte |= ad;
        }
        _lastFaultPc = pc;
        _lastFaultPage = va >> 12;
        Fill(cpu, sp, va, table, pte);
        return true;
    }

    /// <summary>Maps va's page (whose entry is pte) and those around it that the guest maps.</summary>
    private void Fill(ulong cpu, Space sp, ulong va, ulong table, ulong pte)
    {
        _fills++;
        if (sp.Maps > MaxMaps) Reset(sp);
        ulong physBase = Le64(cpu + CpuPhysBase), region = va & ~((1UL << 21) - 1);
        if (physBase + table > _size - 4096) return;
        ref ulong[]? entries = ref CollectionsMarshal.GetValueRefOrAddDefault(sp.Regions, region, out _);
        entries ??= new ulong[512];
        ulong* ptes = (ulong*)(_base + physBase + table);
        int at = (int)(va >> 12 & 511), first = at / Around * Around;
        for (int k = first; k < Math.Min(first + Around, 512); k++)
        {
            if (k != at && entries[k] != 0) continue;
            ulong page = region + (ulong)k * 4096, d = Leaf(physBase, k == at ? pte : ptes[k]);
            if (d == 0 || page - KeepBase < KeepSize) continue;
            sp.Mixed |= entries[k] != 0 && sp.HasMap;
            Map(ref entries[k], d);
            _pages++;
            Add(sp, new MapOp { Va = page, Off = d & ~0xfffUL, Len = 4096, Prot = d & 7 });
        }
    }

    /// <summary>A page whose guest entry is pte as its process maps it (offset | PROT_*), or 0 when the guest does not map it for EL0.</summary>
    private ulong Leaf(ulong physBase, ulong pte)
    {
        if ((pte & (PteV | PteU | PteA)) != (PteV | PteU | PteA)) return 0;
        if ((pte & (PteR | PteW | PteX)) == 0 || (pte & (PteW | PteR)) == PteW) return 0;
        ulong lin = physBase + ((pte >> 10 & ((1UL << 44) - 1)) << 12);
        if (lin < physBase || lin > _size - 4096 || (lin & 0xfff) != 0) return 0;
        return lin | PROT_READ | ((pte & (PteW | PteD)) == (PteW | PteD) ? PROT_WRITE : 0u) | ((pte & PteX) != 0 ? 4u : 0u);
    }

    private static bool Allows(ulong pte, int access)
    {
        ulong need = access switch
        {
            AccRead => PteR | PteU | PteA,
            AccWrite => PteW | PteU | PteA | PteD,
            _ => PteX | PteU | PteA,
        };
        return (pte & need) == need && (pte & (PteW | PteR)) != PteW;
    }

    /// <summary>kwemu's page walk to va's last-level entry: its table (a guest physical address) and the entry.</summary>
    private bool Walk(ulong cpu, ulong va, out ulong table, out ulong pte)
    {
        pte = table = 0;
        if (va >> 48 != 0) return false;
        ulong physBase = Le64(cpu + CpuPhysBase), t = GuestLeafTable(physBase, Le64(cpu + CpuPgd), va);
        if (t == ulong.MaxValue) return false;
        ulong a = physBase + t + (va >> 12 & 511) * 8;
        if (a < physBase || a > _size - 8) return false;
        pte = Le64(a);
        table = t;
        return (pte & PteV) != 0 && (pte & (PteR | PteW | PteX)) != 0;
    }

    /// <summary>The guest's last-level table (a guest physical address) for the 2 MiB region of va, or ulong.MaxValue.</summary>
    private ulong GuestLeafTable(ulong physBase, ulong t, ulong va)
    {
        for (int level = 3; level > 0; level--)
        {
            ulong a = physBase + t + (va >> (12 + 9 * level) & 511) * 8;
            if (a < physBase || a > _size - 8) return ulong.MaxValue;
            ulong e = Le64(a);
            if ((e & PteV) == 0 || (e & (PteR | PteW | PteX)) != 0) return ulong.MaxValue;
            t = (e >> 10 & ((1UL << 44) - 1)) << 12;
        }
        return t;
    }

    /// <summary>The instruction at pc, or 0.</summary>
    private uint Word(ulong cpu, ulong pc)
    {
        if ((pc & 3) != 0 || !Walk(cpu, pc, out _, out ulong pte)) return 0;
        ulong lin = Le64(cpu + CpuPhysBase) + ((pte >> 10 & ((1UL << 44) - 1)) << 12);
        return lin > _size - 4096 ? 0 : *(uint*)(_base + lin + (pc & 0xfff));
    }

    /// <summary>
    /// The instructions kwemu runs at pc: 1, or, at an exclusive store, the sequence from its
    /// exclusive load, with pc moved back to it (see HvCpu).
    /// </summary>
    private int ExclusiveSteps(ulong cpu, ulong regs)
    {
        ulong pc = Le64(regs + RegsPc);
        if ((pc & 3) != 0 || !Walk(cpu, pc, out _, out ulong pte) || !Allows(pte, AccExec)) return 1;
        ulong lin = Le64(cpu + CpuPhysBase) + ((pte >> 10 & ((1UL << 44) - 1)) << 12);
        if (lin > _size - 4096) return 1;
        uint* page = (uint*)(_base + lin);
        int at = (int)((pc & 0xfff) / 4);
        if (Block.A64.Decode(page[at]) is not { Op: Block.Op.LoadStore, Excl: 1, Load: false }) return 1;
        for (int j = at - 1; j >= Math.Max(0, at - 32); j--)
        {
            var d = Block.A64.Decode(page[j]);
            if (d is not { Op: Block.Op.LoadStore, Excl: 1 }) continue;
            if (!d.Load || !Block.BlockCpu.Rerunnable(page + j, at - j + 1)) return 1;
            Put64(regs + RegsPc, pc - 4 * (ulong)(at - j));
            return at - j + 1;
        }
        return 1;
    }

    // ---- libc ----------------------------------------------------------------------

    private const int PROT_READ = 1, PROT_WRITE = 2, MAP_SHARED = 1, MAP_PRIVATE = 2, MAP_FIXED = 0x10, FUTEX_WAIT = 0, FUTEX_WAKE = 1;
    private const nint NR_futex = 98, NR_pidfd_send_signal = 424, NR_pidfd_open = 434;

    private struct Timespec
    {
        public long Sec, Nsec;
    }

    [DllImport("libc")] private static extern int prctl(int option, void* a, nuint b, nuint c, nuint d);
    [DllImport("libc", SetLastError = true)] private static extern int ftruncate(int fd, nint length);
    [DllImport("libc", SetLastError = true)] private static extern int madvise(void* addr, nuint length, int advice);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern nint lseek(int fd, nint offset, int from);
    [DllImport("libc")] private static extern nint write(int fd, byte* from, nuint length);
    [DllImport("libc", SetLastError = true)] private static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    [DllImport("libc")] private static extern int munmap(void* addr, nuint length);
    [DllImport("libc")] private static extern nint syscall(nint n, nint a, nint b, nint c, nint d, nint e, nint f);
}
