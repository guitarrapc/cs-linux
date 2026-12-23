using System.Runtime.InteropServices;

namespace CsLinux.Jit.Hv;

/// <summary>macOS Hypervisor.framework (Apple silicon): the calls <see cref="Hvf"/> makes.</summary>
internal static unsafe class HvfNative
{
    private const string Lib = "/System/Library/Frameworks/Hypervisor.framework/Hypervisor";

    public const int Success = 0;
    /// <summary>HV_DENIED: the process lacks the com.apple.security.hypervisor entitlement.</summary>
    public const int Denied = unchecked((int)0xfae94007);
    /// <summary>HV_BUSY: the process has a virtual machine already.</summary>
    public const int Busy = unchecked((int)0xfae94002);
    /// <summary>HV_UNSUPPORTED.</summary>
    public const int Unsupported = unchecked((int)0xfae9400f);

    public const ulong MemRead = 1, MemWrite = 2, MemExec = 4;

    // hv_exit_reason_t
    public const uint ExitCanceled = 0, ExitException = 1, ExitVtimerActivated = 2;

    // hv_reg_t
    public const uint RegPc = 31, RegCpsr = 34;


    /// <summary>hv_interrupt_type_t HV_INTERRUPT_TYPE_IRQ.</summary>
    public const uint InterruptIrq = 0;

    [DllImport(Lib)] public static extern int hv_vm_create(void* config);
    [DllImport("libSystem.dylib")] public static extern int usleep(uint usec);
    [DllImport(Lib)] public static extern int hv_vm_destroy();
    [DllImport(Lib)] public static extern int hv_vm_map(void* addr, ulong ipa, nuint size, ulong flags);
    [DllImport(Lib)] public static extern int hv_vm_unmap(ulong ipa, nuint size);
    [DllImport(Lib)] public static extern int hv_vcpu_create(ulong* vcpu, void** exit, void* config);
    [DllImport(Lib)] public static extern int hv_vcpu_destroy(ulong vcpu);
    [DllImport(Lib)] public static extern int hv_vcpu_run(ulong vcpu);
    [DllImport(Lib)] public static extern int hv_vcpu_set_reg(ulong vcpu, uint reg, ulong value);
    [DllImport(Lib)] public static extern int hv_vcpu_set_sys_reg(ulong vcpu, ushort reg, ulong value);
    [DllImport(Lib)] public static extern int hv_vcpu_get_reg(ulong vcpu, uint reg, ulong* value);
    [DllImport(Lib)] public static extern int hv_vcpu_get_sys_reg(ulong vcpu, ushort reg, ulong* value);
    [DllImport(Lib)] public static extern int hv_vcpu_set_pending_interrupt(ulong vcpu, uint type, byte pending);
    [DllImport(Lib)] public static extern int hv_vcpu_set_vtimer_mask(ulong vcpu, byte masked);
    [DllImport(Lib)] public static extern int hv_vcpus_exit(ulong* vcpus, uint count);

    [StructLayout(LayoutKind.Sequential)]
    public struct TimebaseInfo
    {
        public uint Numer, Denom;
    }

    [DllImport("libc")] public static extern int mach_timebase_info(TimebaseInfo* info);
    [DllImport("libc")] public static extern ulong mach_absolute_time();

    public static string Error(int r) => r switch
    {
        Denied => "HV_DENIED (the executable is not signed with the com.apple.security.hypervisor entitlement)",
        Busy => "HV_BUSY (this process runs another virtual machine)",
        Unsupported => "HV_UNSUPPORTED",
        _ => $"0x{r:x8}",
    };

    public static void Check(int r, string what)
    {
        if (r != Success) throw new InvalidOperationException($"hvf: {what} failed: {Error(r)}");
    }
}

/// <summary>The system registers <see cref="HvCpu"/> sets, by hv_sys_reg_t's encoding (op0 &lt;&lt; 14 | op1 &lt;&lt; 11 | CRn &lt;&lt; 7 | CRm &lt;&lt; 3 | op2), which KVM's also is.</summary>
internal static class SysReg
{
    public const ushort Sctlr = 0xc080, Cpacr = 0xc082, Ttbr0 = 0xc100, Ttbr1 = 0xc101, Tcr = 0xc102,
        SpEl1 = 0xe208, Spsr = 0xc200, Elr = 0xc201, Esr = 0xc290, Far = 0xc300, Mair = 0xc510, Vbar = 0xc600, TpidrEl1 = 0xc684, Cntkctl = 0xc708;
}

/// <summary>Hypervisor.framework (macOS on Apple silicon); the executable needs the com.apple.security.hypervisor entitlement.</summary>
internal sealed unsafe class Hvf : Hypervisor
{
    public static readonly Hvf Instance = new();
    private readonly ulong _numer, _denom;

    private Hvf()
    {
        HvfNative.TimebaseInfo tb;
        HvfNative.mach_timebase_info(&tb);
        (_numer, _denom) = (tb.Numer, tb.Denom);
    }

    public override string Name => "hvf";
    public override string Title => "Hypervisor.framework";

    public override HostFeatureLack? TryVm()
    {
        int r;
        try
        {
            r = HvfNative.hv_vm_create(null);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return HostFeatureLack.Unavailable("this macOS has no Hypervisor.framework");
        }
        switch (r)
        {
            case HvfNative.Success:
                HvfNative.hv_vm_destroy();
                return null;
            case HvfNative.Denied:
                return HostFeatureLack.NeedsSetup("the executable is not signed with the com.apple.security.hypervisor entitlement",
                    "codesign --force --sign - --entitlements hypervisor.entitlements <executable>, with cs-linux's src/CsLinux.Cli/hypervisor.entitlements");
            case HvfNative.Busy:
                return HostFeatureLack.NeedsSetup("this process runs another virtual machine", null);
            default:
                return HostFeatureLack.Unavailable($"this Mac makes no virtual machine (hv_vm_create: {HvfNative.Error(r)})");
        }
    }

    public override ulong PageSize => 1 << 14;
    public override bool LeavesByHvc => true;

    public override void CreateVm(byte* mem, ulong size)
    {
        int r = HvfNative.hv_vm_create(null);
        if (r != HvfNative.Success) throw new InvalidOperationException("hvf: hv_vm_create failed: " + HvfNative.Error(r));
        r = HvfNative.hv_vm_map(mem, 0, (nuint)size, HvfNative.MemRead | HvfNative.MemWrite | HvfNative.MemExec);
        if (r != HvfNative.Success)
        {
            HvfNative.hv_vm_destroy();
            throw new InvalidOperationException("hvf: hv_vm_map of the guest's memory failed: " + HvfNative.Error(r));
        }
    }

    public override void DestroyVm(ulong size)
    {
        HvfNative.hv_vm_unmap(0, (nuint)size);
        HvfNative.hv_vm_destroy();
    }

    public override void Map(byte* p, ulong ipa, ulong size) =>
        HvfNative.Check(HvfNative.hv_vm_map(p, ipa, (nuint)size, HvfNative.MemRead | HvfNative.MemWrite | HvfNative.MemExec), "hv_vm_map");

    public override void Unmap(ulong ipa, ulong size) => HvfNative.hv_vm_unmap(ipa, (nuint)size);

    public override void Remapped(byte* p, ulong ipa, ulong size)
    {
        HvfNative.Check(HvfNative.hv_vm_unmap(ipa, (nuint)size), "hv_vm_unmap");
        HvfNative.Check(HvfNative.hv_vm_map(p, ipa, (nuint)size, HvfNative.MemRead | HvfNative.MemWrite | HvfNative.MemExec), "hv_vm_map");
    }

    public override VirtualProcessor CreateProcessor(int index, ulong doorbell) => new Processor();

    public override ulong Timestamp() => HvfNative.mach_absolute_time();
    public override ulong Nanoseconds(ulong ticks) => ticks * _numer / _denom;
    public override ulong Ticks(ulong ns) => ns * _denom / _numer;
    public override ulong CounterTicks(ulong ns) => ns * _denom / _numer;
    public override void SleepMicroseconds(uint us) => HvfNative.usleep(us);

    private sealed class Processor : VirtualProcessor
    {
        private readonly ulong _vcpu;
        private readonly void* _exit;
        private bool _timerMasked;

        public Processor()
        {
            ulong* box = stackalloc ulong[2];
            HvfNative.Check(HvfNative.hv_vcpu_create(box, (void**)(box + 1), null), "hv_vcpu_create");
            _vcpu = box[0];
            _exit = (void*)box[1];
        }

        public override void SetSys(ushort reg, ulong value) =>
            HvfNative.Check(HvfNative.hv_vcpu_set_sys_reg(_vcpu, reg, value), $"hv_vcpu_set_sys_reg 0x{reg:x}");

        public override void SetPc(ulong pc, ulong cpsr)
        {
            HvfNative.Check(HvfNative.hv_vcpu_set_reg(_vcpu, HvfNative.RegPc, pc), "hv_vcpu_set_reg pc");
            HvfNative.Check(HvfNative.hv_vcpu_set_reg(_vcpu, HvfNative.RegCpsr, cpsr), "hv_vcpu_set_reg cpsr");
        }

        public override void Probe(ulong pc, ulong doorbell, string what)
        {
            SetPc(pc, 0x3c5);
            HvfNative.Check(HvfNative.hv_vcpu_run(_vcpu), "hv_vcpu_run");
            uint reason = *(uint*)_exit;
            ulong syndrome = *(ulong*)((byte*)_exit + 8);
            if (reason != HvfNative.ExitException || syndrome >> 26 != 0x16 || (syndrome & 0xffff) != 2)
                throw new InvalidOperationException($"the virtual processor did not reach the stub {what}: syndrome {syndrome:x}, " + Describe(reason));
        }

        public override void Run()
        {
            bool pending = false;
            while (true)
            {
                HvfNative.Check(HvfNative.hv_vcpu_run(_vcpu), "hv_vcpu_run");
                uint reason = *(uint*)_exit;
                if (reason == HvfNative.ExitException)
                {
                    ulong syndrome = *(ulong*)((byte*)_exit + 8);
                    if (syndrome >> 26 == 0x16 && (syndrome & 0xffff) == 0) break;
                    throw new InvalidOperationException($"the virtual machine stopped: syndrome {syndrome:x} (EC {syndrome >> 26:x}), address {*(ulong*)((byte*)_exit + 16):x}, IPA {*(ulong*)((byte*)_exit + 24):x}");
                }
                if (Hung) throw new InvalidOperationException("the virtual processor ran 5 s without leaving the guest: " + Describe(reason));
                if (reason is HvfNative.ExitVtimerActivated or HvfNative.ExitCanceled)
                {
                    // The slice's end: an IRQ makes the stub store the registers and leave.
                    if (reason == HvfNative.ExitVtimerActivated) _timerMasked = true;
                    HvfNative.Check(HvfNative.hv_vcpu_set_pending_interrupt(_vcpu, HvfNative.InterruptIrq, 1), "hv_vcpu_set_pending_interrupt");
                    pending = true;
                    continue;
                }
                throw new InvalidOperationException($"the virtual machine stopped for reason {reason}");
            }
            if (pending) HvfNative.hv_vcpu_set_pending_interrupt(_vcpu, HvfNative.InterruptIrq, 0);
            if (_timerMasked)
            {
                // The stub turned the timer off before it left: it may fire again from the next slice.
                HvfNative.hv_vcpu_set_vtimer_mask(_vcpu, 0);
                _timerMasked = false;
            }
        }

        public override void Kick()
        {
            ulong v = _vcpu;
            HvfNative.hv_vcpus_exit(&v, 1);
        }

        public override bool Cancel()
        {
            Kick();
            return true;
        }

        public override string Describe() => Describe(*(uint*)_exit);

        private string Describe(uint reason)
        {
            ulong R(uint r) { ulong v = 0; HvfNative.hv_vcpu_get_reg(_vcpu, r, &v); return v; }
            ulong S(ushort r) { ulong v = 0; HvfNative.hv_vcpu_get_sys_reg(_vcpu, r, &v); return v; }
            return $"exit reason {reason}, PC {R(HvfNative.RegPc):x}, CPSR {R(HvfNative.RegCpsr):x}, ESR_EL1 {S(SysReg.Esr):x}, FAR_EL1 {S(SysReg.Far):x}, " +
                $"ELR_EL1 {S(SysReg.Elr):x}, SPSR_EL1 {S(SysReg.Spsr):x}, SCTLR {S(SysReg.Sctlr):x}, TCR {S(SysReg.Tcr):x}, TTBR0 {S(SysReg.Ttbr0):x}, TTBR1 {S(SysReg.Ttbr1):x}, " +
                $"VBAR {S(SysReg.Vbar):x}, TPIDR_EL1 {S(SysReg.TpidrEl1):x}, x0 {R(0):x}, x1 {R(1):x}, x2 {R(2):x}";
        }

        public override void Destroy() => HvfNative.hv_vcpu_destroy(_vcpu);
    }
}
