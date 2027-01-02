using Xunit;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>
/// A copy of a fid a file is open by stands for the file to the guest's kernel, under any name of it: the
/// server finds one that is there, and never takes the file that has the old name now.
/// </summary>
public sealed class FidsOfOpenFilesTests : IDisposable
{
    private const uint ORead = 0, OTrunc = 0x200;
    private readonly string _root = Directory.CreateTempSubdirectory("p9fids").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string P(string name) => Path.Join(_root, name);

    /// <summary>What the host has in a file, also while a fid has it open (Windows).</summary>
    private string Read(string name)
    {
        using var f = new FileStream(P(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(f);
        return r.ReadToEnd();
    }

    /// <summary>How the host tells its files apart: by an id, by an inode number alone, or not at all.</summary>
    public enum Tells { Ids, Inodes, Nothing }

    /// <summary>
    /// A host directory, maybe of a file system that keeps no creation times (<see cref="Tells.Inodes"/>) or gives no
    /// inode numbers either (<see cref="Tells.Nothing"/>), and what the host does once after a look at a file.
    /// </summary>
    private sealed class Host(string root, Tells tells) : Wrapped(new HostDirFs(root))
    {
        public Action? AfterStat;

        private P9Attr Of(P9Attr a)
        {
            if (tells != Tells.Ids) a.Id = default;
            if (tells == Tells.Nothing) a.Ino = a.Dev = 0;
            return a;
        }

        public override P9Attr Stat(string path)
        {
            var a = Of(base.Stat(path));
            var then = AfterStat;
            AfterStat = null;
            then?.Invoke();
            return a;
        }

        public override IP9File Open(string path, P9OpenFlags flags) => new Opened(base.Open(path, flags), this);

        private sealed class Opened(IP9File f, Host host) : IP9File
        {
            public int ReadAt(Span<byte> buffer, long offset) => f.ReadAt(buffer, offset);
            public int WriteAt(ReadOnlySpan<byte> data, long offset) => f.WriteAt(data, offset);
            public P9Attr Stat() => host.Of(f.Stat());
            public void Truncate(ulong size) => f.Truncate(size);
            public void SetAttr(P9SetAttr attr) => f.SetAttr(attr);
            public void Sync() => f.Sync();
            public void Dispose() => f.Dispose();
        }
    }

    private (P9Client, Host) Mount(Tells tells, int links = 16384)
    {
        var server = new T(new P9Owners(P9Owners.DefaultCapacity)) { LinksKept = links };
        var fs = new Host(_root, tells);
        var c = new P9Client(server);
        c.Attach(server.Add(fs, false));
        return (c, fs);
    }

    /// <summary>Whether the host under the test tells files as the test wants it to.</summary>
    private static bool Can(Host fs, Tells tells)
    {
        var a = fs.Stat("/a");
        return tells switch { Tells.Ids => a.Id.IsKnown, Tells.Inodes => a.Ino != 0, _ => true };
    }

    [Theory]
    [InlineData(Tells.Ids)]
    [InlineData(Tells.Inodes)]
    [InlineData(Tells.Nothing)]
    public void AnotherFileIsNotTaken(Tells tells)
    {
        File.WriteAllText(P("a"), "old");
        var (c, fs) = Mount(tells);
        using var _ = c;
        if (!Can(fs, tells)) return;
        c.Walk(0, 1, "a");
        c.Ok(T.Tlopen, 1u, ORead);
        // No name is left.
        c.Walk(1, 2);
        c.Ok(T.Tunlinkat, 0u, "a", 0u);
        // Where the host tells no file from another, the file cannot be known to be the one even while its name is there.
        c.Fails(tells == Tells.Nothing ? P9Errno.ESTALE : P9Errno.ENOENT, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        // It is another file's.
        File.WriteAllText(P("a"), "new");
        c.Fails(P9Errno.ESTALE, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        c.Fails(P9Errno.ESTALE, T.Tlink, 0u, 2u, "b");
        c.Fails(P9Errno.ESTALE, T.Tlink, 0u, 1u, "b");
        Assert.Equal("new", Read(("a")));
        // The name itself is the new file.
        c.Walk(0, 3, "a");
        c.Ok(T.Tlopen, 3u, Msg.ORdwr | OTrunc);
        c.Ok(T.Tclunk, 3u);
        Assert.Equal("", Read(("a")));
    }

    [Theory]
    [InlineData(Tells.Ids)]
    [InlineData(Tells.Inodes)]
    [InlineData(Tells.Nothing)]
    public void AFidOfAReplacedNameIsOfTheOldFile(Tells tells)
    {
        File.WriteAllText(P("a"), "old");
        File.WriteAllText(P("n"), "new");
        var (c, fs) = Mount(tells);
        using var _ = c;
        if (!Can(fs, tells)) return;
        c.Walk(0, 1, "a"); // the name's
        c.Walk(1, 2);      // the open file's
        c.Ok(T.Tlopen, 2u, ORead);
        if (OperatingSystem.IsWindows()) c.Ok(T.Tclunk, 2u); // an open file is not replaced there
        c.Ok(T.Trenameat, 0u, "n", 0u, "a");
        c.Walk(1, 3);
        c.Fails(P9Errno.ESTALE, T.Tlopen, 3u, Msg.ORdwr | OTrunc);
        Assert.Equal("new", Read(("a")));
    }

    /// <summary>Nothing is cut off a file that the host puts there between the look at the name and its opening.</summary>
    [Fact]
    public void WhatTheHostPutsThereMeanwhileIsNotCut()
    {
        if (OperatingSystem.IsWindows()) return; // an open file is not replaced there
        File.WriteAllText(P("a"), "old");
        File.WriteAllText(P("n"), "new");
        var (c, fs) = Mount(Tells.Ids);
        using var _ = c;
        if (!fs.Stat("/a").Id.IsKnown) return;
        c.Walk(0, 1, "a");
        c.Ok(T.Tlopen, 1u, ORead);
        c.Walk(1, 2);
        fs.AfterStat = () => File.Move(P("n"), P("a"), true);
        c.Fails(P9Errno.ESTALE, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        Assert.Equal("new", Read(("a")));
    }

    /// <summary>However many links there are, a name is found or the open fails.</summary>
    [Fact]
    public void ManyLinksOfOtherFilesDoNotPushOutThoseOfAnOpenOne()
    {
        File.WriteAllText(P("a"), "old");
        var (c, fs) = Mount(Tells.Ids, links: 100);
        using var _ = c;
        if (!fs.Stat("/a").Id.IsKnown) return;
        c.Walk(0, 1, "a");
        c.Ok(T.Tlopen, 1u, ORead);
        c.Ok(T.Tlink, 0u, 1u, "b");
        for (int i = 0; i < 5; i++)
        {
            File.WriteAllText(P($"f{i}"), "");
            c.Walk(0, 2, $"f{i}");
            for (int j = 0; j < 40; j++) c.Ok(T.Tlink, 0u, 2u, $"f{i}-{j}");
            c.Ok(T.Tclunk, 2u);
        }
        c.Ok(T.Tunlinkat, 0u, "a", 0u);
        File.WriteAllText(P("a"), "new");
        c.Walk(1, 2);
        c.Ok(T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        c.Ok(T.Tclunk, 1u);
        c.Ok(T.Tclunk, 2u);
        Assert.Equal(("new", ""), (Read(("a")), Read(("b"))));
    }

    /// <summary>
    /// Where the host tells no file from another, a fid that stands for an open file opens, links and changes nothing:
    /// what has the name could be another file. The name itself works as ever.
    /// </summary>
    [Fact]
    public void AFileThatCannotBeToldFromOthersIsOnlyOpenedByItsName()
    {
        File.WriteAllText(P("a"), "old");
        var (c, _) = Mount(Tells.Nothing);
        using var __ = c;
        c.Walk(0, 1, "a");
        c.Walk(1, 2);
        c.Ok(T.Tlopen, 2u, Msg.ORdwr);
        // The name is there and is the file, which cannot be known.
        c.Walk(2, 3);
        c.Fails(P9Errno.ESTALE, T.Tlopen, 3u, Msg.ORdwr | OTrunc);
        c.Fails(P9Errno.ESTALE, T.Tlink, 0u, 3u, "b");
        c.Fails(P9Errno.ESTALE, T.Tsetattr, Msg.SetattrBody(3, 1, 0x180, 0, default, default));
        c.Fails(P9Errno.ESTALE, T.Tgetattr, 3u, 0x7ffUL);
        Assert.Equal("old", Read(("a")));
        Assert.False(File.Exists(P("b")));
        // By the name, and through the open file.
        c.Ok(T.Tlink, 0u, 1u, "b");
        c.Ok(T.Tsetattr, Msg.SetattrBody(2, 8, 0, 1, default, default));
        c.Ok(T.Tclunk, 2u);
        Assert.Equal("o", Read(("b")));
        c.Walk(0, 4, "b");
        c.Ok(T.Tlopen, 4u, Msg.ORdwr | OTrunc);
        c.Ok(T.Tclunk, 4u);
        Assert.Equal("", Read(("a")));
    }
}
