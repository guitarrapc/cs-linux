namespace CsLinux;

/// <summary>
/// The guest's time and randomness in a deterministic run (<see cref="MachineConfig.Deterministic"/>).
/// Time is virtual: it advances by a fixed step at each clock read the kernel makes, and jumps to
/// the next timer when the guest is idle. A guest that runs the same code reads its clocks at the
/// same points, so it sees the same times, and the kernel preempts and wakes its tasks at the same
/// instructions on every run.
/// </summary>
internal sealed class DeterministicClock(ulong seed, ulong stepNs, DateTimeOffset epoch)
{
    public ulong Seed => seed;
    public ulong StepNs => stepNs;

    private ulong _now;
    private ulong _rng = seed ^ 0x9e3779b97f4a7c15;
    private readonly ulong _epochNs = (ulong)(epoch - DateTimeOffset.UnixEpoch).Ticks * 100;

    /// <summary>Clock reads so far.</summary>
    public long Reads;

    /// <summary>Idles that skipped to a timer, and nanoseconds skipped.</summary>
    public long Skips, SkippedNs;

    /// <summary>Idles that waited for the host (no timer).</summary>
    public long HostWaits;

    /// <summary>FNV-1a hash of every vsock packet and network frame the guest has sent: what it said so far.</summary>
    public ulong SentHash { get; private set; } = 0xcbf29ce484222325;

    /// <summary>Adds a packet the guest sent to <see cref="SentHash"/>.</summary>
    public void Sent(ReadOnlySpan<byte> pkt)
    {
        ulong h = SentHash;
        foreach (byte b in pkt) h = (h ^ b) * 0x100000001b3;
        SentHash = h;
    }

    /// <summary>Nanoseconds of virtual time since boot.</summary>
    public ulong Now => Volatile.Read(ref _now);

    /// <summary>A clock read: time advances by the step, then is read.</summary>
    public ulong Read()
    {
        Reads++;
        return Interlocked.Add(ref _now, stepNs);
    }

    /// <summary>The wall clock for <paramref name="monotonicNs"/>.</summary>
    public ulong Realtime(ulong monotonicNs) => _epochNs + monotonicNs;

    /// <summary>An idle until <paramref name="ns"/>: time jumps there.</summary>
    public void SkipTo(ulong ns)
    {
        ulong now = Now;
        if (ns <= now) return;
        Skips++;
        SkippedNs += (long)(ns - now);
        Volatile.Write(ref _now, ns);
    }

    /// <summary>Random bytes from a seeded splitmix64 stream.</summary>
    public void Fill(Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            ulong z = _rng += 0x9e3779b97f4a7c15;
            z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9;
            z = (z ^ (z >> 27)) * 0x94d049bb133111eb;
            z ^= z >> 31;
            int n = Math.Min(8, dst.Length);
            for (int i = 0; i < n; i++) dst[i] = (byte)(z >> (8 * i));
            dst = dst[n..];
        }
    }
}
