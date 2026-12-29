using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Net;
using Xunit;
using static CsLinux.Tests.Net.NetTestKit;

namespace CsLinux.Tests.Net;

/// <summary>The guest's UDP flows, DHCP and DNS (go-linux internal/netstack udp_test.go).</summary>
public class NetStackUdpTests
{
    private static Socket ListenUdp()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(Loopback(0));
        return s;
    }

    /// <summary>A UDP port of the loopback nobody listens on: one of 20000 to 29999 is no port 0's, and one free now stays free.</summary>
    private static IPEndPoint UnusedUdpPort()
    {
        for (int port = 20000 + Random.Shared.Next(10000); ; port = 20000 + (port - 20000 + 1) % 10000)
        {
            try
            {
                using var t = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                t.Bind(Loopback(port));
                return Loopback(port);
            }
            catch (SocketException)
            {
            }
        }
    }

    /// <summary>A datagram to a port nobody listens on is refused by the remote's host: the guest gets ICMP port unreachable quoting its datagram.</summary>
    [Fact]
    public void RefusedDatagramIsAnsweredPortUnreachable()
    {
        var l = new Link();
        var s = new NetStack(new LoopbackBackend(udp: UnusedUdpPort()), l.Deliver);
        try
        {
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 9999, "anyone?")));
            var f = l.Next();
            Assert.Equal((ProtoIcmp, 3, NetStack.IcmpPortUnreachable), (f[23], f[34], f[35]));
            var quote = f.AsSpan(42);
            Assert.Equal(RemoteIP, U32(f.AsSpan(26)));
            Assert.Equal(RemoteIP, U32(quote[16..]));
            Assert.Equal(9999, U16(quote[22..]));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>
    /// The remote's datagrams reach the guest from the address it sent to, with a checksum that
    /// verifies (a computed zero sent as it is); one beyond the guest's MTU is lost, as the stack
    /// sends no fragments.
    /// </summary>
    [Fact]
    public void RemoteDatagramsReachTheGuest()
    {
        using var remote = ListenUdp();
        var l = new Link();
        var s = new NetStack(new LoopbackBackend(udp: (IPEndPoint)remote.LocalEndPoint!), l.Deliver);
        try
        {
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 7, "hi")));
            var buf = new byte[64];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            remote.ReceiveTimeout = 60_000;
            int n = remote.ReceiveFrom(buf, ref from);
            Assert.Equal("hi", Encoding.ASCII.GetString(buf, 0, n));

            // Two bytes that make the datagram's checksum come out zero.
            var reply = new byte[10];
            BinaryPrimitives.WriteUInt16BigEndian(reply, 7);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), 40000);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4), 10);
            for (int x = 0; x < 1 << 16; x++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)x);
                if (NetStack.TransportSum(reply, RemoteIP, NetStack.GuestIP, ProtoUdp) == 0) break;
            }
            remote.SendTo(new byte[2000], from);
            remote.SendTo(reply.AsSpan(8).ToArray(), from);
            var f = l.Next();
            Assert.Equal((ProtoUdp, 34 + 10), (f[23], f.Length));
            var p = f.AsSpan(34);
            Assert.Equal((RemoteIP, 7, 40000), (U32(f.AsSpan(26)), U16(p), U16(p[2..])));
            Assert.Equal(0, U16(p[6..]));
            Assert.Equal(0, NetStack.TransportSum(p, RemoteIP, NetStack.GuestIP, ProtoUdp));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A flow's host end that says when it is closed.</summary>
    private sealed class Watched(INetConn conn, int port) : INetConn
    {
        public readonly int Port = port;
        public readonly ManualResetEventSlim Closed = new();
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => conn.ReadAsync(buffer, ct);
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => conn.WriteAsync(data, ct);
        public void ShutdownWrite() => conn.ShutdownWrite();

        public void Dispose()
        {
            Closed.Set();
            conn.Dispose();
        }
    }

    /// <summary>A backend whose UDP dials complete when the test lets them, each to a socket of the test's.</summary>
    private sealed class Held(IPEndPoint sink) : Nowhere
    {
        public readonly ManualResetEventSlim Release = new();
        public readonly BlockingCollection<Watched> Opened = [];

        public override Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct) => Task.Run<INetConn>(async () =>
        {
            Release.Wait(ct);
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await sock.ConnectAsync(sink, ct);
            var w = new Watched(new SocketConn(sock), to.Port);
            Opened.Add(w);
            return w;
        }, ct);
    }

    /// <summary>One flow more than the stack keeps drops one, and the dropped flow's connection is closed once its dial completes.</summary>
    [Fact]
    public void FlowsBeyondTheBoundDropOne()
    {
        using var sink = ListenUdp();
        var h = new Held((IPEndPoint)sink.LocalEndPoint!);
        var s = new NetStack(h, new Link().Deliver);
        try
        {
            for (int i = 0; i <= NetStack.MaxFlows; i++) s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, (ushort)(10000 + i), "x")));
            Assert.Equal(NetStack.MaxFlows, s.UdpCount);
            int dropped = -1;
            for (int i = 0; i <= NetStack.MaxFlows; i++)
                if (!s.HasFlow(40000, RemoteIP, (ushort)(10000 + i))) dropped = 10000 + i;
            Assert.True(dropped >= 0, "no flow dropped");
            h.Release.Set();
            for (int i = 0; i <= NetStack.MaxFlows; i++)
            {
                var w = Received(h.Opened);
                if (w.Port == dropped)
                {
                    Assert.True(w.Closed.Wait(Wait), "the dropped flow's connection stays open");
                    return;
                }
            }
            Assert.Fail($"no dial for the dropped flow to port {dropped}");
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A flow without a datagram for longer than the idle time is dropped by the sweep, which goes on while flows are left.</summary>
    [Fact]
    public void IdleFlowIsSweptAway()
    {
        using var sink = ListenUdp();
        var h = new Held((IPEndPoint)sink.LocalEndPoint!);
        h.Release.Set();
        var s = new NetStack(h, new Link().Deliver);
        try
        {
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 1, "idle")));
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 2, "active")));
            var conns = new Dictionary<int, Watched>();
            for (int i = 0; i < 2; i++)
            {
                var w = Received(h.Opened);
                conns[w.Port] = w;
            }
            s.AgeFlow(40000, RemoteIP, 1, NetStack.UdpIdle + TimeSpan.FromSeconds(1));
            s.ExpireFlows();
            Assert.True(conns[1].Closed.Wait(Wait));
            Assert.False(s.HasFlow(40000, RemoteIP, 1));
            Assert.True(s.HasFlow(40000, RemoteIP, 2));
            Assert.True(s.SweepDue);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A client's DHCP message of kind, with options before its kind.</summary>
    private static byte[] DhcpMessage(byte kind, params byte[] before)
    {
        var m = new byte[240];
        (m[0], m[1], m[2]) = (1, 1, 6);
        new byte[] { 0xde, 0xad, 0xbe, 0xef }.CopyTo(m, 4);
        NetStack.GuestMac.CopyTo(m, 28);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(236), 0x63825363);
        return [.. m, .. before, 53, 1, kind, 255];
    }

    /// <summary>Pad options of a DHCP message are passed over: the DISCOVER behind them gets its OFFER of the guest's address.</summary>
    [Fact]
    public void DhcpPassesOverPadOptions()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            s.Input(GuestFrame(Broadcast, ProtoUdp, Datagram(68, 67, DhcpMessage(1, 0, 0, 0))));
            var reply = l.Next().AsSpan(42);
            Assert.Equal((2, 0xdeadbeefu, NetStack.GuestIP), (reply[0], U32(reply[4..]), U32(reply[16..])));
            Assert.Equal((53, 2), (reply[240], reply[242]));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>The replies that stand for the transaction IDs whose checksum comes out zero carry 0, and verify.</summary>
    [Fact]
    public void DhcpRepliesWithAZeroSumCarryZero()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver) { ZeroDhcpSums = true };
        try
        {
            foreach (byte kind in new byte[] { 1, 3 })
            {
                s.Input(GuestFrame(Broadcast, ProtoUdp, Datagram(68, 67, DhcpMessage(kind))));
                var p = l.Next().AsSpan(34);
                Assert.Equal(0, U16(p[6..]));
                Assert.Equal(0, NetStack.TransportSum(p, NetStack.GatewayIP, Broadcast, ProtoUdp));
            }
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A REQUEST is acknowledged with the address, the router and the DNS server; an INFORM without an address or lease.</summary>
    [Fact]
    public void DhcpRequestAndInformAreAcknowledged()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            static Dictionary<byte, byte[]> Options(ReadOnlySpan<byte> r)
            {
                var o = new Dictionary<byte, byte[]>();
                for (int i = 240; i < r.Length && r[i] != 255; i += 2 + r[i + 1]) o[r[i]] = r.Slice(i + 2, r[i + 1]).ToArray();
                return o;
            }
            s.Input(GuestFrame(Broadcast, ProtoUdp, Datagram(68, 67, DhcpMessage(3))));
            var ack = l.Next().AsSpan(42);
            var o = Options(ack);
            Assert.Equal(NetStack.GuestIP, U32(ack[16..]));
            Assert.Equal([5], o[53]);
            Assert.Equal(NetStack.GatewayIP, U32(o[3]));
            Assert.Equal(NetStack.DnsIP, U32(o[6]));
            Assert.Equal(NetStack.Netmask, U32(o[1]));
            Assert.True(o.ContainsKey(51));
            s.Input(GuestFrame(Broadcast, ProtoUdp, Datagram(68, 67, DhcpMessage(8))));
            var inform = l.Next().AsSpan(42);
            Assert.Equal(0u, U32(inform[16..]));
            Assert.False(Options(inform).ContainsKey(51));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A backend that answers names from a table.</summary>
    private sealed class Resolver(Dictionary<string, IPAddress[]> names, Exception err) : Nowhere
    {
        public override Task<IPAddress[]> LookupAsync(string name, CancellationToken ct) =>
            names.TryGetValue(name, out var a) ? Task.FromResult(a) : Task.FromException<IPAddress[]>(err);
    }

    /// <summary>A name the backend fails to resolve is a server failure for the guest, and only the IPv4 addresses of a name are its answers.</summary>
    [Fact]
    public void LookupAnswers()
    {
        var l = new Link();
        var s = new NetStack(new Resolver(new() { ["mixed.test"] = [IPAddress.Parse("2001:db8::1"), IPAddress.Parse("192.0.2.7")] }, new IOException("the resolver is down")), l.Deliver);
        try
        {
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, Query(1, "down.test"))));
            var a = ReadAnswer(l.Next());
            Assert.Equal((1, 2, 0), (a.Id, a.Rcode, a.Addrs.Count));
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, Query(2, "mixed.test"))));
            a = ReadAnswer(l.Next());
            Assert.Equal((2, 0), (a.Id, a.Rcode));
            Assert.Equal([IPAddress.Parse("192.0.2.7")], a.Addrs);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A query for another type than A is answered at once with no records, without asking the backend.</summary>
    [Fact]
    public void OtherQueryTypesHaveNoRecords()
    {
        var l = new Link();
        var s = new NetStack(new Resolver([], new InvalidOperationException("asked")), l.Deliver);
        try
        {
            var q = Query(9, "v6.test");
            q[^3] = 28; // AAAA
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, q)));
            var a = ReadAnswer(l.Next());
            Assert.Equal((9, 0, 0), (a.Id, a.Rcode, a.Addrs.Count));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A backend whose lookups wait until the test lets them answer.</summary>
    private sealed class Stalled : Nowhere
    {
        public readonly BlockingCollection<string> Asked = [];
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<IPAddress[]> LookupAsync(string name, CancellationToken ct)
        {
            Asked.Add(name);
            await Release.Task.WaitAsync(ct);
            return [IPAddress.Parse("192.0.2.1")];
        }
    }

    /// <summary>Queries beyond the bound in flight are dropped, not asked of the backend; once the lookups end, queries are answered again.</summary>
    [Fact]
    public void LookupsInFlightAreBounded()
    {
        var b = new Stalled();
        var l = new Link();
        var s = new NetStack(b, l.Deliver);
        try
        {
            for (int id = 0; id <= NetStack.MaxLookups; id++) s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, Query((ushort)id, "slow.test"))));
            Assert.Equal(NetStack.MaxLookups, s.LookupsInFlight);
            for (int i = 0; i < NetStack.MaxLookups; i++) Received(b.Asked);
            b.Release.SetResult();
            var answered = new HashSet<ushort>();
            for (int i = 0; i < NetStack.MaxLookups; i++) answered.Add(ReadAnswer(l.Next()).Id);
            Assert.Equal(NetStack.MaxLookups, answered.Count);
            Assert.DoesNotContain((ushort)NetStack.MaxLookups, answered);
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, Query(1000, "slow.test"))));
            Received(b.Asked);
            Assert.Equal(1000, ReadAnswer(l.Next()).Id);
        }
        finally
        {
            s.Close();
        }
    }
}
