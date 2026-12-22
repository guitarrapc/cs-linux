using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Text;
using Xunit;
using H = CsLinux.VsockHost;

namespace CsLinux.Tests;

/// <summary>The host's end of virtio-vsock: connections, credit, shutdown and reset (go-linux internal/vsock vsock_test.go).</summary>
public class VsockHostTests
{
    private const ulong GuestCid = 3;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly record struct Packet(H.Header Header, byte[] Payload);

    /// <summary>The guest's end of the protocol as a test drives it: it records the host's packets and sends the ones the test asks for.</summary>
    private sealed class Guest
    {
        public readonly BlockingCollection<Packet> Packets = [];
        public readonly H Host;

        public Guest(bool ready = true)
        {
            Host = new H(p => Packets.Add(new(H.Header.Decode(p), p[H.HeaderSize..])));
            if (ready) Host.GuestReady(GuestCid, H.HeaderSize + 1024);
        }

        public Packet Next() => Packets.TryTake(out var p, Wait) ? p : throw new TimeoutException("the host sent no packet");

        public Packet Expect(ushort op)
        {
            var p = Next();
            Assert.Equal(op, p.Header.Op);
            return p;
        }

        /// <summary>Hands the host one packet of the connection the host opened with the request req.</summary>
        public void Send(Packet req, ushort op, uint flags, uint bufAlloc, uint fwdCnt, byte[]? payload = null) =>
            Host.HandlePacket(H.Encode(new H.Header
            {
                SrcCid = GuestCid, DstCid = H.HostCid, SrcPort = req.Header.DstPort, DstPort = req.Header.SrcPort,
                Type = H.TypeStream, Op = op, Flags = flags, BufAlloc = bufAlloc, FwdCnt = fwdCnt,
            }, payload ?? []));

        public void Request(uint srcPort, uint dstPort, ushort op, uint bufAlloc = 0) =>
            Host.HandlePacket(H.Encode(new H.Header { SrcCid = GuestCid, DstCid = H.HostCid, SrcPort = srcPort, DstPort = dstPort, Type = H.TypeStream, Op = op, BufAlloc = bufAlloc }, []));

        /// <summary>The host connects to port and the guest accepts with the given receive buffer.</summary>
        public (VsockConnection, Packet) Dial(uint port, uint bufAlloc)
        {
            var dial = Host.DialAsync(port, default);
            var req = Expect(H.OpRequest);
            Assert.Equal((port, H.HostCid, GuestCid), (req.Header.DstPort, req.Header.SrcCid, req.Header.DstCid));
            Send(req, H.OpResponse, 0, bufAlloc, 0);
            Assert.True(dial.Wait(Wait));
            return (dial.Result, req);
        }
    }

    private static string Msg(Exception e) => (e is AggregateException a ? a.InnerException! : e).Message;

    private static string ReadAll(Stream s)
    {
        var ms = new MemoryStream();
        var t = Task.Run(() => s.CopyTo(ms));
        Assert.True(t.Wait(Wait), "the read did not end");
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    [Fact]
    public async Task DialIsRefusedByAReset()
    {
        var g = new Guest();
        var dial = g.Host.DialAsync(7, default);
        g.Send(g.Expect(H.OpRequest), H.OpReset, 0, 0, 0);
        var e = await Assert.ThrowsAsync<VsockException>(() => dial);
        Assert.True(e.IsRefused);
    }

    [Fact]
    public async Task DialWaitsForTheDriverAndHonorsItsCancellation()
    {
        var g = new Guest(ready: false);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => g.Host.DialAsync(7, cts.Token));
    }

    /// <summary>A host closed before the driver came up refuses a dial that waits for the driver, and one made after.</summary>
    [Fact]
    public async Task CloseBeforeTheDriverRefusesDial()
    {
        var g = new Guest(ready: false);
        var waiting = g.Host.DialAsync(7, default);
        g.Host.Close();
        g.Host.Close();
        Assert.True((await Assert.ThrowsAsync<VsockException>(() => waiting)).IsClosed);
        Assert.True((await Assert.ThrowsAsync<VsockException>(() => g.Host.DialAsync(7, default))).IsClosed);
        // The driver that comes up after the close changes nothing.
        g.Host.GuestReady(3, 4096);
        Assert.True((await Assert.ThrowsAsync<VsockException>(() => g.Host.DialAsync(7, default))).IsClosed);
    }

    [Fact]
    public void DataFlowsBothWaysWithinCredit()
    {
        var g = new Guest();
        // The guest takes 10 bytes at a time.
        var (conn, req) = g.Dial(7, 10);
        var written = Task.Run(() => conn.Write("0123456789abcdefghij"u8));
        Assert.Equal("0123456789", Encoding.ASCII.GetString(g.Expect(H.OpReadWrite).Payload));
        // Without credit the host asks for the guest's counters and waits.
        g.Expect(H.OpCreditRequest);
        Assert.False(written.Wait(50), "the write finished without credit");
        g.Send(req, H.OpCreditUpdate, 0, 10, 10);
        Packet second;
        do second = g.Next(); while (second.Header.Op == H.OpCreditRequest);
        Assert.Equal((H.OpReadWrite, "abcdefghij"), (second.Header.Op, Encoding.ASCII.GetString(second.Payload)));
        Assert.True(written.Wait(Wait));

        g.Send(req, H.OpReadWrite, 0, 10, 20, "hello "u8.ToArray());
        g.Send(req, H.OpReadWrite, 0, 10, 20, "host"u8.ToArray());
        g.Send(req, H.OpShutdown, H.ShutdownSend, 10, 20);
        Assert.Equal("hello host", ReadAll(conn));
    }

    [Fact]
    public void PacketsStayWithinTheDriversMaximum()
    {
        var g = new Guest();
        var (conn, _) = g.Dial(7, 1 << 20);
        var data = Enumerable.Repeat((byte)'x', 3000).ToArray();
        var wrote = Task.Run(() => conn.Write(data));
        var got = new List<byte>();
        while (got.Count < data.Length)
        {
            var p = g.Expect(H.OpReadWrite);
            Assert.True(p.Payload.Length <= 1024, $"a packet carries {p.Payload.Length} bytes, the driver takes 1024");
            got.AddRange(p.Payload);
        }
        Assert.Equal(data, got);
        Assert.True(wrote.Wait(Wait));
    }

    [Fact]
    public void ReaderGrantsCreditAsItReads()
    {
        var g = new Guest();
        var (conn, req) = g.Dial(7, 1 << 20);
        var chunk = new byte[H.ReceiveWindow / 4];
        g.Send(req, H.OpReadWrite, 0, 1 << 20, 0, chunk);
        conn.ReadExactly(new byte[chunk.Length]);
        var update = g.Expect(H.OpCreditUpdate);
        Assert.Equal(((uint)chunk.Length, (uint)H.ReceiveWindow), (update.Header.FwdCnt, update.Header.BufAlloc));
    }

    [Fact]
    public void DataBeyondTheWindowResetsTheConnection()
    {
        var g = new Guest();
        var (conn, req) = g.Dial(7, 1 << 20);
        g.Send(req, H.OpReadWrite, 0, 1 << 20, 0, new byte[H.ReceiveWindow]);
        g.Send(req, H.OpReadWrite, 0, 1 << 20, 0, [1]);
        g.Expect(H.OpReset);
        Assert.Equal(VsockException.Reset().Message, Assert.Throws<VsockException>(() => conn.Write("x"u8)).Message);
    }

    [Fact]
    public void GuestResetEndsReadsAndWrites()
    {
        var g = new Guest();
        var (conn, req) = g.Dial(7, 100);
        g.Send(req, H.OpReset, 0, 0, 0);
        string reset = VsockException.Reset().Message;
        Assert.Equal(reset, Assert.Throws<VsockException>(() => conn.Read(new byte[1])).Message);
        Assert.Equal(reset, Assert.Throws<VsockException>(() => conn.Write("x"u8)).Message);
    }

    [Fact]
    public void GuestCloseKeepsItsDataReadable()
    {
        var g = new Guest();
        var (conn, req) = g.Dial(7, 100);
        g.Send(req, H.OpReadWrite, 0, 100, 0, "last words"u8.ToArray());
        g.Send(req, H.OpShutdown, H.ShutdownReceive | H.ShutdownSend, 100, 0);
        // The host completes the guest's close with a reset.
        g.Expect(H.OpReset);
        Assert.Equal("last words", ReadAll(conn));
        Assert.Equal(VsockException.PeerClosedReceive().Message, Assert.Throws<VsockException>(() => conn.Write("x"u8)).Message);
    }

    [Fact]
    public void CloseShutsDownAndUnblocksAReader()
    {
        var g = new Guest();
        var (conn, req) = g.Dial(7, 100);
        var read = Task.Run(() => conn.Read(new byte[1]));
        conn.CloseWrite();
        Assert.Equal(H.ShutdownSend, g.Expect(H.OpShutdown).Header.Flags);
        conn.Dispose();
        Assert.Equal(H.ShutdownReceive | H.ShutdownSend, g.Expect(H.OpShutdown).Header.Flags);
        Assert.True(Assert.Throws<AggregateException>(() => read.Wait(Wait)).InnerException is VsockException { IsClosed: true });
        g.Send(req, H.OpReset, 0, 0, 0);
        conn.Dispose();
        Assert.True(g.Packets.Count == 0, "a second close sent packets");
    }

    /// <summary>A connection the guest had not answered the close of does not keep its host, and so the machine, in memory.</summary>
    [Fact]
    public void AClosedHostIsNotHeldByAnUnansweredClose()
    {
        var host = CloseUnanswered();
        for (int i = 0; i < 20 && host.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(host.IsAlive, "the timer of the unanswered close holds the host");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference CloseUnanswered()
        {
            var g = new Guest();
            var (conn, _) = g.Dial(7, 100);
            conn.Dispose();
            g.Expect(H.OpShutdown);
            g.Host.Close();
            return new WeakReference(g.Host);
        }
    }

    /// <summary>What a restored guest sends as it closes a connection of the saved machine does not reach a new one.</summary>
    [Fact]
    public void ARestoredHostDoesNotUseTheSavedConnectionsPorts()
    {
        var saved = new Guest();
        var (_, old) = saved.Dial(7, 100);

        var g = new Guest();
        g.Host.ContinuePorts(saved.Host.Announced().NextPort);
        var (conn, req) = g.Dial(7, 100);
        g.Send(old, H.OpShutdown, H.ShutdownReceive | H.ShutdownSend, 0, 0);
        g.Expect(H.OpReset);
        g.Send(req, H.OpReadWrite, 0, 100, 0, "ok"u8.ToArray());
        var buf = new byte[4];
        Assert.Equal(2, conn.Read(buf));
    }

    [Fact]
    public void PacketForAnUnknownConnectionIsReset()
    {
        var g = new Guest();
        g.Request(1234, 564, H.OpRequest);
        var rst = g.Expect(H.OpReset);
        Assert.Equal((564u, 1234u), (rst.Header.SrcPort, rst.Header.DstPort));
        // A reset is never answered, and a packet shorter than a header is dropped.
        g.Request(1234, 564, H.OpReset);
        g.Host.HandlePacket([1, 2, 3]);
        Assert.Empty(g.Packets);
    }

    [Fact]
    public async Task HostCloseEndsConnectionsAndDials()
    {
        var g = new Guest();
        var (conn, _) = g.Dial(7, 100);
        g.Host.Close();
        Assert.True(Assert.Throws<VsockException>(() => conn.Read(new byte[1])).IsClosed);
        Assert.True((await Assert.ThrowsAsync<VsockException>(() => g.Host.DialAsync(7, default))).IsClosed);
    }

    [Fact]
    public void ListenAcceptsTheGuestsConnection()
    {
        var g = new Guest();
        var accepted = new BlockingCollection<VsockConnection>();
        var stop = g.Host.Listen(564, accepted.Add);
        Assert.Throws<InvalidOperationException>(() => g.Host.Listen(564, _ => { }));
        g.Request(1234, 564, H.OpRequest, bufAlloc: 100);
        var resp = g.Expect(H.OpResponse);
        Assert.Equal((564u, 1234u, GuestCid), (resp.Header.SrcPort, resp.Header.DstPort, resp.Header.DstCid));
        Assert.True(accepted.TryTake(out var conn, Wait));
        // The request and its answer stand for the host's dial: req names the connection from the host's side.
        var req = new Packet(new H.Header { SrcPort = 564, DstPort = 1234 }, []);
        g.Send(req, H.OpReadWrite, 0, 100, 0, "ping"u8.ToArray());
        var buf = new byte[4];
        conn!.ReadExactly(buf);
        Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        conn.Write("pong"u8);
        Assert.Equal("pong", Encoding.ASCII.GetString(g.Expect(H.OpReadWrite).Payload));
        conn.Reset();
        g.Expect(H.OpReset);
        stop.Dispose();
        g.Request(1235, 564, H.OpRequest);
        g.Expect(H.OpReset);
    }
}
