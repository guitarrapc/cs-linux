using System.Buffers.Binary;
using System.Text;
using CsLinux.Oci;

namespace CsLinux;

/// <summary>A program to run in the guest.</summary>
public sealed class GuestCommand
{
    public GuestCommand(string program, params IEnumerable<string> args) => Args = [program, .. args];

    /// <summary>The program and its arguments; the program is looked up in the guest's PATH.</summary>
    public IReadOnlyList<string> Args { get; }
    /// <summary>KEY=VALUE entries set over the session's defaults.</summary>
    public IReadOnlyList<string> Env { get; init; } = [];
    /// <summary>The working directory; null is the user's home.</summary>
    public string? Dir { get; init; }
    /// <summary>The account to run as, a name or a decimal uid; null is the guest's default user.</summary>
    public string? User { get; init; }
    /// <summary>
    /// Runs the program on a terminal of the guest (a pty) instead of pipes: its output and
    /// errors come as one stream, <see cref="GuestProcess.Stdout"/>, and its input has no end.
    /// </summary>
    public GuestTerminal? Terminal { get; init; }

    /// <summary>
    /// In a machine with an image, runs the program as process 1 of the image's root, as a docker
    /// container's first program is: for a system's own init (systemd, Android's), which works
    /// only so. Its PID and mount namespaces are its own. The programs started after it run beside
    /// it, in the same namespaces, and end when it ends; the machine's file operations see the
    /// root's files, not what it mounts. As any process 1 it takes only the signals it has handlers for, and SIGKILL.
    /// Only one program at a time can be it (another fails to start: exit code 126); without an
    /// image it has no effect.
    /// </summary>
    public bool AsInit { get; init; }

    /// <summary>Where the program runs when the machine has an image: see <see cref="GuestScope"/>.</summary>
    internal GuestScope Scope { get; init; }
}

/// <summary>Where a program runs in a machine with an image.</summary>
internal enum GuestScope
{
    /// <summary>In the image's root, as the image says (a program the host's caller asked for).</summary>
    User,
    /// <summary>In the image's root, with the base system's BusyBox (the file operations).</summary>
    Root,
    /// <summary>In the base system (the machine's own work: mounts, programs' files, connections).</summary>
    System,
}

/// <summary>The terminal a guest program runs on.</summary>
/// <param name="Rows">Rows of its window, in characters.</param>
/// <param name="Cols">Columns of its window, in characters.</param>
/// <param name="Term">The kind of terminal, the program's TERM; null for the guest's default.</param>
public sealed record GuestTerminal(ushort Rows = 24, ushort Cols = 80, string? Term = null);

/// <summary>How a guest program ended.</summary>
/// <param name="ExitCode">The exit code, or -1 when a signal ended the program.</param>
/// <param name="Signal">The signal that ended the program, or 0.</param>
public readonly record struct GuestExitStatus(int ExitCode, int Signal);

/// <summary>How a program run by <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/> ended, with its output.</summary>
public sealed record ExecResult(string Stdout, string Stderr, int ExitCode, int Signal);

/// <summary>The guest refused or broke a session.</summary>
public sealed class GuestSessionException(string message) : IOException("session: " + message);

/// <summary>
/// A program running in the guest, started through the guest's session service (kwtty,
/// AF_VSOCK port 1022 of the base initramfs), on pipes. Read <see cref="Stdout"/> and
/// <see cref="Stderr"/> both: they share one connection, so a stream nobody reads stalls the other.
/// </summary>
/// <remarks>
/// The protocol is go-linux's internal/session. Frames, both directions: u8 type, u8 flags (bit
/// 0: critical, a receiver that does not know the type must fail rather than skip it), u16
/// payload length, payload. Integers are little-endian.
/// </remarks>
public sealed class GuestProcess : IAsyncDisposable
{
    internal const uint Port = 1022;

    private const int FrameHeaderSize = 4, MaxFramePayload = 0xffff;
    private const byte FlagCritical = 1;
    private const byte FrameOpen = 1, FrameOpened = 1, FrameData = 2, FrameResize = 3, FrameExit = 4, FrameError = 5, FrameSignal = 6, FrameEof = 7, FrameStderr = 8;
    private const ushort ProtocolVersion = 1;
    private const byte OptionCritical = 0x80, OptionTerm = 1, OptionEnv = 2, OptionArg = 3, OptionCwd = 4, OptionPipes = 5, OptionUser = 7;
    private const uint FeaturePipes = 1, FeatureUser = 4;
    private const byte ExitedBySignal = 1;

    private readonly Stream _conn;
    private readonly object _writeLock = new();
    private readonly OutputPipe _stdout = new(), _stderr = new();
    private readonly TaskCompletionSource<GuestExitStatus> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private GuestProcess(Stream conn, uint pid)
    {
        _conn = conn;
        Pid = pid;
    }

    /// <summary>The program's process id in the guest.</summary>
    public uint Pid { get; }
    /// <summary>The program's standard output; it ends when the program has exited.</summary>
    public Stream Stdout => _stdout;
    /// <summary>The program's standard error.</summary>
    public Stream Stderr => _stderr;
    /// <summary>Completes with how the program ended, or faults when the session broke.</summary>
    public Task<GuestExitStatus> Exited => _exit.Task;

    /// <summary>
    /// Opens a session on the connection and starts the command; the process owns the connection.
    /// Waiting for the guest's answer holds no thread.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    internal static async Task<GuestProcess> StartAsync(Stream conn, GuestCommand cmd)
    {
        try
        {
            await WriteFrameAsync(conn, FrameOpen, OpenPayload(cmd)).ConfigureAwait(false);
            var (type, payload) = await ReadFrameAsync(conn).ConfigureAwait(false) ?? throw new GuestSessionException("the connection ended before the guest opened the session");
            if (type == FrameError) throw new GuestSessionException(Encoding.UTF8.GetString(payload));
            if (type != FrameOpened) throw new GuestSessionException($"the guest answered OPEN with a frame of type {type}");
            if (payload.Length < 14) throw new GuestSessionException("the guest's OPENED frame is short");
            uint features = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(2));
            if ((features & FeaturePipes) == 0 || (features & FeatureUser) == 0)
                throw new GuestSessionException("the guest's session service cannot run programs on pipes as a given user");
            var p = new GuestProcess(conn, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(6)));
            // The frames are read without a thread of their own: a waiting read holds none.
            _ = p.ReceiveAsync();
            return p;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>OPEN: the protocol version, the window's size, then the options of the command.</summary>
    private static byte[] OpenPayload(GuestCommand cmd)
    {
        if (cmd.Args.Count == 0 || string.IsNullOrEmpty(cmd.Args[0])) throw new ArgumentException("no program to run");
        // The window's size is in characters and pixels; pipes ignore it.
        var open = new List<byte>(256);
        Span<byte> u16 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(u16, ProtocolVersion);
        open.AddRange(u16);
        var window = new byte[8];
        if (cmd.Terminal is { } term)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(window, term.Rows);
            BinaryPrimitives.WriteUInt16LittleEndian(window.AsSpan(2), term.Cols);
        }
        open.AddRange(window);
        void Option(byte tag, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > MaxFramePayload) throw TooLong(cmd);
            open.Add(tag);
            open.Add((byte)bytes.Length);
            open.Add((byte)(bytes.Length >> 8));
            open.AddRange(bytes);
        }
        if (cmd.Terminal is null) Option(OptionPipes | OptionCritical, "");
        else if (!string.IsNullOrEmpty(cmd.Terminal.Term)) Option(OptionTerm, cmd.Terminal.Term);
        Option(OptionUser | OptionCritical, cmd.User ?? "");
        foreach (var kv in cmd.Env) Option(OptionEnv | OptionCritical, kv);
        foreach (var a in cmd.Args) Option(OptionArg | OptionCritical, a);
        if (!string.IsNullOrEmpty(cmd.Dir)) Option(OptionCwd | OptionCritical, cmd.Dir);
        if (open.Count > MaxFramePayload) throw TooLong(cmd);
        return [.. open];
    }

    /// <summary>A command that does not fit the session's OPEN frame is refused as the kernel refuses arguments too large (E2BIG).</summary>
    private static Exception TooLong(GuestCommand cmd) => GuestErrnoException.Create(LinuxErrno.E2BIG, "exec", cmd.Args[0]);

    private static Task WriteFrameAsync(Stream s, byte type, byte[] payload) => s.WriteAsync(Frame(type, payload)).AsTask();

    private static void WriteFrame(Stream s, byte type, ReadOnlySpan<byte> payload) => s.Write(Frame(type, payload));

    private static byte[] Frame(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxFramePayload) throw new ArgumentException($"a payload of {payload.Length} bytes does not fit a frame");
        var frame = new byte[FrameHeaderSize + payload.Length];
        frame[0] = type;
        frame[1] = FlagCritical;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(FrameHeaderSize));
        return frame;
    }

    private void Write(byte type, ReadOnlySpan<byte> payload)
    {
        lock (_writeLock) WriteFrame(_conn, type, payload);
    }

    /// <summary>Reads one frame without holding a thread; null at a clean end of the connection.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    private static async Task<ReadFrameResult?> ReadFrameAsync(Stream s)
    {
        var head = new byte[FrameHeaderSize];
        int got = await s.ReadAtLeastAsync(head, FrameHeaderSize, throwOnEndOfStream: false).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < FrameHeaderSize) throw new GuestSessionException("the connection ended inside a frame");
        var payload = new byte[BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(2))];
        if (await s.ReadAtLeastAsync(payload, payload.Length, throwOnEndOfStream: false).ConfigureAwait(false) < payload.Length)
            throw new GuestSessionException("the connection ended inside a frame");
        var (type, data) = Checked(head[0], head[1], payload);
        return new ReadFrameResult(type, data);
    }

    /// <summary>A frame <see cref="ReadFrameAsync"/> read: a class, so that its task's code is precompiled (AsyncBuilders.cs).</summary>
    private sealed record ReadFrameResult(byte Type, byte[] Payload);

    private static (byte Type, byte[] Payload) Checked(byte type, byte flags, byte[] payload)
    {
        if ((flags & FlagCritical) != 0 && type is not (FrameOpened or FrameData or FrameExit or FrameError or FrameStderr))
            throw new GuestSessionException($"the guest sent a critical frame of unknown type {type}");
        return (type, payload);
    }

    /// <summary>
    /// Diagnostic hook (off by default): called for each frame the host reads from the session,
    /// in order, with the frame's type byte and payload. Used by the terminal-drain reproduction
    /// to record whether the program's last output ever arrived as a DATA frame before the EXIT
    /// frame. Not for production use.
    /// </summary>
    internal static Action<byte, byte[]>? FrameSeen;

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task ReceiveAsync()
    {
        Exception? error = null;
        try
        {
            while (true)
            {
                var frame = await ReadFrameAsync(_conn).ConfigureAwait(false) ?? throw new GuestSessionException("the connection ended before the program's exit status");
                FrameSeen?.Invoke(frame.Type, frame.Payload);
                switch (frame.Type)
                {
                    case FrameData: await _stdout.AppendAsync(frame.Payload).ConfigureAwait(false); break;
                    case FrameStderr: await _stderr.AppendAsync(frame.Payload).ConfigureAwait(false); break;
                    case FrameError: throw new GuestSessionException(Encoding.UTF8.GetString(frame.Payload));
                    case FrameExit:
                        if (frame.Payload.Length < 2) throw new GuestSessionException("the guest's EXIT frame is short");
                        var status = frame.Payload[0] == ExitedBySignal ? new GuestExitStatus(-1, frame.Payload[1]) : new GuestExitStatus(frame.Payload[1], 0);
                        _stdout.Complete(null);
                        _stderr.Complete(null);
                        _exit.TrySetResult(status);
                        return;
                }
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            _stdout.Complete(error);
            _stderr.Complete(error);
            if (error is not null) _exit.TrySetException(error);
            _conn.Dispose();
        }
    }

    /// <summary>Sends bytes to the program's standard input.</summary>
    public void WriteStdin(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int n = Math.Min(data.Length, MaxFramePayload);
            Write(FrameData, data[..n]);
            data = data[n..];
        }
    }

    /// <summary>Closes the program's standard input.</summary>
    public void CloseStdin()
    {
        try
        {
            Write(FrameEof, []);
        }
        catch (IOException)
        {
            // A program that already exited has no input left to close; Exited reports a broken session.
        }
    }

    /// <summary>Tells the program's terminal the new size of its window; a program on pipes takes no notice.</summary>
    public void Resize(ushort rows, ushort cols)
    {
        Span<byte> size = stackalloc byte[8];
        size.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(size, rows);
        BinaryPrimitives.WriteUInt16LittleEndian(size[2..], cols);
        Write(FrameResize, size);
    }

    /// <summary>
    /// Sends the program a signal, by its name ("TERM", "SIGTERM") or number ("15"). A signal
    /// with no name (a real-time one) cannot be sent, as the guest's session service takes names only.
    /// </summary>
    public void Signal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string? known = Signals.Parse(name) is int n ? Signals.Name(n) : null;
        if (known is null || char.IsAsciiDigit(known[0])) throw new ArgumentException($"{name} is no signal that can be sent", nameof(name));
        Write(FrameSignal, Encoding.ASCII.GetBytes(known));
    }

    /// <summary>Hangs the session up: a program that still runs gets SIGHUP.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreValueTaskBuilder))]
    public async ValueTask DisposeAsync()
    {
        _conn.Dispose();
        _stdout.Complete(new ObjectDisposedException(nameof(GuestProcess)));
        _stderr.Complete(new ObjectDisposedException(nameof(GuestProcess)));
        try
        {
            await _exit.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    /// <summary>
    /// One output stream from the frame reader to its reader. It holds at most 256 KiB: a full
    /// pipe stalls the frame reader, the connection's flow control then stalls the guest, and the
    /// program blocks in its write, as on a pipe of its own.
    /// </summary>
    private sealed class OutputPipe : Stream
    {
        private const int Capacity = 256 << 10;
        private readonly object _lock = new();
        private readonly Queue<byte[]> _chunks = new();
        private int _offset, _bytes;
        private bool _done;
        private Exception? _error;
        /// <summary>Wakes async readers, as Monitor.PulseAll wakes the others.</summary>
        private AsyncSignal _changed;

        /// <summary>Wakes the frame reader waiting for room (<see cref="AppendAsync"/>).</summary>
        private AsyncSignal _drained;

        /// <summary>Buffers a chunk; waits, without holding a thread, while the stream is full.</summary>
        public ValueTask AppendAsync(byte[] data)
        {
            if (data.Length == 0) return default;
            lock (_lock)
            {
                if (_bytes < Capacity || _done)
                {
                    Add(data);
                    return default;
                }
            }
            return AppendLaterAsync(data);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreValueTaskBuilder))]
        private async ValueTask AppendLaterAsync(byte[] data)
        {
            while (true)
            {
                Task drained;
                lock (_lock)
                {
                    if (_bytes < Capacity || _done)
                    {
                        Add(data);
                        return;
                    }
                    drained = _drained.Next();
                }
                await drained.ConfigureAwait(false);
            }
        }

        /// <summary>The lock is held.</summary>
        private void Add(byte[] data)
        {
            if (_done) return;
            _chunks.Enqueue(data);
            _bytes += data.Length;
            Monitor.PulseAll(_lock);
            _changed.Set();
        }

        /// <summary>Ends the stream: what is buffered stays readable, then readers get the error or the end.</summary>
        public void Complete(Exception? error)
        {
            lock (_lock)
            {
                if (_done) return;
                _done = true;
                _error = error;
                Monitor.PulseAll(_lock);
                _changed.Set();
                _drained.Set();
            }
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            lock (_lock)
            {
                int n;
                while (!TryRead(buffer, out n)) Monitor.Wait(_lock);
                return n;
            }
        }

        /// <summary>Reads without holding a thread while the stream is empty.</summary>
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreValueTaskBuilder<>))]
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty) return 0;
            while (true)
            {
                Task changed;
                lock (_lock)
                {
                    if (TryRead(buffer.Span, out int n)) return n;
                    changed = _changed.Next();
                }
                await changed.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        /// <summary>Takes what is buffered, or the end; false when the reader has to wait. The lock is held.</summary>
        private bool TryRead(Span<byte> buffer, out int n)
        {
            n = 0;
            if (_bytes == 0)
            {
                if (!_done) return false;
                if (_error is not null) throw new IOException(_error.Message, _error);
                return true;
            }
            while (n < buffer.Length && _chunks.Count > 0)
            {
                var head = _chunks.Peek();
                int take = Math.Min(head.Length - _offset, buffer.Length - n);
                head.AsSpan(_offset, take).CopyTo(buffer[n..]);
                n += take;
                _offset += take;
                if (_offset == head.Length)
                {
                    _chunks.Dequeue();
                    _offset = 0;
                }
            }
            _bytes -= n;
            Monitor.PulseAll(_lock);
            _drained.Set();
            return true;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
