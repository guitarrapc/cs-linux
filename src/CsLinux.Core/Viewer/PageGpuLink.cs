using System.Buffers.Binary;
using System.Collections.Concurrent;
using CsLinux.Virtio;

namespace CsLinux.Viewer;

/// <summary>
/// virtio-gpu 3D's renderer in a page of the <see cref="DisplayViewer"/>: unkernel's GpuRenderer
/// (js/core/gl-gpu.ts) runs the commands on the page's WebGL2 with the same virglrenderer module
/// as the vtest path, and presents the scanout there, so its frames never cross the socket.
/// </summary>
/// <remarks>
/// One page at a time. The renderer's state is the page's: when the page goes away, the calls
/// waiting for it fail and later commands fail at once until another page comes, whose renderer
/// starts empty (GL programs that ran before must be restarted). The capsets and the format
/// table are the module's, so the first page's are kept for every later one.
/// </remarks>
internal sealed class PageGpuLink : IGpuLink
{
    private readonly object _lock = new();
    private readonly TaskCompletionSource<GpuInit> _init = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<GpuReply>> _calls = new();
    private Page? _page;
    private bool _started;
    private uint _seq;

    /// <summary>A page that renders: Send puts a message on its socket, in the order given.</summary>
    internal sealed class Page(Action<byte[]> send)
    {
        public Action<byte[]> Send { get; } = send;
    }

    public Task<GpuInit> Init => _init.Task;

    public bool Available
    {
        get
        {
            lock (_lock) return _page != null;
        }
    }

    public bool Attach(Page page)
    {
        lock (_lock)
        {
            if (_page != null) return false;
            _page = page;
            if (_started) page.Send(Request(2, 0, null));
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
        foreach (var seq in _calls.Keys)
            if (_calls.TryRemove(seq, out var tcs)) tcs.TrySetResult(new GpuReply(0x1200));
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            _page?.Send(Request(2, 0, null));
        }
    }

    public Task<GpuReply> Call(GpuRequest req)
    {
        var tcs = new TaskCompletionSource<GpuReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_page is not { } page) return Task.FromResult(new GpuReply(0x1200));
            uint seq = ++_seq == 0 ? ++_seq : _seq;
            _calls[seq] = tcs;
            page.Send(Request(1, seq, req));
        }
        return tcs.Task;
    }

    public void Post(GpuRequest req)
    {
        lock (_lock) _page?.Send(Request(0, 0, req));
    }

    public void Reset()
    {
        lock (_lock) _page?.Send(Request(3, 0, null));
    }

    // To the page: 11, u8 op (0 post, 1 call, 2 start, 3 reset), u32 call, u32 command length,
    // the command, u32 bytes to read back, then a transfer's packed bytes.
    private static byte[] Request(byte op, uint seq, GpuRequest? req)
    {
        int cmd = req?.Cmd.Length ?? 0, data = req?.Data?.Length ?? 0;
        var m = new byte[14 + cmd + data];
        m[0] = 11;
        m[1] = op;
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(6), (uint)cmd);
        req?.Cmd.CopyTo(m, 10);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(10 + cmd), (uint)(req?.ReadLen ?? 0));
        req?.Data?.CopyTo(m, 14 + cmd);
        return m;
    }

    /// <summary>A call's answer from the page: u32 call, u32 code, then a readback's bytes.</summary>
    public void Reply(Page page, ReadOnlySpan<byte> m)
    {
        if (m.Length < 8) return;
        lock (_lock)
        {
            if (_page != page) return;
        }
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(m);
        uint code = BinaryPrimitives.ReadUInt32LittleEndian(m[4..]);
        if (_calls.TryRemove(seq, out var tcs)) tcs.TrySetResult(new GpuReply(code, m.Length > 8 ? m[8..].ToArray() : null));
    }

    /// <summary>The renderer is up: u32 capsets, each u32 id, u32 version, u32 length, bytes; then u32 formats, each u32.</summary>
    public void Ready(Page page, ReadOnlySpan<byte> span)
    {
        byte[] m = span.ToArray();
        lock (_lock)
        {
            if (_page != page) return;
        }
        try
        {
            int o = 0;
            uint Next()
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(o));
                o += 4;
                return v;
            }
            uint n = Next();
            if (n > 16) return;
            var capsets = new List<(uint, uint, byte[])>();
            for (int i = 0; i < n; i++)
            {
                uint id = Next(), version = Next(), len = Next();
                if (len > 1 << 16) return;
                capsets.Add((id, version, m.AsSpan(o, (int)len).ToArray()));
                o += (int)len;
            }
            uint f = Next();
            if (f > 4096) return;
            var formats = new uint[f];
            for (int i = 0; i < f; i++) formats[i] = Next();
            _init.TrySetResult(new GpuInit(capsets, formats));
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or ArgumentException)
        {
        }
    }
}
