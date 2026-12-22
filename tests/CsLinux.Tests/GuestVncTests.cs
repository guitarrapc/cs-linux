using System.Buffers.Binary;
using System.IO.Pipelines;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The display of a guest that draws for a VNC server of its own (<see cref="MachineConfig.DisplayVncPort"/>).</summary>
public sealed class GuestVncTests
{
    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => read.ReadAsync(buffer, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => write.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { read.Dispose(); write.Dispose(); }
    }

    private static (Stream Client, Stream Server) Pair()
    {
        Pipe a = new(), b = new();
        return (new Duplex(a.Reader.AsStream(), b.Writer.AsStream()), new Duplex(b.Reader.AsStream(), a.Writer.AsStream()));
    }

    private static async Task<byte[]> Take(Stream s, int n, CancellationToken ct)
    {
        var b = new byte[n];
        await s.ReadExactlyAsync(b, ct);
        return b;
    }

    /// <summary>A server's side of the handshake, up to the client's first request for a frame.</summary>
    private static async Task Greet(Stream s, int width, int height, CancellationToken ct)
    {
        await s.WriteAsync("RFB 003.008\n"u8.ToArray(), ct);
        Assert.Equal("RFB 003.008\n"u8.ToArray(), await Take(s, 12, ct));
        await s.WriteAsync(new byte[] { 2, 2, 1 }, ct);
        Assert.Equal(new byte[] { 1 }, await Take(s, 1, ct));
        await s.WriteAsync(new byte[4], ct);
        await Take(s, 1, ct);
        var init = new byte[24 + 3];
        BinaryPrimitives.WriteUInt16BigEndian(init, (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), (ushort)height);
        init[23] = 3;
        await s.WriteAsync(init, ct);
        var format = await Take(s, 20, ct);
        Assert.Equal((32, 16, 8, 0), (format[4], format[14], format[15], format[16]));
        await Take(s, 12, ct);
        Assert.Equal(Request(false, width, height), await Take(s, 10, ct));
    }

    private static byte[] Request(bool incremental, int width, int height) =>
        [3, incremental ? (byte)1 : (byte)0, 0, 0, 0, 0, (byte)(width >> 8), (byte)width, (byte)(height >> 8), (byte)height];

    private static byte[] Rectangle(int x, int y, int w, int h, int encoding, params byte[] data)
    {
        var b = new byte[16 + data.Length];
        b[3] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), (ushort)h);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(12), encoding);
        data.CopyTo(b, 16);
        return b;
    }

    private static Machine NotStarted() => new(new MachineConfig { Display = new DisplaySize(320, 200) });

    [Fact]
    public async Task PictureAndInput()
    {
        using var m = NotStarted();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        var display = m.Display!;
        var (client, server) = Pair();
        var session = GuestVnc.ServeAsync(client, display, ct);
        await Greet(server, 4, 2, ct);

        await server.WriteAsync(Rectangle(1, 1, 2, 1, 0, 1, 2, 3, 0, 4, 5, 6, 0), ct);
        Assert.Equal(Request(true, 4, 2), await Take(server, 10, ct));
        var frame = new byte[4 * 2 * 4];
        Assert.Equal(new DisplayMode(4, 2, 16, false), display.ReadFrame(frame));
        Assert.Equal(new byte[] { 0, 0, 0, 0, 1, 2, 3, 0, 4, 5, 6, 0, 0, 0, 0, 0 }, frame[16..]);
        Assert.Equal(InputDevices.Keyboard | InputDevices.Tablet, display.OpenDevices);

        // Shift, A, and A's release after shift's: the same symbol goes up that went down.
        Assert.True(display.Key(42, true));
        Assert.True(display.Key(30, true));
        display.Key(42, false);
        display.Key(30, false);
        Assert.False(display.Key(30, false));
        Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0xff, 0xe1, 4, 1, 0, 0, 0, 0, 0, (byte)'A', 4, 0, 0, 0, 0, 0, 0xff, 0xe1, 4, 0, 0, 0, 0, 0, 0, (byte)'A' },
            await Take(server, 32, ct));

        Assert.True(display.MoveTo(0.5, 0.99));
        Assert.True(display.TabletButton(GuestDisplay.BtnLeft, true));
        Assert.True(display.Wheel(-1));
        display.ReleaseAll();
        Assert.Equal(new byte[] { 5, 0, 0, 2, 0, 1, 5, 1, 0, 2, 0, 1, 5, 17, 0, 2, 0, 1, 5, 1, 0, 2, 0, 1, 5, 0, 0, 2, 0, 1 }, await Take(server, 30, ct));

        // A new size (the device was turned): all of it is asked for again.
        int generation = display.Generation;
        await server.WriteAsync(Rectangle(0, 0, 2, 4, -223), ct);
        Assert.Equal(Request(false, 2, 4), await Take(server, 10, ct));
        Assert.Equal(new DisplayMode(2, 4, 8, false), display.Mode);
        Assert.NotEqual(generation, display.Generation);

        // The server's end gives the display back to the guest's own framebuffer.
        server.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => session);
        Assert.Null(display.Mode);
        Assert.Equal(InputDevices.None, display.OpenDevices);
    }

    [Theory]
    [InlineData(3, 0, 2, 1, 0)] // past the right edge
    [InlineData(0, 2, 1, 1, 0)] // below the picture
    [InlineData(0, 0, 65535, 65535, -223)] // 16 GiB of picture
    [InlineData(0, 0, 8192, 8192, -223)] // 256 MiB of picture
    [InlineData(0, 0, 1, 1, 7)] // an encoding nobody offered
    public async Task AServerThatBreaksTheProtocolIsLeft(int x, int y, int w, int h, int encoding)
    {
        using var m = NotStarted();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (client, server) = Pair();
        var session = GuestVnc.ServeAsync(client, m.Display!, cts.Token);
        await Greet(server, 4, 2, cts.Token);
        await server.WriteAsync(Rectangle(x, y, w, h, encoding), cts.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => session);
        Assert.Null(m.Display!.Mode);
    }

    [Fact]
    public async Task ANewSizeEndsAnUpdate()
    {
        using var m = NotStarted();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (client, server) = Pair();
        var session = GuestVnc.ServeAsync(client, m.Display!, cts.Token);
        await Greet(server, 4, 2, cts.Token);
        // Two rectangles, each a new size.
        byte[] first = Rectangle(0, 0, 64, 64, -223), second = Rectangle(0, 0, 128, 128, -223)[4..];
        first[3] = 2;
        await server.WriteAsync(first.Concat(second).ToArray(), cts.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => session);
    }

    [Fact]
    public async Task NewSizesTakeTheirTime()
    {
        using var m = NotStarted();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        var (client, server) = Pair();
        var session = GuestVnc.ServeAsync(client, m.Display!, ct);
        await Greet(server, 1024, 1024, ct);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 10; i++)
        {
            int side = i % 2 == 0 ? 1000 : 1024;
            await server.WriteAsync(Rectangle(0, 0, side, side, -223), ct);
            Assert.Equal(Request(false, side, side), await Take(server, 10, ct));
        }
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) > TimeSpan.FromMilliseconds(800));

        // The smaller picture is all of what is read, and starts black.
        await server.WriteAsync(Rectangle(0, 0, 1, 1, 0, 1, 2, 3, 0), ct);
        Assert.Equal(Request(true, 1024, 1024), await Take(server, 10, ct));
        await server.WriteAsync(Rectangle(0, 0, 2, 1, -223), ct);
        Assert.Equal(Request(false, 2, 1), await Take(server, 10, ct));
        var frame = new byte[8];
        Assert.Equal(new DisplayMode(2, 1, 8, false), m.Display!.ReadFrame(frame));
        Assert.Equal(new byte[8], frame);
        server.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => session);
    }

    [Fact]
    public async Task TheMachineFindsTheServerInItsGuest()
    {
        using var m = new Machine(new MachineConfig { Display = DisplaySize.Default, DisplayVncPort = 5901, ExecTimeout = TimeSpan.FromSeconds(60) });
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        // A server that says everything it has to say at once, whatever the client asks: 2x1, one picture.
        var said = "RFB 003.008\\n\\001\\001\\000\\000\\000\\000" +
            "\\000\\002\\000\\001" + string.Concat(Enumerable.Repeat("\\000", 20)) +
            "\\000\\000\\000\\001\\000\\000\\000\\000\\000\\002\\000\\001\\000\\000\\000\\000\\011\\010\\007\\000\\006\\005\\004\\000";
        var server = m.ExecAsync(new GuestCommand("sh", "-c", $"(printf '{said}'; sleep 60) | nc -l -p 5901 >/dev/null"), cts.Token);
        var frame = new byte[8];
        while (m.Display!.ReadFrame(frame) is not { Width: 2 } || frame[0] == 0) await Task.Delay(50, cts.Token);
        Assert.Equal(new byte[] { 9, 8, 7, 0, 6, 5, 4, 0 }, frame);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
    }

    [Fact]
    public void KeysAreAUsKeyboards()
    {
        Assert.Equal('/', GuestVnc.KeySymbol(53, false));
        Assert.Equal('?', GuestVnc.KeySymbol(53, true));
        Assert.Equal('_', GuestVnc.KeySymbol(12, true));
        Assert.Equal('~', GuestVnc.KeySymbol(41, true));
        Assert.Equal(0xffc7u, GuestVnc.KeySymbol(68, false)); // F10
        Assert.Equal(0xffb7u, GuestVnc.KeySymbol(71, false)); // keypad 7
        Assert.Equal(0u, GuestVnc.KeySymbol(0x2c0, false));
    }
}
