namespace CsLinux;

/// <summary>
/// The async counterpart of <see cref="Monitor.PulseAll(object)"/> for a class that guards its
/// state with a lock: an async reader takes <see cref="Next"/> under the lock, leaves it, and
/// awaits the task, which <see cref="Set"/> completes wherever the state changes. Waiting this way
/// holds no thread: a thread-pool thread blocked in a read for as long as a guest program runs
/// starves the pool, and everything else queued there (the network stack's answers to the
/// guest, socket completions) waits with it.
/// </summary>
/// <remarks>Every member is called with the owner's lock held.</remarks>
internal struct AsyncSignal
{
    private TaskCompletionSource? _next;

    /// <summary>A task that completes at the next <see cref="Set"/>.</summary>
    public Task Next() => (_next ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Wakes every waiter; their continuations run outside the lock.</summary>
    public void Set()
    {
        var next = _next;
        if (next is null) return;
        _next = null;
        next.TrySetResult();
    }
}
