using System.Runtime.CompilerServices;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The method builders of AsyncBuilders.cs behave as the standard ones.</summary>
public sealed class AsyncBuildersTests
{
    private static readonly AsyncLocal<string?> s_local = new();

    [AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    private static async Task<int> AddAsync(Task<int> a, int b) => await a.ConfigureAwait(false) + b;

    [AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    private static async Task<string> FailAsync(Task wait, Exception e)
    {
        await wait.ConfigureAwait(false);
        throw e;
    }

    [AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private static async Task StepsAsync(List<int> steps, Task wait)
    {
        steps.Add(1);
        await wait.ConfigureAwait(false);
        steps.Add(2);
        await Task.Yield();
        steps.Add(3);
    }

    [AsyncMethodBuilder(typeof(CoreValueTaskBuilder<>))]
    private static async ValueTask<int> ValueAsync(Task<int> a) => await a.ConfigureAwait(false) * 2;

    [AsyncMethodBuilder(typeof(CoreValueTaskBuilder))]
    private static async ValueTask NothingAsync(Task wait) => await wait.ConfigureAwait(false);

    [AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    private static async Task<string?> LocalAsync(Task wait)
    {
        await wait.ConfigureAwait(false);
        return s_local.Value;
    }

    [AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private static async Task SetLocalAsync(Task wait)
    {
        s_local.Value = "inside";
        await wait.ConfigureAwait(false);
    }

    [Fact]
    public async Task CompletesWithoutWaiting()
    {
        var t = AddAsync(Task.FromResult(1), 2);
        Assert.True(t.IsCompletedSuccessfully);
        Assert.Equal(3, await t);
        var v = ValueAsync(Task.FromResult(4));
        Assert.True(v.IsCompletedSuccessfully);
        Assert.Equal(8, await v);
        Assert.True(NothingAsync(Task.CompletedTask).IsCompletedSuccessfully);
        var steps = new List<int>();
        await StepsAsync(steps, Task.CompletedTask);
        Assert.Equal([1, 2, 3], steps);
    }

    [Fact]
    public async Task CompletesAfterWaiting()
    {
        var a = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = AddAsync(a.Task, 2);
        var v = ValueAsync(a.Task);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new List<int>();
        var s = StepsAsync(steps, gate.Task);
        var n = NothingAsync(gate.Task);
        Assert.False(t.IsCompleted);
        Assert.False(v.IsCompleted);
        Assert.False(s.IsCompleted);
        Assert.False(n.IsCompleted);
        Assert.Equal([1], steps);
        a.SetResult(40);
        gate.SetResult();
        Assert.Equal(42, await t);
        Assert.Equal(80, await v);
        await s;
        await n;
        Assert.Equal([1, 2, 3], steps);
    }

    [Fact]
    public async Task FaultsWithTheException()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var e = new InvalidOperationException("boom");
        var t = FailAsync(gate.Task, e);
        gate.SetResult();
        Assert.Same(e, await Assert.ThrowsAsync<InvalidOperationException>(() => t));
        Assert.True(t.IsFaulted);
        Assert.Same(e, await Assert.ThrowsAsync<InvalidOperationException>(() => FailAsync(Task.CompletedTask, e)));
        // An awaited task's exception passes through.
        var failed = Task.FromException<int>(new ArgumentException("arg"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await ValueAsync(failed));
    }

    [Fact]
    public async Task CanceledByOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var t = FailAsync(Task.CompletedTask, new OperationCanceledException(cts.Token));
        Assert.True(t.IsCanceled);
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
        Assert.Equal(cts.Token, e.CancellationToken);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = NothingAsync(gate.Task).AsTask();
        gate.SetCanceled();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => later);
        Assert.True(later.IsCanceled);
    }

    [Fact]
    public async Task FlowsTheExecutionContext()
    {
        s_local.Value = "outside";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = LocalAsync(gate.Task);
        // The value set inside a method stays inside it.
        var set = SetLocalAsync(gate.Task);
        Assert.Equal("outside", s_local.Value);
        // The continuation sees the value of the await, not that of the thread completing it.
        await Task.Run(() =>
        {
            s_local.Value = "completer";
            gate.SetResult();
        });
        Assert.Equal("outside", await t);
        await set;
        Assert.Equal("outside", s_local.Value);
    }
}
