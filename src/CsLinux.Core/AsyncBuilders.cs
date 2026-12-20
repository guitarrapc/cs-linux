using System.Runtime.CompilerServices;

namespace CsLinux;

// Method builders for the async methods a machine's first command runs through
// ([AsyncMethodBuilder(typeof(...))] on the method). They behave as the standard ones, for an app
// under the JIT faster the first time: the standard builders' code is the framework's and generic
// over each method's state machine, a struct of this assembly, which ReadyToRun compiles into
// neither image. An app under the JIT then compiles about thirteen methods per async method the
// first time it runs: some 170 on a machine's first ExecAsync, a tenth of its time to the first
// result. Here the state machine is boxed as its interface, so only the builder's await methods
// (one per kind of awaiter a method awaits) are generic over it; the rest is compiled ahead of time
// with CsLinux.Core. NativeAOT compiles both kinds alike.
//
// Unlike the standard builder, a method that ends in OperationCanceledException leaves its task
// canceled with the exception's token, not with the exception itself: awaiting it throws a
// TaskCanceledException.

/// <summary>
/// The task of an async method of these builders, and its state machine once an await does not
/// complete at once: boxed as the interface, so that no type or method here is generic over the
/// state machine (the standard builders' are, and so their code is JIT-compiled per method).
/// </summary>
internal sealed class AsyncPromise<T> : TaskCompletionSource<T>
{
    public IAsyncStateMachine? StateMachine;
    private ExecutionContext? _context;
    private Action? _moveNext;
    private static readonly ContextCallback s_moveNext = static s => ((AsyncPromise<T>)s!).StateMachine!.MoveNext();

    public void Fail(Exception e)
    {
        // As the standard builder: a method that ends in OperationCanceledException is canceled.
        if (e is OperationCanceledException oce) TrySetCanceled(oce.CancellationToken);
        else TrySetException(e);
    }

    /// <summary>The continuation of an await: the state machine's next step, in the context the await was in (null: the awaiter flows it).</summary>
    public Action Continuation(ExecutionContext? context)
    {
        _context = context;
        return _moveNext ??= MoveNext;
    }

    private void MoveNext()
    {
        if (_context is { } context) ExecutionContext.Run(context, s_moveNext, this);
        else StateMachine!.MoveNext();
    }
}

internal static class AsyncBuilderCore
{
    /// <summary>Runs a method's first step; what it changes of the thread's contexts does not leak to the caller.</summary>
    public static void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
    {
        var context = ExecutionContext.Capture();
        var sync = SynchronizationContext.Current;
        try
        {
            stateMachine.MoveNext();
        }
        finally
        {
            if (SynchronizationContext.Current != sync) SynchronizationContext.SetSynchronizationContext(sync);
            if (context != null && ExecutionContext.Capture() != context) ExecutionContext.Restore(context);
        }
    }
}

/// <summary>The builder of an async method that returns <see cref="Task{TResult}"/>.</summary>
internal struct CoreTaskBuilder<T>
{
    private AsyncPromise<T>? _promise;

    public static CoreTaskBuilder<T> Create() => default;
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => AsyncBuilderCore.Start(ref stateMachine);
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        // Inline, not a helper: a helper would be generic over the state machine too.
        var promise = _promise ??= new();
        // The promise is set before the copy: the boxed state machine's builder has it too.
        promise.StateMachine ??= stateMachine;
        awaiter.OnCompleted(promise.Continuation(null));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        var promise = _promise ??= new();
        promise.StateMachine ??= stateMachine;
        awaiter.UnsafeOnCompleted(promise.Continuation(ExecutionContext.Capture()));
    }

    public void SetResult(T result) => (_promise ??= new()).TrySetResult(result);
    public void SetException(Exception exception) => (_promise ??= new()).Fail(exception);
    public Task<T> Task => (_promise ??= new()).Task;
}

/// <summary>The builder of an async method that returns <see cref="System.Threading.Tasks.Task"/>.</summary>
internal struct CoreTaskBuilder
{
    private AsyncPromise<object?>? _promise;

    public static CoreTaskBuilder Create() => default;
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => AsyncBuilderCore.Start(ref stateMachine);
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        // Inline, not a helper: a helper would be generic over the state machine too.
        var promise = _promise ??= new();
        // The promise is set before the copy: the boxed state machine's builder has it too.
        promise.StateMachine ??= stateMachine;
        awaiter.OnCompleted(promise.Continuation(null));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        var promise = _promise ??= new();
        promise.StateMachine ??= stateMachine;
        awaiter.UnsafeOnCompleted(promise.Continuation(ExecutionContext.Capture()));
    }

    public void SetResult()
    {
        if (_promise is null) _promise = s_done;
        else _promise.TrySetResult(null);
    }

    public void SetException(Exception exception) => (_promise ??= new()).Fail(exception);
    public Task Task => (_promise ??= new()).Task;

    private static readonly AsyncPromise<object?> s_done = Done();
    private static AsyncPromise<object?> Done()
    {
        var p = new AsyncPromise<object?>();
        p.TrySetResult(null);
        return p;
    }
}

/// <summary>The builder of an async method that returns <see cref="ValueTask{TResult}"/>.</summary>
internal struct CoreValueTaskBuilder<T>
{
    private AsyncPromise<T>? _promise;
    private T _result;
    private bool _done;

    public static CoreValueTaskBuilder<T> Create() => default;
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => AsyncBuilderCore.Start(ref stateMachine);
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        // Inline, not a helper: a helper would be generic over the state machine too.
        var promise = _promise ??= new();
        // The promise is set before the copy: the boxed state machine's builder has it too.
        promise.StateMachine ??= stateMachine;
        awaiter.OnCompleted(promise.Continuation(null));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        var promise = _promise ??= new();
        promise.StateMachine ??= stateMachine;
        awaiter.UnsafeOnCompleted(promise.Continuation(ExecutionContext.Capture()));
    }

    public void SetResult(T result)
    {
        // A method that ends without waiting needs no task.
        if (_promise is null)
        {
            _result = result;
            _done = true;
        }
        else _promise.TrySetResult(result);
    }

    public void SetException(Exception exception) => (_promise ??= new()).Fail(exception);
    public ValueTask<T> Task => _promise is null && _done ? new ValueTask<T>(_result) : new ValueTask<T>((_promise ??= new()).Task);
}

/// <summary>The builder of an async method that returns <see cref="ValueTask"/>.</summary>
internal struct CoreValueTaskBuilder
{
    private AsyncPromise<object?>? _promise;
    private bool _done;

    public static CoreValueTaskBuilder Create() => default;
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => AsyncBuilderCore.Start(ref stateMachine);
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        // Inline, not a helper: a helper would be generic over the state machine too.
        var promise = _promise ??= new();
        // The promise is set before the copy: the boxed state machine's builder has it too.
        promise.StateMachine ??= stateMachine;
        awaiter.OnCompleted(promise.Continuation(null));
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        var promise = _promise ??= new();
        promise.StateMachine ??= stateMachine;
        awaiter.UnsafeOnCompleted(promise.Continuation(ExecutionContext.Capture()));
    }

    public void SetResult()
    {
        if (_promise is null) _done = true;
        else _promise.TrySetResult(null);
    }

    public void SetException(Exception exception) => (_promise ??= new()).Fail(exception);
    public ValueTask Task => _promise is null && _done ? default : new ValueTask((_promise ??= new()).Task);
}
