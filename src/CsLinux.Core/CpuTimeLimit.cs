using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Wasm2Cs.Runtime;

namespace CsLinux;

/// <summary>
/// The processor time a machine may use (<see cref="MachineConfig.CpuLimit"/>), as go-linux's
/// Limits.CPUs holds it: what the threads that run the guest used is charged against an allowance of
/// <see cref="Period"/> at most, and a guest that owes time is stopped (<see cref="CpuUse"/>) until
/// that is made up for. It has no lock: every guest CPU asks it before it runs user code.
/// </summary>
internal sealed class CpuTimeLimit
{
    /// <summary>
    /// How long an unused allowance is kept: as Linux's CFS bandwidth control does by default, a guest
    /// that was idle may use at once what the limit gives in 100 ms.
    /// </summary>
    internal static readonly TimeSpan Period = TimeSpan.FromMilliseconds(100);

    private readonly double _cpus;
    private readonly long _start;
    /// <summary>When what was used so far is made up for, in ns since _start: later than now, the guest owes time.</summary>
    private long _paid = -(long)Period.TotalNanoseconds;

    public CpuTimeLimit(double cpus, long start)
    {
        _cpus = cpus;
        _start = start;
    }

    /// <summary>The limit of a machine of this many CPUs; null for one that says nothing about it.</summary>
    public static CpuTimeLimit? For(double? limit, int cpus) => limit is { } l && l < cpus ? new CpuTimeLimit(l, Stopwatch.GetTimestamp()) : null;

    public static void Check(double? limit)
    {
        // (Written so that NaN is refused too.)
        if (limit is { } l && !(l >= Machine.MinCpuLimit && l <= Machine.MaxCpus))
            throw new ArgumentException($"CpuLimit must be {Machine.MinCpuLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)} to {Machine.MaxCpus}");
    }

    /// <summary>
    /// Takes the processor time used (ns) by now (a <see cref="Stopwatch"/> timestamp), and returns how
    /// many ns it takes until nothing is owed if no more is used: 0 when nothing is.
    /// </summary>
    public long Use(long now, long used)
    {
        long at = (long)Stopwatch.GetElapsedTime(_start, now).TotalNanoseconds;
        while (true)
        {
            long paid = Volatile.Read(ref _paid);
            if (used <= 0) return Math.Max(paid - at, 0);
            long next = Math.Max(paid, at - (long)Period.TotalNanoseconds) + (long)Math.Ceiling(used / _cpus);
            if (Interlocked.CompareExchange(ref _paid, next, paid) == paid) return Math.Max(next - at, 0);
        }
    }

    /// <summary>Charges a thread that is no guest CPU's (it translates for one) with what it used.</summary>
    public void Use(long used) => Use(Stopwatch.GetTimestamp(), used);
}

/// <summary>
/// What one guest CPU uses of the machine's processor time, and where it is stopped while the guest
/// owes some. Only the thread that has the CPU (<see cref="Tasks"/>) touches it.
/// </summary>
/// <remarks>
/// <para>
/// A CPU stops where the kernel is about to run user code on it (kw_run, <see cref="HookRun"/>). It
/// holds no lock there, and it goes on taking interrupts: the stop ends for one, kw_run returns without
/// having run anything, and the kernel takes the interrupt and comes back. So other CPUs, which wait for
/// the answers to theirs, are not held up, and neither are the kernel's timers, for which a stop also
/// ends once in a while.
/// </para>
/// <para>
/// A CPU that runs kernel code only (a kernel thread, one interrupt after another) is not held there.
/// After it has used <see cref="CpuTimeLimit.Period"/> so, it stops where it reads the clock
/// (<see cref="LimitKernelCode"/>), for that long at most each time: it may hold a lock there.
/// </para>
/// <para>
/// Every kernel task has a thread of its own, so the time is charged by thread, also when a task gives
/// the CPU to another (<see cref="Leave"/>). An engine that runs the guest's code on other threads or in
/// processes tells what those used (<see cref="Elsewhere"/>).
/// </para>
/// </remarks>
internal sealed unsafe class CpuUse(Machine machine, CpuTimeLimit limit)
{
    /// <summary>
    /// How long a CPU runs between two readings of its thread's time, and so between two stops. go-linux
    /// found that shorter runs waste the limit: macOS slows a thread that runs for 5 ms at a time.
    /// </summary>
    private static readonly TimeSpan s_chargeEvery = TimeSpan.FromMilliseconds(20);

    /// <summary>What kw_run returns when its budget of instructions is used, and for a pending interrupt (unkernel's kw_emu.h).</summary>
    private const int EvBudget = 0, EvInterrupt = 6;

    /// <summary>Where struct kw_cpu has the address of the CPU's word of pending interrupts.</summary>
    private const ulong CpuIrqPending = 16;

    /// <summary>What of the calling thread's time is charged (a thread is one CPU's of one machine).</summary>
    [ThreadStatic]
    private static long t_charged;

    private long _at;
    /// <summary>The time used since the CPU last ran user code.</summary>
    private long _kernel;
    private FuncRef? _run;

    /// <summary>The processor time (ns) that ran this CPU's guest code outside its own thread since the last call, if any does.</summary>
    public Func<long>? Elsewhere;

    /// <summary>Charges what the CPU used, unless it did a moment ago; returns how long (ns) the guest has to stop.</summary>
    private long Charge()
    {
        long now = Stopwatch.GetTimestamp();
        return _at != 0 && Stopwatch.GetElapsedTime(_at, now) < s_chargeEvery ? limit.Use(now, 0) : Charge(now);
    }

    private long Charge(long now)
    {
        // Without the time .NET took to compile this library's own code on the thread (none under
        // NativeAOT): seconds at a machine's start, which a small limit would make up for in minutes.
        long thread = Math.Max(ThreadTime.Now() - (long)JitInfo.GetCompilationTime(currentThread: true).TotalNanoseconds, t_charged);
        long used = thread - t_charged + (Elsewhere?.Invoke() ?? 0);
        t_charged = thread;
        _at = now;
        _kernel += used;
        return limit.Use(now, used);
    }

    /// <summary>The calling thread gives the CPU to another: what it used is charged now, as it may not run again.</summary>
    public void Leave() => Charge(Stopwatch.GetTimestamp());

    /// <summary>
    /// Puts the stop before the kw_run in <paramref name="slot"/> of the kernel instance's table, whichever
    /// engine's that is by now.
    /// </summary>
    public void HookRun(Table table, uint slot)
    {
        _run = table.Get(slot) as FuncRef ?? throw new InvalidOperationException($"the kernel's table has no kw_run at slot {slot}");
        table.Set(slot, new FuncRef((nint)(delegate*<object, long, long, int>)&RunEntry, this, _run.TypeId, _run.Name));
    }

    private static int RunEntry(object self, long cpu, long regs) => System.Runtime.CompilerServices.Unsafe.As<CpuUse>(self).Run((ulong)cpu, regs);

    private int Run(ulong cpu, long regs)
    {
        long wait = Charge();
        if (wait > 0) return Stop(cpu, wait);
        _kernel = 0;
        return ((delegate*<object, long, long, int>)_run!.Fn)(_run.Instance, (long)cpu, regs);
    }

    /// <summary>Waits until an interrupt is pending for the CPU, or for the time given or a period; returns kw_run's event.</summary>
    private int Stop(ulong cpu, long wait)
    {
        byte* memory = machine.Memory.Base;
        ulong size = machine.Memory.Size;
        ulong at = cpu <= size - 64 ? *(ulong*)(memory + cpu + CpuIrqPending) : 0;
        if (at == 0 || at > size - 4 || (at & 3) != 0) throw new InvalidOperationException($"the word of pending interrupts is at {at:x}");
        try
        {
            return machine.WaitForInterrupt((int*)(memory + at), Math.Min(wait, (long)CpuTimeLimit.Period.TotalNanoseconds)) ? EvInterrupt : EvBudget;
        }
        catch (OperationCanceledException)
        {
            throw StackDropped.Instance;
        }
        finally
        {
            if (machine.Exited) throw StackDropped.Instance;
        }
    }

    /// <summary>The kernel reads the clock: stops a CPU that has run kernel code for long while the guest owes time.</summary>
    public void LimitKernelCode()
    {
        long wait = Charge();
        if (wait == 0 || _kernel < (long)CpuTimeLimit.Period.TotalNanoseconds) return;
        var stop = TimeSpan.FromMilliseconds(Math.Clamp(wait / 1e6, 1, CpuTimeLimit.Period.TotalMilliseconds));
        if (machine.Done.WaitHandle.WaitOne(stop)) throw StackDropped.Instance;
    }
}

/// <summary>The processor time of a thread, or of another process.</summary>
internal static unsafe partial class ThreadTime
{
    /// <summary>What the calling thread has used, in ns.</summary>
    /// <remarks>
    /// Windows' GetThreadTimes counts whole ticks of the timer (about 16 ms) for the thread that runs
    /// when one comes. A guest that is stopped again and again wakes at a tick and may stop before the
    /// next, and was charged nothing for it. So the thread's cycles are taken there.
    /// </remarks>
    public static long Now()
    {
        if (!OperatingSystem.IsWindows()) return Clock(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 3 : 16);
        return (long)(Cycles() * CycleTime.Ns);
    }

    /// <summary>The length of a cycle QueryThreadCycleTime counts (Windows), which no call tells: measured once.</summary>
    private static class CycleTime
    {
        public static readonly double Ns = Measure();

        private static double Measure()
        {
            // The thread may lose its processor meanwhile, which makes a cycle look longer: the shortest counts.
            double ns = double.MaxValue;
            for (int i = 0; i < 10; i++)
            {
                long start = Stopwatch.GetTimestamp();
                ulong cycles = Cycles();
                TimeSpan spent;
                do spent = Stopwatch.GetElapsedTime(start);
                while (spent < TimeSpan.FromMilliseconds(0.5));
                ns = Math.Min(ns, spent.TotalNanoseconds / Math.Max(1, Cycles() - cycles));
            }
            return ns;
        }
    }

    private static ulong Cycles()
    {
        ulong cycles;
        if (QueryThreadCycleTime(-2, &cycles) == 0) throw new InvalidOperationException($"the thread's processor time: error {Marshal.GetLastPInvokeError()}");
        return cycles;
    }

    /// <summary>What a process has used, in ns (Linux); 0 once it is gone.</summary>
    public static long OfProcess(int pid)
    {
        Timespec t;
        // The clock id of clock_getcpuclockid(3).
        return clock_gettime(~pid << 3 | 2, &t) == 0 ? t.Seconds * 1_000_000_000 + t.Nanoseconds : 0;
    }

    private static long Clock(int id)
    {
        Timespec t;
        if (clock_gettime(id, &t) != 0) throw new InvalidOperationException($"the thread's processor time: errno {Marshal.GetLastPInvokeError()}");
        return t.Seconds * 1_000_000_000 + t.Nanoseconds;
    }

    private struct Timespec
    {
        public long Seconds, Nanoseconds;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int clock_gettime(int clock, Timespec* time);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int QueryThreadCycleTime(nint thread, ulong* cycles);
}
