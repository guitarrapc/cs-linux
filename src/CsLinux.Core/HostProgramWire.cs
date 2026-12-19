using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace CsLinux;

// The protocol between a host program and the guest's end of host programs: a port of go-linux's
// internal/hostprog and internal/hostprog/wire (MIT, Copyright (c) Masaaki Goshima). The guest end
// connects to the host's vsock port, sends Start, and then carries out the host's requests for its
// process, replying to each; Exit ends it. Frames: u32 op, u32 id, u32 payload length, payload.
// Integers are little-endian.
internal static class Wire
{
    public const uint Port = 1019;
    public const uint Version = 1;
    public const string Magic = "\x7fgo-linux-program\n";
    public const int MaxProgramFile = 8 << 10;
    public const int IOChunk = 1 << 20;
    public const int MaxFrame = IOChunk + (64 << 10);
    public const uint CannotRun = 126;
    public const uint CurrentDir = ~99u;
    public const uint KeepId = ~0u;
    public const ulong KeepTime = ~1ul;
    public const int HeaderBytes = 12;

    public const uint Start = 1, Reply = 2, Exit = 3;
    public const uint Read = 16, Pread = 17, Write = 18, Pwrite = 19, Seek = 20, Close = 21, Fstat = 22, Ftruncate = 23,
        Fsync = 24, Fchmod = 25, Fchown = 26, Getdents = 27;
    public const uint Openat = 32, Statat = 33, Mkdirat = 34, Unlinkat = 35, Renameat = 36, Linkat = 37, Symlinkat = 38,
        Readlinkat = 39, Utimensat = 40, Fchmodat = 41, Fchownat = 42;
    public const uint Chdir = 48, Getcwd = 49, Umask = 50;
    public const uint Spawn = 56, Wait = 57, Kill = 58, Pipe = 59, Dial = 60;

    /// <summary>The content of the guest's executable file for the program at a path.</summary>
    public static byte[] ProgramFile(string path) => Encoding.UTF8.GetBytes(Magic + path + "\n");
}

/// <summary>Builds a request payload.</summary>
internal sealed class WireEncoder
{
    private readonly MemoryStream _buf = new();

    public WireEncoder U32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        _buf.Write(b);
        return this;
    }

    public WireEncoder U64(ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        _buf.Write(b);
        return this;
    }

    /// <summary>The rest of the payload: no length before it.</summary>
    public WireEncoder Rest(string s)
    {
        _buf.Write(Encoding.UTF8.GetBytes(s));
        return this;
    }

    public WireEncoder String(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        U32((uint)b.Length);
        _buf.Write(b);
        return this;
    }

    public WireEncoder Strings(IReadOnlyCollection<string> list)
    {
        U32((uint)list.Count);
        foreach (var s in list) String(s);
        return this;
    }

    public byte[] ToArray() => _buf.ToArray();
}

/// <summary>Reads a payload; a read past its end sets <see cref="Short"/> and yields zeros.</summary>
internal sealed class WireDecoder(byte[] payload)
{
    private int _pos;
    public bool Short { get; private set; }

    private ReadOnlySpan<byte> Bytes(int n)
    {
        if (n < 0 || payload.Length - _pos < n)
        {
            Short = true;
            _pos = payload.Length;
            return default;
        }
        var b = payload.AsSpan(_pos, n);
        _pos += n;
        return b;
    }

    public uint U32()
    {
        var b = Bytes(4);
        return b.IsEmpty ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    public ulong U64()
    {
        var b = Bytes(8);
        return b.IsEmpty ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(b);
    }

    public string String()
    {
        uint n = U32();
        if (n > payload.Length - _pos)
        {
            Short = true;
            _pos = payload.Length;
            return "";
        }
        return Encoding.UTF8.GetString(Bytes((int)n));
    }

    public string[] Strings()
    {
        uint n = U32();
        var list = new List<string>();
        for (uint i = 0; i < n; i++)
        {
            var s = String();
            if (Short) return [];
            list.Add(s);
        }
        return [.. list];
    }

    public byte[] Rest()
    {
        var b = payload.AsSpan(_pos).ToArray();
        _pos = payload.Length;
        return b;
    }
}

/// <summary>The process ended (it was killed, or its machine stopped) before the request was answered.</summary>
internal sealed class SessionClosedException(string message) : IOException(message);

/// <summary>
/// The host's end of one guest process that runs a host program: its Start, then requests with
/// replies that may come in any order.
/// </summary>
internal sealed class HostProgramSession
{
    private readonly Stream _conn;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<(uint Errno, byte[] Result)>> _waiting = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _done = new();
    private uint _last;
    private Exception? _cause;

    public string File { get; private init; } = "";
    public string[] Args { get; private init; } = [];
    public string[] Env { get; private init; } = [];
    public uint Pid { get; private init; }
    public uint ParentPid { get; private init; }
    public uint Uid { get; private init; }
    public uint EffectiveUid { get; private init; }
    public uint Gid { get; private init; }
    public uint EffectiveGid { get; private init; }

    private HostProgramSession(Stream conn) => _conn = conn;

    /// <summary>Cancelled once the connection ends: the guest process is gone.</summary>
    public CancellationToken Done => _done.Token;

    /// <summary>Reads the Start frame of a guest process's connection.</summary>
    public static HostProgramSession Accept(Stream conn)
    {
        var (op, _, payload) = ReadFrame(conn);
        if (op != Wire.Start) throw new IOException($"hostprog: the connection starts with operation {op}");
        var d = new WireDecoder(payload);
        uint v = d.U32();
        if (v != Wire.Version && !d.Short) throw new IOException($"hostprog: protocol version {v}, not {Wire.Version}");
        var s = new HostProgramSession(conn)
        {
            File = d.String(),
            Pid = d.U32(),
            ParentPid = d.U32(),
            Uid = d.U32(),
            EffectiveUid = d.U32(),
            Gid = d.U32(),
            EffectiveGid = d.U32(),
            Args = d.Strings(),
            Env = d.Strings(),
        };
        if (d.Short) throw new IOException("hostprog: the start of the connection is cut short");
        return s;
    }

    internal static (uint Op, uint Id, byte[] Payload) ReadFrame(Stream conn)
    {
        Span<byte> header = stackalloc byte[Wire.HeaderBytes];
        conn.ReadExactly(header);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (size > Wire.MaxFrame) throw new IOException($"hostprog: a frame of {size} bytes");
        // The payload's memory follows what arrives, not what the header announces: a guest that
        // announces a large frame and sends little of it holds little.
        var payload = new byte[Math.Min(size, 64u << 10)];
        int got = 0;
        while (got < size)
        {
            if (got == payload.Length) Array.Resize(ref payload, (int)Math.Min(size, (uint)payload.Length * 2));
            int n = conn.Read(payload, got, payload.Length - got);
            if (n == 0) throw new EndOfStreamException($"hostprog: a frame cut short after {got} of its {size} bytes");
            got += n;
        }
        return (BinaryPrimitives.ReadUInt32LittleEndian(header), BinaryPrimitives.ReadUInt32LittleEndian(header[4..]), payload);
    }

    /// <summary>Starts taking the replies, on a thread of their own, until the connection ends.</summary>
    public void Serve()
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var (op, id, payload) = ReadFrame(_conn);
                    if (op != Wire.Reply) throw new IOException($"hostprog: operation {op} where a reply belongs");
                    // A reply too short to hold its error number ends the session before its
                    // request is taken from those waiting, so that the request fails with the rest.
                    if (payload.Length < 4) throw new IOException("hostprog: a reply without its error number");
                    if (!_waiting.TryRemove(id, out var asked)) throw new IOException("hostprog: a reply to no request");
                    asked.TrySetResult((BinaryPrimitives.ReadUInt32LittleEndian(payload), payload[4..]));
                }
            }
            catch (Exception e)
            {
                _cause = e;
            }
            _done.Cancel();
            foreach (var id in _waiting.Keys)
                if (_waiting.TryRemove(id, out var asked)) asked.TrySetException(Closed());
            _conn.Dispose();
        })
        { IsBackground = true, Name = "host program" };
        thread.Start();
    }

    private SessionClosedException Closed() => new($"the guest process is gone{(_cause is null ? "" : ": " + _cause.Message)}");

    /// <summary>Sends a request and waits for its reply: the error number and the result.</summary>
    public async Task<(uint Errno, byte[] Result)> RequestAsync(uint op, byte[] payload, ReadOnlyMemory<byte> data = default)
    {
        if (payload.Length + data.Length > Wire.MaxFrame) throw new ArgumentException($"a request of {payload.Length + data.Length} bytes is larger than a frame");
        var asked = new TaskCompletionSource<(uint, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id = Interlocked.Increment(ref _last);
        _waiting[id] = asked;
        if (_done.IsCancellationRequested)
        {
            _waiting.TryRemove(id, out _);
            throw Closed();
        }
        try
        {
            await WriteFrameAsync(op, id, payload, data).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _waiting.TryRemove(id, out _);
            throw Closed();
        }
        return await asked.Task.ConfigureAwait(false);
    }

    /// <summary>Ends the guest process with a status, after writing message to its standard error.</summary>
    public async Task ExitAsync(uint status, string message)
    {
        try
        {
            await WriteFrameAsync(Wire.Exit, 0, new WireEncoder().U32(status).ToArray(), Encoding.UTF8.GetBytes(message)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The process is gone already: nothing waits for its end.
        }
        _conn.Dispose();
    }

    private async Task WriteFrameAsync(uint op, uint id, byte[] payload, ReadOnlyMemory<byte> data)
    {
        var frame = new byte[Wire.HeaderBytes + payload.Length + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), (uint)(payload.Length + data.Length));
        payload.CopyTo(frame, Wire.HeaderBytes);
        data.Span.CopyTo(frame.AsSpan(Wire.HeaderBytes + payload.Length));
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await _conn.WriteAsync(frame).ConfigureAwait(false);
            await _conn.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }
}
