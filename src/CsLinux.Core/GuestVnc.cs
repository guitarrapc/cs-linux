using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace CsLinux;

/// <summary>
/// The display of a guest that draws not on <c>/dev/fb0</c> but for a VNC server of its own
/// (Android, a desktop under Xvnc or wayvnc): a client of that server (RFB 3.8, RFC 6143) whose
/// picture takes <see cref="GuestDisplay"/> over while it is connected, and which gets the
/// display's keys and pointer. See <see cref="MachineConfig.DisplayVncPort"/>.
/// </summary>
/// <remarks>What comes from the server is the guest's: every length and rectangle is checked.</remarks>
internal sealed class GuestVnc : IScanout
{
    private const int MaxSide = 8192, MaxText = 1 << 20, MaxQueued = 4096;
    /// <summary>The most pixels of a picture (4096x4096, 64 MiB): each side alone may be longer.</summary>
    internal const int MaxPixels = 4096 * 4096;
    /// <summary>The least time between two new sizes: each clears a picture.</summary>
    private static readonly TimeSpan s_resizeEvery = TimeSpan.FromMilliseconds(100);
    private const int EncodingRaw = 0, EncodingDesktopSize = -223;

    private readonly GuestDisplay _display;
    private readonly object _lock = new();
    private readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueued) { SingleReader = true });
    /// <summary>The picture, in the first <see cref="Bytes"/>: a smaller one keeps the buffer.</summary>
    private byte[] _picture = [];
    private long _resizedAt;
    private int _width, _height;
    private int _x, _y, _buttons;
    private bool _shift;
    /// <summary>What each key held down was sent as: shift may have changed by its release.</summary>
    private readonly Dictionary<int, uint> _down = [];

    private GuestVnc(GuestDisplay display, int width, int height)
    {
        _display = display;
        Resize(width, height);
    }

    private int Bytes => _width * _height * 4;

    /// <summary>Connects to the server on the guest's port as soon as there is one, and again when it ends, until the machine does.</summary>
    internal static async Task RunAsync(Machine machine, GuestDisplay display, int port)
    {
        var done = machine.Done;
        while (!done.IsCancellationRequested)
        {
            try
            {
                await using var stream = await machine.DialAsync("tcp", $"127.0.0.1:{port}", done).ConfigureAwait(false);
                await ServeAsync(stream, display, done).ConfigureAwait(false);
            }
            catch (Exception) when (!done.IsCancellationRequested)
            {
                // No server there yet, or its end: the display goes on without it.
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                await Task.Delay(500, done).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>A session with the server at the other end of <paramref name="stream"/>, until it ends or breaks the protocol.</summary>
    internal static async Task ServeAsync(Stream stream, GuestDisplay display, CancellationToken ct)
    {
        var (width, height) = await HandshakeAsync(stream, ct).ConfigureAwait(false);
        var vnc = new GuestVnc(display, width, height);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Pixels as the display has them (B, G, R, X in memory), in rectangles without compression:
        // the connection is this process's memory.
        await stream.WriteAsync(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        var encodings = new byte[12];
        encodings[0] = 2;
        encodings[3] = 2;
        BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(4), EncodingRaw);
        BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(8), EncodingDesktopSize);
        await stream.WriteAsync(encodings, ct).ConfigureAwait(false);
        vnc.Request(incremental: false);
        var sending = vnc.SendLoop(stream, ended.Token);
        display.SetRemote(vnc);
        try
        {
            await vnc.ReceiveLoop(stream, ct).ConfigureAwait(false);
        }
        finally
        {
            display.SetRemote(null);
            ended.Cancel();
            await sending.ConfigureAwait(false);
        }
    }

    private static async Task<(int Width, int Height)> HandshakeAsync(Stream stream, CancellationToken ct)
    {
        var b = new byte[24];
        await stream.ReadExactlyAsync(b.AsMemory(0, 12), ct).ConfigureAwait(false);
        if (!b.AsSpan(0, 4).SequenceEqual("RFB "u8)) throw new InvalidDataException("not a VNC server");
        // 3.3 and 3.7 have other handshakes; a server of 3.8 or later takes 3.8.
        if (string.CompareOrdinal(Encoding.ASCII.GetString(b, 4, 7), "003.008") < 0) throw new NotSupportedException("a VNC server older than RFB 3.8");
        await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(b.AsMemory(0, 1), ct).ConfigureAwait(false);
        var security = new byte[b[0]];
        await stream.ReadExactlyAsync(security, ct).ConfigureAwait(false);
        const byte None = 1;
        if (Array.IndexOf(security, None) < 0) throw new NotSupportedException("the VNC server asks for a password");
        await stream.WriteAsync(new byte[] { None }, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(b.AsMemory(0, 4), ct).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32BigEndian(b) != 0) throw new InvalidDataException("the VNC server refused the client");
        // Shared: other viewers of the server stay.
        await stream.WriteAsync(new byte[] { 1 }, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(b, ct).ConfigureAwait(false);
        await SkipAsync(stream, BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(20)), ct).ConfigureAwait(false);
        return (BinaryPrimitives.ReadUInt16BigEndian(b), BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)));
    }

    private static async Task SkipAsync(Stream stream, uint bytes, CancellationToken ct)
    {
        if (bytes > MaxText) throw new InvalidDataException("the VNC server sent a text without end");
        await stream.ReadExactlyAsync(new byte[bytes], ct).ConfigureAwait(false);
    }

    private async Task ReceiveLoop(Stream stream, CancellationToken ct)
    {
        var b = new byte[12];
        while (true)
        {
            await stream.ReadExactlyAsync(b.AsMemory(0, 1), ct).ConfigureAwait(false);
            switch (b[0])
            {
                case 0: // FramebufferUpdate
                    await stream.ReadExactlyAsync(b.AsMemory(0, 3), ct).ConfigureAwait(false);
                    bool resized = false;
                    for (int left = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(1)); left > 0; left--)
                    {
                        // A new size is an update's last rectangle (RFC 6143, 7.8.2).
                        if (resized) throw new InvalidDataException("the VNC server drew after a new size");
                        resized = await RectangleAsync(stream, b, ct).ConfigureAwait(false);
                    }
                    Request(incremental: !resized);
                    break;
                case 1: // SetColourMapEntries: true colour has none
                    await stream.ReadExactlyAsync(b.AsMemory(0, 5), ct).ConfigureAwait(false);
                    await SkipAsync(stream, BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(3)) * 6u, ct).ConfigureAwait(false);
                    break;
                case 2: // Bell
                    break;
                case 3: // ServerCutText
                    await stream.ReadExactlyAsync(b.AsMemory(0, 7), ct).ConfigureAwait(false);
                    await SkipAsync(stream, BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(3)), ct).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidDataException($"the VNC server sent a message of kind {b[0]}");
            }
        }
    }

    /// <summary>Takes one rectangle of an update; true when it was a new size of the picture.</summary>
    private async Task<bool> RectangleAsync(Stream stream, byte[] b, CancellationToken ct)
    {
        await stream.ReadExactlyAsync(b, ct).ConfigureAwait(false);
        int x = BinaryPrimitives.ReadUInt16BigEndian(b), y = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2));
        int w = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(4)), h = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(6));
        switch (BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(8)))
        {
            case EncodingDesktopSize:
                if (w == _width && h == _height) return true;
                if (_resizedAt != 0 && s_resizeEvery - Stopwatch.GetElapsedTime(_resizedAt) is { Ticks: > 0 } wait) await Task.Delay(wait, ct).ConfigureAwait(false);
                lock (_lock) Resize(w, h);
                _resizedAt = Stopwatch.GetTimestamp();
                _display.RemoteResized(this);
                return true;
            case EncodingRaw:
                if (x + w > _width || y + h > _height) throw new InvalidDataException("the VNC server drew outside its picture");
                if (w == 0 || h == 0) return false;
                // As many rows at a time as fit a buffer, so that a frame is not held back by its last row.
                int rows = Math.Max(1, (256 << 10) / (w * 4));
                var data = new byte[Math.Min(rows, h) * w * 4];
                for (int done = 0; done < h;)
                {
                    int n = Math.Min(rows, h - done);
                    await stream.ReadExactlyAsync(data.AsMemory(0, n * w * 4), ct).ConfigureAwait(false);
                    lock (_lock)
                        for (int r = 0; r < n; r++) data.AsSpan(r * w * 4, w * 4).CopyTo(_picture.AsSpan(((y + done + r) * _width + x) * 4));
                    done += n;
                }
                return false;
            default:
                throw new InvalidDataException("the VNC server used an encoding it was not offered");
        }
    }

    private void Resize(int width, int height)
    {
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide || width * height > MaxPixels) throw new InvalidDataException($"a VNC server's picture of {width}x{height}");
        (_width, _height) = (width, height);
        if (_picture.Length < Bytes) _picture = new byte[Bytes];
        else _picture.AsSpan(0, Bytes).Clear();
    }

    private void Request(bool incremental)
    {
        var m = new byte[10];
        m[0] = 3;
        m[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)_width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(8), (ushort)_height);
        _out.Writer.TryWrite(m);
    }

    private async Task SendLoop(Stream stream, CancellationToken ct)
    {
        try
        {
            await foreach (var m in _out.Reader.ReadAllAsync(ct).ConfigureAwait(false)) await stream.WriteAsync(m, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection ended: the receiving side says so.
        }
    }

    // ------------------------------------------------------------------ the display's side

    public DisplayMode? Mode
    {
        get { lock (_lock) return new DisplayMode(_width, _height, _width * 4, false); }
    }

    public DisplayMode? Read(Span<byte> bgra)
    {
        lock (_lock)
        {
            if (bgra.Length < Bytes) return null;
            _picture.AsSpan(0, Bytes).CopyTo(bgra);
            return new DisplayMode(_width, _height, _width * 4, false);
        }
    }

    /// <summary>A key of the display by its Linux key code; false for one VNC has no name for.</summary>
    internal bool Key(int code, bool down)
    {
        uint symbol;
        if (!down)
        {
            if (!_down.Remove(code, out symbol)) return false;
        }
        else if ((symbol = KeySymbol(code, _shift)) == 0) return false;
        else _down[code] = symbol;
        if (code is 42 or 54) _shift = down;
        var m = new byte[8];
        m[0] = 4;
        m[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), symbol);
        return _out.Writer.TryWrite(m);
    }

    /// <summary>Moves the pointer to (x, y), each from 0 to 1 across the picture.</summary>
    internal bool MoveTo(double x, double y)
    {
        lock (_lock)
        {
            int nx = Math.Clamp((int)(x * _width), 0, _width - 1), ny = Math.Clamp((int)(y * _height), 0, _height - 1);
            if (nx == _x && ny == _y) return true;
            (_x, _y) = (nx, ny);
            return Pointer(_buttons);
        }
    }

    internal bool Button(int code, bool down)
    {
        int bit = code switch { GuestDisplay.BtnLeft => 1, GuestDisplay.BtnMiddle => 2, GuestDisplay.BtnRight => 4, _ => 0 };
        if (bit == 0) return false;
        lock (_lock)
        {
            _buttons = down ? _buttons | bit : _buttons & ~bit;
            return Pointer(_buttons);
        }
    }

    /// <summary>A wheel click is a button's press and release: 4 up, 5 down, 6 left, 7 right.</summary>
    internal bool Wheel(int dy, int dx)
    {
        lock (_lock)
        {
            bool sent = true;
            for (int i = Math.Min(Math.Abs(dy), 20); i > 0; i--) sent &= Pointer(_buttons | (dy > 0 ? 8 : 16)) & Pointer(_buttons);
            for (int i = Math.Min(Math.Abs(dx), 20); i > 0; i--) sent &= Pointer(_buttons | (dx > 0 ? 64 : 32)) & Pointer(_buttons);
            return sent;
        }
    }

    private bool Pointer(int buttons)
    {
        var m = new byte[6];
        m[0] = 5;
        m[1] = (byte)buttons;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(2), (ushort)_x);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(4), (ushort)_y);
        return _out.Writer.TryWrite(m);
    }

    /// <summary>The X key symbol (keysymdef.h) of a Linux key code on a US keyboard, which is what VNC calls a key; 0 for none.</summary>
    internal static uint KeySymbol(int code, bool shift)
    {
        // The keys that type, by rows of consecutive codes: KEY_1.., KEY_Q.., KEY_A.., KEY_BACKSLASH...
        foreach (var (first, plain, shifted) in s_rows)
            if (code >= first && code < first + plain.Length) return (shift ? shifted : plain)[code - first];
        return code switch
        {
            1 => 0xff1b, 14 => 0xff08, 15 => 0xff09, 28 => 0xff0d, 57 => ' ',
            29 => 0xffe3, 97 => 0xffe4, 42 => 0xffe1, 54 => 0xffe2, 56 => 0xffe9, 100 => 0xffea, 125 => 0xffeb, 126 => 0xffec, 127 => 0xff67,
            58 => 0xffe5, 69 => 0xff7f, 70 => 0xff14, 99 => 0xff61, 119 => 0xff13,
            >= 59 and <= 68 => 0xffbe + (uint)(code - 59), 87 => 0xffc8, 88 => 0xffc9,
            102 => 0xff50, 103 => 0xff52, 104 => 0xff55, 105 => 0xff51, 106 => 0xff53, 107 => 0xff57, 108 => 0xff54, 109 => 0xff56, 110 => 0xff63, 111 => 0xffff,
            // The keypad.
            >= 71 and <= 73 => 0xffb7 + (uint)(code - 71), >= 75 and <= 77 => 0xffb4 + (uint)(code - 75), >= 79 and <= 81 => 0xffb1 + (uint)(code - 79),
            82 => 0xffb0, 83 => 0xffae, 55 => 0xffaa, 74 => 0xffad, 78 => 0xffab, 96 => 0xff8d, 98 => 0xffaf,
            _ => 0,
        };
    }

    private static readonly (int First, string Plain, string Shifted)[] s_rows =
    [
        (2, "1234567890-=", "!@#$%^&*()_+"),
        (16, "qwertyuiop[]", "QWERTYUIOP{}"),
        (30, "asdfghjkl;'`", "ASDFGHJKL:\"~"),
        (43, "\\zxcvbnm,./", "|ZXCVBNM<>?"),
        (86, "<", ">"),
    ];
}
