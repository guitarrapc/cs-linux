using System.Runtime.InteropServices;

namespace CsLinux.Jit.Hv;

/// <summary>
/// The host's hypervisor, as <see cref="HvCpu"/> uses it: Hypervisor.framework on macOS on Apple
/// silicon (<see cref="Hvf"/>), KVM on Linux on arm64 (<see cref="Kvm"/>). One virtual machine in the
/// process, with the guest's memory at a low IPA and a region of each CPU's; a virtual processor per CPU.
/// </summary>
internal abstract unsafe class Hypervisor
{
    /// <summary>The name in messages ("hvf", "kvm").</summary>
    public abstract string Name { get; }

    /// <summary>The alignment of the host memory and of the sizes that <see cref="Map"/> takes.</summary>
    public abstract ulong PageSize { get; }

    /// <summary>
    /// How the stub leaves the processor (<see cref="HvStub"/>): with HVC (Hypervisor.framework
    /// gives each one to the process) or, false, with a store to <see cref="HvCpu"/>'s doorbell,
    /// an address of no memory, which KVM gives the process as MMIO (an HVC is KVM's own).
    /// </summary>
    public abstract bool LeavesByHvc { get; }

    /// <summary>
    /// The IPA the guest's memory at mem goes at: 0, or (KVM) below 2 MiB, so that the host address
    /// and the IPA agree mod 2 MiB and huge pages behind the memory become 2 MiB stage-2 blocks.
    /// </summary>
    public virtual ulong MemoryIpa(byte* mem) => 0;

    /// <summary>Makes the virtual machine, with the guest's memory [mem, mem + size) at <see cref="MemoryIpa"/>.</summary>
    public abstract void CreateVm(byte* mem, ulong size);

    /// <summary>Gives back the virtual machine (its memory is size bytes).</summary>
    public abstract void DestroyVm(ulong size);

    /// <summary>Maps host memory [p, p + size) at ipa (size a multiple of <see cref="PageSize"/>).</summary>
    public abstract void Map(byte* p, ulong ipa, ulong size);

    public abstract void Unmap(ulong ipa, ulong size);

    /// <summary>The host memory behind [p, p + size) at ipa was mapped again: the machine sees the new pages.</summary>
    public abstract void Remapped(byte* p, ulong ipa, ulong size);

    /// <summary>Makes CPU <paramref name="index"/>'s virtual processor, on the thread that will run it.</summary>
    public abstract VirtualProcessor CreateProcessor(int index, ulong doorbell);

    /// <summary>A monotonic timestamp, in the units <see cref="Nanoseconds"/> takes.</summary>
    public abstract ulong Timestamp();

    public abstract ulong Nanoseconds(ulong ticks);

    /// <summary>The <see cref="Timestamp"/> ticks in ns nanoseconds.</summary>
    public abstract ulong Ticks(ulong ns);

    /// <summary>
    /// Whether a thread of the machine's ends a run whose slice is over (<see cref="VirtualProcessor.Kick"/>),
    /// in case the virtual timer's exit does not come: KVM's report of the timer's line to the
    /// process (no in-kernel interrupt controller) does not reach it under every nested virtualization.
    /// </summary>
    public virtual bool KicksAtDeadline => false;

    /// <summary>
    /// The shortest slice (ns) a run gets past the kernel's budget, where the kicker ends runs for
    /// interrupts: 0 keeps slices within the budget.
    /// </summary>
    public virtual ulong MinSlice => 0;

    /// <summary>The guest's virtual counter's ticks in ns nanoseconds (a slice's length for the stub's timer).</summary>
    public abstract ulong CounterTicks(ulong ns);

    public abstract void SleepMicroseconds(uint us);

    private static readonly object s_lock = new();
    private static bool s_looked;
    private static Hypervisor? s_host;
    private static HostFeatureLack? s_why;

    /// <summary>What it is to people ("KVM").</summary>
    public abstract string Title { get; }

    /// <summary>Makes a virtual machine with nothing in it and gives it back: why the host refuses one, or null. Not while the process has one.</summary>
    public abstract HostFeatureLack? TryVm();

    /// <summary>The hypervisor of this host (looked for once), or null with why there is none.</summary>
    public static Hypervisor? ForHost(out HostFeatureLack? why)
    {
        lock (s_lock)
        {
            if (!s_looked)
            {
                s_host = Find(out s_why);
                s_looked = true;
            }
            why = s_why;
            return s_host;
        }
    }

    private static Hypervisor? Find(out HostFeatureLack? why)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            {
                why = HostFeatureLack.Unsupported("it needs Apple silicon on macOS (the guest is arm64, and the hypervisor runs its code on the host's processor)");
                return null;
            }
            why = null;
            return Hvf.Instance;
        }
        if (OperatingSystem.IsLinux())
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            {
                why = HostFeatureLack.Unsupported($"it needs an arm64 host; this one is {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()} (the guest is arm64, and KVM runs its code on the host's processor)");
                return null;
            }
            return Kvm.Open(out why);
        }
        why = HostFeatureLack.Unsupported("it needs macOS on Apple silicon or Linux on arm64 with KVM");
        return null;
    }

    /// <summary>Whether this host may have a virtual machine at all (macOS or Linux, on arm64).</summary>
    public static bool MaySupport => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux());
}

/// <summary>A virtual processor of <see cref="Hypervisor"/>'s machine, run by the thread that made it.</summary>
internal abstract unsafe class VirtualProcessor
{
    /// <summary>Set by another thread before <see cref="Cancel"/>: the run is stuck and ends with an error.</summary>
    public volatile bool Hung;

    /// <summary>Sets a system register (hv_sys_reg_t's encoding: op0 &lt;&lt; 14 | op1 &lt;&lt; 11 | CRn &lt;&lt; 7 | CRm &lt;&lt; 3 | op2).</summary>
    public abstract void SetSys(ushort reg, ulong value);

    /// <summary>Sets pc and PSTATE (the processor must not be in a run).</summary>
    public abstract void SetPc(ulong pc, ulong cpsr);

    /// <summary>
    /// Runs the stub's probe at pc (<see cref="HvStub.Probe"/>) with x0 = doorbell (the probe's
    /// address of the doorbell in that view of memory), and checks the processor got there.
    /// </summary>
    public abstract void Probe(ulong pc, ulong doorbell, string what);

    /// <summary>Runs the processor until the stub leaves: the guest took an exception at EL0.</summary>
    public abstract void Run();

    /// <summary>From any thread: an IRQ for the processor, which ends a run of EL0 soon.</summary>
    public abstract void Kick();

    /// <summary>From another thread, with <see cref="Hung"/> set: stops a run; false when the hypervisor cannot.</summary>
    public abstract bool Cancel();

    /// <summary>The processor's state, for an error (on its thread, outside a run).</summary>
    public abstract string Describe();

    public abstract void Destroy();
}
