using System.Runtime.InteropServices;

namespace CsLinux.Jit.Hvf;

/// <summary>macOS Hypervisor.framework (Apple silicon): the calls <see cref="HvfCpu"/> makes.</summary>
internal static unsafe class Hv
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

    // hv_sys_reg_t: op0 << 14 | op1 << 11 | CRn << 7 | CRm << 3 | op2
    public const ushort Sctlr = 0xc080, Cpacr = 0xc082, Ttbr0 = 0xc100, Ttbr1 = 0xc101, Tcr = 0xc102,
        SpEl1 = 0xe208, Spsr = 0xc200, Elr = 0xc201, Esr = 0xc290, Far = 0xc300, Mair = 0xc510, Vbar = 0xc600, TpidrEl1 = 0xc684, Cntkctl = 0xc708;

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
