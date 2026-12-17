namespace CsLinux.Viewer;

/// <summary>
/// Guest vsock connections to a host port, served by one page of the <see cref="DisplayViewer"/>:
/// each connection the guest makes is opened in the page, which runs the service (unkernel's
/// <c>VaHost</c>, js/core/va.ts, for the guest's VA-API driver on port 1024; wland's compositor for
/// its relay on port 1023) on the browser's
/// APIs. While no page is attached the guest's connections are refused, so its clients fall back
/// as they would without the service; when the page goes away its connections are reset.
/// </summary>
internal sealed class PageVsock : IDisposable
{
    /// <summary>The port of the guest's VA-API driver (kw_drv_video.so, unkernel's VA_PORT).</summary>
    public const uint VaPort = 1024;

    /// <summary>The port wland's relay (wlandr --link vsock:2:1023) dials: its Wayland link to the page's compositor.</summary>
    public const uint WaylandPort = 1023;

    private readonly Machine _machine;
    private readonly IDisposable _listener;
    private readonly object _lock = new();
    private readonly Dictionary<uint, VsockConnection> _conns = [];
    private Page? _page;
    private uint _nextId;

    /// <summary>A page that serves the connections.</summary>
    internal sealed class Page(Func<uint, Task> open, Func<uint, ReadOnlyMemory<byte>, Task> data, Func<uint, Task> close)
    {
        public Func<uint, Task> Open { get; } = open;
        public Func<uint, ReadOnlyMemory<byte>, Task> Data { get; } = data;
        public Func<uint, Task> Close { get; } = close;
    }

    public PageVsock(Machine machine, uint port)
    {
        _machine = machine;
        _listener = machine.ListenVsock(port, Accept);
    }

    public void Dispose()
    {
        _listener.Dispose();
        ResetAll();
    }

    /// <summary>Makes a page the server; false when another page is already.</summary>
    public bool Attach(Page page)
    {
        lock (_lock)
        {
            if (_page != null) return false;
            _page = page;
            return true;
        }
    }

    public void Detach(Page page)
    {
        lock (_lock)
        {
            if (_page != page) return;
            _page = null;
        }
        ResetAll();
    }

    /// <summary>The page's bytes for a connection.</summary>
    public void FromPage(Page page, uint id, ReadOnlySpan<byte> data)
    {
        VsockConnection? c;
        lock (_lock)
        {
            if (_page != page || !_conns.TryGetValue(id, out c)) return;
        }
        try
        {
            c.Write(data);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The page closed a connection.</summary>
    public void CloseFromPage(Page page, uint id)
    {
        VsockConnection? c;
        lock (_lock)
        {
            if (_page != page || !_conns.Remove(id, out c)) return;
        }
        c.Reset();
    }

    private void ResetAll()
    {
        VsockConnection[] all;
        lock (_lock)
        {
            all = [.. _conns.Values];
            _conns.Clear();
        }
        foreach (var c in all) c.Reset();
    }

    private void Accept(VsockConnection c)
    {
        Page? page;
        uint id;
        lock (_lock)
        {
            page = _page;
            id = ++_nextId;
            if (page != null) _conns[id] = c;
        }
        if (page is null)
        {
            c.Reset();
            return;
        }
        var t = new Thread(() => Pump(page, id, c)) { IsBackground = true, Name = "cslinux page vsock" };
        t.Start();
    }

    /// <summary>The guest's bytes to the page, in order; the page's sends pace the reads.</summary>
    private void Pump(Page page, uint id, VsockConnection c)
    {
        try
        {
            page.Open(id).Wait(_machine.Done);
            var buf = new byte[256 << 10];
            int n;
            while ((n = c.Read(buf)) > 0)
            {
                lock (_lock)
                {
                    if (_page != page || !_conns.ContainsKey(id)) return;
                }
                page.Data(id, buf.AsMemory(0, n).ToArray()).Wait(_machine.Done);
            }
            page.Close(id).Wait(_machine.Done);
        }
        catch (Exception)
        {
        }
        finally
        {
            lock (_lock) _conns.Remove(id);
            c.Dispose();
        }
    }
}
