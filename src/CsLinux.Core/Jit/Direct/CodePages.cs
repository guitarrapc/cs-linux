using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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

/// <summary>The time each address space (by its page table) has left on the block JIT, in nanoseconds; 0: it runs in processes.</summary>
internal sealed class JitTimes
{
    private readonly ConcurrentDictionary<ulong, StrongBox<long>> _left = new();

    public StrongBox<long> Of(ulong pgd, long start) => _left.GetOrAdd(pgd, static (_, s) => new StrongBox<long>(s), start);
}
