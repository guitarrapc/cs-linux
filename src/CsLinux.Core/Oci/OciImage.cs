using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CsLinux.Oci;

/// <summary>Where converted images are kept.</summary>
public sealed class OciOptions
{
    /// <summary>
    /// The cache directory; null is the user's cache directory's <c>cs-linux/images</c>
    /// (<c>$XDG_CACHE_HOME</c> or <c>~/.cache</c> on Linux, <c>~/Library/Caches</c> on macOS,
    /// <c>%LocalAppData%</c> on Windows).
    /// </summary>
    public string? CacheDirectory { get; init; }

    /// <summary>The account <see cref="OciImage.PullAsync"/> gives a registry's token service; null pulls anonymously.</summary>
    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>The client <see cref="OciImage.PullAsync"/> uses; null for a shared one.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>
    /// The config of the machine the image is for. While an image that is not in the cache is
    /// downloaded and converted, the base system of a machine of this kind boots, so that the first
    /// <see cref="Machine"/> made from the config (with <see cref="MachineConfig.Image"/> set to the
    /// image) starts sooner. Nothing boots for an image of the cache, nor for a config whose machines do not
    /// start from templates (<see cref="MachineConfig.BootTemplate"/>). Null boots nothing.
    /// </summary>
    /// <remarks>Set the options that make another kind of machine (memory, CPUs, network, sandbox) before the call.</remarks>
    public MachineConfig? BootAhead { get; init; }
}

/// <summary>What an OCI image says about the programs run from it.</summary>
public sealed record ImageConfig
{
    /// <summary>The image's own program and its first arguments.</summary>
    public IReadOnlyList<string> Entrypoint { get; init; } = [];
    /// <summary>The arguments the entrypoint gets when none are given.</summary>
    public IReadOnlyList<string> Cmd { get; init; } = [];
    /// <summary>KEY=VALUE entries of the programs' environment.</summary>
    public IReadOnlyList<string> Env { get; init; } = [];
    /// <summary>The programs' working directory; empty is the root.</summary>
    public string WorkingDir { get; init; } = "";
    /// <summary>Who the programs run as: a name or number, with ":" and a group if not the user's own. Empty is root.</summary>
    public string User { get; init; } = "";
    /// <summary>The ports the image says its program listens on ("5432/tcp"), sorted.</summary>
    public IReadOnlyList<string> ExposedPorts { get; init; } = [];
    /// <summary>The directories the image says hold data that outlives it, sorted.</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];
    /// <summary>The signal that asks the image's program to end; 0 is SIGTERM.</summary>
    public int StopSignal { get; init; }
    /// <summary>The name of <see cref="StopSignal"/> without "SIG" ("TERM" for 0), as <see cref="GuestProcess.Signal"/> takes it.</summary>
    public string StopSignalName => Signals.Name(StopSignal == 0 ? 15 : StopSignal);

    /// <summary>How the image says to check its program; null when it does not say.</summary>
    public ImageHealthcheck? Healthcheck { get; init; }
}

/// <summary>The health check of an OCI image.</summary>
/// <param name="Test">"CMD" and a program with its arguments, or "CMD-SHELL" and a command for the image's shell.</param>
public sealed record ImageHealthcheck(IReadOnlyList<string> Test, TimeSpan Interval, TimeSpan Timeout, TimeSpan StartPeriod, int Retries);

/// <summary>An image whose cache file is in a converted form this version does not read.</summary>
public sealed class ImageConversionException(string message) : IOException(message);

/// <summary>An image without a variant for linux/arm64, the guest's platform.</summary>
public sealed class ImagePlatformException(string message) : IOException(message);

/// <summary>An image of the cache.</summary>
/// <param name="Id">The image's id: the hex of its digest (an OCI layout's manifest, or the hash of a Docker archive's configuration and layers).</param>
/// <param name="References">The references it was pulled by (as they were given), sorted.</param>
public sealed record CachedImage(string Id, IReadOnlyList<string> References, long Size, DateTimeOffset Converted);

/// <summary>
/// An OCI image converted for a machine: its layers made into one read-only EROFS file system,
/// with its configuration (<see cref="Config"/>). Give it to <see cref="MachineConfig.Image"/>:
/// the machine boots its base system and runs its programs in the image's root, as the image
/// says (user, environment, working directory), as with <c>docker run --init</c>.
/// </summary>
/// <remarks>
/// A port of go-linux's oci package (MIT, Copyright (c) Masaaki Goshima). The converted form (an
/// EROFS image, then a trailer with the configuration) is go-linux's: an image file either
/// converted opens in the other. Only linux/arm64 images run in the guest.
/// </remarks>
public sealed partial class OciImage : MachineImage, IDisposable
{
    internal const int Conversion = 6;
    private const string TrailerMagic = "go-linux image\n";
    private const string VolumeLabel = "go-linux-root";
    private const int MaxDocument = 8 << 20;
    internal const int MaxIndexDepth = 8;
    private static readonly string ImageSuffix = "." + Conversion + ".erofs";

    // The converted image: a file of the host's (owned), or a stream the caller gave (not owned).
    private readonly IDisposable? _owned;
    private readonly ReadAt _readAt;

    internal delegate int ReadAt(Span<byte> buffer, long offset);

    private OciImage(FileStream file, long size, ImageConfig config, string? id)
        : this(file, (b, at) => RandomAccess.Read(file.SafeFileHandle, b, at), size, config, id)
    {
    }

    private OciImage(IDisposable? owned, ReadAt readAt, long size, ImageConfig config, string? id)
    {
        _owned = owned;
        _readAt = readAt;
        Size = size;
        Config = config;
        Id = id;
    }

    /// <summary>The size of the file system, in bytes.</summary>
    public override long Size { get; }
    public ImageConfig Config { get; }
    /// <summary>The image's id in the cache, or null for one opened from elsewhere.</summary>
    public string? Id { get; }

    public void Dispose() => _owned?.Dispose();

    /// <summary>
    /// The file system, read-only, for the machine's first disk: reads of the image's own file (or
    /// stream), so that a machine started after the image left the cache still has it.
    /// </summary>
    internal override Stream OpenFileSystem() => new ReadAtStream(_readAt, Size);

    /// <summary>
    /// The size of the disk a machine has an image on, unless the image is larger: one size for all,
    /// because the guest's kernel reads it as it boots, which may be before the image is there
    /// (<see cref="OciOptions.BootAhead"/>). Zeros follow the file system.
    /// </summary>
    internal const long DiskBytes = 64L << 30;

    internal override Stream OpenDisk() => new ReadAtStream(ReadDisk, Math.Max(Size, DiskBytes));

    internal int ReadDisk(Span<byte> buffer, long at)
    {
        if (at < Size) return _readAt(buffer[..(int)Math.Min(buffer.Length, Size - at)], at);
        buffer.Clear();
        return buffer.Length;
    }

    /// <summary>Writes the converted image, which <see cref="Read"/> opens again.</summary>
    public void WriteTo(Stream output)
    {
        using var fs = OpenFileSystem();
        fs.CopyTo(output);
        output.Write(TrailerOf(Config));
    }

    /// <summary>
    /// Converts an image from a file, once: an OCI image layout (a directory, or a tar of one,
    /// as <c>docker buildx --output type=oci</c> and <c>skopeo</c> make) or a Docker archive
    /// (<c>docker save</c>). The conversion is kept in the cache, under the image's digest.
    /// </summary>
    public static OciImage Load(string path, OciOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var files = ImageFiles.OpenPath(path);
        var (source, key) = ArchiveSource(files, path);
        return Cached(key, options, () => source);
    }

    /// <summary>Opens a converted image file (one <see cref="WriteTo"/> wrote, or a cache file).</summary>
    public static OciImage Read(string convertedImagePath)
    {
        var file = new FileStream(convertedImagePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var (size, config) = ReadConverted(file);
            return new OciImage(file, size, config, null);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a converted image (one <see cref="WriteTo"/> wrote) from a seekable stream, as a
    /// program embeds one (a resource, bytes in memory): nothing is converted and no cache is used.
    /// The stream stays the caller's, and must stay open while machines use the image.
    /// </summary>
    public static OciImage Read(Stream convertedImage)
    {
        ArgumentNullException.ThrowIfNull(convertedImage);
        if (!convertedImage.CanSeek || !convertedImage.CanRead) throw new ArgumentException("the stream must be readable and seekable", nameof(convertedImage));
        var gate = new object();
        int ReadAt(Span<byte> b, long at)
        {
            lock (gate)
            {
                if (at >= convertedImage.Length) return 0;
                convertedImage.Position = at;
                return convertedImage.Read(b);
            }
        }
        var (size, config) = ReadConverted(new ReadAtStream(ReadAt, convertedImage.Length));
        return new OciImage(null, ReadAt, size, config, null);
    }

    /// <summary>
    /// Opens an image of the cache: by a reference it was pulled by ("alpine", "ghcr.io/o/r:tag"),
    /// or by its id or a unique start of it.
    /// </summary>
    public static OciImage Open(string name, OciOptions? options = null)
    {
        string id = Find(name, options);
        return OpenCacheFile(Path.Combine(CacheDir(options), id + ImageSuffix), id);
    }

    /// <summary>The images of the cache, by id.</summary>
    public static IReadOnlyList<CachedImage> List(OciOptions? options = null)
    {
        string dir = CacheDir(options);
        var known = Records(dir);
        var images = new List<CachedImage>();
        foreach (var f in Directory.EnumerateFiles(dir, "*" + ImageSuffix))
        {
            var info = new FileInfo(f);
            if (!info.Exists) continue;
            string id = info.Name[..^ImageSuffix.Length];
            var refs = known.Values.Where(r => r.Image == id).Select(r => r.Reference).Order(StringComparer.Ordinal).ToList();
            images.Add(new CachedImage(id, refs, info.Length, info.LastWriteTimeUtc));
        }
        return images.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Removes a reference from the cache, and the image when no other reference names it; or,
    /// by id, the image and every reference to it. A machine using the image keeps it until it ends.
    /// </summary>
    public static void Remove(string name, OciOptions? options = null)
    {
        string dir = CacheDir(options);
        var known = Records(dir);
        if (ImageReference.TryParse(name, out var parsed) && known.TryGetValue(RecordPath(dir, parsed.ToString()), out var record))
        {
            string file = RecordPath(dir, parsed.ToString());
            File.Delete(file);
            if (known.Any(k => k.Key != file && k.Value.Image == record.Image)) return;
            File.Delete(Path.Combine(dir, record.Image + ImageSuffix));
            return;
        }
        string id = Find(name, options);
        foreach (var (file, r) in known)
            if (r.Image == id) File.Delete(file);
        File.Delete(Path.Combine(dir, id + ImageSuffix));
    }

    /// <summary>
    /// The id of the cached image a reference names, however it is spelled ("alpine" is
    /// "docker.io/library/alpine:latest"), or null. Unlike <see cref="Open"/>, a name is never
    /// taken for the start of an id.
    /// </summary>
    public static string? FindReference(string reference, OciOptions? options = null)
    {
        string dir = CacheDir(options);
        return ImageReference.TryParse(reference, out var parsed) && Records(dir).TryGetValue(RecordPath(dir, parsed.ToString()), out var record)
            && File.Exists(Path.Combine(dir, record.Image + ImageSuffix)) ? record.Image : null;
    }

    /// <summary>The id of the image a reference or an id (or its start) names.</summary>
    private static string Find(string name, OciOptions? options)
    {
        string dir = CacheDir(options);
        if (ImageReference.TryParse(name, out var parsed) && Records(dir).TryGetValue(RecordPath(dir, parsed.ToString()), out var record)
            && File.Exists(Path.Combine(dir, record.Image + ImageSuffix)))
            return record.Image;
        string start = name.StartsWith("sha256:", StringComparison.Ordinal) ? name[7..] : name;
        var matches = start.Length == 0 ? [] : List(options).Where(i => i.Id.StartsWith(start, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            0 => throw new FileNotFoundException($"oci: no such image in the cache: {name}", name),
            1 => matches[0].Id,
            _ => throw new ArgumentException($"oci: {name} is the start of the ids of {matches.Count} images"),
        };
    }

    /// <summary>
    /// Pulls an image from a registry, once: a reference as docker takes one ("alpine",
    /// "alpine:3.20", "ghcr.io/owner/repo:tag", "name@sha256:..."). Docker Hub is the default
    /// registry. Only the linux/arm64 variant is pulled. The conversion is cached, and the
    /// reference recorded, so <see cref="Open"/> finds it again without the network. A registry on
    /// localhost or 127.0.0.1 is spoken to over plain HTTP.
    /// </summary>
    public static Task<OciImage> PullAsync(string reference, OciOptions? options = null, CancellationToken cancellationToken = default)
    {
        var parsed = ImageReference.Parse(reference);
        return Task.Run(() =>
        {
            var registry = new RegistryClient(parsed, options, cancellationToken);
            var (manifest, key) = registry.Manifest(parsed.Tag, 0);
            OciImage image;
            try
            {
                image = Cached(key, options, () =>
                {
                    if (manifest.Config is null) throw new InvalidDataException("oci: a manifest without a configuration");
                    byte[] config;
                    using (var body = registry.Blob(manifest.Config.Digest))
                        config = ReadDocument(body, "the image's configuration");
                    var layers = (manifest.Layers ?? []).Select(l => (Func<Stream>)(() => registry.Blob(l.Digest))).ToList();
                    return new ImageSource(config, layers);
                });
            }
            catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException)
            {
                throw new IOException($"oci: {reference}: {e.Message}", e);
            }
            Remember(options, parsed, reference, key);
            return image;
        }, cancellationToken);
    }

    internal static byte[] ReadDocument(Stream r, string what)
    {
        var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = r.Read(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > MaxDocument) throw new InvalidDataException($"oci: {what} is larger than an image's documents are");
        }
        return ms.ToArray();
    }

    // --- references the cache knows ---

    internal sealed class ReferenceRecord
    {
        [JsonPropertyName("reference")] public string Reference { get; set; } = "";
        [JsonPropertyName("full")] public string Full { get; set; } = "";
        [JsonPropertyName("image")] public string Image { get; set; } = "";
    }

    private static string RecordPath(string dir, string full)
        => Path.Combine(dir, "references", System.Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full))) + ".json");

    private static void Remember(OciOptions? options, ImageReference parsed, string given, string key)
    {
        string dir = CacheDir(options);
        var raw = JsonSerializer.SerializeToUtf8Bytes(new ReferenceRecord { Reference = given, Full = parsed.ToString(), Image = DigestHex(key) }, OciJson.Default.ReferenceRecord);
        string path = RecordPath(dir, parsed.ToString());
        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        File.WriteAllBytes(part, raw);
        File.Move(part, path, overwrite: true);
    }

    private static Dictionary<string, ReferenceRecord> Records(string dir)
    {
        var known = new Dictionary<string, ReferenceRecord>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir, "references"), "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize(File.ReadAllBytes(file), OciJson.Default.ReferenceRecord);
                if (record is { Image.Length: > 0 }) known[file] = record;
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                // Removed meanwhile, or not a record.
            }
        }
        return known;
    }

    // --- the cache ---

    internal static string CacheDir(OciOptions? options)
    {
        string? dir = options?.CacheDirectory;
        if (string.IsNullOrEmpty(dir))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string baseDir = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches")
                : Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg ? xdg
                : Path.Combine(home, ".cache");
            dir = Path.Combine(baseDir, "cs-linux", "images");
        }
        Directory.CreateDirectory(Path.Combine(dir, "references"));
        return dir;
    }

    private static OciImage Cached(string key, OciOptions? options, Func<ImageSource> from)
    {
        string name = DigestHex(key);
        string dir = CacheDir(options);
        string path = Path.Combine(dir, name + ImageSuffix);
        if (File.Exists(path)) return OpenCacheFile(path, name);
        using var ahead = options?.BootAhead is { } config ? BootAhead.Start(config) : null;
        var source = from();
        string part = Path.Combine(dir, $"{name}.{Guid.NewGuid():N}.part");
        try
        {
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                Convert(source, output);
            File.Move(part, path, overwrite: true);
        }
        finally
        {
            File.Delete(part);
        }
        // The caller's image may be disposed while the machine that booted still reads: it has its own.
        ahead?.Complete(OpenCacheFile(path, name));
        return OpenCacheFile(path, name);
    }

    private static OciImage OpenCacheFile(string path, string id)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var (size, config) = ReadConverted(file);
            return new OciImage(file, size, config, id);
        }
        catch (Exception e) when (e is not ImageConversionException)
        {
            file.Dispose();
            throw new InvalidDataException($"oci: {path}: {e.Message}", e);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // --- the converted form ---

    private static (long Size, ImageConfig Config) ReadConverted(Stream r)
    {
        long size;
        try
        {
            size = Erofs.Size(r);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"not a converted image: {e.Message}");
        }
        var head = new byte[TrailerMagic.Length + 16];
        r.Position = size;
        if (r.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
            throw new InvalidDataException(r.Length < size ? "not a converted image: its file system is cut short" : "not a converted image: nothing follows the file system");
        if (Encoding.ASCII.GetString(head, 0, TrailerMagic.Length) != TrailerMagic)
        {
            if (EarlierConversion(r, size) is { } earlier)
                throw new ImageConversionException($"an image converted another way (conversion {earlier}, this cs-linux makes {Conversion}): convert it again");
            throw new InvalidDataException("not a converted image: what follows the file system is no image's configuration");
        }
        ulong conversion = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(TrailerMagic.Length));
        if (conversion != Conversion)
            throw new ImageConversionException($"an image converted another way (conversion {conversion}, this cs-linux makes {Conversion}): convert it again");
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(TrailerMagic.Length + 8));
        if (length > MaxDocument) throw new InvalidDataException("not a converted image: a configuration larger than any");
        var raw = new byte[length];
        if (r.ReadAtLeast(raw, raw.Length, throwOnEndOfStream: false) < raw.Length)
            throw new InvalidDataException("not a converted image: its configuration is cut short");
        TrailerConfig said;
        try
        {
            said = JsonSerializer.Deserialize(raw, OciJson.Default.TrailerConfig) ?? new TrailerConfig();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"not a converted image: its configuration is corrupt: {e.Message}", e);
        }
        return (size, said.ToImageConfig());
    }

    /// <summary>
    /// The conversion of a file go-linux wrote before conversion 6, whose file system the
    /// configuration followed as JSON, then the JSON's length (u64), the conversion (u64) and the
    /// trailer's line; null for any other file.
    /// </summary>
    private static ulong? EarlierConversion(Stream r, long size)
    {
        r.Position = size;
        var rest = new byte[(int)Math.Min(MaxDocument, Math.Max(0, r.Length - size))];
        int n = r.ReadAtLeast(rest, rest.Length, throwOnEndOfStream: false);
        var reader = new Utf8JsonReader(rest.AsSpan(0, n));
        try
        {
            if (!reader.Read() || !reader.TrySkip()) return null;
        }
        catch (JsonException)
        {
            return null;
        }
        long length = reader.BytesConsumed;
        var tail = new byte[16 + TrailerMagic.Length];
        r.Position = size + length;
        if (r.ReadAtLeast(tail, tail.Length, throwOnEndOfStream: false) < tail.Length) return null;
        if (Encoding.ASCII.GetString(tail, 16, TrailerMagic.Length) != TrailerMagic || BinaryPrimitives.ReadUInt64LittleEndian(tail) != (ulong)length) return null;
        return BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(8));
    }

    private static byte[] TrailerOf(ImageConfig config)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(TrailerConfig.From(config), OciJson.Default.TrailerConfig);
        var trailer = new byte[TrailerMagic.Length + 16 + raw.Length];
        Encoding.ASCII.GetBytes(TrailerMagic).CopyTo(trailer, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(TrailerMagic.Length), Conversion);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(TrailerMagic.Length + 8), (ulong)raw.Length);
        raw.CopyTo(trailer, TrailerMagic.Length + 16);
        return trailer;
    }

    private static void Convert(ImageSource source, FileStream output)
    {
        var config = JsonSerializer.Deserialize(source.Config, OciJson.Default.ConfigDocument)
            ?? throw new InvalidDataException("oci: the image's configuration is empty");
        if (config.Os != "linux" || config.Architecture != "arm64")
            throw new ImagePlatformException($"the image has no variant for linux/arm64: it is for {config.Os}/{config.Architecture}");
        long size;
        using (var tree = new RootFsTree(output.SafeFileHandle))
        {
            for (int i = 0; i < source.Layers.Count; i++)
            {
                try
                {
                    using var layer = source.Layers[i]();
                    ApplyLayer(tree, layer);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or FormatException)
                {
                    throw new InvalidDataException($"oci: layer {i + 1} of {source.Layers.Count}: {e.Message}", e);
                }
            }
            size = tree.Finish(VolumeLabel, DateTimeOffset.UtcNow);
        }
        var c = config.Config ?? new ConfigDocument.ContainerConfig();
        var said = new ImageConfig
        {
            Entrypoint = c.Entrypoint ?? [],
            Cmd = c.Cmd ?? [],
            Env = c.Env ?? [],
            WorkingDir = c.WorkingDir ?? "",
            User = c.User ?? "",
            ExposedPorts = (c.ExposedPorts?.Keys.ToList() ?? []).Order(StringComparer.Ordinal).ToList(),
            Volumes = (c.Volumes?.Keys.ToList() ?? []).Order(StringComparer.Ordinal).ToList(),
            StopSignal = string.IsNullOrEmpty(c.StopSignal) ? 0 : Signals.Parse(c.StopSignal) ?? 0,
            Healthcheck = c.Healthcheck is { Test: { Count: > 0 } test } h && test[0] != "NONE"
                ? new ImageHealthcheck(test, TimeSpan.FromTicks(h.Interval / 100), TimeSpan.FromTicks(h.Timeout / 100), TimeSpan.FromTicks(h.StartPeriod / 100), h.Retries)
                : null,
        };
        var trailer = TrailerOf(said);
        RandomAccess.Write(output.SafeFileHandle, trailer, size);
        output.SetLength(size + trailer.Length);
    }

    internal static void ApplyLayer(RootFsTree tree, Stream layer)
    {
        var head = new byte[4];
        int n = layer.ReadAtLeast(head, 4, throwOnEndOfStream: false);
        Stream raw = new PrefixedStream(head.AsMemory(0, n), layer);
        Stream archive = raw;
        if (n >= 2 && head[0] == 0x1f && head[1] == 0x8b) archive = new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true);
        else if (n == 4 && head is [0x28, 0xb5, 0x2f, 0xfd]) archive = new ZstandardStream(raw, CompressionMode.Decompress, leaveOpen: true);
        try
        {
            tree.Apply(archive);
            // What follows the archive's end is read too: a layer's digest is of all of it.
            archive.CopyTo(Stream.Null);
            raw.CopyTo(Stream.Null);
        }
        finally
        {
            if (archive != raw) archive.Dispose();
        }
    }

    // --- image files: OCI layouts and Docker archives ---

    internal sealed record ImageSource(byte[] Config, List<Func<Stream>> Layers);

    internal static string DigestHex(string digest)
    {
        if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 7 + 64 || digest.AsSpan(7).ContainsAnyExcept("0123456789abcdefABCDEF"))
            throw new InvalidDataException($"oci: \"{digest}\" is not a sha256 digest");
        return digest[7..].ToLowerInvariant();
    }

    internal static string DigestOf(ReadOnlySpan<byte> b) => "sha256:" + System.Convert.ToHexStringLower(SHA256.HashData(b));

    private static (ImageSource, string) ArchiveSource(ImageFiles f, string name)
    {
        if (f.Exists("index.json"))
        {
            var index = Document(f, "index.json", OciJson.Default.Manifest);
            return LayoutSource(f, index.Doc, 0);
        }
        Exception? mismatch = null;
        foreach (var image in DockerImages(f, name))
        {
            try
            {
                return DockerSource(f, image);
            }
            catch (ImagePlatformException e)
            {
                mismatch = e;
            }
        }
        throw mismatch ?? new InvalidDataException("oci: the archive has no image");
    }

    private static List<DockerManifest> DockerImages(ImageFiles f, string name)
    {
        if (!f.Exists("manifest.json"))
            throw new InvalidDataException($"oci: {name}: neither an OCI image layout (index.json) nor a Docker archive (manifest.json)");
        return Document(f, "manifest.json", OciJson.Default.ListDockerManifest).Doc;
    }

    /// <summary>An image of a Docker archive, keyed by the hash of its configuration and layers.</summary>
    private static (ImageSource, string) DockerSource(ImageFiles f, DockerManifest image)
    {
        var (config, raw) = Document(f, image.Config, OciJson.Default.ConfigDocument);
        if (config.Os != "linux" || config.Architecture != "arm64")
            throw new ImagePlatformException($"the image has no variant for linux/arm64: it is for {config.Os}/{config.Architecture}");
        using var key = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        key.AppendData(Encoding.ASCII.GetBytes($"{raw.Length}\n"));
        key.AppendData(raw);
        var layers = new List<Func<Stream>>();
        foreach (var layer in image.Layers ?? [])
        {
            using (var content = f.Open(layer))
            {
                var buf = new byte[1 << 20];
                long size = 0;
                int got;
                while ((got = content.Read(buf)) > 0)
                {
                    key.AppendData(buf, 0, got);
                    size += got;
                }
                key.AppendData(Encoding.ASCII.GetBytes($"\n{size}\n"));
            }
            string l = layer;
            layers.Add(() => f.Open(l));
        }
        return (new ImageSource(raw, layers), "sha256:" + System.Convert.ToHexStringLower(key.GetHashAndReset()));
    }

    private static (ImageSource, string) LayoutSource(ImageFiles f, ManifestDocument index, int depth)
    {
        if (depth > MaxIndexDepth) throw new InvalidDataException("oci: indexes nested too deeply");
        var chosen = PlatformOf(index);
        var m = BlobDocument(f, chosen.Digest, OciJson.Default.ManifestDocument).Doc;
        if (m.Manifests is { Count: > 0 }) return LayoutSource(f, m, depth + 1);
        if (m.Config is null) throw new InvalidDataException("oci: a manifest without a configuration");
        var raw = BlobDocument(f, m.Config.Digest, OciJson.Default.ConfigDocument).Raw;
        var layers = new List<Func<Stream>>();
        foreach (var layer in m.Layers ?? [])
        {
            string path = BlobPath(layer.Digest);
            string digest = layer.Digest;
            layers.Add(() => new VerifiedStream(f.Open(path), DigestHex(digest)));
        }
        return (new ImageSource(raw, layers), chosen.Digest);
    }

    internal static Descriptor PlatformOf(ManifestDocument index)
    {
        var unnamed = new List<Descriptor>();
        foreach (var m in index.Manifests ?? [])
        {
            if (m.Platform is null) unnamed.Add(m);
            else if (m.Platform.Os == "linux" && m.Platform.Architecture == "arm64") return m;
        }
        if (unnamed.Count == 1) return unnamed[0];
        throw new ImagePlatformException("the image has no variant for linux/arm64");
    }

    private static string BlobPath(string digest) => "blobs/sha256/" + DigestHex(digest);

    private static (T Doc, byte[] Raw) Document<T>(ImageFiles f, string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        byte[] raw;
        using (var r = f.Open(name))
        {
            var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = r.Read(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxDocument) throw new InvalidDataException($"oci: {name} is larger than an image's documents are");
            }
            raw = ms.ToArray();
        }
        try
        {
            return (JsonSerializer.Deserialize(raw, type) ?? throw new InvalidDataException($"oci: {name} is empty"), raw);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"oci: {name}: {e.Message}", e);
        }
    }

    private static (T Doc, byte[] Raw) BlobDocument<T>(ImageFiles f, string digest, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        string name = BlobPath(digest);
        var d = Document(f, name, type);
        if (DigestOf(d.Raw) != digest.ToLowerInvariant()) throw new InvalidDataException($"oci: {name} is not the content of its digest");
        return d;
    }
}

/// <summary>The files of an image: a directory, or a tar archive of one.</summary>
internal abstract class ImageFiles : IDisposable
{
    public abstract bool Exists(string name);
    public abstract Stream Open(string name);
    public virtual void Dispose() { }

    public static ImageFiles OpenPath(string path)
    {
        if (Directory.Exists(path)) return new DirectoryFiles(Path.GetFullPath(path));
        return new ArchiveFiles(path);
    }

    private sealed class DirectoryFiles(string root) : ImageFiles
    {
        private string Resolve(string name)
        {
            // Names come from the image's own documents: none may lead out of the directory.
            var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
            if (parts.Length == 0 || parts.Any(p => p == "..")) throw new InvalidDataException($"oci: \"{name}\" leaves the image's directory");
            string full = Path.Combine([root, .. parts]);
            if (new FileInfo(full).LinkTarget is not null) throw new InvalidDataException($"oci: \"{name}\" is a symbolic link");
            return full;
        }

        public override bool Exists(string name) => File.Exists(Resolve(name)) || Directory.Exists(Resolve(name));
        public override Stream Open(string name) => new FileStream(Resolve(name), FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private sealed class ArchiveFiles : ImageFiles
    {
        private readonly string _path;
        private readonly Dictionary<string, (long Start, long Length)> _at = new(StringComparer.Ordinal);

        public ArchiveFiles(string path)
        {
            _path = path;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new TarReader(file, leaveOpen: true);
            while (reader.NextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                // Where the entry's data starts in the archive (the reader may have moved past it).
                _at[Clean(entry.Name)] = (entry.DataOffset, entry.Length);
            }
        }

        private static string Clean(string name)
            => string.Join('/', name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."));

        public override bool Exists(string name) => _at.ContainsKey(Clean(name));

        public override Stream Open(string name)
        {
            if (!_at.TryGetValue(Clean(name), out var at)) throw new FileNotFoundException($"oci: the archive has no {name}", name);
            var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            file.Position = at.Start;
            return new WindowStream(file, at.Start + at.Length) { Start = at.Start };
        }
    }
}

/// <summary>A read-only stream of its own, of the first length bytes that readAt reads (positional reads).</summary>
internal sealed class ReadAtStream(OciImage.ReadAt readAt, long length) : Stream
{
    private long _position;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= length) return 0;
        int n = readAt(buffer[..(int)Math.Min(buffer.Length, length - _position)], _position);
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
        => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A read-only window of a seekable stream, from <see cref="Start"/> to an end; disposes the stream.</summary>
internal sealed class WindowStream(Stream inner, long end) : Stream
{
    private long _start;
    public long Start
    {
        get => _start;
        init
        {
            _start = value;
            inner.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long left = end - inner.Position;
        if (left <= 0) return 0;
        return inner.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long to = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };
        if (to < 0) throw new IOException("seek before the start");
        Position = to;
        return to;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => end - _start;
    public override long Position { get => inner.Position - _start; set => inner.Position = _start + value; }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Bytes already read from a stream, then the rest of it.</summary>
internal sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
{
    private ReadOnlyMemory<byte> _prefix = prefix;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_prefix.Length > 0)
        {
            int n = Math.Min(buffer.Length, _prefix.Length);
            _prefix.Span[..n].CopyTo(buffer);
            _prefix = _prefix[n..];
            return n;
        }
        return rest.Read(buffer);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A blob on its way in: its end is an error unless what came is the content of its digest.</summary>
internal sealed class VerifiedStream(Stream body, string wantHex) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _checked;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = body.Read(buffer);
        if (n > 0) _hash.AppendData(buffer[..n]);
        else if (buffer.Length > 0 && !_checked)
        {
            _checked = true;
            if (System.Convert.ToHexStringLower(_hash.GetHashAndReset()) != wantHex)
                throw new InvalidDataException($"a blob is not the content of its digest sha256:{wantHex}");
        }
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            body.Dispose();
            _hash.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Linux's signal numbers (arm64), by the names images use.</summary>
internal static class Signals
{
    private static readonly string[] Names =
    [
        "", "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV", "USR2", "PIPE", "ALRM",
        "TERM", "STKFLT", "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ", "VTALRM", "PROF", "WINCH",
        "IO", "PWR", "SYS",
    ];

    /// <summary>A signal's name ("TERM"), or its number as text when it has none here.</summary>
    public static string Name(int signal)
        => signal > 0 && signal < Names.Length ? Names[signal] : signal.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A signal's number from "SIGTERM", "TERM" or "15"; null for none.</summary>
    public static int? Parse(string s)
    {
        if (int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n))
            return n is > 0 and <= 64 ? n : null;
        string name = s.ToUpperInvariant();
        if (name.StartsWith("SIG", StringComparison.Ordinal)) name = name[3..];
        int i = Array.IndexOf(Names, name);
        return i > 0 ? i : null;
    }
}

// --- JSON documents ---

internal sealed class Platform
{
    [JsonPropertyName("architecture")] public string? Architecture { get; set; }
    [JsonPropertyName("os")] public string? Os { get; set; }
}

internal sealed class Descriptor
{
    [JsonPropertyName("mediaType")] public string? MediaType { get; set; }
    [JsonPropertyName("digest")] public string Digest { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("platform")] public Platform? Platform { get; set; }
    [JsonPropertyName("annotations")] public Dictionary<string, string>? Annotations { get; set; }
}

internal sealed class ManifestDocument
{
    [JsonPropertyName("mediaType")] public string? MediaType { get; set; }
    [JsonPropertyName("config")] public Descriptor? Config { get; set; }
    [JsonPropertyName("layers")] public List<Descriptor>? Layers { get; set; }
    [JsonPropertyName("manifests")] public List<Descriptor>? Manifests { get; set; }
}

internal sealed class DockerManifest
{
    public string Config { get; set; } = "";
    public List<string>? RepoTags { get; set; }
    public List<string>? Layers { get; set; }
}

internal sealed class ConfigDocument
{
    [JsonPropertyName("architecture")] public string? Architecture { get; set; }
    [JsonPropertyName("os")] public string? Os { get; set; }
    [JsonPropertyName("config")] public ContainerConfig? Config { get; set; }

    internal sealed class ContainerConfig
    {
        public string? User { get; set; }
        public List<string>? Env { get; set; }
        public List<string>? Entrypoint { get; set; }
        public List<string>? Cmd { get; set; }
        public string? WorkingDir { get; set; }
        public Dictionary<string, JsonElement>? ExposedPorts { get; set; }
        public Dictionary<string, JsonElement>? Volumes { get; set; }
        public string? StopSignal { get; set; }
        public HealthcheckDocument? Healthcheck { get; set; }
    }

    internal sealed class HealthcheckDocument
    {
        public List<string>? Test { get; set; }
        public long Interval { get; set; }
        public long Timeout { get; set; }
        public long StartPeriod { get; set; }
        public int Retries { get; set; }
    }
}

/// <summary>The configuration in a converted image's trailer: go-linux's ImageConfig as Go's JSON has it (durations in nanoseconds).</summary>
internal sealed class TrailerConfig
{
    public List<string>? Entrypoint { get; set; }
    public List<string>? Cmd { get; set; }
    public List<string>? Env { get; set; }
    public string? WorkingDir { get; set; }
    public string? User { get; set; }
    public List<string>? ExposedPorts { get; set; }
    public List<string>? Volumes { get; set; }
    public int StopSignal { get; set; }
    public ConfigDocument.HealthcheckDocument? Healthcheck { get; set; }

    public ImageConfig ToImageConfig() => new()
    {
        Entrypoint = Entrypoint ?? [],
        Cmd = Cmd ?? [],
        Env = Env ?? [],
        WorkingDir = WorkingDir ?? "",
        User = User ?? "",
        ExposedPorts = ExposedPorts ?? [],
        Volumes = Volumes ?? [],
        StopSignal = StopSignal,
        Healthcheck = Healthcheck is { Test: { Count: > 0 } t } h
            ? new ImageHealthcheck(t, TimeSpan.FromTicks(h.Interval / 100), TimeSpan.FromTicks(h.Timeout / 100), TimeSpan.FromTicks(h.StartPeriod / 100), h.Retries)
            : null,
    };

    public static TrailerConfig From(ImageConfig c) => new()
    {
        Entrypoint = c.Entrypoint.Count > 0 ? [.. c.Entrypoint] : null,
        Cmd = c.Cmd.Count > 0 ? [.. c.Cmd] : null,
        Env = c.Env.Count > 0 ? [.. c.Env] : null,
        WorkingDir = c.WorkingDir,
        User = c.User,
        ExposedPorts = c.ExposedPorts.Count > 0 ? [.. c.ExposedPorts] : null,
        Volumes = c.Volumes.Count > 0 ? [.. c.Volumes] : null,
        StopSignal = c.StopSignal,
        Healthcheck = c.Healthcheck is { } h
            ? new ConfigDocument.HealthcheckDocument { Test = [.. h.Test], Interval = h.Interval.Ticks * 100, Timeout = h.Timeout.Ticks * 100, StartPeriod = h.StartPeriod.Ticks * 100, Retries = h.Retries }
            : null,
    };
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(ManifestDocument))]
[JsonSerializable(typeof(List<DockerManifest>), TypeInfoPropertyName = "ListDockerManifest")]
[JsonSerializable(typeof(ConfigDocument))]
[JsonSerializable(typeof(TrailerConfig))]
[JsonSerializable(typeof(OciImage.ReferenceRecord))]
internal sealed partial class OciJson : JsonSerializerContext
{
    public System.Text.Json.Serialization.Metadata.JsonTypeInfo<ManifestDocument> Manifest => ManifestDocument;
}
