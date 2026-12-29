using Wasm2Cs.Runtime;

namespace CsLinux;

/// <summary>Unwinds a kernel stack that never runs again.</summary>
internal sealed class StackDropped : Exception
{
    public static readonly StackDropped Instance = new();
}

/// <summary>
/// Runs every kernel task of one CPU on a thread of its own. A CPU changes tasks only through the
/// <c>wasm_switch_to</c> import, so exactly one of its threads runs kernel code at any time; the
/// others wait on their own semaphore until a switch hands the CPU back to them. The UP kernel has
/// one of these; the SMP kernel one per CPU, each switching the tasks of its own instance.
/// </summary>
/// <remarks>
/// A thread whose task has ended goes back to a pool and runs the next new task: starting a
/// thread takes a few hundred microseconds here, more than the rest of a short process's fork,
/// exec and exit. A spare is started in the background whenever the pool runs out. A switch
/// wakes its target on the switching thread's CPU (<see cref="Affinity"/>).
/// </remarks>
internal sealed class Tasks(Machine machine, int cpu = 0)
{
    /// <summary>Stack size of a kernel thread: wasm recursion becomes .NET recursion.</summary>
    private const int ThreadStackSize = 256 << 20;

    /// <summary>Threads kept waiting for new tasks; more than this many idle ones exit.</summary>
    private const int MaxIdle = 8;

    /// <summary>
    /// How long a thread waits in the pool for a new task before it exits, while more than
    /// <see cref="MinIdle"/> wait (CSLINUX_TASK_IDLE_MS): a burst of forks reuses the threads of
    /// the last one, and a guest that has gone quiet keeps one host thread per task it has.
    /// </summary>
    private static readonly int s_idleExitMs =
        int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_TASK_IDLE_MS"), out int ms) && ms > 0 ? ms : 2000;

    /// <summary>Idle threads that never time out: the next fork takes one without starting a thread.</summary>
    private const int MinIdle = 1;

    /// <summary>What this CPU uses of the machine's processor time; null without a limit.</summary>
    public CpuUse? Use { get; } = machine.CpuLimit is { } limit ? new CpuUse(machine, limit) : null;

    private readonly object _lock = new();
    private readonly Dictionary<long, KStack> _parked = [];
    private readonly List<Thread> _threads = [];
    /// <summary>Idle threads, the most recently used last (taken first); the first wait longest.</summary>
    private readonly List<KStack> _idle = [];
    private KStack? _current;
    private long _from;
    private int _count;
    private bool _closed;
    private bool _spareStarting;

    private sealed class KStack
    {
        public readonly SemaphoreSlim Wake = new(0);
        public volatile bool Dropped;
        public Thread? Thread;

        /// <summary>The thread's id (<see cref="Affinity"/>); whether its switcher has it on its CPU.</summary>
        public int Tid;
        public bool Pinned;

        /// <summary>The task to run when the thread next leaves the pool; null for a spare.</summary>
        public Action? Entry;
    }

    /// <summary>Starts the first kernel stack, running <paramref name="entry"/>.</summary>
    public void Start(Action entry)
    {
        var s = NewStack();
        s.Entry = entry;
        lock (_lock) _current = s;
        s.Thread!.Start();
    }

    private KStack NewStack()
    {
        var s = new KStack();
        int n = Interlocked.Increment(ref _count);
        s.Thread = new Thread(() => Loop(s), ThreadStackSize)
        {
            IsBackground = true,
            Name = cpu == 0 ? "kernel-task-" + n : $"kernel-cpu{cpu}-task-{n}",
        };
        lock (_lock)
        {
            _threads.RemoveAll(t => (t.ThreadState & ThreadState.Stopped) != 0);
            _threads.Add(s.Thread);
        }
        return s;
    }

    /// <summary>The CPU whose kernel code this thread runs, or -1 (not a kernel thread).</summary>
    internal static int CurrentCpu => t_cpu - 1;

    [ThreadStatic]
    private static int t_cpu;

    private void Loop(KStack s)
    {
        t_cpu = cpu + 1;
        s.Tid = Affinity.ThreadId();
        while (true)
        {
            if (s.Entry is { } entry)
            {
                s.Entry = null;
                try
                {
                    entry();
                    machine.Fail(new InvalidOperationException("a kernel task returned"));
                    return;
                }
                catch (StackDropped)
                {
                }
                catch (WasmTrap e) when (e.Message == WasmTrap.Interrupted && machine.Exited)
                {
                    // Stopped by Shutdown's Interrupt.
                }
                catch (Exception e)
                {
                    machine.Fail(e);
                    return;
                }
                Unpin(s);
            }
            lock (_lock)
            {
                if (_closed || machine.Exited || _idle.Count >= MaxIdle) return;
                s.Dropped = false;
                _idle.Add(s);
            }
            while (!s.Wake.Wait(s_idleExitMs))
            {
                lock (_lock)
                {
                    // Not in the pool: taken (or dropped) since the wait timed out, and woken.
                    if (_idle.Count > MinIdle && _idle.Remove(s)) return;
                }
            }
            Unpin(s);
            if (machine.Exited || s.Entry == null) return;
        }
    }

    /// <summary>A thread for a new task: an idle one if any (true), else a new one to start.</summary>
    private bool Take(Action entry, out KStack s)
    {
        bool pooled = _idle.Count > 0;
        if (pooled)
        {
            s = _idle[^1];
            _idle.RemoveAt(_idle.Count - 1);
        }
        else
        {
            s = NewStack();
        }
        s.Entry = entry;
        if (_idle.Count == 0 && !_spareStarting && !_closed)
        {
            // Thread.Start waits for the thread to come up: do that off the switching path.
            _spareStarting = true;
            var spare = NewStack();
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                spare.Thread!.Start();
                lock (_lock) _spareStarting = false;
            }, null);
        }
        return pooled;
    }

    /// <summary>
    /// Gives the CPU from <paramref name="prev"/> to <paramref name="next"/>; returns, on
    /// <paramref name="prev"/>'s thread, the task that later switches back to it.
    /// </summary>
    public long SwitchTo(Action<long, long> retFromFork, long prev, long next, bool isNew, bool prevDead)
    {
        if (machine.Exited) throw StackDropped.Instance;
        Use?.Leave();
        KStack self, target;
        KStack? old = null;
        bool start = false;
        lock (_lock)
        {
            self = _current ?? throw new InvalidOperationException("no current kernel stack");
            if (!prevDead) _parked[prev] = self;
            if (isNew)
            {
                if (_parked.Remove(next, out var o) && o != self) old = o;
                start = !Take(() =>
                {
                    retFromFork(prev, next);
                    throw new InvalidOperationException("a task returned from ret_from_fork");
                }, out target);
            }
            else if (!_parked.Remove(next, out target!))
            {
                throw new InvalidOperationException($"switch to unknown task 0x{next:x}");
            }
            _from = prev;
            _current = target;
        }
        if (old != null) Drop(old);
        if (start)
        {
            target.Thread!.Start();
        }
        else
        {
            if (Affinity.Enabled) target.Pinned = Affinity.Follow(target.Tid);
            target.Wake.Release();
        }
        if (prevDead) throw StackDropped.Instance;
        self.Wake.Wait();
        Unpin(self);
        if (self.Dropped || machine.Exited) throw StackDropped.Instance;
        return Volatile.Read(ref _from);
    }

    /// <summary>
    /// wasm_stack_drop (SMP): <paramref name="task"/> started on a fresh stack on another CPU, so
    /// its stack here never runs again; it unwinds.
    /// </summary>
    public void DropStack(long task)
    {
        KStack? s;
        lock (_lock)
        {
            if (!_parked.Remove(task, out s)) return;
        }
        Drop(s);
    }

    private static void Unpin(KStack s)
    {
        if (!s.Pinned) return;
        s.Pinned = false;
        Affinity.Release();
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
            _closed = true;
            all = [.. _parked.Values, .. _idle];
            _parked.Clear();
            _idle.Clear();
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
