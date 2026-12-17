using Wasm2Cs.Runtime;

namespace CsLinux;

/// <summary>
/// The CPUs of a deterministic SMP run (<see cref="MachineConfig.Deterministic"/> with
/// <see cref="MachineConfig.Cpus"/> above 1): one CPU runs at a time, and the baton passes from one
/// to the next at points that depend only on what the guest does: every slice of the kernel's steps
/// (<see cref="StepBudget.SliceEnd"/>), a <c>sched_yield</c>, and a wait. The kernel's
/// memory.atomic.wait and notify come here (<see cref="LinearMemory.Scheduler"/>), so a CPU that
/// waits gives the baton on and one that a notify wakes is ready at once, whatever the host's threads
/// do. When every CPU waits, the machine is idle: it takes the host's events
/// (<see cref="Machine.MachineIdle"/>), or time skips to the earliest timeout.
/// </summary>
internal sealed unsafe class DeterministicSmp : IThreadScheduler
{
    private enum State : byte { Absent, Ready, Running, Waiting }

    private readonly Machine _machine;
    private readonly object _lock = new();
    private readonly State[] _state = new State[Machine.MaxCpus];
    private readonly nint[] _address = new nint[Machine.MaxCpus];
    private readonly ulong[] _deadline = new ulong[Machine.MaxCpus];
    private readonly long[] _order = new long[Machine.MaxCpus];
    private readonly int[] _result = new int[Machine.MaxCpus];
    private long _waits;
    private int _turn;
    private bool _stopped, _kicked;

    /// <summary>Baton passes, for the trace.</summary>
    public long Passes;

    public DeterministicSmp(Machine machine)
    {
        _machine = machine;
        _state[0] = State.Running;
    }

    /// <summary>The address of CPU 0's word of pending interrupts, where host events go.</summary>
    public nint IrqWord { get; set; }

    /// <summary>A CPU the kernel starts (on the CPU that has the baton): ready to run.</summary>
    public void Add(int cpu)
    {
        lock (_lock) _state[cpu] = State.Ready;
    }

    /// <summary>The first thread of a started CPU: waits for its turn.</summary>
    public void Enter(int cpu)
    {
        lock (_lock) Await(cpu);
        if (_stopped) throw StackDropped.Instance;
    }

    /// <summary>A point where the running CPU lets the next ready one run.</summary>
    public void Slice()
    {
        int cpu = Tasks.CurrentCpu;
        if (cpu < 0) return;
        lock (_lock)
        {
            if (_stopped) return;
            _state[cpu] = State.Ready;
            Pass(cpu);
            Await(cpu);
        }
    }

    public int Wait(nint address, Func<bool> equal, long timeoutNs)
    {
        int cpu = Tasks.CurrentCpu;
        lock (_lock)
        {
            if (!equal()) return 1;
            if (_stopped || cpu < 0) return 0;
            return Block(cpu, address, timeoutNs);
        }
    }

    /// <summary>CPU 0's idle in the host (poll_oneoff): a wait on its word of pending interrupts.</summary>
    public void CpuIdle(long timeoutNs)
    {
        lock (_lock)
        {
            if (_stopped || Volatile.Read(ref *(int*)IrqWord) != 0) return;
            Block(0, IrqWord, timeoutNs);
        }
    }

    private int Block(int cpu, nint address, long timeoutNs)
    {
        _state[cpu] = State.Waiting;
        _address[cpu] = address;
        _deadline[cpu] = timeoutNs < 0 ? ulong.MaxValue : _machine.MonotonicNs + (ulong)timeoutNs;
        _order[cpu] = _waits++;
        _result[cpu] = 0;
        Pass(cpu);
        Await(cpu);
        return _result[cpu];
    }

    public int Notify(nint address, uint count)
    {
        lock (_lock) return Wake(address, count, 0);
    }

    public int NotifyAll()
    {
        lock (_lock) return Wake(0, uint.MaxValue, 0);
    }

    /// <summary>Makes up to <paramref name="count"/> CPUs waiting on <paramref name="address"/> (0: any) ready, the earliest first.</summary>
    private int Wake(nint address, uint count, int result)
    {
        int n = 0;
        while (n < count)
        {
            int best = -1;
            for (int c = 0; c < _state.Length; c++)
            {
                if (_state[c] == State.Waiting && (address == 0 || _address[c] == address) && (best < 0 || _order[c] < _order[best])) best = c;
            }
            if (best < 0) break;
            _state[best] = State.Ready;
            _result[best] = result;
            n++;
        }
        if (address == 0) Monitor.PulseAll(_lock);
        return n;
    }

    /// <summary>The machine stops: every CPU leaves its wait.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>A host event came (a held item, an interrupt): an idle machine that waits for the host looks again.</summary>
    public void Kick()
    {
        lock (_lock)
        {
            _kicked = true;
            Monitor.PulseAll(_lock);
        }
    }

    private void Await(int cpu)
    {
        while (_turn != cpu && !_stopped) Monitor.Wait(_lock);
        if (!_stopped) _state[cpu] = State.Running;
    }

    /// <summary>Gives the baton to the next ready CPU after <paramref name="cpu"/> (itself last); with none, the machine idles until one is.</summary>
    private void Pass(int cpu)
    {
        int n = _state.Length;
        while (!_stopped && !_machine.Exited)
        {
            for (int i = 1; i <= n; i++)
            {
                int c = (cpu + i) % n;
                if (_state[c] != State.Ready) continue;
                if (c != _turn) Passes++;
                _turn = c;
                Monitor.PulseAll(_lock);
                return;
            }
            ulong deadline = ulong.MaxValue;
            for (int c = 0; c < n; c++)
            {
                if (_state[c] == State.Waiting) deadline = Math.Min(deadline, _deadline[c]);
            }
            if (_machine.MachineIdle(deadline, RealWait))
            {
                // Host events are in CPU 0's word: whoever waits on it wakes.
                Wake(IrqWord, uint.MaxValue, 0);
                continue;
            }
            ulong now = _machine.MonotonicNs;
            for (int c = 0; c < n; c++)
            {
                if (_state[c] == State.Waiting && _deadline[c] <= now)
                {
                    _state[c] = State.Ready;
                    _result[c] = 2;
                }
            }
        }
        _stopped = true;
        Monitor.PulseAll(_lock);
    }

    /// <summary>The idle machine waits for the host (a <see cref="Kick"/>) up to <paramref name="ns"/> (negative: no limit); under the lock.</summary>
    private void RealWait(long ns)
    {
        if (!_kicked && !_stopped && !_machine.Exited)
        {
            if (ns < 0) Monitor.Wait(_lock, 100);
            else Monitor.Wait(_lock, TimeSpan.FromTicks(Math.Max(1, Math.Min(ns / 100, TimeSpan.TicksPerMillisecond * 100))));
        }
        _kicked = false;
    }
}
