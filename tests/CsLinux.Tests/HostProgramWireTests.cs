using System.Buffers.Binary;
using System.Text;
using CsLinux.Tests.P9;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// A port of go-linux's internal/hostprog/hostprog_test.go: the host's end of a host program's
/// session, over an in-memory connection.
/// </summary>
public sealed class HostProgramWireTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        foreach (var d in _open) d.Dispose();
    }

    /// <summary>The other end of a connection: what the guest's end sends and receives.</summary>
    private sealed class Guest(PipeStream conn)
    {
        public PipeStream Conn => conn;

        // A session that has ended has closed its end, as some tests make it do: a write then
        // fails by design.
        public void Write(byte[] p)
        {
            try
            {
                conn.Write(p);
            }
            catch (IOException)
            {
            }
        }

        public void Send(uint op, uint id, byte[] payload) => Task.Run(() => Write(Frame(op, id, payload)));

        public (uint Op, uint Id, byte[] Payload) Receive() => HostProgramSession.ReadFrame(conn);
    }

    private (Guest Guest, Stream Conn) Connect()
    {
        var (near, far) = PipeStream.Pair();
        _open.Add(near);
        _open.Add(far);
        return (new Guest(far), near);
    }

    private static byte[] Frame(uint op, uint id, byte[] payload)
    {
        var f = new byte[Wire.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(f, op);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(f, Wire.HeaderBytes);
        return f;
    }

    private static byte[] Reply(byte[] result, uint errno = 0) => [.. new WireEncoder().U32(errno).ToArray(), .. result];

    /// <summary>A Start payload for a process run for a file.</summary>
    private static byte[] Start(string file, string[] args, string[] env) => new WireEncoder().U32(Wire.Version).String(file)
        .U32(40).U32(1).U32(1000).U32(1001).U32(100).U32(101).Strings(args).Strings(env).ToArray();

    /// <summary>A session whose guest sent a Start.</summary>
    private (Guest Guest, HostProgramSession Session) Accepted()
    {
        var (g, conn) = Connect();
        g.Send(Wire.Start, 0, Start("file", ["tool"], []));
        return (g, HostProgramSession.Accept(conn));
    }

    [Fact]
    public async Task SessionFromStartToExit()
    {
        var (g, conn) = Connect();
        g.Send(Wire.Start, 0, Start("the file", ["tool", "arg"], ["A=1"]));
        var s = HostProgramSession.Accept(conn);
        Assert.Equal("the file", s.File);
        Assert.Equal(["tool", "arg"], s.Args);
        Assert.Equal(["A=1"], s.Env);
        Assert.Equal((40u, 1u, 1000u, 1001u, 100u, 101u), (s.Pid, s.ParentPid, s.Uid, s.EffectiveUid, s.Gid, s.EffectiveGid));

        s.Serve();
        var guest = Task.Run(() =>
        {
            // A reply with a result, then one with an error number.
            var (op, id, payload) = g.Receive();
            Assert.Equal(Wire.Read, op);
            Assert.Equal([7], payload);
            g.Write(Frame(Wire.Reply, id, Reply("data"u8.ToArray())));
            (_, id, _) = g.Receive();
            g.Write(Frame(Wire.Reply, id, [2, 0, 0, 0]));
        });
        var (errno, result) = await s.RequestAsync(Wire.Read, [7]).WaitAsync(Wait);
        Assert.Equal((0u, "data"), (errno, Encoding.UTF8.GetString(result)));
        (errno, _) = await s.RequestAsync(Wire.Read, []).WaitAsync(Wait);
        Assert.Equal(2u, errno);
        await guest.WaitAsync(Wait);

        var exited = s.ExitAsync(3, "bye");
        var (exitOp, _, exit) = g.Receive();
        Assert.Equal(Wire.Exit, exitOp);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(exit));
        Assert.Equal("bye", Encoding.UTF8.GetString(exit.AsSpan(4)));
        await exited.WaitAsync(Wait);
    }

    [Fact]
    public async Task RequestsAreAnsweredInAnyOrder()
    {
        var (g, s) = Accepted();
        s.Serve();
        const int count = 8;
        var guest = Task.Run(() =>
        {
            // Every request is taken before any is answered, and the answers go out last request
            // first.
            var asked = new List<(uint Id, byte[] Payload)>();
            for (int i = 0; i < count; i++)
            {
                var (_, id, payload) = g.Receive();
                asked.Add((id, payload));
            }
            for (int i = count - 1; i >= 0; i--) g.Write(Frame(Wire.Reply, asked[i].Id, Reply(asked[i].Payload)));
        });
        // The guest echoes: each request gets its own answer.
        var requests = Enumerable.Range(0, count).Select(async i =>
        {
            var (_, result) = await s.RequestAsync(Wire.Read, [], new byte[] { (byte)i });
            Assert.Equal([(byte)i], result);
        }).ToArray();
        await Task.WhenAll(requests).WaitAsync(Wait);
        await guest.WaitAsync(Wait);
    }

    [Fact]
    public async Task RequestFailsOnceTheGuestIsGone()
    {
        var (g, s) = Accepted();
        s.Serve();
        _ = Task.Run(() =>
        {
            g.Receive();
            g.Conn.Dispose();
        });
        await Assert.ThrowsAsync<SessionClosedException>(() => s.RequestAsync(Wire.Read, []).WaitAsync(Wait));
        Assert.True(s.Done.WaitHandle.WaitOne(Wait), "the session did not end");
        await Assert.ThrowsAsync<SessionClosedException>(() => s.RequestAsync(Wire.Read, []).WaitAsync(Wait));
    }

    public static TheoryData<string> NoStarts => ["another operation", "a frame beyond the limit", "an empty start", "a cut start", "a lying string count", "another version"];

    [Theory]
    [MemberData(nameof(NoStarts))]
    public void AcceptRefusesWhatIsNotAStart(string name)
    {
        byte[] sent;
        switch (name)
        {
            case "another operation": sent = Frame(Wire.Reply, 0, []); break;
            case "a frame beyond the limit":
                sent = Frame(Wire.Start, 0, []);
                BinaryPrimitives.WriteUInt32LittleEndian(sent.AsSpan(8), Wire.MaxFrame + 1);
                break;
            case "an empty start": sent = Frame(Wire.Start, 0, []); break;
            case "a cut start": sent = Frame(Wire.Start, 0, Start("file", ["tool"], [])[..20]); break;
            case "a lying string count":
                // A Start that names more arguments than it carries.
                sent = Frame(Wire.Start, 0, new WireEncoder().U32(Wire.Version).String("file").U32(40).U32(1).U32(0).U32(0).U32(0).U32(0).U32(1 << 30).ToArray());
                break;
            default:
                var wrong = Start("file", ["tool"], []);
                BinaryPrimitives.WriteUInt32LittleEndian(wrong, Wire.Version + 1);
                sent = Frame(Wire.Start, 0, wrong);
                break;
        }
        var (g, conn) = Connect();
        _ = Task.Run(() =>
        {
            g.Write(sent);
            g.Conn.Dispose();
        });
        Assert.ThrowsAny<IOException>(() => HostProgramSession.Accept(conn));
    }

    [Fact]
    public void FrameMemoryFollowsWhatArrives()
    {
        // A guest that announces a large frame and sends little of it is refused when it leaves,
        // having held the memory of what it sent.
        var (g, conn) = Connect();
        var header = Frame(Wire.Start, 0, []);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)Wire.MaxFrame);
        _ = Task.Run(() =>
        {
            g.Write(header);
            g.Write(new byte[200 << 10]);
            g.Conn.Dispose();
        });
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<EndOfStreamException>(() => HostProgramSession.Accept(conn));
        long held = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(held < Wire.MaxFrame, $"a cut frame of 200 KiB took {held} bytes of memory");
    }

    [Fact]
    public void RepliesToNoRequestEndTheSession()
    {
        var (g, s) = Accepted();
        s.Serve();
        _ = Task.Run(() =>
        {
            for (uint id = 0; id < 3; id++) g.Write(Frame(Wire.Reply, id, new byte[4]));
        });
        Assert.True(s.Done.WaitHandle.WaitOne(Wait), "the session took replies nobody asked for");
    }

    // A request larger than a frame is refused without being sent, and the session goes on.
    [Fact]
    public async Task RequestLargerThanAFrameIsRefused()
    {
        var (g, s) = Accepted();
        s.Serve();
        await Assert.ThrowsAsync<ArgumentException>(() => s.RequestAsync(Wire.Read, new byte[Wire.MaxFrame], new byte[] { 1 }));
        _ = Task.Run(() =>
        {
            var (_, id, _) = g.Receive();
            g.Write(Frame(Wire.Reply, id, Reply("next"u8.ToArray())));
        });
        var (errno, result) = await s.RequestAsync(Wire.Read, []).WaitAsync(Wait);
        Assert.Equal((0u, "next"), (errno, Encoding.UTF8.GetString(result)));
    }

    [Fact]
    public async Task ReplyWithoutItsErrorNumber()
    {
        var (g, s) = Accepted();
        s.Serve();
        _ = Task.Run(() =>
        {
            var (_, id, _) = g.Receive();
            g.Write(Frame(Wire.Reply, id, [0, 0]));
        });
        await Assert.ThrowsAsync<SessionClosedException>(() => s.RequestAsync(Wire.Read, []).WaitAsync(Wait));
    }

    // go-linux's TestResultIsReadIntoTheRequestsMemory has no counterpart: RequestAsync returns
    // the result in memory of its own, and takes none from the caller.

    [Fact]
    public async Task GuestIsAnExecutableForTheGuest()
    {
        // ELF, 64-bit, little-endian, an executable for AArch64.
        const ushort machineAArch64 = 183;
        var guest = await Machine.GuestEndExecutable();
        Assert.True(guest.Length >= 20 && guest.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x7F, (byte)'E', (byte)'L', (byte)'F']) && guest[4] == 2 && guest[5] == 1,
            $"the guest's end is no 64-bit little-endian ELF file: {Convert.ToHexString(guest.AsSpan(0, Math.Min(guest.Length, 20)))}");
        Assert.Equal(machineAArch64, BinaryPrimitives.ReadUInt16LittleEndian(guest.AsSpan(18)));
    }
}

/// <summary>A port of go-linux's internal/bindspec tests: where a bind's host directory ends.</summary>
public sealed class BindSpecTests
{
    // A path of a POSIX host has no colon of its own: the first one ends it, on every host.
    [Theory]
    [InlineData("/h:/g", "/h", "/g")]
    [InlineData("/h:/g:ro", "/h", "/g|ro")]
    [InlineData("/h:/g:/x", "/h", "/g|/x")]
    [InlineData("./h:/g", "./h", "/g")]
    [InlineData("a-volume:/g", "a-volume", "/g")]
    [InlineData(":/g", "", "/g")]
    [InlineData("/h:", "/h", "")]
    [InlineData("only-one-part", null, null)]
    [InlineData("/h/with space:/g", "/h/with space", "/g")]
    public void SplitAtTheFirstColon(string spec, string? host, string? rest)
    {
        Check(spec, false, host, rest);
        Check(spec, true, host, rest);
    }

    // A drive's colon is the host directory's own; a share's name has none.
    [Theory]
    [InlineData(@"C:\d:/g", @"C:\d", "/g")]
    [InlineData("C:/d:/g:ro", "C:/d", "/g|ro")]
    [InlineData(@"c:\:/g", @"c:\", "/g")]
    [InlineData(@"\\?\C:\d:/g", @"\\?\C:\d", "/g")]
    [InlineData(@"\\.\C:\d:/g", @"\\.\C:\d", "/g")]
    [InlineData(@"\??\C:\d:/g", @"\??\C:\d", "/g")]
    [InlineData(@"\\host\share\d:/g", @"\\host\share\d", "/g")]
    [InlineData(@"\\host\share:/g", @"\\host\share", "/g")]
    [InlineData(@"\\host\share:/g:ro", @"\\host\share", "/g|ro")]
    [InlineData(@"\\host\c:/g", @"\\host\c", "/g")]
    [InlineData(@".\d:/g", @".\d", "/g")]
    [InlineData("C:", null, null)]
    [InlineData(@"C:\d", null, null)]
    public void SplitAfterTheDrive(string spec, string? host, string? rest) => Check(spec, true, host, rest);

    private static void Check(string spec, bool windows, string? host, string? rest)
    {
        bool ok = BindSpec.Split(spec, windows, out string gotHost, out var gotRest);
        Assert.Equal(host is not null, ok);
        if (!ok) return;
        Assert.Equal(host, gotHost);
        Assert.Equal(rest!.Split('|'), gotRest);
    }
}
