using System.Net;
using System.Net.WebSockets;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The display (kwfb), its input devices (kwinput) and the web viewer.</summary>
public sealed class DisplayTests
{
    private static async Task<(Machine Machine, Task<MachineExit> Run)> Boot(DisplaySize? size)
    {
        var m = new Machine(new MachineConfig { Display = size, ExecTimeout = TimeSpan.FromSeconds(60) });
        var run = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await m.ExecAsync(new GuestCommand("true"), cts.Token);
        return (m, run);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (int i = 0; i < 300 && !condition(); i++) await Task.Delay(100);
        Assert.True(condition(), what);
    }

    private sealed class FakeScanout : IScanout
    {
        public DisplayMode? Mode { get; set; }
        public DisplayMode? Read(Span<byte> bgra) => Mode;
    }

    /// <summary>A scanout kept but given a new mode (a resolution change) is signalled, not swallowed.</summary>
    [Fact]
    public void ModeChangeWithTheSameScanoutIsSignalled()
    {
        var display = new GuestDisplay(null!, new DisplaySize(1024, 768));
        var modes = new List<DisplayMode?>();
        display.ModeChanged += m => modes.Add(m);
        var scanout = new FakeScanout { Mode = new DisplayMode(1024, 768, 1024 * 4, false) };

        display.SetScanout(scanout);
        int afterOpen = display.Generation;
        Assert.Equal(scanout.Mode, display.Mode);

        // The same scanout instance, a different mode: the generation moves and the new mode is reported.
        scanout.Mode = new DisplayMode(1920, 1080, 1920 * 4, false);
        display.SetScanout(scanout);
        Assert.True(display.Generation > afterOpen, "the generation did not move on a resolution change");
        Assert.Equal(scanout.Mode, display.Mode);
        Assert.Equal([new DisplayMode(1024, 768, 1024 * 4, false), new DisplayMode(1920, 1080, 1920 * 4, false)], modes);

        // Closing twice signals once; a repeated close is nothing new.
        int before = display.Generation;
        display.SetScanout(null);
        display.SetScanout(null);
        Assert.Equal(before + 1, display.Generation);
    }

    [Fact]
    public async Task NoDisplayWithoutTheOption()
    {
        var (m, _) = await Boot(null);
        using var _m = m;
        Assert.Null(m.Display);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "test -e /dev/fb0 || echo none"));
        Assert.Equal("none\n", r.Stdout);
    }

    [Fact]
    public async Task FramebufferAndInput()
    {
        var (m, _) = await Boot(new DisplaySize(320, 200));
        using var _m = m;
        var display = m.Display!;
        Assert.Null(display.Mode);
        Assert.Equal(InputDevices.None, display.OpenDevices);

        // A program holds /dev/fb0 and the keyboard open, writes a pixel, and prints the first
        // key event it reads (type, code, value from struct input_event, after the 16-byte time).
        var script = "exec 3<>/dev/fb0; printf '\\001\\002\\003\\004' >&3; " +
            "head -c 24 /dev/input/event0 | od -An -tu2 -j16 -N6; sleep 1";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var exec = m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);

        await Until(() => display.Mode is not null, "the framebuffer is attached");
        var mode = display.Mode!.Value;
        Assert.Equal((320, 200), (mode.Width, mode.Height));
        var frame = new byte[mode.Width * mode.Height * 4];
        await Until(() => display.ReadFrame(frame) is not null && frame[0] == 1, "the pixel shows");
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, frame[..4]);

        await Until(() => display.OpenDevices.HasFlag(InputDevices.Keyboard), "the keyboard is open");
        Assert.True(display.Key(30, true));
        display.Key(30, false);
        var r = await exec;
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(new[] { "1", "30", "1" }, r.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        await Until(() => display.Mode is null, "the framebuffer is detached at the last close");
        Assert.False(display.Key(30, true), "no press while the keyboard is closed");
    }

    [Fact]
    public async Task SoundCardPlaysWhatTheGuestWrites()
    {
        var m = new Machine(new MachineConfig { Sound = true, ExecTimeout = TimeSpan.FromSeconds(60) });
        using var _m = m;
        _ = m.RunAsync();
        var card = m.Sound!;
        long bytes = 0;
        SoundFormat? format = null;
        var states = new List<string>();
        card.StateChanged += e => { lock (states) states.Add(e); };
        card.Played += (f, pcm) => { format = f; Interlocked.Add(ref bytes, pcm.Length); };
        // OSS's /dev/dsp defaults to 8000 Hz, 8 bit unsigned, mono: half a second of silence.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "head -c 4000 /dev/zero > /dev/dsp && echo ok"), cts.Token);
        Assert.Equal("ok\n", r.Stdout);
        Assert.Equal(new SoundFormat(8000, 1, 8), format);
        Assert.InRange(Interlocked.Read(ref bytes), 3000, 8000);
        lock (states) Assert.Equal(["open", "prepare", "start"], states.Take(3));
    }

    [Fact]
    public async Task VirtioGpuGivesAKmsDevice()
    {
        var m = new Machine(new MachineConfig { Display = new DisplaySize(800, 600), Gpu = true, ExecTimeout = TimeSpan.FromSeconds(60) });
        using var _m = m;
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c",
            "cat /sys/class/drm/card0/device/uevent | grep -c virtio; test -c /dev/dri/card0 && ls /sys/class/drm | grep -c card0-Virtual-1"), cts.Token);
        Assert.Equal("1\n1\n", r.Stdout);
    }

    [Fact]
    public async Task ViewerServesThePageAndRefusesOtherOrigins()
    {
        var (m, _) = await Boot(new DisplaySize(320, 200));
        using var _m = m;
        using var viewer = CsLinux.Viewer.DisplayViewer.Start(m, new IPEndPoint(IPAddress.Loopback, 0));
        using var http = new HttpClient();
        var page = await http.GetStringAsync(viewer.Address);
        Assert.Contains("<canvas", page);

        var ws = new Uri($"ws://{viewer.Address.Authority}/ws");
        using (var other = new ClientWebSocket())
        {
            other.Options.SetRequestHeader("Origin", "http://evil.example");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => other.ConnectAsync(ws, CancellationToken.None));
        }
        Assert.False(viewer.Shown.IsCompleted);
        using var own = new ClientWebSocket();
        own.Options.SetRequestHeader("Origin", $"http://{viewer.Address.Authority}");
        await own.ConnectAsync(ws, CancellationToken.None);
        // The first messages say which input devices are open (none), that there is no sound card,
        // no virtio-gpu 3D and no Wayland windows, and that nothing is shown.
        var buf = new byte[16];
        var first = await own.ReceiveAsync(buf, CancellationToken.None);
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0 }, buf[..first.Count]);
        Assert.True(viewer.Shown.IsCompleted);
        var second = await own.ReceiveAsync(buf, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0 }, buf[..second.Count]);
    }

    [Fact]
    public async Task GlStreamReachesThePage()
    {
        var m = new Machine(new MachineConfig { Display = new DisplaySize(320, 200), Gl = true, ExecTimeout = TimeSpan.FromSeconds(60) });
        using var _m = m;
        _ = m.RunAsync();
        using var viewer = CsLinux.Viewer.DisplayViewer.Start(m, new IPEndPoint(IPAddress.Loopback, 0));
        using var page = new ClientWebSocket();
        page.Options.SetRequestHeader("Origin", $"http://{viewer.Address.Authority}");
        await page.ConnectAsync(new Uri($"ws://{viewer.Address.Authority}/ws"), CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var buf = new byte[1 << 16];
        async Task<byte[]> Next(byte type)
        {
            while (true)
            {
                var r = await page.ReceiveAsync(buf, cts.Token);
                Assert.True(r.EndOfMessage);
                if (r.Count > 0 && buf[0] == type) return buf[1..r.Count];
            }
        }
        // The guest's forwarder connects: the page is told a stream starts, and answers READY
        // (u32 length 5, u32 client 0, u8 type 4) as unkernel's StreamHost does.
        await Next(6);
        await page.SendAsync(new byte[] { 8, 5, 0, 0, 0, 0, 0, 0, 0, 4 }, WebSocketMessageType.Binary, true, cts.Token);
        // On READY it makes its vtest socket and says so in a LOG frame (type 5).
        var text = new System.Text.StringBuilder();
        while (!text.ToString().Contains("ready"))
        {
            var d = await Next(5);
            for (int o = 0; o + 9 <= d.Length;)
            {
                int n = BitConverter.ToInt32(d, o);
                if (d[o + 8] == 5) text.Append(System.Text.Encoding.UTF8.GetString(d, o + 9, n - 5));
                o += 4 + n;
            }
        }
        var socket = await m.ExecAsync(new GuestCommand("sh", "-c", "test -S /tmp/.virgl_test && echo ok"), cts.Token);
        Assert.Equal("ok\n", socket.Stdout);
    }

    [Fact]
    public async Task WaylandLinkAndShmReadsGoToThePage()
    {
        var m = new Machine(new MachineConfig { Display = new DisplaySize(320, 200), Wayland = true, ExecTimeout = TimeSpan.FromSeconds(60) });
        using var _m = m;
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var cmdline = await m.ExecAsync(new GuestCommand("sh", "-c", "cat /proc/cmdline; test -c /dev/kwshm && echo shm"), cts.Token);
        Assert.Contains(" kw.wayland=1\n", cmdline.Stdout);
        Assert.EndsWith("shm\n", cmdline.Stdout);

        using var viewer = CsLinux.Viewer.DisplayViewer.Start(m, new IPEndPoint(IPAddress.Loopback, 0));
        using var http = new HttpClient();
        Assert.Contains("createWland", await http.GetStringAsync(new Uri(viewer.Address, "/wland.js")));
        var wasm = await http.GetByteArrayAsync(new Uri(viewer.Address, "/wland.wasm"));
        Assert.Equal("\0asm"u8.ToArray(), wasm[..4]);
        using var page = new ClientWebSocket();
        page.Options.SetRequestHeader("Origin", $"http://{viewer.Address.Authority}");
        await page.ConnectAsync(new Uri($"ws://{viewer.Address.Authority}/ws"), CancellationToken.None);
        var buf = new byte[1 << 16];
        async Task<byte[]> Next(byte type)
        {
            while (true)
            {
                var r = await page.ReceiveAsync(buf, cts.Token);
                if (r.Count > 0 && buf[0] == type) return buf[1..r.Count];
            }
        }
        Assert.Equal(1, (await Next(3))[3]);

        // The relay's port: a guest connection goes to the page, and the page's answer back.
        var exec = m.ExecAsync(new GuestCommand("sh", "-c", "(echo hello; sleep 10) | kwbox vsock connect 1023 2"), cts.Token);
        var open = await Next(13);
        var data = await Next(14);
        Assert.Equal(open, data[..4]);
        Assert.Equal("hello\n", System.Text.Encoding.ASCII.GetString(data, 4, data.Length - 4));
        await page.SendAsync((byte[])[13, .. open, .. "world\n"u8], WebSocketMessageType.Binary, true, cts.Token);
        await page.SendAsync((byte[])[14, .. open], WebSocketMessageType.Binary, true, cts.Token);
        Assert.Equal("world\n", (await exec).Stdout);

        // An shm read: two spans of an export, answered with their bytes in order.
        await m.ExecAsync(new GuestCommand("sh", "-c", "printf 0123456789abcdef > /dev/shm/px"), cts.Token);
        var info = await m.Shm!.OpenAsync("px", cts.Token);
        var req = new byte[11 + 24];
        req[0] = 15;
        BitConverter.TryWriteBytes(req.AsSpan(1), 77u);
        BitConverter.TryWriteBytes(req.AsSpan(5), (uint)info.Id);
        BitConverter.TryWriteBytes(req.AsSpan(9), (ushort)2);
        BitConverter.TryWriteBytes(req.AsSpan(11), 2UL);
        BitConverter.TryWriteBytes(req.AsSpan(19), 3u);
        BitConverter.TryWriteBytes(req.AsSpan(23), 10UL);
        BitConverter.TryWriteBytes(req.AsSpan(31), 4u);
        await page.SendAsync(req, WebSocketMessageType.Binary, true, cts.Token);
        var reply = await Next(16);
        Assert.Equal(77u, BitConverter.ToUInt32(reply, 0));
        Assert.Equal(0, BitConverter.ToInt32(reply, 4));
        Assert.Equal("234abcd", System.Text.Encoding.ASCII.GetString(reply, 8, reply.Length - 8));
        // A span past the end is refused (EINVAL).
        BitConverter.TryWriteBytes(req.AsSpan(1), 78u);
        BitConverter.TryWriteBytes(req.AsSpan(23), 14UL);
        await page.SendAsync(req, WebSocketMessageType.Binary, true, cts.Token);
        reply = await Next(16);
        Assert.Equal(-22, BitConverter.ToInt32(reply, 4));
    }

    [Fact]
    public async Task VaConnectionsGoToThePage()
    {
        var m = new Machine(new MachineConfig { Display = new DisplaySize(320, 200), Gpu = true, Va = true, ExecTimeout = TimeSpan.FromSeconds(60) });
        using var _m = m;
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        // No page: the guest's connection is refused, as with no VA host.
        var refused = await m.ExecAsync(new GuestCommand("sh", "-c", "echo ping | kwbox vsock connect 1024 2; echo done"), cts.Token);
        Assert.Equal("done\n", refused.Stdout);

        using var viewer = CsLinux.Viewer.DisplayViewer.Start(m, new IPEndPoint(IPAddress.Loopback, 0));
        using var page = new ClientWebSocket();
        page.Options.SetRequestHeader("Origin", $"http://{viewer.Address.Authority}");
        await page.ConnectAsync(new Uri($"ws://{viewer.Address.Authority}/ws"), CancellationToken.None);
        using var http = new HttpClient();
        Assert.Contains("VaHost", await http.GetStringAsync(new Uri(viewer.Address, "/unkernel.js")));

        var exec = m.ExecAsync(new GuestCommand("sh", "-c", "(echo ping; sleep 10) | kwbox vsock connect 1024 2"), cts.Token);
        var buf = new byte[1 << 16];
        async Task<byte[]> Next(byte type)
        {
            while (true)
            {
                var r = await page.ReceiveAsync(buf, cts.Token);
                if (r.Count > 0 && buf[0] == type) return buf[1..r.Count];
            }
        }
        var open = await Next(7);
        var data = await Next(9);
        Assert.Equal(open, data[..4]);
        Assert.Equal("ping\n", System.Text.Encoding.ASCII.GetString(data, 4, data.Length - 4));
        await page.SendAsync((byte[])[9, .. open, .. "pong\n"u8], WebSocketMessageType.Binary, true, cts.Token);
        await page.SendAsync((byte[])[10, .. open], WebSocketMessageType.Binary, true, cts.Token);
        var r = await exec;
        Assert.Equal("pong\n", r.Stdout);
    }

    [Fact]
    public async Task VirtioGpuOffersVirglWithGl()
    {
        foreach (bool gl in new[] { false, true })
        {
            using var m = new Machine(new MachineConfig { Display = new DisplaySize(320, 200), Gpu = true, Gl = gl, ExecTimeout = TimeSpan.FromSeconds(60) });
            _ = m.RunAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var r = await m.ExecAsync(new GuestCommand("sh", "-c", "dmesg | grep -o '[+-]virgl'"), cts.Token);
            Assert.Equal(gl ? "+virgl\n" : "-virgl\n", r.Stdout);
        }
    }
}
