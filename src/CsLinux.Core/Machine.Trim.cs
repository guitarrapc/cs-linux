namespace CsLinux;

/// <summary>What <see cref="Machine.TrimMemoryAsync"/> gave back.</summary>
/// <param name="FreeBytes">Bytes of guest memory the kernel held free at the trim's point.</param>
/// <param name="DiscardedBytes">Bytes of the host's memory given back to the operating system for them (whole host pages only).</param>
public readonly record struct MemoryTrim(long FreeBytes, long DiscardedBytes);

/// <summary>Counters of the trims a machine has made (<see cref="Machine.TrimStatistics"/>).</summary>
/// <param name="Trims">Trims that reached their point.</param>
/// <param name="DiscardedBytes">Bytes of host memory they gave back in all.</param>
public readonly record struct MemoryTrimStatistics(long Trims, long DiscardedBytes);

public sealed partial class Machine
{
    private TaskCompletionSource<MemoryTrim>? _trimRequest;
    private long _trims, _trimmedBytes;
    private Timer? _trimTimer;
    private int _trimRunning;

    /// <summary>What the trims of this machine have given back so far.</summary>
    public MemoryTrimStatistics TrimStatistics => new(Interlocked.Read(ref _trims), Interlocked.Read(ref _trimmedBytes));

    /// <summary>
    /// Gives the host memory behind the guest's free pages back to the operating system. The host
    /// process takes a page of the guest's memory the first time the guest touches it and keeps it
    /// after the guest frees it (a deleted file of a tmpfs, a program that ended), so without trims
    /// it grows towards the guest's whole memory. A trim brings every task to rest, as a snapshot
    /// does (a pause of a few milliseconds, and a program may see one system call that cannot be
    /// restarted fail with EINTR), and at that point, where the kernel's page allocator lists every
    /// free page, gives the host pages behind them back; they read as zeros, which nothing in the
    /// kernel expects otherwise, and take memory again when the guest next uses them. The guest's
    /// file cache stays. Works with any number of CPUs. See also <see cref="MachineConfig.TrimInterval"/>.
    /// </summary>
    /// <exception cref="SnapshotBlockedException">A task of the guest could not be brought to rest within two seconds; try again.</exception>
    public async Task<MemoryTrim> TrimMemoryAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("the machine is not running: call RunAsync first");
        // The kernel takes the request only once it has booted: the session service answering says that it has.
        (await DialVsockAsync(GuestProcess.Port, cancellationToken).ConfigureAwait(false)).Reset();
        await _snapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LocalTrimAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    /// <summary>The kernel's part of a trim, by this process's kernel or by the engine's process.</summary>
    private async Task<MemoryTrim> LocalTrimAsync(CancellationToken cancellationToken)
    {
        if (_engine != null)
        {
            var trim = await _engine.TrimAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _trims);
            Interlocked.Add(ref _trimmedBytes, trim.DiscardedBytes);
            return trim;
        }
        var request = new TaskCompletionSource<MemoryTrim>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _trimRequest, request);
        RaiseIrqs(1 << IrqSnapshot);
        try
        {
            var done = await Task.WhenAny(request.Task, _exit.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (done != request.Task) throw Stopped();
            return await request.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _trimRequest, null, request);
        }
    }

    /// <summary>A trim's point (wasm_snapshot_point without a snapshot waiting): gives back the free pages' host memory.</summary>
    private unsafe int TrimPoint(TaskCompletionSource<MemoryTrim> request, int result, long freeMap, long freeBits)
    {
        if (result != 0)
        {
            request.TrySetException(new SnapshotBlockedException($"a task of the guest did not come to rest for the trim (errno {-result})"));
            return 0;
        }
        ulong size = _memory.Size, bits = (ulong)freeBits;
        if (bits > 0 && ((ulong)freeMap >= size || (bits + 7) / 8 > size - (ulong)freeMap))
        {
            request.TrySetException(new InvalidOperationException("the kernel's map of free pages lies outside the guest's memory"));
            return 0;
        }
        const ulong page = MachineSnapshot.GuestPageSize;
        bits = Math.Min(bits, size / page);
        byte* free = _memory.Base + freeMap;
        long freeBytes = 0, discarded = 0;
        ulong first = 0, count = 0;
        void Flush()
        {
            if (count == 0) return;
            discarded += (long)_memory.Discard(first * page, count * page);
            // On macOS the discard maps fresh pages there: the virtual machine's mapping follows.
            (_hv ?? _smp?.AnyHv)?.Remapped(first * page, count * page);
            _direct?.Discarded(first * page, count * page);
            count = 0;
        }
        for (ulong p = 0; p < bits; p++)
        {
            bool isFree = (free[p / 8] & (1 << (int)(p % 8))) != 0;
            if (isFree) freeBytes += (long)page;
            if (!isFree)
            {
                Flush();
                continue;
            }
            if (count == 0) first = p;
            count++;
        }
        Flush();
        Interlocked.Increment(ref _trims);
        Interlocked.Add(ref _trimmedBytes, discarded);
        request.TrySetResult(new MemoryTrim(freeBytes, discarded));
        return 0;
    }

    /// <summary>Starts the periodic trims of <see cref="MachineConfig.TrimInterval"/>.</summary>
    private void StartTrimTimer()
    {
        if (_config.TrimInterval is not { } interval || interval <= TimeSpan.Zero) return;
        _trimTimer = new Timer(_ =>
        {
            if (Exited || Interlocked.Exchange(ref _trimRunning, 1) != 0) return;
            _ = TrimMemoryAsync(_done.Token).ContinueWith(t =>
            {
                _ = t.Exception;
                Volatile.Write(ref _trimRunning, 0);
            }, TaskScheduler.Default);
        }, null, interval, interval);
    }
}
