using System.Buffers.Binary;
using Xunit;
using static CsLinux.Tests.P9.Msg;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>Sessions over a connection, and what the server refuses (go-linux internal/p9 server_test.go and session_test.go).</summary>
public class P9ServerTests
{
    [Fact]
    public void SessionReadsAndWritesFiles()
    {
        using var d = new ServedDir();
        d.WriteFile("greeting", "hello");
        var c = d.Attached();
        c.Ok(T.Twalk, 0u, 1u, (ushort)1, "greeting");
        c.Ok(T.Tlopen, 1u, 0u);
        Assert.Equal("ello", c.Read(1, 1, 100));
        // A read past the end is no bytes, not an error.
        Assert.Equal("", c.Read(1, 99, 100));
        c.Ok(T.Twalk, 0u, 2u, (ushort)0);
        c.Ok(T.Tlcreate, 2u, "made", ORdwr, 0x180u, 0u);
        c.Ok(T.Twrite, 2u, 0UL, 3u, "abc"u8.ToArray());
        c.Ok(T.Twrite, 2u, 5UL, 1u, "z"u8.ToArray());
        c.Ok(T.Tclunk, 2u);
        Assert.Equal("abc\0\0z", d.HostFile("made"));
        c.Fails(P9Errno.EBADF, T.Tread, 2u, 0UL, 1u);
    }

    [Fact]
    public void WalkStaysBelowTheRoot()
    {
        using var d = new ServedDir();
        d.Mkdirs("sub");
        var c = d.Attached();
        // ".." from the root is the root.
        Assert.Equal(3, c.Walk(0, 1, "..", "..", "sub").Length);
        foreach (var (name, want) in new (object, P9Errno)[]
        {
            ("a/b", P9Errno.EINVAL), ("", P9Errno.EINVAL), (".", P9Errno.EINVAL), ("a\0b", P9Errno.EINVAL),
            (Raw(0xff, 0xfe), P9Errno.EILSEQ), ("missing", P9Errno.ENOENT),
        })
            c.Fails(want, T.Twalk, 0u, 9u, (ushort)1, name);
        c.Fails(P9Errno.EINVAL, T.Tmkdir, 0u, "..", 0x1edu, 0u);
        c.Fails(P9Errno.EINVAL, T.Tlcreate, 0u, "x/y", ORdwr, 0x180u, 0u);
    }

    [Fact]
    public void MalformedRequestsAreAnsweredNotObeyed()
    {
        using var d = new ServedDir();
        var c = d.Connect();
        // Before the attach nothing is served.
        c.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        c.Fails(P9Errno.EBADF, T.Twalk, 0u, 1u, (ushort)0);
        c.Fails(P9Errno.ENOENT, T.Tattach, 0u, NoFid, "user", "no-such-export", 0u);
        c.Attach(d.Export);
        // A message shorter than its fields, and a string longer than the message.
        c.Fails(P9Errno.EPROTO, T.Twalk, 0u);
        c.Fails(P9Errno.EPROTO, T.Twalk, 0u, 1u, (ushort)1, (ushort)500, "ab"u8.ToArray());
        c.Fails(P9Errno.EPROTO, T.Twrite, 0u, 0UL, 1u << 30);
        c.Fails(P9Errno.EBADF, T.Tgetattr, 77u, 0UL);
        c.Fails(P9Errno.EOPNOTSUPP, 250);
        // A second connection cannot take the export over.
        var other = d.Connect();
        other.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        other.Fails(P9Errno.EBUSY, T.Tattach, 0u, NoFid, "user", d.Export.Name, 0u);
        // A message larger than the server's most ends the connection.
        var huge = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(huge, 1u << 30);
        c.Conn.Write(huge);
        Assert.True(c.Reset.Wait(Net.NetTestKit.Wait));
    }

    [Fact]
    public void ReadOnlyExportRefusesChanges()
    {
        using var d = new ServedDir(readOnly: true);
        d.WriteFile("file", "kept");
        var c = d.Attached();
        c.Walk(0, 1, "file");
        c.Fails(P9Errno.EROFS, T.Tlopen, 1u, OWronly);
        c.Fails(P9Errno.EROFS, T.Tlopen, 1u, OTrunc);
        c.Fails(P9Errno.EROFS, T.Tlcreate, 0u, "new", ORdwr, 0x180u, 0u);
        c.Fails(P9Errno.EROFS, T.Tmkdir, 0u, "dir", 0x1edu, 0u);
        c.Fails(P9Errno.EROFS, T.Tremove, 1u);
        c.Walk(0, 1, "file");
        c.Ok(T.Tlopen, 1u, 0u);
        Assert.Equal("kept", d.HostFile("file"));
    }

    [Fact]
    public void OpenFilesAreBounded()
    {
        using var d = new ServedDir();
        d.WriteFile("file", "");
        var c = d.Attached();
        const uint Limit = T.MaxOpenFiles;
        for (uint fid = 1; fid <= Limit; fid++)
        {
            c.Walk(0, fid, "file");
            c.Ok(T.Tlopen, fid, 0u);
        }
        c.Walk(0, Limit + 1, "file");
        c.Fails(P9Errno.ENFILE, T.Tlopen, Limit + 1, 0u);
        c.Walk(0, Limit + 2);
        c.Fails(P9Errno.ENFILE, T.Tlcreate, Limit + 2, "new", ORdwr, 0x180u, 0u);
        // Closing one makes room for one.
        c.Ok(T.Tclunk, 1u);
        c.Ok(T.Tlopen, Limit + 1, 0u);
    }

    [Fact]
    public void RemovedExportEndsItsConnection()
    {
        using var d = new ServedDir();
        var c = d.Attached();
        d.Export.Remove();
        Assert.True(c.Reset.Wait(Net.NetTestKit.Wait));
        var again = d.Connect();
        again.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        again.Fails(P9Errno.ENOENT, T.Tattach, 0u, NoFid, "user", d.Export.Name, 0u);
    }

    /// <summary>The message size the server settles on, between its least and its most, the version it answers, and that a new version starts a new session.</summary>
    [Fact]
    public void VersionNegotiation()
    {
        using var d = new ServedDir();
        var c = d.Connect();
        foreach (var (msize, version, wantMsize, wantVersion) in new[] { (1u << 20, "9P2000.L", 128u << 10, "9P2000.L"), (8192u, "9P2000.u", 8192u, "unknown") })
        {
            var f = c.Ok(T.Tversion, msize, version);
            Assert.Equal((wantMsize, wantVersion), (f.U32(), f.Str()));
        }
        c.Fails(P9Errno.EPROTO, T.Tversion, 8192u);
        // An msize the server cannot answer with one no larger is refused.
        c.Fails(P9Errno.EINVAL, T.Tversion, 100u, "9P2000.L");
        c.Attach(d.Export);
        c.Walk(0, 1);
        c.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        c.Fails(P9Errno.EBADF, T.Twalk, 1u, 2u, (ushort)0);
    }

    /// <summary>A read returns no more than a message of the session's size holds.</summary>
    [Fact]
    public void MessageSizeBoundsReads()
    {
        using var d = new ServedDir();
        d.WriteFile("big", new string('\0', 10000));
        var c = d.Connect();
        c.Ok(T.Tversion, 4096u, "9P2000.L");
        c.Ok(T.Tattach, 0u, NoFid, "user", d.Export.Name, 0u);
        c.Walk(0, 1, "big");
        c.Ok(T.Tlopen, 1u, 0u);
        // The header and the count take 11 bytes of the 4096.
        Assert.Equal(4096 - 11, c.Read(1, 0, 10000).Length);
    }

    /// <summary>Treadlink and Tgetlock never send a reply larger than the session's msize.</summary>
    [Fact]
    public void MessageSizeBoundsReplies()
    {
        const int MSize = 4096;
        string fit = new('a', MSize - 7 - 2), over = new('b', MSize - 7 - 2 + 1);
        var server = new T();
        var export = server.Add(new Wrapped(new MemFs()) { Symlinks = { ["/fit"] = fit, ["/over"] = over } }, false);
        using var c = new P9Client(server);
        c.Ok(T.Tversion, (uint)MSize, "9P2000.L");
        c.Ok(T.Tattach, 0u, NoFid, "user", export.Name, 0u);
        c.Walk(0, 1, "fit");
        Assert.Equal(fit, c.Ok(T.Treadlink, 1u).Str());
        c.Walk(0, 2, "over");
        c.Fails(P9Errno.ENAMETOOLONG, T.Treadlink, 2u);
        // Rgetlock: header 7, type 1, start 8, length 8, proc 4, the client's length 2, the client.
        string fitClient = new('c', MSize - 30), overClient = new('d', MSize - 30 + 1);
        var f = c.Ok(T.Tgetlock, 0u, (byte)1, 0UL, 1UL, 7u, fitClient);
        f.U8();
        f.U64();
        f.U64();
        f.U32();
        Assert.Equal(fitClient, f.Str());
        c.Fails(P9Errno.EOVERFLOW, T.Tgetlock, 0u, (byte)1, 0UL, 1UL, 7u, overClient);
    }

    /// <summary>Tclunk, Tremove (of a read-only export too) and Twalk cut short fail with EPROTO, and leave fid 0 as it was.</summary>
    [Fact]
    public void TruncatedRequestsPreserveFids()
    {
        using var d = new ServedDir();
        d.Mkdirs("sub");
        var c = d.Attached();
        var rootQid = c.Getattr(0).Qid;
        c.Walk(0, 1, "sub");
        c.Fails(P9Errno.EPROTO, T.Tclunk);
        c.Fails(P9Errno.EPROTO, T.Tclunk, (ushort)0);
        c.Fails(P9Errno.EPROTO, T.Tremove);
        c.Fails(P9Errno.EPROTO, T.Twalk, 1u);
        Assert.Equal(rootQid, c.Getattr(0).Qid);
        c.Walk(0, 2, "sub");

        using var ro = new ServedDir(readOnly: true);
        var r = ro.Attached();
        var roQid = r.Getattr(0).Qid;
        r.Fails(P9Errno.EPROTO, T.Tremove);
        Assert.Equal(roQid, r.Getattr(0).Qid);
    }

    /// <summary>The requests the server keeps no state for: no authentication, flush at once, locks are the guest's own, no devices or extended attributes.</summary>
    [Fact]
    public void RequestsWithoutState()
    {
        using var d = new ServedDir();
        var c = d.Connect();
        c.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        c.Fails(P9Errno.EOPNOTSUPP, T.Tauth, 1u, "user", "", 0u);
        c.Attach(d.Export);
        Assert.Equal(0, c.Ok(T.Tflush, (ushort)1).Left);
        Assert.Equal(0, c.Ok(T.Tlock, 0u, (byte)1, 0u, 0UL, 10UL, 42u, "client").U8());
        c.Fails(P9Errno.EBADF, T.Tlock, 9u);
        var f = c.Ok(T.Tgetlock, 0u, (byte)1, 5UL, 10UL, 42u, "client");
        Assert.Equal((2, 5UL, 10UL, 42u, "client"), (f.U8(), f.U64(), f.U64(), f.U32(), f.Str()));
        c.Fails(P9Errno.EBADF, T.Tgetlock, 9u, (byte)1, 5UL, 10UL, 42u, "client");
        c.Fails(P9Errno.EPROTO, T.Tgetlock, 0u, (byte)1);
        c.Fails(P9Errno.EOPNOTSUPP, T.Tmknod, 0u, "dev", 0x21a4u, 1u, 3u, 0u);
        c.Fails(P9Errno.EOPNOTSUPP, T.Txattrwalk, 0u, 1u, "user.x");
        c.Fails(P9Errno.EOPNOTSUPP, T.Txattrcreate, 0u, "user.x", 1UL, 0u);
    }

    /// <summary>The attach of a session: once per user, always to the same export, and only to one whose root is a directory.</summary>
    [Fact]
    public void AttachRules()
    {
        using var d = new ServedDir();
        var other = d.Server.Add(new MemFs(), false);
        var c = d.Connect();
        c.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        c.Fails(P9Errno.EPROTO, T.Tattach, 0u);
        c.Attach(d.Export);
        // Another user of the session attaches to the same export.
        c.Ok(T.Tattach, 1u, NoFid, "other", d.Export.Name, 1001u);
        c.Fails(P9Errno.ENOENT, T.Tattach, 2u, NoFid, "user", other.Name, 0u);

        foreach (var (fs, want) in new (IP9FileSystem, P9Errno)[]
        {
            (new Wrapped(new MemFs()) { StatErrors = { ["/"] = new Exception("the disk is gone") } }, P9Errno.EIO),
            (new Wrapped(new MemFs()) { Root = new P9Attr { Type = P9FileType.File } }, P9Errno.ENOTDIR),
        })
        {
            var server = new T();
            var e = server.Add(fs, false);
            using var cc = new P9Client(server);
            cc.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
            cc.Fails(want, T.Tattach, 0u, NoFid, "user", e.Name, 0u);
        }
    }

    private static P9Client ServeFs(IP9FileSystem fs)
    {
        var server = new T();
        var e = server.Add(fs, false);
        var c = new P9Client(server);
        c.Attach(e);
        return c;
    }

    /// <summary>The Linux error number the guest gets for a file system's error: a P9 error as it is, a host error by its meaning, .NET's by theirs, anything else EIO.</summary>
    [Fact]
    public void ErrorsAnsweredByMeaning()
    {
        static int Host(int errno) => OperatingSystem.IsWindows() ? unchecked((int)0x80070005) : errno;
        using var c = ServeFs(new Wrapped(new MemFs())
        {
            StatErrors =
            {
                ["/errno"] = P9Errno.EDQUOT.Ex(),
                ["/host"] = new IOException("lstat host", Host(13)),
                ["/unmapped-host"] = new IOException("?", 0xffff),
                ["/not-exist"] = new FileNotFoundException(),
                ["/dir-not-exist"] = new DirectoryNotFoundException(),
                ["/permission"] = new UnauthorizedAccessException(),
                ["/invalid"] = new ArgumentException(),
                ["/too-long"] = new PathTooLongException(),
                ["/unsupported"] = new NotSupportedException(),
                ["/other"] = new InvalidOperationException("the disk is on fire"),
            },
        });
        foreach (var (name, want) in new[]
        {
            ("errno", P9Errno.EDQUOT), ("host", P9Errno.EACCES), ("unmapped-host", P9Errno.EIO), ("not-exist", P9Errno.ENOENT),
            ("dir-not-exist", P9Errno.ENOENT), ("permission", P9Errno.EACCES), ("invalid", P9Errno.EINVAL), ("too-long", P9Errno.ENAMETOOLONG),
            ("unsupported", P9Errno.EOPNOTSUPP), ("other", P9Errno.EIO),
        })
            c.Fails(want, T.Twalk, 0u, 1u, (ushort)1, name);
    }

    /// <summary>The space the guest sees: the file system's, with a block size of 4096 where it knows none, and its errors.</summary>
    [Fact]
    public void StatFs()
    {
        using var d = new ServedDir();
        var want = new HostDirFs(d.Root).StatFs();
        var c = d.Attached();
        var f = c.Ok(T.Tstatfs, 0u);
        uint magic = f.U32(), bsize = f.U32();
        ulong blocks = f.U64();
        f.U64();
        f.U64();
        ulong files = f.U64();
        f.U64();
        f.U64();
        Assert.Equal((0x01021997u, want.BlockSize, want.Blocks, 255u), (magic, bsize, blocks, f.U32()));
        Assert.Equal(want.Files, files);
        c.Fails(P9Errno.EBADF, T.Tstatfs, 9u);

        using var unknown = ServeFs(new MemFs());
        f = unknown.Ok(T.Tstatfs, 0u);
        Assert.Equal((0x01021997u, 4096u, 0UL), (f.U32(), f.U32(), f.U64()));

        using var failing = ServeFs(new Wrapped(new MemFs()) { StatFsError = new UnauthorizedAccessException() });
        failing.Fails(P9Errno.EACCES, T.Tstatfs, 0u);
    }

    /// <summary>The files a session opened are closed when the session starts over, when a fid is walked over or opened again, and when the connection ends.</summary>
    [Fact]
    public void SessionEndClosesItsFiles()
    {
        var counting = new Counting(new MemFs(("f", "x")));
        var server = new T();
        var e = server.Add(counting, false);
        var c = new P9Client(server);
        c.Attach(e);
        c.Walk(0, 1, "f");
        c.Ok(T.Tlopen, 1u, 0u);
        c.Ok(T.Tlopen, 1u, 0u);
        Assert.Equal(1, counting.Opened);
        c.Walk(0, 1, "f");
        Assert.Equal(0, counting.Opened);
        c.Walk(0, 1, "f");
        c.Ok(T.Tlopen, 1u, 0u);
        c.Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        Assert.Equal(0, counting.Opened);
        c.Ok(T.Tattach, 0u, NoFid, "user", e.Name, 0u);
        c.Walk(0, 1, "f");
        c.Ok(T.Tlopen, 1u, 0u);
        c.Dispose();
        Assert.Equal(0, counting.Opened);
    }

    /// <summary>The server stops serving a connection that ends inside a request, or before it takes the reply.</summary>
    [Fact]
    public void ServerStopsAtABrokenConnection()
    {
        var server = new T();
        var c = new P9Client(server);
        // A request of 100 bytes, of which 7 come.
        c.Conn.Write([100, 0, 0, 0, T.Tversion, 0, 0]);
        c.Dispose();

        c = new P9Client(server);
        c.Conn.Write([21, 0, 0, 0, T.Tversion, 1, 0, .. Msg.Of(8192u, "9P2000.L")]);
        c.Dispose();
    }
}
