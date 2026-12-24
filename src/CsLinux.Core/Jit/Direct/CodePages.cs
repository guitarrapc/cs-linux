using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CsLinux.Jit.Block;

namespace CsLinux.Jit.Direct;

/// <summary>
/// Keeps the guest pages that the block JIT has translated apart from those a host process may write,
/// on a machine of several CPUs that uses both (<see cref="DirectCpu"/>).
/// </summary>
/// <remarks>
/// A CPU's JIT learns of code that another CPU changes from the guest's IC IVAU, which it is told of when a
/// JIT runs it. A process runs it on the host's CPU, and nobody is told. So:
/// <list type="bullet">
/// <item>a page some process has mapped for writing is not translated: the program that has code there goes on in
/// a process (<see cref="Translate"/>);</item>
/// <item>when a process is to have a translated page for writing, every CPU's JIT drops it before it runs
/// guest code again (<see cref="Writable"/>, <see cref="SharedCode"/>);</item>
/// <item>IC IVAU itself always runs in a process, where it reaches every core
/// (<see cref="BlockCpu.WithProcesses"/>), and what the program wrote before, on the JIT, the JITs find by
/// comparing their translations with memory (<see cref="Recheck"/>).</item>
/// </list>
/// </remarks>
internal sealed unsafe class CodePages(SharedCode shared, ulong size) : IDisposable
{
    // Zeroed pages of the host's, touched only as used.
    private int* _writers = (int*)NativeMemory.AllocZeroed((nuint)(size >> 12), 4);
    private int* _translated = (int*)NativeMemory.AllocZeroed((nuint)(size >> 12), 4);

    private readonly Lock _cpusLock = new();
    private DirectCpu[] _cpus = [];

    /// <summary>The CPUs that have started.</summary>
    public DirectCpu[] Cpus => Volatile.Read(ref _cpus);

    /// <summary>Another CPU has started.</summary>
    public void Add(DirectCpu cpu)
    {
        lock (_cpusLock) Volatile.Write(ref _cpus, [.. _cpus, cpu]);
    }

    private long _staleAt;

    /// <summary>Whether to look for pages the processes kept, at most every 5 ms.</summary>
    public bool StaleDue()
    {
        long now = Stopwatch.GetTimestamp(), last = Volatile.Read(ref _staleAt);
        return now - last > Stopwatch.Frequency / 200 && Interlocked.CompareExchange(ref _staleAt, now, last) == last;
    }

    /// <summary>A process is about to have page <paramref name="n"/> for writing (it is stopped until then).</summary>
    public void Writable(ulong n)
    {
        // This before a look at the other, and Translate the other way round: one of the two sees both.
        Interlocked.Increment(ref _writers[n]);
        if (Volatile.Read(ref _translated[n]) != 0 && Interlocked.Exchange(ref _translated[n], 0) != 0) shared.Publish(n << 12, this);
    }

    /// <summary>A stopped process will no longer have page <paramref name="n"/> for writing when it goes on.</summary>
    public void NotWritable(ulong n) => Interlocked.Decrement(ref _writers[n]);

    /// <summary>Whether the JIT may translate code in page <paramref name="n"/>: asked before it reads the code.</summary>
    public bool Translate(ulong n)
    {
        if (Volatile.Read(ref _translated[n]) == 0) Interlocked.Exchange(ref _translated[n], 1);
        return Interlocked.CompareExchange(ref _writers[n], 0, 0) == 0;
    }

    /// <summary>Every CPU's JIT compares its translations with memory before it runs guest code again.</summary>
    public void Recheck() => shared.Publish(SharedCode.All, this);

    public void Dispose()
    {
        NativeMemory.Free(_writers);
        NativeMemory.Free(_translated);
        _writers = _translated = null;
    }
}

/// <summary>
/// Where one address space runs, on all CPUs: on the block JIT while it has time left there, else in
/// processes, and never on both at once. Code that one of its threads wrote on the JIT, and another makes known by
/// an IC IVAU in a process, would otherwise be missed by the JITs (<see cref="CodePages.Recheck"/> comes at the end of a
/// JIT's run).
/// </summary>
internal sealed class JitTime(long left)
{
    /// <summary>In <see cref="Left"/>: it met what only a process can run, and does not go back to the JIT.</summary>
    public const long ForGood = long.MinValue;
    /// <summary>In <see cref="Left"/>: another CPU is in <see cref="ToJit"/>.</summary>
    public const long Undecided = long.MinValue + 1;

    /// <summary>The time left on the JIT, in nanoseconds; 0 or less: it runs in processes.</summary>
    public long Left = left;
    private int _onJit, _inProcesses;

    /// <summary>A run on the JIT begins; false if the address space runs in processes.</summary>
    public bool EnterJit()
    {
        if (Volatile.Read(ref Left) <= 0) return false;
        Interlocked.Increment(ref _onJit);
        if (Volatile.Read(ref Left) > 0) return true;
        LeaveJit();
        return false;
    }

    /// <summary>The run on the JIT is over, and the JITs know what it may have changed.</summary>
    public void LeaveJit() => Interlocked.Decrement(ref _onJit);

    /// <summary>
    /// A run in a process begins, once the runs on the JIT of other CPUs are over (they are short, and no new
    /// one begins); false if the address space has gone back to the JIT, or <paramref name="ended"/>.
    /// </summary>
    public bool EnterProcess(Func<bool> ended)
    {
        Interlocked.Increment(ref _inProcesses);
        for (var wait = new SpinWait(); ; wait.SpinOnce(sleep1Threshold: -1))
        {
            long left = Volatile.Read(ref Left);
            if (left > 0 || ended()) break;
            if (left != Undecided && Volatile.Read(ref _onJit) == 0) return true;
        }
        LeaveProcess();
        return false;
    }

    public void LeaveProcess() => Interlocked.Decrement(ref _inProcesses);

    /// <summary>From a run in a process: the address space goes to the JIT with that much time, unless another CPU runs it in one too.</summary>
    public bool ToJit(long time)
    {
        long had = Volatile.Read(ref Left);
        // This before a look at the others, and EnterProcess the other way round: one of the two sees both.
        if (had > 0 || had == Undecided || Interlocked.CompareExchange(ref Left, Undecided, had) != had) return false;
        bool alone = Volatile.Read(ref _inProcesses) == 1;
        Interlocked.Exchange(ref Left, alone ? time : had);
        return alone;
    }
}

/// <summary>A machine's address spaces, by their page tables.</summary>
internal sealed class JitTimes
{
    private readonly ConcurrentDictionary<ulong, JitTime> _of = new();

    public JitTime Of(ulong pgd, long start) => _of.GetOrAdd(pgd, static (_, s) => new JitTime(s), start);
}
