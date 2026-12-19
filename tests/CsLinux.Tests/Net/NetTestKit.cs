using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using CsLinux.Net;

namespace CsLinux.Tests.Net;

/// <summary>What the stack tests share (go-linux's internal/netstack stack_test.go and tcp_test.go helpers).</summary>
internal static class NetTestKit
{
    public const byte ProtoIcmp = 1, ProtoTcp = 6, ProtoUdp = 17;
    public const byte Fin = 1, Syn = 2, Rst = 4, Psh = 8, Ack = 16;
    /// <summary>The address the guest connects to in these tests (93.184.216.34).</summary>
    public const uint RemoteIP = 0x5db8d822;
    public const uint Broadcast = 0xffffffff;

    /// <summary>What nothing comes in: a failure, not a wait for the test run's timeout.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(1);

    public static T Received<T>(BlockingCollection<T> c)
    {
        if (!c.TryTake(out var v, Wait)) throw new TimeoutException("nothing came in a minute");
        return v!;
    }

    public static T Received<T>(Task<T> t)
    {
        if (!t.Wait(Wait)) throw new TimeoutException("nothing came in a minute");
        return t.Result;
    }

    public static void Received(Task t)
    {
        if (!t.Wait(Wait)) throw new TimeoutException("nothing came in a minute");
    }

    /// <summary>An IPv4 frame from the guest to dst.</summary>
    public static byte[] GuestFrame(uint dst, byte proto, ReadOnlySpan<byte> l4)
    {
        var f = new byte[34 + l4.Length];
        NetStack.GatewayMac.CopyTo(f, 0);
        NetStack.GuestMac.CopyTo(f, 6);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(12), 0x0800);
        f[14] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(16), (ushort)(20 + l4.Length));
        f[22] = 64;
        f[23] = proto;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(26), NetStack.GuestIP);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(30), dst);
        l4.CopyTo(f.AsSpan(34));
        return f;
    }

    public static byte[] TcpSegment(ushort srcPort, ushort dstPort, uint seq, byte flags)
    {
        var s = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(s, srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(2), dstPort);
        BinaryPrimitives.WriteUInt32BigEndian(s.AsSpan(4), seq);
        s[12] = 5 << 4;
        s[13] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(14), 65535);
        return s;
    }

    public static byte[] Datagram(ushort srcPort, ushort dstPort, ReadOnlySpan<byte> payload)
    {
        var d = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(d, srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(2), dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(4), (ushort)d.Length);
        payload.CopyTo(d.AsSpan(8));
        return d;
    }

    public static byte[] Datagram(ushort srcPort, ushort dstPort, string payload) => Datagram(srcPort, dstPort, Encoding.ASCII.GetBytes(payload));

    public static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16BigEndian(b);
    public static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32BigEndian(b);

    /// <summary>The DNS query of the guest's resolver for name's A records.</summary>
    public static byte[] Query(ushort id, string name)
    {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, 0, 1, 0, 1]);
        return [.. q];
    }

    /// <summary>The DNS reply in a frame for the guest: its id, rcode and addresses.</summary>
    public static (ushort Id, int Rcode, List<IPAddress> Addrs) ReadAnswer(byte[] f)
    {
        if (f[23] != ProtoUdp || U16(f.AsSpan(34)) != 53) throw new Xunit.Sdk.XunitException($"a frame of protocol {f[23]}, want a DNS reply");
        var r = f.AsSpan(42);
        var addrs = new List<IPAddress>();
        int i = 12;
        while (r[i] != 0) i += 1 + r[i];
        i += 5;
        for (int n = U16(r[6..]); n > 0; n--)
        {
            addrs.Add(new IPAddress(r.Slice(i + 12, 4)));
            i += 16;
        }
        return (U16(r), r[3] & 0xf, addrs);
    }

    public static IPEndPoint Loopback(int port) => new(IPAddress.Loopback, port);
}

/// <summary>Collects the frames the stack sends the guest.</summary>
internal sealed class Link
{
    private readonly BlockingCollection<byte[]> _frames = [];
    public readonly ConcurrentQueue<int> Batches = new();

    public void Deliver(List<byte[]> frames)
    {
        Batches.Enqueue(frames.Count);
        foreach (var f in frames) _frames.Add(f);
    }

    public byte[] Next()
    {
        if (!_frames.TryTake(out var f, NetTestKit.Wait)) throw new TimeoutException("no frame came for the guest");
        return f;
    }

    public bool TryNext(TimeSpan wait, out byte[] f) => _frames.TryTake(out f!, wait);
}

/// <summary>A backend that carries nothing.</summary>
internal class Nowhere : INetBackend
{
    public virtual Task<IPAddress[]> LookupAsync(string name, CancellationToken ct) => Task.FromException<IPAddress[]>(new NameNotFoundException());
    public virtual Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct) => Task.FromException<INetConn>(new DestinationDeniedException());
    public virtual Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct) => Task.FromException<INetConn>(new DestinationDeniedException());
}

/// <summary>A backend that reaches services on the host's loopback, whatever address the guest asked for.</summary>
internal sealed class LoopbackBackend(IPEndPoint? tcp = null, IPEndPoint? udp = null) : Nowhere
{
    public override async Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(tcp!, ct);
        return new SocketConn(s);
    }

    public override async Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await s.ConnectAsync(udp!, ct);
        return new SocketConn(s);
    }
}

/// <summary>One direction of an in-memory connection: bytes in order, then the end.</summary>
internal sealed class HalfPipe
{
    private readonly Channel<byte[]> _ch = Channel.CreateUnbounded<byte[]>();
    private byte[]? _rest;
    private int _off;

    public void Write(ReadOnlySpan<byte> b)
    {
        if (!_ch.Writer.TryWrite(b.ToArray())) throw new IOException("the pipe is closed");
    }

    public void Complete() => _ch.Writer.TryComplete();

    public async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct)
    {
        while (_rest == null || _off == _rest.Length)
        {
            if (!await _ch.Reader.WaitToReadAsync(ct)) return 0;
            if (_ch.Reader.TryRead(out _rest)) _off = 0;
        }
        int n = Math.Min(buf.Length, _rest.Length - _off);
        _rest.AsSpan(_off, n).CopyTo(buf.Span);
        _off += n;
        return n;
    }
}

/// <summary>An in-memory connection (Go's net.Pipe): the stack's end is the <see cref="INetConn"/>, the test's the remote.</summary>
internal sealed class PipeConn : INetConn
{
    private readonly HalfPipe _toHost = new(), _toRemote = new();
    public readonly Remote End;

    public PipeConn() => End = new Remote(this);

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _toHost.ReadAsync(buffer, ct);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        _toRemote.Write(data.Span);
        return ValueTask.CompletedTask;
    }

    public void ShutdownWrite() => _toRemote.Complete();

    public void Dispose()
    {
        _toRemote.Complete();
        _toHost.Complete();
    }

    /// <summary>The remote end of the connection.</summary>
    internal sealed class Remote(PipeConn p)
    {
        public void Write(string s) => p._toHost.Write(Encoding.ASCII.GetBytes(s));
        public void Write(byte[] b) => p._toHost.Write(b);

        public int Read(byte[] buf) => NetTestKit.Received(p._toRemote.ReadAsync(buf, default).AsTask());

        public byte[] ReadFull(int n)
        {
            var buf = new byte[n];
            for (int got = 0; got < n;)
            {
                int r = NetTestKit.Received(p._toRemote.ReadAsync(buf.AsMemory(got), default).AsTask());
                if (r == 0) throw new EndOfStreamException();
                got += r;
            }
            return buf;
        }

        public byte[] ReadAll()
        {
            var ms = new MemoryStream();
            var buf = new byte[4096];
            int n;
            while ((n = Read(buf)) > 0) ms.Write(buf, 0, n);
            return ms.ToArray();
        }

        public void Close()
        {
            p._toHost.Complete();
            p._toRemote.Complete();
        }
    }
}

/// <summary>A backend whose TCP connections end in the test: each one is a <see cref="PipeConn"/>, whose remote end the test gets.</summary>
internal sealed class Pipes : Nowhere
{
    public readonly BlockingCollection<PipeConn.Remote> Remotes = [];

    public override Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct)
    {
        var p = new PipeConn();
        Remotes.Add(p.End);
        return Task.FromResult<INetConn>(p);
    }

    public PipeConn.Remote Remote() => NetTestKit.Received(Remotes);
}

/// <summary>A TCP segment the stack sent the guest.</summary>
internal readonly record struct Segment(uint Seq, uint Ack, byte Flags, ushort Window, byte[] Payload)
{
    /// <summary>The next frame for the guest, which must be a TCP segment whose checksum verifies.</summary>
    public static Segment Next(Link l)
    {
        var f = l.Next();
        if (f.Length < 54 || f[23] != NetTestKit.ProtoTcp) throw new Xunit.Sdk.XunitException($"a frame of {f.Length} bytes and protocol {f[23]}, want a TCP segment");
        var p = f.AsSpan(34);
        ushort sum = NetStack.TransportSum(p, NetTestKit.U32(f.AsSpan(26)), NetTestKit.U32(f.AsSpan(30)), NetTestKit.ProtoTcp);
        if (sum != 0) throw new Xunit.Sdk.XunitException($"a segment whose checksum does not verify ({sum:x})");
        return new(NetTestKit.U32(p[4..]), NetTestKit.U32(p[8..]), p[13], NetTestKit.U16(p[14..]), p[((p[12] >> 4) * 4)..].ToArray());
    }
}

/// <summary>The guest's end of one TCP connection, as the test plays it.</summary>
internal sealed class GuestConn(NetStack s, ushort port)
{
    public ushort Port = port;
    public ushort DstPort = 80;
    /// <summary>The guest's next sequence number, and the next one it expects of the stack.</summary>
    public uint Nxt = 1000, Rcv;
    /// <summary>What the guest advertises.</summary>
    public ushort Window = 65535;

    /// <summary>Sends one segment with seq and the guest's options.</summary>
    public void SendAt(uint seq, byte flags, ReadOnlySpan<byte> options, ReadOnlySpan<byte> payload)
    {
        var seg = new byte[20 + options.Length + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(seg, Port);
        BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2), DstPort);
        BinaryPrimitives.WriteUInt32BigEndian(seg.AsSpan(4), seq);
        if ((flags & NetTestKit.Ack) != 0) BinaryPrimitives.WriteUInt32BigEndian(seg.AsSpan(8), Rcv);
        seg[12] = (byte)((20 + options.Length) / 4 << 4);
        seg[13] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(14), Window);
        options.CopyTo(seg.AsSpan(20));
        payload.CopyTo(seg.AsSpan(20 + options.Length));
        s.Input(NetTestKit.GuestFrame(NetTestKit.RemoteIP, NetTestKit.ProtoTcp, seg));
    }

    /// <summary>Sends one segment in order and moves the guest's sequence on.</summary>
    public void Send(byte flags, ReadOnlySpan<byte> payload = default)
    {
        SendAt(Nxt, flags, [], payload);
        Nxt += (uint)payload.Length;
        if ((flags & (NetTestKit.Syn | NetTestKit.Fin)) != 0) Nxt++;
    }

    public void Send(byte flags, string payload) => Send(flags, Encoding.ASCII.GetBytes(payload));

    /// <summary>Sends SYN and takes the SYN-ACK.</summary>
    public Segment Open(Link l)
    {
        Send(NetTestKit.Syn);
        var synAck = Segment.Next(l);
        if (synAck.Flags != (NetTestKit.Syn | NetTestKit.Ack) || synAck.Ack != Nxt)
            throw new Xunit.Sdk.XunitException($"answer to SYN: flags {synAck.Flags:x}, ack {synAck.Ack}; want SYN|ACK acknowledging {Nxt}");
        Rcv = synAck.Seq + 1;
        return synAck;
    }

    /// <summary>Opens the connection and completes the handshake.</summary>
    public void Connect(Link l)
    {
        Open(l);
        Send(NetTestKit.Ack);
    }

    /// <summary>Takes segments until size bytes of data have come, each in order.</summary>
    public string Receive(Link l, int size)
    {
        var data = new List<byte>();
        while (data.Count < size)
        {
            var seg = Segment.Next(l);
            if (seg.Payload.Length == 0) continue;
            if (seg.Seq != Rcv) throw new Xunit.Sdk.XunitException($"data at {seg.Seq}, want it at {Rcv}");
            data.AddRange(seg.Payload);
            Rcv += (uint)seg.Payload.Length;
        }
        return Encoding.ASCII.GetString([.. data]);
    }
}
