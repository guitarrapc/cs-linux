using Xunit;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>Whom the guest's files on a host directory belong to: kept by the server, never written to the host.</summary>
public sealed class HostDirFsOwnersTests
{
    private const uint Uid = 2, Gid = 4;

    /// <summary>Attaches another guest user of the mount, as access=client does.</summary>
    private static void AttachAs(P9Client c, ServedDir d, uint fid, uint uid) => c.Ok(T.Tattach, fid, Msg.NoFid, "user", d.Export.Name, uid);

    private static (uint, uint) Owner(P9Client c, uint root, params string[] names)
    {
        c.Walk(root, 900, names);
        var a = c.Getattr(900);
        c.Ok(T.Tclunk, 900u);
        return (a.Uid, a.Gid);
    }

    private static void Create(P9Client c, uint root, string name, uint gid)
    {
        c.Walk(root, 901);
        c.Ok(T.Tlcreate, 901u, name, 0x82u, 0x1a4u, gid);
        c.Ok(T.Tclunk, 901u);
    }

    private static void Chown(P9Client c, uint root, string name, uint valid, uint uid, uint gid)
    {
        c.Walk(root, 902, name);
        c.Ok(T.Tsetattr, 902u, valid, 0u, uid, gid, 0UL, 0UL, 0UL, 0UL, 0UL);
        c.Ok(T.Tclunk, 902u);
    }

    /// <summary>A file system without creation times (some network and older in-memory ones) has nothing to know a file by.</summary>
    private static bool Remembers(ServedDir d) => new HostDirFs(d.Root).Stat("/").Id.IsKnown;

    [Fact]
    public void AFileBelongsToTheUserWhoMadeIt()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        d.WriteFile("host", "");
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        Create(c, 1, "file", 71);
        c.Ok(T.Tmkdir, 1u, "dir", 0x1edu, 72u);
        if (!OperatingSystem.IsWindows())
        {
            c.Ok(T.Tsymlink, 1u, "link", "file", 73u);
            Assert.Equal((70u, 73u), Owner(c, 0, "link"));
        }
        Assert.Equal((70u, 71u), Owner(c, 0, "file"));
        Assert.Equal((70u, 72u), Owner(c, 0, "dir"));
        // A fid walked from the user's own is the user's too.
        c.Walk(1, 2, "dir");
        Create(c, 2, "inner", 70);
        Assert.Equal((70u, 70u), Owner(c, 0, "dir", "inner"));
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "host"));
    }

    [Fact]
    public void ChownGivesAFileOfTheHostAway()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        d.WriteFile("f", "");
        var c = d.Attached();
        Chown(c, 0, "f", Uid | Gid, 70, 71);
        Assert.Equal((70u, 71u), Owner(c, 0, "f"));
        Chown(c, 0, "f", Gid, 5, 72);
        Assert.Equal((70u, 72u), Owner(c, 0, "f"));
        Chown(c, 0, "f", Uid, 80, 5);
        Assert.Equal((80u, 72u), Owner(c, 0, "f"));
        Chown(c, 0, "f", Uid | Gid, T.DefaultOwner, T.DefaultOwner);
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "f"));
    }

    [Fact]
    public void TheOwnerFollowsTheFileAndNotTheName()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        Create(c, 1, "a", 70);
        c.Ok(T.Trenameat, 0u, "a", 0u, "b");
        Assert.Equal((70u, 70u), Owner(c, 0, "b"));
        // The host puts another file there, as an editor that saves by renaming does.
        d.WriteFile("new", "x");
        File.Move(d.P("new"), d.P("b"), overwrite: true);
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "b"));
        // Files the host makes later, which may get the removed one's inode number, are not the guest user's.
        for (int i = 0; i < 20; i++)
        {
            Create(c, 1, "t", 70);
            File.Delete(d.P("t"));
            d.WriteFile("t2", "");
            Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "t2"));
            File.Delete(d.P("t2"));
        }
    }

    [Fact]
    public void AnOpenFileKeepsItsOwnerAfterItsNameIsGone()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        c.Walk(1, 2);
        c.Ok(T.Tlcreate, 2u, "f", 0x82u, 0x1a4u, 70u);
        c.Ok(T.Tunlinkat, 0u, "f", 0u);
        Assert.Equal(70u, c.Getattr(2).Uid);
    }

    [Fact]
    public void ARenameWithinTheSameNameForgetsNoOwner()
    {
        // On a host that ignores case, "F" is there before the rename: the file itself.
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        Create(c, 1, "f", 70);
        c.Ok(T.Trenameat, 0u, "f", 0u, "F");
        for (int i = 0; i <= P9Owners.RemovedKept; i++)
        {
            Create(c, 1, "x", 70);
            c.Ok(T.Tunlinkat, 0u, "x", 0u);
        }
        Assert.Equal((70u, 70u), Owner(c, 0, "F"));
    }

    [Fact]
    public void TheTableIsBounded()
    {
        var owners = new P9Owners(capacity: 10);
        for (ulong i = 1; i <= 20; i++) owners.Set(new P9FileId(1, i, 0, 1), 70, 70);
        Assert.Equal(10, owners.Count);
        Assert.Equal((70u, 70u), owners.Of(new P9FileId(1, 10, 0, 1)));
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(new P9FileId(1, 11, 0, 1)));
        // One it knows can still change, and what goes back to the default makes room.
        owners.Set(new P9FileId(1, 10, 0, 1), 71, null);
        Assert.Equal((71u, 70u), owners.Of(new P9FileId(1, 10, 0, 1)));
        owners.Set(new P9FileId(1, 10, 0, 1), T.DefaultOwner, T.DefaultOwner);
        owners.Set(new P9FileId(1, 11, 0, 1), 72, null);
        Assert.Equal((72u, T.DefaultOwner), owners.Of(new P9FileId(1, 11, 0, 1)));
        // A file the host cannot tell from others is never given an owner.
        owners.Set(default, 70, 70);
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(default));
    }

    [Fact]
    public void RemovedFilesAreForgotten()
    {
        var owners = new P9Owners();
        for (ulong i = 1; i <= P9Owners.RemovedKept + 500; i++)
        {
            owners.Set(new P9FileId(1, i, 0, 1), 70, 70);
            owners.Removed(new P9FileId(1, i, 0, 1));
        }
        Assert.Equal(P9Owners.RemovedKept, owners.Count);
    }
}
