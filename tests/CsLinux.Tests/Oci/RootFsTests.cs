using System.Formats.Tar;
using CsLinux.Oci;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's internal/rootfs/rootfs_test.go.</summary>
public sealed class RootFsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rootfs-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>One file of a layer: its header, and for a regular file its content.</summary>
    internal readonly record struct Entry(Func<TarEntry> Make);

    internal static Entry Dir(string name) => new(() => new PaxTarEntry(TarEntryType.Directory, name) { Mode = (UnixFileMode)0x1ED });

    internal static Entry File(string name, string content) => new(() => new PaxTarEntry(TarEntryType.RegularFile, name)
    {
        Mode = (UnixFileMode)0x1A4,
        DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
    });

    internal static Entry Symlink(string name, string target) => new(() => new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target, Mode = (UnixFileMode)0x1FF });

    internal static Entry Hardlink(string name, string target) => new(() => new PaxTarEntry(TarEntryType.HardLink, name) { LinkName = target });

    internal static Entry Of(Func<TarEntry> make) => new(make);

    /// <summary>The archive of entries, in their order.</summary>
    internal static MemoryStream Layer(params Entry[] entries)
    {
        var buf = new MemoryStream();
        using (var w = new TarWriter(buf, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var e in entries) w.WriteEntry(e.Make());
        buf.Position = 0;
        return buf;
    }

    private RootFsTree NewTree()
    {
        var file = System.IO.File.OpenHandle(Path.Combine(_dir, $"image-{_open.Count}.erofs"), FileMode.Create, FileAccess.ReadWrite);
        _open.Add(file);
        var tree = new RootFsTree(file);
        _open.Add(tree);
        return tree;
    }

    /// <summary>The file a path of the tree names, without following links; null when there is none.</summary>
    private static ErofsNode? Node(RootFsTree tree, string path)
    {
        ErofsNode? n = tree.Root;
        foreach (var name in path.Trim('/').Split('/'))
        {
            if (name == "") continue;
            if (n is not { IsDirectory: true }) return null;
            if (!n.Entries!.TryGetValue(name, out n)) return null;
        }
        return n;
    }

    // Symbolic links on the path of an entry are followed inside the tree, as a program that
    // unpacks the layer in the root would follow them: a relative target from the link's
    // directory, an absolute one from the root, ".." up the directories walked, never above
    // the root.
    [Fact]
    public void EntriesFollowLinksOnTheirPathInsideTheTree()
    {
        var tree = NewTree();
        tree.Apply(Layer(
            Dir("usr/"), Dir("usr/lib/"), Dir("usr/share/"),
            Symlink("lib", "usr/lib"),
            Symlink("usr/docs", "/usr/share"),
            Symlink("usr/lib/sibling", "../share"),
            Symlink("escape", "../../.."),
            File("lib/libc.so", "libc"),
            File("usr/docs/readme", "readme"),
            File("usr/lib/sibling/note", "note"),
            File("escape/top", "top")));
        var want = new Dictionary<string, string>
        {
            ["usr/lib/libc.so"] = "4 bytes",
            ["usr/share/readme"] = "6 bytes",
            ["usr/share/note"] = "4 bytes",
            ["top"] = "3 bytes",
            ["lib"] = "link",
            ["usr/docs"] = "link",
            ["usr/lib/sibling"] = "link",
            ["escape"] = "link",
            ["usr/share"] = "directory",
            ["usr/lib"] = "directory",
            ["lib/libc.so"] = "missing",
            ["escape/top"] = "missing",
        };
        foreach (var (path, expected) in want)
        {
            var n = Node(tree, path);
            string got = n switch
            {
                null => "missing",
                { IsDirectory: true } => "directory",
                _ when (n.Mode & Erofs.ModeType) == Erofs.ModeSymlink => "link",
                _ when (n.Mode & Erofs.ModeType) == Erofs.ModeRegular => $"{n.Content.Size} bytes",
                _ => "other",
            };
            Assert.True(got == expected, $"{path} is {got}, want {expected}");
        }
    }

    // Links that lead into each other end the layer with an error instead of an endless walk,
    // both on an entry's path and on the target of a hard link.
    [Theory]
    [InlineData("an entry under the loop")]
    [InlineData("a hard link into the loop")]
    [InlineData("a link through itself only")]
    public void LinkLoopsAreRefused(string name)
    {
        var last = name switch
        {
            "an entry under the loop" => File("a/file", "x"),
            "a hard link into the loop" => Hardlink("other", "a/file"),
            _ => File("self/file", "x"),
        };
        var tree = NewTree();
        var e = Assert.Throws<InvalidDataException>(() => tree.Apply(Layer(Symlink("a", "b"), Symlink("b", "/a"), Symlink("self", "./self"), last)));
        Assert.Contains("too many symbolic links", e.Message);
    }

    // An entry for the root itself gives the root the entry's owner and mode; one that is not a
    // directory leaves the root as it is.
    // A V7 header whose type says a device: V7 has no device numbers, so the device is 0, 0, as
    // Go's archive/tar reads it (it ended the conversion with an InvalidCastException; found by
    // tests/CsLinux.Fuzz).
    [Fact]
    public void V7DeviceEntryIsADeviceWithoutNumbers()
    {
        var buf = new MemoryStream();
        using (var w = new TarWriter(buf, TarEntryFormat.V7, leaveOpen: true))
            w.WriteEntry(new V7TarEntry(TarEntryType.V7RegularFile, "dev/null") { Mode = (UnixFileMode)0x1B6, DataStream = new MemoryStream() });
        var tar = buf.ToArray();
        // The type flag at 156, then the header's checksum again (8 bytes at 148, as spaces while summed).
        tar[156] = (byte)'3';
        tar.AsSpan(148, 8).Fill((byte)' ');
        int sum = 0;
        for (int i = 0; i < 512; i++) sum += tar[i];
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, 148);
        var tree = NewTree();
        tree.Apply(new MemoryStream(tar));
        var n = Node(tree, "dev/null");
        Assert.NotNull(n);
        Assert.Equal(Erofs.ModeCharacter, n!.Mode & Erofs.ModeType);
        Assert.Equal((0u, 0u), (n.Major, n.Minor));
    }

    [Fact]
    public void RootEntryGivesTheRootItsMetadata()
    {
        var tree = NewTree();
        tree.Apply(Layer(
            Of(() => new PaxTarEntry(TarEntryType.Directory, "./") { Mode = (UnixFileMode)0x1C0, Uid = 5, Gid = 6 }),
            Symlink(".", "elsewhere")));
        Assert.Equal(Erofs.ModeDirectory | 0x1C0, tree.Root.Mode);
        Assert.Equal((5u, 6u), (tree.Root.Uid, tree.Root.Gid));
        Assert.Empty(tree.Root.Entries!);
    }

    // A hard link is another name of a file the archive has already: the same node, under both
    // names.
    [Fact]
    public void HardLinkNamesTheSameFile()
    {
        var tree = NewTree();
        tree.Apply(Layer(File("bin/busybox", "box"), Hardlink("bin/sh", "/bin/busybox")));
        var first = Node(tree, "bin/busybox");
        Assert.NotNull(first);
        Assert.Same(first, Node(tree, "bin/sh"));
    }

    // A hard link must name a file the archive has, inside the root: not the root, not a
    // directory, not a missing file.
    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("/")]
    [InlineData("etc")]
    [InlineData("etc/missing")]
    public void HardLinkToNoFileIsRefused(string target)
    {
        var tree = NewTree();
        Assert.Throws<InvalidDataException>(() => tree.Apply(Layer(Dir("etc/"), Hardlink("x", target))));
        Assert.Null(Node(tree, "x"));
    }

    // An entry whose path climbs out of the root is refused.
    [Fact]
    public void PathOutOfTheRootIsRefused()
    {
        var tree = NewTree();
        var e = Assert.Throws<InvalidDataException>(() => tree.Apply(Layer(File("etc/../../passwd", "x"))));
        Assert.Contains("leaves the root", e.Message);
    }

    // Device files keep their numbers, and a FIFO is a FIFO.
    [Fact]
    public void DevicesAndFifosKeepTheirKind()
    {
        var tree = NewTree();
        tree.Apply(Layer(
            Of(() => new PaxTarEntry(TarEntryType.CharacterDevice, "dev/null") { Mode = (UnixFileMode)0x1B6, DeviceMajor = 1, DeviceMinor = 3 }),
            Of(() => new PaxTarEntry(TarEntryType.BlockDevice, "dev/vda") { Mode = (UnixFileMode)0x1B0, DeviceMajor = 254, DeviceMinor = 0 }),
            Of(() => new PaxTarEntry(TarEntryType.Fifo, "run/fifo") { Mode = (UnixFileMode)0x180 })));
        foreach (var (path, mode, major, minor) in new[]
        {
            ("dev/null", Erofs.ModeCharacter | 0x1B6, 1u, 3u),
            ("dev/vda", Erofs.ModeBlock | 0x1B0, 254u, 0u),
            ("run/fifo", Erofs.ModeFifo | 0x180, 0u, 0u),
        })
        {
            var n = Node(tree, path);
            Assert.True(n is not null, $"{path} is missing");
            Assert.Equal((mode, major, minor), (n.Mode, n.Major, n.Minor));
        }
    }

    // A global extended header holds no file: it is passed over. An entry of a type a root file
    // system cannot hold fails the layer.
    [Fact]
    public void EntriesThatAreNoFiles()
    {
        var tree = NewTree();
        tree.Apply(Layer(
            Of(() => new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "built" })),
            File("etc/hostname", "box")));
        Assert.NotNull(Node(tree, "etc/hostname"));

        tree = NewTree();
        // System.Formats.Tar writes no contiguous files, so the type of a regular file's header
        // is changed to '7' and its checksum made again.
        var contiguous = Layer(Of(() => new UstarTarEntry(TarEntryType.RegularFile, "contiguous") { Mode = (UnixFileMode)0x1A4 })).ToArray();
        contiguous[156] = (byte)'7';
        contiguous.AsSpan(148, 8).Fill((byte)' ');
        int sum = 0;
        foreach (var b in contiguous.AsSpan(0, 512)) sum += b;
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(contiguous, 148);
        var e = Assert.Throws<InvalidDataException>(() => tree.Apply(new MemoryStream(contiguous)));
        Assert.Contains("a type a tree does not take", e.Message);
    }

    // A layer that is not a well-formed archive fails, whether its header is damaged or a file's
    // content ends early.
    [Fact]
    public void MalformedLayerIsRefused()
    {
        var damaged = Layer(File("etc/hostname", "box")).ToArray();
        damaged[0] ^= 0xFF; // the name, which the header's checksum covers
        Assert.ThrowsAny<Exception>(() => NewTree().Apply(new MemoryStream(damaged)));

        var whole = Layer(Of(() => new UstarTarEntry(TarEntryType.RegularFile, "big")
        {
            DataStream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(new string('x', 3000))),
        })).ToArray();
        Assert.ThrowsAny<Exception>(() => NewTree().Apply(new MemoryStream(whole[..(512 + 1000)])));
    }

    // An opaque mark empties a directory of what the layers below put there, down through the
    // directories the current layer lists too, and spares what the current layer put there.
    [Fact]
    public void OpaqueMarkSparesTheCurrentLayer()
    {
        var tree = NewTree();
        tree.Apply(Layer(File("etc/old", "1"), File("etc/sub/old", "1"), File("etc/sub/kept", "1")));
        tree.Apply(Layer(Dir("etc/sub/"), File("etc/sub/new", "2"), File("etc/.wh..wh..opq", "")));
        foreach (var (path, present) in new[]
        {
            ("etc/old", false), ("etc/sub/old", false), ("etc/sub/kept", false),
            ("etc/sub", true), ("etc/sub/new", true),
        })
            Assert.True((Node(tree, path) is not null) == present, $"{path} present: {!present}, want {present}");
    }
}

/// <summary>Tests that change the process's environment, run alone.</summary>
[CollectionDefinition(nameof(EnvironmentChanges), DisableParallelization = true)]
public sealed class EnvironmentChanges;

[Collection(nameof(EnvironmentChanges))]
public sealed class RootFsTempTests
{
    // A tree cannot start where no temporary file can be made for the content of its small
    // files.
    [Fact]
    public void NewFailsWithoutRoomForItsFiles()
    {
        string base_ = Directory.CreateTempSubdirectory("rootfs-").FullName;
        var names = new[] { "TMPDIR", "TMP", "TEMP" };
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, Path.Combine(base_, "missing"));
            using var out_ = System.IO.File.OpenHandle(Path.Combine(base_, "image.erofs"), FileMode.Create, FileAccess.ReadWrite);
            Assert.ThrowsAny<IOException>(() => new RootFsTree(out_).Dispose());
        }
        finally
        {
            for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]);
            Directory.Delete(base_, recursive: true);
        }
    }
}
