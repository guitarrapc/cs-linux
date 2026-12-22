using System.Security.Cryptography;
using System.Text;
using CsLinux.Oci;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's internal/erofs/builder_errors_test.go and erofs_test.go.</summary>
public sealed class ErofsTests : IDisposable
{
    private static readonly DateTimeOffset Mtime = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private readonly string _dir = Directory.CreateTempSubdirectory("erofs-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A builder whose image goes to a new file of the test.</summary>
    private (ErofsBuilder Builder, SafeFileHandle File, string Path) NewBuilder()
    {
        string path = Path.Combine(_dir, $"image-{_open.Count}.erofs");
        var file = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite);
        _open.Add(file);
        var b = new ErofsBuilder(file);
        _open.Add(b);
        return (b, file, path);
    }

    private static ErofsNode Directory_(Dictionary<string, ErofsNode>? entries = null)
        => new() { Mode = Erofs.ModeDirectory | 0x1ED, Entries = entries ?? new(StringComparer.Ordinal) };

    private static byte[] Image(string path, long size)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var img = new byte[size];
        s.ReadExactly(img);
        return img;
    }

    // Content stores what it is handed and says how much; it refuses a size no file has, one the
    // image cannot address, and a reader that ends before the size it was given, in the whole
    // blocks or in the rest that lies with the inode.
    [Fact]
    public void ContentRefusesWhatCannotBeStored()
    {
        var (b, _, _) = NewBuilder();
        Assert.Equal(5000, b.Content(new MemoryStream(new byte[5000]), 5000, null).Size);
        foreach (var (name, r, size) in new (string, Stream, long)[]
        {
            ("a negative size", new MemoryStream(), -1),
            ("more blocks than an image has", new MemoryStream(), 1L << 44),
            ("a reader short of the blocks", new MemoryStream(new byte[100]), 2 * Erofs.BlockSize + 10),
            ("a reader short of the inode part", new MemoryStream(new byte[Erofs.BlockSize + 5]), Erofs.BlockSize + 10),
        })
        {
            var e = Record.Exception(() => b.Content(r, size, null));
            Assert.True(e is not null, $"Content accepted {name}");
        }
    }

    public static TheoryData<string> Unrepresentable =>
    [
        "a root that is no directory", "a label too long", "a directory with two names", "an empty name", "a name of dots",
        "a name with a slash", "a name with a NUL", "a name of 256 bytes", "a bad name deep down",
        "an attribute's name of 256 bytes", "an attribute's value of 64 KiB", "more attributes than a block holds",
    ];

    // Finish refuses a tree the format cannot hold, and says so before it writes anything.
    [Theory]
    [MemberData(nameof(Unrepresentable))]
    public void FinishRefusesTreesTheFormatCannotHold(string name)
    {
        static ErofsNode With(string entry) => Directory_(new() { [entry] = Directory_() });
        var shared = Directory_();
        var (root, label) = name switch
        {
            "a root that is no directory" => (new ErofsNode { Mode = Erofs.ModeRegular | 0x1A4 }, ""),
            "a label too long" => (Directory_(), new string('l', Erofs.LabelBytes + 1)),
            "a directory with two names" => (Directory_(new() { ["a"] = shared, ["b"] = shared }), ""),
            "an empty name" => (With(""), ""),
            "a name of dots" => (With(".."), ""),
            "a name with a slash" => (With("a/b"), ""),
            "a name with a NUL" => (With("a\0"), ""),
            "a name of 256 bytes" => (With(new string('n', 256)), ""),
            "a bad name deep down" => (Directory_(new() { ["a"] = Directory_(new() { ["b"] = With(".") }) }), ""),
            "an attribute's name of 256 bytes" => (new ErofsNode { Mode = Erofs.ModeDirectory | 0x1ED, Xattrs = new() { ["user." + new string('x', 256)] = [] } }, ""),
            "an attribute's value of 64 KiB" => (new ErofsNode { Mode = Erofs.ModeDirectory | 0x1ED, Xattrs = new() { ["user.big"] = new byte[0x10000] } }, ""),
            _ => (Directory_(new() { ["f"] = new ErofsNode { Mode = Erofs.ModeFifo | 0x1A4, Xattrs = new() { ["user.a"] = new byte[3000], ["user.b"] = new byte[3000] } } }), ""),
        };
        var (b, _, path) = NewBuilder();
        Assert.Throws<ErofsUnrepresentableException>(() => b.Finish(root, label, Mtime));
        Assert.Equal(0, new FileInfo(path).Length);
    }

    private (ErofsNode Root, ErofsNode File, ErofsNode Sub) RetryTree(ErofsBuilder b)
    {
        var payload = "hello erofs"u8.ToArray();
        var file = new ErofsNode { Mode = Erofs.ModeRegular | 0x1A4, Mtime = Mtime, Content = b.Content(new MemoryStream(payload), payload.Length, null) };
        var sub = Directory_(new() { ["link"] = file });
        sub.Mtime = Mtime;
        var root = Directory_(new() { ["file"] = file, ["sub"] = sub });
        root.Mtime = Mtime;
        return (root, file, sub);
    }

    // Finish leaves no state on the caller's nodes when it refuses a tree: fixing the tree and
    // calling Finish again produces the same image as a fresh build of the fixed tree.
    [Theory]
    [InlineData("a bad entry name")]
    [InlineData("a bad extended attribute")]
    [InlineData("a directory with two names")]
    public void FinishCanBeRetriedAfterUnrepresentable(string name)
    {
        var (fresh, _, freshPath) = NewBuilder();
        var want = Image(freshPath, fresh.Finish(RetryTree(fresh).Root, "retry", Mtime));

        var (b, _, path) = NewBuilder();
        var (root, file, sub) = RetryTree(b);
        Action fix;
        switch (name)
        {
            case "a bad entry name":
                root.Entries!["bad/name"] = Directory_();
                fix = () => root.Entries.Remove("bad/name");
                break;
            case "a bad extended attribute":
                file.Xattrs = new() { ["user." + new string('x', 256)] = [] };
                fix = () => file.Xattrs = null;
                break;
            default:
                root.Entries!["dup"] = sub;
                fix = () => root.Entries.Remove("dup");
                break;
        }
        Assert.Throws<ErofsUnrepresentableException>(() => b.Finish(root, "retry", Mtime));
        fix();
        long size = b.Finish(root, "retry", Mtime);
        var img = Image(path, size);
        Assert.Equal(size, Erofs.Size(new MemoryStream(img)));
        Assert.Equal(want, img);
    }

    // An image that cannot be written fails Finish: the content of a large directory in the data
    // area, and the inodes behind it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FinishReportsAnImageThatCannotBeWritten(bool large)
    {
        var many = new Dictionary<string, ErofsNode>(StringComparer.Ordinal);
        if (large)
            for (int i = 0; i < 400; i++)
                many[new string('n', 40) + (char)('a' + i % 26) + new string('x', i / 26)] = new ErofsNode { Mode = Erofs.ModeFifo | 0x1A4 };
        string path = Path.Combine(_dir, "ro.erofs");
        File.WriteAllBytes(path, []);
        var readOnly = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
        _open.Add(readOnly);
        var b = new ErofsBuilder(readOnly);
        _open.Add(b);
        Assert.ThrowsAny<Exception>(() => b.Finish(Directory_(many), "ro", Mtime));
    }

    // Size is the size of an image as its superblock says, whatever follows it; what has no
    // superblock of an image is refused.
    [Fact]
    public void SizeIsWhatTheSuperblockSays()
    {
        var (b, _, path) = NewBuilder();
        long size = b.Finish(Directory_(), "sized", DateTimeOffset.UnixEpoch);
        var image = Image(path, size);
        Assert.Equal(size, Erofs.Size(new MemoryStream([.. image, .. "more after it"u8])));
        var otherBlocks = image.ToArray();
        otherBlocks[1024 + 12] = 9;
        foreach (var (name, data) in new[] { ("nothing", Array.Empty<byte>()), ("no superblock", Enumerable.Repeat((byte)'x', 4096).ToArray()), ("blocks of another size", otherBlocks) })
        {
            var e = Record.Exception(() => Erofs.Size(new MemoryStream(data)));
            Assert.True(e is not null, $"{name}: Size accepted it");
        }
    }

    /// <summary>An image in the making and what the guest must say of it.</summary>
    private sealed class Tree(ErofsBuilder builder)
    {
        public readonly ErofsNode Root = new() { Mode = Erofs.ModeDirectory | 0x1ED, Mtime = Mtime, Entries = new(StringComparer.Ordinal) };
        // A line for every file: its path and what the guest's tools report of it.
        public readonly List<string> Want = [];

        public ErofsNode Dir(string path)
        {
            var dir = Root;
            foreach (var name in path.Trim('/').Split('/'))
            {
                if (name == "") continue;
                if (!dir.Entries!.TryGetValue(name, out var next))
                    dir.Entries[name] = next = new ErofsNode { Mode = Erofs.ModeDirectory | 0x1ED, Mtime = Mtime, Entries = new(StringComparer.Ordinal) };
                dir = next;
            }
            return dir;
        }

        // Puts a file in the tree; say is what `stat -c '%f %u:%g %s'` and the test's own
        // additions report of it.
        public void Add(string name, ErofsNode n, string say)
        {
            n.Mtime = Mtime;
            int slash = name.LastIndexOf('/');
            Dir(name[..slash]).Entries![name[(slash + 1)..]] = n;
            Want.Add(name + " " + say);
        }

        public ErofsNode File(string path, byte[] content, uint mode = 0x1A4, uint uid = 0, uint gid = 0, Dictionary<string, byte[]>? xattrs = null)
        {
            var stored = builder.Content(new MemoryStream(content), content.Length, xattrs);
            var n = new ErofsNode { Mode = Erofs.ModeRegular | mode, Uid = uid, Gid = gid, Content = stored, Xattrs = xattrs };
            Add(path, n, $"{Erofs.ModeRegular | mode:x} {uid}:{gid} {content.Length} {Hash(content)}");
            return n;
        }
    }

    private static string Hash(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    private static byte[] Content(int size)
    {
        var b = new byte[size];
        for (int i = 0; i < b.Length; i++) b[i] = (byte)(i * 7 + size);
        return b;
    }

    [Fact]
    public async Task GuestReadsAnImage()
    {
        var (builder, file, path) = NewBuilder();
        var tr = new Tree(builder);

        // Files around the sizes where the content's place changes: with the inode, in blocks,
        // in both.
        foreach (int size in new[] { 0, 1, 4031, 4032, 4033, 4095, 4096, 4097, 8192, 100000, 1 << 20 })
            tr.File($"/sizes/{size}", Content(size));
        // Files with extended attributes, which take room beside the inode from the content that
        // lies there.
        foreach (int size in new[] { 0, 100, 3900, 3990, 4000, 4032, 4096 + 3990, 4096 + 4000 })
            tr.File($"/attributes/{size}", Content(size), xattrs: new() { ["user.note"] = "a note"u8.ToArray(), ["security.capability"] = new byte[20], ["other.dropped"] = "x"u8.ToArray() });
        // Modes and owners.
        tr.File("/modes/setuid", "x"u8.ToArray(), 0xDED, 1000, 100);
        tr.File("/modes/private", "secret"u8.ToArray(), 0x180, 70000, 80000);
        tr.Dir("/modes/sticky").Mode = Erofs.ModeDirectory | 0x3FF;
        // A directory whose names take several blocks, and names on both sides of "." and ".." in
        // the order of bytes.
        for (int i = 0; i < 400; i++) tr.File($"/many/{i:000}-{new string('n', 40)}", Encoding.UTF8.GetBytes($"file {i}"));
        foreach (var name in new[] { "!bang", "-dash", ".hidden", "..dots", "slashless", "~tilde", "UPPER", "lower", "名前" })
            tr.File("/names/" + name, Encoding.UTF8.GetBytes(name));
        // One file under two names.
        var twice = tr.File("/links/first", "shared"u8.ToArray());
        tr.Dir("/links/elsewhere").Entries!["second"] = twice;
        // Links, short and as long as a path may be.
        string longTarget = string.Concat(Enumerable.Repeat("d/", 2040)) + "end";
        foreach (var (name, target) in new[] { ("short", "../sizes/1"), ("dangling", "/nowhere"), ("long", longTarget) })
            tr.Add("/symlinks/" + name, new ErofsNode { Mode = Erofs.ModeSymlink | 0x1FF, Target = target },
                $"{Erofs.ModeSymlink | 0x1FF:x} 0:0 {target.Length} {Hash(Encoding.UTF8.GetBytes(target))}");
        // Devices, a FIFO and a socket.
        tr.Add("/special/null", new ErofsNode { Mode = Erofs.ModeCharacter | 0x1B6, Major = 1, Minor = 3 }, "21b6 0:0 0 1,3");
        tr.Add("/special/disk", new ErofsNode { Mode = Erofs.ModeBlock | 0x1B0, Gid = 6, Major = 259, Minor = 70000 }, "61b0 0:6 0 103,11170");
        tr.Add("/special/fifo", new ErofsNode { Mode = Erofs.ModeFifo | 0x1A4 }, "11a4 0:0 0 fifo");
        tr.Add("/special/socket", new ErofsNode { Mode = Erofs.ModeSocket | 0x1ED }, "c1ed 0:0 0 socket");
        // An empty directory, and one deep down.
        tr.Dir("/empty");
        tr.File("/a/b/c/d/e/f/deep", "deep"u8.ToArray());

        long size_ = builder.Finish(tr.Root, "test-image", Mtime);
        // The image is written; close the builder's write handle before opening it as a read-only
        // image (DistroImage.Open shares read only, which Windows denies while a writer is open).
        file.Dispose();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) f.SetLength((size_ + 511) / 512 * 512);
        using var image = DistroImage.Open(path);
        using var vm = new Machine(new MachineConfig { Image = image, MemoryBytes = 128 << 20, ExecTimeout = TimeSpan.FromMinutes(2) });
        _ = vm.RunAsync();

        // What the guest's kernel makes of the image, a line a file in the form of tr.Want.
        const string script = """
            mkdir /image && mount -t erofs -o ro /dev/wda /image && cd /image || exit 1
            find . -mindepth 1 | while IFS= read -r f; do
            	p=${f#.}
            	if [ -L "$f" ]; then echo "$p $(stat -c '%f %u:%g %s' "$f") $(readlink -n "$f" | sha256sum | cut -d' ' -f1)"
            	elif [ -f "$f" ]; then echo "$p $(stat -c '%f %u:%g %s' "$f") $(sha256sum < "$f" | cut -d' ' -f1)"
            	elif [ -c "$f" ] || [ -b "$f" ]; then echo "$p $(stat -c '%f %u:%g %s %t,%T' "$f")"
            	elif [ -p "$f" ]; then echo "$p $(stat -c '%f %u:%g %s' "$f") fifo"
            	elif [ -S "$f" ]; then echo "$p $(stat -c '%f %u:%g %s' "$f") socket"
            	fi
            done
            echo summary: $(stat -c '%h' . many links/first links/elsewhere/second empty) $(stat -c '%Y' sizes/1) $(stat -c '%f' modes/sticky) $(ls -a many | wc -l) $(cat links/elsewhere/second) $(ls empty | wc -l) $(cat a/b/c/d/e/f/deep) $(cd a/b/c/d/e/f/.. && pwd)
            """;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var res = await vm.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(res.ExitCode == 0, $"reading the image: exit {res.ExitCode}: {res.Stderr}");
        var got = res.Stdout.Trim().Split('\n').ToList();
        string summary = got[^1];
        got.RemoveAt(got.Count - 1);
        // The second name of the shared file reads like the first.
        foreach (var w in tr.Want.ToList())
            if (w.StartsWith("/links/first ", StringComparison.Ordinal)) tr.Want.Add("/links/elsewhere/second " + w["/links/first ".Length..]);
        got.Sort(StringComparer.Ordinal);
        tr.Want.Sort(StringComparer.Ordinal);
        var extra = got.Except(tr.Want).Select(l => "the guest has: " + l[..Math.Min(200, l.Length)]);
        var missing = tr.Want.Except(got).Select(l => "the guest lacks: " + l[..Math.Min(200, l.Length)]);
        Assert.True(got.SequenceEqual(tr.Want), string.Join("\n", extra.Concat(missing)));
        // Link counts of the root (itself, ".", and the ".." of its eleven directories), a
        // directory without directories, the file with two names (asked by each), an empty
        // directory; then a time, a mode, a count of names with "." and "..", and paths through "..".
        Assert.Equal("summary: 12 2 2 2 2 1700000000 43ff 402 shared 0 deep /image/a/b/c/d/e", string.Join(' ', summary.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    }
}

[Collection(nameof(EnvironmentChanges))]
public sealed class ErofsTempTests
{
    // A builder cannot start where it cannot make the temporary file that holds the small files'
    // content.
    [Fact]
    public void NewBuilderNeedsATemporaryFile()
    {
        string base_ = Directory.CreateTempSubdirectory("erofs-").FullName;
        var names = new[] { "TMPDIR", "TMP", "TEMP" };
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, Path.Combine(base_, "missing"));
            using var out_ = File.OpenHandle(Path.Combine(base_, "image.erofs"), FileMode.Create, FileAccess.ReadWrite);
            Assert.ThrowsAny<IOException>(() => new ErofsBuilder(out_).Dispose());
        }
        finally
        {
            for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]);
            Directory.Delete(base_, recursive: true);
        }
    }
}
