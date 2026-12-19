using Xunit;
using static CsLinux.Tests.P9.Msg;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>Opens, reads and writes, attributes (go-linux internal/p9 files_test.go).</summary>
public class P9FilesTests
{
    /// <summary>Opens of files (truncating too) and directories; refused: of a name gone, or turned from a file into a directory since its walk.</summary>
    [Fact]
    public void Lopen()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "hello");
        d.WriteFile("gone", "x");
        d.WriteFile("changed", "x");
        d.Mkdirs("d");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        Assert.Equal(T.QidFile, c.Ok(T.Tlopen, 1u, ORdwr | OTrunc).Qid().Type);
        Assert.Equal("", d.HostFile("f"));
        c.Fails(P9Errno.EBADF, T.Tlopen, 9u, 0u);
        c.Fails(P9Errno.EPROTO, T.Tlopen, 1u);
        c.Walk(0, 2, "gone");
        File.Delete(d.P("gone"));
        c.Fails(P9Errno.ENOENT, T.Tlopen, 2u, 0u);
        c.Walk(0, 3, "changed");
        File.Delete(d.P("changed"));
        d.Mkdirs("changed");
        c.Fails(P9Errno.ESTALE, T.Tlopen, 3u, 0u);
        // A directory opens, but does not read or write as a file.
        c.Walk(0, 4, "d");
        Assert.Equal(T.QidDir, c.Ok(T.Tlopen, 4u, 0u).Qid().Type);
        c.Fails(P9Errno.EISDIR, T.Tread, 4u, 0UL, 10u);
        c.Fails(P9Errno.EISDIR, T.Twrite, 4u, 0UL, 1u, "x"u8.ToArray());
    }

    /// <summary>A file system that cannot change refuses an open for writing, though its export is not read-only.</summary>
    [Fact]
    public void LopenOfAFileSystemThatCannotChange()
    {
        var server = new T();
        var e = server.Add(new MemFs(("f", "x")), false);
        using var c = new P9Client(server);
        c.Attach(e);
        c.Walk(0, 1, "f");
        c.Fails(P9Errno.EROFS, T.Tlopen, 1u, OWronly);
        c.Ok(T.Tlopen, 1u, 0u);
    }

    /// <summary>Tlcreate of a name that exists opens the file there, unless it is exclusive or no regular file is there.</summary>
    [Fact]
    public void LcreateOfAnExistingName()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "old");
        d.Mkdirs("d");
        d.Symlink("l", "f");
        var c = d.Attached();
        c.Walk(0, 1);
        c.Ok(T.Tlcreate, 1u, "f", ORdwr, 0x180u, 0u);
        c.Ok(T.Twrite, 1u, 0UL, 3u, "new"u8.ToArray());
        Assert.Equal("new", d.HostFile("f"));
        c.Walk(0, 2);
        c.Ok(T.Tlcreate, 2u, "f", OWronly | OTrunc, 0x180u, 0u);
        Assert.Equal("", d.HostFile("f"));
        c.Walk(0, 3);
        c.Fails(P9Errno.EEXIST, T.Tlcreate, 3u, "f", ORdwr | OExcl, 0x180u, 0u);
        c.Fails(P9Errno.EISDIR, T.Tlcreate, 3u, "d", ORdwr, 0x180u, 0u);
        c.Fails(P9Errno.EEXIST, T.Tlcreate, 3u, "l", ORdwr, 0x180u, 0u);
        c.Walk(0, 4, "d");
        c.Walk(4, 5, "..", "l");
        c.Fails(P9Errno.ENOTDIR, T.Tlcreate, 5u, "x", ORdwr, 0x180u, 0u);
        c.Fails(P9Errno.EPROTO, T.Tlcreate, 3u, "x");
    }

    /// <summary>Large reads, and the reads and writes refused, by the server or by the host.</summary>
    [Fact]
    public void ReadAndWrite()
    {
        using var d = new ServedDir();
        string content = string.Concat(Enumerable.Repeat("0123456789", 1000));
        d.WriteFile("big", content);
        var c = d.Attached();
        c.Walk(0, 1, "big");
        c.Ok(T.Tlopen, 1u, 0u);
        Assert.Equal(content[1..8193], c.Read(1, 1, 8192));
        c.Fails(P9Errno.EPROTO, T.Tread, 1u, 0UL);
        c.Fails(P9Errno.EBADF, T.Twrite, 1u, 0UL, 1u, "x"u8.ToArray());
        // A fid walked but not opened.
        c.Walk(0, 2, "big");
        c.Fails(P9Errno.EBADF, T.Tread, 2u, 0UL, 10u);
        c.Fails(P9Errno.EBADF, T.Twrite, 2u, 0UL, 1u, "x"u8.ToArray());
        c.Fails(P9Errno.EBADF, T.Twrite, 9u, 0UL, 1u, "x"u8.ToArray());
        c.Fails(P9Errno.EPROTO, T.Twrite, 2u, 0UL);
        c.Walk(0, 3, "big");
        c.Ok(T.Tlopen, 3u, OWronly);
        c.Fails(P9Errno.EBADF, T.Tread, 3u, 0UL, 10u);
        Assert.Equal(2u, c.Ok(T.Twrite, 3u, 0UL, 2u, "ab"u8.ToArray()).U32());
        Assert.StartsWith("ab23", d.HostFile("big"));
    }

    /// <summary>A sync of an open file, or of a fid with nothing open, is answered.</summary>
    [Fact]
    public void Fsync()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "x");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        c.Ok(T.Tfsync, 1u, 0u);
        c.Ok(T.Tlopen, 1u, ORdwr);
        c.Ok(T.Tfsync, 1u, 0u);
        c.Fails(P9Errno.EBADF, T.Tfsync, 9u, 0u);
    }

    /// <summary>
    /// The attributes the guest gets: the type in the mode, the owner every file shows, link counts,
    /// sizes in blocks, access and change times that default to the modification time; for an open
    /// file through its handle, after its name is gone.
    /// </summary>
    [Fact]
    public void Getattr()
    {
        using var d = new ServedDir();
        d.WriteFile("f", new string('x', 1000));
        bool unix = !OperatingSystem.IsWindows();
        if (unix) File.SetUnixFileMode(d.P("f"), (UnixFileMode)0x1a0); // 0o640
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(60);
        File.SetLastWriteTimeUtc(d.P("f"), mtime);
        File.SetLastAccessTimeUtc(d.P("f"), mtime);
        d.Mkdirs("d");
        d.Symlink("l", "f");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        var a = c.Getattr(1);
        Assert.Equal((0x7ffUL, T.QidFile, T.DefaultOwner, T.DefaultOwner), (a.Valid, a.Qid.Type, a.Uid, a.Gid));
        if (unix) Assert.Equal(0x81a0u, a.Mode);
        Assert.Equal((1UL, 1000UL, 4096UL, 2UL), (a.Nlink, a.Size, a.BlockSize, a.Blocks));
        Assert.Equal(mtime, a.MTime);
        Assert.Equal(mtime, a.ATime);
        c.Walk(0, 2, "d");
        a = c.Getattr(2);
        Assert.Equal((0x4000u, T.QidDir), (a.Mode & 0xf000, a.Qid.Type));
        Assert.True(a.Nlink >= 2);
        c.Walk(0, 3, "l");
        a = c.Getattr(3);
        Assert.Equal((0xa000u, T.QidSymlink), (a.Mode & 0xf000, a.Qid.Type));

        c.Ok(T.Tlopen, 1u, 0u);
        if (unix)
        {
            File.Delete(d.P("f"));
            Assert.Equal(1000UL, c.Getattr(1).Size);
        }
        c.Walk(0, 4, "l");
        File.Delete(d.P("l"));
        c.Fails(P9Errno.ENOENT, T.Tgetattr, 4u, 0UL);
    }

    /// <summary>The link counts of a file system that has none: 1 for a file, 2 for a directory.</summary>
    [Fact]
    public void GetattrOfFilesWithoutLinkCounts()
    {
        var server = new T();
        var e = server.Add(new MemFs(("d/f", "x")), false);
        using var c = new P9Client(server);
        c.Attach(e);
        c.Walk(0, 1, "d");
        c.Walk(0, 2, "d", "f");
        Assert.Equal((2UL, 1UL), (c.Getattr(1).Nlink, c.Getattr(2).Nlink));
    }

    /// <summary>
    /// Changes of attributes: mode, size and times as given or as now, the owner ignored, and the
    /// size of an open file set through its handle, after its name is gone.
    /// </summary>
    [Fact]
    public void Setattr()
    {
        using var d = new ServedDir();
        bool unix = !OperatingSystem.IsWindows();
        foreach (var n in new[] { "f", "g", "h" }) d.WriteFile(n, "0123456789");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        var atime = DateTime.UnixEpoch.AddSeconds(1000000000);
        var mtime = DateTime.UnixEpoch.AddSeconds(1100000000).AddTicks(5);
        uint all = SetMode | SetUid | SetGid | SetSize | SetATime | SetATimeSet | SetMTime | SetMTimeSet;
        c.Ok(T.Tsetattr, SetattrBody(1, all, 0xf180, 4, atime, mtime)); // 0o170600: the type bits are passed over
        var fi = new FileInfo(d.P("f"));
        Assert.Equal(4, fi.Length);
        Assert.Equal(mtime, fi.LastWriteTimeUtc);
        if (unix) Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(d.P("f")));

        // The owner alone is no change.
        c.Ok(T.Tsetattr, SetattrBody(1, SetUid | SetGid, 0, 0, default, default));
        // Times as now. The host may store times coarser than the clock.
        var before = DateTime.UtcNow.AddSeconds(-1);
        c.Ok(T.Tsetattr, SetattrBody(1, SetATime | SetMTime, 0, 0, default, default));
        var after = DateTime.UtcNow.AddSeconds(1);
        var now = File.GetLastWriteTimeUtc(d.P("f"));
        Assert.InRange(now, before, after);

        if (unix)
        {
            // The size of an open file whose name is gone.
            c.Walk(0, 2, "g");
            c.Ok(T.Tlopen, 2u, ORdwr);
            File.Delete(d.P("g"));
            c.Ok(T.Tsetattr, SetattrBody(2, SetSize, 0, 3, default, default));
            Assert.Equal(3UL, c.Getattr(2).Size);
        }
        // The size of an open file through its handle, its mode by name.
        c.Walk(0, 3, "h");
        c.Ok(T.Tlopen, 3u, ORdwr);
        c.Ok(T.Tsetattr, SetattrBody(3, SetSize | SetMode, 0x1a0, 2, default, default));
        Assert.Equal(2, new FileInfo(d.P("h")).Length);
        if (unix) Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(d.P("h")));
        // A handle open for reading only cannot set the size.
        c.Walk(0, 4, "h");
        c.Ok(T.Tlopen, 4u, 0u);
        c.FailsWithSomeErrno(T.Tsetattr, SetattrBody(4, SetSize, 0, 1, default, default));
        c.Fails(P9Errno.EBADF, T.Tsetattr, SetattrBody(9, SetMode, 0x180, 0, default, default));
        c.Fails(P9Errno.EPROTO, T.Tsetattr, 1u, SetMode);
    }
}
