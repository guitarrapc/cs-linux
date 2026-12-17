using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace CsLinux.Viewer;

/// <summary>
/// Shows a machine's display in a web browser: a small HTTP server whose page draws the guest's
/// framebuffer on a canvas and sends the keyboard and the pointer back, over a WebSocket. It needs
/// nothing on the host but a browser, on any OS.
/// </summary>
/// <remarks>
/// <para>The page gets the picture as tiles of 64x64 pixels that changed since its last frame, at
/// most about 30 frames a second, each frame only once the previous one is sent (a slow page
/// skips frames rather than queue them). While no guest program has the keyboard open, keys go to
/// the guest's console instead.</para>
/// <para>Anyone who can open the page controls the guest's keyboard. The server takes only
/// requests whose Host header names the address it listens on and, for the WebSocket, whose
/// Origin is the page's own, so other web sites in the user's browser cannot reach it; listen
/// on a loopback address unless the network is trusted.</para>
/// </remarks>
public sealed class DisplayViewer : IDisposable
{
    private const int Tile = 64;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly Machine _machine;
    private readonly GuestDisplay _display;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DisplayViewer(Machine machine, GuestDisplay display, TcpListener listener)
    {
        _machine = machine;
        _display = display;
        _listener = listener;
    }

    /// <summary>The page's address, such as http://127.0.0.1:6080/.</summary>
    public Uri Address
    {
        get
        {
            var ep = (IPEndPoint)_listener.LocalEndpoint;
            string host = ep.Address.Equals(IPAddress.Any) ? "127.0.0.1" : ep.Address.Equals(IPAddress.IPv6Any) ? "[::1]" : ep.Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ep.Address}]" : ep.Address.ToString();
            return new Uri($"http://{host}:{ep.Port}/");
        }
    }

    /// <summary>Completes when a page first connects to show the display (and to render its GL and decode its video).</summary>
    public Task Shown => _shown.Task;

    /// <summary>Starts serving the display of <paramref name="machine"/> on <paramref name="endpoint"/> (port 0: any free port).</summary>
    public static DisplayViewer Start(Machine machine, IPEndPoint endpoint)
    {
        var display = machine.Display ?? throw new InvalidOperationException("the machine has no display (MachineConfig.Display)");
        var listener = new TcpListener(endpoint);
        listener.Start();
        var viewer = new DisplayViewer(machine, display, listener);
        _ = viewer.AcceptLoop();
        return viewer;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            client.NoDelay = true;
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var (path, headers) = await ReadRequest(stream);
            if (!HostAllowed(headers.GetValueOrDefault("host")))
            {
                await Respond(stream, "403 Forbidden", "text/plain", "forbidden host\n"u8.ToArray());
                return;
            }
            if (path == "/ws" && headers.TryGetValue("sec-websocket-key", out var key))
            {
                if (headers.GetValueOrDefault("origin") is { } origin && !OriginAllowed(origin, headers["host"]))
                {
                    await Respond(stream, "403 Forbidden", "text/plain", "forbidden origin\n"u8.ToArray());
                    return;
                }
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid)));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
                using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
                await RunSession(ws);
                return;
            }
            if (_machine.Gl is not null && path.StartsWith('/') && VirglAssets.Serves(path[1..]))
            {
                byte[] body;
                try
                {
                    body = await VirglAssets.GetAsync(path[1..], _stop.Token);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidDataException or IOException)
                {
                    await Respond(stream, "502 Bad Gateway", "text/plain", Encoding.UTF8.GetBytes($"virgl: {e.Message}\n"));
                    return;
                }
                await Respond(stream, "200 OK", path.EndsWith(".wasm") ? "application/wasm" : "text/javascript", body);
                return;
            }
            if ((_machine.Va is not null || _machine.GpuLink is not null) && path == "/unkernel.js")
            {
                using var res = typeof(DisplayViewer).Assembly.GetManifestResourceStream("viewer/unkernel.js")!;
                using var ms = new MemoryStream();
                await res.CopyToAsync(ms);
                await Respond(stream, "200 OK", "text/javascript", ms.ToArray());
                return;
            }
            if (_machine.Wayland is not null && path is "/wland.js" or "/wland.wasm")
            {
                using var res = typeof(DisplayViewer).Assembly.GetManifestResourceStream("viewer" + path)!;
                using var ms = new MemoryStream();
                await res.CopyToAsync(ms);
                await Respond(stream, "200 OK", path.EndsWith(".wasm") ? "application/wasm" : "text/javascript", ms.ToArray());
                return;
            }
            if (path is "/" or "/index.html")
            {
                await Respond(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(ViewerPage.Html));
                return;
            }
            await Respond(stream, "404 Not Found", "text/plain", "not found\n"u8.ToArray());
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The Host header names this server: a loopback name or the address it listens on, with its port.</summary>
    private bool HostAllowed(string? host)
    {
        if (host is null) return false;
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        int colon = host.LastIndexOf(':');
        if (colon < 0 || host.EndsWith(']') || !int.TryParse(host.AsSpan(colon + 1), out int p) || p != port) return false;
        string name = host[..colon].Trim('[', ']');
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(name, out var addr)) return false;
        var bound = ((IPEndPoint)_listener.LocalEndpoint).Address;
        return IPAddress.IsLoopback(addr) || addr.Equals(bound) || bound.Equals(IPAddress.Any) || bound.Equals(IPAddress.IPv6Any);
    }

    private static bool OriginAllowed(string origin, string host) =>
        string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase);

    private static async Task<(string Path, Dictionary<string, string> Headers)> ReadRequest(NetworkStream stream)
    {
        var buf = new byte[8192];
        int n = 0;
        while (true)
        {
            if (n == buf.Length) throw new InvalidDataException("request too large");
            int r = await stream.ReadAsync(buf.AsMemory(n));
            if (r == 0) throw new EndOfStreamException();
            n += r;
            int end = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                var lines = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 3 || parts[0] != "GET") throw new InvalidDataException("not a GET request");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.AsSpan(1))
                {
                    int c = line.IndexOf(':');
                    if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
                }
                string path = parts[1];
                int q = path.IndexOf('?');
                return (q >= 0 ? path[..q] : path, headers);
            }
        }
    }

    private static async Task Respond(NetworkStream stream, string status, string type, byte[] body)
    {
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nX-Frame-Options: DENY\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }

    // ------------------------------------------------------------------ one page

    // Messages to the page: 1 mode (u16 width, u16 height; 0x0 when nothing is shown),
    // 2 tiles (u16 count, then per tile u16 x, y, w, h and w*h*4 bytes of B, G, R, X),
    // 3 input (u8 open devices: 1 keyboard, 2 mouse, 4 tablet; u8 1 when the guest has a sound card;
    // u8 1 when it has virtio-gpu 3D),
    // 4 sound (u32 rate, u8 channels, u8 bits: 8 unsigned or 16 signed little endian, u8 0, PCM).
    // Messages from the page: 1 key (u16 code, u8 down), 2 pointer at (u16 x, u16 y: 0..65535
    // across the picture), 3 button (u16 code, u8 down), 4 wheel (i16 dy, i16 dx), 5 relative
    // move (i16 dx, i16 dy), 6 console input (bytes), 7 release every key and button.
    // GL (MachineConfig.Gl, one page at a time): to the page 5 GL stream bytes, 6 a new stream
    // starts (load the renderer, forget every client); from the page 8 GL stream bytes.
    // VA (MachineConfig.Va, one page at a time): to the page 7 a guest connection opens
    // (u32 connection), 9 its bytes (u32 connection, bytes), 10 it closed (u32 connection); from
    // the page 9 bytes for a connection (u32 connection, bytes), 10 close it (u32 connection).
    // virtio-gpu 3D (MachineConfig.Gpu with Gl, one page at a time): to the page 11 a request for
    // its renderer (PageGpuLink); from the page 11 a call's answer, 12 the renderer is up.
    // Wayland (MachineConfig.Wayland, one page at a time): to the page 13 the relay's connection
    // opens (u32 connection), 14 its bytes (u32 connection, bytes), 15 it closed (u32 connection),
    // 16 an shm read's answer (u32 seq, i32 0 or -errno, the bytes of every span in order); from
    // the page 13 bytes for a connection, 14 close it, 15 read an shm export (u32 seq, u32 export,
    // u16 spans, then per span u64 offset and u32 length).

    private async Task RunSession(WebSocket ws)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _machine.Done);
        using var sendLock = new SemaphoreSlim(1, 1);
        GlRelay.Renderer? gl = null;
        if (_machine.Gl is { } relay)
        {
            var r = new GlRelay.Renderer(
                bytes =>
                {
                    var m = new byte[1 + bytes.Length];
                    m[0] = 5;
                    bytes.Span.CopyTo(m.AsSpan(1));
                    return Send(ws, sendLock, m, cts.Token);
                },
                () => Send(ws, sendLock, new byte[] { 6 }, cts.Token));
            if (relay.Attach(r)) gl = r;
        }
        PageVsock.Page? va = null;
        if (_machine.Va is { } vaRelay)
        {
            static byte[] Head(byte type, uint id, int extra)
            {
                var m = new byte[5 + extra];
                m[0] = type;
                BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(1), id);
                return m;
            }
            var p = new PageVsock.Page(
                id => Send(ws, sendLock, Head(7, id, 0), cts.Token),
                (id, bytes) =>
                {
                    var m = Head(9, id, bytes.Length);
                    bytes.Span.CopyTo(m.AsSpan(5));
                    return Send(ws, sendLock, m, cts.Token);
                },
                id => Send(ws, sendLock, Head(10, id, 0), cts.Token));
            if (vaRelay.Attach(p)) va = p;
        }
        PageVsock.Page? wl = null;
        if (_machine.Wayland is { } wlRelay)
        {
            static byte[] Head(byte type, uint id, int extra)
            {
                var m = new byte[5 + extra];
                m[0] = type;
                BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(1), id);
                return m;
            }
            var p = new PageVsock.Page(
                id => Send(ws, sendLock, Head(13, id, 0), cts.Token),
                (id, bytes) =>
                {
                    var m = Head(14, id, bytes.Length);
                    bytes.Span.CopyTo(m.AsSpan(5));
                    return Send(ws, sendLock, m, cts.Token);
                },
                id => Send(ws, sendLock, Head(15, id, 0), cts.Token));
            if (wlRelay.Attach(p)) wl = p;
        }
        PageGpuLink.Page? gpu = null;
        var gpuOut = System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
        Task gpuPump = Task.CompletedTask;
        if (_machine.GpuLink is { } link)
        {
            var p = new PageGpuLink.Page(m => gpuOut.Writer.TryWrite(m));
            if (link.Attach(p))
            {
                gpu = p;
                gpuPump = Task.Run(async () =>
                {
                    await foreach (var m in gpuOut.Reader.ReadAllAsync(cts.Token))
                        await Send(ws, sendLock, m, cts.Token);
                });
            }
        }
        var receive = Task.Run(() => ReceiveLoop(ws, sendLock, gl, va, wl, gpu, cts.Token));
        _shown.TrySetResult();
        // Sound: the kernel's thread hands over each chunk; a bounded queue (about 2 s at most)
        // carries it to this page, dropping the oldest when the page falls behind.
        var sound = System.Threading.Channels.Channel.CreateBounded<byte[]>(new System.Threading.Channels.BoundedChannelOptions(256)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, SingleReader = true,
        });
        Action<SoundFormat, ReadOnlySpan<byte>>? played = null;
        Task audio = Task.CompletedTask;
        if (_machine.Sound is { } card)
        {
            played = (f, pcm) =>
            {
                var m = new byte[8 + pcm.Length];
                m[0] = 4;
                BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(1), (uint)f.Rate);
                m[5] = (byte)f.Channels;
                m[6] = (byte)f.Bits;
                pcm.CopyTo(m.AsSpan(8));
                sound.Writer.TryWrite(m);
            };
            card.Played += played;
            audio = Task.Run(async () =>
            {
                await foreach (var m in sound.Reader.ReadAllAsync(cts.Token))
                    await Send(ws, sendLock, m, cts.Token);
            });
        }
        try
        {
            await SendLoop(ws, sendLock, cts.Token);
        }
        catch (Exception)
        {
        }
        finally
        {
            if (played != null) _machine.Sound!.Played -= played;
            if (gl != null) _machine.Gl!.Detach(gl);
            if (va != null) _machine.Va!.Detach(va);
            if (wl != null) _machine.Wayland!.Detach(wl);
            if (gpu != null) _machine.GpuLink!.Detach(gpu);
            gpuOut.Writer.TryComplete();
            cts.Cancel();
            _display.ReleaseAll();
        }
        try
        {
            await gpuPump;
        }
        catch (Exception)
        {
        }
        try
        {
            await audio;
        }
        catch (Exception)
        {
        }
        try
        {
            await receive;
        }
        catch (Exception)
        {
        }
    }

    private static async Task Send(WebSocket ws, SemaphoreSlim sendLock, ReadOnlyMemory<byte> m, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(m, WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private async Task SendLoop(WebSocket ws, SemaphoreSlim sendLock, CancellationToken ct)
    {
        byte[] frame = [], last = [];
        DisplayMode? shown = null;
        int generation = -1;
        int inputs = -1;
        var message = new MemoryStream();
        using var timer = new PeriodicTimer(FrameInterval);
        while (ws.State == WebSocketState.Open && await timer.WaitForNextTickAsync(ct))
        {
            int open = (int)_display.OpenDevices;
            if (open != inputs)
            {
                inputs = open;
                await Send(ws, sendLock, new byte[] { 3, (byte)open, _machine.Sound is null ? (byte)0 : (byte)1, _machine.GpuLink is null ? (byte)0 : (byte)1, _machine.Wayland is null ? (byte)0 : (byte)1 }, ct);
            }
            var mode = _display.Mode;
            bool full = false;
            if (mode != shown || _display.Generation != generation)
            {
                generation = _display.Generation;
                shown = mode;
                full = true;
                var m = new byte[5];
                m[0] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1), (ushort)(mode?.Width ?? 0));
                BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3), (ushort)(mode?.Height ?? 0));
                await Send(ws, sendLock, m, ct);
                if (mode is { } nm)
                {
                    frame = new byte[nm.Width * nm.Height * 4];
                    last = new byte[frame.Length];
                }
            }
            if (shown is not { } sm || _display.ReadFrame(frame) is not { } read || read != sm) continue;
            message.SetLength(0);
            message.WriteByte(2);
            message.WriteByte(0);
            message.WriteByte(0);
            int count = Tiles(frame, last, sm.Width, sm.Height, full, message);
            if (count == 0) continue;
            var body = message.GetBuffer();
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), (ushort)count);
            await Send(ws, sendLock, body.AsMemory(0, (int)message.Length), ct);
            (frame, last) = (last, frame);
        }
    }

    /// <summary>Writes the tiles of <paramref name="frame"/> that differ from <paramref name="last"/> (all with <paramref name="full"/>); returns how many.</summary>
    private static int Tiles(byte[] frame, byte[] last, int width, int height, bool full, MemoryStream message)
    {
        int count = 0;
        int row = width * 4;
        Span<byte> head = stackalloc byte[8];
        for (int ty = 0; ty < height; ty += Tile)
        {
            int th = Math.Min(Tile, height - ty);
            for (int tx = 0; tx < width; tx += Tile)
            {
                int tw = Math.Min(Tile, width - tx);
                bool changed = full;
                for (int y = ty; !changed && y < ty + th; y++)
                {
                    int o = y * row + tx * 4;
                    changed = !frame.AsSpan(o, tw * 4).SequenceEqual(last.AsSpan(o, tw * 4));
                }
                if (!changed) continue;
                BinaryPrimitives.WriteUInt16LittleEndian(head, (ushort)tx);
                BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)ty);
                BinaryPrimitives.WriteUInt16LittleEndian(head[4..], (ushort)tw);
                BinaryPrimitives.WriteUInt16LittleEndian(head[6..], (ushort)th);
                message.Write(head);
                for (int y = ty; y < ty + th; y++) message.Write(frame, y * row + tx * 4, tw * 4);
                count++;
            }
        }
        return count;
    }

    private async Task ReceiveLoop(WebSocket ws, SemaphoreSlim sendLock, GlRelay.Renderer? gl, PageVsock.Page? va, PageVsock.Page? wl, PageGpuLink.Page? gpu, CancellationToken ct)
    {
        var buf = new byte[4096];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            int n = 0;
            ValueWebSocketReceiveResult r;
            do
            {
                if (n == buf.Length) { if (buf.Length >= 64 << 20) throw new InvalidDataException("message too large"); Array.Resize(ref buf, buf.Length * 2); }
                r = await ws.ReceiveAsync(buf.AsMemory(n), ct);
                n += r.Count;
            } while (!r.EndOfMessage);
            if (r.MessageType == WebSocketMessageType.Close) return;
            if (n > 0 && buf[0] == 15 && wl != null) await Send(ws, sendLock, ShmRead(buf.AsSpan(0, n)), ct);
            else if (n > 0) Handle(buf.AsSpan(0, n), gl, va, wl, gpu);
        }
    }

    /// <summary>The answer to the page's shm read (message 15): every span's bytes, or an errno.</summary>
    private byte[] ShmRead(ReadOnlySpan<byte> m)
    {
        const int MaxBytes = 64 << 20;
        if (m.Length < 11) return [];
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(m[1..]);
        int id = (int)BinaryPrimitives.ReadUInt32LittleEndian(m[5..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(m[9..]);
        var spans = m[11..];
        long total = 0;
        if (spans.Length < count * 12) return Answer(-22, 0);
        for (int i = 0; i < count; i++) total += BinaryPrimitives.ReadUInt32LittleEndian(spans[(i * 12 + 8)..]);
        if (total > MaxBytes) return Answer(-22, 0);
        var reply = Answer(0, (int)total);
        int o = 9;
        try
        {
            for (int i = 0; i < count; i++)
            {
                long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(spans[(i * 12)..]);
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(spans[(i * 12 + 8)..]);
                if (offset < 0) return Answer(-22, 0);
                int got = _machine.Shm!.Read(id, offset, reply.AsSpan(o, length));
                if (got < length) return Answer(-22, 0);
                o += length;
            }
        }
        catch (ShmException e)
        {
            return Answer(-e.Errno, 0);
        }
        return reply;

        byte[] Answer(int status, int bytes)
        {
            var r = new byte[9 + bytes];
            r[0] = 16;
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(1), seq);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(5), status);
            return r;
        }
    }

    private void Handle(ReadOnlySpan<byte> m, GlRelay.Renderer? gl, PageVsock.Page? va, PageVsock.Page? wl, PageGpuLink.Page? gpu)
    {
        bool tablet = (_display.OpenDevices & InputDevices.Tablet) != 0;
        switch (m[0])
        {
            case 1 when m.Length >= 4:
                _display.Key(BinaryPrimitives.ReadUInt16LittleEndian(m[1..]), m[3] != 0);
                break;
            case 2 when m.Length >= 5:
                _display.MoveTo(BinaryPrimitives.ReadUInt16LittleEndian(m[1..]) / 65536.0, BinaryPrimitives.ReadUInt16LittleEndian(m[3..]) / 65536.0);
                break;
            case 3 when m.Length >= 4:
                {
                    int code = BinaryPrimitives.ReadUInt16LittleEndian(m[1..]);
                    if (tablet) _display.TabletButton(code, m[3] != 0);
                    else _display.Button(code, m[3] != 0);
                    break;
                }
            case 4 when m.Length >= 5:
                _display.Wheel(BinaryPrimitives.ReadInt16LittleEndian(m[1..]), BinaryPrimitives.ReadInt16LittleEndian(m[3..]));
                break;
            case 5 when m.Length >= 5:
                _display.Move(BinaryPrimitives.ReadInt16LittleEndian(m[1..]), BinaryPrimitives.ReadInt16LittleEndian(m[3..]));
                break;
            case 6:
                _machine.Input(m[1..]);
                break;
            case 7:
                _display.ReleaseAll();
                break;
            case 8 when gl != null:
                _machine.Gl!.FromPage(gl, m[1..]);
                break;
            case 9 when va != null && m.Length >= 5:
                _machine.Va!.FromPage(va, BinaryPrimitives.ReadUInt32LittleEndian(m[1..]), m[5..]);
                break;
            case 10 when va != null && m.Length >= 5:
                _machine.Va!.CloseFromPage(va, BinaryPrimitives.ReadUInt32LittleEndian(m[1..]));
                break;
            case 13 when wl != null && m.Length >= 5:
                _machine.Wayland!.FromPage(wl, BinaryPrimitives.ReadUInt32LittleEndian(m[1..]), m[5..]);
                break;
            case 14 when wl != null && m.Length >= 5:
                _machine.Wayland!.CloseFromPage(wl, BinaryPrimitives.ReadUInt32LittleEndian(m[1..]));
                break;
            case 11 when gpu != null:
                _machine.GpuLink!.Reply(gpu, m[1..]);
                break;
            case 12 when gpu != null:
                _machine.GpuLink!.Ready(gpu, m[1..]);
                break;
        }
    }
}
