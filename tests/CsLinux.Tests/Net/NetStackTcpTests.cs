using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Net;
using Xunit;
using static CsLinux.Tests.Net.NetTestKit;

namespace CsLinux.Tests.Net;

/// <summary>The guest's TCP connections (go-linux internal/netstack tcp_test.go).</summary>
public class NetStackTcpTests
{
    private static (Pipes, Link, NetStack) New()
    {
        var b = new Pipes();
        var l = new Link();
        return (b, l, new NetStack(b, l.Deliver));
    }

    /// <summary>
    /// A remote that speaks first, before the guest acknowledged the SYN-ACK, has its bytes held until
    /// the handshake is complete; then they follow the SYN-ACK in order.
    /// </summary>
    [Fact]
    public void RemoteThatSpeaksFirstWaitsForTheHandshake()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40000);
            g.Open(l);
            var remote = b.Remote();
            remote.Write("220 ");
            remote.Write("ready\r\n");
            g.Send(Ack);
            Assert.Equal("220 ready\r\n", g.Receive(l, 11));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>
    /// A SYN sent again while the SYN-ACK is unacknowledged is answered with the SYN-ACK again; an ACK
    /// of something else than the SYN-ACK is answered with a reset at its number (RFC 9293), and
    /// leaves the handshake where it was.
    /// </summary>
    [Fact]
    public void HandshakeAnswersARepeatedSyn()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40001);
            var first = g.Open(l);
            var remote = b.Remote();
            g.Rcv = first.Seq + 7;
            g.SendAt(g.Nxt, Ack, [], []);
            var rst = Segment.Next(l);
            Assert.Equal((Rst, first.Seq + 7), (rst.Flags, rst.Seq));
            g.Rcv = first.Seq + 1;
            g.SendAt(g.Nxt - 1, Syn, [], []);
            var again = Segment.Next(l);
            Assert.Equal((Syn | Ack, first.Seq, first.Ack), (again.Flags, again.Seq, again.Ack));
            g.Send(Ack);
            remote.Write("ok");
            Assert.Equal("ok", g.Receive(l, 2));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A backend whose TCP dial completes when the test lets it, whatever the stack decided meanwhile.</summary>
    private sealed class SlowDial : Nowhere
    {
        public readonly ManualResetEventSlim Proceed = new();
        public readonly BlockingCollection<PipeConn.Remote> Remotes = [];

        public override Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct) => Task.Run<INetConn>(() =>
        {
            Proceed.Wait();
            var p = new PipeConn();
            Remotes.Add(p.End);
            return p;
        });
    }

    /// <summary>Segments of the guest while the backend dials are passed over: the SYN-ACK, once the dial completes, is the first answer.</summary>
    [Fact]
    public void SegmentsWhileDialingArePassedOver()
    {
        var d = new SlowDial();
        var l = new Link();
        var s = new NetStack(d, l.Deliver);
        try
        {
            var g = new GuestConn(s, 40002);
            g.Send(Syn);
            g.SendAt(g.Nxt, Ack, [], []);
            g.SendAt(g.Nxt, Ack | Psh, [], "early"u8);
            d.Proceed.Set();
            var synAck = Segment.Next(l);
            Assert.Equal((Syn | Ack, g.Nxt), (synAck.Flags, synAck.Ack));
            Received(d.Remotes).Close();
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A dial that completes after the guest reset the connection has its connection closed: the remote sees it end.</summary>
    [Fact]
    public void DialCompletedAfterTheGuestGaveUpIsClosed()
    {
        var d = new SlowDial();
        var s = new NetStack(d, new Link().Deliver);
        try
        {
            var g = new GuestConn(s, 40003);
            g.Send(Syn);
            g.SendAt(g.Nxt, Rst, [], []);
            d.Proceed.Set();
            var remote = Received(d.Remotes);
            Assert.Equal(0, remote.Read(new byte[1]));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Data beyond what the guest sent in order is not taken: the guest is told again what is expected, and the remote gets the bytes in order only.</summary>
    [Fact]
    public void OutOfOrderDataGetsTheSameAcknowledgment()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40004);
            g.Connect(l);
            var remote = b.Remote();
            g.SendAt(g.Nxt + 100, Ack | Psh, [], "later"u8);
            var dup = Segment.Next(l);
            Assert.Equal((Ack, g.Nxt, 0), (dup.Flags, dup.Ack, dup.Payload.Length));
            g.Send(Ack | Psh, "first");
            Assert.Equal("first", Encoding.ASCII.GetString(remote.ReadFull(5)));
            Assert.Equal(g.Nxt, Segment.Next(l).Ack);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A segment of no connection is reset; without ACK, the reset acknowledges what the segment carried, its FIN included.</summary>
    [Fact]
    public void SegmentOfNoConnectionIsReset()
    {
        var l = new Link();
        var s = new NetStack(new Nowhere(), l.Deliver);
        try
        {
            new GuestConn(s, 40005).SendAt(5000, Fin, [], "ab"u8);
            var rst = Segment.Next(l);
            Assert.Equal((Rst | Ack, 5003u), (rst.Flags, rst.Ack));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A SYN whose options end in one cut short keeps what came before it, here nothing: segments of the default 536 bytes.</summary>
    [Fact]
    public void SynWithAnOptionCutShortKeepsTheDefaultSegmentSize()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40006);
            g.SendAt(g.Nxt, Syn, [1, 1, 1, 2], []); // three NOPs, then MSS's kind alone
            g.Nxt++;
            var synAck = Segment.Next(l);
            Assert.Equal(Syn | Ack, synAck.Flags);
            g.Rcv = synAck.Seq + 1;
            g.Send(Ack);
            b.Remote().Write(new string('x', 1200));
            var sizes = new List<int>();
            for (int got = 0; got < 1200;)
            {
                var seg = Segment.Next(l);
                if (seg.Payload.Length == 0) continue; // the SYN-ACK again, had the ACK come late
                sizes.Add(seg.Payload.Length);
                got += seg.Payload.Length;
            }
            Assert.Equal([536, 536, 128], sizes);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A remote that resets the connection resets the guest's.</summary>
    [Fact]
    public void RemoteResetResetsTheGuest()
    {
        using var ln = new TcpListener(IPAddress.Loopback, 0);
        ln.Start();
        var l = new Link();
        var s = new NetStack(new LoopbackBackend(tcp: (IPEndPoint)ln.LocalEndpoint), l.Deliver);
        try
        {
            var g = new GuestConn(s, 40007);
            g.Connect(l);
            using var server = ln.AcceptSocket();
            // Closing with a linger of zero resets the connection.
            server.LingerState = new LingerOption(true, 0);
            server.Close();
            var rst = Segment.Next(l);
            Assert.Equal((Rst | Ack, g.Rcv), (rst.Flags, rst.Seq));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>When the remote has finished, the guest gets FIN; bytes the guest sends after that cannot be written, and its connection is reset.</summary>
    [Fact]
    public void GuestDataForARemoteThatHasEndedResetsTheConnection()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40008);
            g.Connect(l);
            b.Remote().Close();
            var fin = Segment.Next(l);
            Assert.Equal((Fin | Ack, g.Rcv), (fin.Flags, fin.Seq));
            g.Rcv++;
            g.Send(Ack | Psh, "late");
            while (true)
            {
                var seg = Segment.Next(l);
                if ((seg.Flags & Rst) != 0) break;
                Assert.Equal(Ack, seg.Flags);
            }
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A reset of the guest while its bytes are written to the remote ends the remote's connection: the remote reads a beginning of the bytes, then the end.</summary>
    [Fact]
    public void GuestResetEndsTheRemoteMidWrite()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40009);
            g.Connect(l);
            var remote = b.Remote();
            const string sent = "0123456789";
            g.Send(Ack | Psh, sent);
            var first = remote.ReadFull(1);
            g.SendAt(g.Nxt, Rst, [], []);
            string got = Encoding.ASCII.GetString([.. first, .. remote.ReadAll()]);
            Assert.StartsWith(got, sent);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Close ends every connection: the remote sees its end. A second Close does nothing, and the closed stack takes no more frames.</summary>
    [Fact]
    public void CloseEndsTheConnections()
    {
        var (b, l, s) = New();
        var g = new GuestConn(s, 40010);
        g.Connect(l);
        var remote = b.Remote();
        s.Close();
        Assert.Equal(0, remote.Read(new byte[1]));
        s.Close();
        g.Port++;
        g.Send(Syn);
        Assert.Equal(0, s.TcpCount);
    }

    /// <summary>A SYN-ACK the guest does not acknowledge is sent again.</summary>
    [Fact]
    public void UnacknowledgedSynAckIsSentAgain()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40011);
            var first = g.Open(l);
            b.Remote();
            var again = Segment.Next(l);
            Assert.Equal((Syn | Ack, first.Seq, first.Ack), (again.Flags, again.Seq, again.Ack));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Data the guest does not acknowledge is sent again from where the acknowledged data ends.</summary>
    [Fact]
    public void UnacknowledgedDataIsSentAgain()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40012);
            g.Connect(l);
            b.Remote().Write("hello");
            var first = Segment.Next(l);
            var again = Segment.Next(l);
            Assert.Equal("hello", Encoding.ASCII.GetString(first.Payload));
            Assert.Equal((first.Seq, "hello"), (again.Seq, Encoding.ASCII.GetString(again.Payload)));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Bytes for a guest whose window is closed wait, and the stack probes the window until the guest opens it; then they go.</summary>
    [Fact]
    public void ClosedWindowIsProbed()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40013);
            g.Open(l);
            g.Window = 0;
            g.Send(Ack);
            b.Remote().Write("hello");
            var probe = Segment.Next(l);
            Assert.Equal((Ack, g.Rcv - 1, 0), (probe.Flags, probe.Seq, probe.Payload.Length));
            g.Window = 65535;
            g.Send(Ack);
            Assert.Equal("hello", g.Receive(l, 5));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>A guest SYN that advertises an MSS beyond the link's MTU is clamped, so that no frame is longer than the MTU allows.</summary>
    [Fact]
    public void GuestMssIsClampedToMtu()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40014);
            g.SendAt(g.Nxt, Syn, [2, 4, 0xff, 0xff], []);
            g.Nxt++;
            var synAck = Segment.Next(l);
            Assert.Equal(Syn | Ack, synAck.Flags);
            g.Rcv = synAck.Seq + 1;
            g.Send(Ack);
            b.Remote().Write(new string('a', 3000));
            var sizes = new List<int>();
            for (int got = 0; got < 3000;)
            {
                var f = l.Next();
                Assert.True(f.Length <= 1514, $"a frame of {f.Length} bytes");
                Assert.Equal(f.Length - 14, U16(f.AsSpan(16)));
                var p = f.AsSpan(34);
                Assert.Equal(0, NetStack.TransportSum(p, U32(f.AsSpan(26)), U32(f.AsSpan(30)), ProtoTcp));
                int n = p.Length - (p[12] >> 4) * 4;
                if (n == 0) continue;
                sizes.Add(n);
                got += n;
            }
            Assert.Equal([NetStack.OwnMss, NetStack.OwnMss, 3000 - 2 * NetStack.OwnMss], sizes);
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>An ACK of bytes beyond what was sent moves (or wraps) the guest window's edge not at all.</summary>
    [Fact]
    public void FutureAckDoesNotCorruptSendWindow()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40015);
            g.Connect(l);
            var remote = b.Remote();
            uint want = s.Connection(g.Port, RemoteIP, g.DstPort)!.Value.SndWL;
            foreach (var (ack, window) in new (uint, ushort)[] { (g.Rcv + 100, 0), (g.Rcv + 0x7fffffff, 0x1000) })
            {
                var (rcv, win) = (g.Rcv, g.Window);
                (g.Rcv, g.Window) = (ack, window);
                g.SendAt(g.Nxt, Ack, [], []);
                (g.Rcv, g.Window) = (rcv, win);
                Assert.Equal(want, s.Connection(g.Port, RemoteIP, g.DstPort)!.Value.SndWL);
            }
            remote.Write("hello");
            Assert.Equal("hello", g.Receive(l, 5));
        }
        finally
        {
            s.Close();
        }
    }

    /// <summary>Both ends finished and everything acknowledged: the stack forgets the connection, and the remote saw the guest's end.</summary>
    [Fact]
    public void BothEndsFinishedForgetsTheConnection()
    {
        var (b, l, s) = New();
        try
        {
            var g = new GuestConn(s, 40016);
            g.Connect(l);
            var remote = b.Remote();
            g.Send(Ack | Fin);
            Assert.Equal(0, remote.Read(new byte[1]));
            remote.Close();
            Segment fin;
            do fin = Segment.Next(l); while ((fin.Flags & Fin) == 0);
            g.Rcv = fin.Seq + 1;
            g.Send(Ack);
            for (int i = 0; i < 200 && s.TcpCount != 0; i++) Thread.Sleep(10);
            Assert.Equal(0, s.TcpCount);
        }
        finally
        {
            s.Close();
        }
    }
}
