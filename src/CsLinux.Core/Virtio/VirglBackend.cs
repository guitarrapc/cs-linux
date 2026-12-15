using System.Buffers.Binary;

namespace CsLinux.Virtio;

/// <summary>What the renderer offers: capsets by id, and each virgl format's block layout.</summary>
internal sealed record GpuInit(IReadOnlyList<(uint Id, uint Version, byte[] Data)> Capsets, uint[] Formats);

/// <summary>A command for the renderer (rewritten for packed transfers), header first.</summary>
internal sealed record GpuRequest(byte[] Cmd, byte[]? Data = null, int ReadLen = 0);

/// <summary>The renderer's answer: 0 (OK) or a virtio-gpu response type, and a readback's packed bytes.</summary>
internal readonly record struct GpuReply(uint Code, byte[]? Data = null);

/// <summary>How the device side reaches the renderer (unkernel's GpuLink).</summary>
internal interface IGpuLink
{
    /// <summary>The renderer's capsets and formats, once one is up.</summary>
    Task<GpuInit> Init { get; }
    /// <summary>Whether a renderer can be had now (a page to run it is there).</summary>
    bool Available { get; }
    /// <summary>Load the renderer (the guest's first 3D use).</summary>
    void Start();
    /// <summary>Run a command and answer, in order with posts.</summary>
    Task<GpuReply> Call(GpuRequest req);
    /// <summary>Run a command; no answer.</summary>
    void Post(GpuRequest req);
    /// <summary>The device reset: the renderer drops the guest's contexts and resources.</summary>
    void Reset();
}

/// <summary>
/// The device side of virtio-gpu 3D (unkernel's VirglGpuBackend, js/core/gl-gpu.ts): offers
/// VIRTIO_GPU_F_VIRGL and virglrenderer's capsets, keeps what needs the guest's memory (each 3D
/// resource's backing pages) and hands the renderer commands and packed transfer data. The
/// renderer (virglrenderer on WebGL2) runs where the link leads: the viewer page.
/// </summary>
/// <remarks>
/// Commands that answer only OK and carry no fence are answered at once and posted; fenced ones
/// and readbacks wait for the renderer. A transfer needs the renderer's format table, so it
/// waits for the renderer's init, and every later send goes after it so the renderer sees the
/// commands in order. Capsets are asked when a GL program opens the device: without a renderer
/// (no page) they fail at once, so the guest's Mesa falls back to software rendering instead of
/// waiting.
/// </remarks>
internal sealed unsafe class VirglBackend
{
    public const ulong FeatureVirgl = 1;
    private const int Hdr = 24;
    private const uint FlagFence = 1, TargetBuffer = 0;
    private const uint CmdCtxCreate = 0x0200, CmdCtxDestroy = 0x0201, CmdCtxAttach = 0x0202, CmdCtxDetach = 0x0203,
        CmdResourceCreate3D = 0x0204, CmdTransferToHost3D = 0x0205, CmdTransferFromHost3D = 0x0206, CmdSubmit3D = 0x0207,
        CmdGetCapsetInfo = 0x0108, CmdGetCapset = 0x0109, CmdResourceUnref = 0x0102, CmdSetScanout = 0x0103,
        CmdResourceFlush = 0x0104, CmdAttachBacking = 0x0106, CmdDetachBacking = 0x0107, CmdTransferToHost2D = 0x0105;
    private const uint RespOkNodata = 0x1100, RespOkCapsetInfo = 0x1102, RespOkCapset = 0x1103, ErrUnspec = 0x1200,
        ErrInvalidResource = 0x1203, ErrInvalidParameter = 0x1205;

    /// <summary>virglrenderer's capsets: ids, versions and sizes are constants of the module (VIRGL_CAPSETS).</summary>
    private static readonly (uint Id, uint Version, uint Size)[] s_capsets = [(1, 1, 308), (2, 2, 1408)];
    private static readonly TimeSpan InitWait = TimeSpan.FromSeconds(30);

    private sealed class Resource3D(uint target, uint format, uint width, uint height)
    {
        public uint Target { get; } = target;
        public uint Format { get; } = format;
        public uint Width { get; } = width;
        public uint Height { get; } = height;
        public VirtqBuffer[]? Backing;
        public long[] Starts = [];
    }

    private readonly record struct Packing(int Row, int Rows, int Layers, long SrcStride, long SrcLayer, long Offset, int Len);

    private readonly IGpuLink _link;
    private readonly LinearMemoryView _mem;
    private readonly object _sync = new();
    private readonly Dictionary<uint, Resource3D> _resources = [];
    private readonly HashSet<uint> _contexts = [];
    private readonly Dictionary<uint, byte[]> _pending = [];
    private GpuInit? _init;
    private bool _started;
    private Task? _tail;

    public VirglBackend(IGpuLink link, LinearMemoryView mem)
    {
        _link = link;
        _mem = mem;
        link.Init.ContinueWith(t => { if (t.IsCompletedSuccessfully) _init = t.Result; }, TaskScheduler.Default);
    }

    public int CapsetCount => s_capsets.Length;

    /// <summary>The size of a 3D resource (not a buffer), or null.</summary>
    public (int Width, int Height)? Size(uint id)
    {
        lock (_sync) return _resources.TryGetValue(id, out var r) && r.Target != TargetBuffer ? ((int)r.Width, (int)r.Height) : null;
    }

    public void Reset()
    {
        lock (_sync)
        {
            _resources.Clear();
            _contexts.Clear();
            _pending.Clear();
            _tail = null;
            _started = false;
        }
        _link.Reset();
    }

    private static byte[] Resp(uint type, int size = Hdr)
    {
        var b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b, type);
        return b;
    }

    private static Task<byte[]> Now(uint type) => Task.FromResult(Resp(type));

    /// <summary>A command the 2D model does not handle (or a resource it does not know). Called in order, on one thread.</summary>
    public Task<byte[]> Command(byte[] cmd)
    {
        if (cmd.Length < Hdr) return Now(ErrInvalidParameter);
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(cmd.AsSpan(at));
        uint type = U32(0);
        bool fenced = (U32(4) & FlagFence) != 0;
        bool Need(int n) => cmd.Length >= Hdr + n;
        lock (_sync)
        {
            switch (type)
            {
                case CmdGetCapsetInfo:
                    {
                        if (!Need(4)) return Now(ErrInvalidParameter);
                        uint i = U32(Hdr);
                        var o = Resp(RespOkCapsetInfo, Hdr + 16);
                        if (i < s_capsets.Length)
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr), s_capsets[i].Id);
                            BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 4), s_capsets[i].Version);
                            BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 8), s_capsets[i].Size);
                        }
                        return Task.FromResult(o);
                    }
                case CmdGetCapset:
                    {
                        if (!Need(8)) return Now(ErrInvalidParameter);
                        uint id = U32(Hdr);
                        if (_init == null && !_link.Available) return Now(ErrUnspec);
                        StartLocked();
                        return WithInit(init =>
                        {
                            foreach (var c in init.Capsets)
                            {
                                if (c.Id != id) continue;
                                var o = Resp(RespOkCapset, Hdr + c.Data.Length);
                                c.Data.CopyTo(o, Hdr);
                                return o;
                            }
                            return Resp(ErrInvalidParameter);
                        });
                    }
                case CmdResourceCreate3D:
                    {
                        if (!Need(44)) return Now(ErrInvalidParameter);
                        uint id = U32(Hdr);
                        if (id == 0 || _resources.ContainsKey(id)) return Now(ErrInvalidResource);
                        _resources[id] = new Resource3D(U32(Hdr + 4), U32(Hdr + 8), U32(Hdr + 16), U32(Hdr + 20));
                        StartLocked();
                        return Send(new GpuRequest(cmd), fenced);
                    }
                case CmdResourceUnref:
                    if (!Need(8)) return Now(ErrInvalidParameter);
                    if (!_resources.Remove(U32(Hdr))) return Now(ErrInvalidResource);
                    return Send(new GpuRequest(cmd), fenced);
                case CmdAttachBacking:
                    {
                        if (!Need(8)) return Now(ErrInvalidParameter);
                        if (!_resources.TryGetValue(U32(Hdr), out var res)) return Now(ErrInvalidResource);
                        uint n = U32(Hdr + 4);
                        if (n > 1 << 20 || !Need(8 + 16 * (int)n)) return Now(ErrInvalidParameter);
                        var backing = new VirtqBuffer[n];
                        var starts = new long[n];
                        long total = 0;
                        for (int i = 0; i < n; i++)
                        {
                            int at = Hdr + 8 + 16 * i;
                            ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(cmd.AsSpan(at));
                            uint len = U32(at + 8);
                            if (!_mem.InRange(addr, len)) return Now(ErrInvalidParameter);
                            backing[i] = new VirtqBuffer(addr, len);
                            starts[i] = total;
                            total += len;
                        }
                        res.Backing = backing;
                        res.Starts = starts;
                        return Now(RespOkNodata);
                    }
                case CmdDetachBacking:
                    {
                        if (!Need(8)) return Now(ErrInvalidParameter);
                        if (!_resources.TryGetValue(U32(Hdr), out var res)) return Now(ErrInvalidResource);
                        res.Backing = null;
                        res.Starts = [];
                        return Now(RespOkNodata);
                    }
                case CmdTransferToHost3D:
                case CmdTransferFromHost3D:
                    {
                        if (!Need(48)) return Now(ErrInvalidParameter);
                        if (!_resources.TryGetValue(U32(Hdr + 32), out var res)) return Now(ErrInvalidResource);
                        Adopt(U32(16));
                        bool toHost = type == CmdTransferToHost3D;
                        if (_tail != null || _init == null) return After(() => Transfer(cmd, res, toHost, fenced));
                        return Transfer(cmd, res, toHost, fenced);
                    }
                case CmdCtxCreate:
                    {
                        if (!Need(8)) return Now(ErrInvalidParameter);
                        uint id = U32(16);
                        // Before any 3D use, held: a 2D client's context never needs the renderer.
                        if (!_started && !_contexts.Contains(id))
                        {
                            _pending[id] = cmd;
                            return Now(RespOkNodata);
                        }
                        _contexts.Add(id);
                        return Send(new GpuRequest(cmd), fenced);
                    }
                case CmdCtxDestroy:
                    {
                        uint id = U32(16);
                        if (_pending.Remove(id) || !_contexts.Remove(id)) return Now(RespOkNodata);
                        return Send(new GpuRequest(cmd), fenced);
                    }
                case CmdCtxAttach:
                case CmdCtxDetach:
                    if (!Need(4) || !_resources.ContainsKey(U32(Hdr))) return Now(RespOkNodata);
                    Adopt(U32(16));
                    return Send(new GpuRequest(cmd), fenced);
                case CmdSubmit3D:
                    Adopt(U32(16));
                    StartLocked();
                    return Send(new GpuRequest(cmd), fenced);
                case CmdSetScanout:
                case CmdResourceFlush:
                    if (!_started) return Now(RespOkNodata);
                    return Send(new GpuRequest(cmd), fenced);
                default:
                    return Now(type == CmdTransferToHost2D ? ErrInvalidResource : ErrUnspec);
            }
        }
    }

    /// <summary>A command names a context the renderer has not made: make it there first.</summary>
    private void Adopt(uint ctx)
    {
        if (ctx == 0 || _contexts.Contains(ctx)) return;
        _contexts.Add(ctx);
        if (!_pending.Remove(ctx, out var b))
        {
            b = Resp(CmdCtxCreate, Hdr + 72);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), ctx);
        }
        StartLocked();
        _ = Send(new GpuRequest(b), false);
    }

    private void StartLocked()
    {
        if (_started) return;
        _started = true;
        _link.Start();
        foreach (var id in _pending.Keys.ToArray()) Adopt(id);
    }

    private Task<byte[]> WithInit(Func<GpuInit, byte[]> f)
    {
        if (_init is { } i) return Task.FromResult(f(i));
        return _link.Init.WaitAsync(InitWait).ContinueWith(t => t.IsCompletedSuccessfully ? f(t.Result) : Resp(ErrUnspec), TaskScheduler.Default);
    }

    /// <summary>Runs <paramref name="f"/> once the renderer's init came and after every send that waited before it.</summary>
    private Task<byte[]> After(Func<Task<byte[]>> f)
    {
        var before = _tail ?? _link.Init.WaitAsync(InitWait).ContinueWith(static _ => { }, TaskScheduler.Default);
        var p = before.ContinueWith(_ =>
        {
            lock (_sync) return f();
        }, TaskScheduler.Default).Unwrap();
        Task tail = p.ContinueWith(static _ => { }, TaskScheduler.Default);
        _tail = tail;
        tail.ContinueWith(_ =>
        {
            lock (_sync)
            {
                if (_tail == tail) _tail = null;
            }
        }, TaskScheduler.Default);
        return p;
    }

    private Task<byte[]> Send(GpuRequest req, bool fenced) => _tail != null ? After(() => SendNow(req, fenced)) : SendNow(req, fenced);

    private Task<byte[]> SendNow(GpuRequest req, bool fenced)
    {
        if (!fenced)
        {
            _link.Post(req);
            return Now(RespOkNodata);
        }
        return _link.Call(req).ContinueWith(t => Resp(t.IsCompletedSuccessfully && t.Result.Code == 0 ? RespOkNodata : t.IsCompletedSuccessfully ? t.Result.Code : ErrUnspec), TaskScheduler.Default);
    }

    private Packing? Pack(Resource3D res, byte[] cmd)
    {
        uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(cmd.AsSpan(at));
        uint w = U32(Hdr + 12), h = U32(Hdr + 16), d = Math.Max(1, U32(Hdr + 20));
        long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(cmd.AsSpan(Hdr + 24));
        int level = (int)U32(Hdr + 36);
        uint stride = U32(Hdr + 40), layerStride = U32(Hdr + 44);
        if (res.Target == TargetBuffer) return new Packing((int)w, 1, 1, 0, 0, offset, (int)w);
        uint f = _init is { } i && res.Format < i.Formats.Length ? i.Formats[res.Format] : 0;
        uint bw = f & 0xff, bh = (f >> 8) & 0xff, bs = f >> 16;
        if (bw == 0 || bh == 0 || bs == 0 || level > 31) return null;
        static uint Minify(uint v, int level) => Math.Max(1, v >> level);
        long nbx = (Math.Max(1, w) + bw - 1) / bw, nby = (Math.Max(1, h) + bh - 1) / bh;
        long srcStride = stride != 0 ? stride : (Minify(res.Width, level) + bw - 1) / bw * bs;
        long srcLayer = layerStride != 0 ? layerStride : (Minify(res.Height, level) + bh - 1) / bh * srcStride;
        long row = nbx * bs, len = row * nby * d;
        if (len > 256 << 20) return null;
        return new Packing((int)row, (int)nby, (int)d, srcStride, srcLayer, offset, (int)len);
    }

    private Task<byte[]> Transfer(byte[] cmd, Resource3D res, bool toHost, bool fenced)
    {
        if (Pack(res, cmd) is not { } p) return Now(ErrInvalidParameter);
        // The command as the renderer runs it: the packed buffer from offset 0.
        var o = (byte[])cmd.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(o.AsSpan(Hdr + 24), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 40), res.Target == TargetBuffer ? 0 : (uint)p.Row);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(Hdr + 44), res.Target == TargetBuffer ? 0 : (uint)(p.Row * p.Rows));
        if (toHost)
        {
            var data = new byte[p.Len];
            Rows(res, p, (src, at, n) => Gather(res, src, data.AsSpan(at, n)));
            return SendNow(new GpuRequest(o, data), fenced);
        }
        return _link.Call(new GpuRequest(o, null, p.Len)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return Resp(ErrUnspec);
            var x = t.Result;
            if (x.Code == 0 && x.Data is { } data)
                lock (_sync) Rows(res, p, (dst, at, n) => Scatter(res, dst, data.AsSpan(at, Math.Min(n, Math.Max(0, data.Length - at)))));
            return Resp(x.Code == 0 ? RespOkNodata : x.Code);
        }, TaskScheduler.Default);
    }

    private static void Rows(Resource3D res, Packing p, Action<long, int, int> f)
    {
        if (res.Backing is not { Length: > 0 }) return;
        int at = 0;
        for (int l = 0; l < p.Layers; l++)
            for (int r = 0; r < p.Rows; r++, at += p.Row) f(p.Offset + l * p.SrcLayer + r * p.SrcStride, at, p.Row);
    }

    private static int EntryAt(long[] starts, long off)
    {
        int lo = 0, hi = starts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (starts[mid] <= off) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Copies dst.Length bytes at offset <paramref name="off"/> of the backing into <paramref name="dst"/> (zeros past it).</summary>
    private void Gather(Resource3D res, long off, Span<byte> dst)
    {
        var back = res.Backing!;
        for (int i = EntryAt(res.Starts, off); dst.Length > 0 && i < back.Length; i++)
        {
            long skip = off - res.Starts[i];
            if (skip < 0 || skip >= back[i].Len) continue;
            int k = (int)Math.Min(dst.Length, back[i].Len - skip);
            new ReadOnlySpan<byte>(_mem.Base + back[i].Addr + (ulong)skip, k).CopyTo(dst);
            dst = dst[k..];
            off += k;
        }
        dst.Clear();
    }

    /// <summary>Copies <paramref name="src"/> into the backing at offset <paramref name="off"/> (what falls past it is dropped).</summary>
    private void Scatter(Resource3D res, long off, ReadOnlySpan<byte> src)
    {
        if (res.Backing is not { } back) return;
        for (int i = EntryAt(res.Starts, off); src.Length > 0 && i < back.Length; i++)
        {
            long skip = off - res.Starts[i];
            if (skip < 0 || skip >= back[i].Len) continue;
            int k = (int)Math.Min(src.Length, back[i].Len - skip);
            src[..k].CopyTo(new Span<byte>(_mem.Base + back[i].Addr + (ulong)skip, k));
            src = src[k..];
            off += k;
        }
    }
}
