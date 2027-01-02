using System.Text;
using Xunit;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>
/// Owners while several mounts of a machine, each answered on a thread of its own, work on the same
/// files: what a request finds out of a file, does to it and notes of it is one step to the others.
/// </summary>
public sealed class HostDirFsOwnersRaceTests
{
    private const uint Uid = 2, Gid = 4, ORead = 0;

    /// <summary>Runs something once, right after or before a call that reaches the host's files.</summary>
    private sealed class Hooked(IP9FileSystem fs) : Wrapped(fs)
    {
        /// <summary>Told of the call and its path. The first call it returns true for is the last it is told of.</summary>
        public Func<string, string, bool>? On;

        private void Tell(string call, string path)
        {
            if (On is { } on && on(call, path)) On = null;
        }

        public override P9Attr Stat(string path)
        {
            var a = base.Stat(path);
            Tell("stat", path);
            return a;
        }

        public override IP9File Open(string path, P9OpenFlags flags)
        {
            var f = base.Open(path, flags);
            Tell("open", path);
            return new HookedFile(f, this, path);
        }

        public override IP9File Create(string path, uint perm)
        {
            var f = base.Create(path, perm);
            Tell("create", path);
            return new HookedFile(f, this, path);
        }

        public override void Mkdir(string path, uint perm)
        {
            base.Mkdir(path, perm);
            Tell("mkdir", path);
        }

        public override void Symlink(string path, string target)
        {
            base.Symlink(path, target);
            Tell("symlink", path);
        }

        public override void SetAttr(string path, P9SetAttr attr)
        {
            Tell("setattr", path);
            base.SetAttr(path, attr);
            Tell("after setattr", path);
        }

        public override void Remove(string path, bool dir)
        {
            Tell("remove", path);
            base.Remove(path, dir);
        }

        private sealed class HookedFile(IP9File f, Hooked fs, string path) : IP9File
        {
            public int ReadAt(Span<byte> buffer, long offset) => f.ReadAt(buffer, offset);
            public int WriteAt(ReadOnlySpan<byte> data, long offset) => f.WriteAt(data, offset);
            public P9Attr Stat() => f.Stat();
            public void Truncate(ulong size) => f.Truncate(size);
            public void Sync() => f.Sync();
            public void Dispose() => f.Dispose();

            public void SetAttr(P9SetAttr attr)
            {
                fs.Tell("setattr", path);
                f.SetAttr(attr);
                fs.Tell("after setattr", path);
            }
        }
    }

    /// <summary>Two mounts of one host directory: A's calls can be stopped at, to let B go on.</summary>
    private sealed class TwoMounts : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("p9race").FullName;
        public readonly P9Owners Owners;
        public readonly Hooked Fs;
        public readonly P9Client A, B;
        private Task _other = Task.CompletedTask;

        public TwoMounts(int capacity = P9Owners.DefaultCapacity, Func<IP9FileSystem, IP9FileSystem>? ofB = null)
        {
            Owners = new P9Owners(capacity);
            var server = new T(Owners);
            Fs = new Hooked(new HostDirFs(_root));
            A = new P9Client(server);
            A.Attach(server.Add(Fs, false));
            IP9FileSystem b = new HostDirFs(_root);
            B = new P9Client(server);
            B.Attach(server.Add(ofB is null ? b : ofB(b), false));
        }

        public bool Remembers => Fs.Stat("/").Id.IsKnown;
        public string P(string name) => Path.Join(_root, name);

        /// <summary>
        /// When A's request is at this point, B's start, and A goes on when they are done, or after a
        /// while: B may have to wait for A.
        /// </summary>
        public void Meanwhile(string call, string path, Action<P9Client> b)
        {
            Fs.On = (c, p) =>
            {
                if (c != call || p != path) return false;
                _other = Task.Factory.StartNew(() => b(B), TaskCreationOptions.LongRunning);
                Task.WaitAny([_other], 500);
                return true;
            };
        }

        /// <summary>Waits for B's requests.</summary>
        public void Join()
        {
            Assert.Null(Fs.On);
            Assert.True(_other.Wait(TimeSpan.FromMinutes(1)), "the other mount's requests are not answered");
        }

        public (uint Uid, uint Gid) Owner(string name)
        {
            B.Walk(0, 900, name);
            var a = B.Getattr(900);
            B.Ok(T.Tclunk, 900u);
            return (a.Uid, a.Gid);
        }

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
            Directory.Delete(_root, true);
        }
    }

    private static object[] Setattr(uint fid, uint valid, uint uid, uint gid, ulong size = 0) => [fid, valid, 0u, uid, gid, size, 0UL, 0UL, 0UL, 0UL];

    private static void Create(P9Client c, string name, uint gid)
    {
        c.Walk(0, 901);
        c.Ok(T.Tlcreate, 901u, name, Msg.OExcl | Msg.ORdwr, 0x1a4u, gid);
        c.Ok(T.Tclunk, 901u);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChownWithoutRoomLeavesTheContentWhateverOthersDo(bool open)
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        File.WriteAllText(m.P("a"), "abcdef");
        File.WriteAllText(m.P("b"), "");
        m.A.Walk(0, 1, "a");
        if (open) m.A.Ok(T.Tlopen, 1u, Msg.ORdwr);
        m.B.Walk(0, 1, "b");
        bool second = false;
        // The last room is asked for while A changes the file: one of the two gets it, and A, if it is not the one, changes nothing.
        m.Meanwhile("setattr", "/a", b => second = b.Call(T.Tsetattr, Msg.Of(Setattr(1, Uid, 71, 0))).Type != T.Rlerror);
        // The time is set by name also when the size is set through the open file.
        bool first = m.A.Call(T.Tsetattr, Msg.Of(Setattr(1, Uid | Msg.SetSize | Msg.SetMTime, 70, 0))).Type != T.Rlerror;
        m.Join();
        Assert.True(first != second, $"{first} {second}");
        Assert.Equal(first ? 70u : T.DefaultOwner, m.Owner("a").Uid);
        Assert.Equal(second ? 71u : T.DefaultOwner, m.Owner("b").Uid);
        m.A.Ok(T.Tclunk, 1u);
        Assert.Equal(first ? "" : "abcdef", File.ReadAllText(m.P("a")));
    }

    [Theory]
    [InlineData(T.Tmkdir)]
    [InlineData(T.Tsymlink)]
    public void WhatIsMadeGetsTheOwnerWhateverItsNameIsNext(byte typ)
    {
        if (typ == T.Tsymlink && OperatingSystem.IsWindows()) return;
        using var m = new TwoMounts();
        if (!m.Remembers) return;
        void Make(P9Client c, uint gid)
        {
            if (typ == T.Tmkdir) c.Ok(typ, 0u, "d", 0x1edu, gid);
            else c.Ok(typ, 0u, "d", "target", gid);
        }
        m.Meanwhile(typ == T.Tmkdir ? "mkdir" : "symlink", "/d", b =>
        {
            b.Ok(T.Trenameat, 0u, "d", 0u, "saved");
            Make(b, 80);
        });
        Make(m.A, 70);
        m.Join();
        Assert.Equal((0u, 70u), m.Owner("saved"));
        Assert.Equal((0u, 80u), m.Owner("d"));
    }

    [Theory]
    [InlineData("mkdir")]
    [InlineData("symlink")]
    [InlineData("create")]
    public void WhatIsBeingMadeHasItsOwnerForEveryMount(string call)
    {
        // B finds the name before A's request is done: it is told its maker, and what it makes of that stays.
        using var m = new TwoMounts();
        if (!m.Remembers) return;
        uint first = 0;
        m.Meanwhile(call, "/a", b =>
        {
            b.Walk(0, 1, "a");
            first = b.Getattr(1).Gid;
            b.Ok(T.Tsetattr, Setattr(1, Gid, 0, 80));
        });
        switch (call)
        {
            case "mkdir": m.A.Ok(T.Tmkdir, 0u, "a", 0x1edu, 70u); break;
            case "symlink": m.A.Ok(T.Tsymlink, 0u, "a", "b", 70u); break;
            default: Create(m.A, "a", 70); break;
        }
        m.Join();
        Assert.Equal((70u, 80u), (first, m.Owner("a").Gid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangeOfTheOwnerAndMoreIsOneStep(bool open)
    {
        // The mode and the owner are both the first request's or both the second's.
        using var m = new TwoMounts();
        if (!m.Remembers) return;
        File.WriteAllText(m.P("a"), "");
        foreach (var c in (P9Client[])[m.A, m.B])
        {
            c.Walk(0, 1, "a");
            if (open) c.Ok(T.Tlopen, 1u, ORead);
        }
        object[] Change(uint mode, uint gid) => [1u, Gid | Msg.SetMode, mode, 0u, gid, 0UL, 0UL, 0UL, 0UL, 0UL];
        m.Meanwhile("after setattr", "/a", b => b.Ok(T.Tsetattr, Change(0x1ff, 80)));
        m.A.Ok(T.Tsetattr, Change(0x124, 70));
        m.Join();
        var a = m.B.Getattr(1);
        Assert.Contains((a.Mode & 0x80, a.Gid), ((uint, uint)[])[(0, 70u), (0x80, 80u)]);
    }

    [Theory]
    [InlineData("mkdir")]
    [InlineData("symlink")]
    [InlineData("create")]
    public void WhatIsBeingMadeHasItsRoom(string call)
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        File.WriteAllText(m.P("b"), "");
        m.B.Walk(0, 1, "b");
        m.Meanwhile(call, "/a", b => b.Fails(P9Errno.ENOSPC, T.Tsetattr, Setattr(1, Uid, 71, 0)));
        switch (call)
        {
            case "mkdir": m.A.Ok(T.Tmkdir, 0u, "a", 0x1edu, 70u); break;
            case "symlink": m.A.Ok(T.Tsymlink, 0u, "a", "b", 70u); break;
            default:
                m.A.Walk(0, 2);
                m.A.Ok(T.Tlcreate, 2u, "a", Msg.ORdwr, 0x1a4u, 70u);
                break;
        }
        m.Join();
        m.A.Walk(0, 3, "a");
        Assert.Equal(70u, m.A.Getattr(3).Gid);
        Assert.Equal(1, m.Owners.Count);
    }

    [Fact]
    public void TheLastOfTwoNamesRemovedAtOnceMakesRoom()
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        Create(m.A, "a", 70);
        m.A.Walk(0, 1, "a");
        m.A.Ok(T.Tlink, 0u, 1u, "alt");
        File.WriteAllText(m.P("next"), "");
        m.Meanwhile("remove", "/a", b => b.Ok(T.Tunlinkat, 0u, "alt", 0u));
        m.A.Ok(T.Tunlinkat, 0u, "a", 0u);
        m.Join();
        m.A.Walk(0, 1, "next");
        m.A.Ok(T.Tsetattr, Setattr(1, Gid, 0, 71));
        Assert.Equal(71u, m.Owner("next").Gid);
    }

    [Fact]
    public void ANameAddedWhileTheOtherIsRemovedKeepsTheOwner()
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        Create(m.A, "a", 70);
        File.WriteAllText(m.P("next"), "");
        m.B.Walk(0, 1, "a");
        bool linked = false;
        m.Meanwhile("remove", "/a", b => linked = b.Call(T.Tlink, Msg.Of(0u, 1u, "alt")).Type != T.Rlerror);
        m.A.Ok(T.Tunlinkat, 0u, "a", 0u);
        m.Join();
        m.A.Walk(0, 1, "next");
        if (!linked)
        {
            m.A.Ok(T.Tsetattr, Setattr(1, Gid, 0, 71));
            return;
        }
        m.A.Fails(P9Errno.ENOSPC, T.Tsetattr, Setattr(1, Gid, 0, 71));
        Assert.Equal(70u, m.Owner("alt").Gid);
    }

    [Theory]
    [InlineData("stat")]
    [InlineData("open")]
    public void AFileRemovedWhileItIsOpenedKeepsItsOwner(string point)
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        Create(m.A, "a", 70);
        File.WriteAllText(m.P("next"), "");
        m.A.Walk(0, 1, "a");
        m.B.Walk(0, 1, "next");
        m.Meanwhile(point, "/a", b =>
        {
            b.Ok(T.Tunlinkat, 0u, "a", 0u);
            b.Call(T.Tsetattr, Msg.Of(Setattr(1, Gid, 0, 71)));
        });
        bool opened = m.A.Call(T.Tlopen, Msg.Of(1u, ORead)).Type != T.Rlerror;
        m.Join();
        if (opened) Assert.Equal(70u, m.A.Getattr(1).Gid);
        m.A.Ok(T.Tclunk, 1u);
        // Closed, it makes room.
        m.B.Ok(T.Tsetattr, Setattr(1, Gid, 0, 72));
        Assert.Equal(72u, m.Owner("next").Gid);
    }

    [Theory]
    [InlineData(T.Tlcreate)]
    [InlineData(T.Tmkdir)]
    [InlineData(T.Tgetattr)]
    [InlineData(T.Tsetattr)]
    public void AFileRemovedWhileItsOwnerIsLookedAtMakesRoom(byte typ)
    {
        using var m = new TwoMounts(capacity: 1);
        if (!m.Remembers) return;
        File.WriteAllText(m.P("next"), "");
        m.A.Walk(0, 1);
        if (typ is T.Tgetattr or T.Tsetattr)
        {
            Create(m.A, "a", 70);
            m.A.Walk(0, 1, "a");
        }
        m.Meanwhile(typ switch { T.Tlcreate => "create", T.Tmkdir => "mkdir", _ => "stat" }, "/a", b => b.Ok(T.Tunlinkat, 0u, "a", typ == T.Tmkdir ? Msg.RemoveDir : 0u));
        object[] request = typ switch
        {
            T.Tlcreate => [1u, "a", Msg.OExcl | Msg.ORdwr, 0x1a4u, 70u],
            T.Tmkdir => [0u, "a", 0x1edu, 70u],
            T.Tgetattr => [1u, 0x7ffUL],
            _ => Setattr(1, Gid, 0, 73),
        };
        m.A.Ok(typ, request);
        m.Join();
        m.A.Ok(T.Tclunk, 1u);
        m.B.Walk(0, 1, "next");
        m.B.Ok(T.Tsetattr, Setattr(1, Gid, 0, 71));
        Assert.Equal(71u, m.Owner("next").Gid);
    }

    /// <summary>Shows the files as another volume's.</summary>
    private sealed class OtherVolume(IP9FileSystem fs) : Wrapped(fs)
    {
        public override P9Attr Stat(string path)
        {
            var a = base.Stat(path);
            a.Id = a.Id with { Dev = a.Id.Dev + 1 };
            return a;
        }
    }

    [Fact]
    public void AMountOfAnotherVolumeDoesNotWait()
    {
        using var m = new TwoMounts(ofB: fs => new OtherVolume(fs));
        if (!m.Remembers) return;
        Create(m.A, "a", 70);
        bool done = false;
        m.Fs.On = (call, path) =>
        {
            if (call != "remove") return false;
            // A's removal takes as long as this does.
            done = Task.Factory.StartNew(() =>
            {
                m.B.Ok(T.Tmkdir, 0u, "d", 0x1edu, 71u);
                m.B.Ok(T.Trenameat, 0u, "d", 0u, "e");
                m.B.Ok(T.Tunlinkat, 0u, "e", Msg.RemoveDir);
            }, TaskCreationOptions.LongRunning).Wait(TimeSpan.FromMinutes(1));
            return true;
        };
        m.A.Ok(T.Tunlinkat, 0u, "a", 0u);
        Assert.True(done);
    }

    [Fact]
    public void ManyMountsAtOnceLeaveEachFileItsOwner()
    {
        // Each file says in its content, each link in its target, which group it was made for, and no
        // request gives it to another one. Names are few, so the mounts are in each other's way.
        string root = Directory.CreateTempSubdirectory("p9race").FullName;
        try
        {
            if (!new HostDirFs(root).Stat("/").Id.IsKnown) return;
            var owners = new P9Owners();
            var server = new T(owners);
            const int Mounts = 6, Names = 5;
            var exports = Enumerable.Range(0, Mounts).Select(_ => server.Add(new HostDirFs(root), false)).ToArray();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var threads = exports.Select((e, t) => new Thread(() =>
            {
                try
                {
                    using var c = new P9Client(server);
                    c.Attach(e);
                    var random = new Random(t);
                    bool Did(byte typ, params object[] fields) => c.Call(typ, Msg.Of(fields)).Type != T.Rlerror;
                    for (int i = 0; i < 1500; i++)
                    {
                        string name = "n" + random.Next(Names), other = "n" + random.Next(Names);
                        uint gid = (uint)(2000 + t * 10000 + i);
                        switch (random.Next(7))
                        {
                            case 0 or 1:
                                // Its content is there before its name is: it is made under a name of the thread's own.
                                c.Walk(0, 1);
                                c.Ok(T.Tlcreate, 1u, "own" + t, Msg.OExcl | Msg.ORdwr, 0x1a4u, gid);
                                c.Ok(T.Twrite, 1u, 0UL, 5u, Encoding.ASCII.GetBytes(gid.ToString("D5")));
                                Did(T.Trenameat, 0u, "own" + t, 0u, name);
                                c.Ok(T.Tclunk, 1u);
                                Did(T.Tunlinkat, 0u, "own" + t, 0u);
                                break;
                            case 2:
                                if (!OperatingSystem.IsWindows()) Did(T.Tsymlink, 0u, name, gid.ToString("D5"), gid);
                                break;
                            case 3:
                                Did(T.Tunlinkat, 0u, name, 0u);
                                break;
                            case 4:
                                Did(T.Trenameat, 0u, name, 0u, other);
                                break;
                            case 5:
                                if (!Did(T.Twalk, 0u, 2u, (ushort)1, name)) break;
                                Did(T.Tlink, 0u, 2u, other);
                                Did(T.Tclunk, 2u);
                                break;
                            case 6:
                                if (!Did(T.Twalk, 0u, 2u, (ushort)1, name)) break;
                                // A link is not opened: there is nothing to read then.
                                if (Did(T.Tlopen, 2u, ORead) && c.Call(T.Tread, Msg.Of(2u, 0UL, 5u)) is { Type: T.Tread + 1 } read)
                                {
                                    string said = Encoding.ASCII.GetString(read.Body.AsSpan(4));
                                    uint owner = c.Getattr(2).Gid;
                                    if (said != owner.ToString("D5")) errors.Enqueue($"{name}: made for {said}, is {owner}'s");
                                }
                                Did(T.Tclunk, 2u);
                                break;
                        }
                    }
                }
                catch (Exception e2)
                {
                    errors.Enqueue(e2.ToString());
                }
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
            Assert.Empty(errors);

            var fs = new HostDirFs(root);
            var left = new HashSet<P9FileId>();
            foreach (var n in fs.ReadDir("/"))
            {
                var a = fs.Stat("/" + n.Name);
                left.Add(a.Id);
                string said = a.Type == P9FileType.Symlink ? fs.Readlink("/" + n.Name) : File.ReadAllText(Path.Join(root, n.Name));
                Assert.Equal(said, owners.Of(a.Id, byName: true).Gid.ToString("D5"));
            }
            // The table holds them, and the removed ones that are forgotten when the room is needed.
            Assert.Equal(left.Count, owners.Count - owners.GoneCount);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
