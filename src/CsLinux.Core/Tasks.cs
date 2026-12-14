namespace CsLinux;

/// <summary>Unwinds a kernel stack that never runs again.</summary>
internal sealed class StackDropped : Exception
{
    public static readonly StackDropped Instance = new();
}

/// <summary>
/// Runs every kernel task on a thread of its own. The kernel has one CPU and changes tasks only
/// through the <c>wasm_switch_to</c> import, so exactly one of these threads runs kernel code at
/// any time; the others wait on their own semaphore until a switch hands the CPU back to them.
/// </summary>
internal sealed class Tasks(Machine machine)
{
    /// <summary>Stack size of a kernel thread: wasm recursion becomes .NET recursion.</summary>
    private const int ThreadStackSize = 256 << 20;

    private readonly object _lock = new();
    private readonly Dictionary<long, KStack> _parked = [];
    private readonly List<Thread> _threads = [];
    private KStack? _current;
    private long _from;
    private int _count;

    private sealed class KStack(SemaphoreSlim wake)
    {
        public readonly SemaphoreSlim Wake = wake;
        public volatile bool Dropped;
        public Thread? Thread;
    }

    /// <summary>Starts the first kernel stack, running <paramref name="entry"/>.</summary>
    public void Start(Action entry)
    {
        var s = NewStack(entry);
        lock (_lock) _current = s;
        s.Thread!.Start();
    }

    private KStack NewStack(Action entry)
    {
        var s = new KStack(new SemaphoreSlim(0));
        int n = Interlocked.Increment(ref _count);
        s.Thread = new Thread(() => Run(s, entry), ThreadStackSize)
        {
            IsBackground = true,
            Name = "kernel-task-" + n,
        };
        lock (_lock) _threads.Add(s.Thread);
        return s;
    }

    private void Run(KStack s, Action entry)
    {
        try
        {
            entry();
            machine.Fail(new InvalidOperationException("a kernel task returned"));
        }
        catch (StackDropped)
        {
        }
        catch (Exception e)
        {
            machine.Fail(e);
        }
    }

    /// <summary>
    /// Gives the CPU from <paramref name="prev"/> to <paramref name="next"/>; returns, on
    /// <paramref name="prev"/>'s thread, the task that later switches back to it.
    /// </summary>
    public long SwitchTo(LinuxWasm2Cs.Kernel k, long prev, long next, bool isNew, bool prevDead)
    {
        if (machine.Exited) throw StackDropped.Instance;
        KStack self, target;
        KStack? old = null;
        lock (_lock)
        {
            self = _current ?? throw new InvalidOperationException("no current kernel stack");
            if (!prevDead) _parked[prev] = self;
            if (isNew)
            {
                if (_parked.Remove(next, out var o) && o != self) old = o;
                target = NewStack(() =>
                {
                    k.ret_from_fork(prev, next);
                    throw new InvalidOperationException("a task returned from ret_from_fork");
                });
            }
            else if (!_parked.Remove(next, out target!))
            {
                throw new InvalidOperationException($"switch to unknown task 0x{next:x}");
            }
            _from = prev;
            _current = target;
        }
        if (old != null) Drop(old);
        if (isNew) target.Thread!.Start();
        else target.Wake.Release();
        if (prevDead) throw StackDropped.Instance;
        self.Wake.Wait();
        if (self.Dropped || machine.Exited) throw StackDropped.Instance;
        return Volatile.Read(ref _from);
    }

    private static void Drop(KStack s)
    {
        s.Dropped = true;
        s.Wake.Release();
    }

    /// <summary>Unwinds every waiting stack (the machine has ended).</summary>
    public void DropAll()
    {
        List<KStack> all;
        lock (_lock)
        {
            all = [.. _parked.Values];
            _parked.Clear();
        }
        foreach (var s in all) Drop(s);
    }

    /// <summary>Waits until every kernel thread has left kernel code.</summary>
    public bool Join(TimeSpan timeout)
    {
        Thread[] threads;
        lock (_lock) threads = [.. _threads];
        var deadline = DateTime.UtcNow + timeout;
        foreach (var t in threads)
        {
            if (t.ThreadState.HasFlag(ThreadState.Unstarted)) continue;
            var left = deadline - DateTime.UtcNow;
            if (left < TimeSpan.Zero || !t.Join(left)) return false;
        }
        return true;
    }
}
