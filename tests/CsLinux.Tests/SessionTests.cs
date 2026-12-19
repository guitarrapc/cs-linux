using System.Buffers.Binary;
using System.Text;
using CsLinux.Tests.P9;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's internal/session tests: the host's end of the guest's session service
/// (<see cref="GuestProcess"/>) against a guest played on an in-process connection.
/// </summary>
public class SessionTests
{
    private const byte TypeOpen = 1, TypeOpened = 1, TypeData = 2, TypeExit = 4, TypeError = 5, TypeSignal = 6, TypeEof = 7, TypeStderr = 8, FlagCritical = 1;
    private const uint FeaturePipes = 1, FeatureUser = 4;

    private static readonly GuestCommand Program = new("true");

    /// <summary>The guest's session service, played on its end of a connection.</summary>
    private sealed class FakeGuest(PipeStream conn)
    {
        public PipeStream Conn => conn;

        public bool Send(byte type, byte flags, byte[] payload)
        {
            var frame = new byte[4 + payload.Length];
            frame[0] = type;
            frame[1] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)payload.Length);
            payload.CopyTo(frame, 4);
            try
            {
                conn.Write(frame);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>One frame of the host; null at the connection's end.</summary>
        public (byte Type, byte[] Payload)? Receive()
        {
            var head = new byte[4];
            if (conn.ReadAtLeast(head, 4, throwOnEndOfStream: false) < 4) return null;
            var payload = new byte[BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(2))];
            if (conn.ReadAtLeast(payload, payload.Length, throwOnEndOfStream: false) < payload.Length) return null;
            return (head[0], payload);
        }

        public void HangUp() => conn.Dispose();

        public bool Open() => Receive() is { Type: TypeOpen };

        public bool Opened(uint pid) => Open() && Send(TypeOpened, 0, OpenedPayload(FeaturePipes | FeatureUser, pid));

        /// <summary>Whether the host hung up: the guest's end reads its end.</summary>
        public bool HostHungUp() => conn.Read(new byte[1]) == 0;
    }

    /// <summary>An OPENED frame's payload: the protocol version, the features, the program's pid, and room the host does not read.</summary>
    private static byte[] OpenedPayload(uint features, uint pid)
    {
        var p = new byte[14];
        BinaryPrimitives.WriteUInt16LittleEndian(p, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(2), features);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(6), pid);
        return p;
    }

    /// <summary>Starts a command on a connection whose other end <paramref name="guest"/> plays.</summary>
    private static (Task<GuestProcess> Started, Task Guest) StartWith(GuestCommand cmd, Action<FakeGuest> guest)
    {
        var (host, end) = PipeStream.Pair();
        var g = Task.Factory.StartNew(() => guest(new FakeGuest(end)), TaskCreationOptions.LongRunning);
        return (GuestProcess.StartAsync(host, cmd), g);
    }

    /// <summary>A command without a program is refused, and the connection, which the process owns from the start, is hung up.</summary>
    [Fact]
    public async Task StartRefusesACommandWithoutAProgram()
    {
        var (host, end) = PipeStream.Pair();
        await Assert.ThrowsAsync<ArgumentException>(() => GuestProcess.StartAsync(host, new GuestCommand("")));
        Assert.Equal(0, end.Read(new byte[1]));
    }

    /// <summary>What does not fit the protocol's frames is refused with E2BIG, and the connection is hung up.</summary>
    [Theory]
    [InlineData("an option too long")]
    [InlineData("an OPEN too long")]
    public async Task StartRefusesACommandTooLongForItsFrames(string name)
    {
        var cmd = name == "an option too long"
            ? new GuestCommand("env") { Env = ["HUGE=" + new string('x', 0x10000)] }
            : new GuestCommand("echo", new string('a', 40000), new string('b', 40000));
        bool hungUp = false;
        var (started, guest) = StartWith(cmd, g => hungUp = g.HostHungUp());
        var e = await Assert.ThrowsAsync<GuestErrnoException>(() => started);
        Assert.Equal(LinuxErrno.E2BIG, e.Errno);
        await guest.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hungUp);
    }

    /// <summary>
    /// Start fails, and hangs up, when the guest does not open the session: it ends the
    /// connection, sends a frame cut short, refuses with ERROR, answers with another frame, with an
    /// OPENED frame too short, or with one that lacks the features the host needs.
    /// </summary>
    [Theory]
    [InlineData("the connection ends")]
    [InlineData("a frame cut short")]
    [InlineData("a refusal")]
    [InlineData("another frame")]
    [InlineData("a critical frame of an unknown type")]
    [InlineData("a short OPENED")]
    [InlineData("no pipes")]
    [InlineData("no user")]
    public async Task StartFailsWhenTheGuestDoesNotOpenTheSession(string name)
    {
        var (started, guest) = StartWith(Program, g =>
        {
            g.Open();
            switch (name)
            {
                case "the connection ends": g.HangUp(); return;
                case "a frame cut short": g.Conn.Write([TypeOpened, 0, 14, 0, 1, 2]); g.HangUp(); return;
                case "a refusal": g.Send(TypeError, 0, "no such user"u8.ToArray()); break;
                case "another frame": g.Send(TypeData, 0, "hi"u8.ToArray()); break;
                case "a critical frame of an unknown type": g.Send(42, FlagCritical, []); break;
                case "a short OPENED": g.Send(TypeOpened, 0, new byte[13]); break;
                case "no pipes": g.Send(TypeOpened, 0, OpenedPayload(FeatureUser, 7)); break;
                case "no user": g.Send(TypeOpened, 0, OpenedPayload(FeaturePipes, 7)); break;
            }
            Assert.True(g.HostHungUp(), "the host did not hang up");
        });
        var e = await Assert.ThrowsAsync<GuestSessionException>(() => started);
        if (name == "a refusal") Assert.Equal("session: no such user", e.Message);
        await guest.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Frames of a type the host does not know are passed over unless the guest marks them
    /// critical; a critical frame of a known type is read as usual.
    /// </summary>
    [Fact]
    public async Task UnknownFramesArePassedOverUnlessCritical()
    {
        var (started, guest) = StartWith(Program, g =>
        {
            if (!g.Opened(7)) return;
            g.Send(42, 0, "from a later protocol"u8.ToArray());
            g.Send(TypeData, FlagCritical, "out"u8.ToArray());
            g.Send(TypeStderr, 0, "err"u8.ToArray());
            g.Send(TypeExit, FlagCritical, [0, 3]);
        });
        await using var p = await started;
        Assert.Equal(7u, p.Pid);
        string stdout = await new StreamReader(p.Stdout).ReadToEndAsync();
        string stderr = await new StreamReader(p.Stderr).ReadToEndAsync();
        Assert.Equal(new GuestExitStatus(3, 0), await p.Exited);
        Assert.Equal(("out", "err"), (stdout, stderr));
        await guest;

        (started, guest) = StartWith(Program, g =>
        {
            if (g.Opened(8)) g.Send(43, FlagCritical, []);
        });
        await using var q = await started;
        await Assert.ThrowsAsync<GuestSessionException>(() => q.Exited);
    }

    /// <summary>
    /// A session that breaks before the program's exit status is reported by Exited and by the
    /// output streams: the connection ends, the EXIT frame is short, or the guest sends ERROR.
    /// </summary>
    [Theory]
    [InlineData("the connection ends", "")]
    [InlineData("a short EXIT", "")]
    [InlineData("an ERROR", "out of memory")]
    public async Task BrokenSessionIsReportedByWait(string name, string said)
    {
        var (started, _) = StartWith(Program, g =>
        {
            if (!g.Opened(9)) return;
            switch (name)
            {
                case "the connection ends": g.HangUp(); break;
                case "a short EXIT": g.Send(TypeExit, 0, [0]); break;
                case "an ERROR": g.Send(TypeError, 0, Encoding.UTF8.GetBytes(said)); break;
            }
        });
        await using var p = await started;
        var e = await Assert.ThrowsAsync<GuestSessionException>(() => p.Exited);
        if (said != "") Assert.Equal("session: " + said, e.Message);
        // The output's read fails with the session's error inside.
        var read = await Assert.ThrowsAsync<IOException>(() => p.Stdout.ReadAsync(new byte[1]).AsTask());
        Assert.IsType<GuestSessionException>(read.InnerException);
    }

    /// <summary>Standard input goes to the guest in frames of at most 64 KiB, in order, and its end as EOF; a signal goes by its name.</summary>
    [Fact]
    public async Task InputAndSignalsReachTheGuest()
    {
        var frames = new List<(byte Type, int Size, string Text)>();
        var (started, guest) = StartWith(Program, g =>
        {
            if (!g.Opened(10)) return;
            while (g.Receive() is var (type, payload))
            {
                frames.Add((type, payload.Length, type == TypeData ? "" : Encoding.UTF8.GetString(payload)));
                if (type == TypeEof) break;
            }
            g.Send(TypeExit, 0, [0, 0]);
        });
        await using var p = await started;
        p.WriteStdin(new byte[0x10000 + 10]);
        p.Signal("TERM");
        p.CloseStdin();
        await guest.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([(TypeData, 0xffff, ""), (TypeData, 11, ""), (TypeSignal, 4, "TERM"), (TypeEof, 0, "")], frames);
        await p.Exited;
    }

    /// <summary>What does not fit a frame, or goes to a session that has ended, fails to send.</summary>
    [Fact]
    public async Task SendingFailsWhenItCannot()
    {
        var (started, _) = StartWith(Program, g =>
        {
            if (g.Opened(11)) g.Send(TypeExit, 0, [0, 0]);
        });
        await using var p = await started;
        Assert.Throws<ArgumentException>(() => p.Signal(new string('X', 0x10000)));
        await p.Exited;
        // The session ended with the program, and its connection with it.
        Assert.ThrowsAny<Exception>(() => p.WriteStdin("late"u8));
    }
}
