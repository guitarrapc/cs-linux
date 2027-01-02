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

    /// <summary>Makes and removes so many files that no removed one is kept but those still open.</summary>
    private static void ForgetTheRemoved(P9Client c, uint root)
    {
        for (int i = 0; i <= P9Owners.RemovedKept; i++)
        {
            Create(c, root, "x", 70);
            c.Ok(T.Tunlinkat, 0u, "x", 0u);
        }
    }

    [Fact]
    public void AnOpenFileKeepsItsOwnerHoweverManyOthersAreRemoved()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        // Two users of the file: the owner stays until the last of them closes it.
        c.Walk(1, 2);
        c.Ok(T.Tlcreate, 2u, "f", 0x82u, 0x1a4u, 71u);
        c.Walk(0, 3, "f");
        c.Ok(T.Tlopen, 3u, 0u);
        c.Ok(T.Tunlinkat, 0u, "f", 0u);
        ForgetTheRemoved(c, 1);
        Assert.Equal((70u, 71u), (c.Getattr(3).Uid, c.Getattr(3).Gid));
        c.Ok(T.Tclunk, 2u);
        ForgetTheRemoved(c, 1);
        Assert.Equal((70u, 71u), (c.Getattr(3).Uid, c.Getattr(3).Gid));
        // A rename over an open file takes its last name too.
        c.Walk(1, 2);
        c.Ok(T.Tlcreate, 2u, "g", 0x82u, 0x1a4u, 72u);
        Create(c, 1, "h", 73);
        c.Ok(T.Trenameat, 0u, "h", 0u, "g");
        ForgetTheRemoved(c, 1);
        Assert.Equal((70u, 72u), (c.Getattr(2).Uid, c.Getattr(2).Gid));
        Assert.Equal((70u, 73u), Owner(c, 0, "g"));
    }

    /// <summary>Has the host take a renamed file away before the server looks at it again.</summary>
    private sealed class TakenAfterRename(IP9FileSystem fs) : Wrapped(fs)
    {
        public override void Rename(string from, string to)
        {
            base.Rename(from, to);
            StatErrors[to] = P9Errno.ENOENT.Ex();
        }
    }

    [Fact]
    public void ARenameSucceedsWhateverTheHostDoesToTheFileNext()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var fs = new TakenAfterRename(new HostDirFs(d.Root));
        using var c = new P9Client(d.Server);
        c.Attach(d.Server.Add(fs, false));
        Create(c, 0, "a", 70);
        Create(c, 0, "b", 71);
        c.Walk(0, 5, "a");
        c.Ok(T.Trenameat, 0u, "a", 0u, "b");
        fs.StatErrors.Clear();
        // The fid follows the file to its new name.
        Assert.Equal(70u, c.Getattr(5).Gid);
    }

    [Fact]
    public void AChangeThatFailsLeavesTheOwner()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        c.Ok(T.Tmkdir, 0u, "dir", 0x1edu, 70u);
        c.Walk(0, 2, "dir");
        c.FailsWithSomeErrno(T.Tsetattr, 2u, Uid | Gid | Msg.SetSize, 0u, 80u, 81u, 5UL, 0UL, 0UL, 0UL, 0UL);
        Assert.Equal((0u, 70u), Owner(c, 0, "dir"));
        // One that does not fail changes the owner with the rest, by the open file and by the name.
        c.Walk(0, 3);
        c.Ok(T.Tlcreate, 3u, "f", 0x82u, 0x1a4u, 70u);
        c.Ok(T.Tsetattr, 3u, Uid | Msg.SetSize, 0u, 80u, 0u, 5UL, 0UL, 0UL, 0UL, 0UL);
        var a = c.Getattr(3);
        Assert.Equal((80u, 70u, 5UL), (a.Uid, a.Gid, a.Size));
        c.Ok(T.Tsetattr, 3u, Gid | Msg.SetMTime | Msg.SetMTimeSet, 0u, 0u, 82u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        a = c.Getattr(3);
        Assert.Equal((80u, 82u, DateTime.UnixEpoch.AddSeconds(1000)), (a.Uid, a.Gid, a.MTime));
    }

    [Fact]
    public void AnOpenFileIsChangedAndNotTheOneThatHasItsNameNow()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        c.Walk(1, 2);
        c.Ok(T.Tlcreate, 2u, "x", 0x82u, 0x1a4u, 70u);
        c.Ok(T.Tunlinkat, 0u, "x", 0u);
        Create(c, 1, "x", 71);
        c.Walk(0, 3, "x");
        var other = c.Getattr(3);
        // By the open file, with its owner and without.
        c.Ok(T.Tsetattr, 2u, Uid | Msg.SetMTime | Msg.SetMTimeSet, 0u, 80u, 0u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        c.Ok(T.Tsetattr, 2u, Msg.SetMode, 0x124u, 0u, 0u, 0UL, 0UL, 0UL, 0UL, 0UL);
        c.Ok(T.Tsetattr, 2u, Msg.SetATime | Msg.SetATimeSet, 0u, 0u, 0u, 0UL, 2000UL, 0UL, 0UL, 0UL);
        var a = c.Getattr(2);
        Assert.Equal((80u, 70u), (a.Uid, a.Gid));
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1000), a.MTime);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(2000), a.ATime);
        Assert.Equal(0x124u, a.Mode & 0x1B6);
        var now = c.Getattr(3);
        Assert.Equal((other.Uid, other.Gid, other.Mode, other.MTime), (now.Uid, now.Gid, now.Mode, now.MTime));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOpenFileWithoutANameIsReachedByAnyFidOfIt(bool replaced)
    {
        // The guest's kernel answers fchmod by a fid it walked to the file with, not by the one it opened.
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        d.WriteFile("x", "abc");
        var c = d.Attached();
        c.Walk(0, 2, "x");
        c.Walk(0, 3, "x");
        c.Ok(T.Tlopen, 3u, 0u);
        c.Ok(T.Tunlinkat, 0u, "x", 0u);
        if (replaced) d.WriteFile("x", "other");
        c.Ok(T.Tsetattr, 2u, Uid | Msg.SetMTime | Msg.SetMTimeSet, 0u, 80u, 0u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        Assert.Equal((80u, DateTime.UnixEpoch.AddSeconds(1000), 3UL), (c.Getattr(2).Uid, c.Getattr(2).MTime, c.Getattr(2).Size));
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1000), c.Getattr(3).MTime);
        if (replaced)
        {
            c.Walk(0, 4, "x");
            var now = c.Getattr(4);
            Assert.Equal((T.DefaultOwner, 5UL), (now.Uid, now.Size));
            Assert.True(now.MTime > DateTime.UnixEpoch.AddYears(40));
        }
        // With no handle left, the name is all there is.
        c.Ok(T.Tclunk, 3u);
        if (replaced) Assert.Equal(5UL, c.Getattr(2).Size);
        else c.Fails(P9Errno.ENOENT, T.Tgetattr, 2u, 0x7ffUL);
    }

    [Fact]
    public void AFileOpenForReadingIsChangedToo()
    {
        using var d = new ServedDir();
        d.WriteFile("f", "abc");
        var c = d.Attached();
        c.Walk(0, 2, "f");
        c.Ok(T.Tlopen, 2u, 0u);
        c.Ok(T.Tsetattr, 2u, Msg.SetMode | Msg.SetMTime | Msg.SetMTimeSet, 0x124u, 0u, 0u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1000), File.GetLastWriteTimeUtc(d.P("f")));
        Assert.Equal(0x124u, c.Getattr(2).Mode & 0x1B6);
        c.Ok(T.Tsetattr, 2u, Msg.SetMode, 0x1a4u, 0u, 0u, 0UL, 0UL, 0UL, 0UL, 0UL);
        // The time set does not stay when the file is written to by another handle or the one it was set by.
        c.Walk(0, 3, "f");
        c.Ok(T.Tlopen, 3u, Msg.ORdwr);
        c.Ok(T.Tsetattr, 3u, Msg.SetMTime | Msg.SetMTimeSet, 0u, 0u, 0u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        c.Ok(T.Twrite, 3u, 0UL, 1u, "x"u8.ToArray());
        c.Ok(T.Tclunk, 3u);
        Assert.True(File.GetLastWriteTimeUtc(d.P("f")) > DateTime.UnixEpoch.AddYears(40));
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
        ForgetTheRemoved(c, 1);
        Assert.Equal((70u, 70u), Owner(c, 0, "F"));
    }

    [Fact]
    public void AChangedCreationTimeLeavesTheOwnerWhereTheNumberIsEnough()
    {
        // Windows lets a program set the time; macOS moves it with an earlier modification time, as an unpacked archive's.
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var fs = new HostDirFs(d.Root);
        var c = d.Attached();
        AttachAs(c, d, 1, 70);
        Create(c, 1, "f", 71);
        var made = fs.Stat("/f").Id;
        bool numberIsEnough = made.Born == P9FileId.NumberIsEnough;
        // Elsewhere the time is part of what the file is known by, and another one makes it another file.
        void Check()
        {
            bool same = fs.Stat("/f").Id == made;
            if (numberIsEnough) Assert.True(same);
            Assert.Equal(same ? (70u, 71u) : (T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "f"));
        }
        c.Walk(0, 2, "f");
        c.Ok(T.Tsetattr, 2u, Msg.SetMTime | Msg.SetMTimeSet, 0u, 0u, 0u, 0UL, 0UL, 0UL, 1000UL, 0UL);
        Check();
        File.SetCreationTimeUtc(d.P("f"), DateTime.UnixEpoch.AddYears(20));
        Check();
    }

    /// <summary>A volume whose files are known by their creation times too.</summary>
    private sealed class Dated(IP9FileSystem fs) : Wrapped(fs)
    {
        public long Born = 1000;

        public override P9Attr Stat(string path)
        {
            var a = base.Stat(path);
            a.Id = a.Id with { Born = Born };
            return a;
        }
    }

    [Fact]
    public void AChangedCreationTimeMakesAnotherFileElsewhere()
    {
        using var d = new ServedDir();
        var fs = new Dated(new HostDirFs(d.Root));
        using var c = new P9Client(d.Server);
        c.Attach(d.Server.Add(fs, false));
        c.Ok(T.Tmkdir, 0u, "dir", 0x1edu, 71u);
        Assert.Equal((0u, 71u), Owner(c, 0, "dir"));
        fs.Born = 2000;
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(c, 0, "dir"));
    }

    [Fact]
    public void AnOwnerThereIsNoRoomForIsAnError()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var server = new T(new P9Owners(capacity: 2));
        using var c = new P9Client(server);
        c.Attach(server.Add(new HostDirFs(d.Root), false));
        foreach (var n in (string[])["a", "b", "c"]) d.WriteFile(n, "");
        Chown(c, 0, "a", Uid, 70, 0);
        Chown(c, 0, "b", Uid, 71, 0);
        // It says so, and changes nothing else.
        c.Walk(0, 2, "c");
        c.Fails(P9Errno.ENOSPC, T.Tsetattr, 2u, Uid | Msg.SetSize, 0u, 72u, 0u, 5UL, 0UL, 0UL, 0UL, 0UL);
        Assert.Equal(0UL, c.Getattr(2).Size);
        // What needs no room goes on: the default owner, and another one for a file it knows.
        Chown(c, 0, "c", Uid, T.DefaultOwner, 0);
        Chown(c, 0, "b", Uid, 73, 0);
        // A removed file makes room at once, one that is open only when it is closed.
        c.Walk(0, 3, "a");
        c.Ok(T.Tlopen, 3u, 0u);
        c.Ok(T.Tunlinkat, 0u, "a", 0u);
        c.Fails(P9Errno.ENOSPC, T.Tsetattr, 2u, Uid, 0u, 72u, 0u, 0UL, 0UL, 0UL, 0UL, 0UL);
        Assert.Equal(70u, c.Getattr(3).Uid);
        c.Ok(T.Tclunk, 3u);
        Chown(c, 0, "c", Uid, 72, 0);
        Assert.Equal(72u, Owner(c, 0, "c").Item1);
        Assert.Equal(73u, Owner(c, 0, "b").Item1);
    }

    [Fact]
    public void WhatIsMadeWithoutRoomForItsOwnerIsNotMade()
    {
        // It would be another user's, and its maker could not even change its mode.
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var server = new T(new P9Owners(capacity: 1));
        using var c = new P9Client(server);
        var export = server.Add(new HostDirFs(d.Root), false);
        c.Attach(export);
        c.Ok(T.Tattach, 1u, Msg.NoFid, "user", export.Name, T.DefaultOwner);
        d.WriteFile("old", "abc");
        d.WriteFile("there", "abc");
        Chown(c, 0, "old", Uid, 70, 0);
        c.Walk(0, 2);
        c.Fails(P9Errno.ENOSPC, T.Tlcreate, 2u, "f", Msg.OExcl | Msg.ORdwr, 0x1a4u, 70u);
        c.Fails(P9Errno.ENOSPC, T.Tlcreate, 2u, "f", Msg.ORdwr, 0x1a4u, 70u);
        c.Fails(P9Errno.ENOSPC, T.Tmkdir, 0u, "f", 0x1edu, 70u);
        c.Fails(P9Errno.ENOSPC, T.Tsymlink, 0u, "f", "target", 70u);
        d.Gone("f");
        // A name that is there is that before anything else, and opens without O_EXCL.
        c.Fails(P9Errno.EEXIST, T.Tmkdir, 0u, "there", 0x1edu, 70u);
        c.Fails(P9Errno.EEXIST, T.Tsymlink, 0u, "there", "target", 70u);
        c.Fails(P9Errno.EEXIST, T.Tlcreate, 2u, "there", Msg.OExcl | Msg.ORdwr, 0x1a4u, 70u);
        c.Ok(T.Tlcreate, 2u, "there", Msg.ORdwr, 0x1a4u, 70u);
        Assert.Equal("abc", c.Read(2, 0, 10));
        c.Ok(T.Tclunk, 2u);
        // The default owner's need no room.
        Create(c, 1, "theirs", T.DefaultOwner);
        c.Ok(T.Tmkdir, 1u, "dir", 0x1edu, T.DefaultOwner);
        // A making that fails gives its room back, and one that does not takes it.
        c.Ok(T.Tunlinkat, 0u, "old", 0u);
        c.Fails(P9Errno.EEXIST, T.Tmkdir, 0u, "there", 0x1edu, 70u);
        c.Ok(T.Tmkdir, 0u, "made", 0x1edu, 70u);
        Assert.Equal((0u, 70u), Owner(c, 0, "made"));
        c.Fails(P9Errno.ENOSPC, T.Tmkdir, 0u, "more", 0x1edu, 70u);
    }

    /// <summary>A volume that keeps no creation times.</summary>
    private sealed class Undated(IP9FileSystem fs) : Wrapped(fs)
    {
        public override P9Attr Stat(string path)
        {
            var a = base.Stat(path);
            a.Id = a.Id with { Born = 0 };
            return a;
        }
    }

    [Fact]
    public void WhereNoOwnerIsKeptNoRoomIsNeeded()
    {
        using var d = new ServedDir();
        if (!Remembers(d)) return;
        var server = new T(new P9Owners(capacity: 1));
        using var c = new P9Client(server);
        c.Attach(server.Add(new HostDirFs(d.Root), false));
        Create(c, 0, "f", 70);
        using var other = new P9Client(server);
        other.Attach(server.Add(new Undated(new HostDirFs(d.Root)), false));
        other.Ok(T.Tmkdir, 0u, "dir", 0x1edu, 70u);
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), Owner(other, 0, "dir"));
    }

    [Fact]
    public void AFileMetAgainWasNotGone()
    {
        // The host moved another file to the name between the server's look at it and the removal.
        var owners = new P9Owners();
        var id = new P9FileId(1, 1, 0, 1);
        owners.Set(id, 70, 71);
        owners.Removed(id);
        Assert.Equal((70u, 71u), owners.Of(id, byName: true));
        for (ulong i = 2; i <= P9Owners.RemovedKept + 2; i++)
        {
            owners.Set(new P9FileId(1, i, 0, 1), 70, 70);
            owners.Removed(new P9FileId(1, i, 0, 1));
        }
        Assert.Equal((70u, 71u), owners.Of(id, byName: true));
    }

    [Fact]
    public void WhatTheHostTookFromItsNameStaysUntilRoomIsNeeded()
    {
        // The host may have put it where the guest has not looked yet.
        var owners = new P9Owners(capacity: 3000);
        for (ulong i = 1; i <= 3000; i++)
        {
            owners.Set(new P9FileId(1, i, 0, 1), 70, 70);
            owners.Removed(new P9FileId(1, i, 0, 1), byHost: true);
        }
        Assert.Equal((70u, 70u), owners.Of(new P9FileId(1, 1, 0, 1), byName: true));
        Assert.True(owners.Set(new P9FileId(2, 1, 0, 1), 70, 70));
        Assert.Equal((70u, 70u), owners.Of(new P9FileId(1, 1, 0, 1), byName: true));
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(new P9FileId(1, 2, 0, 1), byName: true));
    }

    [Fact]
    public void AnOwnerThatIsOnItsWayHasItsRoom()
    {
        var owners = new P9Owners(capacity: 1);
        P9FileId a = new(1, 1, 0, 1), b = new(1, 2, 0, 1);
        // No other file gets the room, also not when this one's owner goes back to the default meanwhile.
        Assert.True(owners.Set(a, 70, null, () =>
        {
            Assert.False(owners.Set(b, 71, null));
            Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(a, byName: true));
            Assert.True(owners.Set(a, 72, 73));
            Assert.True(owners.Set(a, T.DefaultOwner, T.DefaultOwner));
            Assert.False(owners.Set(b, 71, null, () => Assert.Fail("there is no room")));
        }));
        Assert.Equal((70u, T.DefaultOwner), owners.Of(a, byName: true));
        // A change that fails leaves the owner, whoever gave it, and the room if there is none.
        Assert.Throws<IOException>(() => owners.Set(a, 80, 80, () => throw new IOException()));
        Assert.Equal((70u, T.DefaultOwner), owners.Of(a, byName: true));
        Assert.True(owners.Set(a, T.DefaultOwner, null));
        Assert.Throws<IOException>(() => owners.Set(a, 80, 80, () => throw new IOException()));
        Assert.Equal(0, owners.Count);
        // A file that goes while its owner is on its way: nothing stays of it if the change fails.
        Assert.Throws<IOException>(() => owners.Set(a, 80, 80, () =>
        {
            owners.Removed(a);
            Assert.False(owners.Set(b, 71, null));
            throw new IOException();
        }));
        Assert.Equal(0, owners.Count);
        Assert.True(owners.Set(b, 71, null));
    }

    [Fact]
    public void ManyThreadsOpenAndRemoveFiles()
    {
        // Mounts are served in parallel and share the table: nothing is left of files that all are done with.
        var owners = new P9Owners(capacity: P9Owners.RemovedKept + 8);
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, t =>
        {
            for (ulong i = 0; i < 5000; i++)
            {
                var id = new P9FileId((ulong)t, i, 0, 1);
                Assert.True(owners.Set(id, 70, (uint)t));
                owners.Opened(id);
                owners.Removed(id);
                Assert.Equal((70u, (uint)t), owners.Of(id, byName: false));
                owners.Closed(id);
            }
        });
        Assert.InRange(owners.Count, 1, P9Owners.RemovedKept);
    }

    [Fact]
    public void TheTableIsBounded()
    {
        var owners = new P9Owners(capacity: 10);
        for (ulong i = 1; i <= 20; i++) owners.Set(new P9FileId(1, i, 0, 1), 70, 70);
        Assert.Equal(10, owners.Count);
        Assert.Equal((70u, 70u), owners.Of(new P9FileId(1, 10, 0, 1), byName: true));
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(new P9FileId(1, 11, 0, 1), byName: true));
        // One it knows can still change, and what goes back to the default makes room.
        owners.Set(new P9FileId(1, 10, 0, 1), 71, null);
        Assert.Equal((71u, 70u), owners.Of(new P9FileId(1, 10, 0, 1), byName: true));
        owners.Set(new P9FileId(1, 10, 0, 1), T.DefaultOwner, T.DefaultOwner);
        owners.Set(new P9FileId(1, 11, 0, 1), 72, null);
        Assert.Equal((72u, T.DefaultOwner), owners.Of(new P9FileId(1, 11, 0, 1), byName: true));
        // A file the host cannot tell from others is never given an owner.
        owners.Set(default, 70, 70);
        Assert.Equal((T.DefaultOwner, T.DefaultOwner), owners.Of(default, byName: true));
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
