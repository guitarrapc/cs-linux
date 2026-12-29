using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wasm2Cs.Runtime;

namespace CsLinux.Jit.Hv;

/// <summary>
/// The guest CPU on an arm64 host's own: the guest's EL0 code runs unchanged in a virtual machine of
/// the host's hypervisor (<see cref="MachineConfig.Hypervisor"/>), Hypervisor.framework on macOS or
/// KVM on Linux (<see cref="Hypervisor"/>). It takes kwemu's kw_run and TLB hooks in the kernel's
/// function table, as <see cref="Block.BlockCpu"/> does.
/// </summary>
/// <remarks>
/// <para>
/// The guest's memory (the kernel's linear memory) is the machine's at IPA 0 (KVM: below 2 MiB, see Hypervisor.MemoryIpa), mapped once with no
/// copy. A region of the host's at <see cref="HvIpa"/> holds a stub that runs at EL1
/// (<see cref="HvStub"/>), its control page, and stage-1 tables for EL0 made from the guest's own
/// as its accesses fault (kwemu's Sv48-like format to Arm's, 4 KiB pages): a TLB with fills,
/// which the kernel's flushes empty. The stub loads the registers from the guest's struct kw_regs,
/// enters EL0, and on any exception from EL0 stores them back and leaves the machine (with HVC, or
/// on KVM with a store to the doorbell, an address of no memory in the region).
/// </para>
/// <para>
/// What differs from kwemu: the budget is in instructions, and nothing counts them here; a
/// nanosecond counts as one, and the virtual timer ends a slice. A budget under
/// <see cref="ExactBudget"/> is run by kwemu, exactly. Faults the guest's tables do not allow,
/// system registers, undefined instructions, BRK, WFI/WFE, IC IVAU and counter reads are kwemu's,
/// one instruction at a time: it gives the kernel the event, with the registers at the instruction.
/// </para>
/// <para>
/// hv_vcpu_run must be called by the thread that made the virtual processor (KVM_RUN from another
/// thread than the last costs an RCU grace period), and the kernel calls
/// kw_run from the thread of whichever task runs: a thread of the CPU's own runs the processor,
/// and kw_run hands each run to it and waits.
/// </para>
/// </remarks>
internal sealed unsafe class HvCpu
{
    private const ulong CpuPhysBase = 0, CpuPgd = 8, CpuIrq = 16, CpuBudget = 24, CpuICount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const uint EvBudget = 0, EvSyscall = 1, EvFault = 2, EvInterrupt = 6;
    private const ulong RegsV = 288;

    /// <summary>A budget under this is kwemu's: run exactly (a single step, the end of a budget).</summary>
    public const ulong ExactBudget = 256;
    /// <summary>The longest slice in the machine, in nanoseconds.</summary>
    private const ulong MaxSlice = 2_000_000;

    /// <summary>
    /// The shortest slice, in nanoseconds, whatever the kernel's budget (<see cref="Hypervisor.MinSlice"/>;
    /// CSLINUX_HV_SLICE_US sets it). The kernel's budget (200,000) is a poll: when it runs out, the
    /// kernel looks for interrupts and work to do before the user code goes on. Here the kicker
    /// thread ends a run within 50 µs of an interrupt, so a slice past the budget delays none.
    /// </summary>
    private static readonly ulong s_minSlice = ulong.TryParse(Environment.GetEnvironmentVariable("CSLINUX_HV_SLICE_US"), out ulong us)
        ? Math.Min(us * 1000, MaxSlice) : ulong.MaxValue;

    // The machine's addresses: the guest's memory at IPA _gpa (0 or below 2 MiB), the stub's region at HvIpa (1 GiB
    // aligned: EL1 maps it with a block). EL1 reaches both at KBase + IPA through TTBR1.
    private const ulong HvIpa = 1UL << 34, KBase = 0xffff_0000_0000_0000;
    // The region: the stub (vectors and code), the control page, EL1's two tables, then the pool of
    // EL0's tables (4 KiB each).
    private const ulong StubOff = 0, ControlOff = 0x4000, El1L0Off = 0x8000, El1L1Off = 0x9000, PoolOff = 0xc000;
    private const uint PoolTables = 16384;
    private const ulong HvSize = PoolOff + PoolTables * 4096UL;
    /// <summary>The doorbell, in the region's 1 GiB but past its memory: an address KVM gives the process as MMIO.</summary>
    private const ulong DoorbellOff = 0x2000_0000;
    // The control page: words the stub and this class share (see HvStub.s).
    private const int CtlRegs = 0, CtlFlags = 8, CtlSlice = 16, CtlKind = 24, CtlEsr = 32, CtlFar = 40, CtlTtbr0 = 48, CtlDoorbell = 56;
    private const ulong FlagTlbi = 1, FlagIc = 2, FlagTtbr0 = 4;

    /// <summary>Address spaces whose EL0 tables are kept, each with an ASID of its own (1 to this).</summary>
    private const int MaxSpaces = 16;

    /// <summary>
    /// An address space of the guest (a page table, by its pgd) whose EL0 tables are kept while
    /// others run: back in it, its entries are looked up again only if the kernel flushed anything
    /// since it was left, since the kernel's flushes say nothing of whose address space they are.
    /// </summary>
    private sealed class Space
    {
        public ulong Pgd, Root;
        public int Asid;
        public long Seq, LastUse;
        /// <summary>With several CPUs: the machine's counts of flushes of this address space and of all, when it was last checked.</summary>
        public long PgdSeq, AllSeq;
        /// <summary>The 2 MiB regions (their first addresses) with a last-level table.</summary>
        public readonly List<ulong> Regions = [];
    }

    private readonly Space?[] _spaces = new Space?[MaxSpaces];
    private Space? _cur;
    private long _useClock;
    /// <summary>The count of this CPU's flushes, which the current address space's entries are checked against.</summary>
    private long _seq;
    private long FlushSeq => _seq;
    private long NextFlush() => ++_seq;

    // With several CPUs, a flush of an address space reaches only the CPUs that run it now: one that
    // keeps it but runs another looks, when it comes back to it, at the machine's counts of flushes of
    // each address space (by its pgd, hashed: a shared slot only costs a check) and of all.
    private static readonly long[] s_pgdSeq = new long[4096];
    private static long s_allSeq;
    private static ref long PgdSeqOf(ulong pgd) => ref s_pgdSeq[(int)(pgd >> 12 ^ pgd >> 24) & 4095];

    /// <summary>Whether sp, kept but not current, may come back without a check.</summary>
    private bool Current(Space sp) => _smp
        ? sp.PgdSeq == Volatile.Read(ref PgdSeqOf(sp.Pgd)) && sp.AllSeq == Volatile.Read(ref s_allSeq)
        : sp.Seq == _seq;

    private static void Checked(Space sp, long seq, long pgdSeq, long allSeq)
    {
        sp.Seq = seq;
        sp.PgdSeq = pgdSeq;
        sp.AllSeq = allSeq;
    }

    // kwemu's page-table entries.
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128;
    private const int AccRead = 0, AccWrite = 1, AccExec = 2;

    // The virtual machine: one in the process, for the CPUs of one machine. Each CPU has a region
    // of its own (1 GiB apart from HvIpa) and ASIDs of its own (MaxSpaces from its number's).
    private static readonly object s_vmLock = new();
    private static Machine? s_vmOwner;
    /// <summary>The hypervisor of the virtual machine (<see cref="Hypervisor.ForHost"/>).</summary>
    private static Hypervisor s_hv = null!;
    private static int s_vmCpus;
    /// <summary>The most CPUs one machine runs here: their ASIDs (8 bits) do not overlap.</summary>
    public const int MaxCpus = 255 / MaxSpaces - 1;

    private readonly Machine _machine;
    private readonly int _number;
    private readonly bool _smp;
    /// <summary>This CPU's region (its IPA) and EL1's address of it.</summary>
    private readonly ulong _ipa, _kv;
    // The guest's memory's IPA (Hypervisor.MemoryIpa): guest physical address x is IPA _gpa + x.
    private readonly ulong _gpa;
    private readonly byte* _base;
    private readonly ulong _size;
    private readonly FuncRef _run, _setPgd, _flushAll, _flushRange;
    private readonly byte* _hv;
    private readonly ulong _hvSize;
    private readonly Hypervisor _hyp;
    private readonly Thread _thread;
    private readonly Signal _go = new(), _done = new();
    private VirtualProcessor? _vcpu;
    private Exception? _workerError;
    private volatile bool _stop;
    /// <summary>The processor's thread is stuck in a run that the hypervisor cannot stop: it is left as it is.</summary>
    private bool _abandoned;
    private uint _poolNext;
    private ulong _lastFaultPc = ulong.MaxValue, _lastFaultPage;
    private bool _freed;
    private volatile bool _hung;
    private static readonly long s_hang = Stopwatch.Frequency * 5;

    // Counters for CSLINUX_HVF_TRACE.
    private ulong _lastPte, _lastShadow;
    private bool _guestFault;

    // With several CPUs, an interrupt another CPU raises for this one (an IPI: a TLB flush it waits
    // for, a reschedule) ends the run at once instead of at the slice's end: a thread of the
    // machine's looks at each running CPU's word of pending interrupts every 50 µs. Where the
    // hypervisor's timer exit may not come (KVM, <see cref="Hypervisor.KicksAtDeadline"/>), the same
    // thread also ends a run whose slice is over, with every CPU's machine.
    private int _inVm;
    private int* _runIrq;
    /// <summary>When the run's slice is over (<see cref="Hypervisor.Timestamp"/>), for <see cref="Hypervisor.KicksAtDeadline"/>.</summary>
    private ulong _deadline;
    private readonly bool _kickable;
    private readonly ulong _minSlice;
    private static readonly List<HvCpu> s_kickable = [];
    private static Thread? s_kicker;
    private long _kicks, _deadlineKicks, _icSkips, _icRuns, _tlbiRuns;

    private static void Kicker()
    {
        HvCpu[] cpus = [];
        int version = -1;
        while (true)
        {
            lock (s_kickable)
            {
                if (s_kickable.Count == 0)
                {
                    s_kicker = null;
                    return;
                }
                if (version != s_kickable.Count) (cpus, version) = ([.. s_kickable], s_kickable.Count);
            }
            ulong now = s_hv.Timestamp();
            foreach (var c in cpus)
            {
                if (Volatile.Read(ref c._inVm) == 0) continue;
                bool late = c._hyp.KicksAtDeadline && now >= Volatile.Read(ref c._deadline);
                if (*c._runIrq == 0 && !late) continue;
                // Once a run: the run ends, and the next one is the kernel's after the interrupt. A
                // KVM kick that finds the processor in the stub (EL1) does nothing: it is sent again
                // every poll until the run ends.
                if (!c._hyp.KicksAtDeadline && Interlocked.Exchange(ref c._inVm, 0) == 0) continue;
                c._vcpu!.Kick();
                if (*c._runIrq == 0) c._deadlineKicks++;
                else c._kicks++;
            }
            s_hv.SleepMicroseconds(50);
        }
    }
    private ulong _pendingVa = ulong.MaxValue, _pendingPgd;
    private int _pendingAccess;
    private long _prefills;
    private long _directFaults, _cmFaults, _cmSkips, _switches, _returns, _newSpaces, _revalidations, _exclusiveReruns, _refaults, _adSets, _runs, _exits, _syscalls, _faults, _fills, _kwemuSteps, _slices, _resets;
    private static readonly string? s_traceEnv = Environment.GetEnvironmentVariable("CSLINUX_HVF_TRACE");
    private static readonly bool s_trace = s_traceEnv is not (null or "" or "0");
    /// <summary>CSLINUX_HVF_TRACE=N (N > 1): the first N exits, one line each.</summary>
    private static readonly long s_traceExits = long.TryParse(s_traceEnv, out long n) && n > 1 ? n : 0;
    private long _lastReport = Stopwatch.GetTimestamp();

    /// <summary>Whether this host has a hypervisor that can run the machine (macOS on Apple silicon, Linux on arm64 with /dev/kvm).</summary>
    public static bool Supported => Hypervisor.MaySupport && Hypervisor.ForHost(out _) != null;

    private HvCpu(Hypervisor hyp, Machine machine, FuncRef run, FuncRef setPgd, FuncRef flushAll, FuncRef flushRange, int number, bool smp)
    {
        _hyp = hyp;
        _kickable = smp || hyp.KicksAtDeadline;
        // Past the budget only where the kicker ends a run for an interrupt.
        _minSlice = !_kickable ? 0 : s_minSlice != ulong.MaxValue ? s_minSlice : Math.Min(hyp.MinSlice, MaxSlice);
        _machine = machine;
        _number = number;
        _smp = smp;
        _ipa = HvIpa + ((ulong)number << 30);
        _kv = KBase + _ipa;
        _base = machine.Memory.Base;
        _size = machine.Memory.Size;
        _gpa = hyp.MemoryIpa(_base);
        (_run, _setPgd, _flushAll, _flushRange) = (run, setPgd, flushAll, flushRange);
        if (_gpa + _size > HvIpa) throw new InvalidOperationException($"{hyp.Name}: the guest's memory ({_size >> 20} MiB) is larger than {HvIpa >> 30} GiB");
        ulong page = Math.Max(hyp.PageSize, 1 << 14);
        _hvSize = (HvSize + page - 1) / page * page;
        _hv = (byte*)NativeMemory.AlignedAlloc((nuint)_hvSize, (nuint)page);
        NativeMemory.Clear(_hv, (nuint)PoolOff);
        HvStub.Write(_hv + StubOff, hyp.LeavesByHvc);
        Ctl(CtlDoorbell) = _kv + DoorbellOff;
        // EL1's tables: 1 GiB blocks at KBase + IPA, EL1 only; the guest's memory not executable,
        // the stub's region executable.
        ulong* l0 = (ulong*)(_hv + El1L0Off), l1 = (ulong*)(_hv + El1L1Off);
        l0[0] = _ipa + El1L1Off | 3;
        const ulong Block = 1 | 3UL << 8 | 1UL << 10 | 1UL << 54; // block, inner shareable, AF, UXN
        for (ulong g = 0; g < (_gpa + _size + (1UL << 30) - 1) >> 30; g++) l1[g] = g << 30 | Block | 1UL << 53;
        l1[_ipa >> 30] = _ipa | Block;

        lock (s_vmLock)
        {
            if (s_vmCpus == 0)
            {
                try
                {
                    hyp.CreateVm(_base, _size);
                }
                catch
                {
                    NativeMemory.AlignedFree(_hv);
                    throw;
                }
                s_hv = hyp;
            }
            s_vmCpus++;
        }
        try
        {
            hyp.Map(_hv, _ipa, _hvSize);
            _thread = new Thread(Worker, 1 << 20) { IsBackground = true, Name = $"{hyp.Name}-vcpu{number}" };
            _thread.Start();
            if (!_done.Wait(s_hang))
            {
                Volatile.Write(ref _hung, true);
                while (Volatile.Read(ref _vcpu) == null) Thread.Sleep(1);
                _vcpu!.Hung = true;
                if (!_vcpu.Cancel()) throw new InvalidOperationException($"{hyp.Name}: the virtual processor ran 5 s without reaching the stub");
                _done.Wait();
            }
            if (_workerError != null) throw _workerError;
        }
        catch
        {
            hyp.Unmap(_ipa, _hvSize);
            ReleaseVm();
            if (!_hung) NativeMemory.AlignedFree(_hv);
            throw;
        }
    }

    /// <summary>One CPU less: the last gives back the virtual machine.</summary>
    private void ReleaseVm()
    {
        lock (s_vmLock)
        {
            if (--s_vmCpus != 0) return;
            s_hv.DestroyVm(_size);
            s_vmOwner = null;
        }
    }

    /// <summary>
    /// Why the host gives this process no virtual machine, or null: asked by making an empty one, unless a
    /// machine of the process has one now. <paramref name="detail"/>: the hypervisor.
    /// </summary>
    public static HostFeatureLack? WhyNot(out string? detail)
    {
        detail = null;
        var hyp = Hypervisor.ForHost(out var why);
        if (hyp == null) return why;
        lock (s_vmLock)
        {
            detail = hyp.Title + (s_vmOwner == null ? "" : ", in use by a machine of this process (one at a time)");
            return s_vmOwner == null ? hyp.TryVm() : null;
        }
    }

    /// <summary>
    /// Takes the UP kernel's kw_run and TLB hooks for a virtual machine of the host's hypervisor, or
    /// says why it cannot on stderr and returns null (another engine then runs the guest's code).
    /// </summary>
    public static HvCpu? Install(Machine machine) =>
        Install(machine, machine.Kernel.__indirect_function_table, (uint)Block.BlockCpu.KwRunSlot, 0, smp: false);

    /// <summary>
    /// The same for CPU <paramref name="number"/> of the SMP kernel, in its instance's table: every
    /// CPU of the machine is a virtual processor of the one virtual machine.
    /// </summary>
    public static HvCpu? Install(Machine machine, Table table, uint slot, int number, bool smp)
    {
        var hyp = Hypervisor.ForHost(out var why);
        if (hyp == null)
        {
            if (number == 0) Console.Error.WriteLine($"cslinux: --hypervisor: {why}; the guest's code runs as without it");
            return null;
        }
        if (number > MaxCpus)
        {
            Console.Error.WriteLine($"cslinux: --hypervisor runs {MaxCpus + 1} CPUs at most; CPU {number}'s code runs as without it");
            return null;
        }
        FuncRef? Slot(uint s, string name) => table.Get(s) is FuncRef f && f.Name == name ? f : null;
        var run = Slot(slot, "kw_run");
        var setPgd = Slot(slot + 1, "kw_set_pgd");
        var flushAll = Slot(slot + 2, "kw_flush_tlb_all");
        var flushRange = Slot(slot + 3, "kw_flush_tlb_range");
        if (run == null || setPgd == null || flushAll == null || flushRange == null)
            throw new InvalidOperationException($"the kernel's table has no kw_run, kw_set_pgd, kw_flush_tlb_all and kw_flush_tlb_range at slots {slot}..{slot + 3}");
        lock (s_vmLock)
        {
            if (s_vmOwner != null && s_vmOwner != machine)
            {
                Console.Error.WriteLine("cslinux: --hypervisor: another machine of this process has the virtual machine; the guest's code runs as without it");
                return null;
            }
            s_vmOwner = machine;
        }
        HvCpu cpu;
        try
        {
            cpu = new HvCpu(hyp, machine, run, setPgd, flushAll, flushRange, number, smp);
        }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            lock (s_vmLock)
            {
                if (s_vmCpus == 0) s_vmOwner = null;
            }
            Console.Error.WriteLine($"cslinux: no virtual machine ({hyp.Name}), the guest's code runs as without --hypervisor ({e.Message})");
            return null;
        }
        table.Set(slot, new FuncRef((nint)(delegate*<object, long, long, int>)&RunEntry, cpu, run.TypeId, $"{hyp.Name}.kw_run"));
        if (smp)
        {
            table.Set(slot + 1, new FuncRef((nint)(delegate*<object, long, long, void>)&SetPgdEntrySmp, cpu, setPgd.TypeId, $"{hyp.Name}.kw_set_pgd"));
            table.Set(slot + 2, new FuncRef((nint)(delegate*<object, long, void>)&FlushAllEntrySmp, cpu, flushAll.TypeId, $"{hyp.Name}.kw_flush_tlb_all"));
        }
        else
        {
            table.Set(slot + 1, new FuncRef((nint)(delegate*<object, long, void>)&SetPgdEntry, cpu, setPgd.TypeId, $"{hyp.Name}.kw_set_pgd"));
            table.Set(slot + 2, new FuncRef((nint)(delegate*<object, void>)&FlushAllEntry, cpu, flushAll.TypeId, $"{hyp.Name}.kw_flush_tlb_all"));
        }
        table.Set(slot + 3, new FuncRef((nint)(delegate*<object, long, long, long, void>)&FlushRangeEntry, cpu, flushRange.TypeId, $"{hyp.Name}.kw_flush_tlb_range"));
        if (s_trace && number == 0) Console.Error.WriteLine($"{hyp.Name}: virtual machine with {cpu._size >> 20} MiB of guest memory");
        if (cpu._kickable)
        {
            lock (s_kickable)
            {
                s_kickable.Add(cpu);
                if (s_kicker == null)
                {
                    s_kicker = new Thread(Kicker) { IsBackground = true, Name = $"{hyp.Name}-kicker" };
                    s_kicker.Start();
                }
            }
        }
        return cpu;
    }

    /// <summary>Stops the virtual processor and gives back the machine; the CPU must not run again.</summary>
    public void Free()
    {
        if (_freed) return;
        _freed = true;
        if (s_trace)
            Console.Error.WriteLine($"{_hyp.Name}: {(_smp ? $"cpu {_number} " : "")}runs {_runs} exits {_exits} slices {_slices} syscalls {_syscalls} faults {_faults} fills {_fills} kwemu-steps {_kwemuSteps} resets {_resets} a/d-set {_adSets} refaults {_refaults} exclusive-reruns {_exclusiveReruns} switches {_switches} returns {_returns} new-spaces {_newSpaces} revalidations {_revalidations} cm-skips {_cmSkips} cm-faults {_cmFaults} direct-faults {_directFaults} prefills {_prefills} kicks {_kicks} deadline-kicks {_deadlineKicks} ic-runs {_icRuns} tlbi-runs {_tlbiRuns} ic-skips {_icSkips} min-slice {_minSlice / 1000} us discards {s_discards} ({s_discardBytes >> 20} MiB, {s_discardSmall} under 2 MiB, {s_discardPartial} host 2 MiB blocks in part)");
        lock (s_kickable) s_kickable.Remove(this);
        if (_abandoned) return; // its thread may still run in the region
        _stop = true;
        _go.Set();
        _thread.Join();
        _hyp.Unmap(_ipa, _hvSize);
        ReleaseVm();
        NativeMemory.AlignedFree(_hv);
    }

    /// <summary>
    /// The host memory behind [addr, addr + length) of the guest's was mapped again (a trim gave it
    /// back to the host with fresh zero pages): the machine's mapping of it is made again too.
    /// </summary>
    public void Remapped(ulong addr, ulong length)
    {
        ulong page = (ulong)Environment.SystemPageSize;
        ulong start = (addr + page - 1) / page * page, end = Math.Min(addr + length, _size) / page * page;
        if (end <= start) return;
        _hyp.Remapped(_base + start, _gpa + start, end - start);
        if (s_trace)
        {
            // Host 2 MiB blocks the discard covers only in part: a huge page there is split.
            const ulong Huge = 2 << 20;
            ulong hs = (ulong)_base + start, he = (ulong)_base + end;
            long partial = (hs & (Huge - 1)) != 0 ? 1 : 0;
            if ((he & (Huge - 1)) != 0 && (partial == 0 || (he - 1) / Huge != hs / Huge)) partial++;
            Interlocked.Increment(ref s_discards);
            Interlocked.Add(ref s_discardBytes, (long)(end - start));
            Interlocked.Add(ref s_discardPartial, partial);
            if (end - start < Huge) Interlocked.Increment(ref s_discardSmall);
        }
    }

    // Discards (trims, free page reporting) for CSLINUX_HVF_TRACE: count, bytes, under 2 MiB, host 2 MiB blocks covered in part.
    private static long s_discards, s_discardBytes, s_discardSmall, s_discardPartial;

    // ---- the kernel's hooks ---------------------------------------------------------

    private static int RunEntry(object self, long cpu, long regs) => (int)Unsafe.As<HvCpu>(self).Run((ulong)cpu, (ulong)regs);

    private static void SetPgdEntry(object self, long pgd)
    {
        var c = Unsafe.As<HvCpu>(self);
        // The next run takes the address space (Run): nothing here.
        ((delegate*<object, long, void>)c._setPgd.Fn)(c._setPgd.Instance, pgd);
    }

    private static void FlushAllEntry(object self)
    {
        var c = Unsafe.As<HvCpu>(self);
        ((delegate*<object, void>)c._flushAll.Fn)(c._flushAll.Instance);
        c.FlushAll();
    }

    // The SMP kernel's hooks name the CPU (its struct kw_cpu) first: kw_set_pgd(cpu, pgd), kw_flush_tlb_all(cpu).
    private static void SetPgdEntrySmp(object self, long cpu, long pgd)
    {
        var c = Unsafe.As<HvCpu>(self);
        ((delegate*<object, long, long, void>)c._setPgd.Fn)(c._setPgd.Instance, cpu, pgd);
    }

    private static void FlushAllEntrySmp(object self, long cpu)
    {
        var c = Unsafe.As<HvCpu>(self);
        ((delegate*<object, long, void>)c._flushAll.Fn)(c._flushAll.Instance, cpu);
        c.FlushAll();
    }

    private static void FlushRangeEntry(object self, long cpu, long start, long end)
    {
        var c = Unsafe.As<HvCpu>(self);
        ((delegate*<object, long, long, long, void>)c._flushRange.Fn)(c._flushRange.Instance, cpu, start, end);
        c.FlushRange(c.Le64((ulong)cpu + CpuPgd), (ulong)start, (ulong)end);
    }

    private int Kwemu(ulong cpu, ulong regs)
    {
        // With several CPUs, code another CPU changed (its IC IVAU ran in the processor, which kwemu
        // does not see) may be in kwemu's decoded blocks: a flush has it check them before they run.
        if (_smp) ((delegate*<object, long, void>)_flushAll.Fn)(_flushAll.Instance, (long)cpu);
        return ((delegate*<object, long, long, int>)_run.Fn)(_run.Instance, (long)cpu, (long)regs);
    }

    // ---- memory ------------------------------------------------------------------

    private ulong Le64(ulong a) => *(ulong*)(_base + a);
    private void Put64(ulong a, ulong v) => *(ulong*)(_base + a) = v;
    private void Put32(ulong a, uint v) => *(uint*)(_base + a) = v;
    private ref ulong Ctl(int off) => ref *(ulong*)(_hv + ControlOff + (ulong)off);

    // ---- the run loop --------------------------------------------------------------

    /// <summary>kw_run(cpu, regs): runs guest code from regs until an event, and returns its kind.</summary>
    public uint Run(ulong cpu, ulong regs)
    {
        if (cpu > _size - 64 || regs > _size - (RegsV + 512) || (regs & 15) != 0)
            throw new InvalidOperationException($"{_hyp.Name}: struct kw_cpu at {cpu:x} or kw_regs at {regs:x} is outside the memory");
        ulong left = Le64(cpu + CpuBudget);
        if (left == 0) return Event(cpu, EvBudget, 0);
        int* irq = IrqWord(cpu);
        if (*irq != 0) return Event(cpu, EvInterrupt, left);
        // A budget too small for a slice (a single step) is kwemu's, exact.
        if (left < ExactBudget) return (uint)Kwemu(cpu, regs);
        _runs++;
        Ctl(CtlRegs) = KBase + _gpa + regs;
        TakeSpace(cpu);
        if (_pendingVa != ulong.MaxValue)
        {
            // The kernel has had the fault given to it (FaultEvent): the page it mapped goes into
            // the processor's tables now, instead of after the access faults once more.
            ulong va = _pendingVa;
            _pendingVa = ulong.MaxValue;
            if (_pendingPgd == Le64(cpu + CpuPgd) && Walk(cpu, va, out ulong table, out ulong pte) && Allows(pte, _pendingAccess))
            {
                _prefills++;
                Fill(cpu, va, table, pte);
            }
        }
        while (true)
        {
            if (_machine.Exited) throw StackDropped.Instance;
            ulong slice = Math.Min(Math.Max(left, _minSlice), MaxSlice);
            Ctl(CtlSlice) = Math.Max(1, _hyp.CounterTicks(slice));
            ulong t0 = _hyp.Timestamp();
            if (_kickable)
            {
                _runIrq = irq;
                // The timer's exit should come first: the kick is 50 µs past the slice.
                Volatile.Write(ref _deadline, t0 + _hyp.Ticks(slice + 50_000));
                Volatile.Write(ref _inVm, 1);
            }
            if (s_trace)
            {
                ulong f = Ctl(CtlFlags);
                if ((f & FlagIc) != 0) _icRuns++;
                if ((f & FlagTlbi) != 0) _tlbiRuns++;
            }
            _go.Set();
            bool finished = _done.Wait(s_hang);
            if (_kickable) Volatile.Write(ref _inVm, 0);
            if (!finished)
            {
                // A run is a slice of milliseconds at most: the processor is stuck. Stopped, and
                // what it was doing becomes the error.
                Volatile.Write(ref _hung, true);
                _vcpu!.Hung = true;
                if (!_vcpu.Cancel())
                {
                    _abandoned = true;
                    throw new InvalidOperationException($"{_hyp.Name}: the virtual processor ran 5 s without leaving the guest (control kind {Ctl(CtlKind)} flags {Ctl(CtlFlags)} slice {Ctl(CtlSlice)}, pc {Le64(regs + 256):x})");
                }
                _done.Wait();
            }
            if (_workerError != null) throw new InvalidOperationException($"{_hyp.Name}: " + _workerError.Message, _workerError);
            ulong ns = _hyp.Nanoseconds(_hyp.Timestamp() - t0);
            _exits++;
            ulong kind = Ctl(CtlKind);
            if (_exits <= s_traceExits)
                Console.Error.WriteLine($"{_hyp.Name}: exit {_exits} kind {kind} esr {Ctl(CtlEsr):x} far {Ctl(CtlFar):x} pc {Le64(regs + 256):x} sp {Le64(regs + 248):x} x0 {Le64(regs):x} {ns} ns left {left} pgd {Le64(cpu + CpuPgd):x} asid {_cur?.Asid} pool {_poolNext}");
            if (s_trace && Stopwatch.GetTimestamp() - _lastReport > Stopwatch.Frequency * 2)
            {
                _lastReport = Stopwatch.GetTimestamp();
                Console.Error.WriteLine($"{_hyp.Name}: runs {_runs} exits {_exits} slices {_slices} syscalls {_syscalls} faults {_faults} fills {_fills} kwemu-steps {_kwemuSteps} resets {_resets} a/d-set {_adSets} refaults {_refaults} exclusive-reruns {_exclusiveReruns} switches {_switches} returns {_returns} new-spaces {_newSpaces} revalidations {_revalidations}; last exit kind {kind} esr {Ctl(CtlEsr):x} far {Ctl(CtlFar):x} pc {Le64(regs + 256):x}, last fault's guest entry {_lastPte:x} shadow {_lastShadow:x}");
            }
            // The slice's time is its instructions: all of the budget when the timer ended it (the
            // slice may be longer than the budget, see s_minSlice). An
            // exception leaves at least one instruction, its own: on a slow host (nested
            // virtualization, an emulated one) a single exit can take longer than the budget, and an
            // instruction that only kwemu runs would otherwise never run.
            ulong ran = kind == 2 && slice >= left ? left : Math.Min(Math.Max(ns, 1), kind == 1 ? left - 1 : left);
            left -= ran;
            Put64(cpu + CpuICount, Le64(cpu + CpuICount) + ran);
            if (kind is not (1 or 2)) throw new InvalidOperationException($"{_hyp.Name}: the stub took exception kind {kind} from EL0 (FIQ or SError), ESR {Ctl(CtlEsr):x}");
            if (kind == 2)
            {
                // The timer (or a cancel): the slice is over.
                _slices++;
                _lastFaultPc = ulong.MaxValue;
                if (left == 0) return Event(cpu, EvBudget, 0);
                if (*irq != 0) return Event(cpu, EvInterrupt, left);
                continue;
            }
            ulong esr = Ctl(CtlEsr);
            uint ec = (uint)(esr >> 26);
            if (ec == 0x15)
            {
                // SVC #n: ELR is past it, as kwemu leaves pc.
                _syscalls++;
                _lastFaultPc = ulong.MaxValue;
                return Event(cpu, EvSyscall, left);
            }
            if ((ec == 0x24 || ec == 0x20) && Fault(cpu, regs, esr))
            {
                if (*irq != 0) return Event(cpu, EvInterrupt, left);
                continue;
            }
            if (ec == 0x24 && (esr & 1u << 8) != 0)
            {
                // A cache maintenance instruction (IC IVAU, DC by VA) on a page the guest has no
                // entry for yet (code .NET wrote through another mapping of it, say): the kernel
                // gets a read fault, as Linux takes one on hardware, and maps the page, so the
                // instruction's other lines there run in the VM. Where it has an entry the
                // processor refused anyway, kwemu would do nothing: the instruction is done.
                ulong cmVa = Block.A64.Untag(Ctl(CtlFar));
                if (cmVa >> 48 == 0 && !Walk(cpu, cmVa, out _, out _))
                {
                    _cmFaults++;
                    _lastFaultPc = ulong.MaxValue;
                    return FaultEvent(cpu, AccRead, cmVa, left);
                }
                _cmSkips++;
                Put64(regs + 256, Le64(regs + 256) + 4);
                Ctl(CtlFlags) |= FlagIc;
                continue;
            }
            if ((ec == 0x24 || ec == 0x20) && _guestFault)
            {
                // The guest's tables do not allow the access (no entry, or a permission it lacks, as
                // a copy-on-write store): kwemu would raise this fault; the kernel gets it here, with
                // pc at the instruction. At an exclusive store the return from the fault clears the
                // monitor: the store fails and the guest's loop runs the sequence again, as on hardware.
                _directFaults++;
                _lastFaultPc = ulong.MaxValue;
                ulong fva = Block.A64.Untag(Ctl(CtlFar));
                int facc = ec == 0x20 ? AccExec : (esr & 1u << 6) != 0 ? AccWrite : AccRead;
                return FaultEvent(cpu, facc, fva, left);
            }
            if (ec == 0x18 && IsDcClean(esr))
            {
                // DC CVAU, CVAC, CIVAC, CVAP: the guest's memory is coherent; the instruction is done.
                Put64(regs + 256, Le64(regs + 256) + 4);
                continue;
            }
            // Everything else is kwemu's, one instruction: it gives the kernel the event.
            if (left == 0) return Event(cpu, EvBudget, 0);
            _kwemuSteps++;
            ulong steps = Math.Min((ulong)ExclusiveSteps(cpu, regs), left);
            Put64(cpu + CpuBudget, steps);
            ulong evPc = Le64(regs + 256);
            uint ev = (uint)Kwemu(cpu, regs);
            if (s_trace && ev == 3)
                Console.Error.WriteLine($"{_hyp.Name}: cpu {_number} kwemu illegal at {evPc:x} insn {Le64(cpu + CpuEvInsn):x} after exit esr {esr:x} far {Ctl(CtlFar):x}");
            ulong retired = steps - Le64(cpu + CpuBudget);
            left -= Math.Min(retired, left);
            // IC IVAU (or whatever kwemu ran) may have changed code: the processor's instruction
            // cache is emptied before it runs again. Not after a system register read (MRS: the
            // counters, which .NET's clock reads trap for) or WFI/WFE, which change no code: on a
            // nested KVM each IC IALLUIS is expensive, and those are most of kwemu's steps.
            if (ec == 0x01 || ec == 0x18 && (esr & 1) != 0) _icSkips++;
            else Ctl(CtlFlags) |= FlagIc;
            if (ev != EvBudget || retired != steps)
            {
                Put64(cpu + CpuBudget, left);
                return ev;
            }
            if (*irq != 0) return Event(cpu, EvInterrupt, left);
            if (left == 0) return Event(cpu, EvBudget, 0);
        }
    }

    /// <summary>
    /// The instructions kwemu runs for an exit at pc: 1, or, at an exclusive store, the sequence
    /// from its exclusive load, with pc moved back to the load. The load ran here and kwemu's monitor
    /// is not set: the store alone would fail in kwemu without the fault the processor took, and the
    /// guest would loop for ever. As the block JIT does, the sequence runs again where it can.
    /// </summary>
    private int ExclusiveSteps(ulong cpu, ulong regs)
    {
        ulong pc = Le64(regs + 256);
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
            _exclusiveReruns++;
            Put64(regs + 256, pc - 4 * (ulong)(at - j));
            return at - j + 1;
        }
        return 1;
    }

    /// <summary>
    /// A data or instruction abort from EL0 (esr): its page is mapped if the guest's tables allow the
    /// access, and true returned to run it again; false leaves it to kwemu.
    /// </summary>
    private bool Fault(ulong cpu, ulong regs, ulong esr)
    {
        _faults++;
        _guestFault = false;
        uint iss = (uint)esr & 0x1ffffff, fsc = iss & 0x3f;
        // Translation, access flag and permission faults at levels 0 to 3; and FAR valid.
        if ((fsc & 0x3c) is not (0x04 or 0x08 or 0x0c)) return false;
        if ((esr >> 26) == 0x24 && (iss & 1u << 10) != 0) return false;
        ulong va = Block.A64.Untag(Ctl(CtlFar));
        int access = (esr >> 26) == 0x20 ? AccExec : (iss & 1u << 6) != 0 && (iss & 1u << 8) == 0 ? AccWrite : AccRead;
        ulong pc = Le64(regs + 256);
        bool walked = Walk(cpu, va, out ulong table, out ulong pte);
        if (s_trace)
        {
            _lastPte = walked ? pte : ulong.MaxValue;
            ulong* l3 = ShadowTable(va, alloc: false);
            _lastShadow = l3 == null ? ulong.MaxValue : l3[va >> 12 & 511];
        }
        // The same access faulting again right after its page was mapped is kwemu's.
        if (pc == _lastFaultPc && va >> 12 == _lastFaultPage)
        {
            _refaults++;
            return false;
        }
        _guestFault = !walked;
        if (!walked) return false;
        if (!Allows(pte, access))
        {
            // kwemu runs an access whose entry lacks A (or D, for a write) and leaves the entry as
            // it is: the processor would send every such access to kwemu. The entry gets the bits
            // instead, as a processor that manages them sets them, and the page is mapped.
            ulong ad = PteA | (access == AccWrite ? PteD : 0);
            if ((pte & ad) == ad || !Allows(pte | ad, access))
            {
                _guestFault = true;
                return false;
            }
            ulong* entry = (ulong*)(_base + Le64(cpu + CpuPhysBase) + table + (va >> 12 & 511) * 8);
            // Another CPU's kernel may change the entry meanwhile: the bits go in only if it is
            // still the one walked, and otherwise the access faults again.
            if (Interlocked.CompareExchange(ref *entry, pte | ad, pte) != pte) return false;
            pte |= ad;
            _adSets++;
        }
        _lastFaultPc = pc;
        _lastFaultPage = va >> 12;
        Fill(cpu, va, table, pte);
        return true;
    }

    /// <summary>Maps va's page (whose entry is pte) and the others of its 64 KiB that the guest maps.</summary>
    private void Fill(ulong cpu, ulong va, ulong table, ulong pte)
    {
        ulong* l3 = ShadowTable(va, alloc: true);
        if (l3 == null) return;
        _fills++;
        ulong physBase = Le64(cpu + CpuPhysBase);
        int at = (int)(va >> 12 & 511);
        if (Leaf(physBase, pte) is not (ulong desc and not 0)) return;
        if ((l3[at] & 1) != 0) Ctl(CtlFlags) |= FlagTlbi; // a permission fault: the old entry goes
        l3[at] = desc;
        ulong flags = (desc & 1UL << 54) == 0 ? FlagIc : 0;
        for (int k = at & ~15; k < (at & ~15) + 16; k++)
        {
            if (k == at || l3[k] != 0) continue;
            ulong a = physBase + table + (ulong)k * 8;
            if (a > _size - 8) continue;
            ulong d = Leaf(physBase, Le64(a));
            if (d == 0) continue;
            l3[k] = d;
            if ((d & 1UL << 54) == 0) flags |= FlagIc;
        }
        // Executable pages are new to the instruction cache, which may hold what the memory had.
        Ctl(CtlFlags) |= flags;
    }

    /// <summary>The descriptor of a page whose guest entry is pte, or 0 when the guest does not map it for EL0.</summary>
    private ulong Leaf(ulong physBase, ulong pte)
    {
        if ((pte & (PteV | PteU | PteA)) != (PteV | PteU | PteA)) return 0;
        if ((pte & (PteR | PteW | PteX)) == 0 || (pte & (PteW | PteR)) == PteW) return 0;
        ulong lin = physBase + ((pte >> 10 & ((1UL << 44) - 1)) << 12);
        if (lin < physBase || lin > _size - 4096 || (lin & 0xfff) != 0) return 0;
        bool read = (pte & PteR) != 0, write = (pte & (PteW | PteD)) == (PteW | PteD), exec = (pte & PteX) != 0;
        // AP[2:1]: 01 EL0 read/write, 11 EL0 read-only, 00 EL0 none (execute-only).
        ulong ap = !read ? 0UL : write ? 1UL : 3UL;
        // nG: the entry is the current ASID's.
        return _gpa + lin | 3 | ap << 6 | 3UL << 8 | 1UL << 10 | 1UL << 11 | 1UL << 53 | (exec ? 0 : 1UL << 54);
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

    /// <summary>
    /// kwemu's page walk to va's last-level entry: its table (a guest physical address) and the
    /// entry; false where kwemu would fault (or the tables are outside memory).
    /// </summary>
    private bool Walk(ulong cpu, ulong va, out ulong table, out ulong pte)
    {
        pte = 0;
        table = 0;
        if (va >> 48 != 0) return false;
        ulong physBase = Le64(cpu + CpuPhysBase), t = Le64(cpu + CpuPgd);
        for (int level = 3; ; level--)
        {
            ulong idx = va >> (12 + 9 * level) & 511;
            ulong a = physBase + t + idx * 8;
            if (a < physBase || a > _size - 8) return false;
            ulong e = Le64(a);
            if ((e & PteV) == 0) return false;
            if ((e & (PteR | PteW | PteX)) != 0)
            {
                if (level != 0) return false;
                table = t;
                pte = e;
                return true;
            }
            if (level == 0) return false;
            t = (e >> 10 & ((1UL << 44) - 1)) << 12;
        }
    }

    /// <summary>EL0's last-level table for va in the current address space (made if alloc), or null.</summary>
    private ulong* ShadowTable(ulong va, bool alloc) => ShadowTable(_cur!, va, alloc);

    private ulong* ShadowTable(Space sp, ulong va, bool alloc)
    {
        ulong* t = (ulong*)(_hv + sp.Root);
        for (int level = 3; level > 0; level--)
        {
            ulong* e = t + (va >> (12 + 9 * level) & 511);
            if ((*e & 1) == 0)
            {
                if (!alloc) return null;
                if (_poolNext == PoolTables)
                {
                    // The pool is used up: everything goes, and the access faults again.
                    ResetAll(sp.Pgd);
                    return null;
                }
                *e = _ipa + NewTable() | 3;
                if (level == 1) sp.Regions.Add(va & ~((1UL << 21) - 1));
            }
            t = (ulong*)(_hv + ((*e & 0x0000_ffff_ffff_f000) - _ipa));
        }
        return t;
    }

    /// <summary>A zeroed table from the pool: its offset in the region.</summary>
    private ulong NewTable()
    {
        ulong off = PoolOff + _poolNext++ * 4096UL;
        NativeMemory.Clear(_hv + off, 4096);
        return off;
    }

    /// <summary>Makes the address space of cpu's page table the processor's (its tables kept or made).</summary>
    private void TakeSpace(ulong cpu)
    {
        ulong pgd = Le64(cpu + CpuPgd);
        if (_cur is { } c && c.Pgd == pgd)
        {
            if (c.Seq != FlushSeq) Revalidate(cpu, c);
            return;
        }
        _switches++;
        if (_cur != null && _cur.Seq == FlushSeq) _cur.LastUse = ++_useClock;
        Space? sp = null;
        int free = -1, oldest = 0;
        for (int i = 0; i < MaxSpaces; i++)
        {
            var s = _spaces[i];
            if (s == null)
            {
                if (free < 0) free = i;
                continue;
            }
            if (s.Pgd == pgd) sp = s;
            if (_spaces[oldest] is { } o && s.LastUse < o.LastUse) oldest = i;
        }
        if (sp == null)
        {
            if (_poolNext + 1 >= PoolTables)
            {
                ResetAll(pgd);
                return;
            }
            int slot = free >= 0 ? free : oldest;
            // The slot's ASID may still have the last address space's entries in the TLB, and its
            // tables stay in the pool until it is emptied.
            sp = _spaces[slot] = new Space { Pgd = pgd, Root = NewTable(), Asid = _number * MaxSpaces + slot + 1 };
            Checked(sp, _seq, Volatile.Read(ref PgdSeqOf(pgd)), Volatile.Read(ref s_allSeq));
            Ctl(CtlFlags) |= FlagTlbi;
            _newSpaces++;
        }
        else if (!Current(sp))
        {
            _cur = sp;
            Revalidate(cpu, sp);
        }
        else _returns++;
        _cur = sp;
        sp.LastUse = ++_useClock;
        Ctl(CtlTtbr0) = (ulong)sp.Asid << 48 | _ipa + sp.Root;
        // Code pages are compared by the processor's instruction cache with what it holds: it is
        // emptied when the address space changes, as on hardware an OS does for a new ASID's reuse.
        Ctl(CtlFlags) |= FlagTtbr0 | FlagIc;
        _lastFaultPc = ulong.MaxValue;
    }

    /// <summary>Looks each kept entry of sp up again in the guest's tables, and drops those that changed.</summary>
    private void Revalidate(ulong cpu, Space sp)
    {
        _revalidations++;
        long seq = _seq, pgdSeq = Volatile.Read(ref PgdSeqOf(sp.Pgd)), allSeq = Volatile.Read(ref s_allSeq);
        ulong physBase = Le64(cpu + CpuPhysBase);
        bool changed = false;
        foreach (ulong region in sp.Regions)
        {
            ulong* l3 = ShadowTable(sp, region, alloc: false);
            if (l3 == null) continue;
            ulong t = GuestLeafTable(cpu, region);
            for (int k = 0; k < 512; k++)
            {
                ulong e = l3[k];
                if (e == 0) continue;
                ulong a = physBase + t + (ulong)k * 8;
                ulong d = t != ulong.MaxValue && a <= _size - 8 ? Leaf(physBase, Le64(a)) : 0;
                if (d == e) continue;
                l3[k] = 0;
                changed = true;
            }
        }
        if (changed) Ctl(CtlFlags) |= FlagTlbi | FlagIc;
        Checked(sp, seq, pgdSeq, allSeq);
    }

    /// <summary>The guest's last-level table (a guest physical address) for the 2 MiB region of va, or ulong.MaxValue.</summary>
    private ulong GuestLeafTable(ulong cpu, ulong va)
    {
        ulong physBase = Le64(cpu + CpuPhysBase), t = Le64(cpu + CpuPgd);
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

    /// <summary>Every address space's tables emptied and the pool with them (it is used up); pgd's is the current one.</summary>
    private void ResetAll(ulong pgd)
    {
        _resets++;
        Array.Clear(_spaces);
        _poolNext = 0;
        long seq = NextFlush();
        _lastFaultPc = ulong.MaxValue;
        var sp = _spaces[0] = new Space { Pgd = pgd, Root = NewTable(), Asid = _number * MaxSpaces + 1, LastUse = ++_useClock };
        Checked(sp, seq, Volatile.Read(ref PgdSeqOf(pgd)), Volatile.Read(ref s_allSeq));
        _cur = sp;
        Ctl(CtlTtbr0) = (ulong)sp.Asid << 48 | _ipa + sp.Root;
        Ctl(CtlFlags) |= FlagTtbr0 | FlagTlbi | FlagIc;
    }

    /// <summary>kw_flush_tlb_all: every kept entry is looked up again before it is used.</summary>
    private void FlushAll()
    {
        NextFlush();
        if (_smp) Interlocked.Increment(ref s_allSeq);
        _lastFaultPc = ulong.MaxValue;
    }

    /// <summary>
    /// kw_flush_tlb_range: the current address space's entries in the range go; the others' are
    /// looked up again when they come back (the range may be theirs).
    /// </summary>
    private void FlushRange(ulong pgd, ulong start, ulong end)
    {
        start &= ~0xfffUL;
        if (end <= start) return;
        bool exact = _cur != null && _cur.Seq == _seq && (!_smp || _cur.Pgd == pgd);
        long seq = NextFlush();
        if (_smp)
        {
            // The current address space stays checked when no other flush of it came between.
            long p = Interlocked.Increment(ref PgdSeqOf(pgd));
            if (exact && _cur!.PgdSeq == p - 1) _cur.PgdSeq = p;
        }
        _lastFaultPc = ulong.MaxValue;
        if (_cur == null) return;
        if (end - start <= 64 * 4096UL)
        {
            for (ulong va = start; va < end; va += 4096)
            {
                ulong* l3 = ShadowTable(va, alloc: false);
                if (l3 != null) l3[va >> 12 & 511] = 0;
            }
        }
        else
        {
            foreach (ulong region in _cur.Regions)
            {
                ulong lo = Math.Max(region, start), hi = Math.Min(region + (1UL << 21), end);
                if (lo >= hi) continue;
                ulong* l3 = ShadowTable(region, alloc: false);
                if (l3 == null) continue;
                for (ulong va = lo; va < hi; va += 4096) l3[va >> 12 & 511] = 0;
            }
        }
        Ctl(CtlFlags) |= FlagTlbi;
        if (exact) _cur.Seq = seq;
    }

    /// <summary>Whether a system instruction trapped from EL0 (EC 0x18) is DC CVAU, CVAC, CIVAC or CVAP.</summary>
    private static bool IsDcClean(ulong esr)
    {
        uint iss = (uint)esr & 0x1ffffff;
        uint op0 = iss >> 20 & 3, op2 = iss >> 17 & 7, op1 = iss >> 14 & 7, crn = iss >> 10 & 15, crm = iss >> 1 & 15, read = iss & 1;
        return op0 == 1 && op1 == 3 && crn == 7 && op2 == 1 && read == 0 && crm is 10 or 11 or 12 or 13 or 14;
    }

    /// <summary>*cpu->irq_pending, or a zero word when there is none.</summary>
    private int* IrqWord(ulong cpu)
    {
        ulong p = Le64(cpu + CpuIrq);
        if (p == 0 || p > _size - 4 || (p & 3) != 0) return s_zero;
        return (int*)(_base + p);
    }

    private static readonly int* s_zero = (int*)NativeMemory.AllocZeroed(4);

    /// <summary>KW_EV_FAULT for va (access: AccRead, AccWrite or AccExec), with pc at the instruction.</summary>
    private uint FaultEvent(ulong cpu, int access, ulong va, ulong left)
    {
        _pendingVa = va;
        _pendingAccess = access;
        _pendingPgd = Le64(cpu + CpuPgd);
        Put64(cpu + CpuBudget, left);
        Put32(cpu + CpuEvKind, EvFault);
        Put32(cpu + CpuEvAccess, (uint)access);
        Put64(cpu + CpuEvAddr, va);
        Put64(cpu + CpuEvInsn, 0);
        return EvFault;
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

    /// <summary>With a limit of the machine's processor time: what the virtual processor's thread has used, and what of it was told.</summary>
    private long _workerTime, _workerCharged;

    /// <summary>The processor time (ns) of the virtual processor's thread since the last call.</summary>
    public long TakeProcessorTime()
    {
        long now = Volatile.Read(ref _workerTime), used = now - _workerCharged;
        _workerCharged = now;
        return used;
    }

    // ---- the virtual processor's thread ---------------------------------------------------

    private void Worker()
    {
        try
        {
            var vcpu = _hyp.CreateProcessor(_number, _ipa + DoorbellOff);
            ulong Kv = _kv;
            // TCR: T0SZ 16 and T1SZ 16 (48-bit VAs), 4 KiB granules, walks inner shareable
            // write-back, IPS 36 bits, TBI0 (the guest's EL0 addresses have tags, as kwemu's do).
            const ulong Tcr = 16 | 1UL << 8 | 1UL << 10 | 3UL << 12 | 16UL << 16 | 1UL << 24 | 1UL << 26 | 3UL << 28 | 2UL << 30 | 1UL << 32 | 1UL << 37;
            // SCTLR: RES1 bits, M, C, I, DZE (DC ZVA at EL0), UCT (CTR_EL0 at EL0). UCI: IC IVAU
            // and DC by VA run at EL0 (the processor's own, broadcast to the others; kwemu checks its blocks, Kwemu); nTWI/nTWE clear: WFI and WFE trap.
            const ulong Sctlr = 0x30d00800UL | 1 | 4 | 1UL << 12 | 1UL << 14 | 1UL << 15 | 1UL << 26;
            vcpu.SetSys(SysReg.Mair, 0xff);
            vcpu.SetSys(SysReg.Tcr, Tcr);
            vcpu.SetSys(SysReg.Ttbr0, 0); // each run's address space sets it (TakeSpace)
            vcpu.SetSys(SysReg.Ttbr1, _ipa + El1L0Off);
            vcpu.SetSys(SysReg.Vbar, Kv + StubOff);
            vcpu.SetSys(SysReg.Cpacr, 3UL << 20);
            vcpu.SetSys(SysReg.TpidrEl1, Kv + ControlOff);
            vcpu.SetSys(SysReg.SpEl1, Kv + ControlOff + 0x4000);
            // CNTKCTL_EL1 0: EL0's reads of the counters trap (kwemu answers them, as the guest expects).
            vcpu.SetSys(SysReg.Cntkctl, 0);
            Volatile.Write(ref _vcpu, vcpu);
            // The processor reaches the stub's probe: at its IPA with the MMU off, then at its
            // EL1 address with the MMU on (a mistake in EL1's tables would loop in the vectors).
            vcpu.Probe(_ipa + StubOff + HvStub.Probe, _ipa + DoorbellOff + HvStub.ProbeOffset, "with the MMU off");
            vcpu.SetSys(SysReg.Sctlr, Sctlr);
            vcpu.Probe(Kv + StubOff + HvStub.Probe, Kv + DoorbellOff + HvStub.ProbeOffset, "at EL1's address of the stub");
            vcpu.SetPc(Kv + StubOff + HvStub.Enter, 0x3c5); // EL1h, DAIF masked
        }
        catch (Exception e)
        {
            _workerError = e;
            _done.Set();
            return;
        }
        _done.Set();
        while (true)
        {
            _go.Wait();
            if (_stop) break;
            try
            {
                _vcpu.Run();
                if (_machine.CpuLimit != null) Volatile.Write(ref _workerTime, ThreadTime.Now());
            }
            catch (Exception e)
            {
                _workerError = e;
            }
            _done.Set();
        }
        _vcpu.Destroy();
    }

    /// <summary>A flag that one thread sets and another waits for: spinning a while, then asleep.</summary>
    private sealed class Signal
    {
        private int _flag, _sleeping;
        private readonly ManualResetEventSlim _event = new(false, 0);
        private static readonly long s_spin = Stopwatch.Frequency / 20_000; // 50 µs

        public void Set()
        {
            Interlocked.Exchange(ref _flag, 1);
            if (Volatile.Read(ref _sleeping) != 0) _event.Set();
        }

        public void Wait() => Wait(long.MaxValue);

        /// <summary>Waits for the flag at most timeout (Stopwatch ticks); false when it did not come.</summary>
        public bool Wait(long timeout)
        {
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                if (Volatile.Read(ref _flag) != 0)
                {
                    Volatile.Write(ref _flag, 0);
                    return true;
                }
                long waited = Stopwatch.GetTimestamp() - start;
                if (waited < s_spin)
                {
                    Thread.SpinWait(8);
                    continue;
                }
                if (waited >= timeout) return false;
                _event.Reset();
                Interlocked.Exchange(ref _sleeping, 1);
                if (Volatile.Read(ref _flag) == 0) _event.Wait(timeout == long.MaxValue ? -1 : 100);
                Volatile.Write(ref _sleeping, 0);
            }
        }
    }
}
