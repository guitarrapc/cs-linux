using System.Buffers.Binary;
using System.Text;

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

    private readonly VsockConnection _conn;
    private readonly object _writeLock = new();
    private readonly OutputPipe _stdout = new(), _stderr = new();
    private readonly TaskCompletionSource<GuestExitStatus> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private GuestProcess(VsockConnection conn, uint pid)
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

    /// <summary>Opens a session on the connection and starts the command; the process owns the connection.</summary>
    internal static GuestProcess Start(VsockConnection conn, GuestCommand cmd)
    {
        try
        {
            if (cmd.Args.Count == 0 || string.IsNullOrEmpty(cmd.Args[0])) throw new ArgumentException("no program to run");
            // OPEN: the protocol version, then the window's size in characters and pixels, which pipes ignore.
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
                if (bytes.Length > MaxFramePayload) throw new ArgumentException($"an option of {bytes.Length} bytes does not fit a frame");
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

            WriteFrame(conn, FrameOpen, [.. open]);
            var (type, payload) = ReadFrame(conn) ?? throw new GuestSessionException("the connection ended before the guest opened the session");
            if (type == FrameError) throw new GuestSessionException(Encoding.UTF8.GetString(payload));
            if (type != FrameOpened) throw new GuestSessionException($"the guest answered OPEN with a frame of type {type}");
            if (payload.Length < 14) throw new GuestSessionException("the guest's OPENED frame is short");
            uint features = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(2));
            if ((features & FeaturePipes) == 0 || (features & FeatureUser) == 0)
                throw new GuestSessionException("the guest's session service cannot run programs on pipes as a given user");
            var p = new GuestProcess(conn, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(6)));
            new Thread(p.Receive) { IsBackground = true, Name = "guest-session" }.Start();
            return p;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static void WriteFrame(Stream s, byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxFramePayload) throw new ArgumentException($"a payload of {payload.Length} bytes does not fit a frame");
        var frame = new byte[FrameHeaderSize + payload.Length];
        frame[0] = type;
        frame[1] = FlagCritical;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(FrameHeaderSize));
        s.Write(frame);
    }

    private void Write(byte type, ReadOnlySpan<byte> payload)
    {
        lock (_writeLock) WriteFrame(_conn, type, payload);
    }

    /// <summary>Reads one frame; null at a clean end of the connection.</summary>
    private static (byte Type, byte[] Payload)? ReadFrame(Stream s)
    {
        Span<byte> head = stackalloc byte[FrameHeaderSize];
        int got = s.ReadAtLeast(head, FrameHeaderSize, throwOnEndOfStream: false);
        if (got == 0) return null;
        if (got < FrameHeaderSize) throw new GuestSessionException("the connection ended inside a frame");
        var payload = new byte[BinaryPrimitives.ReadUInt16LittleEndian(head[2..])];
        if (s.ReadAtLeast(payload, payload.Length, throwOnEndOfStream: false) < payload.Length)
            throw new GuestSessionException("the connection ended inside a frame");
        byte type = head[0];
        if ((head[1] & FlagCritical) != 0 && type is not (FrameOpened or FrameData or FrameExit or FrameError or FrameStderr))
            throw new GuestSessionException($"the guest sent a critical frame of unknown type {type}");
        return (type, payload);
    }

    private void Receive()
    {
        Exception? error = null;
        try
        {
            while (true)
            {
                var frame = ReadFrame(_conn) ?? throw new GuestSessionException("the connection ended before the program's exit status");
                switch (frame.Type)
                {
                    case FrameData: _stdout.Append(frame.Payload); break;
                    case FrameStderr: _stderr.Append(frame.Payload); break;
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

    /// <summary>Sends the program a signal, named without "SIG" ("TERM", "KILL").</summary>
    public void Signal(string name) => Write(FrameSignal, Encoding.ASCII.GetBytes(name));

    /// <summary>Hangs the session up: a program that still runs gets SIGHUP.</summary>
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

        public void Append(byte[] data)
        {
            if (data.Length == 0) return;
            lock (_lock)
            {
                while (_bytes >= Capacity && !_done) Monitor.Wait(_lock);
                if (_done) return;
                _chunks.Enqueue(data);
                _bytes += data.Length;
                Monitor.PulseAll(_lock);
            }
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
            }
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            lock (_lock)
            {
                while (_bytes == 0)
                {
                    if (_done)
                    {
                        if (_error is not null) throw new IOException(_error.Message, _error);
                        return 0;
                    }
                    Monitor.Wait(_lock);
                }
                int n = 0;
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
                return n;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.Run(() => Read(buffer, offset, count), ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Task.Run(() => Read(buffer.Span), ct));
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
