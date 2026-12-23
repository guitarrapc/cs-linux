using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CsLinux.Jit.Hv;

/// <summary>
/// KVM (Linux on arm64), by /dev/kvm's ioctls: a virtual machine with no interrupt controller in
/// the kernel (KVM_CAP_ARM_USER_IRQ), whose processors get their IRQ line from KVM_IRQ_LINE. The
/// stub's virtual timer is reported by KVM_RUN (KVM_EXIT_INTR, device_irq_level) and raised as that
/// line, as Hypervisor.framework's vtimer exit is; the stub leaves with a store to the doorbell.
/// A kick (the end of a slice, another CPU's interrupt) is a signal to the processor's thread, which
/// ends KVM_RUN with EINTR: where the guest is at EL0, the process makes the IRQ exception's entry to
/// the stub itself (ELR_EL1, SPSR_EL1, pc at the vector). Under nested virtualization (Apple's vz)
/// neither the timer's report nor KVM_IRQ_LINE's line reached a running guest; the signal does.
/// </summary>
internal sealed unsafe class Kvm : Hypervisor
{
    private const nuint KvmGetApiVersion = 0xae00, KvmCreateVm = 0xae01, KvmCheckExtension = 0xae03, KvmGetVcpuMmapSize = 0xae04,
        KvmCreateVcpu = 0xae41, KvmSetUserMemoryRegion = 0x4020ae46, KvmIrqLine = 0x4008ae61, KvmRun = 0xae80,
        KvmGetOneReg = 0x4010aeab, KvmSetOneReg = 0x4010aeac, KvmArmVcpuInit = 0x4020aeae, KvmArmPreferredTarget = 0x8020aeaf,
        KvmSetSignalMask = 0x4004ae8b;
    private const int CapUserMemory = 3, CapOneReg = 70, CapArmUserIrq = 144;
    private const uint ExitMmio = 6, ExitFailEntry = 9, ExitIntr = 10, ExitSystemEvent = 24;
    private const int EINTR = 4, EAGAIN = 11, ENOENT = 2, EACCES = 13, EPERM = 1;

    // struct kvm_run: exit_reason at 8, the exit's union at 32 (mmio: phys_addr, data[8], len, is_write),
    // and arm64's struct kvm_sync_regs at 304 (device_irq_level; bit 0 the EL1 virtual timer).
    private const int RunImmediateExit = 1, RunExitReason = 8, RunMmioAddr = 32, RunMmioData = 40, RunMmioLen = 48, RunMmioWrite = 52, RunFailReason = 32, RunIrqLevel = 304;

    // KVM_REG_ARM64 | KVM_REG_SIZE_U64, with KVM_REG_ARM_CORE (offsets in struct kvm_regs, in 32-bit words) or KVM_REG_ARM64_SYSREG.
    private const ulong RegCore = 0x6030_0000_0010_0000, RegSys = 0x6030_0000_0013_0000;
    private const ulong CoreX0 = RegCore, CorePc = RegCore | 64, CorePstate = RegCore | 66, CoreSpEl1 = RegCore | 68, CoreElrEl1 = RegCore | 70, CoreSpsrEl1 = RegCore | 72;

    private readonly int _kvm;
    private readonly int _runSize;
    private int _vm = -1;
    private readonly ulong _pageSize = (ulong)Environment.SystemPageSize;
    private readonly List<(uint Slot, ulong Ipa)> _slots = [];
    private uint _nextSlot;
    private ulong _counterHz;

    private Kvm(int kvm, int runSize) => (_kvm, _runSize) = (kvm, runSize);

    /// <summary>Opens /dev/kvm, or says why it cannot.</summary>
    public static Kvm? Open(out HostFeatureLack? why)
    {
        int fd = open("/dev/kvm", O_RDWR | O_CLOEXEC);
        if (fd < 0)
        {
            int e = Marshal.GetLastPInvokeError();
            why = e switch
            {
                ENOENT => HostFeatureLack.NeedsSetup("it needs KVM, and this host has no /dev/kvm",
                    "KVM is not in its kernel, or this is a virtual machine without nested virtualization or a container started without --device /dev/kvm"),
                EACCES or EPERM => HostFeatureLack.NeedsSetup("it needs KVM, and this user may not open /dev/kvm", "add it to the kvm group: sudo usermod -aG kvm $USER, then log in again"),
                _ => HostFeatureLack.NeedsSetup($"it needs KVM, and /dev/kvm did not open (errno {e})", null),
            };
            return null;
        }
        int api = ioctl(fd, KvmGetApiVersion, 0);
        string? missing = api != 12 ? $"KVM API version {api}, not 12"
            : ioctl(fd, KvmCheckExtension, CapUserMemory) <= 0 ? "no KVM_CAP_USER_MEMORY"
            : ioctl(fd, KvmCheckExtension, CapOneReg) <= 0 ? "no KVM_CAP_ONE_REG"
            : ioctl(fd, KvmCheckExtension, CapArmUserIrq) <= 0 ? "no KVM_CAP_ARM_USER_IRQ (Linux 4.13 or later has it)"
            : null;
        int runSize = ioctl(fd, KvmGetVcpuMmapSize, 0);
        if (missing == null && runSize < 4096) missing = "KVM_GET_VCPU_MMAP_SIZE failed";
        if (missing != null)
        {
            close(fd);
            why = HostFeatureLack.Unsupported("this host's KVM cannot run the guest: " + missing);
            return null;
        }
        why = null;
        return new Kvm(fd, runSize);
    }

    private const ulong Huge = 2 << 20;

    public override string Name => "kvm";
    public override string Title => "KVM";

    public override HostFeatureLack? TryVm()
    {
        int vm = ioctl(_kvm, KvmCreateVm, 0);
        if (vm < 0) return HostFeatureLack.NeedsSetup($"KVM makes no virtual machine (KVM_CREATE_VM: errno {Marshal.GetLastPInvokeError()})", null);
        close(vm);
        return null;
    }

    public override ulong PageSize => _pageSize;
    public override bool LeavesByHvc => false;

    public override void CreateVm(byte* mem, ulong size)
    {
        // Type 0: the default IPA size, 40 bits (the machine's addresses are under 36).
        _vm = ioctl(_kvm, KvmCreateVm, 0);
        if (_vm < 0) throw Error("KVM_CREATE_VM");
        AdviseHuge(mem, size);
        (_mem, _memSize) = ((ulong)mem, size);
        try
        {
            Map(mem, MemoryIpa(mem), size);
        }
        catch
        {
            close(_vm);
            _vm = -1;
            throw;
        }
    }

    /// <summary>
    /// The host address's offset in its 2 MiB block. KVM maps a 2 MiB stage-2 block only where the
    /// host address and the IPA agree mod 2 MiB, and the guest's memory is rarely 2 MiB aligned
    /// (it is one mapping among the process's). Page aligned, as the mapping is.
    /// </summary>
    public override ulong MemoryIpa(byte* mem) => (ulong)mem & (Huge - 1);

    public override void DestroyVm(ulong size)
    {
        if (s_trace) ReportHuge(_mem, _memSize);
        // The virtual processors' file descriptors are closed already (Destroy): closing the VM's frees it.
        if (_vm >= 0) close(_vm);
        _vm = -1;
        _slots.Clear();
        _nextSlot = 0;
    }

    /// <summary>
    /// Asks for transparent huge pages behind the guest's memory (MADV_HUGEPAGE), so that KVM maps it
    /// with 2 MiB blocks at stage 2 where the host's THP mode is "madvise" (Ubuntu's default). On a
    /// nested KVM (a Linux VM on an M4 Mac) this halved `dotnet new console`: the guest's 4 KiB pages
    /// over 4 KiB stage-2 pages miss the TLB far more. Only the 2 MiB-aligned part of the range can
    /// have them (<see cref="MemoryIpa"/> gives the IPA the same offset in its block); a range the trim maps again gets ordinary pages. A host without THP ignores it.
    /// </summary>
    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSLINUX_HVF_TRACE") is not (null or "" or "0");
    private ulong _mem, _memSize;

    /// <summary>
    /// For CSLINUX_HVF_TRACE: the mappings (VMAs) of the guest's memory in /proc/self/smaps, its
    /// resident bytes, how many are transparent huge pages, and how many mappings lack the
    /// MADV_HUGEPAGE advice (a mapping made again over part of the memory loses it).
    /// </summary>
    private static void ReportHuge(ulong p, ulong size)
    {
        try
        {
            int vmas = 0, unadvised = 0;
            long rss = 0, huge = 0;
            bool inside = false;
            foreach (string line in File.ReadLines("/proc/self/smaps"))
            {
                int dash = line.IndexOf('-');
                if (dash > 0 && line.IndexOf(' ') > dash && ulong.TryParse(line.AsSpan(0, dash), System.Globalization.NumberStyles.HexNumber, null, out ulong lo)
                    && ulong.TryParse(line.AsSpan(dash + 1, line.IndexOf(' ') - dash - 1), System.Globalization.NumberStyles.HexNumber, null, out ulong hi))
                {
                    inside = lo < p + size && hi > p;
                    if (inside) vmas++;
                    continue;
                }
                if (!inside) continue;
                if (line.StartsWith("Rss:", StringComparison.Ordinal)) rss += Kb(line);
                else if (line.StartsWith("AnonHugePages:", StringComparison.Ordinal)) huge += Kb(line);
                else if (line.StartsWith("VmFlags:", StringComparison.Ordinal) && !line.Contains(" hg", StringComparison.Ordinal)) unadvised++;
            }
            Console.Error.WriteLine($"kvm: guest memory {vmas} mappings ({unadvised} without MADV_HUGEPAGE), resident {rss >> 10} MiB, of it huge pages {huge >> 10} MiB");
        }
        catch (IOException)
        {
        }

        static long Kb(string line) => long.TryParse(line.AsSpan(line.IndexOf(':') + 1).Trim().TrimEnd("kB").Trim(), out long v) ? v : 0;
    }

    private static void AdviseHuge(byte* p, ulong size)
    {
        ulong start = ((ulong)p + Huge - 1) & ~(Huge - 1), end = ((ulong)p + size) & ~(Huge - 1);
        if (end > start) madvise((void*)start, (nuint)(end - start), MADV_HUGEPAGE);
        if (s_trace)
            Console.Error.WriteLine($"kvm: guest memory at {(ulong)p:x}, IPA {(ulong)p & (Huge - 1):x}, MADV_HUGEPAGE on {(end > start ? end - start : 0) >> 20} MiB");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        public uint Slot, Flags;
        public ulong GuestPhysAddr, MemorySize, UserspaceAddr;
    }

    public override void Map(byte* p, ulong ipa, ulong size)
    {
        uint slot;
        lock (_slots)
        {
            slot = _nextSlot++;
            _slots.Add((slot, ipa));
        }
        var r = new MemoryRegion { Slot = slot, GuestPhysAddr = ipa, MemorySize = size, UserspaceAddr = (ulong)p };
        if (ioctl(_vm, KvmSetUserMemoryRegion, (nint)(&r)) < 0) throw Error($"KVM_SET_USER_MEMORY_REGION of {size >> 10} KiB at IPA {ipa:x}");
    }

    public override void Unmap(ulong ipa, ulong size)
    {
        uint slot;
        lock (_slots)
        {
            int i = _slots.FindIndex(s => s.Ipa == ipa);
            if (i < 0) return;
            slot = _slots[i].Slot;
            _slots.RemoveAt(i);
        }
        var r = new MemoryRegion { Slot = slot };
        ioctl(_vm, KvmSetUserMemoryRegion, (nint)(&r));
    }

    /// <summary>Nothing: KVM follows the process's own mappings of a memory slot, new pages included.</summary>
    public override void Remapped(byte* p, ulong ipa, ulong size) { }

    public override VirtualProcessor CreateProcessor(int index, ulong doorbell) => new Processor(this, index, doorbell);

    public override ulong Timestamp() => (ulong)Stopwatch.GetTimestamp();
    public override ulong Nanoseconds(ulong ticks) => (ulong)((UInt128)ticks * 1_000_000_000 / (ulong)Stopwatch.Frequency);
    public override ulong Ticks(ulong ns) => (ulong)((UInt128)ns * (ulong)Stopwatch.Frequency / 1_000_000_000);
    public override bool KicksAtDeadline => true;

    /// <summary>
    /// 1 ms: each slice's end costs an exit (tens of µs under nested virtualization). Measured in a
    /// Linux VM on an M4 Mac: `dotnet new console` 8.3-9.1 s with 200 µs slices, 7.5 s with 1 ms;
    /// 2 ms was no faster and made a loaded guest's sleeps later.
    /// </summary>
    public override ulong MinSlice => 1_000_000;
    public override ulong CounterTicks(ulong ns) => (ulong)((UInt128)ns * Volatile.Read(ref _counterHz) / 1_000_000_000);
    public override void SleepMicroseconds(uint us) => usleep(us);

    private static InvalidOperationException Error(string what) => new($"kvm: {what} failed: errno {Marshal.GetLastPInvokeError()}");

    private sealed class Processor : VirtualProcessor
    {
        private readonly Kvm _kvm;
        private readonly int _index, _fd;
        private readonly byte* _run;
        private readonly ulong _doorbell;
        /// <summary>Whether this processor's IRQ line is up (the timer's), to put down when the stub has left.</summary>
        private int _irq;
        /// <summary>A kick came (<see cref="Kick"/>): the next EINTR at EL0 enters the stub's IRQ vector.</summary>
        private int _kicked;
        private readonly nuint _thread;
        private ulong _vbar;
        private long _injected;

        public Processor(Kvm kvm, int index, ulong doorbell)
        {
            (_kvm, _index, _doorbell) = (kvm, index, doorbell);
            _fd = ioctl(kvm._vm, KvmCreateVcpu, index);
            if (_fd < 0) throw Error($"KVM_CREATE_VCPU {index}");
            _run = (byte*)mmap(null, (nuint)kvm._runSize, PROT_READ | PROT_WRITE, MAP_SHARED, _fd, 0);
            if (_run == (byte*)-1)
            {
                close(_fd);
                throw Error("mmap of struct kvm_run");
            }
            // struct kvm_vcpu_init: the target the host prefers, no features (AArch64 EL1, no PMU, no SVE).
            uint* init = stackalloc uint[8];
            new Span<uint>(init, 8).Clear();
            if (ioctl(kvm._vm, KvmArmPreferredTarget, (nint)init) < 0) throw Error("KVM_ARM_PREFERRED_TARGET");
            for (int i = 1; i < 8; i++) init[i] = 0;
            if (ioctl(_fd, KvmArmVcpuInit, (nint)init) < 0) throw Error("KVM_ARM_VCPU_INIT");
            // The kick's signal: blocked on this thread but in KVM_RUN (KVM_SET_SIGNAL_MASK), so that
            // one sent before a run ends that run at once instead of being lost.
            int sig = KickSignal;
            byte* set = stackalloc byte[128], old = stackalloc byte[128];
            new Span<byte>(set, 128).Clear();
            set[(sig - 1) / 8] |= (byte)(1 << (sig - 1) % 8);
            if (pthread_sigmask(SIG_BLOCK, set, old) != 0) throw Error("pthread_sigmask");
            uint* mask = stackalloc uint[3];
            mask[0] = 8;
            *(ulong*)(mask + 1) = *(ulong*)old & ~(1UL << (sig - 1));
            if (ioctl(_fd, KvmSetSignalMask, (nint)mask) < 0) throw Error("KVM_SET_SIGNAL_MASK");
            _thread = pthread_self();
        }

        private void Set(ulong id, ulong value)
        {
            ulong* reg = stackalloc ulong[2];
            reg[0] = id;
            reg[1] = (ulong)&value;
            if (ioctl(_fd, KvmSetOneReg, (nint)reg) < 0) throw Error($"KVM_SET_ONE_REG {id:x}");
        }

        private ulong Get(ulong id)
        {
            ulong value = 0;
            ulong* reg = stackalloc ulong[2];
            reg[0] = id;
            reg[1] = (ulong)&value;
            return ioctl(_fd, KvmGetOneReg, (nint)reg) < 0 ? ulong.MaxValue : value;
        }

        // SP_EL1 is one of KVM's core registers, not a system register.
        public override void SetSys(ushort reg, ulong value)
        {
            Set(reg == SysReg.SpEl1 ? CoreSpEl1 : RegSys | reg, value);
            if (reg == SysReg.Vbar) _vbar = value;
        }

        public override void SetPc(ulong pc, ulong cpsr)
        {
            Set(CorePc, pc);
            Set(CorePstate, cpsr);
        }

        public override void Probe(ulong pc, ulong doorbell, string what)
        {
            Set(CoreX0, doorbell);
            SetPc(pc, 0x3c5);
            int r = ioctl(_fd, KvmRun, 0);
            uint reason = *(uint*)(_run + RunExitReason);
            ulong addr = *(ulong*)(_run + RunMmioAddr);
            if (r < 0 || reason != ExitMmio || addr != _doorbell + HvStub.ProbeOffset || _run[RunMmioWrite] == 0)
                throw new InvalidOperationException($"the virtual processor did not reach the stub {what}: KVM_RUN {(r < 0 ? $"errno {Marshal.GetLastPInvokeError()}" : "0")}, exit {reason}, address {addr:x}, " + Describe());
            // The probe stores CNTFRQ_EL0: the frequency of the counter the stub's timer counts.
            ulong hz = *(ulong*)(_run + RunMmioData);
            if (hz == 0) throw new InvalidOperationException("kvm: CNTFRQ_EL0 is 0");
            Volatile.Write(ref _kvm._counterHz, hz);
            Complete();
        }

        /// <summary>Finishes the store KVM gave as MMIO without running the guest, so that pc is past it before it is set.</summary>
        private void Complete()
        {
            _run[RunImmediateExit] = 1;
            ioctl(_fd, KvmRun, 0);
            _run[RunImmediateExit] = 0;
        }

        public override void Run()
        {
            while (true)
            {
                int r = ioctl(_fd, KvmRun, 0);
                uint reason = *(uint*)(_run + RunExitReason);
                if (r < 0)
                {
                    int e = Marshal.GetLastPInvokeError();
                    if (e is not (EINTR or EAGAIN)) throw new InvalidOperationException($"kvm: KVM_RUN failed: errno {e}");
                }
                if (Hung) throw new InvalidOperationException("the virtual processor ran 5 s without leaving the guest: " + Describe());
                if (r >= 0 && reason == ExitMmio)
                {
                    ulong addr = *(ulong*)(_run + RunMmioAddr);
                    if (addr == _doorbell && _run[RunMmioWrite] != 0) break;
                    if (addr == _doorbell + HvStub.UnexpectedOffset)
                        throw new InvalidOperationException("the stub took an exception it does not expect, at EL1: " + Describe());
                    throw new InvalidOperationException($"the virtual machine stopped: an access to IPA {addr:x}, of no memory ({*(uint*)(_run + RunMmioLen)} bytes, {(_run[RunMmioWrite] != 0 ? "write" : "read")}), " + Describe());
                }
                if (reason == ExitIntr || r < 0)
                {
                    // KVM_RUN puts the thread's own mask back before it returns: the kick's signal
                    // stays pending, and would end every run after this one at once.
                    TakeKickSignals();
                    // The virtual timer's line came up (the slice's end): an IRQ makes the stub store
                    // the registers and leave. A line that went down needs nothing.
                    if ((*(ulong*)(_run + RunIrqLevel) & 1) != 0 && Volatile.Read(ref _irq) == 0) Line(1);
                    // A kick: at EL0 the IRQ's entry to the stub is made here. At EL1 (in the stub)
                    // the run goes on; the stub leaves soon, or the kicker sends another kick.
                    if (Interlocked.Exchange(ref _kicked, 0) != 0) EnterIrq();
                    continue;
                }
                if (reason == ExitFailEntry)
                    throw new InvalidOperationException($"kvm: the processor did not enter the guest (hardware reason {*(ulong*)(_run + RunFailReason):x})");
                if (reason == ExitSystemEvent) throw new InvalidOperationException("the virtual machine stopped with a system event (PSCI): " + Describe());
                throw new InvalidOperationException($"the virtual machine stopped for exit reason {reason}: " + Describe());
            }
            if (Interlocked.Exchange(ref _irq, 0) != 0) IrqLine(0);
        }

        /// <summary>Takes the pending signals of kicks (a real-time signal queues: every one of them).</summary>
        private static void TakeKickSignals()
        {
            int sig = KickSignal;
            byte* set = stackalloc byte[128];
            new Span<byte>(set, 128).Clear();
            set[(sig - 1) / 8] |= (byte)(1 << (sig - 1) % 8);
            long* zero = stackalloc long[2];
            zero[0] = zero[1] = 0;
            while (sigtimedwait(set, null, zero) == sig) { }
        }

        /// <summary>Where the processor is at EL0, takes it to the stub's vector for an IRQ from EL0, as the processor would.</summary>
        private void EnterIrq()
        {
            ulong pstate = Get(CorePstate);
            if ((pstate & 0xf) != 0 || pstate == ulong.MaxValue) return; // not EL0t
            Set(CoreElrEl1, Get(CorePc));
            Set(CoreSpsrEl1, pstate);
            Set(CorePc, _vbar + 0x480);
            Set(CorePstate, 0x3c5); // EL1h, DAIF masked
            _injected++;
        }

        private void Line(int level)
        {
            if (level != 0) Interlocked.Exchange(ref _irq, 1);
            IrqLine(level);
        }

        private void IrqLine(int level)
        {
            // struct kvm_irq_level: KVM_ARM_IRQ_TYPE_CPU (0) << 28 | vcpu_index << 16 | KVM_ARM_IRQ_CPU_IRQ (0).
            uint* irq = stackalloc uint[2];
            irq[0] = (uint)_index << 16;
            irq[1] = (uint)level;
            if (ioctl(_kvm._vm, KvmIrqLine, (nint)irq) < 0) throw Error("KVM_IRQ_LINE");
        }

        public override void Kick()
        {
            Volatile.Write(ref _kicked, 1);
            pthread_kill(_thread, KickSignal);
        }

        /// <summary>The kick ends the run where it is; the run then sees <see cref="VirtualProcessor.Hung"/>.</summary>
        public override bool Cancel()
        {
            Kick();
            return true;
        }

        public override string Describe() =>
            $"PC {Get(CorePc):x}, PSTATE {Get(CorePstate):x}, ESR_EL1 {Get(RegSys | SysReg.Esr):x}, FAR_EL1 {Get(RegSys | SysReg.Far):x}, " +
            $"ELR_EL1 {Get(CoreElrEl1):x}, SPSR_EL1 {Get(CoreSpsrEl1):x}, SCTLR {Get(RegSys | SysReg.Sctlr):x}, TCR {Get(RegSys | SysReg.Tcr):x}, " +
            $"TTBR0 {Get(RegSys | SysReg.Ttbr0):x}, TTBR1 {Get(RegSys | SysReg.Ttbr1):x}, VBAR {Get(RegSys | SysReg.Vbar):x}, x0 {Get(CoreX0):x}, x1 {Get(CoreX0 | 2):x}, x2 {Get(CoreX0 | 4):x}";

        public override void Destroy()
        {
            munmap(_run, (nuint)_kvm._runSize);
            close(_fd);
        }
    }

    /// <summary>
    /// The signal of kicks (SIGRTMAX - 2, which the .NET runtime does not use), with a handler that is
    /// one RET in a page of its own: the signal is only there to end KVM_RUN, and a handler in managed
    /// code could not run on a thread that the signal finds anywhere.
    /// </summary>
    private static int KickSignal => s_kickSignal.Value;

    private static readonly Lazy<int> s_kickSignal = new(() =>
    {
        int sig = __libc_current_sigrtmax() - 2;
        uint* page = (uint*)mmap(null, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (page == (uint*)-1) throw Error("mmap of the kick handler");
        page[0] = 0xd65f03c0; // ret
        // A fresh anonymous page was never executed: no instruction cache line holds it.
        if (mprotect(page, 4096, PROT_READ | PROT_EXEC) != 0) throw Error("mprotect of the kick handler");
        // struct sigaction (glibc, arm64): handler, sa_mask (128 bytes), sa_flags, sa_restorer.
        byte* act = stackalloc byte[152];
        new Span<byte>(act, 152).Clear();
        *(nint*)act = (nint)page;
        if (sigaction(sig, act, null) != 0) throw Error("sigaction");
        return sig;
    });

    private const int SIG_BLOCK = 0, MAP_PRIVATE = 2, MAP_ANONYMOUS = 0x20, PROT_EXEC = 4;
    [DllImport("libc")] private static extern int __libc_current_sigrtmax();
    [DllImport("libc", SetLastError = true)] private static extern int sigaction(int sig, void* act, void* old);
    [DllImport("libc")] private static extern int pthread_sigmask(int how, void* set, void* old);
    [DllImport("libc")] private static extern nuint pthread_self();
    [DllImport("libc")] private static extern int pthread_kill(nuint thread, int sig);
    [DllImport("libc")] private static extern int sigtimedwait(void* set, void* info, void* timeout);
    [DllImport("libc", SetLastError = true)] private static extern int mprotect(void* addr, nuint length, int prot);
    [DllImport("libc", SetLastError = true)] private static extern int madvise(void* addr, nuint length, int advice);
    private const int MADV_HUGEPAGE = 14;

    private const int O_RDWR = 2, O_CLOEXEC = 0x80000, PROT_READ = 1, PROT_WRITE = 2, MAP_SHARED = 1;

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    // ioctl is variadic; on arm64 Linux (AAPCS64) a variadic argument goes in the same register as a fixed one.
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, nint arg);
    [DllImport("libc", SetLastError = true)] private static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    [DllImport("libc", SetLastError = true)] private static extern int munmap(void* addr, nuint length);
    [DllImport("libc")] private static extern int usleep(uint usec);
}
