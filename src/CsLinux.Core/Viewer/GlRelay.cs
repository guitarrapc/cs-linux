namespace CsLinux.Viewer;

/// <summary>
/// Guest GL through a renderer in a web page (unkernel's vtest path, js/core/gl.ts): the guest's
/// Mesa (its virpipe driver, <c>GALLIUM_DRIVER=virpipe</c>) talks vtest to the base's forwarder
/// (<c>kwbox vtest bridge</c>), which carries every client over one stream to vsock port 1019 of
/// the host. This relay hands that stream to one page of the <see cref="DisplayViewer"/>, where
/// virglrenderer (compiled to wasm) runs the commands on the browser's WebGL2. Frames come back by
/// readback, so a GL program draws on the guest's X server or surfaceless as it would in software,
/// with the GPU work done by the host's GPU.
/// </summary>
/// <remarks>
/// One stream and one page at a time. While no page renders, the guest's stream waits unread (its
/// GL clients wait); when the page goes away, the stream is closed, and the forwarder connects
/// again a second later, for the next page.
/// </remarks>
internal sealed class GlRelay : IDisposable
{
    /// <summary>The vsock port the forwarder connects to (unkernel's GL_PORT).</summary>
    public const uint Port = 1019;

    private readonly Machine _machine;
    private readonly IDisposable _listener;
    private readonly object _lock = new();
    private VsockConnection? _stream;
    private Renderer? _renderer;
    private TaskCompletionSource _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A page that renders: it gets the stream's bytes, from the start of each new stream.</summary>
    internal sealed class Renderer(Func<ReadOnlyMemory<byte>, Task> toPage, Func<Task> reset)
    {
        public Func<ReadOnlyMemory<byte>, Task> ToPage { get; } = toPage;
        public Func<Task> Reset { get; } = reset;
    }

    public GlRelay(Machine machine)
    {
        _machine = machine;
        _listener = machine.ListenVsock(Port, Accept);
    }

    public void Dispose()
    {
        _listener.Dispose();
        lock (_lock) _stream?.Dispose();
    }

    /// <summary>
    /// Starts the base's forwarder once the guest is up (unkernel's guest/kwbox vtest bridge): it
    /// serves vtest at /tmp/.virgl_test and carries its clients here. A base without it has no GL.
    /// </summary>
    public void StartForwarder() => _ = Task.Run(async () =>
    {
        try
        {
            var r = await _machine.ExecAsync(new GuestCommand("/usr/bin/kwbox", ["vtest", "bridge", "--link", $"vsock:2:{Port}", "--daemon"])
            {
                User = "root", Dir = "/", Scope = GuestScope.System,
            }, _machine.Done).ConfigureAwait(false);
            ForwarderError = r.ExitCode == 0 ? null : $"kwbox vtest bridge exited with {r.ExitCode}: {r.Stderr.Trim()}";
        }
        catch (Exception e)
        {
            ForwarderError = e.Message;
        }
    });

    /// <summary>Why the guest's forwarder did not start; null while it runs or has not been tried.</summary>
    public string? ForwarderError { get; private set; }

    /// <summary>Makes a page the renderer; false when another page is already.</summary>
    public bool Attach(Renderer renderer)
    {
        lock (_lock)
        {
            if (_renderer != null) return false;
            _renderer = renderer;
            _attached.TrySetResult();
            return true;
        }
    }

    /// <summary>The page went away: the stream ends with it.</summary>
    public void Detach(Renderer renderer)
    {
        VsockConnection? stream;
        lock (_lock)
        {
            if (_renderer != renderer) return;
            _renderer = null;
            _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stream = _stream;
            _stream = null;
        }
        stream?.Dispose();
    }

    /// <summary>Bytes the page's renderer answered: they go to the guest's stream.</summary>
    public void FromPage(Renderer renderer, ReadOnlySpan<byte> data)
    {
        VsockConnection? stream;
        lock (_lock)
        {
            if (_renderer != renderer) return;
            stream = _stream;
        }
        try
        {
            stream?.Write(data);
        }
        catch (IOException)
        {
        }
    }

    private void Accept(VsockConnection c)
    {
        VsockConnection? old;
        lock (_lock)
        {
            old = _stream;
            _stream = c;
        }
        old?.Dispose();
        var t = new Thread(() => Pump(c)) { IsBackground = true, Name = "cslinux gl relay" };
        t.Start();
    }

    /// <summary>The guest's stream to the page, once there is one; it starts over for a new stream.</summary>
    private void Pump(VsockConnection c)
    {
        try
        {
            Renderer r;
            while (true)
            {
                Task attached;
                lock (_lock)
                {
                    if (_stream != c) return;
                    if (_renderer is { } rr) { r = rr; break; }
                    attached = _attached.Task;
                }
                attached.Wait(_machine.Done);
            }
            r.Reset().Wait(_machine.Done);
            var buf = new byte[256 << 10];
            int n;
            while ((n = c.Read(buf)) > 0)
            {
                lock (_lock)
                {
                    if (_stream != c || _renderer != r) return;
                }
                r.ToPage(buf.AsMemory(0, n).ToArray()).Wait(_machine.Done);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            lock (_lock)
            {
                if (_stream == c) _stream = null;
            }
            c.Dispose();
        }
    }
}
