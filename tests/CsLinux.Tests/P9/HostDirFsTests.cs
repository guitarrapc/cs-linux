using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace CsLinux.Tests.P9;

/// <summary>A host directory as the guest's file system (go-linux internal/hostfs hostfs_test.go, dir_test.go, dir_unix_test.go, times_test.go).</summary>
public sealed class HostDirFsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hostfs").FullName;
    private static readonly bool s_unix = !OperatingSystem.IsWindows();

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // A test may leave a read-only file (a 0o444 mode); Windows refuses to delete one, so the
        // read-only bit is cleared across the tree before the recursive delete.
        if (OperatingSystem.IsWindows())
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                var a = File.GetAttributes(f);
                if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
            }
        Directory.Delete(_root, true);
    }

    private string P(string name) => Path.Join(_root, name);

    private void WriteHostFile(string name, string data, int perm = 0x1a4)
    {
        File.WriteAllText(P(name), data);
        if (s_unix) File.SetUnixFileMode(P(name), (UnixFileMode)perm);
    }

    private HostDirFs Dir() => new(_root);

    private static P9Errno Errno(Action a)
    {
        try
        {
            a();
        }
        catch (Exception e)
        {
            return P9Errors.Of(e);
        }
        return P9Errno.None;
    }

    private static P9Errno Errno(Func<IDisposable> open) => Errno(() => open().Dispose());

    [Fact]
    public void NeverLeavesItsDirectory()
    {
        string outside = _root;
        File.WriteAllText(Path.Join(outside, "secret"), "secret");
        string root = Path.Join(outside, "root");
        Directory.CreateDirectory(root);
        File.CreateSymbolicLink(Path.Join(root, "out"), outside);
        File.CreateSymbolicLink(Path.Join(root, "file"), Path.Join(outside, "secret"));
        var dir = new HostDirFs(root);
        // The links are seen as links, and nothing goes through them.
        Assert.Equal(P9FileType.Symlink, dir.Stat("/out").Type);
        Assert.Equal(Path.Join(outside, "secret").Replace('\\', '/'), dir.Readlink("/file"));
        foreach (var path in new[] { "/out/secret", "/file", "/../secret" })
            Assert.NotEqual(P9Errno.None, Errno(() => dir.Open(path, new P9OpenFlags(true, false, false, false))));
        Assert.NotEqual(P9Errno.None, Errno(() => dir.Stat("/out/secret")));
        Assert.NotEqual(P9Errno.None, Errno(() => dir.Create("/out/planted", 0x1a4)));
        Assert.NotEqual(P9Errno.None, Errno(() => dir.Rename("/file", "/out/moved")));
        Assert.False(File.Exists(Path.Join(outside, "planted")));
        Assert.Equal("secret", File.ReadAllText(Path.Join(outside, "secret")));
    }

    [Fact]
    public void OpensOnlyRegularFiles()
    {
        Directory.CreateDirectory(P("sub"));
        var dir = Dir();
        Assert.Equal(P9Errno.EISDIR, Errno(() => dir.Open("/sub", new P9OpenFlags(true, false, false, false))));
        Assert.Equal(P9Errno.EISDIR, Errno(() => dir.Remove("/sub", false)));
        using var f = dir.Create("/file", 0x1a4);
        Assert.Equal(P9Errno.ENOTDIR, Errno(() => dir.Remove("/file", true)));
        if (!s_unix) return; // Windows does not remove the name of an open file
        // An open file outlives its name.
        dir.Remove("/file", false);
        f.WriteAt("still here"u8, 0);
        Assert.Equal(10UL, f.Stat().Size);
    }

    [Fact]
    public void OpenOfNoDirectory()
    {
        Assert.Throws<DirectoryNotFoundException>(() => new HostDirFs(P("missing")));
        WriteHostFile("file", "x");
        Assert.ThrowsAny<IOException>(() => new HostDirFs(P("file")));
    }

    /// <summary>The attributes of a host file, a directory and a link: the host's permission bits without the set-id bits, size and modification time.</summary>
    [Fact]
    public void Stat()
    {
        WriteHostFile("file", "hello", 0x9ed); // 0o4755
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(P("file"), mtime);
        Directory.CreateDirectory(P("sub"));
        if (s_unix) File.SetUnixFileMode(P("sub"), (UnixFileMode)0x1e8);
        File.CreateSymbolicLink(P("link"), "file");
        var dir = Dir();
        var a = dir.Stat("/file");
        Assert.Equal((P9FileType.File, 5UL, mtime), (a.Type, a.Size, a.MTime));
        if (s_unix) Assert.Equal(0x1edu, a.Mode);
        a = dir.Stat("/sub");
        Assert.Equal(P9FileType.Dir, a.Type);
        if (s_unix) Assert.Equal(0x1e8u, a.Mode);
        a = dir.Stat("/link");
        Assert.Equal((P9FileType.Symlink, 4UL), (a.Type, a.Size));
        Assert.Equal(P9FileType.Dir, dir.Stat("/").Type);
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.Stat("/missing")));
    }

    /// <summary>A file's identity is the host's: its inode and device, the same for its hard link, and in its directory's listing.</summary>
    [Fact]
    public void StatHasTheHostsIdentity()
    {
        if (!s_unix) return;
        WriteHostFile("file", "x");
        var dir = Dir();
        dir.Link("/file", "/hard");
        var a = dir.Stat("/file");
        Assert.NotEqual(0UL, a.Ino);
        Assert.Equal((a.Ino, a.Dev), (dir.Stat("/hard").Ino, dir.Stat("/hard").Dev));
        var e = dir.ReadDir("/").Single(e => e.Name == "file");
        Assert.Equal((a.Ino, a.Dev), (e.Ino, e.Dev));
        using var f = dir.Open("/file", new P9OpenFlags(true, false, false, false));
        Assert.Equal((a.Ino, a.Dev), (f.Stat().Ino, f.Stat().Dev));
    }

    /// <summary>go-linux's TestDirStat and TestDirChanges check the host's link counts too.</summary>
    [Fact(Skip = "HostDirFs reports no link counts (System.IO exposes none); go-linux's hostfs does")]
    public void StatHasTheHostsLinkCount()
    {
        WriteHostFile("file", "x");
        var dir = Dir();
        Assert.Equal(1UL, dir.Stat("/file").Nlink);
        dir.Link("/file", "/hard");
        Assert.Equal(2UL, dir.Stat("/file").Nlink);
    }

    [Fact]
    public void ReadDir()
    {
        WriteHostFile("file", "x");
        Directory.CreateDirectory(P("sub"));
        File.CreateSymbolicLink(P("link"), "file");
        var dir = Dir();
        var list = dir.ReadDir("/").OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => (e.Name, e.Type)).ToList();
        Assert.Equal([("file", P9FileType.File), ("link", P9FileType.Symlink), ("sub", P9FileType.Dir)], list);
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.ReadDir("/missing")));
        Assert.NotEqual(P9Errno.None, Errno(() => dir.ReadDir("/file")));
    }

    /// <summary>A file opens for reading, writing or both, optionally cut to nothing first, and each open does only what it was opened for.</summary>
    [Fact]
    public void OpenFlags()
    {
        WriteHostFile("f", "hello");
        var dir = Dir();
        var buf = new byte[5];
        using (var r = dir.Open("/f", new P9OpenFlags(true, false, false, false)))
        {
            Assert.Equal(5, r.ReadAt(buf, 0));
            Assert.Equal("hello", Encoding.ASCII.GetString(buf));
            Assert.NotEqual(P9Errno.None, Errno(() => r.WriteAt("x"u8, 0)));
        }
        using (var w = dir.Open("/f", new P9OpenFlags(false, true, false, false)))
        {
            w.WriteAt("J"u8, 0);
            Assert.NotEqual(P9Errno.None, Errno(() => w.ReadAt(buf, 0)));
        }
        Assert.Equal("Jello", File.ReadAllText(P("f")));
        using (var rw = dir.Open("/f", new P9OpenFlags(true, true, true, false)))
        {
            Assert.Equal(0UL, rw.Stat().Size);
            rw.WriteAt("new"u8, 0);
            Assert.Equal(3, rw.ReadAt(buf, 0));
            Assert.Equal("new", Encoding.ASCII.GetString(buf, 0, 3));
        }
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.Open("/missing", new P9OpenFlags(true, false, false, false))));
    }

    /// <summary>A read-only file can still be unlinked, as unlink in a writable directory can on Linux.</summary>
    [Fact]
    public void RemoveOfAReadOnlyFile()
    {
        WriteHostFile("f", "data");
        var dir = Dir();
        dir.SetAttr("/f", new P9SetAttr(0x124, null, null, null)); // 0o444, read-only
        dir.Remove("/f", false);
        Assert.False(File.Exists(P("f")));
    }

    /// <summary>An open host file: its size changes, its content reaches the host, and it is gone once closed.</summary>
    [Fact]
    public void FileOps()
    {
        var dir = Dir();
        var f = dir.Create("/f", 0x180);
        if (s_unix) Assert.Equal(0x180u, dir.Stat("/f").Mode);
        f.WriteAt("0123456789"u8, 0);
        f.Truncate(4);
        f.Sync();
        var a = f.Stat();
        Assert.Equal((4UL, P9FileType.File), (a.Size, a.Type));
        f.Dispose();
        Assert.Equal("0123", File.ReadAllText(P("f")));
        Assert.ThrowsAny<Exception>(() => f.Stat());
        Assert.Equal(P9Errno.EEXIST, Errno(() => dir.Create("/f", 0x180)));
    }

    /// <summary>Changes of names: directories, links, hard links, renames and removals, each as the host makes it.</summary>
    [Fact]
    public void Changes()
    {
        WriteHostFile("f", "data");
        var dir = Dir();
        dir.Mkdir("/d", 0x1c0);
        var a = dir.Stat("/d");
        Assert.Equal(P9FileType.Dir, a.Type);
        if (s_unix) Assert.Equal(0x1c0u, a.Mode);
        Assert.Equal(P9Errno.EEXIST, Errno(() => dir.Mkdir("/d", 0x1c0)));
        dir.Symlink("/l", "d/../f");
        Assert.Equal("d/../f", dir.Readlink("/l"));
        Assert.NotEqual(P9Errno.None, Errno(() => dir.Readlink("/f")));
        if (OperatingSystem.IsLinux())
        {
            // The guest could not name a target that is not UTF-8.
            Assert.Equal(0, SymlinkBytes([0xff, 0xfe], P("bad")));
            Assert.Equal(P9Errno.EILSEQ, Errno(() => dir.Readlink("/bad")));
        }
        dir.Link("/f", "/d/hard");
        Assert.Equal("data", File.ReadAllText(P("d/hard")));
        dir.Rename("/d/hard", "/moved");
        Assert.Equal("data", File.ReadAllText(P("moved")));
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.Rename("/missing", "/other")));
        dir.Remove("/d", true);
        dir.Remove("/moved", false);
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.Remove("/moved", false)));
        Assert.False(File.Exists(P("moved")));
    }

    /// <summary>A directory renames like a file, in place and across directories (Windows needs the
    /// POSIX-semantics rename for a directory source, so this guards that backend).</summary>
    [Fact]
    public void RenamesADirectory()
    {
        var dir = Dir();
        dir.Mkdir("/a", 0x1c0);
        WriteHostFile("a/inner", "x");
        // In place, same parent.
        dir.Rename("/a", "/b");
        Assert.Equal(P9FileType.Dir, dir.Stat("/b").Type);
        Assert.Equal("x", File.ReadAllText(P("b/inner")));
        Assert.False(Directory.Exists(P("a")));
        // Across directories.
        dir.Mkdir("/sub", 0x1c0);
        dir.Rename("/b", "/sub/c");
        Assert.Equal(P9FileType.Dir, dir.Stat("/sub/c").Type);
        Assert.Equal("x", File.ReadAllText(P("sub/c/inner")));
        Assert.False(Directory.Exists(P("b")));
    }

    [DllImport("libc", EntryPoint = "symlink", SetLastError = true)]
    private static extern int SymlinkBytes(byte[] target, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    /// <summary>Changes of a file's size, mode and times, and that a link takes none of them for its target.</summary>
    [Fact]
    public void SetAttr()
    {
        WriteHostFile("f", "0123456789");
        File.CreateSymbolicLink(P("link"), "f");
        Directory.CreateDirectory(P("d"));
        var dir = Dir();
        var atime = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var mtime = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc);
        dir.SetAttr("/f", new P9SetAttr(0x180, 3, atime, mtime));
        Assert.Equal(3, new FileInfo(P("f")).Length);
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(P("f")));
        if (s_unix) Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(P("f")));
        // A change of the access time alone leaves the modification time.
        dir.SetAttr("/f", new P9SetAttr(null, null, new DateTime(2003, 3, 3, 0, 0, 0, DateTimeKind.Utc), null));
        Assert.Equal(mtime, dir.Stat("/f").MTime);
        // A change of the mode alone leaves the times.
        dir.SetAttr("/f", new P9SetAttr(0x180, null, null, null));
        Assert.Equal(mtime, dir.Stat("/f").MTime);
        // The link's target keeps its mode; a link has no size to set.
        dir.SetAttr("/link", new P9SetAttr(0x1a0, null, null, null));
        if (s_unix) Assert.Equal(0x180u, dir.Stat("/f").Mode);
        Assert.Equal(P9Errno.EINVAL, Errno(() => dir.SetAttr("/link", new P9SetAttr(null, 3, null, null))));
        Assert.Equal(P9Errno.EISDIR, Errno(() => dir.SetAttr("/d", new P9SetAttr(null, 3, null, null))));
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.SetAttr("/missing", new P9SetAttr(0x180, null, null, null))));
    }

    /// <summary>Mode and size in one change apply in an order that lets both succeed: write permission given before the truncation, taken after it.</summary>
    [Fact]
    public void SetAttrModeAndSize()
    {
        var dir = Dir();
        WriteHostFile("ro", "hello", 0x124); // 0o444
        dir.SetAttr("/ro", new P9SetAttr(0x1a4, 0, null, null));
        Assert.Equal(0, new FileInfo(P("ro")).Length);
        if (s_unix) Assert.Equal((UnixFileMode)0x1a4, File.GetUnixFileMode(P("ro")));
        WriteHostFile("rw", "hello");
        dir.SetAttr("/rw", new P9SetAttr(0x124, 0, null, null));
        Assert.Equal(0, new FileInfo(P("rw")).Length);
        if (s_unix) Assert.Equal((UnixFileMode)0x124, File.GetUnixFileMode(P("rw")));
    }

    /// <summary>An open of a name that is a symbolic link refuses, as one with O_NOFOLLOW does, before it acts.</summary>
    [Fact]
    public void OpensNoLinkAtTheEnd()
    {
        WriteHostFile("f", "x");
        File.CreateSymbolicLink(P("l"), "f");
        var dir = Dir();
        Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Open("/l", new P9OpenFlags(true, false, false, false))));
        Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Open("/l", new P9OpenFlags(false, true, true, false))));
        Assert.Equal("x", File.ReadAllText(P("f")));
        dir.Open("/f", new P9OpenFlags(true, false, false, false)).Dispose();
    }

    /// <summary>A FIFO is not opened as a file, and trying does not wait for its other end.</summary>
    [Fact]
    public void RefusesAFifoWithoutBlocking()
    {
        if (!s_unix) return;
        Assert.Equal(0, Mkfifo(P("fifo"), 0x1a4));
        var dir = Dir();
        var open = Task.Run(() => Errno(() => dir.Open("/fifo", new P9OpenFlags(true, false, false, false))));
        Assert.True(open.Wait(TimeSpan.FromSeconds(30)), "the open of a FIFO waits for its other end");
        Assert.Equal(P9Errno.EPERM, open.Result);
        var write = Task.Run(() => Errno(() => dir.Open("/fifo", new P9OpenFlags(false, true, false, false))));
        Assert.True(write.Wait(TimeSpan.FromSeconds(30)), "the open of a FIFO for writing waits for its other end");
        Assert.NotEqual(P9Errno.None, write.Result);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    /// <summary>The space of the host file system the directory is on, and a failure once the directory is gone.</summary>
    [Fact]
    public void StatFs()
    {
        var dir = Dir();
        var got = dir.StatFs();
        var drive = new DriveInfo(_root);
        Assert.True(got.BlockSize > 0 && got.Blocks > 0, $"{got}");
        Assert.True(got.BlocksAvailable <= got.BlocksFree && got.BlocksFree <= got.Blocks, $"free blocks out of order: {got}");
        Assert.InRange((long)(got.Blocks * got.BlockSize), drive.TotalSize / 2, drive.TotalSize * 2);
        Directory.Delete(_root);
        Assert.Equal(P9Errno.ENOENT, Errno(() => dir.StatFs()));
    }

    /// <summary>A change of one of a file's times leaves the other (touch -m, touch -a).</summary>
    [Fact]
    public void ChangesOneTimeOnly()
    {
        WriteHostFile("f", "x");
        var dir = Dir();
        var atime = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var mtime = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc);
        dir.SetAttr("/f", new P9SetAttr(null, null, atime, mtime));
        var laterM = new DateTime(2003, 3, 3, 0, 0, 0, DateTimeKind.Utc);
        dir.SetAttr("/f", new P9SetAttr(null, null, null, laterM));
        Assert.Equal((atime, laterM), (File.GetLastAccessTimeUtc(P("f")), File.GetLastWriteTimeUtc(P("f"))));
        var laterA = new DateTime(2004, 4, 4, 0, 0, 0, DateTimeKind.Utc);
        dir.SetAttr("/f", new P9SetAttr(null, null, laterA, null));
        Assert.Equal((laterA, laterM), (File.GetLastAccessTimeUtc(P("f")), File.GetLastWriteTimeUtc(P("f"))));
    }

    /// <summary>
    /// A directory component that is a symbolic link out of the share is never followed, so no
    /// operation reaches outside through it, however the names change under the guest.
    /// </summary>
    [Fact]
    public void NoOperationFollowsALinkedComponentOutOfTheShare()
    {
        if (!s_unix) return;
        string outside = Directory.CreateTempSubdirectory("hostfs-out").FullName;
        try
        {
            File.WriteAllText(Path.Join(outside, "victim"), "secret");
            WriteHostFile("src", "payload");
            var dir = Dir();
            // A static link where a directory component is: every operation through it refuses.
            Directory.CreateSymbolicLink(P("d"), outside);
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Stat("/d/victim")));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.ReadDir("/d/sub")));  // the link is an intermediate component
            Assert.Equal(P9Errno.ENOTDIR, Errno(() => dir.ReadDir("/d")));    // reading the link itself is not a directory
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Open("/d/victim", new P9OpenFlags(true, false, false, false))));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Rename("/src", "/d/pwned")));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Mkdir("/d/pwned", 0x1ff)));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Symlink("/d/pwned", "x")));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.Remove("/d/victim", false)));
            Assert.Equal(P9Errno.ELOOP, Errno(() => dir.SetAttr("/d/victim", new P9SetAttr(0, null, null, null))));
            Assert.Equal(new[] { "victim" }, Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
            Assert.Equal("payload", File.ReadAllText(P("src")));
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    /// <summary>
    /// Racing a second mount cannot win the swap between the check of a path and the operation:
    /// a component flipped to a link out of the share while renames run never leads one out. On the
    /// path-based walk this escaped in tens of thousands of rounds; the openat walk closes it.
    /// </summary>
    [Fact]
    public void ARacedComponentSwapNeverLeadsOutOfTheShare()
    {
        if (!OperatingSystem.IsLinux()) return;
        string outside = Directory.CreateTempSubdirectory("hostfs-race").FullName;
        try
        {
            string dpath = P("d");
            var dir = Dir();
            using var stop = new ManualResetEventSlim();
            var swapper = new Thread(() =>
            {
                while (!stop.IsSet)
                {
                    try { if (Directory.Exists(dpath) && new DirectoryInfo(dpath).LinkTarget is null) Directory.Delete(dpath, true); } catch { }
                    try { Directory.CreateDirectory(dpath); } catch { }
                    Thread.Yield();
                    try { if (new DirectoryInfo(dpath).LinkTarget is null) Directory.Delete(dpath, true); } catch { }
                    try { Directory.CreateSymbolicLink(dpath, outside); } catch { }
                    Thread.Yield();
                    try { if (new FileInfo(dpath).LinkTarget is not null) File.Delete(dpath); } catch { }
                }
            }) { IsBackground = true };
            swapper.Start();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            for (int i = 0; i < 300_000 && DateTime.UtcNow < deadline; i++)
            {
                if (!File.Exists(P("src"))) { try { File.WriteAllText(P("src"), "payload"); } catch { } }
                try { dir.Rename("/src", "/d/pwned"); } catch { }
                Assert.False(File.Exists(Path.Join(outside, "pwned")), "a raced component swap led a rename out of the share");
            }
            stop.Set();
            swapper.Join(TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { if (new FileInfo(P("d")).LinkTarget is not null) File.Delete(P("d")); } catch { }
            Directory.Delete(outside, true);
        }
    }
}
