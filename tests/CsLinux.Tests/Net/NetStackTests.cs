using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CsLinux.Net;
using Xunit;
using static CsLinux.Tests.Net.NetTestKit;

namespace CsLinux.Tests.Net;

/// <summary>The stack's frames, DNS, ICMP and checksums (go-linux internal/netstack stack_test.go, checksum_test.go, perf_test.go).</summary>
public class NetStackTests
{
    [Fact]
    public void DeniedConnectionIsReset()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            s.Input(GuestFrame(RemoteIP, ProtoTcp, TcpSegment(40000, 443, 1000, Syn)));
            var f = l.Next();
            var seg = f.AsSpan(34);
            Assert.Equal(ProtoTcp, f[23]);
            Assert.Equal(Rst | Ack, seg[13]);
            Assert.Equal(1001u, U32(seg[8..]));
            Assert.Equal(0, NetStack.TransportSum(seg, U32(f.AsSpan(26)), U32(f.AsSpan(30)), ProtoTcp));
            // The dial fails after the SYN was taken: the connection goes once it has.
            for (int i = 0; i < 100 && s.TcpCount != 0; i++) Thread.Sleep(10);
            Assert.Equal(0, s.TcpCount);
        }
        finally
        {
            s.Close();
        }
    }

    [Fact]
    public void DeniedDatagramIsAnsweredProhibited()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 9999, "abcd")));
            var f = l.Next();
            Assert.Equal((ProtoIcmp, 3, NetStack.IcmpProhibited), (f[23], f[34], f[35]));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A backend whose UDP dial waits until the test lets it decide, as a machine's permit may.</summary>
    private sealed class Gated : Nowhere
    {
        public readonly BlockingCollection<bool> Decide = [];
        public readonly BlockingCollection<string> Sent = [];

        public override Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct) => Task.Run<INetConn>(() =>
        {
            if (!Decide.Take(ct)) throw new DestinationDeniedException();
            return new Recorder(Sent);
        }, ct);
    }

    /// <summary>A flow's host end that passes on what the guest sends.</summary>
    private sealed class Recorder(BlockingCollection<string> sent) : INetConn
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            await _closed.Task.WaitAsync(ct);
            return 0;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            sent.Add(Encoding.ASCII.GetString(data.Span));
            return ValueTask.CompletedTask;
        }

        public void ShutdownWrite() { }
        public void Dispose() => _closed.TrySetResult();
    }

    /// <summary>A flow whose opening waits holds up nothing else, and keeps the guest's datagrams until it is open.</summary>
    [Fact]
    public void FlowWaitsForItsBackend()
    {
        var l = new Link();
        var g = new Gated();
        var s = new NetStack(g, l.Deliver);
        try
        {
            foreach (var p in new[] { "one", "two", "three" }) s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40000, 9999, p)));
            // Meanwhile the stack answers the guest's resolver.
            byte[] query = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, (byte)'x', 0, 0, 1, 0, 1];
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40001, 53, query)));
            var f = l.Next();
            Assert.Equal(ProtoUdp, f[23]);
            Assert.Equal(53, U16(f.AsSpan(34)));
            g.Decide.Add(true);
            foreach (var want in new[] { "one", "two", "three" }) Assert.Equal(want, Received(g.Sent));
            // A refused flow is answered prohibited once it is refused.
            s.Input(GuestFrame(RemoteIP, ProtoUdp, Datagram(40002, 9999, "no")));
            g.Decide.Add(false);
            f = l.Next();
            Assert.Equal((ProtoIcmp, 3, NetStack.IcmpProhibited), (f[23], f[34], f[35]));
        }
        finally
        {
            s.Close();
        }
    }

    [Fact]
    public void UnknownNameIsAnsweredNoSuchName()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            s.Input(GuestFrame(NetStack.DnsIP, ProtoUdp, Datagram(40000, 53, Query(0x1234, "none.test"))));
            var reply = l.Next().AsSpan(42);
            Assert.Equal(0x1234, U16(reply));
            ushort flags = U16(reply[2..]);
            Assert.True((flags & 0x8000) != 0 && (flags & 0xf) == 3, $"reply flags {flags:x}, want a response with the name error code");
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>
    /// What a guest that means harm could send: valid frames cut short at every length, and frames of
    /// random bytes with plausible headers.
    /// </summary>
    [Fact]
    public void HostileFramesAreSurvived()
    {
        var s = new NetStack(new Nowhere(), _ => { });
        try
        {
            var syn = TcpSegment(40000, 443, 1, Syn).Concat(new byte[] { 2, 4, 5, 0xb4, 3, 3, 7, 1, 2, 255, 0, 0 }).ToArray(); // an option with a length past the header
            syn[12] = (byte)(syn.Length / 4 << 4);
            var dhcp = new byte[8 + 244];
            BinaryPrimitives.WriteUInt16BigEndian(dhcp.AsSpan(2), 67);
            BinaryPrimitives.WriteUInt16BigEndian(dhcp.AsSpan(4), (ushort)dhcp.Length);
            dhcp[8] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(dhcp.AsSpan(8 + 236), 0x63825363);
            new byte[] { 53, 200, 1, 53 }.CopyTo(dhcp, 8 + 240); // an option longer than the message
            var dns = new byte[8 + 16];
            BinaryPrimitives.WriteUInt16BigEndian(dns.AsSpan(2), 53);
            BinaryPrimitives.WriteUInt16BigEndian(dns.AsSpan(4), (ushort)dns.Length);
            new byte[] { 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 63, (byte)'a', (byte)'b', 0xc0 }.CopyTo(dns, 8); // a label longer than the message
            var arp = new byte[42];
            BinaryPrimitives.WriteUInt16BigEndian(arp.AsSpan(12), 0x0806);
            BinaryPrimitives.WriteUInt16BigEndian(arp.AsSpan(20), 1);
            byte[][] samples =
            [
                GuestFrame(RemoteIP, ProtoTcp, syn),
                GuestFrame(Broadcast, ProtoUdp, dhcp),
                GuestFrame(NetStack.DnsIP, ProtoUdp, dns),
                GuestFrame(NetStack.GatewayIP, ProtoIcmp, [8, 0, 0, 0, 0, 1, 0, 1]),
                arp,
            ];
            foreach (var sample in samples)
                for (int n = 0; n <= sample.Length; n++) s.Input(sample.AsSpan(0, n).ToArray());
            var rng = new Random(1);
            for (int i = 0; i < 20000; i++)
            {
                var f = (byte[])samples[rng.Next(samples.Length)].Clone();
                // A few bytes corrupted anywhere, header lengths included.
                for (int j = rng.Next(6); j >= 0; j--) f[rng.Next(f.Length)] = (byte)rng.Next();
                s.Input(f.AsSpan(0, rng.Next(f.Length + 1)));
            }
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>An echo request beyond the guest's MTU is dropped; one of exactly the most is answered.</summary>
    [Fact]
    public void OversizedIcmpEchoIsDropped()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            var oversized = new byte[NetStack.MaxPayload + 1];
            oversized[0] = 8;
            BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(4), 0x1111);
            s.Input(GuestFrame(NetStack.GatewayIP, ProtoIcmp, oversized));
            var boundary = new byte[NetStack.MaxPayload];
            boundary[0] = 8;
            BinaryPrimitives.WriteUInt16BigEndian(boundary.AsSpan(4), 0x2222);
            s.Input(GuestFrame(NetStack.GatewayIP, ProtoIcmp, boundary));
            var f = l.Next();
            Assert.Equal(14 + 1500, f.Length);
            Assert.Equal((ProtoIcmp, 0), (f[23], f[34]));
            Assert.Equal(0x2222, U16(f.AsSpan(38)));
            Assert.Equal(0, NetStack.Fold(NetStack.Sum16(f.AsSpan(34), 0)));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>The gateway answers ARP for the subnet with its address, and not for the guest's own.</summary>
    [Fact]
    public void ArpIsAnsweredForTheSubnet()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            byte[] Request(uint target)
            {
                var a = new byte[42];
                Array.Fill(a, (byte)0xff, 0, 6);
                NetStack.GuestMac.CopyTo(a, 6);
                BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(12), 0x0806);
                BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(14), 1);
                BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(16), 0x0800);
                a[18] = 6;
                a[19] = 4;
                BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(20), 1);
                NetStack.GuestMac.CopyTo(a, 22);
                BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(28), NetStack.GuestIP);
                BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(38), target);
                return a;
            }
            s.Input(Request(NetStack.GuestIP));
            s.Input(Request(0x0a010101)); // off the subnet
            s.Input(Request(NetStack.GatewayIP));
            var r = l.Next();
            Assert.Equal(2, U16(r.AsSpan(20)));
            Assert.Equal(NetStack.GatewayMac, r.AsSpan(22, 6).ToArray());
            Assert.Equal(NetStack.GatewayIP, U32(r.AsSpan(28)));
            Assert.Equal(NetStack.GuestMac, r.AsSpan(0, 6).ToArray());
            Assert.False(l.TryNext(TimeSpan.FromMilliseconds(200), out _), "an answer for the guest's own address or one off the subnet");
        }
        finally
        {
            s.Close();
        }
    }

    [Fact]
    public void Sum16MatchesNaive()
    {
        static ulong Naive(ReadOnlySpan<byte> b, ulong sum)
        {
            for (; b.Length >= 2; b = b[2..]) sum += (uint)(b[0] << 8 | b[1]);
            if (b.Length == 1) sum += (uint)b[0] << 8;
            return sum;
        }
        var buf = new byte[4096];
        new Random(1).NextBytes(buf);
        foreach (ulong init in new ulong[] { 0, 1, 0xffff, 0x12345 })
            for (int n = 0; n <= buf.Length; n++)
                Assert.Equal(NetStack.Fold(Naive(buf.AsSpan(0, n), init)), NetStack.Fold(NetStack.Sum16(buf.AsSpan(0, n), init)));
    }

    [Fact]
    public void SendRingWrapGrowAndRelease()
    {
        var r = new NetStack.SendRing();
        int half = NetStack.SendRingMin / 2;
        var src = new byte[NetStack.SendRingMin];
        for (int i = 0; i < src.Length; i++) src[i] = (byte)(i * 7 + 3);
        Assert.Equal(half + 100, r.Write(src.AsSpan(0, half + 100)));
        Assert.Equal(NetStack.SendRingMin, r.Capacity);
        r.Discard(half);

        // Writing half bytes wraps around index 0 without growing.
        var wrapped = new byte[half];
        for (int i = 0; i < wrapped.Length; i++) wrapped[i] = (byte)(i * 13 + 5);
        Assert.Equal(half, r.Write(wrapped));
        Assert.Equal(NetStack.SendRingMin, r.Capacity);
        byte[] want = [.. src.AsSpan(half, 100), .. wrapped];
        var got = new byte[want.Length];
        r.CopyAt(got, 0);
        Assert.Equal(want, got);

        // Growing keeps wrapped contents in order.
        r.Grow(NetStack.SendRingMin);
        Assert.Equal(NetStack.SendRingMin * 2, r.Capacity);
        Array.Clear(got);
        r.CopyAt(got, 0);
        Assert.Equal(want, got);

        // Discarding everything puts the head back at 0.
        r.Discard(r.Size);
        Assert.Equal((0, 0), (r.Size, r.Head));

        // It grows up to SendRingMax and no further; a write beyond takes what fits.
        r.Grow(NetStack.SendRingMax * 2);
        Assert.Equal(NetStack.SendRingMax, r.Capacity);
        Assert.Equal(NetStack.SendRingMax, r.Write(new byte[NetStack.SendRingMax + 10]));
        Assert.Equal(0, r.Write([1]));

        r.Release();
        Assert.Equal((0, 0, 0), (r.Capacity, r.Size, r.Head));
    }

    /// <summary>After a bulk transfer grew the send ring, acknowledging everything releases it while the connection stays open and idle.</summary>
    [Fact]
    public void SendRingReleasedOnIdleKeepAlive()
    {
        const int total = 16 << 20;
        var b = new Pipes();
        var l = new Link();
        var s = new NetStack(b, l.Deliver);
        try
        {
            var g = new GuestConn(s, 40002) { Nxt = 300 };
            g.Connect(l);
            var end = b.Remote();
            var writer = Task.Run(() =>
            {
                var chunk = new byte[256 << 10];
                for (int left = total; left > 0; left -= chunk.Length) end.Write(chunk);
            });
            int got = 0;
            while (got < total)
            {
                var seg = Segment.Next(l);
                if (seg.Payload.Length > 0 && seg.Seq == g.Rcv)
                {
                    g.Rcv += (uint)seg.Payload.Length;
                    got += seg.Payload.Length;
                    g.SendAt(g.Nxt, Ack, [], []);
                }
            }
            Received(writer);
            var c = s.Connection(g.Port, RemoteIP, g.DstPort);
            Assert.NotNull(c);
            Assert.Equal((0, 0), (c.Value.RingCapacity, c.Value.RingSize));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>The stack copies what it keeps of a frame: the caller's buffer is its own again once Input returns.</summary>
    [Fact]
    public void InputCopiesPayload()
    {
        var b = new Pipes();
        var l = new Link();
        var s = new NetStack(b, l.Deliver);
        try
        {
            var g = new GuestConn(s, 40000);
            g.Connect(l);
            var end = b.Remote();
            const string want = "borrowed-payload-must-stay-intact";
            var seg = new byte[20 + want.Length];
            BinaryPrimitives.WriteUInt16BigEndian(seg, g.Port);
            BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2), g.DstPort);
            BinaryPrimitives.WriteUInt32BigEndian(seg.AsSpan(4), g.Nxt);
            BinaryPrimitives.WriteUInt32BigEndian(seg.AsSpan(8), g.Rcv);
            seg[12] = 5 << 4;
            seg[13] = Ack | Psh;
            BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(14), 65535);
            Encoding.ASCII.GetBytes(want).CopyTo(seg, 20);
            var frame = GuestFrame(RemoteIP, ProtoTcp, seg);
            s.Input(frame);
            Array.Fill(frame, (byte)0xff);
            Assert.Equal(want, Encoding.ASCII.GetString(end.ReadFull(want.Length)));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Segments one flush sends reach the output in one batch.</summary>
    [Fact]
    public void OutputBatchesTcpFlush()
    {
        var b = new Pipes();
        var l = new Link();
        var s = new NetStack(b, l.Deliver);
        try
        {
            var g = new GuestConn(s, 40001);
            g.Connect(l);
            var end = b.Remote();
            while (l.Batches.TryDequeue(out _)) { }
            end.Write(new byte[4096]);
            g.Receive(l, 4096);
            Assert.Contains(l.Batches, n => n > 1);
        }
        finally
        {
            s.Close();
        }
    }
}
