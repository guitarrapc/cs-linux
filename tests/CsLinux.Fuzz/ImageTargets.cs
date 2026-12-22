using System.Formats.Tar;
using CsLinux.Oci;

namespace CsLinux.Fuzz;

/// <summary>A snapshot file (cslinux --restore FILE, MachineSnapshot.Read): anyone may have written it.</summary>
internal sealed class SnapshotTarget : ITarget
{
    public string Name => "snapshot";
    public string Description => "MachineSnapshot.Read of a snapshot file (--restore)";
    // The pages it holds, twice (read, then kept), and the header.
    public long MaxAllocated(byte[] input) => 3L * input.Length + (16L << 20);

    public static MachineSnapshot Sample(int cpus, bool balloon)
    {
        ulong memory = Machine.KernelImageBytesFor(cpus) + (64UL << 20);
        var pages = new List<MachineSnapshot.PageRun>
        {
            new(0, new byte[4096]),
            new(8192, Enumerable.Range(0, 8192).Select(i => (byte)i).ToArray()),
            new(memory - 4096, new byte[4096]),
        };
        return new MachineSnapshot(MachineSnapshot.KernelDigestFor(cpus), memory, pages, 123456789, new(true, 3, 65536 + 44, 49153), true,
            new MachineSnapshot.ImageIdentity(1 << 20, new string('a', 64)), ["/mnt/host"], ["/run/cslinux/prog"], true, cpus,
            balloon ? new MachineSnapshot.BalloonState(new Virtio.VirtioDeviceState(2, 15, 1UL << 32, [new Virtio.VirtqState(0, 64, 0x10000, 0x10400, 0x10600, 7)]), 0) : null);
    }

    public IEnumerable<byte[]> Seeds()
    {
        foreach (var (cpus, balloon) in new[] { (1, false), (2, true), (16, false) })
        {
            var ms = new MemoryStream();
            Sample(cpus, balloon).WriteTo(ms);
            yield return ms.ToArray();
        }
    }

    public void Run(byte[] input) => MachineSnapshot.Read(new MemoryStream(input, writable: false));
}

/// <summary>A converted image file (cslinux image files, OciImage.Read): its file system's superblock and its configuration trailer.</summary>
internal sealed class ConvertedImageTarget : ITarget
{
    public string Name => "converted";
    public string Description => "OciImage.Read of a converted image (an erofs file system and its configuration)";

    public IEnumerable<byte[]> Seeds()
    {
        string dir = Targets.TempDir("seed-");
        try
        {
            foreach (var files in new[] { Kit.Layout(Kit.Gzip(Kit.SmallLayer())), Kit.Layout(Kit.Gzip(Kit.SmallLayer()), Kit.Zstd(Kit.UpperLayer())) })
            {
                string layout = Path.Combine(dir, "layout" + Guid.NewGuid().ToString("N")[..6]);
                foreach (var (name, data) in files)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(layout, name))!);
                    File.WriteAllBytes(Path.Combine(layout, name), data);
                }
                using var image = OciImage.Load(layout, new OciOptions { CacheDirectory = Path.Combine(dir, "cache") });
                var ms = new MemoryStream();
                image.WriteTo(ms);
                yield return ms.ToArray();
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public void Run(byte[] input)
    {
        using var image = OciImage.Read(new MemoryStream(input, writable: false));
        Targets.CheckConfig(image.Config);
        using var fs = image.OpenFileSystem();
        fs.CopyTo(Stream.Null);
    }
}

/// <summary>One layer of an image (a tar, maybe gzip or zstd), laid over a tree and written as an erofs image.</summary>
internal sealed class LayerTarget : ITarget
{
    public string Name => "layer";
    public string Description => "a layer's archive (tar, tar.gz, tar.zst) applied to a root file system and written as erofs";
    // The decompressed content is bounded only by the archive: a layer may be large. What the
    // tree keeps per entry is bounded by what the entries name.
    public long MaxAllocated(byte[] input) => 64L * input.Length + (64L << 20);

    public IEnumerable<byte[]> Seeds()
    {
        var small = Kit.SmallLayer();
        var upper = Kit.UpperLayer();
        yield return small;
        yield return upper;
        yield return Kit.Gzip(small);
        yield return Kit.Zstd(upper);
        yield return Kit.Tar(TarEntryFormat.Ustar, Kit.D("a/"), Kit.F("a/b"), Kit.S("a/c", "../../.."), Kit.F("a/c/escape"));
        yield return Kit.Tar(TarEntryFormat.V7, Kit.F("v7"), Kit.H("v7link", "v7"), Kit.S("loop", "loop"), Kit.F("loop/x"));
        yield return Kit.Tar(TarEntryFormat.Gnu, Kit.S("s1", "s2"), Kit.S("s2", "s1"), Kit.F("s1/x"), Kit.H("h", "missing"));
    }

    public void Run(byte[] input)
    {
        string path = Path.Combine(Path.GetTempPath(), $"cslinux-fuzz-layer-{Environment.CurrentManagedThreadId}.img");
        using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        long size;
        using (var tree = new RootFsTree(output.SafeFileHandle))
        {
            // Twice: a layer over the tree it made.
            OciImage.ApplyLayer(tree, new MemoryStream(input, writable: false));
            OciImage.ApplyLayer(tree, new MemoryStream(input, writable: false));
            size = tree.Finish("fuzz", DateTimeOffset.UnixEpoch);
        }
        output.Position = 0;
        if (Erofs.Size(output) != size) throw new InvalidOperationException($"the image's superblock says {Erofs.Size(output)} bytes, Finish {size}");
    }

    public bool Clean(Exception e) => Targets.CleanByDefault(e);
}

/// <summary>
/// An image file given to cslinux load / OciImage.Load: an OCI image layout or a Docker archive
/// in a tar. The input is the archive's files (<see cref="Kit.Pack"/>); flag 1 renames each blob
/// to its content's digest and fixes what names it, so that changed documents get past the
/// digest checks.
/// </summary>
internal sealed class ArchiveTarget : ITarget
{
    public string Name => "archive";
    public string Description => "OciImage.Load of an OCI layout or Docker archive tar (cslinux load, pull --from)";
    public long MaxAllocated(byte[] input) => 64L * input.Length + (96L << 20);

    public IEnumerable<byte[]> Seeds()
    {
        var a = Kit.Gzip(Kit.SmallLayer());
        var b = Kit.UpperLayer();
        yield return Kit.Pack(1, Kit.Layout(a, b));
        yield return Kit.Pack(0, Kit.Layout(a));
        yield return Kit.Pack(0, Kit.DockerArchive(Kit.SmallLayer(), Kit.Zstd(b)));
        yield return Kit.Pack(1, Kit.DockerArchive(a));
    }

    public void Run(byte[] input)
    {
        var (flags, files) = Kit.Unpack(input);
        if ((flags & 1) != 0)
        {
            // Each blob under the digest of what it holds, and the documents name the new digests.
            var renames = new List<(string Old, string New)>();
            for (int i = 0; i < files.Count; i++)
            {
                var (name, data) = files[i];
                if (!name.StartsWith("blobs/sha256/", StringComparison.Ordinal) || name.Length != 13 + 64) continue;
                string now = Kit.Digest(data)[7..];
                if (now != name[13..]) renames.Add((name[13..], now));
            }
            foreach (var (old, now) in renames)
            {
                for (int i = 0; i < files.Count; i++)
                {
                    var (name, data) = files[i];
                    name = name.Replace(old, now);
                    var text = System.Text.Encoding.Latin1.GetString(data);
                    if (text.Contains(old)) data = System.Text.Encoding.Latin1.GetBytes(text.Replace(old, now));
                    files[i] = new(name, data);
                }
            }
        }
        string dir = Targets.TempDir("archive-");
        try
        {
            string tar = Path.Combine(dir, "image.tar");
            File.WriteAllBytes(tar, Kit.TarOf(files));
            using var image = OciImage.Load(tar, new OciOptions { CacheDirectory = Path.Combine(dir, "cache") });
            Targets.CheckConfig(image.Config);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
