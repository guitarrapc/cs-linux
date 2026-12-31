using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CsLinux.Sandbox;

/// <summary>
/// What a machine and its engine process say to each other: messages of an operation, a length and
/// that many bytes, over a stream socket. The seam is the kernel's devices: AF_VSOCK packets,
/// Ethernet frames, the console's bytes and disk sectors, which the machine's side has always taken
/// from an untrusted guest. Everything with a policy (shared directories, network rules, host
/// programs, disks' files) stays in the machine's process.
/// </summary>
internal static class EngineWire
{
    public const int HeaderBytes = 8;

    /// <summary>The largest message either side takes. A snapshot's memory goes in pieces of <see cref="MemoryPiece"/>.</summary>
    public const int MaxMessage = 1 << 20;
    /// <summary>The start message holds an initramfs.</summary>
    public const int MaxStart = 1 << 30;
    public const int MemoryPiece = 512 << 10;

    /// <summary>The largest packet and frame an engine sends: the drivers' own limits, with room.</summary>
    public const int MaxPacket = VsockHost.HeaderSize + (64 << 10), MaxFrame = 64 << 10;

    // To the engine. Snapshot and Trim carry the request's number (u64), which every reply to them starts with.
    public const uint Start = 1, Memory = 2, MemoryEnd = 3, Packet = 4, Frame = 5, Input = 6, Snapshot = 7, Trim = 8, Stats = 9, Run = 10;

    // From the engine.
    public const uint Ready = 64, Failed = 65, GuestReady = 66, GuestPacket = 67, GuestFrame = 68, Console = 69, Exit = 70, Fault = 71,
        SnapshotMemory = 72, SnapshotDone = 73, SnapshotFailed = 74, TrimDone = 75, StatsReply = 76;

    /// <summary>The bytes of a snapshot's or a trim's number, and those in front of a snapshot piece's pages: the number and the offset.</summary>
    public const int NumberBytes = 8, PieceBytes = NumberBytes + 8;

    /// <summary>A disk request: operation, device, offset, length (24 bytes); a write's data follows. The answer: errno or 0, length; a read's data follows.</summary>
    public const int DiskRequestBytes = 24, DiskReplyBytes = 8, MaxDiskTransfer = 1 << 20;
    public const uint DiskRead = 1, DiskWrite = 2, DiskFlush = 3;

    /// <summary>The variable that makes a process an engine: "control,disks,snapshot" as descriptor numbers (-1: none).</summary>
    public const string Variable = "CSLINUX_ENGINE";

    public static void Header(Span<byte> at, uint op, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(at, op);
        BinaryPrimitives.WriteUInt32LittleEndian(at[4..], (uint)length);
    }

    /// <summary>A message of a few parts, whole.</summary>
    public static byte[] Message(uint op, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b = default)
    {
        var m = new byte[HeaderBytes + a.Length + b.Length];
        Header(m, op, a.Length + b.Length);
        a.CopyTo(m.AsSpan(HeaderBytes));
        b.CopyTo(m.AsSpan(HeaderBytes + a.Length));
        return m;
    }

    /// <summary>A message written by <paramref name="body"/>.</summary>
    public static byte[] Message(uint op, Action<BinaryWriter> body)
    {
        using var ms = new MemoryStream();
        ms.Position = HeaderBytes;
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) body(w);
        var m = ms.ToArray();
        Header(m, op, m.Length - HeaderBytes);
        return m;
    }

    public static BinaryReader Reader(ReadOnlySpan<byte> message) => new(new MemoryStream(message.ToArray()), System.Text.Encoding.UTF8);

    public static void Write(BinaryWriter w, in GuestJitStats s)
    {
        w.Write(s.Enabled);
        w.Write(s.Compiled);
        w.Write(s.Live);
        w.Write(s.Freed);
        w.Write(s.Refused);
        w.Write(s.WasmBytes);
        w.Write(s.CompileTime.Ticks);
        w.Write(s.CodeBytes);
        w.Write(s.Resets);
        w.Write(s.GuestInstructions);
        w.Write(s.NativeInstructions);
        w.Write(s.InterpretedInstructions);
        w.Write(s.FirstTierInstructions);
    }

    /// <summary>Reads a string, whose length may be no length.</summary>
    public static string ReadText(BinaryReader r)
    {
        try
        {
            return r.ReadString();
        }
        catch (FormatException e)
        {
            throw new InvalidDataException("a text with no length", e);
        }
    }

    public static GuestJitStats ReadJitStats(BinaryReader r) =>
        new(r.ReadBoolean(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt64(), new TimeSpan(r.ReadInt64()))
        {
            CodeBytes = r.ReadInt64(), Resets = r.ReadInt64(), GuestInstructions = r.ReadInt64(), NativeInstructions = r.ReadInt64(), InterpretedInstructions = r.ReadInt64(), FirstTierInstructions = r.ReadInt64(),
        };

    public static void Write(BinaryWriter w, MachineSnapshot.BalloonState? balloon)
    {
        w.Write(balloon is not null);
        if (balloon is not { } b) return;
        w.Write(b.Transport.Device);
        w.Write(b.Transport.Status);
        w.Write(b.Transport.Features);
        w.Write(b.Actual);
        w.Write(b.Transport.Queues.Length);
        foreach (var q in b.Transport.Queues)
        {
            w.Write(q.Index);
            w.Write(q.Num);
            w.Write(q.Desc);
            w.Write(q.Avail);
            w.Write(q.Used);
            w.Write(q.LastAvail);
        }
    }

    public static MachineSnapshot.BalloonState? ReadBalloon(BinaryReader r)
    {
        if (!r.ReadBoolean()) return null;
        int device = r.ReadInt32(), status = r.ReadInt32();
        ulong features = r.ReadUInt64();
        uint actual = r.ReadUInt32();
        int n = r.ReadInt32();
        if (n is < 0 or > 64) throw new InvalidDataException("a balloon has at most 64 queues");
        var queues = new Virtio.VirtqState[n];
        for (int i = 0; i < n; i++) queues[i] = new Virtio.VirtqState(r.ReadInt32(), r.ReadInt32(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt16());
        return new MachineSnapshot.BalloonState(new Virtio.VirtioDeviceState(device, status, features, queues), actual);
    }
}

/// <summary>
/// Descriptors read and written with the C library's calls: .NET's streams make calls of their own
/// (fstat, fcntl, epoll) that the engine's filter does not allow.
/// </summary>
internal static unsafe partial class Fd
{
    private const int EINTR = 4, EAGAIN = 11, MSG_DONTWAIT = 0x40, MSG_NOSIGNAL = 0x4000;

    /// <summary>Reads at most the buffer's length; 0 at the end, and also when the other side is gone.</summary>
    public static int Read(int fd, Span<byte> to)
    {
        fixed (byte* p = to)
            while (true)
            {
                nint n = read(fd, p, (nuint)to.Length);
                if (n >= 0) return (int)n;
                if (Marshal.GetLastPInvokeError() != EINTR) return 0;
            }
    }

    public static bool ReadExactly(int fd, Span<byte> to)
    {
        while (!to.IsEmpty)
        {
            int n = Read(fd, to);
            if (n == 0) return false;
            to = to[n..];
        }
        return true;
    }

    /// <summary>Writes all of it; false when the other side is gone.</summary>
    public static bool Write(int fd, ReadOnlySpan<byte> from)
    {
        fixed (byte* p = from)
            for (nint done = 0; done < from.Length;)
            {
                nint n = write(fd, p + done, (nuint)(from.Length - done));
                if (n >= 0) done += n;
                else if (Marshal.GetLastPInvokeError() != EINTR) return false;
            }
        return true;
    }

    /// <summary>Sends on a socket, without a SIGPIPE: how much was taken (with <paramref name="wait"/> false, maybe 0), or -1 when the other side is gone.</summary>
    public static int Send(int fd, ReadOnlySpan<byte> from, bool wait)
    {
        fixed (byte* p = from)
            while (true)
            {
                nint n = send(fd, p, (nuint)from.Length, MSG_NOSIGNAL | (wait ? 0 : MSG_DONTWAIT));
                if (n >= 0) return (int)n;
                int e = Marshal.GetLastPInvokeError();
                if (e == EAGAIN && !wait) return 0;
                if (e != EINTR) return -1;
            }
    }

    public static bool SendAll(int fd, ReadOnlySpan<byte> from)
    {
        while (!from.IsEmpty)
        {
            int n = Send(fd, from, wait: true);
            if (n < 0) return false;
            from = from[n..];
        }
        return true;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint write(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint send(int fd, byte* buffer, nuint count, int flags);
}

/// <summary>Reads the messages of a stream one after the other, many at a time where many wait.</summary>
internal sealed class MessageReader(int fd)
{
    private byte[] _buffer = new byte[256 << 10];
    private int _start, _end;

    /// <summary>The next message; its body is valid until the next call. False at the stream's end.</summary>
    /// <exception cref="InvalidDataException">A message longer than <paramref name="max"/>.</exception>
    public bool Next(out uint op, out ReadOnlySpan<byte> body, int max = EngineWire.MaxMessage)
    {
        op = 0;
        body = default;
        if (!Fill(EngineWire.HeaderBytes)) return false;
        op = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_start));
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_start + 4));
        if (length > (uint)max) throw new InvalidDataException($"a message of {length} bytes (operation {op})");
        if (!Fill(EngineWire.HeaderBytes + (int)length)) return false;
        body = _buffer.AsSpan(_start + EngineWire.HeaderBytes, (int)length);
        _start += EngineWire.HeaderBytes + (int)length;
        return true;
    }

    /// <summary>Whether <see cref="Next"/> has its answer without reading: a whole message, or one that is too long.</summary>
    public bool HasMessage => _end - _start >= EngineWire.HeaderBytes
        && BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_start + 4)) is var length
        && (length > EngineWire.MaxMessage || _end - _start - EngineWire.HeaderBytes >= (int)length);

    /// <summary>Has <see cref="Next"/> give the message it gave last, whose body has this length, again.</summary>
    public void Unread(int length) => _start -= EngineWire.HeaderBytes + length;

    private bool Fill(int need)
    {
        if (_end - _start >= need) return true;
        if (_buffer.Length - _start < need)
        {
            var to = need > _buffer.Length ? new byte[need] : _buffer;
            _buffer.AsSpan(_start, _end - _start).CopyTo(to);
            (_buffer, _start, _end) = (to, 0, _end - _start);
        }
        while (_end - _start < need)
        {
            int n = Fd.Read(fd, _buffer.AsSpan(_end));
            if (n == 0) return false;
            _end += n;
        }
        return true;
    }
}
