using System.Diagnostics;
using System.Runtime.CompilerServices;
using CsLinux.Jit.Block;
using Wasm2Cs.Runtime;
using KernelSmp = LinuxWasm2Cs.KernelSmp;

namespace CsLinux;

/// <summary>
/// The CPUs of the SMP kernel (unkernel's <c>CONFIG_SMP</c> build, <see cref="KernelSmp"/>): one
/// instance of the kernel per CPU, each on threads of its own, all on the machine's one shared
/// memory. CPU 0's instance is made with the machine and boots it; the kernel brings up the others
/// itself (<c>wasm_cpu_start</c>), and each enters the kernel with its idle task in a new instance.
/// </summary>
/// <remarks>
/// <para>
/// Each CPU has a word of pending interrupts in the kernel's memory; CPU 0's is wasm_host_irqs,
/// where the host's device interrupts go, atomically. The kernel raises interrupts between CPUs
/// (IPIs) by setting bits in the target's word and notifying it (memory.atomic.notify), and an idle
/// secondary waits on its word in the kernel (memory.atomic.wait32): both are the kernel's own
/// code. CPU 0 idles in the host (poll_oneoff), on the same word (<see cref="Idle"/>), so another
/// CPU's interrupt ends its wait as a host event does.
/// </para>
/// <para>
/// Every CPU switches its tasks on threads of its own (<see cref="Tasks"/>). A task the kernel moves
/// to another CPU starts there on a fresh stack, and its old CPU is told to drop the stack it had
/// (wasm_stack_drop). Device imports are called on CPU 0 only.
/// </para>
/// </remarks>
internal sealed unsafe class SmpCpus(Machine machine, Host host, int count, bool resume)
{
    private const int Enosys = -38;

    private readonly SmpCpu[] _cpus = new SmpCpu[count];
    /// <summary>The block JIT's code changes between CPUs; null without the block JIT.</summary>
    private SharedCode? _shared;
    private long _initFlag;
    private uint _irqWord;
    /// <summary>Host events for CPU 0's idle (console input, a stop): counted, so that one that comes before CPU 0 waits is seen.</summary>
    private int _events;

    public int Count => count;

    /// <summary>Makes CPU 0's instance, which initialises the kernel's memory; returns the address of wasm_host_irqs.</summary>
    public uint Start()
    {
        var cpu0 = _cpus[0] = new SmpCpu(machine, host, this, 0, machine.Tasks);
        var k = cpu0.Instantiate(machine.Memory);
        _initFlag = k.__wasm_init_memory_flag;
        _irqWord = (uint)k.wasm_host_irqs;
        return _irqWord;
    }

    /// <summary>
    /// CPU 0's first task: the kernel's boot, or on a restored machine its resume (kw_resume), which
    /// asks for every other CPU that was online at the snapshot (<see cref="StartCpu"/>).
    /// </summary>
    public void Boot()
    {
        if (resume) _cpus[0].Kernel!.kw_resume();
        else _cpus[0].Kernel!._start();
    }

    public long InitFlag => _initFlag;

    /// <summary>
    /// wasm_cpu_start(cpu, idle): starts a secondary CPU, which enters the kernel with its idle task
    /// in a new instance: kw_secondary_entry to bring it up, or on a restored machine
    /// kw_secondary_resume, which takes up the CPU the saved memory already has online (unkernel
    /// parking.md, SMP).
    /// </summary>
    public int StartCpu(int cpu, long idle)
    {
        if (cpu < 1 || cpu >= count || machine.Exited) return Enosys;
        SmpCpu c;
        lock (_cpus)
        {
            if (_cpus[cpu] != null) return Enosys;
            c = _cpus[cpu] = new SmpCpu(machine, host, this, cpu, new Tasks(machine, cpu));
        }
        machine.DetSmp?.Add(cpu);
        c.Tasks.Start(() =>
        {
            machine.DetSmp?.Enter(cpu);
            // The start function initialises the memory's data again unless the flag says it is done.
            if (*(int*)(machine.Memory.Base + (ulong)_initFlag) != 2)
                throw new InvalidOperationException($"CPU {cpu}: the kernel's data-segment flag is not 2: a new instance would initialise the memory again");
            var k = c.Instantiate(machine.Memory);
            if (_hv) c.InstallHv(_shared);
            else if (_direct) c.InstallDirect(_cpus[0].Direct, _shared);
            else if (_shared != null) c.InstallBlocks(_shared);
            c.KeepCounterInStep();
            c.LimitTime();
            if (machine.Exited) throw StackDropped.Instance;
            if (resume) k.kw_secondary_resume(idle);
            else k.kw_secondary_entry(idle);
            throw new InvalidOperationException($"CPU {cpu}: the kernel's entry returned");
        });
        return 0;
    }

    /// <summary>A token for <see cref="Idle"/>: taken before CPU 0 looks for ready events, so that one that comes after is not missed.</summary>
    public int IdleToken() => Volatile.Read(ref _events);

    /// <summary>
    /// CPU 0's idle: waits until its word of pending interrupts is set or notified (a device, another
    /// CPU), a host event comes (<see cref="WakeCpu0"/>), or <paramref name="timeoutNs"/> (negative: none) passes.
    /// </summary>
    public void Idle(int token, long timeoutNs)
    {
        int* word = (int*)(machine.Memory.Base + _irqWord);
        Atomics.WaitWhile(machine.Memory, (byte*)word,
            () => Volatile.Read(ref *word) == 0 && Volatile.Read(ref _events) == token && !machine.Exited, timeoutNs);
    }

    /// <summary>Ends CPU 0's wait, wherever it waits: its idle, or a wait in the kernel on its word.</summary>
    public void WakeCpu0()
    {
        Interlocked.Increment(ref _events);
        if (_irqWord != 0) Atomics.Notify(machine.Memory, machine.Memory.Base + _irqWord, uint.MaxValue);
    }

    /// <summary>
    /// Puts the block JIT in CPU <paramref name="cpu"/>'s instance (0, once the memory has its size),
    /// and in each CPU started from now on.
    /// </summary>
    public void InstallBlocks(int cpu)
    {
        _shared ??= new SharedCode();
        // (There already if direct execution was to have it and could not start.)
        if (_cpus[cpu].Blocks == null) _cpus[cpu].InstallBlocks(_shared);
    }

    /// <summary>Puts the stop of a machine's processor time limit, if it has one, before CPU 0's engine; the other CPUs' as they start.</summary>
    public void LimitCpu0() => _cpus[0].LimitTime();

    /// <summary>As <see cref="SmpCpu.KeepCounterInStep"/>, for CPU 0; the others' as they start.</summary>
    public void KeepCounter0InStep() => _cpus[0].KeepCounterInStep();

    /// <summary>The most instructions any CPU had counted when it last ran user code.</summary>
    internal readonly StrongBox<ulong> Counted = new();

    private bool _hv;

    /// <summary>
    /// Puts a virtual processor of Hypervisor.framework in CPU <paramref name="cpu"/>'s instance (0,
    /// once the memory has its size), and in each CPU started from now on; false if CPU 0 cannot
    /// have one. A later CPU that cannot runs on the block JIT, <paramref name="blocks"/> or not.
    /// </summary>
    public bool InstallHv(int cpu, bool blocks)
    {
        if (blocks) _shared ??= new SharedCode();
        if (!_cpus[cpu].InstallHv(cpu == 0 ? null : _shared)) return false;
        _hv = true;
        return true;
    }

    private bool _direct;

    /// <summary>
    /// Runs the guest's code of every CPU in host processes (<see cref="Jit.Direct.DirectCpu"/>): CPU 0's from
    /// now on, the others' as they start; false if CPU 0 cannot. CPU 0's then takes the guest's memory.
    /// </summary>
    /// <remarks>With <paramref name="blocks"/> each CPU has a block JIT too, for what is new.</remarks>
    public bool InstallDirect(bool blocks)
    {
        if (blocks) _shared ??= new SharedCode();
        return _direct = _cpus[0].InstallDirect(null, _shared);
    }

    /// <summary>CPU 0's, which has the file of the guest's memory, or null.</summary>
    public Jit.Direct.DirectCpu? Direct => _cpus[0].Direct;

    /// <summary>Those of the CPUs that have started.</summary>
    public IEnumerable<Jit.Direct.DirectCpu> Directs => Started().Select(c => c.Direct).OfType<Jit.Direct.DirectCpu>();

    /// <summary>Ends every CPU's processes, once no CPU runs (<see cref="Join"/>); CPU 0's last: it has the memory's file.</summary>
    public void FreeDirect()
    {
        foreach (var c in Started().Reverse()) c.Direct?.Free();
    }

    /// <summary>Gives back every CPU's virtual processor, once no CPU runs (<see cref="Join"/>).</summary>
    public void FreeHv()
    {
        foreach (var c in Started()) c.FreeHv();
    }

    /// <summary>A CPU's virtual processor, for what concerns the one virtual machine (<see cref="Jit.Hv.HvCpu.Remapped"/>).</summary>
    public Jit.Hv.HvCpu? AnyHv => Started().Select(c => c.Hv).FirstOrDefault(h => h != null);

    /// <summary>The block JIT's work on every CPU, added up.</summary>
    public GuestJitStats BlockStats()
    {
        var all = new GuestJitStats(false, 0, 0, 0, 0, 0, TimeSpan.Zero);
        foreach (var c in Started())
        {
            if (c.Blocks is not { } b) continue;
            var s = b.Stats(true);
            all = new GuestJitStats(true, all.Compiled + s.Compiled, all.Live + s.Live, all.Freed + s.Freed, all.Refused + s.Refused, 0, all.CompileTime + s.CompileTime)
            {
                GuestInstructions = all.GuestInstructions + s.GuestInstructions,
                NativeInstructions = all.NativeInstructions + s.NativeInstructions,
                InterpretedInstructions = all.InterpretedInstructions + s.InterpretedInstructions,
                FirstTierInstructions = all.FirstTierInstructions + s.FirstTierInstructions,
                // The CPUs share one memory for code, unless each has its own.
                CodeBytes = b.OwnCode ? all.CodeBytes + s.CodeBytes : Math.Max(all.CodeBytes, s.CodeBytes),
                Resets = all.Resets + s.Resets,
            };
        }
        return all;
    }

    /// <summary>Gives back every CPU's block JIT memory, once no CPU runs (<see cref="Join"/>).</summary>
    public void FreeBlocks()
    {
        foreach (var c in Started()) c.FreeBlocks();
    }

    private IEnumerable<SmpCpu> Started()
    {
        lock (_cpus) return [.. _cpus.Where(c => c != null)];
    }

    /// <summary>Has every CPU's code trap within its next slice of steps, and ends every wait in the kernel.</summary>
    public void Interrupt()
    {
        foreach (var c in Started()) c.Kernel?.Interrupt();
        Atomics.NotifyAll(machine.Memory);
    }

    /// <summary>Unwinds every waiting stack of the secondary CPUs (CPU 0's are the machine's own <see cref="Tasks"/>).</summary>
    public void DropAll()
    {
        foreach (var c in Started())
        {
            if (c.Number != 0) c.Tasks.DropAll();
        }
        Atomics.NotifyAll(machine.Memory);
    }

    /// <summary>Waits until every secondary CPU's threads have left kernel code.</summary>
    public bool Join(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        foreach (var c in Started())
        {
            if (c.Number == 0) continue;
            // A thread that entered a wait after the last notify is woken again.
            while (!c.Tasks.Join(TimeSpan.FromMilliseconds(50)))
            {
                if (watch.Elapsed > timeout) return false;
                Atomics.NotifyAll(machine.Memory);
            }
        }
        return true;
    }
}

/// <summary>One CPU of the SMP kernel: its instance, its tasks, and what it imports (<see cref="SmpCpus"/>).</summary>
internal sealed partial class SmpCpu(Machine machine, Host host, SmpCpus cpus, int number, Tasks tasks)
    : KernelSmp.IUnkernel, KernelSmp.IWasiSnapshotPreview1
{
    private Action<long, long>? _retFromFork;

    public int Number => number;
    public Tasks Tasks => tasks;
    public KernelSmp? Kernel { get; private set; }
    /// <summary>The block JIT in this CPU's instance (<see cref="GuestJit.BasicBlock"/>), or null.</summary>
    public BlockCpu? Blocks { get; private set; }

    public void InstallBlocks(SharedCode shared) =>
        Blocks = BlockCpu.Install(machine, Kernel!.__indirect_function_table, (int)KernelSmp.KwRunSlot, shared);

    public void FreeBlocks()
    {
        Blocks?.Free();
        Blocks = null;
    }

    /// <summary>This CPU's virtual processor (<see cref="SmpCpus.InstallHv"/>), or null.</summary>
    public Jit.Hv.HvCpu? Hv { get; private set; }

    /// <summary>A virtual processor in this CPU's instance; false if it cannot have one (then the block JIT, given shared).</summary>
    public bool InstallHv(SharedCode? shared)
    {
        Hv = Jit.Hv.HvCpu.Install(machine, Kernel!.__indirect_function_table, (uint)KernelSmp.KwRunSlot, number, smp: true);
        if (Hv != null) return true;
        if (shared != null) InstallBlocks(shared);
        return false;
    }

    /// <summary>What runs this CPU's guest code in host processes, or null.</summary>
    public Jit.Direct.DirectCpu? Direct { get; private set; }

    public bool InstallDirect(Jit.Direct.DirectCpu? first, SharedCode? shared)
    {
        Direct = Jit.Direct.DirectCpu.InstallSmp(machine, Kernel!.__indirect_function_table, (uint)KernelSmp.KwRunSlot, number, first, shared, out var blocks);
        Blocks = blocks;
        return Direct != null;
    }

    private FuncRef? _run;

    /// <summary>
    /// Has no program see CNTVCT_EL0 go back when it moves to another CPU. An emulated CPU's counter is the
    /// instructions it has run, and each runs its own number: so a CPU that is about to run user code takes the
    /// most any has counted. (With a virtual or a host's processor the counter is the host's.)
    /// </summary>
    public unsafe void KeepCounterInStep()
    {
        if (Hv != null || Direct != null) return;
        var table = Kernel!.__indirect_function_table;
        const uint slot = (uint)KernelSmp.KwRunSlot;
        _run = table.Get(slot) as FuncRef ?? throw new InvalidOperationException($"the kernel's table has no kw_run at slot {slot}");
        table.Set(slot, new FuncRef((nint)(delegate*<object, long, long, int>)&RunEntry, this, _run.TypeId, _run.Name));
    }

    private static int RunEntry(object self, long cpu, long regs) => Unsafe.As<SmpCpu>(self).Run((ulong)cpu, regs);

    private unsafe int Run(ulong cpu, long regs)
    {
        const ulong iCount = 32; // struct kw_cpu's icount (unkernel's kw_emu.h)
        if (cpu > machine.Memory.Size - 64) throw new InvalidOperationException($"struct kw_cpu at {cpu:x} is outside the memory");
        ulong* count = (ulong*)(machine.Memory.Base + cpu + iCount);
        ref ulong most = ref cpus.Counted.Value;
        ulong all = Volatile.Read(ref most);
        if (*count < all) *count = all;
        int ev = ((delegate*<object, long, long, int>)_run!.Fn)(_run.Instance, (long)cpu, regs);
        ulong mine = *count;
        for (all = Volatile.Read(ref most); mine > all;)
        {
            ulong was = Interlocked.CompareExchange(ref most, mine, all);
            if (was == all) break;
            all = was;
        }
        return ev;
    }

    /// <summary>With a limit of the machine's processor time: stops this CPU where it would run user code (<see cref="CpuUse"/>).</summary>
    public void LimitTime()
    {
        if (tasks.Use is not { } use) return;
        use.Elsewhere = Hv is { } hv ? hv.TakeProcessorTime : Direct is { } direct ? direct.TakeProcessorTime : null;
        use.HookRun(Kernel!.__indirect_function_table, (uint)KernelSmp.KwRunSlot);
    }

    public void FreeHv()
    {
        Hv?.Free();
        Hv = null;
    }

    public KernelSmp Instantiate(LinearMemory memory)
    {
        var k = new KernelSmp(new KernelSmp.Imports
        {
            Unkernel = this,
            WasiSnapshotPreview1 = this,
            Env_Memory = memory,
        });
        _retFromFork = k.ret_from_fork;
        // A deterministic run lets the next CPU run after each slice of this one's steps.
        if (machine.DetSmp is { } det) k.StepBudget.SliceEnd = det.Slice;
        if (machine.Exited) k.Interrupt();
        Kernel = k;
        return k;
    }

    public long wasm_switch_to(KernelSmp m, long prev, long next, int isNew, int prevDead) =>
        tasks.SwitchTo(_retFromFork!, prev, next, isNew != 0, prevDead != 0);

    public int wasm_cpu_start(KernelSmp m, int cpu, long idle) => cpus.StartCpu(cpu, idle);

    public void wasm_stack_drop(KernelSmp m, long task) => tasks.DropStack(task);

    public long wasm_init_flag(KernelSmp m) => cpus.InitFlag;

    public int wasm_cpu_count(KernelSmp m) => cpus.Count;

    // kwemu's own JIT tier (the region JIT's hooks) stays off here: the block JIT, when on, takes kw_run.
    public int kw_host_jit_caps(KernelSmp m) => 0;

    public void kw_host_jit_free(KernelSmp m, int slot)
    {
    }

    public int kw_host_jit_compile(KernelSmp m, long ptr, long n, int slot, int flags) => -1;
}
