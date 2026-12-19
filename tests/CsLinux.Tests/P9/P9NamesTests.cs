using Xunit;
using static CsLinux.Tests.P9.Msg;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>Walks, names made, removed and renamed, and directory listings (go-linux internal/p9 names_test.go).</summary>
public class P9NamesTests
{
    /// <summary>Walks down and back up through "..", links as links, a walk that stops partway binding no fid, and the walks refused.</summary>
    [Fact]
    public void Walk()
    {
        using var d = new ServedDir();
        d.Mkdirs("a/b");
        d.WriteFile("a/f", "x");
        d.Symlink("a/l", "f");
        var c = d.Attached();
        var qids = c.Walk(0, 1, "a", "b", "..", "f");
        Assert.Equal(4, qids.Length);
        Assert.Equal((T.QidDir, T.QidDir, T.QidFile), (qids[0].Type, qids[1].Type, qids[3].Type));
        Assert.Equal(qids[0], qids[2]);
        Assert.Equal(T.QidSymlink, c.Walk(0, 2, "a", "l")[1].Type);
        Assert.Equal(1, c.Ok(T.Twalk, 0u, 3u, (ushort)3, "a", "missing", "f").U16());
        c.Fails(P9Errno.EBADF, T.Tgetattr, 3u, 0UL);
        c.Walk(0, 4, "a", "f");
        c.Fails(P9Errno.ENOTDIR, T.Twalk, 4u, 5u, (ushort)1, "x");
        c.Fails(P9Errno.ENAMETOOLONG, T.Twalk, 0u, 5u, (ushort)1, new string('n', 256));
        c.Fails(P9Errno.EBADF, T.Twalk, 9u, 5u, (ushort)0);
    }

    /// <summary>
    /// The qids of a file system without inode numbers: made from the path, the same each time,
    /// different for different paths, and of a version that is never 0 (no caching for the guest).
    /// </summary>
    [Fact]
    public void QidsOfFilesWithoutInodes()
    {
        var server = new T();
        var e = server.Add(new MemFs(("d/f", "x"), ("g", "y")).Add("epoch", "", DateTime.UnixEpoch), false);
        using var c = new P9Client(server);
        c.Attach(e);
        Qid[] first = c.Walk(0, 1, "d", "f"), again = c.Walk(0, 2, "d", "f"), other = c.Walk(0, 3, "g");
        Assert.Equal(first[1].Path, again[1].Path);
        Assert.NotEqual(first[1].Path, other[0].Path);
        Assert.NotEqual(first[0].Path, first[1].Path);
        Assert.NotEqual(0UL, first[1].Path & 1UL << 63);
        c.Walk(0, 4, "epoch");
        Assert.NotEqual(0u, c.Getattr(4).Qid.Version);
    }

    [Fact]
    public void MkdirAndSymlink()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "x");
        var c = d.Attached();
        Assert.Equal(T.QidDir, c.Ok(T.Tmkdir, 0u, "d", 0x1e8u, 0u).Qid().Type); // 0o750
        Assert.True(Directory.Exists(d.P("d")));
        if (!OperatingSystem.IsWindows())
        {
            // The host may take bits away (its umask), but no more.
            var mode = (uint)File.GetUnixFileMode(d.P("d"));
            Assert.Equal(0u, mode & ~0x1e8u & 0x1ff);
            Assert.Equal(0x1c0u, mode & 0x1c0);
        }
        c.Fails(P9Errno.EEXIST, T.Tmkdir, 0u, "d", 0x1e8u, 0u);
        c.Fails(P9Errno.EPROTO, T.Tmkdir, 0u, "e");
        c.Walk(0, 1, "f");
        c.Fails(P9Errno.ENOTDIR, T.Tmkdir, 1u, "x", 0x1edu, 0u);
        Assert.Equal(T.QidSymlink, c.Ok(T.Tsymlink, 0u, "l", "d", 0u).Qid().Type);
        Assert.Equal("d", new FileInfo(d.P("l")).LinkTarget);
        c.Fails(P9Errno.EEXIST, T.Tsymlink, 0u, "l", "d", 0u);
        c.Fails(P9Errno.EILSEQ, T.Tsymlink, 0u, "bad", Raw(0xff), 0u);
    }

    [Fact]
    public void Readlink()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "x");
        d.Symlink("l", "some/where");
        var c = d.Attached();
        c.Walk(0, 1, "l");
        Assert.Equal("some/where", c.Ok(T.Treadlink, 1u).Str());
        c.Walk(0, 2, "f");
        c.Fails(P9Errno.EINVAL, T.Treadlink, 2u);
        c.Fails(P9Errno.EBADF, T.Treadlink, 9u);
    }

    /// <summary>Hard links: of regular files only, in a directory.</summary>
    [Fact]
    public void Link()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "data");
        d.Mkdirs("d");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        c.Walk(0, 2, "d");
        c.Ok(T.Tlink, 2u, 1u, "hard");
        Assert.Equal("data", d.HostFile("d/hard"));
        c.Fails(P9Errno.EPERM, T.Tlink, 0u, 2u, "dirlink");
        c.Fails(P9Errno.ENOTDIR, T.Tlink, 1u, 1u, "x");
        c.Fails(P9Errno.EBADF, T.Tlink, 9u, 1u, "x");
        c.Fails(P9Errno.EBADF, T.Tlink, 0u, 9u, "x");
        c.Fails(P9Errno.EINVAL, T.Tlink, 0u, 1u, "a/b");
    }

    /// <summary>Both names of a hard-linked file are the same file for the guest: one qid.</summary>
    [Fact]
    public void HardLinkHasOneQid()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new ServedDir();
        d.WriteFile("f", "data");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        c.Ok(T.Tlink, 0u, 1u, "hard");
        Assert.Equal(c.Walk(0, 2, "f")[0].Path, c.Walk(0, 3, "hard")[0].Path);
    }

    /// <summary>go-linux's TestLink checks that the linked file shows two links.</summary>
    [Fact(Skip = "HostDirFs reports no link counts (System.IO exposes none); go-linux's hostfs does")]
    public void HardLinkCount()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "data");
        var c = d.Attached();
        c.Walk(0, 1, "f");
        c.Ok(T.Tlink, 0u, 1u, "hard");
        Assert.Equal(2UL, c.Getattr(1).Nlink);
    }

    /// <summary>Removals by Tunlinkat and Tremove, and the ones refused.</summary>
    [Fact]
    public void Removals()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "x");
        d.WriteFile("g", "y");
        d.Mkdirs("d");
        var c = d.Attached();
        c.Fails(P9Errno.EISDIR, T.Tunlinkat, 0u, "d", 0u);
        c.Fails(P9Errno.ENOTDIR, T.Tunlinkat, 0u, "f", RemoveDir);
        c.Fails(P9Errno.EINVAL, T.Tunlinkat, 0u, "..", 0u);
        c.Fails(P9Errno.EBADF, T.Tunlinkat, 9u, "f", 0u);
        c.Ok(T.Tunlinkat, 0u, "f", 0u);
        c.Ok(T.Tunlinkat, 0u, "d", RemoveDir);
        d.Gone("f");
        d.Gone("d");
        c.Fails(P9Errno.ENOENT, T.Tunlinkat, 0u, "f", 0u);
        // Tremove removes the fid's file and lets the fid go, even when it refuses to remove the root.
        c.Walk(0, 1, "g");
        c.Ok(T.Tremove, 1u);
        d.Gone("g");
        c.Fails(P9Errno.EBADF, T.Tgetattr, 1u, 0UL);
        c.Walk(0, 2);
        c.Fails(P9Errno.EBUSY, T.Tremove, 2u);
        c.Fails(P9Errno.EBADF, T.Tgetattr, 2u, 0UL);
        c.Fails(P9Errno.EBADF, T.Tremove, 9u);
        c.Fails(P9Errno.EBADF, T.Tclunk, 9u);
    }

    /// <summary>Renames by Trenameat and Trename: the fids below the old name follow it; and the renames refused.</summary>
    [Fact]
    public void Renames()
    {
        using var d = new ServedDir();
        d.Mkdirs("d", "e");
        d.WriteFile("d/f", "x");
        var c = d.Attached();
        c.Walk(0, 1, "d");
        c.Walk(0, 2, "e");
        c.Walk(0, 3, "d", "f");
        c.Ok(T.Trenameat, 1u, "f", 2u, "g");
        d.Gone("d/f");
        Assert.Equal(1UL, c.Getattr(3).Size);
        c.Ok(T.Trename, 2u, 0u, "moved");
        Assert.Equal("x", d.HostFile("moved/g"));
        // The fid below the renamed directory follows it too.
        Assert.Equal(1UL, c.Getattr(3).Size);
        c.Ok(T.Trenameat, 0u, "moved", 0u, "moved");
        c.Fails(P9Errno.ENOENT, T.Trenameat, 0u, "missing", 0u, "missing");
        d.WriteFile("gone", "z");
        c.Walk(0, 4, "gone");
        c.Ok(T.Tunlinkat, 0u, "gone", 0u);
        c.Fails(P9Errno.ENOENT, T.Trename, 4u, 0u, "gone");
        c.Fails(P9Errno.EINVAL, T.Trenameat, 0u, "moved", 2u, "inner");
        c.Fails(P9Errno.EBUSY, T.Trename, 0u, 0u, "x");
        c.Fails(P9Errno.ENOENT, T.Trenameat, 0u, "missing", 0u, "x");
        c.Fails(P9Errno.ENOTDIR, T.Trenameat, 3u, "g", 0u, "x");
        c.Fails(P9Errno.ENOTDIR, T.Trenameat, 0u, "moved", 3u, "x");
        c.Fails(P9Errno.EINVAL, T.Trenameat, 0u, "..", 0u, "x");
        c.Fails(P9Errno.EBADF, T.Trename, 9u, 0u, "x");
        c.Fails(P9Errno.ENOTDIR, T.Trename, 3u, 3u, "x");
        c.Fails(P9Errno.EINVAL, T.Trename, 3u, 0u, "a/b");
    }

    /// <summary>
    /// Listings: "." and ".." first, each entry with its type, qid and the offset of the next, in
    /// parts as the count allows; the listing is the one taken at offset 0.
    /// </summary>
    [Fact]
    public void Readdir()
    {
        using var d = new ServedDir();
        d.WriteFile("a", "x");
        d.Mkdirs("b/sub");
        d.Symlink("c", "a");
        var c = d.Attached();
        c.Walk(0, 1);
        var list = c.Readdir(1, 0, 8192);
        Assert.Equal(5, list.Count);
        Assert.Equal((".", ".."), (list[0].Name, list[1].Name));
        for (int i = 0; i < list.Count; i++) Assert.Equal((ulong)(i + 1), list[i].Offset);
        var types = list.ToDictionary(e => e.Name, e => e.Type);
        Assert.Equal(new Dictionary<string, byte> { ["."] = 4, [".."] = 4, ["a"] = 8, ["b"] = 4, ["c"] = 10 }, types);
        var walked = c.Walk(0, 2, "a");
        Assert.Equal(new Qid(0, 0, walked[0].Path), list.Single(e => e.Name == "a").Qid);
        // "." and ".." take 25 and 26 bytes.
        Assert.Equal(2, c.Readdir(1, 0, 51).Count);
        d.WriteFile("later", "x");
        Assert.Equal(3, c.Readdir(1, 2, 8192).Count);
        Assert.Equal(6, c.Readdir(1, 0, 8192).Count);

        c.Walk(0, 3, "b");
        var sub = c.Readdir(3, 0, 8192);
        Assert.Equal(3, sub.Count);
        Assert.Equal(("..", "sub", (byte)4), (sub[1].Name, sub[2].Name, sub[2].Type));
        // "." and ".." are the files Tgetattr tells of: the root is its own parent.
        ulong rootPath = c.Getattr(1).Qid.Path, bPath = c.Getattr(3).Qid.Path;
        Assert.Equal((rootPath, rootPath, bPath, rootPath), (list[0].Qid.Path, list[1].Qid.Path, sub[0].Qid.Path, sub[1].Qid.Path));

        c.Fails(P9Errno.ENOTDIR, T.Treaddir, 2u, 0UL, 8192u);
        c.Fails(P9Errno.EBADF, T.Treaddir, 9u, 0UL, 8192u);
        c.Fails(P9Errno.EPROTO, T.Treaddir, 1u, 0UL);
        c.Walk(0, 4, "b", "sub");
        Directory.Delete(d.P("b/sub"));
        c.Fails(P9Errno.ENOENT, T.Treaddir, 4u, 0UL, 8192u);
    }
}
