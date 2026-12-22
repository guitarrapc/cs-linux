using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsLinux.Oci;

namespace CsLinux.Fuzz;

internal static class Targets
{
    public static readonly ITarget[] All =
    [
        new SnapshotTarget(),
        new ConvertedImageTarget(),
        new BundleTarget(),
        new LayerTarget(),
        new ArchiveTarget(),
        new VsockTarget(),
        new P9Target(),
        new VirtqueueTarget(),
        new WireTarget(),
        new EngineTarget(),
        new RestoreTarget(),
    ];

    /// <summary>Exceptions no input should cause: they are bugs in the reader, whatever the input.</summary>
    public static bool IsBug(Exception e) => e is NullReferenceException or IndexOutOfRangeException or ArgumentOutOfRangeException
        or InvalidCastException or OverflowException or KeyNotFoundException or InvalidOperationException or OutOfMemoryException
        or DivideByZeroException or AccessViolationException or JsonException or FormatException or NotImplementedException
        or StackOverflowException or ArrayTypeMismatchException or RankException
        || e.GetType() == typeof(ArgumentException) || e is ArgumentNullException;

    /// <summary>A parser's report of bad input: clean when wrapped in an error of the reader's own, a bug when it leaks.</summary>
    public static bool IsParseError(Exception e) => e is JsonException or FormatException;

    /// <summary>The errors a user is shown as a message: what the CLI and the library document.</summary>
    public static bool CleanByDefault(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException;

    /// <summary>What an image's configuration must hold, whatever the image said: what runs a machine's programs reads it unchecked.</summary>
    public static void CheckConfig(ImageConfig c)
    {
        foreach (var list in new[] { c.Entrypoint, c.Cmd, c.Env, c.ExposedPorts, c.Volumes, c.Healthcheck?.Test ?? [] })
            if (list is null || list.Any(x => x is null)) throw new InvalidOperationException("the image's configuration has a list with null in it");
        if (c.WorkingDir is null || c.User is null) throw new InvalidOperationException("the image's configuration has a null string");
    }

    public static string TempDir(string prefix)
    {
        string d = Path.Combine(Path.GetTempPath(), "cslinux-fuzz", prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }
}

/// <summary>Layers and images for seeds: tar archives of files, links, whiteouts, extended attributes.</summary>
internal static class Kit
{
    public static byte[] Tar(TarEntryFormat format, params (TarEntryType Type, string Name, string Data, string Link, Dictionary<string, string>? Pax)[] entries)
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, format, leaveOpen: true))
        {
            foreach (var e in entries)
            {
                TarEntry t = format switch
                {
                    TarEntryFormat.Pax => e.Pax is null ? new PaxTarEntry(e.Type, e.Name) : new PaxTarEntry(e.Type, e.Name, e.Pax),
                    TarEntryFormat.Gnu => new GnuTarEntry(e.Type, e.Name),
                    TarEntryFormat.Ustar => new UstarTarEntry(e.Type, e.Name),
                    _ => new V7TarEntry(e.Type == TarEntryType.RegularFile ? TarEntryType.V7RegularFile : e.Type, e.Name),
                };
                t.Mode = e.Type is TarEntryType.Directory ? (UnixFileMode)0x1ED : e.Type is TarEntryType.SymbolicLink ? (UnixFileMode)0x1FF : (UnixFileMode)0x1A4;
                t.ModificationTime = DateTimeOffset.UnixEpoch.AddDays(1);
                if (e.Type is TarEntryType.SymbolicLink or TarEntryType.HardLink) t.LinkName = e.Link;
                if (e.Type is TarEntryType.RegularFile or TarEntryType.V7RegularFile) t.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(e.Data));
                w.WriteEntry(t);
            }
        }
        return ms.ToArray();
    }

    public static (TarEntryType, string, string, string, Dictionary<string, string>?) F(string name, string data = "x\n") => (TarEntryType.RegularFile, name, data, "", null);
    public static (TarEntryType, string, string, string, Dictionary<string, string>?) D(string name) => (TarEntryType.Directory, name, "", "", null);
    public static (TarEntryType, string, string, string, Dictionary<string, string>?) S(string name, string target) => (TarEntryType.SymbolicLink, name, "", target, null);
    public static (TarEntryType, string, string, string, Dictionary<string, string>?) H(string name, string target) => (TarEntryType.HardLink, name, "", target, null);

    public static byte[] SmallLayer() => Tar(TarEntryFormat.Pax,
        D("bin/"), F("bin/sh", "#!/bin/true\n"), S("bin/ls", "sh"), D("etc/"), F("etc/passwd", "root:x:0:0:root:/root:/bin/sh\n"),
        H("etc/passwd2", "etc/passwd"), S("link", "etc"), F("link/through", "y\n"), F("data/big", new string('a', 9000)),
        (TarEntryType.RegularFile, "xattr", "z", "", new Dictionary<string, string> { ["SCHILY.xattr.user.k"] = "v", ["SCHILY.xattr.security.capability"] = "\x01\x00\x00\x02" }),
        (TarEntryType.CharacterDevice, "dev/null", "", "", null), (TarEntryType.Fifo, "fifo", "", "", null));

    public static byte[] UpperLayer() => Tar(TarEntryFormat.Gnu,
        F("etc/.wh.passwd2", ""), D("data/"), F("data/.wh..wh..opq", ""), F("data/new", "n\n"), F("bin/sh/below", "now a dir\n"),
        S("abs", "/etc/../bin"), F("abs/via-absolute", "q\n"), F(new string('n', 120) + "/" + new string('m', 120), "long name\n"));

    public static byte[] Gzip(byte[] b)
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(b);
        return ms.ToArray();
    }

    public static byte[] Zstd(byte[] b)
    {
        var ms = new MemoryStream();
        using (var z = new ZstandardStream(ms, CompressionMode.Compress, leaveOpen: true)) z.Write(b);
        return ms.ToArray();
    }

    public static string Digest(byte[] b) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(b));

    public static byte[] Config(string arch = "arm64") => Encoding.UTF8.GetBytes(
        $$$"""{"architecture":"{{{arch}}}","os":"linux","config":{"Env":["PATH=/bin"],"Cmd":["/bin/sh"],"Entrypoint":["/e"],"WorkingDir":"/w","User":"1000:1000","ExposedPorts":{"80/tcp":{}},"Volumes":{"/data":{}},"StopSignal":"SIGINT","Healthcheck":{"Test":["CMD","true"],"Interval":1000000000,"Timeout":2000000000,"StartPeriod":0,"Retries":3}},"rootfs":{"type":"layers","diff_ids":[]}}""");

    /// <summary>The files of an OCI image layout of the layers, with a nested index.</summary>
    public static Dictionary<string, byte[]> Layout(params byte[][] layers)
    {
        var files = new Dictionary<string, byte[]>();
        string Blob(byte[] b)
        {
            string d = Digest(b);
            files["blobs/sha256/" + d[7..]] = b;
            return d;
        }
        string config = Blob(Config());
        var layerJson = string.Join(',', layers.Select(l => $$"""{"mediaType":"application/vnd.oci.image.layer.v1.tar+gzip","digest":"{{Blob(l)}}","size":{{l.Length}}}"""));
        var manifest = Encoding.UTF8.GetBytes($$$"""{"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json","config":{"mediaType":"application/vnd.oci.image.config.v1+json","digest":"{{{config}}}","size":1},"layers":[{{{layerJson}}}]}""");
        string m = Blob(manifest);
        var inner = Encoding.UTF8.GetBytes($$$"""{"schemaVersion":2,"manifests":[{"mediaType":"application/vnd.oci.image.manifest.v1+json","digest":"{{{m}}}","size":{{{manifest.Length}}},"platform":{"os":"linux","architecture":"arm64"}},{"mediaType":"application/vnd.oci.image.manifest.v1+json","digest":"{{{m}}}","size":1,"platform":{"os":"linux","architecture":"amd64"}}]}""");
        string i = Blob(inner);
        files["index.json"] = Encoding.UTF8.GetBytes($$"""{"schemaVersion":2,"manifests":[{"mediaType":"application/vnd.oci.image.index.v1+json","digest":"{{i}}","size":{{inner.Length}}}]}""");
        files["oci-layout"] = """{"imageLayoutVersion":"1.0.0"}"""u8.ToArray();
        return files;
    }

    /// <summary>The files of a Docker archive (docker save) of the layers.</summary>
    public static Dictionary<string, byte[]> DockerArchive(params byte[][] layers)
    {
        var files = new Dictionary<string, byte[]>();
        var config = Config();
        string c = Digest(config)[7..] + ".json";
        files[c] = config;
        var names = new List<string>();
        for (int k = 0; k < layers.Length; k++)
        {
            string n = $"layer{k}/layer.tar";
            files[n] = layers[k];
            names.Add(n);
        }
        files["manifest.json"] = Encoding.UTF8.GetBytes($$$"""[{"Config":"{{{c}}}","RepoTags":["fuzz:latest"],"Layers":[{{{string.Join(',', names.Select(n => $"\"{n}\""))}}}]}]""");
        return files;
    }

    /// <summary>A tar of files (ustar, as docker save and skopeo write).</summary>
    public static byte[] TarOf(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                if (name.Length == 0 || name.Contains('\0')) continue;
                var t = new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = (UnixFileMode)0x1A4, DataStream = new MemoryStream(data) };
                w.WriteEntry(t);
            }
        }
        return ms.ToArray();
    }

    /// <summary>The fuzzer's form of a set of files: per file a u16 name length, the name, a u32 data length and the data.</summary>
    public static byte[] Pack(byte flags, Dictionary<string, byte[]> files)
    {
        var ms = new MemoryStream();
        ms.WriteByte(flags);
        Span<byte> n = stackalloc byte[4];
        foreach (var (name, data) in files)
        {
            var nb = Encoding.UTF8.GetBytes(name);
            BinaryPrimitives.WriteUInt16LittleEndian(n, (ushort)nb.Length);
            ms.Write(n[..2]);
            ms.Write(nb);
            BinaryPrimitives.WriteUInt32LittleEndian(n, (uint)data.Length);
            ms.Write(n);
            ms.Write(data);
        }
        return ms.ToArray();
    }

    /// <summary>Reads <see cref="Pack"/>'s form back, as far as it goes.</summary>
    public static (byte Flags, List<KeyValuePair<string, byte[]>> Files) Unpack(byte[] input)
    {
        var files = new List<KeyValuePair<string, byte[]>>();
        if (input.Length == 0) return (0, files);
        int at = 1;
        while (at + 2 <= input.Length)
        {
            int nl = BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(at));
            at += 2;
            if (at + nl + 4 > input.Length) break;
            string name = Encoding.UTF8.GetString(input, at, nl);
            at += nl;
            int dl = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(at)), (uint)(input.Length - at - 4));
            at += 4;
            files.Add(new(name, input.AsSpan(at, dl).ToArray()));
            at += dl;
        }
        return (input[0], files);
    }
}
