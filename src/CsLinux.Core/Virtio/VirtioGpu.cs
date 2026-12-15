using System.Buffers.Binary;

namespace CsLinux.Virtio;

/// <summary>
/// A virtio-gpu device (virtio spec 5.7) for the guest's stock virtio_gpu DRM driver over
/// kwvirtio: <c>/dev/dri/card0</c> with KMS on one scanout, shown on the machine's display
/// instead of kwfb's pixels while it is set (unkernel's js/core/virtio-gpu.ts). With a
/// <see cref="VirglBackend"/>, 3D too: what the 2D model does not handle goes to it.
/// </summary>
/// <remarks>
/// A resource's pixels live in guest pages the driver attached. The host keeps a copy (XRGB8888)
/// of a resource only once it is scanned out: SET_SCANOUT fills it from the backing and
/// TRANSFER_TO_HOST_2D copies the rectangle into it, so the display never reads a frame being
/// drawn. Without a backend there are no capsets (no VIRTIO_GPU_F_VIRGL): Mesa in the guest
/// renders in software on dumb buffers. 2D commands are answered during the notify, on the
/// kernel's thread; the backend's may answer later: an unfenced one then holds the queue until
/// it is answered, fenced ones do not, and their answers go back in the order they came. A 3D
/// resource on the scanout gives the display its mode and no pixels: the renderer presents it.
/// </remarks>
internal sealed unsafe class VirtioGpu : IVirtioDevice, IScanout
{
    private const ulong FEdid = 1UL << 1;
    private const uint CmdGetDisplayInfo = 0x0100, CmdResourceCreate2D = 0x0101, CmdResourceUnref = 0x0102, CmdSetScanout = 0x0103,
        CmdResourceFlush = 0x0104, CmdTransferToHost2D = 0x0105, CmdAttachBacking = 0x0106, CmdDetachBacking = 0x0107, CmdGetEdid = 0x010a;
    private const uint RespOkNodata = 0x1100, RespOkDisplayInfo = 0x1101, RespOkEdid = 0x1104, ErrUnspec = 0x1200,
        ErrInvalidScanout = 0x1202, ErrInvalidResource = 0x1203, ErrInvalidParameter = 0x1205;
    private const uint FlagFence = 1, FlagInfoRingIdx = 2;
    private const int Hdr = 24, MaxScanouts = 16;
    private const uint EventDisplay = 1;

    /// <summary>virtio_gpu_formats with 4 bytes per pixel: the byte offsets of B, G and R in a pixel.</summary>
    private static readonly Dictionary<uint, (int B, int G, int R)> s_formats = new()
    {
        [1] = (0, 1, 2), [2] = (0, 1, 2), [3] = (3, 2, 1), [4] = (3, 2, 1),
        [67] = (2, 1, 0), [68] = (1, 2, 3), [121] = (1, 2, 3), [134] = (2, 1, 0),
    };

    private sealed class Resource(uint id, uint format, int width, int height)
    {
        public uint Id { get; } = id;
        public uint Format { get; } = format;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public VirtqBuffer[]? Backing;
        public long[] Starts = [];
        /// <summary>XRGB8888 copy, Width * 4 bytes per row; made when it is first scanned out.</summary>
        public byte[]? Host;
    }

    private readonly LinearMemoryView _mem;
    private readonly GuestDisplay _display;
    private readonly VirglBackend? _backend;
    private readonly object _qlock = new();
    private bool _stalled;
    private Task? _fenceTail;
    private int _epoch;
    private (uint Id, int X, int Y, int W, int H)? _scanout3d;
    private readonly Dictionary<uint, Resource> _resources = [];
    private readonly object _lock = new();
    private (Resource Res, int X, int Y, int W, int H)? _scanout;
    private uint _eventsRead;
    private DisplaySize? _told;

    public VirtioGpu(LinearMemoryView mem, GuestDisplay display, VirglBackend? backend = null)
    {
        _mem = mem;
        _display = display;
        _backend = backend;
    }

    public Action? ConfigChanged { get; set; }

    public int DeviceId => 16;
    public ulong Features => FEdid | (_backend != null ? VirglBackend.FeatureVirgl : 0);
    public int[] QueueSizes { get; } = [256, 16];

    /// <summary>RESOURCE_FLUSHes of the scanout: frames the guest finished.</summary>
    public long Flushes;

    public byte[] Config()
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(b, _eventsRead);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 1); // num_scanouts
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)(_backend?.CapsetCount ?? 0)); // num_capsets
        return b;
    }

    public void ConfigWrite(int offset, ReadOnlySpan<byte> data)
    {
        if (offset == 4 && data.Length >= 4) _eventsRead &= ~BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    /// <summary>The display's size changed: a hotplug, so KMS clients may take the new preferred mode.</summary>
    public void DisplayChanged()
    {
        if (_told is not { } t || t == Fit(_display.Size)) return;
        _eventsRead |= EventDisplay;
        ConfigChanged?.Invoke();
    }

    public void Reset()
    {
        lock (_qlock)
        {
            _epoch++;
            _stalled = false;
            _fenceTail = null;
        }
        lock (_lock)
        {
            _resources.Clear();
            SetScanout(null);
            _eventsRead = 0;
        }
        _backend?.Reset();
    }

    public void Notify(Virtqueue q)
    {
        if (q.Index == 1)
        {
            // Cursor commands: no answer but the buffer back.
            lock (_qlock)
                for (var c = q.Pop(); c != null; c = q.Pop()) q.Push(c, 0);
            return;
        }
        lock (_qlock) Drain(q);
    }

    /// <summary>Takes commands until the queue is empty or an unfenced one waits for its answer. Under _qlock.</summary>
    private void Drain(Virtqueue q)
    {
        while (!_stalled)
        {
            var chain = q.Pop();
            if (chain is null) return;
            var req = q.Read(chain);
            object res;
            lock (_lock) res = Command(req);
            bool fenced = req.Length >= Hdr && (BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4)) & FlagFence) != 0;
            if (res is byte[] now)
            {
                if (fenced && _fenceTail != null) Later(q, chain, req, Task.FromResult(now), true);
                else Answer(q, chain, req, now);
                continue;
            }
            var task = (Task<byte[]>)res;
            if (task.IsCompletedSuccessfully && !(fenced && _fenceTail != null))
            {
                Answer(q, chain, req, task.Result);
                continue;
            }
            Later(q, chain, req, task, fenced);
        }
    }

    /// <summary>An answer that comes later: fenced ones in order, an unfenced one holds the queue. Under _qlock.</summary>
    private void Later(Virtqueue q, VirtqChain chain, byte[] req, Task<byte[]> res, bool fenced)
    {
        int epoch = _epoch;
        var safe = res.ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : Resp(ErrUnspec), TaskScheduler.Default);
        void Done(byte[] r)
        {
            lock (_qlock)
            {
                if (epoch != _epoch) return;
                Answer(q, chain, req, r);
            }
        }
        if (fenced)
        {
            var before = _fenceTail ?? Task.CompletedTask;
            Task tail = before.ContinueWith(_ => safe, TaskScheduler.Default).Unwrap().ContinueWith(t => Done(t.Result), TaskScheduler.Default);
            _fenceTail = tail;
            tail.ContinueWith(_ =>
            {
                lock (_qlock)
                {
                    if (_fenceTail == tail) _fenceTail = null;
                }
            }, TaskScheduler.Default);
            return;
        }
        _stalled = true;
        safe.ContinueWith(t =>
        {
            lock (_qlock)
            {
                if (epoch != _epoch) return;
                Answer(q, chain, req, t.Result);
                _stalled = false;
                try
                {
                    Drain(q);
                }
                catch (InvalidDataException)
                {
                    q.Alive = false;
                }
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Writes the answer (the request's fence fields copied) and returns the chain. Under _qlock.</summary>
    private static void Answer(Virtqueue q, VirtqChain chain, byte[] req, byte[] res)
    {
        if (res.Length >= Hdr && req.Length >= Hdr)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4));
            if ((flags & FlagFence) != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(4), BinaryPrimitives.ReadUInt32LittleEndian(res.AsSpan(4)) | (flags & (FlagFence | FlagInfoRingIdx)));
                req.AsSpan(8, 13).CopyTo(res.AsSpan(8));
            }
        }
        q.Push(chain, q.Write(chain, res));
    }

    private static byte[] Resp(uint type, int size = Hdr)
    {
        var b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b, type);
        return b;
    }

    /// <summary>A command for the backend (3D, or a resource the 2D model does not know), or <paramref name="code"/> without one.</summary>
    private object ToBackend(byte[] req, uint code) => _backend is { } b ? b.Command(req) : Resp(code);

    /// <summary>The answer now (byte[]) or later (Task&lt;byte[]&gt;). Under _lock.</summary>
    private object Command(byte[] req)
    {
        if (req.Length < Hdr) return Resp(ErrInvalidParameter);
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(at));
        bool Need(int n) => req.Length >= n;
        switch (U32(0))
        {
            case CmdGetDisplayInfo:
                {
                    var o = Resp(RespOkDisplayInfo, Hdr + MaxScanouts * 24);
                    var s = Fit(_display.Size);
                    _told = s;
                    BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 8), (uint)s.Width);
                    BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 12), (uint)s.Height);
                    BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 16), 1); // enabled
                    return o;
                }
            case CmdGetEdid:
                {
                    if (!Need(Hdr + 8)) return Resp(ErrInvalidParameter);
                    if (U32(Hdr) != 0) return Resp(ErrInvalidScanout);
                    var o = Resp(RespOkEdid, Hdr + 8 + 1024);
                    var edid = Edid(Fit(_display.Size));
                    BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr), (uint)edid.Length);
                    edid.CopyTo(o, Hdr + 8);
                    return o;
                }
            case CmdResourceCreate2D:
                {
                    if (!Need(Hdr + 16)) return Resp(ErrInvalidParameter);
                    uint id = U32(Hdr), format = U32(Hdr + 4), w = U32(Hdr + 8), h = U32(Hdr + 12);
                    if (id == 0 || _resources.ContainsKey(id)) return Resp(ErrInvalidResource);
                    if (!s_formats.ContainsKey(format) || w == 0 || h == 0 || w > 16384 || h > 16384) return Resp(ErrInvalidParameter);
                    _resources[id] = new Resource(id, format, (int)w, (int)h);
                    return Resp(RespOkNodata);
                }
            case CmdResourceUnref:
                {
                    if (!Need(Hdr + 8)) return Resp(ErrInvalidParameter);
                    if (!_resources.Remove(U32(Hdr), out var res))
                    {
                        if (_scanout3d?.Id == U32(Hdr)) SetScanout(null);
                        return ToBackend(req, ErrInvalidResource);
                    }
                    if (_scanout?.Res == res) SetScanout(null);
                    return Resp(RespOkNodata);
                }
            case CmdAttachBacking:
                {
                    if (!Need(Hdr + 8)) return Resp(ErrInvalidParameter);
                    if (!_resources.TryGetValue(U32(Hdr), out var res)) return ToBackend(req, ErrInvalidResource);
                    uint n = U32(Hdr + 4);
                    if (n > 1 << 20 || !Need(Hdr + 8 + 16 * (int)n)) return Resp(ErrInvalidParameter);
                    var backing = new VirtqBuffer[n];
                    var starts = new long[n];
                    long total = 0;
                    for (int i = 0; i < n; i++)
                    {
                        int at = Hdr + 8 + 16 * i;
                        ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(at));
                        uint len = U32(at + 8);
                        if (!_mem.InRange(addr, len)) return Resp(ErrInvalidParameter);
                        backing[i] = new VirtqBuffer(addr, len);
                        starts[i] = total;
                        total += len;
                    }
                    res.Backing = backing;
                    res.Starts = starts;
                    return Resp(RespOkNodata);
                }
            case CmdDetachBacking:
                {
                    if (!Need(Hdr + 8)) return Resp(ErrInvalidParameter);
                    if (!_resources.TryGetValue(U32(Hdr), out var res)) return ToBackend(req, ErrInvalidResource);
                    res.Backing = null;
                    res.Starts = [];
                    return Resp(RespOkNodata);
                }
            case CmdSetScanout:
                {
                    if (!Need(Hdr + 24)) return Resp(ErrInvalidParameter);
                    int x = (int)U32(Hdr), y = (int)U32(Hdr + 4), w = (int)U32(Hdr + 8), h = (int)U32(Hdr + 12);
                    uint scanout = U32(Hdr + 16), id = U32(Hdr + 20);
                    if (scanout != 0) return Resp(ErrInvalidScanout);
                    if (id == 0 || w <= 0 || h <= 0)
                    {
                        SetScanout(null);
                        // The backend presents its resources: it hears that nothing is shown now.
                        return _backend != null ? ToBackend(req, RespOkNodata) : Resp(RespOkNodata);
                    }
                    if (!_resources.TryGetValue(id, out var res))
                    {
                        if (_backend?.Size(id) is not { } size) return Resp(ErrInvalidResource);
                        if (x < 0 || y < 0 || (long)x + w > size.Width || (long)y + h > size.Height) return Resp(ErrInvalidParameter);
                        SetScanout3D((id, x, y, w, h));
                        return ToBackend(req, ErrInvalidResource);
                    }
                    if (x < 0 || y < 0 || (long)x + w > res.Width || (long)y + h > res.Height) return Resp(ErrInvalidParameter);
                    if (res.Host == null)
                    {
                        res.Host = new byte[res.Width * res.Height * 4];
                        Transfer(res, 0, 0, res.Width, res.Height, 0);
                    }
                    SetScanout((res, x, y, w, h));
                    return Resp(RespOkNodata);
                }
            case CmdTransferToHost2D:
                {
                    if (!Need(Hdr + 32)) return Resp(ErrInvalidParameter);
                    int x = (int)U32(Hdr), y = (int)U32(Hdr + 4), w = (int)U32(Hdr + 8), h = (int)U32(Hdr + 12);
                    ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(req.AsSpan(Hdr + 16));
                    if (!_resources.TryGetValue(U32(Hdr + 24), out var res)) return ToBackend(req, ErrInvalidResource);
                    if (x < 0 || y < 0 || w < 0 || h < 0 || (long)x + w > res.Width || (long)y + h > res.Height) return Resp(ErrInvalidParameter);
                    if (res.Host != null) Transfer(res, x, y, w, h, (long)offset);
                    return Resp(RespOkNodata);
                }
            case CmdResourceFlush:
                {
                    if (!Need(Hdr + 24)) return Resp(ErrInvalidParameter);
                    if (!_resources.TryGetValue(U32(Hdr + 16), out var res))
                    {
                        if (_scanout3d?.Id == U32(Hdr + 16)) Interlocked.Increment(ref Flushes);
                        return ToBackend(req, ErrInvalidResource);
                    }
                    if (_scanout?.Res == res) Interlocked.Increment(ref Flushes);
                    return Resp(RespOkNodata);
                }
            default:
                return ToBackend(req, ErrUnspec);
        }
    }

    private void SetScanout((Resource Res, int X, int Y, int W, int H)? s)
    {
        var was = _scanout;
        _scanout = s;
        if (_scanout3d != null)
        {
            _scanout3d = null;
            if (s is null) _display.SetScanout(null);
        }
        if (s is null)
        {
            if (was is not null) _display.SetScanout(null);
            return;
        }
        if (was == s) return;
        _display.SetScanout(this);
    }

    /// <summary>A backend's resource on the scanout: the display gets its mode and no pixels (the renderer presents it).</summary>
    private void SetScanout3D((uint Id, int X, int Y, int W, int H) s)
    {
        var was = _scanout3d;
        _scanout = null;
        _scanout3d = s;
        if (was == s) return;
        _display.SetScanout(null);
        _display.SetScanout(this);
    }

    /// <summary>The scanout's mode (XRGB8888), or null.</summary>
    DisplayMode? IScanout.Mode
    {
        get
        {
            lock (_lock)
            {
                if (_scanout3d is { } t) return new DisplayMode(t.W, t.H, t.W * 4, false);
                return _scanout is { } s ? new DisplayMode(s.W, s.H, s.W * 4, false) : null;
            }
        }
    }

    /// <summary>Copies the scanout's rectangle into <paramref name="bgra"/> (rows of W * 4 bytes).</summary>
    DisplayMode? IScanout.Read(Span<byte> bgra)
    {
        lock (_lock)
        {
            if (_scanout is not { } s || s.Res.Host is not { } host) return null;
            int row = s.W * 4, stride = s.Res.Width * 4;
            if (bgra.Length < row * s.H) return null;
            for (int y = 0; y < s.H; y++)
                host.AsSpan((s.Y + y) * stride + s.X * 4, row).CopyTo(bgra.Slice(y * row, row));
            return new DisplayMode(s.W, s.H, row, false);
        }
    }

    /// <summary>TRANSFER_TO_HOST_2D: the rectangle's rows from the backing (row h at offset + h * stride) into the host copy.</summary>
    private void Transfer(Resource res, int x, int y, int w, int h, long offset)
    {
        if (res.Host is not { } host || res.Backing is not { Length: > 0 }) return;
        int stride = res.Width * 4, row = w * 4;
        var (ob, og, or) = s_formats[res.Format];
        bool direct = ob == 0 && og == 1 && or == 2;
        var tmp = direct ? null : new byte[row];
        for (int r = 0; r < h; r++)
        {
            int dst = (y + r) * stride + x * 4;
            if (direct)
            {
                Gather(res, offset + (long)r * stride, host.AsSpan(dst, row));
                continue;
            }
            Gather(res, offset + (long)r * stride, tmp);
            for (int i = 0; i < row; i += 4)
            {
                host[dst + i] = tmp![i + ob];
                host[dst + i + 1] = tmp[i + og];
                host[dst + i + 2] = tmp[i + or];
                host[dst + i + 3] = 0xff;
            }
        }
    }

    /// <summary>Copies dst.Length bytes at offset <paramref name="off"/> of the backing into <paramref name="dst"/>.</summary>
    private void Gather(Resource res, long off, Span<byte> dst)
    {
        var back = res.Backing!;
        var starts = res.Starts;
        int lo = 0, hi = starts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (starts[mid] <= off) lo = mid;
            else hi = mid - 1;
        }
        for (int i = lo; dst.Length > 0 && i < back.Length; i++)
        {
            long skip = off - starts[i];
            if (skip < 0 || skip >= back[i].Len) continue;
            int k = (int)Math.Min(dst.Length, back[i].Len - skip);
            new ReadOnlySpan<byte>(_mem.Base + back[i].Addr + (ulong)skip, k).CopyTo(dst);
            dst = dst[k..];
            off += k;
        }
    }

    // ------------------------------------------------------------------ EDID

    private static int CvtVblank(int h) => Math.Max(15, (int)Math.Ceiling(460e-6 * 60 * (h + 3) / (1 - 460e-6 * 60)));
    private static int EdidClock(int w, int h) => (int)Math.Round((w + 160.0) * (h + CvtVblank(h)) * 60 / 10000);

    /// <summary>The size offered for a wanted one: 64 to 4095 a side, shrunk until its 60 Hz clock fits the EDID.</summary>
    internal static DisplaySize Fit(DisplaySize s)
    {
        int w = s.Width, h = s.Height;
        if (w > 4095 || h > 4095)
        {
            double k = Math.Min(4095.0 / w, 4095.0 / h);
            w = Math.Min(4095, (int)Math.Round(w * k));
            h = Math.Min(4095, (int)Math.Round(h * k));
        }
        w = Math.Max(64, w);
        h = Math.Max(64, h);
        while (EdidClock(w, h) > 0xffff)
        {
            w = Math.Max(64, (int)(w * 0.99));
            h = Math.Max(64, (int)(h * 0.99));
        }
        return new DisplaySize(w, h);
    }

    /// <summary>An EDID 1.4 base block for one mode at 60 Hz (CVT reduced blanking), named "cslinux".</summary>
    internal static byte[] Edid(DisplaySize s)
    {
        var e = new byte[128];
        new byte[] { 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00 }.CopyTo(e, 0);
        int id = (3 << 10) | (19 << 5) | 12; // "CSL"
        e[8] = (byte)(id >> 8);
        e[9] = (byte)id;
        e[10] = 1;
        e[16] = 1;
        e[17] = 2026 - 1990;
        e[18] = 1;
        e[19] = 4;
        e[20] = 0xa5;
        e[23] = 120;
        e[24] = 0x06;
        new byte[] { 0xee, 0x91, 0xa3, 0x54, 0x4c, 0x99, 0x26, 0x0f, 0x50, 0x54 }.CopyTo(e, 25);
        for (int i = 38; i < 54; i++) e[i] = 1;
        int w = Math.Min(4095, s.Width), h = Math.Min(4095, s.Height);
        const int hb = 160, hfp = 48, hs = 32, vfp = 3, vs = 6;
        int vb = CvtVblank(h), clock = Math.Min(0xffff, EdidClock(w, h));
        const int d = 54;
        e[d] = (byte)clock;
        e[d + 1] = (byte)(clock >> 8);
        e[d + 2] = (byte)w;
        e[d + 3] = hb & 0xff;
        e[d + 4] = (byte)(((w >> 8) << 4) | (hb >> 8));
        e[d + 5] = (byte)h;
        e[d + 6] = (byte)vb;
        e[d + 7] = (byte)(((h >> 8) << 4) | (vb >> 8));
        e[d + 8] = hfp;
        e[d + 9] = hs;
        e[d + 10] = (vfp << 4) | vs;
        e[d + 17] = 0x1a;
        new byte[] { 0, 0, 0, 0xfc, 0 }.CopyTo(e, 72);
        "cslinux\n     "u8.ToArray().CopyTo(e, 77);
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 90);
        new byte[] { 0, 0, 0, 0x10, 0 }.CopyTo(e, 108);
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += e[i];
        e[127] = (byte)((256 - (sum & 0xff)) & 0xff);
        return e;
    }
}
