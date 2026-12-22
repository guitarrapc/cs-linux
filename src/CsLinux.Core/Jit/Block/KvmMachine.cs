using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CsLinux.Jit.Block;

/// <summary>
/// Runs a CPU's x64 translated code in a KVM virtual machine (Linux on x64, CSLINUX_BBJIT_KVM=1, one
/// CPU): the latency mode. The machine's processor stays in the machine on a thread of its own and
/// waits for work in a loop at CPL 0; the CPU's thread hands it a run (the state and the code) and
/// waits in turn, through a mailbox in memory both see, so that nothing leaves the machine for a run.
/// The machine's addresses are the process's: its page tables map a page of the process at its own
/// address, filled as the machine's code first touches each (a page fault in the machine is handed
/// to the CPU's thread, which maps the page and the 15 after it). The code itself is the same as
/// outside a machine (the TLB and all), so this is the first step only: the processor's paging in
/// place of the TLB comes next. The two calls translated code makes of managed code (a TLB miss, a
/// helper) are handed to the CPU's thread the same way.
/// </summary>
internal sealed unsafe class KvmMachine : IDisposable
{
    public static readonly bool Requested = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_KVM") is "1" or "2";

    /// <summary>
    /// CSLINUX_BBJIT_KVM=2: guest memory through the machine's paging (the guest region) in place of
    /// the TLB, where the processor has 5-level paging (guest addresses take 48 bits, the process's
    /// own 47 more beside them).
    /// </summary>
    public static readonly bool RegionRequested = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_KVM") == "2";

    /// <summary>Where guest memory starts in the machine (<see cref="StateLayout.VmBase"/>): the 17th of the PML5's entries.</summary>
    public const ulong RegionBase = 1UL << 52;
    private const int RegionSlot = (int)(RegionBase >> 48);

    private const nuint KvmCheckExtension = 0xae03, KvmEnableCap = 0x4068aea3;
    private const uint CapDisableExits = 143, DisablePause = 1 << 2;
    private const nuint KvmGetApiVersion = 0xae00, KvmCreateVm = 0xae01, KvmGetVcpuMmapSize = 0xae04, KvmCreateVcpu = 0xae41,
        KvmSetUserMemoryRegion = 0x4020ae46, KvmRun = 0xae80, KvmGetSregs = 0x8138ae83, KvmSetSregs = 0x4138ae84,
        KvmSetRegs = 0x4090ae82, KvmGetSupportedCpuid = 0xc008ae05, KvmSetCpuid2 = 0x4008ae90, KvmSetXcrs = 0x4188aea7;
    private const uint ExitIo = 2, ExitHlt = 5, ExitShutdown = 8, ExitFailEntry = 9, ExitInternalError = 17;

    // The mailbox (each of the two sides' flags on a cache line of its own).
    // What each hand-over needs sits in the turn's own cache line (one line moves each way); a run's
    // state and code use the call arguments' places.
    private const int MTurn = 0, MKind = 8, MResult = 16, MFn = 24, MA0 = 32, MA1 = 40, MA2 = 48, MEntry = 56,
        MState = MA0, MCode = MA1, MSleeping = 64, MFlush = 72, MVector = 128, MRip = 136, MErr = 144;
    private const long KindFinish = 1, KindCall = 2, KindFault = 3, KindFatal = 4;

    // The machine's own pages: code, mailbox, IDT and GDT in one block, its stack in another.
    private const int OwnSize = 64 << 10, IdtAt = 32 << 10, GdtAt = 40 << 10, MailAt = 48 << 10, StackSize = 1 << 20;
    // Page tables: a pool at guest-physical 1 MiB; the process's memory at 4 GiB and up, 1 GiB a slot.
    private const ulong PoolGpa = 1 << 20, PoolSize = 64 << 20, ChunkBits = 30, FirstChunkGpa = 1UL << 32;
    private const ulong PtePresent = 1, PteWrite = 2;

    /// <summary>Whether guest memory goes through the guest region (<see cref="RegionRequested"/> and 5-level paging).</summary>
    public bool Region { get; private set; }

    /// <summary>The guest region's fault (guest address, write): the host address of the guest page, 0 to have kwemu run the instruction.</summary>
    public Func<ulong, bool, nint>? GuestFault { get; set; }

    /// <summary>Where a fault in the guest region at a code address goes (<see cref="NativeCode.RegionExit"/>).</summary>
    public Func<long, long>? RegionExit { get; set; }

    // The guest region's tables: the PML5 (in region mode), the region's PML4 (0: none yet), the
    // pool's pages free again, the region's pages in use, and the guest pages mapped writable by host page.
    private ulong _pml5;
    private readonly Stack<ulong> _freeTables = new();
    private readonly Dictionary<ulong, List<(Space, ulong)>> _writers = [];
    public long RegionFaults { get; private set; }
    public long RegionExits { get; private set; }
    public long Zaps { get; private set; }

    private readonly int _kvm, _vm, _vcpu;
    private readonly byte* _run;
    private readonly byte* _own, _stack, _pool;
    private readonly long* _mail;
    private ulong _poolUsed;
    private readonly Dictionary<ulong, ulong> _chunks = [];
    /// <summary>The process's address of each slot (<see cref="_chunks"/> the other way), by slot from the first.</summary>
    private readonly Dictionary<ulong, ulong> _chunkHost = [];
    private uint _nextSlot = 1;
    private ulong _nextChunkGpa = FirstChunkGpa;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile string? _dead;
    private readonly delegate*<nint, ulong, int, nint> _miss;
    private readonly delegate*<nint, uint, int, int> _helper;

    public long Faults { get; private set; }
    public long Calls { get; private set; }
    public long Runs { get; private set; }
    public long Misses { get; private set; }
    private bool _noPause;
    public long Wakes { get; private set; }
    public long Halts { get; private set; }
    private long _runTicks, _hostTicks;

    private KvmMachine(int kvm, int vm, int vcpu, byte* run, byte* own, byte* stack, byte* pool,
        delegate*<nint, ulong, int, nint> miss, delegate*<nint, uint, int, int> helper)
    {
        _kvm = kvm;
        _vm = vm;
        _vcpu = vcpu;
        _run = run;
        _own = own;
        _stack = stack;
        _pool = pool;
        _miss = miss;
        _helper = helper;
        _mail = (long*)(own + MailAt);
        _thread = new Thread(Processor) { IsBackground = true, Name = "bbjit kvm" };
    }

    /// <summary>
    /// A machine for one CPU, or null with why not. miss and helper: what the calls run on the CPU's
    /// thread. The entry of the translated code is given later (<see cref="Start"/>), as the arena
    /// is made with this machine's call addresses.
    /// </summary>
    public static KvmMachine? Open(delegate*<nint, ulong, int, nint> miss, delegate*<nint, uint, int, int> helper, out string why)
    {
        why = "";
        if (!OperatingSystem.IsLinux() || !System.Runtime.Intrinsics.X86.X86Base.IsSupported)
        {
            why = "KVM: Linux on x64 only";
            return null;
        }
        int kvm = open("/dev/kvm", 2 | 0x80000);
        if (kvm < 0)
        {
            why = $"KVM: /dev/kvm did not open (errno {Marshal.GetLastPInvokeError()}; the kvm group?)";
            return null;
        }
        if (ioctl(kvm, KvmGetApiVersion, 0) != 12)
        {
            close(kvm);
            why = "KVM: API version not 12";
            return null;
        }
        int vm = ioctl(kvm, KvmCreateVm, 0);
        if (vm < 0)
        {
            close(kvm);
            why = $"KVM: KVM_CREATE_VM failed (errno {Marshal.GetLastPInvokeError()})";
            return null;
        }
        // The processor spins (pause) while the host works; pause-loop exits would hand its core away.
        bool noPause = false;
        if (Environment.GetEnvironmentVariable("CSLINUX_BBJIT_KVM_PAUSE") != "1"
            && (ioctl(vm, KvmCheckExtension, (nint)CapDisableExits) & DisablePause) != 0)
        {
            byte* cap = stackalloc byte[104];
            new Span<byte>(cap, 104).Clear();
            *(uint*)cap = CapDisableExits;
            *(ulong*)(cap + 8) = DisablePause;
            noPause = ioctl(vm, KvmEnableCap, (nint)cap) == 0;
        }
        byte* own = (byte*)Map(OwnSize), stack = (byte*)Map(StackSize), pool = (byte*)Map((nuint)PoolSize);
        int vcpu = ioctl(vm, KvmCreateVcpu, 0);
        int runSize = ioctl(kvm, KvmGetVcpuMmapSize, 0);
        byte* run = vcpu < 0 || runSize <= 0 ? null : (byte*)mmap(null, (nuint)runSize, 3, 1, vcpu, 0);
        if (own == null || stack == null || pool == null || vcpu < 0 || run == null || run == (byte*)-1)
        {
            why = $"KVM: no processor or memory (errno {Marshal.GetLastPInvokeError()})";
            return null;
        }
        var m = new KvmMachine(kvm, vm, vcpu, run, own, stack, pool, miss, helper) { _noPause = noPause };
        if (!m.Setup(out why)) return null;
        return m;
    }

    private static void* Map(nuint size)
    {
        void* p = mmap(null, size, 3, 0x22, -1, 0);
        return p == (void*)-1 ? null : p;
    }

    private long _missCall, _helperCall, _loop;

    /// <summary>Why the guest region is not used though asked for (null: it is, or was not asked for).</summary>
    public string? RegionWhy { get; private set; }

    /// <summary>A page of the pool for a table, zeroed: its guest-physical address (0 if the pool is full).</summary>
    private ulong AllocTable()
    {
        ulong at;
        if (_freeTables.Count > 0) at = _freeTables.Pop();
        else
        {
            if (_poolUsed + 4096 > PoolSize) return 0;
            at = PoolGpa + _poolUsed;
            _poolUsed += 4096;
        }
        new Span<byte>(_pool + (at - PoolGpa), 4096).Clear();
        return at;
    }

    private ulong* Table(ulong entry) => (ulong*)(_pool + ((entry & ~0xfffUL & ((1UL << 52) - 1)) - PoolGpa));

    /// <summary>An address space's tables in the guest region: its PML4 (0: none yet), its table pages, and the guest pages mapped (with their host pages).</summary>
    private sealed class Space
    {
        public ulong Pml4;
        public readonly List<ulong> Tables = [];
        public readonly List<(ulong Vpn, ulong Host)> Mapped = [];
        public long Used;
    }

    private Space _space = new();
    private readonly Dictionary<long, Space> _spaces = [];
    private long _pgd = -1, _switches;
    private const int MaxSpaces = 64;
    public long Kept { get; private set; }
    public long Dropped { get; private set; }

    /// <summary>The guest region's entry of the guest page vpn in the current space (tables made if make), null if none.</summary>
    private ulong* RegionPte(ulong vpn, bool make) => RegionPte(_space, vpn, make);

    private ulong* RegionPte(Space sp, ulong vpn, bool make)
    {
        if (sp.Pml4 == 0)
        {
            if (!make) return null;
            ulong t = AllocTable();
            if (t == 0) return null;
            sp.Tables.Add(t);
            sp.Pml4 = t;
            if (sp == _space) ((ulong*)(_pool + (_pml5 - PoolGpa)))[RegionSlot] = t | PtePresent | PteWrite;
        }
        ulong* table = Table(sp.Pml4);
        ulong va = vpn << 12;
        for (int level = 3; level > 0; level--)
        {
            int i = (int)(va >> (12 + 9 * level) & 511);
            if ((table[i] & PtePresent) == 0)
            {
                if (!make) return null;
                ulong t = AllocTable();
                if (t == 0) return null;
                sp.Tables.Add(t);
                table[i] = t | PtePresent | PteWrite;
            }
            table = Table(table[i]);
        }
        return table + (vpn & 511);
    }

    /// <summary>Maps guest page vpn to the host's page (writable if write) in the guest region: false if it cannot.</summary>
    private bool MapGuest(ulong vpn, ulong host, bool write)
    {
        ulong gpa = Gpa(host);
        if (gpa == 0) return false;
        ulong* pte = RegionPte(vpn, true);
        if (pte == null)
        {
            // The pool is full: every space's tables go, and their pages come again as they are used.
            ZapEvery();
            pte = RegionPte(vpn, true);
            if (pte == null) return false;
        }
        if (*pte == 0) _space.Mapped.Add((vpn, host & ~0xfffUL));
        *pte = gpa | PtePresent | (write ? PteWrite : 0);
        if (write)
        {
            ulong page = host & ~0xfffUL;
            if (!_writers.TryGetValue(page, out var list)) _writers[page] = list = [];
            list.Add((_space, vpn));
        }
        return true;
    }

    /// <summary>The guest region forgets guest page vpn in the current space (a flush of its mapping; other spaces are checked when they come back).</summary>
    public void Unmap(ulong vpn)
    {
        if (!Region) return;
        ulong* pte = RegionPte(vpn, false);
        if (pte == null || *pte == 0) return;
        *pte = 0;
        _mail[MFlush / 8] = 1;
    }

    /// <summary>The guest pages mapped writable to the host's page, in any space, lose their write permission (it now holds translated code).</summary>
    public void Unwrite(ulong host)
    {
        if (!_writers.Remove(host & ~0xfffUL, out var list)) return;
        foreach (var (sp, vpn) in list)
        {
            ulong* pte = RegionPte(sp, vpn, false);
            if (pte != null) *pte &= ~PteWrite;
        }
        _mail[MFlush / 8] = 1;
    }

    /// <summary>
    /// The guest's address space is now pgd's (kw_set_pgd): its tables come back if the region still
    /// has them, each page checked again (keep: the host page the guest's tables now give it, for a
    /// write or a read, 0 if none), so that only what a fresh walk would give stays.
    /// </summary>
    public void Switch(long pgd, Func<ulong, bool, nint> keep)
    {
        if (!Region || pgd == _pgd) return;
        _switches++;
        if (_pgd >= 0 && _space.Pml4 != 0) _spaces[_pgd] = _space;
        _space.Used = _switches;
        _pgd = pgd;
        if (_spaces.Remove(pgd, out var back))
        {
            _space = back;
            if (back.Pml4 != 0) Check(back, keep);
        }
        else
        {
            _space = new Space();
            if (_spaces.Count >= MaxSpaces)
            {
                long oldest = -1, at = long.MaxValue;
                foreach (var (k, sp) in _spaces) if (sp.Used < at) (oldest, at) = (k, sp.Used);
                Free(_spaces[oldest]);
                _spaces.Remove(oldest);
            }
        }
        ((ulong*)(_pool + (_pml5 - PoolGpa)))[RegionSlot] = _space.Pml4 == 0 ? 0 : _space.Pml4 | PtePresent | PteWrite;
        _mail[MFlush / 8] = 1;
    }

    /// <summary>
    /// A space back: each page it maps kept as the guest's tables now give it, read only if only a read
    /// may, else dropped. The region's own tables are gone through in order (keep then walks each
    /// guest leaf table once).
    /// </summary>
    private void Check(Space sp, Func<ulong, bool, nint> keep)
    {
        ulong* pml4 = Table(sp.Pml4);
        for (int i4 = 0; i4 < 512; i4++)
        {
            if ((pml4[i4] & PtePresent) == 0) continue;
            ulong* pdpt = Table(pml4[i4]);
            for (int i3 = 0; i3 < 512; i3++)
            {
                if ((pdpt[i3] & PtePresent) == 0) continue;
                ulong* pd = Table(pdpt[i3]);
                for (int i2 = 0; i2 < 512; i2++)
                {
                    if ((pd[i2] & PtePresent) == 0) continue;
                    ulong* pt = Table(pd[i2]);
                    ulong vpn0 = (ulong)i4 << 27 | (ulong)i3 << 18 | (ulong)i2 << 9;
                    for (int j = 0; j < 512; j++)
                    {
                        ulong e = pt[j];
                        if (e == 0) continue;
                        ulong gpa = e & ~0xfffUL & ((1UL << 52) - 1);
                        ulong host = _chunkHost[(gpa - FirstChunkGpa) >> (int)ChunkBits] + (gpa & ((1UL << (int)ChunkBits) - 1));
                        ulong va = (vpn0 + (ulong)j) << 12;
                        if ((e & PteWrite) != 0 && (ulong)keep(va, true) == host)
                        {
                            Kept++;
                            continue;
                        }
                        if ((ulong)keep(va, false) == host)
                        {
                            Kept++;
                            pt[j] = e & ~PteWrite;
                            continue;
                        }
                        Dropped++;
                        pt[j] = 0;
                    }
                }
            }
        }
    }

    private void Free(Space sp)
    {
        // Its writable pages leave the host pages' lists.
        foreach (var (_, host) in sp.Mapped)
            if (_writers.TryGetValue(host, out var list))
            {
                list.RemoveAll(w => w.Item1 == sp);
                if (list.Count == 0) _writers.Remove(host);
            }
        foreach (ulong t in sp.Tables) _freeTables.Push(t);
        sp.Tables.Clear();
        sp.Mapped.Clear();
        sp.Pml4 = 0;
    }

    /// <summary>Every space forgets its pages (the pool is full).</summary>
    private void ZapEvery()
    {
        foreach (var sp in _spaces.Values) Free(sp);
        _spaces.Clear();
        ZapAll();
    }

    /// <summary>The current space forgets every guest page (a flush of all; other spaces are checked when they come back).</summary>
    public void ZapAll()
    {
        if (!Region || _space.Pml4 == 0) return;
        Zaps++;
        ((ulong*)(_pool + (_pml5 - PoolGpa)))[RegionSlot] = 0;
        Free(_space);
        _mail[MFlush / 8] = 1;
    }

    /// <summary>The machine's address of the call that hands miss (0) or helper (1) to the CPU's thread.</summary>
    public long CallAddress(int fn) => fn == 0 ? _missCall : _helperCall;

    private bool Setup(out string why)
    {
        why = "";
        // The pool's slot: page tables, at guest-physical PoolGpa.
        if (!SetSlot(0, PoolGpa, PoolSize, (ulong)_pool))
        {
            why = $"KVM: KVM_SET_USER_MEMORY_REGION failed (errno {Marshal.GetLastPInvokeError()})";
            return false;
        }
        _poolUsed = 4096; // the PML4
        // The machine's own code.
        var a = new X64();
        ulong mail = (ulong)_mail;
        // The loop: waits for its turn (spinning, then halted: the processor's thread sleeps until woken),
        // runs the entry with the state and the code, hands the pc back.
        int loop = a.NewLabel(), wait = a.NewLabel(), go = a.NewLabel(), sleep = a.NewLabel(), awake = a.NewLabel();
        a.Bind(loop);
        a.MovImm(R.Rcx, mail);
        a.MovImm(R.Rdx, 1 << 20);
        a.Bind(wait);
        a.AluImm(X64.Cmp, new Mem(R.Rcx, MTurn), 1);
        a.J(CC.E, go);
        Pause(a);
        a.AluImm(X64.Sub, R.Rdx, 1);
        a.J(CC.NE, wait);
        a.Bind(sleep);
        a.StoreImm(new Mem(R.Rcx, MSleeping), 1);
        a.Byte(0x0f); a.Byte(0xae); a.Byte(0xf0); // mfence
        a.AluImm(X64.Cmp, new Mem(R.Rcx, MTurn), 1);
        a.J(CC.E, awake);
        a.Byte(0xf4); // hlt: KVM_EXIT_HLT, the processor's thread waits to be woken
        a.Bind(awake);
        a.StoreImm(new Mem(R.Rcx, MSleeping), 0);
        a.Jmp(loop);
        a.Bind(go);
        // Serializing (MOV to CR2): code made or linked since the last run is what runs.
        a.Byte(0x0f); a.Byte(0x20); a.Byte(0xd0); // mov rax, cr2
        a.Byte(0x0f); a.Byte(0x22); a.Byte(0xd0); // mov cr2, rax
        // Entries the host changed since: the machine's TLB flushed (CR3 again).
        int fresh = a.NewLabel();
        a.AluImm(X64.Cmp, new Mem(R.Rcx, MFlush), 0);
        a.J(CC.E, fresh);
        a.StoreImm(new Mem(R.Rcx, MFlush), 0);
        a.Byte(0x0f); a.Byte(0x20); a.Byte(0xd8); // mov rax, cr3
        a.Byte(0x0f); a.Byte(0x22); a.Byte(0xd8); // mov cr3, rax
        a.Bind(fresh);
        a.Load(R.Rdi, new Mem(R.Rcx, MState));
        a.Load(R.Rsi, new Mem(R.Rcx, MCode));
        a.Load(R.R11, new Mem(R.Rcx, MEntry));
        a.CallReg(R.R11);
        a.MovImm(R.Rcx, mail);
        a.Store(new Mem(R.Rcx, MResult), R.Rax);
        a.StoreImm(new Mem(R.Rcx, MKind), (int)KindFinish);
        a.StoreImm(new Mem(R.Rcx, MTurn), 0);
        a.Jmp(loop);
        // The calls: arguments in rdi, rsi, rdx (System V), the result in rax.
        int[] calls = new int[2];
        for (int fn = 0; fn < 2; fn++)
        {
            calls[fn] = a.Length;
            int w = a.NewLabel();
            a.MovImm(R.R11, mail);
            a.Store(new Mem(R.R11, MA0), R.Rdi);
            a.Store(new Mem(R.R11, MA1), R.Rsi);
            a.Store(new Mem(R.R11, MA2), R.Rdx);
            a.StoreImm(new Mem(R.R11, MFn), fn);
            a.StoreImm(new Mem(R.R11, MKind), (int)KindCall);
            a.StoreImm(new Mem(R.R11, MTurn), 0);
            a.Bind(w);
            Pause(a);
            a.AluImm(X64.Cmp, new Mem(R.R11, MTurn), 1);
            a.J(CC.NE, w);
            int same = a.NewLabel();
            a.AluImm(X64.Cmp, new Mem(R.R11, MFlush), 0);
            a.J(CC.E, same);
            a.StoreImm(new Mem(R.R11, MFlush), 0);
            a.Byte(0x0f); a.Byte(0x20); a.Byte(0xd8); // mov rax, cr3
            a.Byte(0x0f); a.Byte(0x22); a.Byte(0xd8); // mov cr3, rax
            a.Bind(same);
            a.Load(R.Rax, new Mem(R.R11, MResult));
            a.Ret();
        }
        // The page fault: CR2 to the CPU's thread, which maps it; then the TLB flushed (CR3 again).
        int pf = a.Length;
        {
            int w = a.NewLabel();
            a.Push(R.Rax);
            a.Push(R.Rcx);
            a.Byte(0x0f); a.Byte(0x20); a.Byte(0xd0); // mov rax, cr2
            a.MovImm(R.Rcx, mail);
            a.Store(new Mem(R.Rcx, MA0), R.Rax);
            a.Load(R.Rax, new Mem(R.Rsp, 24)); // rip (above rcx, rax and the error code)
            a.Store(new Mem(R.Rcx, MRip), R.Rax);
            a.Load(R.Rax, new Mem(R.Rsp, 16)); // the error code
            a.Store(new Mem(R.Rcx, MA1), R.Rax);
            a.StoreImm(new Mem(R.Rcx, MKind), (int)KindFault);
            a.StoreImm(new Mem(R.Rcx, MTurn), 0);
            a.Bind(w);
            Pause(a);
            a.AluImm(X64.Cmp, new Mem(R.Rcx, MTurn), 1);
            a.J(CC.NE, w);
            // A result: where the code goes on instead (the instruction's exit to kwemu).
            int retry = a.NewLabel();
            a.StoreImm(new Mem(R.Rcx, MFlush), 0);
            a.Load(R.Rax, new Mem(R.Rcx, MResult));
            a.Test(R.Rax, R.Rax);
            a.J(CC.E, retry);
            a.Store(new Mem(R.Rsp, 24), R.Rax);
            a.Bind(retry);
            a.Byte(0x0f); a.Byte(0x20); a.Byte(0xd8); // mov rax, cr3
            a.Byte(0x0f); a.Byte(0x22); a.Byte(0xd8); // mov cr3, rax
            a.Pop(R.Rcx);
            a.Pop(R.Rax);
            a.AluImm(X64.Add, R.Rsp, 8);
            a.Byte(0x48); a.Byte(0xcf); // iretq
        }
        // Any other exception: the vector, rip and error code to the CPU's thread, and stop.
        int[] fatal = new int[32];
        for (int v = 0; v < 32; v++)
        {
            fatal[v] = a.Length;
            bool err = v is 8 or 10 or 11 or 12 or 13 or 14 or 17 or 21 or 29 or 30;
            a.MovImm(R.Rcx, mail);
            a.StoreImm(new Mem(R.Rcx, MVector), v);
            a.Load(R.Rax, new Mem(R.Rsp, err ? 8 : 0));
            a.Store(new Mem(R.Rcx, MRip), R.Rax);
            if (err) a.Load(R.Rax, new Mem(R.Rsp, 0)); else a.MovImm(R.Rax, 0);
            a.Store(new Mem(R.Rcx, MErr), R.Rax);
            a.StoreImm(new Mem(R.Rcx, MKind), (int)KindFatal);
            a.StoreImm(new Mem(R.Rcx, MTurn), 0);
            int stop = a.NewLabel();
            a.Bind(stop);
            a.Byte(0xf4);
            a.Jmp(stop);
        }
        a.Resolve();
        if (a.Length > IdtAt)
        {
            why = "KVM: the machine's code does not fit";
            return false;
        }
        a.CopyTo(_own, _own);
        _loop = (long)_own;
        _missCall = (long)_own + calls[0];
        _helperCall = (long)_own + calls[1];
        // IDT: 32 interrupt gates (type 0xe) at CPL 0, selector 8.
        ulong* idt = (ulong*)(_own + IdtAt);
        for (int v = 0; v < 32; v++)
        {
            ulong h = (ulong)_own + (ulong)(v == 14 ? pf : fatal[v]);
            idt[2 * v] = (h & 0xffff) | (8UL << 16) | (0x8eUL << 40) | ((h >> 16 & 0xffff) << 48);
            idt[2 * v + 1] = h >> 32;
        }
        // GDT: null, 64-bit code (8), data (16).
        ulong* gdt = (ulong*)(_own + GdtAt);
        gdt[0] = 0;
        gdt[1] = 0x00af9b000000ffff;
        gdt[2] = 0x00cf93000000ffff;
        // The machine's own pages and stack mapped before it runs (a fault there could not be handled).
        for (ulong p = 0; p < OwnSize; p += 4096) if (!MapPage((ulong)_own + p)) { why = "KVM: map"; return false; }
        for (ulong p = 0; p < StackSize; p += 4096) if (!MapPage((ulong)_stack + p)) { why = "KVM: map"; return false; }
        // The processor: CPUID as KVM supports it, 64-bit mode, paging from the pool's PML4.
        int n = 256;
        byte* cpuid = (byte*)NativeMemory.AllocZeroed((nuint)(8 + 40 * n));
        *(uint*)cpuid = (uint)n;
        bool la57 = false;
        if (ioctl(_kvm, KvmGetSupportedCpuid, (nint)cpuid) == 0)
        {
            for (uint e = 0; e < *(uint*)cpuid; e++)
            {
                byte* entry = cpuid + 8 + 40 * e;
                if (*(uint*)entry == 7 && *(uint*)(entry + 4) == 0) la57 = (*(uint*)(entry + 20) >> 16 & 1) != 0;
            }
            ioctl(_vcpu, KvmSetCpuid2, (nint)cpuid);
        }
        NativeMemory.Free(cpuid);
        if (RegionRequested && !la57) RegionWhy = "no 5-level paging in the machine: guest memory through the TLB";
        if (RegionRequested && la57)
        {
            // 5-level paging: the PML5's first entry the process's PML4, the region's made as faults come.
            _pml5 = AllocTable();
            ((ulong*)(_pool + (_pml5 - PoolGpa)))[0] = PoolGpa | PtePresent | PteWrite;
            Region = true;
        }
        byte* sregs = stackalloc byte[312];
        if (ioctl(_vcpu, KvmGetSregs, (nint)sregs) < 0) { why = "KVM: KVM_GET_SREGS"; return false; }
        Segment(sregs + 0, 8, 11, l: true); // cs
        for (int s = 1; s < 6; s++) Segment(sregs + 24 * s, 16, 3, l: false); // ds es fs gs ss
        *(ulong*)(sregs + 192) = (ulong)_own + GdtAt;
        *(ushort*)(sregs + 200) = 3 * 8 - 1;
        *(ulong*)(sregs + 208) = (ulong)_own + IdtAt;
        *(ushort*)(sregs + 216) = 32 * 16 - 1;
        *(ulong*)(sregs + 224) = 0x80000001 | 0x2 | 0x10 | 0x20 | 0x10000; // PG PE MP ET NE WP
        *(ulong*)(sregs + 240) = Region ? _pml5 : PoolGpa;                     // CR3: the PML5 or the PML4
        *(ulong*)(sregs + 248) = 0x20 | 0x200 | 0x400 | 0x40000 | (Region ? 0x1000UL : 0); // PAE OSFXSR OSXMMEXCPT OSXSAVE (LA57)
        *(ulong*)(sregs + 264) = 0x500;                                        // EFER LME LMA
        if (ioctl(_vcpu, KvmSetSregs, (nint)sregs) < 0) { why = $"KVM: KVM_SET_SREGS (errno {Marshal.GetLastPInvokeError()})"; return false; }
        // XCR0: x87, SSE and AVX state (the host's code uses VEX forms).
        byte* xcrs = stackalloc byte[392];
        new Span<byte>(xcrs, 392).Clear();
        *(uint*)xcrs = 1;
        *(uint*)(xcrs + 8) = 0;
        *(ulong*)(xcrs + 16) = 7;
        ioctl(_vcpu, KvmSetXcrs, (nint)xcrs);
        byte* regs = stackalloc byte[144];
        new Span<byte>(regs, 144).Clear();
        *(ulong*)(regs + 48) = (ulong)_stack + StackSize - 64; // rsp
        *(ulong*)(regs + 128) = (ulong)_loop;                   // rip
        *(ulong*)(regs + 136) = 2;                              // rflags (IF clear)
        if (ioctl(_vcpu, KvmSetRegs, (nint)regs) < 0) { why = "KVM: KVM_SET_REGS"; return false; }
        _thread.Start();
        return true;

        static void Segment(byte* s, ushort selector, byte type, bool l)
        {
            new Span<byte>(s, 24).Clear();
            *(uint*)(s + 8) = 0xffffffff;
            *(ushort*)(s + 12) = selector;
            s[14] = type;
            s[15] = 1;          // present
            s[17] = (byte)(l ? 0 : 1); // db
            s[18] = 1;          // s
            s[19] = (byte)(l ? 1 : 0);
            s[20] = 1;          // g
        }
    }

    private static void Pause(X64 a)
    {
        a.Byte(0xf3);
        a.Byte(0x90);
    }

    private bool SetSlot(uint slot, ulong gpa, ulong size, ulong hva)
    {
        ulong* r = stackalloc ulong[4];
        *(uint*)r = slot;
        *((uint*)r + 1) = 0;
        r[1] = gpa;
        r[2] = size;
        r[3] = hva;
        return ioctl(_vm, KvmSetUserMemoryRegion, (nint)r) == 0;
    }

    /// <summary>The guest-physical address of the process's page at va (its 1 GiB slot made if new), 0 if none.</summary>
    private ulong Gpa(ulong va)
    {
        ulong chunk = va >> (int)ChunkBits;
        if (!_chunks.TryGetValue(chunk, out ulong gpa))
        {
            gpa = _nextChunkGpa;
            if (!SetSlot(_nextSlot, gpa, 1UL << (int)ChunkBits, chunk << (int)ChunkBits)) return 0;
            _nextSlot++;
            _nextChunkGpa += 1UL << (int)ChunkBits;
            _chunks[chunk] = gpa;
            _chunkHost[(gpa - FirstChunkGpa) >> (int)ChunkBits] = chunk << (int)ChunkBits;
        }
        return gpa + (va & ((1UL << (int)ChunkBits) - 1) & ~0xfffUL);
    }

    /// <summary>The page table entry of va's page (its tables made as needed), null if the pool is full.</summary>
    private ulong* Pte(ulong va)
    {
        ulong* table = (ulong*)_pool; // the PML4
        for (int level = 3; level > 0; level--)
        {
            int i = (int)(va >> (12 + 9 * level) & 511);
            if ((table[i] & PtePresent) == 0)
            {
                if (_poolUsed + 4096 > PoolSize) return null;
                ulong at = _poolUsed;
                _poolUsed += 4096;
                table[i] = (PoolGpa + at) | PtePresent | PteWrite;
            }
            table = (ulong*)(_pool + ((table[i] & ~0xfffUL & ((1UL << 52) - 1)) - PoolGpa));
        }
        return table + (va >> 12 & 511);
    }

    /// <summary>Maps the process's page at va at its own address in the machine: false if it has none.</summary>
    private bool MapPage(ulong va)
    {
        if (va >= 1UL << 47) return false;
        byte vec;
        if (mincore((void*)(va & ~0xfffUL), 4096, &vec) != 0) return false;
        ulong* pte = Pte(va);
        if (pte == null) return false;
        if ((*pte & PtePresent) != 0) return true;
        ulong gpa = Gpa(va);
        if (gpa == 0) return false;
        *pte = gpa | PtePresent | PteWrite;
        return true;
    }

    /// <summary>
    /// Runs code (translated code's address) with state from the entry, in the machine: the pc to
    /// go on at, as the entry returns it.
    /// </summary>
    public ulong Run(nint entry, nint state, nint code)
    {
        long* m = _mail;
        long t0 = Stopwatch.GetTimestamp();
        Runs++;
        m[MState / 8] = state;
        m[MCode / 8] = code;
        if (m[MEntry / 8] != entry) m[MEntry / 8] = entry;
        Volatile.Write(ref m[MTurn / 8], 1);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref m[MSleeping / 8]) != 0) { Wakes++; _wake.Set(); }
        while (true)
        {
            int spins = 0;
            while (Volatile.Read(ref m[MTurn / 8]) != 0)
            {
                if (_dead is { } d) throw new InvalidOperationException(d);
                if (++spins > 64) Thread.SpinWait(1);
            }
            long th = m[MKind / 8] == KindFinish ? 0 : Stopwatch.GetTimestamp();
            switch (m[MKind / 8])
            {
                case KindFinish:
                    _runTicks += Stopwatch.GetTimestamp() - t0;
                    return (ulong)m[MResult / 8];
                case KindCall:
                    Calls++;
                    if (m[MFn / 8] == 0) Misses++;
                    m[MResult / 8] = m[MFn / 8] == 0
                        ? _miss((nint)m[MA0 / 8], (ulong)m[MA1 / 8], (int)m[MA2 / 8])
                        : _helper((nint)m[MA0 / 8], (uint)m[MA1 / 8], (int)m[MA2 / 8]);
                    break;
                case KindFault when Region && (ulong)m[MA0 / 8] - RegionBase < (1UL << 48) + 4096:
                {
                    RegionFaults++;
                    ulong va = (ulong)m[MA0 / 8] - RegionBase;
                    bool write = (m[MA1 / 8] & 2) != 0;
                    nint host = GuestFault!(va, write);
                    if (host != 0 && MapGuest(va >> 12, (ulong)host, write))
                    {
                        m[MResult / 8] = 0;
                        break;
                    }
                    long rip = m[MRip / 8], to = RegionExit!(rip);
                    if (to == 0) Fail($"bbjit kvm: guest region fault at {va:x} (rip {rip:x}) outside translated code's accesses");
                    RegionExits++;
                    m[MResult / 8] = to;
                    break;
                }
                case KindFault:
                {
                    Faults++;
                    m[MResult / 8] = 0;
                    ulong va = (ulong)m[MA0 / 8];
                    if (!MapPage(va))
                        Fail($"bbjit kvm: page fault at {va:x} (rip {(ulong)m[MRip / 8]:x}) on a page the process has not mapped");
                    // The pages after it too, as far as the process has them.
                    for (int k = 1; k < 16; k++)
                        if (!MapPage((va & ~0xfffUL) + 4096UL * (ulong)k)) break;
                    break;
                }
                case KindFatal:
                    Fail($"bbjit kvm: exception {m[MVector / 8]} at rip {(ulong)m[MRip / 8]:x} (error {m[MErr / 8]:x})");
                    break;
            }
            _hostTicks += Stopwatch.GetTimestamp() - th;
            Volatile.Write(ref m[MTurn / 8], 1);
        }
    }

    private void Fail(string why)
    {
        _dead = why;
        throw new InvalidOperationException(why);
    }

    /// <summary>The processor's thread: in KVM_RUN while the machine runs; a halt waits to be woken.</summary>
    private void Processor()
    {
        while (_dead == null)
        {
            if (ioctl(_vcpu, KvmRun, 0) < 0)
            {
                int e = Marshal.GetLastPInvokeError();
                if (e == 4 || e == 11) continue; // EINTR, EAGAIN
                _dead = $"bbjit kvm: KVM_RUN failed (errno {e})";
                break;
            }
            uint reason = *(uint*)(_run + 8);
            if (reason == ExitHlt)
            {
                if (Volatile.Read(ref _mail[MTurn / 8]) == 1 && Volatile.Read(ref _mail[MKind / 8]) == KindFatal) break;
                Halts++;
                _wake.WaitOne(100);
                continue;
            }
            _dead = reason switch
            {
                ExitShutdown => "bbjit kvm: the machine shut down (a triple fault)",
                ExitFailEntry => $"bbjit kvm: entry failed ({*(ulong*)(_run + 32):x})",
                ExitInternalError => $"bbjit kvm: internal error ({*(uint*)(_run + 32)})",
                ExitIo => $"bbjit kvm: unexpected port I/O ({*(ushort*)(_run + 34):x})",
                _ => $"bbjit kvm: unexpected exit {reason}",
            };
        }
    }

    public string Stats => $"kvm{(_noPause ? "" : " (pause exits)")}{(Region ? $" region faults {RegionFaults} to kwemu {RegionExits} zaps {Zaps} spaces {_spaces.Count + 1} kept {Kept} dropped {Dropped}" : "")} runs {Runs} faults {Faults} calls {Calls} (misses {Misses}) wakes {Wakes} halts {Halts} slots {_nextSlot - 1} tables {_poolUsed / 4096}"
        + $" run {_runTicks * 1000 / Stopwatch.Frequency} ms (host side {_hostTicks * 1000 / Stopwatch.Frequency} ms)";

    public void Dispose()
    {
        _dead ??= "disposed";
        _wake.Set();
    }

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, nint arg);
    [DllImport("libc", SetLastError = true)] private static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    [DllImport("libc", SetLastError = true)] private static extern int mincore(void* addr, nuint length, byte* vec);
}
