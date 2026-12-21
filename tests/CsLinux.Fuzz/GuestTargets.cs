using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CsLinux.Virtio;
using Wasm2Cs.Runtime;

namespace CsLinux.Fuzz;

/// <summary>
/// Packets the guest's AF_VSOCK driver sends the host (VsockHost.HandlePacket): every host program,
/// file share and exec goes through them. The input is packets, each a fix byte, a u16 length and
/// the packet; the fix byte's bits make the header point at what the host has (bit 0: the cids,
/// bit 1: the stream type, bit 2: a listening port, bit 3: the length field), so that the input
/// gets past the first checks.
/// </summary>
internal sealed class VsockTarget : ITarget
{
    public string Name => "vsock";
    public string Description => "vsock packets from the guest (VsockHost.HandlePacket)";
    private const ulong GuestCid = 3;
    private const uint Listening = 1000, Dialed = 7;
    private static readonly uint FirstHostPort = VsockHost.FirstHostPort;

    private static byte[] Packet(byte fix, uint src, uint dst, ushort op, ReadOnlySpan<byte> payload, uint bufAlloc = 1 << 18, uint fwd = 0, uint flags = 0)
    {
        var p = VsockHost.Encode(new VsockHost.Header
        {
            SrcCid = GuestCid, DstCid = VsockHost.HostCid, SrcPort = src, DstPort = dst, Type = VsockHost.TypeStream, Op = op,
            BufAlloc = bufAlloc, FwdCnt = fwd, Flags = flags,
        }, payload);
        var framed = new byte[3 + p.Length];
        framed[0] = fix;
        BinaryPrimitives.WriteUInt16LittleEndian(framed.AsSpan(1), (ushort)p.Length);
        p.CopyTo(framed, 3);
        return framed;
    }

    public IEnumerable<byte[]> Seeds()
    {
        byte all = 0x0f;
        yield return [
            .. Packet(all, 50000, Listening, VsockHost.OpRequest, []),
            .. Packet(all, 50000, Listening, VsockHost.OpReadWrite, "hello"u8),
            .. Packet(all, 50000, Listening, VsockHost.OpCreditUpdate, [], 4096, 5),
            .. Packet(all, 50000, Listening, VsockHost.OpCreditRequest, []),
            .. Packet(all, 50000, Listening, VsockHost.OpShutdown, [], flags: VsockHost.ShutdownSend),
            .. Packet(all, 50000, Listening, VsockHost.OpShutdown, [], flags: VsockHost.ShutdownReceive | VsockHost.ShutdownSend),
            .. Packet(all, 50000, Listening, VsockHost.OpReset, []),
        ];
        // The host's dial: the guest answers, sends, and closes.
        yield return [
            .. Packet(0x0b, Dialed, FirstHostPort, VsockHost.OpResponse, []),
            .. Packet(0x0b, Dialed, FirstHostPort, VsockHost.OpReadWrite, new byte[3000]),
            .. Packet(0x0b, Dialed, FirstHostPort, VsockHost.OpReadWrite, new byte[300000]),
            .. Packet(0x0b, Dialed, FirstHostPort, VsockHost.OpCreditUpdate, [], 0, uint.MaxValue),
            .. Packet(0x0b, Dialed, FirstHostPort, VsockHost.OpShutdown, [], flags: 3),
        ];
        // Many connections and packets to nothing.
        var many = new List<byte>();
        for (uint i = 0; i < 64; i++) many.AddRange(Packet(all, 40000 + i, Listening, VsockHost.OpRequest, []));
        many.AddRange(Packet(0, 1, 2, 99, "x"u8));
        yield return [.. many];
    }

    public void Run(byte[] input)
    {
        long delivered = 0;
        int packets = 0;
        Interlocked.Exchange(ref s_written, 0);
        var host = new VsockHost(p => Interlocked.Add(ref delivered, p.Length));
        host.GuestReady(GuestCid, 65536 + VsockHost.HeaderSize);
        var accepted = new List<VsockConnection>();
        using var listen = host.Listen(Listening, c =>
        {
            lock (accepted) accepted.Add(c);
        });
        using var cts = new CancellationTokenSource();
        var dial = host.DialAsync(Dialed, cts.Token);
        for (int at = 0; at + 3 <= input.Length;)
        {
            byte fix = input[at];
            int len = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(at + 1)), input.Length - at - 3);
            var p = input.AsSpan(at + 3, len).ToArray();
            at += 3 + len;
            if (p.Length >= VsockHost.HeaderSize)
            {
                if ((fix & 1) != 0)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(p, GuestCid);
                    BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(8), VsockHost.HostCid);
                }
                if ((fix & 2) != 0) BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(28), VsockHost.TypeStream);
                if ((fix & 4) != 0) BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(20), Listening);
                if ((fix & 8) != 0) BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), (uint)(p.Length - VsockHost.HeaderSize));
            }
            host.HandlePacket(p);
            packets++;
            // What the host's side does with a connection: reads what came, and writes.
            if ((fix & 0x10) != 0)
            {
                VsockConnection[] now;
                lock (accepted) now = [.. accepted];
                foreach (var c in now) Exercise(c, fix);
                if (dial.IsCompletedSuccessfully) Exercise(dial.Result, fix);
            }
        }
        cts.Cancel();
        host.Close();
        try
        {
            dial.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException e) when (e.InnerException is OperationCanceledException or IOException)
        {
        }
        lock (accepted) foreach (var c in accepted) c.Dispose();
        // The host answers a packet with a few at most, never a flood.
        if (delivered > 64L * (packets + 2) * (VsockHost.HeaderSize + 64) + 8L * input.Length + Interlocked.Read(ref s_written) * 2)
            throw new InvalidOperationException($"the host sent {delivered} bytes for {packets} packets");
    }

    // What the host's side wrote: the host sends that on, in packets of its own.
    private static long s_written;

    private static void Exercise(VsockConnection c, byte fix)
    {
        try
        {
            var buf = new byte[256];
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5));
            if (c.ReadAsync(buf, cts.Token).AsTask().Wait(TimeSpan.FromMilliseconds(20)) && (fix & 0x20) != 0) c.Dispose();
            int n = (fix & 0x40) != 0 ? 70000 : 10;
            Interlocked.Add(ref s_written, n);
            var w = c.WriteAsync(new byte[n], cts.Token).AsTask();
            w.Wait(TimeSpan.FromMilliseconds(20));
        }
        catch (AggregateException e) when (e.InnerException is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// 9P2000.L requests to a file share (P9Server over HostDirFs, cslinux -v): the guest's kernel
/// sends them, but nothing in them is trusted. The input is requests, each a type byte (an index
/// into the request types, or with the high bit the raw type), a u16 length and the body. The
/// session starts with Tversion and Tattach of fid 0 at the export's root. Beside the export, a
/// directory with a file the guest must never reach: the run fails if it changed, or if anything
/// appeared outside the export; a request that ends with an exception no file system error
/// explains fails it too.
/// </summary>
internal sealed class P9Target : ITarget
{
    public string Name => "p9";
    public string Description => "9P2000.L requests to a host directory share (P9Server, HostDirFs), with an escape check";

    private static readonly byte[] Types =
    [
        P9Server.Twalk, P9Server.Tlopen, P9Server.Tlcreate, P9Server.Tread, P9Server.Twrite, P9Server.Tclunk, P9Server.Treaddir,
        P9Server.Tgetattr, P9Server.Tsetattr, P9Server.Tmkdir, P9Server.Tsymlink, P9Server.Treadlink, P9Server.Trenameat,
        P9Server.Trename, P9Server.Tlink, P9Server.Tunlinkat, P9Server.Tremove, P9Server.Txattrwalk, P9Server.Txattrcreate,
        P9Server.Tstatfs, P9Server.Tfsync, P9Server.Tlock, P9Server.Tgetlock, P9Server.Tmknod, P9Server.Tflush, P9Server.Tversion,
        P9Server.Tattach, P9Server.Tauth,
    ];

    private static Exception? s_unexpected;

    static P9Target() => P9Server.Unexpected = e => s_unexpected ??= e;

    private static byte[] Body(params object[] fields)
    {
        var b = new List<byte>();
        foreach (var f in fields)
        {
            switch (f)
            {
                case byte v: b.Add(v); break;
                case ushort v: b.AddRange(BitConverter.GetBytes(v)); break;
                case uint v: b.AddRange(BitConverter.GetBytes(v)); break;
                case ulong v: b.AddRange(BitConverter.GetBytes(v)); break;
                case string v:
                    var s = Encoding.UTF8.GetBytes(v);
                    b.AddRange(BitConverter.GetBytes((ushort)s.Length));
                    b.AddRange(s);
                    break;
                case byte[] v: b.AddRange(v); break;
            }
        }
        return [.. b];
    }

    private static byte[] Req(byte type, params object[] fields)
    {
        var body = Body(fields);
        int index = Array.IndexOf(Types, type);
        return [index < 0 ? (byte)(0x80 | type) : (byte)index, (byte)body.Length, (byte)(body.Length >> 8), .. body];
    }

    public IEnumerable<byte[]> Seeds()
    {
        const uint None = uint.MaxValue;
        yield return [
            .. Req(P9Server.Twalk, 0u, 1u, (ushort)0),
            .. Req(P9Server.Tlcreate, 1u, "new", 2u, 0x1A4u, 0u),
            .. Req(P9Server.Twrite, 1u, 0UL, 5u, "hello"u8.ToArray()),
            .. Req(P9Server.Tread, 1u, 0UL, 100u),
            .. Req(P9Server.Tfsync, 1u, 0u),
            .. Req(P9Server.Tlock, 1u, (byte)1, 0u, 0UL, 0UL, 1u, "client"),
            .. Req(P9Server.Tgetlock, 1u, (byte)1, 0UL, 0UL, 1u, "client"),
            .. Req(P9Server.Tclunk, 1u),
            .. Req(P9Server.Twalk, 0u, 2u, (ushort)1, "file"),
            .. Req(P9Server.Tlopen, 2u, 2u),
            .. Req(P9Server.Tsetattr, 2u, 0x1FFu, 0x1EDu, 0u, 0u, 3UL, 1UL, 0UL, 2UL, 0UL),
            .. Req(P9Server.Tgetattr, 2u, 0x3FFFUL),
            .. Req(P9Server.Txattrwalk, 2u, 3u, ""),
            .. Req(P9Server.Tread, 3u, 0UL, 4096u),
            .. Req(P9Server.Txattrcreate, 2u, "user.k", 3UL, 0u),
            .. Req(P9Server.Twrite, 2u, 0UL, 3u, "abc"u8.ToArray()),
            .. Req(P9Server.Tclunk, 2u),
        ];
        yield return [
            .. Req(P9Server.Tmkdir, 0u, "d", 0x1EDu, 0u),
            .. Req(P9Server.Tsymlink, 0u, "s", "../outside/canary", 0u),
            .. Req(P9Server.Twalk, 0u, 4u, (ushort)1, "s"),
            .. Req(P9Server.Treadlink, 4u),
            .. Req(P9Server.Tlopen, 4u, 2u),
            .. Req(P9Server.Twalk, 0u, 5u, (ushort)2, "out", "canary"),
            .. Req(P9Server.Tlopen, 5u, 0x202u),
            .. Req(P9Server.Twalk, 0u, 6u, (ushort)1, ".."),
            .. Req(P9Server.Tlcreate, 6u, "escaped", 2u, 0x1A4u, 0u),
            .. Req(P9Server.Trenameat, 0u, "file", 0u, "../moved"),
            .. Req(P9Server.Tlink, 0u, 0u, "hard"),
            .. Req(P9Server.Twalk, 0u, 7u, (ushort)1, "d"),
            .. Req(P9Server.Treaddir, 0u, 0UL, 8192u),
            .. Req(P9Server.Tmknod, 7u, "fifo", 0x11A4u, 0u, 0u, 0u),
            .. Req(P9Server.Trename, 7u, 0u, "d2"),
            .. Req(P9Server.Tunlinkat, 0u, "d2", 0x200u),
            .. Req(P9Server.Tstatfs, 0u),
            .. Req(P9Server.Twalk, 0u, 8u, (ushort)1, "abs"),
            .. Req(P9Server.Tmkdir, 8u, "inabs", 0x1EDu, 0u),
            .. Req(P9Server.Tremove, 5u),
            .. Req(P9Server.Tflush, (ushort)1),
            .. Req(P9Server.Tattach, 9u, None, "u", "fs0", 0u),
            .. Req(P9Server.Tversion, 512u, "9P2000.L"),
        ];
    }

    public void Run(byte[] input)
    {
        string root = Targets.TempDir("p9-");
        try
        {
            string export = Path.Combine(root, "export"), outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(export);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "canary"), "never reached\n");
            File.WriteAllText(Path.Combine(export, "file"), "content\n");
            Directory.CreateDirectory(Path.Combine(export, "sub"));
            File.CreateSymbolicLink(Path.Combine(export, "out"), "../outside");
            File.CreateSymbolicLink(Path.Combine(export, "abs"), outside);
            string before = Inventory(root, export);

            var server = new P9Server();
            var e = server.Add(new HostDirFs(export), readOnly: (input.Length > 0 && input[0] == 0xff));
            var requests = new MemoryStream();
            void Put(byte type, byte[] body)
            {
                Span<byte> h = stackalloc byte[7];
                BinaryPrimitives.WriteUInt32LittleEndian(h, (uint)(7 + body.Length));
                h[4] = type;
                BinaryPrimitives.WriteUInt16LittleEndian(h[5..], 1);
                requests.Write(h);
                requests.Write(body);
            }
            Put(P9Server.Tversion, Body((uint)(128 << 10), "9P2000.L"));
            Put(P9Server.Tattach, Body(0u, uint.MaxValue, "user", e.Name, 0u));
            for (int at = 0; at + 3 <= input.Length;)
            {
                byte t = input[at];
                int len = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(at + 1)), input.Length - at - 3);
                Put((t & 0x80) != 0 ? (byte)(t & 0x7f) : Types[t % Types.Length], input.AsSpan(at + 3, len).ToArray());
                at += 3 + len;
            }
            requests.Position = 0;
            s_unexpected = null;
            bool reset = false;
            server.Serve(new Duplex(requests), () => reset = true);
            _ = reset;
            if (s_unexpected is { } bug) throw new InvalidOperationException("a request ended with an exception the guest saw as EIO", bug);
            string after = Inventory(root, export);
            if (after != before) throw new InvalidOperationException($"the guest reached outside its share:\n--- before\n{before}--- after\n{after}");
        }
        finally
        {
            try
            {
                MakeRemovable(root);
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Every entry under dir, never through a symbolic link: the guest makes links to anywhere
    /// (to "/"), and Directory.Enumerate* with RecurseSubdirectories follows them.
    /// </summary>
    private static IEnumerable<string> Walk(string dir, string? skip)
    {
        var pending = new Stack<string>([dir]);
        while (pending.TryPop(out var d))
        {
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(d, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var path in entries)
            {
                if (path == skip) continue;
                yield return path;
                var info = new FileInfo(path);
                if (info.LinkTarget is null && (info.Attributes & FileAttributes.Directory) != 0) pending.Push(path);
            }
        }
    }

    /// <summary>What is in root outside the export: names, kinds and the contents' hashes.</summary>
    private static string Inventory(string root, string export)
    {
        var sb = new StringBuilder();
        // The share's root is the guest's (its mode, its times); what is in it too.
        foreach (var path in Walk(root, skip: export).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            sb.Append(path[root.Length..]);
            if (info.LinkTarget is { } link) sb.Append(" -> ").Append(link);
            else if (File.Exists(path)) sb.Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..16]).Append(' ').Append(Convert.ToString((int)info.UnixFileMode, 8));
            else sb.Append('/').Append(' ').Append(Convert.ToString((int)new DirectoryInfo(path).UnixFileMode, 8));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static void MakeRemovable(string root)
    {
        foreach (var d in Walk(root, skip: null).Where(p => (File.GetAttributes(p) & FileAttributes.Directory) != 0 && new DirectoryInfo(p).LinkTarget is null).Prepend(root))
        {
            try
            {
                File.SetUnixFileMode(d, (UnixFileMode)0x1C0);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Reads the requests, drops the replies.</summary>
    private sealed class Duplex(Stream input) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Write(ReadOnlySpan<byte> buffer) { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// Virtqueues in guest memory the kernel's driver set up (VirtioHost, Virtqueue, the balloon):
/// rings and descriptors the host reads with raw pointers. The input is: the queue's size, its
/// three addresses and the device's notifies, then the guest memory (1 MiB, the input repeated).
/// Every address the host follows must stay within the memory.
/// </summary>
internal sealed unsafe class VirtqueueTarget : ITarget
{
    public string Name => "virtqueue";
    public string Description => "virtqueue rings and descriptors in guest memory (VirtioHost, Virtqueue, VirtioBalloon)";
    private const int Pages = 16; // 1 MiB of 64 KiB pages

    private sealed class Echo : IVirtioDevice
    {
        public int DeviceId => 99;
        public ulong Features => 0;
        public int[] QueueSizes { get; } = [256, 8];
        public byte[] Config() => new byte[8];
        public void ConfigWrite(int offset, ReadOnlySpan<byte> data) { }
        public void Reset() { }

        public void Notify(Virtqueue q)
        {
            while (q.Pop() is { } chain)
            {
                var data = q.Read(chain, 1 << 16);
                int n = q.Write(chain, data);
                q.Push(chain, n);
            }
        }
    }

    private static byte[] Seed(ushort num, uint desc, uint avail, uint used, Action<byte[]> fill)
    {
        var b = new byte[24 + 0x20000];
        BinaryPrimitives.WriteUInt16LittleEndian(b, num);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), desc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(6), avail);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(10), used);
        b[14] = 4; // notifies
        b[15] = 0; // device and queue choice
        var m = new byte[0x20000];
        fill(m);
        m.CopyTo(b, 24);
        return b;
    }

    private static void Ring(byte[] m, uint desc, uint avail, int chains, int perChain, bool write)
    {
        int d = 0;
        for (int c = 0; c < chains; c++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan((int)avail + 4 + 2 * c), (ushort)d);
            for (int k = 0; k < perChain; k++, d++)
            {
                var e = m.AsSpan((int)desc + 16 * d);
                BinaryPrimitives.WriteUInt64LittleEndian(e, 0x8000 + 0x100 * (ulong)d);
                BinaryPrimitives.WriteUInt32LittleEndian(e[8..], 64);
                ushort flags = (ushort)((k < perChain - 1 ? 1 : 0) | (write && k > 0 ? 2 : 0));
                BinaryPrimitives.WriteUInt16LittleEndian(e[12..], flags);
                BinaryPrimitives.WriteUInt16LittleEndian(e[14..], (ushort)(d + 1));
            }
        }
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan((int)avail + 2), (ushort)chains);
    }

    public IEnumerable<byte[]> Seeds()
    {
        yield return Seed(64, 0x1000, 0x2000, 0x3000, m => Ring(m, 0x1000, 0x2000, 8, 3, true));
        yield return Seed(128, 0x1000, 0x2000, 0x3000, m => Ring(m, 0x1000, 0x2000, 4, 1, false));
        var b = Seed(128, 0x1000, 0x2000, 0x3000, m => Ring(m, 0x1000, 0x2000, 16, 2, true));
        b[15] = 0x83; // the balloon's reporting queue
        yield return b;
    }

    public void Run(byte[] input)
    {
        if (input.Length < 24) return;
        using var memory = new LinearMemory(Pages, Pages, guarded: true, is64: true);
        var view = new LinearMemoryView(memory);
        var mem = new Span<byte>(memory.Base, checked((int)memory.Size));
        if (input.Length > 24)
            for (int at = 0; at < mem.Length; at += input.Length - 24)
                input.AsSpan(24, Math.Min(input.Length - 24, mem.Length - at)).CopyTo(mem[at..]);
        int raised = 0;
        var host = new VirtioHost(view, () => raised++);
        var echo = new Echo();
        var balloon = new VirtioBalloon((a, l) => memory.Discard(a, l));
        host.Add(echo);
        host.Add(balloon);
        int dev = (input[15] & 0x80) != 0 ? 1 : 0;
        int queue = input[15] & 0x7f;
        int num = BinaryPrimitives.ReadUInt16LittleEndian(input);
        long desc = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(2)), avail = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(6)), used = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(10));
        if ((input[16] & 1) != 0) desc |= (long)input[17] << 32;
        host.SetFeatures(dev, (long)BinaryPrimitives.ReadUInt64LittleEndian(input.AsSpan(16)));
        host.SetStatus(dev, 15);
        if (host.QueueSet(dev, queue, num, desc, avail, used) != 0) return;
        for (int i = 0; i < Math.Min((int)input[14], 64); i++)
        {
            host.Notify(dev, queue);
            host.Interrupt(dev);
            // The driver makes more chains available between notifies.
            BinaryPrimitives.WriteUInt16LittleEndian(mem[(int)Math.Min(avail + 2, (long)mem.Length - 2)..], (ushort)(i * 7 + input[i % input.Length]));
            if (i == 3) host.Config(dev, input[18], 16, input[19], (input[20] & 1) != 0);
            if (i == 5 && (input[20] & 2) != 0) host.SetStatus(dev, 0);
        }
    }
}

/// <summary>
/// What a guest process sends the host when it runs a host program (vsock port 1019, any guest
/// process may connect): the Start frame, then replies (HostProgramSession).
/// </summary>
internal sealed class WireTarget : ITarget
{
    public string Name => "wire";
    public string Description => "host program sessions from guest processes (HostProgramSession, vsock port 1019)";

    private static byte[] Frame(uint op, uint id, byte[] payload)
    {
        var f = new byte[Wire.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(f, op);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(f, Wire.HeaderBytes);
        return f;
    }

    public IEnumerable<byte[]> Seeds()
    {
        var e = new WireEncoder();
        e.U32(Wire.Version);
        e.String("/run/cslinux/prog");
        for (int i = 0; i < 6; i++) e.U32((uint)i);
        e.Strings(["prog", "-x", "arg"]);
        e.Strings(["A=1", "PATH=/bin"]);
        var start = Frame(Wire.Start, 0, e.ToArray());
        yield return [.. start, .. Frame(Wire.Reply, 1, [0, 0, 0, 0, 1, 2]), .. Frame(Wire.Reply, 9, [])];
        yield return [.. start, .. Frame(Wire.Reply, 1, [5, 0, 0, 0])];
    }

    public void Run(byte[] input)
    {
        var s = HostProgramSession.Accept(new MemoryStream(input, writable: false));
        _ = (s.File, s.Args, s.Env);
    }
}
