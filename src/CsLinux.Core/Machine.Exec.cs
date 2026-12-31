using System.Diagnostics;

namespace CsLinux;

// Running programs in the guest: AF_VSOCK connections and the guest's session service.
public sealed partial class Machine
{
    /// <summary>Connects to an AF_VSOCK port the guest listens on, retrying while nothing listens yet.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    public async Task<VsockConnection> DialVsockAsync(uint port, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _done.Token);
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return await _vsock.DialAsync(port, linked.Token).ConfigureAwait(false);
            }
            catch (VsockException e) when (e.IsRefused)
            {
                // The guest has not started its service yet.
            }
            catch (OperationCanceledException) when (_done.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw Stopped();
            }
            catch (VsockException e) when (e.IsClosed)
            {
                throw Stopped();
            }
            await Task.Delay(RedialAfter(Stopwatch.GetElapsedTime(start)), linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How long to wait before the guest is dialed again that has refused for
    /// <paramref name="waited"/>. The guest's kernel answers each dial, so the waits grow with that
    /// time: a guest with little processor time would else use it for the answers instead of coming up.
    /// </summary>
    internal static TimeSpan RedialAfter(TimeSpan waited) =>
        TimeSpan.FromMilliseconds(Math.Max(2, Math.Floor(waited.TotalMilliseconds / 100)));

    /// <summary>Takes the guest's connections to a host vsock port; accept runs on the thread pool.</summary>
    public IDisposable ListenVsock(uint port, Action<VsockConnection> accept) => _vsock.Listen(port, accept);

    /// <summary>
    /// Starts a program in the guest through the base system's session service, once the guest
    /// is up. The machine must be running.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    public async Task<GuestProcess> StartProcessAsync(GuestCommand command, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("the machine is not running: call RunAsync first");
        // The configured mounts are made first, once (their own programs skip this).
        await PrepareAsync(cancellationToken).ConfigureAwait(false);
        bool imageProgram = OciRoot is not null && command.Scope is not (GuestScope.System or GuestScope.Root);
        command = InImage(command);
        var conn = await DialVsockAsync(GuestProcess.Port, cancellationToken).ConfigureAwait(false);
        using var abandon = cancellationToken.Register(conn.Reset);
        try
        {
            var p = await GuestProcess.StartAsync(conn, command).ConfigureAwait(false);
            if (imageProgram) AddImageProgram(p);
            return p;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception) when (Exited)
        {
            throw Stopped();
        }
    }

    /// <summary>
    /// Runs a program in the guest to its end and returns its output. A non-zero exit is a
    /// result, not an error. <see cref="MachineConfig.ExecTimeout"/> and
    /// <see cref="MachineConfig.MaxExecOutputBytes"/> apply.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    public async Task<ExecResult> ExecAsync(GuestCommand command, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_config.ExecTimeout is { } limit) timeout.CancelAfter(limit);
        var ct = timeout.Token;
        await using var p = await StartProcessAsync(command, ct).ConfigureAwait(false);
        p.CloseStdin();
        using var kill = ct.Register(() => Kill(p));
        var budget = new OutputBudget(_config.MaxExecOutputBytes, () => Kill(p));
        var stdout = budget.ReadAllAsync(p.Stdout);
        var stderr = budget.ReadAllAsync(p.Stderr);
        GuestExitStatus status;
        try
        {
            // Waited for as a Task, not a Task<GuestExitStatus>: the framework's code for the
            // latter is generic over a struct of this assembly, JIT-compiled (AsyncBuilders.cs).
            var exited = p.Exited;
            await ((Task)exited).WaitAsync(ct).ConfigureAwait(false);
            status = exited.Result;
        }
        catch (Exception) when (Exited && !ct.IsCancellationRequested)
        {
            throw Stopped();
        }
        catch (Exception error) when (ct.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"the program ran longer than ExecTimeout ({_config.ExecTimeout})");
            if (error is OperationCanceledException) throw;
            // The kill that cancelling sent can close the session before the wait sees the token,
            // failing the wait with that (a VsockException): the call was still cancelled.
            throw new OperationCanceledException(cancellationToken);
        }
        string o = await stdout.ConfigureAwait(false), e = await stderr.ConfigureAwait(false);
        if (budget.Exceeded) throw new ExecOutputLimitException(_config.MaxExecOutputBytes);
        return new ExecResult(o, e, status.ExitCode, status.Signal);
    }

    private static void Kill(GuestProcess p)
    {
        try { p.Signal("KILL"); } catch (IOException) { }
    }

    /// <summary>The output an Exec keeps, shared by its two streams.</summary>
    private sealed class OutputBudget(long limit, Action exceeded)
    {
        private readonly bool _limited = limit > 0;
        private long _left = limit;
        private int _exceeded;
        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;

        /// <summary>Reads a stream to its end; it holds no thread while the program is quiet.</summary>
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
        public async Task<string> ReadAllAsync(Stream s)
        {
            var kept = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await s.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                if (_limited)
                {
                    long left = Interlocked.Add(ref _left, -n);
                    if (left < 0)
                    {
                        // Keep reading so the program is not stuck on a full pipe until the kill lands.
                        if (Interlocked.Exchange(ref _exceeded, 1) == 0) exceeded();
                        continue;
                    }
                }
                kept.Write(buf, 0, n);
            }
            return System.Text.Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
        }
    }

    /// <inheritdoc cref="ExecAsync(GuestCommand, CancellationToken)"/>
    public Task<ExecResult> ExecAsync(string program, params string[] args) => ExecAsync(new GuestCommand(program, args));

    private InvalidOperationException Stopped()
    {
        var exit = _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : new MachineExit(ExitKind.Stopped);
        return new InvalidOperationException($"the machine has stopped ({exit.Kind})");
    }

}
