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

    /// <summary>A host directory, maybe of a file system that keeps no creation times, and what the host does once after a look at a file.</summary>
    private sealed class Host(string root, bool ids) : Wrapped(new HostDirFs(root))
    {
        public Action? AfterStat;

        private P9Attr Of(P9Attr a)
        {
            if (!ids) a.Id = default;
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

    private (P9Client, Host) Mount(bool ids, int links = 16384)
    {
        var server = new T(new P9Owners(P9Owners.DefaultCapacity)) { LinksKept = links };
        var fs = new Host(_root, ids);
        var c = new P9Client(server);
        c.Attach(server.Add(fs, false));
        return (c, fs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherFileIsNotTaken(bool ids)
    {
        File.WriteAllText(P("a"), "old");
        var (c, fs) = Mount(ids);
        using var _ = c;
        if (fs.Stat("/a") is var a && (ids ? !a.Id.IsKnown : a.Ino == 0)) return;
        c.Walk(0, 1, "a");
        c.Ok(T.Tlopen, 1u, ORead);
        // No name is left.
        c.Walk(1, 2);
        c.Ok(T.Tunlinkat, 0u, "a", 0u);
        c.Fails(P9Errno.ENOENT, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        // It is another file's.
        File.WriteAllText(P("a"), "new");
        c.Fails(P9Errno.ESTALE, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        c.Fails(P9Errno.ESTALE, T.Tlink, 0u, 2u, "b");
        c.Fails(P9Errno.ESTALE, T.Tlink, 0u, 1u, "b");
        Assert.Equal("new", File.ReadAllText(P("a")));
        // The name itself is the new file.
        c.Walk(0, 3, "a");
        c.Ok(T.Tlopen, 3u, Msg.ORdwr | OTrunc);
        c.Ok(T.Tclunk, 3u);
        Assert.Equal("", File.ReadAllText(P("a")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFidOfAReplacedNameIsOfTheOldFile(bool ids)
    {
        File.WriteAllText(P("a"), "old");
        File.WriteAllText(P("n"), "new");
        var (c, fs) = Mount(ids);
        using var _ = c;
        if (fs.Stat("/a") is var a && (ids ? !a.Id.IsKnown : a.Ino == 0)) return;
        c.Walk(0, 1, "a"); // the name's
        c.Walk(1, 2);      // the open file's
        c.Ok(T.Tlopen, 2u, ORead);
        if (OperatingSystem.IsWindows()) c.Ok(T.Tclunk, 2u); // an open file is not replaced there
        c.Ok(T.Trenameat, 0u, "n", 0u, "a");
        c.Walk(1, 3);
        c.Fails(P9Errno.ESTALE, T.Tlopen, 3u, Msg.ORdwr | OTrunc);
        Assert.Equal("new", File.ReadAllText(P("a")));
    }

    /// <summary>Nothing is cut off a file that the host puts there between the look at the name and its opening.</summary>
    [Fact]
    public void WhatTheHostPutsThereMeanwhileIsNotCut()
    {
        if (OperatingSystem.IsWindows()) return; // an open file is not replaced there
        File.WriteAllText(P("a"), "old");
        File.WriteAllText(P("n"), "new");
        var (c, fs) = Mount(ids: true);
        using var _ = c;
        if (!fs.Stat("/a").Id.IsKnown) return;
        c.Walk(0, 1, "a");
        c.Ok(T.Tlopen, 1u, ORead);
        c.Walk(1, 2);
        fs.AfterStat = () => File.Move(P("n"), P("a"), true);
        c.Fails(P9Errno.ESTALE, T.Tlopen, 2u, Msg.ORdwr | OTrunc);
        Assert.Equal("new", File.ReadAllText(P("a")));
    }

    /// <summary>However many links there are, a name is found or the open fails.</summary>
    [Fact]
    public void ManyLinksOfOtherFilesDoNotPushOutThoseOfAnOpenOne()
    {
        File.WriteAllText(P("a"), "old");
        var (c, fs) = Mount(ids: true, links: 100);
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
        Assert.Equal(("new", ""), (File.ReadAllText(P("a")), File.ReadAllText(P("b"))));
    }
}
