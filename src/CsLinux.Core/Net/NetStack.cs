using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace CsLinux.Net;

/// <summary>The backend's end of one TCP connection or UDP flow.</summary>
internal interface INetConn : IDisposable
{
    /// <summary>Reads bytes (TCP; 0 at the end) or one datagram (UDP).</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    /// <summary>Writes bytes (TCP) or sends one datagram (UDP).</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    /// <summary>The guest finished sending (TCP).</summary>
    void ShutdownWrite();
}

/// <summary>Carries what leaves the guest.</summary>
internal interface INetBackend
{
    /// <summary>Resolves a name to IPv4 addresses; <see cref="NameNotFoundException"/> is answered as NXDOMAIN.</summary>
    Task<IPAddress[]> LookupAsync(string name, CancellationToken ct);
    /// <summary>Connects; <see cref="DestinationDeniedException"/> when the rules do not allow it.</summary>
    Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct);
    /// <summary>Opens a flow: each write sends one datagram, each read takes one.</summary>
    Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct);
}

internal sealed class DestinationDeniedException() : Exception("destination denied");
internal sealed class NameNotFoundException() : Exception("no such name");

/// <summary>
/// The host's end of the guest's network device: a user-mode network stack that terminates the
/// guest's Ethernet frames. It answers ARP for a virtual subnet, runs a small DHCP and DNS
/// server, answers pings to the gateway, terminates the guest's TCP connections and forwards
/// its UDP flows, handing each one to an <see cref="INetBackend"/>, which decides what may
/// leave and makes the real connection. A port of go-linux's internal/netstack.
/// </summary>
/// <remarks>
/// <code>
/// 10.0.2.0/24   virtual subnet
/// 10.0.2.2      gateway
/// 10.0.2.3      DNS server (A queries, resolved by the backend)
/// 10.0.2.15     the guest (handed out by DHCP)
/// </code>
/// Nothing reaches the guest from outside on its own: there are no inbound connections or
/// datagrams, only answers. Not implemented: IPv6, IP fragments, ICMP other than echo to the
/// gateway, TCP options beyond MSS and window scale.
/// </remarks>
internal sealed partial class NetStack
{
    private const int EtherArp = 0x0806, EtherIPv4 = 0x0800;
    private const byte ProtoIcmp = 1, ProtoTcp = 6, ProtoUdp = 17;

    internal const uint Subnet = 0x0a000200, Netmask = 0xffffff00;
    internal const uint GatewayIP = 0x0a000202, DnsIP = 0x0a000203, GuestIP = 0x0a00020f;
    private const uint Broadcast = 0xffffffff;

    /// <summary>The most a frame for the guest carries above its IPv4 header: the guest's MTU is 1500.</summary>
    internal const int MaxPayload = 1500 - 20;
    internal const byte IcmpPortUnreachable = 3, IcmpProhibited = 13;
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(10);
    /// <summary>DNS queries in flight; more are dropped, and the guest's resolver asks again.</summary>
    internal const int MaxLookups = 64;

    internal static readonly byte[] GuestMac = [0x52, 0x54, 0x00, 0x12, 0x34, 0x56];
    internal static readonly byte[] GatewayMac = [0x52, 0x55, 0x0a, 0x00, 0x02, 0x02];

    /// <summary>A connection or flow as the guest sees it.</summary>
    private readonly record struct FlowKey(ushort GuestPort, uint IP, ushort Port);

    private readonly INetBackend _backend;
    /// <summary>Queues frames for the guest; must not block or call back into the stack.</summary>
    private readonly Action<List<byte[]>> _output;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _mu = new();
    private readonly List<byte[]> _tx = [];
    private int _batching;
    private bool _closed;
    /// <summary>Where frames for the guest go, as it last showed it.</summary>
    private readonly byte[] _guestMac = (byte[])GuestMac.Clone();
    private ushort _ipId;
    private readonly Dictionary<FlowKey, TcpConn> _tcp = [];
    private readonly Dictionary<FlowKey, UdpFlow> _udp = [];
    private Timer? _udpSweep;
    private int _lookups;

    public NetStack(INetBackend backend, Action<List<byte[]>> output)
    {
        _backend = backend;
        _output = output;
    }

    /// <summary>Resets every connection and drops every flow.</summary>
    public void Close()
    {
        lock (_mu)
        {
            if (_closed) return;
            _closed = true;
            _cts.Cancel();
            foreach (var c in _tcp.Values.ToList()) c.Close();
            foreach (var f in _udp.Values.ToList()) CloseFlow(f);
            _udpSweep?.Dispose();
        }
    }

    /// <summary>Takes one Ethernet frame the guest sent; copies what it keeps. Does not block.</summary>
    public void Input(ReadOnlySpan<byte> frame)
    {
        lock (_mu)
        {
            if (_closed || frame.Length < 14) return;
            _batching++;
            try
            {
                switch (BinaryPrimitives.ReadUInt16BigEndian(frame[12..]))
                {
                    case EtherArp: Arp(frame); break;
                    case EtherIPv4: IPv4(frame); break;
                }
            }
            finally
            {
                _batching--;
                FlushOutput();
            }
        }
    }

    /// <summary>Queues a frame; sends the batch at once unless a caller up the stack will. _mu is held.</summary>
    private void Emit(byte[] frame)
    {
        _tx.Add(frame);
        if (_batching == 0) FlushOutput();
    }

    private void FlushOutput()
    {
        if (_batching != 0 || _tx.Count == 0) return;
        var frames = new List<byte[]>(_tx);
        _tx.Clear();
        _output(frames);
    }

    /// <summary>
    /// The address a guest packet for <paramref name="ip"/> really goes to, or null for one that
    /// is the stack's own or never remote: the subnet, 0/8, loopback, multicast and above.
    /// </summary>
    private static IPAddress? Remote(uint ip)
    {
        if ((ip & Netmask) == Subnet || ip >> 24 == 0 || ip >> 24 == 127 || ip >> 28 >= 14) return null;
        return new IPAddress([(byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip]);
    }

    internal static uint ToUInt32(IPAddress a)
    {
        Span<byte> b = stackalloc byte[4];
        a.TryWriteBytes(b, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    private void Arp(ReadOnlySpan<byte> f)
    {
        if (f.Length < 42 || BinaryPrimitives.ReadUInt16BigEndian(f[20..]) != 1) return; // requests only
        uint senderIP = BinaryPrimitives.ReadUInt32BigEndian(f[28..]);
        uint targetIP = BinaryPrimitives.ReadUInt32BigEndian(f[38..]);
        if (targetIP == senderIP || targetIP == GuestIP || (targetIP & Netmask) != Subnet) return;
        f[22..28].CopyTo(_guestMac);
        var r = new byte[42];
        _guestMac.CopyTo(r, 0);
        GatewayMac.CopyTo(r, 6);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(12), EtherArp);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(14), 1); // Ethernet
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(16), EtherIPv4);
        r[18] = 6;
        r[19] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(20), 2); // reply
        GatewayMac.CopyTo(r, 22);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(28), targetIP);
        f[22..28].CopyTo(r.AsSpan(32));
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(38), senderIP);
        Emit(r);
    }

    private void IPv4(ReadOnlySpan<byte> f)
    {
        if (f.Length < 34 || f[14] >> 4 != 4) return;
        int headerLen = (f[14] & 15) * 4;
        int total = BinaryPrimitives.ReadUInt16BigEndian(f[16..]);
        int l4 = 14 + headerLen;
        int end = f.Length;
        if (total != 0) end = Math.Min(end, 14 + total);
        if (headerLen < 20 || end < l4) return;
        if ((BinaryPrimitives.ReadUInt16BigEndian(f[20..]) & 0x3fff) != 0) return; // fragments: not supported
        f[6..12].CopyTo(_guestMac);
        uint src = BinaryPrimitives.ReadUInt32BigEndian(f[26..]);
        uint dst = BinaryPrimitives.ReadUInt32BigEndian(f[30..]);
        // What an ICMP error quotes: the IP header and 8 bytes beyond it.
        var quote = f[14..Math.Min(end, l4 + 8)];
        switch (f[23])
        {
            case ProtoTcp: TcpInput(f[l4..end], dst); break;
            case ProtoUdp: UdpInput(f[l4..end], src, dst, quote); break;
            case ProtoIcmp: IcmpInput(f[l4..end], src, dst, quote); break;
        }
    }

    // ------------------------------------------------------------------ frames for the guest

    internal static ushort Fold(ulong sum)
    {
        while (sum > 0xffff) sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)~sum;
    }

    /// <summary>Adds the big-endian 16-bit words of <paramref name="b"/> to <paramref name="sum"/> (RFC 1071).</summary>
    internal static ulong Sum16(ReadOnlySpan<byte> b, ulong sum)
    {
        int i = 0;
        for (; i + 1 < b.Length; i += 2) sum += (uint)(b[i] << 8 | b[i + 1]);
        if (i < b.Length) sum += (uint)b[i] << 8;
        return sum;
    }

    /// <summary>The checksum of a TCP segment or UDP datagram with its pseudo header.</summary>
    internal static ushort TransportSum(ReadOnlySpan<byte> segment, uint src, uint dst, byte proto)
    {
        ulong pseudo = (src >> 16) + (src & 0xffff) + (dst >> 16) + (dst & 0xffff) + proto + (ulong)segment.Length;
        return Fold(Sum16(segment, pseudo));
    }

    /// <summary>Makes a frame with Ethernet and IPv4 headers for <paramref name="size"/> bytes above them.</summary>
    private byte[] Frame(byte[] dstMac, uint src, uint dst, byte proto, int size)
    {
        var f = new byte[34 + size];
        dstMac.CopyTo(f, 0);
        GatewayMac.CopyTo(f, 6);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(12), EtherIPv4);
        f[14] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(16), (ushort)(20 + size));
        _ipId++;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(18), _ipId);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(20), 0x4000); // don't fragment
        f[22] = 64;
        f[23] = proto;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(26), src);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(30), dst);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(24), Fold(Sum16(f.AsSpan(14, 20), 0)));
        return f;
    }

    private void SendUdp(byte[] dstMac, uint src, ushort srcPort, uint dst, ushort dstPort, ReadOnlySpan<byte> data)
    {
        if (8 + data.Length > MaxPayload) return; // no fragments: a datagram beyond the guest's MTU is lost
        var f = Frame(dstMac, src, dst, ProtoUdp, 8 + data.Length);
        var p = f.AsSpan(34);
        BinaryPrimitives.WriteUInt16BigEndian(p, srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(p[4..], (ushort)(8 + data.Length));
        data.CopyTo(p[8..]);
        // A sum of 0 stays 0, which says that the datagram has none, though RFC 768 sends it as
        // 0xffff: busybox's DHCP client drops a reply with that, and as it asks again with the same
        // transaction ID, every reply has the same sum (one ID in 65536).
        BinaryPrimitives.WriteUInt16BigEndian(p[6..], TransportSum(p, src, dst, ProtoUdp));
        Emit(f);
    }

    // ------------------------------------------------------------------ ICMP

    private void IcmpInput(ReadOnlySpan<byte> msg, uint src, uint dst, ReadOnlySpan<byte> quote)
    {
        if (msg.Length < 8 || msg[0] != 8) return; // echo requests only
        if (dst == GatewayIP || dst == DnsIP)
        {
            if (msg.Length > MaxPayload) return; // no fragments: a reply beyond the guest's MTU is lost
            var f = Frame(_guestMac, dst, src, ProtoIcmp, msg.Length);
            var p = f.AsSpan(34);
            msg.CopyTo(p);
            p[0] = 0;
            p[2] = p[3] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(p[2..], Fold(Sum16(p, 0)));
            Emit(f);
            return;
        }
        // Echo requests do not leave the host.
        if (Remote(dst) != null) IcmpUnreachable(quote, src, GatewayIP, IcmpProhibited);
    }

    /// <summary>Tells the guest that its packet (the IP header and 8 bytes beyond) reached nothing.</summary>
    private void IcmpUnreachable(ReadOnlySpan<byte> quote, uint to, uint from, byte code)
    {
        var f = Frame(_guestMac, from, to, ProtoIcmp, 8 + quote.Length);
        var p = f.AsSpan(34);
        p[0] = 3;
        p[1] = code;
        quote.CopyTo(p[8..]);
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], Fold(Sum16(p, 0)));
        Emit(f);
    }

    // ------------------------------------------------------------------ UDP: DHCP, DNS and flows

    /// <summary>
    /// How long a flow lives without a datagram either way: Linux's conntrack keeps a UDP flow
    /// that has seen replies 120 s (nf_conntrack_udp_timeout_stream), so a quiet flow, such as a
    /// QUIC connection between requests, keeps its host port as it would behind a Linux NAT.
    /// </summary>
    internal static readonly TimeSpan UdpIdle = TimeSpan.FromSeconds(120);
    /// <summary>Flows; a new one closes the least recently used.</summary>
    internal const int MaxFlows = 256;
    /// <summary>Datagrams a flow keeps until it is open; more are dropped, as a network may.</summary>
    private const int MaxWaiting = 16;

    /// <summary>One guest port talking to one remote address and port.</summary>
    private sealed class UdpFlow(FlowKey key)
    {
        public readonly FlowKey Key = key;
        /// <summary>The backend's end, null until dialing finishes.</summary>
        public INetConn? Conn;
        /// <summary>The guest's datagrams until then: the first of a flow is often its only one (a query).</summary>
        public List<byte[]>? Waiting = [];
        /// <summary>The last datagram's IP header and 8 bytes, for an ICMP error.</summary>
        public byte[] Quote = [];
        public long LastActive;
        public bool Closed;
    }

    private void UdpInput(ReadOnlySpan<byte> dgram, uint src, uint dst, ReadOnlySpan<byte> quote)
    {
        if (dgram.Length < 8) return;
        ushort srcPort = BinaryPrimitives.ReadUInt16BigEndian(dgram);
        ushort dstPort = BinaryPrimitives.ReadUInt16BigEndian(dgram[2..]);
        var payload = dgram[8..Math.Min(dgram.Length, Math.Max(8, (int)BinaryPrimitives.ReadUInt16BigEndian(dgram[4..])))];
        if (dstPort == 67)
        {
            Dhcp(payload);
            return;
        }
        if (dstPort == 53 && (dst == DnsIP || dst == GatewayIP))
        {
            DnsQuery(payload, src, srcPort, dst);
            return;
        }
        if (dst == Broadcast || dst >> 28 == 14) return;
        var key = new FlowKey(srcPort, dst, dstPort);
        if (!_udp.TryGetValue(key, out var flow))
        {
            var addr = Remote(dst);
            if (addr == null)
            {
                IcmpUnreachable(quote, src, dst, IcmpPortUnreachable);
                return;
            }
            flow = OpenFlow(key);
            var to = new IPEndPoint(addr, dstPort);
            Task.Run(() => DialFlowAsync(flow, to));
        }
        flow.Quote = quote.ToArray();
        flow.LastActive = Environment.TickCount64;
        if (flow.Conn == null)
        {
            if (flow.Waiting != null && flow.Waiting.Count < MaxWaiting) flow.Waiting.Add(payload.ToArray());
            return;
        }
        SendDatagram(flow, payload.ToArray());
    }

    /// <summary>Sends one datagram of the guest; a datagram socket's send does not wait for the network. _mu is held.</summary>
    private void SendDatagram(UdpFlow flow, byte[] payload)
    {
        ValueTask t;
        try
        {
            t = flow.Conn!.WriteAsync(payload, _cts.Token);
        }
        catch (Exception e)
        {
            FlowFailed(flow, e);
            return;
        }
        if (t.IsCompletedSuccessfully) return;
        _ = Observe(t);

        async Task Observe(ValueTask w)
        {
            try
            {
                await w.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                lock (_mu) FlowFailed(flow, e);
            }
        }
    }

    private UdpFlow OpenFlow(FlowKey key)
    {
        if (_udp.Count >= MaxFlows) CloseFlow(_udp.Values.MinBy(f => f.LastActive)!);
        var flow = new UdpFlow(key);
        _udp[key] = flow;
        _udpSweep ??= new Timer(_ => ExpireFlows(), null, UdpIdle / 4, Timeout.InfiniteTimeSpan);
        return flow;
    }

    /// <summary>
    /// Opens a new flow's backend end, which may wait, then sends what the guest sent meanwhile
    /// and passes the remote's datagrams on. A refusal reaches the guest as ICMP: prohibited
    /// when the rules deny the flow, port unreachable otherwise.
    /// </summary>
    private async Task DialFlowAsync(UdpFlow flow, IPEndPoint to)
    {
        INetConn? conn = null;
        Exception? err = null;
        try
        {
            conn = await _backend.DialUdpAsync(to, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            err = e;
        }
        lock (_mu)
        {
            if (flow.Closed)
            {
                conn?.Dispose();
                return;
            }
            if (conn == null)
            {
                CloseFlow(flow);
                if (flow.Quote.Length > 0)
                    IcmpUnreachable(flow.Quote, GuestIP, flow.Key.IP, err is DestinationDeniedException ? IcmpProhibited : IcmpPortUnreachable);
                return;
            }
            flow.Conn = conn;
            var waiting = flow.Waiting!;
            flow.Waiting = null;
            foreach (var payload in waiting)
            {
                SendDatagram(flow, payload);
                if (flow.Closed) return;
            }
        }
        await ReadFlowAsync(flow).ConfigureAwait(false);
    }

    /// <summary>Passes the remote's datagrams to the guest until the flow ends.</summary>
    private async Task ReadFlowAsync(UdpFlow flow)
    {
        var buf = new byte[64 << 10];
        while (true)
        {
            int n = 0;
            Exception? err = null;
            try
            {
                n = await flow.Conn!.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                err = e;
            }
            lock (_mu)
            {
                if (flow.Closed) return;
                if (err != null)
                {
                    FlowFailed(flow, err);
                    return;
                }
                flow.LastActive = Environment.TickCount64;
                SendUdp(_guestMac, flow.Key.IP, flow.Key.Port, GuestIP, flow.Key.GuestPort, buf.AsSpan(0, n));
            }
        }
    }

    /// <summary>Ends a flow whose socket failed; a refusal by the remote reaches the guest as port unreachable. _mu is held.</summary>
    private void FlowFailed(UdpFlow flow, Exception err)
    {
        if (flow.Closed) return;
        CloseFlow(flow);
        if (err is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset } && flow.Quote.Length > 0)
            IcmpUnreachable(flow.Quote, GuestIP, flow.Key.IP, IcmpPortUnreachable);
    }

    /// <summary>Drops a flow. _mu is held.</summary>
    private void CloseFlow(UdpFlow flow)
    {
        if (flow.Closed) return;
        flow.Closed = true;
        if (_udp.TryGetValue(flow.Key, out var f) && f == flow) _udp.Remove(flow.Key);
        flow.Waiting = null;
        flow.Conn?.Dispose();
    }

    internal void ExpireFlows()
    {
        lock (_mu)
        {
            _udpSweep?.Dispose();
            _udpSweep = null;
            long old = Environment.TickCount64 - (long)UdpIdle.TotalMilliseconds;
            foreach (var f in _udp.Values.ToList())
                if (f.LastActive < old) CloseFlow(f);
            if (_udp.Count > 0 && !_closed)
                _udpSweep = new Timer(_ => ExpireFlows(), null, UdpIdle / 4, Timeout.InfiniteTimeSpan);
        }
    }

    private void Dhcp(ReadOnlySpan<byte> p)
    {
        const uint Magic = 0x63825363;
        if (p.Length < 240 || p[0] != 1 || BinaryPrimitives.ReadUInt32BigEndian(p[236..]) != Magic) return;
        byte kind = 0;
        for (int i = 240; i < p.Length && p[i] != 255;)
        {
            if (p[i] == 0)
            {
                i++;
                continue;
            }
            if (i + 1 >= p.Length) break;
            if (p[i] == 53 && i + 2 < p.Length) kind = p[i + 2];
            i += 2 + p[i + 1];
        }
        const byte Discover = 1, Offer = 2, Request = 3, Ack = 5, Inform = 8;
        byte reply;
        switch (kind)
        {
            case Discover: reply = Offer; break;
            case Request or Inform: reply = Ack; break;
            default: return;
        }
        var opts = new List<byte> { 53, 1, reply };
        void Add32(byte code, uint v)
        {
            opts.Add(code);
            opts.Add(4);
            opts.Add((byte)(v >> 24));
            opts.Add((byte)(v >> 16));
            opts.Add((byte)(v >> 8));
            opts.Add((byte)v);
        }
        Add32(54, GatewayIP); // server
        if (kind != Inform) Add32(51, 86400); // lease
        Add32(1, Netmask);
        Add32(3, GatewayIP); // router
        Add32(6, DnsIP);
        Add32(28, Subnet | ~Netmask);
        opts.Add(255);

        var r = new byte[240 + opts.Count];
        r[0] = 2;
        r[1] = 1;
        r[2] = 6;
        p[4..8].CopyTo(r.AsSpan(4));     // transaction id
        p[10..12].CopyTo(r.AsSpan(10));  // flags
        p[12..16].CopyTo(r.AsSpan(12));  // the client's address
        if (kind != Inform) BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(16), GuestIP);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(20), GatewayIP);
        p[28..44].CopyTo(r.AsSpan(28)); // the client's hardware address
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(236), Magic);
        opts.CopyTo(r, 240);
        if (ZeroDhcpSums) ZeroSum(r);
        SendUdp([255, 255, 255, 255, 255, 255], GatewayIP, 67, Broadcast, 68, r);
        if (reply == Ack) p[28..34].CopyTo(_guestMac);
    }

    /// <summary>Answers one query of the guest's resolver: an A query by the backend, any other type with no records.</summary>
    private void DnsQuery(ReadOnlySpan<byte> q, uint src, ushort srcPort, uint dst)
    {
        // One question, queries only.
        if (q.Length < 12 || (q[2] & 0x80) != 0 || BinaryPrimitives.ReadUInt16BigEndian(q[4..]) != 1) return;
        var name = new System.Text.StringBuilder();
        int i = 12;
        while (i < q.Length && q[i] != 0)
        {
            int n = q[i];
            if ((n & 0xc0) != 0 || i + 1 + n > q.Length) return;
            if (name.Length > 0) name.Append('.');
            foreach (byte b in q.Slice(i + 1, n)) name.Append((char)b);
            i += 1 + n;
        }
        if (i + 5 > q.Length) return;
        const ushort TypeA = 1, ClassIN = 1;
        var question = q[..(i + 5)].ToArray();
        if (BinaryPrimitives.ReadUInt16BigEndian(q[(i + 1)..]) != TypeA || BinaryPrimitives.ReadUInt16BigEndian(q[(i + 3)..]) != ClassIN)
        {
            DnsReply(question, [], 0, src, srcPort, dst);
            return;
        }
        if (_lookups >= MaxLookups) return;
        _lookups++;
        string host = name.ToString();
        Task.Run(async () =>
        {
            IPAddress[] addrs = [];
            byte rcode = 0;
            const byte NameError = 3, ServerFailure = 2;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(LookupTimeout);
                addrs = await _backend.LookupAsync(host, timeout.Token).ConfigureAwait(false);
                if (addrs.Length == 0) rcode = NameError;
            }
            catch (NameNotFoundException)
            {
                rcode = NameError;
            }
            catch (Exception)
            {
                rcode = ServerFailure;
            }
            lock (_mu)
            {
                _lookups--;
                if (_closed) return;
                DnsReply(question, addrs, rcode, src, srcPort, dst);
            }
        });
    }

    /// <summary>Answers a question (the query up to the end of its question) with addresses. _mu is held.</summary>
    private void DnsReply(byte[] question, IPAddress[] addrs, byte rcode, uint src, ushort srcPort, uint dst)
    {
        var r = new List<byte>(question);
        int answers = 0;
        foreach (var a in addrs)
        {
            if (a.AddressFamily != AddressFamily.InterNetwork) continue;
            // The name again, A, IN, 60 s, 4 bytes.
            r.AddRange([0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4]);
            r.AddRange(a.GetAddressBytes());
            answers++;
        }
        var b = r.ToArray();
        // A response, recursion desired as asked, recursion available.
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)(0x8000 | (question[2] & 1) << 8 | 0x80 | rcode));
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)answers);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), 0);
        SendUdp(_guestMac, dst, 53, src, srcPort, b);
    }
}
