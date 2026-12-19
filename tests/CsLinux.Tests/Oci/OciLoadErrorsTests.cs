using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's oci/load_errors_test.go.</summary>
public sealed class OciLoadErrorsTests : OciTestBase
{
    private static byte[] Json(JsonNode n) => Encoding.UTF8.GetBytes(n.ToJsonString());

    /// <summary>Writes files, by their slash-separated paths, in a directory of the test's.</summary>
    private string DirectoryOf(Dictionary<string, byte[]> files)
    {
        string root = NewDir(Dir, "files-");
        foreach (var (name, content) in files)
        {
            string path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, content);
        }
        return root;
    }

    /// <summary>An OCI image layout as it is given: an index, and blobs by their digests whatever they hold.</summary>
    private string LayoutOf(byte[]? index, Dictionary<string, byte[]>? blobs)
    {
        var files = new Dictionary<string, byte[]> { ["oci-layout"] = "{\"imageLayoutVersion\":\"1.0.0\"}"u8.ToArray() };
        if (index is not null) files["index.json"] = index;
        foreach (var (d, b) in blobs ?? []) files["blobs/sha256/" + d["sha256:".Length..]] = b;
        return DirectoryOf(files);
    }

    /// <summary>Points to a manifest or an index, for a platform ("linux/arm64") or, with "", for none.</summary>
    private static JsonObject DescriptorOf(string digest, string platform)
    {
        var d = new JsonObject { ["mediaType"] = "application/vnd.oci.image.manifest.v1+json", ["digest"] = digest, ["size"] = 0 };
        if (platform.IndexOf('/') is var slash and > 0) d["platform"] = new JsonObject { ["os"] = platform[..slash], ["architecture"] = platform[(slash + 1)..] };
        return d;
    }

    private static byte[] IndexOf(params JsonObject[] manifests)
        => Json(new JsonObject { ["schemaVersion"] = 2, ["mediaType"] = "application/vnd.oci.image.index.v1+json", ["manifests"] = new JsonArray([.. manifests]) });

    private static byte[] ManifestOf(string config, params string[] layers) => Json(new JsonObject
    {
        ["schemaVersion"] = 2,
        ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
        ["config"] = new JsonObject { ["mediaType"] = "application/vnd.oci.image.config.v1+json", ["digest"] = config, ["size"] = 0 },
        ["layers"] = new JsonArray([.. layers.Select(l => (JsonNode)new JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+gzip", ["digest"] = l, ["size"] = 0 })]),
    });

    /// <summary>The digests of an image's configuration and its one layer.</summary>
    private static (string Config, string Layer) PartsOf(Image image)
    {
        var m = JsonNode.Parse(image.Blobs[image.Manifest])!;
        return (m["config"]!["digest"]!.GetValue<string>(), m["layers"]![0]!["digest"]!.GetValue<string>());
    }

    /// <summary>An image that failed leaves no file in the cache, whole or in part.</summary>
    private static void CacheIsEmpty(OciOptions o, string what)
    {
        var left = Directory.EnumerateFileSystemEntries(o.CacheDirectory!).Select(Path.GetFileName).Where(n => n != "references").ToList();
        Assert.True(left.Count == 0, $"{what}: the cache has {string.Join(", ", left)}");
    }

    /// <summary>Whether e or an exception it wraps is a T.</summary>
    private static bool Has<T>(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is T) return true;
        return false;
    }

    private static Dictionary<string, byte[]> Merge(params Dictionary<string, byte[]>[] all)
    {
        var d = new Dictionary<string, byte[]>();
        foreach (var m in all)
            foreach (var (k, v) in m) d[k] = v;
        return d;
    }

    // An index whose manifests name no platform has one image, which is the one taken; of two such
    // images there is none to choose.
    [Fact]
    public void LoadTakesTheOnlyImageOfAnIndexWithoutPlatforms()
    {
        var image = Plain("unnamed");
        Assert.Equal(["unnamed"], Load(LayoutOf(IndexOf(DescriptorOf(image.Manifest, "")), image.Blobs), NewOptions()).Config.Cmd);

        var other = Plain("another");
        var opts = NewOptions();
        string two = LayoutOf(IndexOf(DescriptorOf(image.Manifest, ""), DescriptorOf(other.Manifest, "")), Merge(image.Blobs, other.Blobs));
        Assert.Throws<ImagePlatformException>(() => Load(two, opts));
        CacheIsEmpty(opts, "two images without platforms");
    }

    // An index may name another index for a platform, as tools that build for several platforms
    // write one: Load follows it to the image. A chain of indexes deeper than any tool writes is
    // refused.
    [Fact]
    public void LoadFollowsAnIndexOfIndexes()
    {
        var image = Plain("nested");
        var (inner, blobs) = Index(("linux/arm64", image));
        blobs[DigestOf(inner)] = inner;
        Assert.Equal(["nested"], Load(LayoutOf(IndexOf(DescriptorOf(DigestOf(inner), "linux/arm64")), blobs), NewOptions()).Config.Cmd);

        // Each index of the chain names the one before.
        string next = DigestOf(inner);
        for (int i = 0; i < 10; i++)
        {
            var index = IndexOf(DescriptorOf(next, "linux/arm64"));
            next = DigestOf(index);
            blobs[next] = index;
        }
        var opts = NewOptions();
        Assert.ThrowsAny<Exception>(() => Load(LayoutOf(IndexOf(DescriptorOf(next, "linux/arm64")), blobs), opts));
        CacheIsEmpty(opts, "a chain of eleven indexes");
    }

    public static TheoryData<string> BrokenLayouts =>
    [
        "an index.json that is a directory", "an index.json larger than an image's documents are", "an index.json that is not JSON",
        "a manifest named by a digest that is not SHA-256's", "a missing manifest", "a manifest that is not the content of its digest",
        "a layer named by a digest that is not SHA-256's", "a missing layer", "a layer shorter than a header that is not its digest's",
        "a layer that starts as gzip's do and is not gzip", "a configuration for another processor than the index says",
    ];

    /// <summary>A JSON object of a document with a member that makes it larger than an image's documents may be (8 MiB).</summary>
    private static byte[] Padded(byte[] doc)
    {
        int end = Array.LastIndexOf(doc, (byte)'}');
        return [.. doc[..end], .. ",\"padding\":\""u8, .. Enumerable.Repeat((byte)'a', 8 << 20), .. "\"}"u8];
    }

    // Load refuses an OCI image layout whose documents or blobs are not what they have to be, and
    // says why; the cache is left without a file of it.
    [Theory]
    [MemberData(nameof(BrokenLayouts))]
    public void LoadRefusesABrokenLayout(string name)
    {
        var image = Plain("broken");
        var (config, layer) = PartsOf(image);
        byte[] Index_(string manifest) => IndexOf(DescriptorOf(manifest, "linux/arm64"));
        // The image's layout with another manifest and more blobs.
        string WithManifest(byte[] manifest, Dictionary<string, byte[]>? more = null)
        {
            var blobs = Merge(image.Blobs, more ?? []);
            blobs[DigestOf(manifest)] = manifest;
            return LayoutOf(Index_(DigestOf(manifest)), blobs);
        }
        // A layer that starts as gzip's do, with a header that is not one.
        byte[] notGzip = [0x1f, 0x8b, 0xff, 0xff, 0, 0, 0, 0, 0, 0, 0, 0];
        var amd64 = Json(Config("amd64"));
        string other = DigestOf("other content"u8.ToArray());
        (string Path, Func<Exception, bool>? Kind) c = name switch
        {
            "an index.json that is a directory" => (IndexIsADirectory(image), e => e is UnauthorizedAccessException or IOException),
            "an index.json larger than an image's documents are" => (LayoutOf(Padded(Index_(image.Manifest)), image.Blobs), null),
            "an index.json that is not JSON" => (LayoutOf("not JSON"u8.ToArray(), image.Blobs), Has<JsonException>),
            "a manifest named by a digest that is not SHA-256's" => (LayoutOf(Index_("sha256:abc"), image.Blobs), null),
            "a missing manifest" => (LayoutOf(Index_(image.Manifest), null), e => Has<FileNotFoundException>(e) || Has<DirectoryNotFoundException>(e)),
            "a manifest that is not the content of its digest" => (LayoutOf(Index_(image.Manifest), new() { [image.Manifest] = "{}"u8.ToArray() }), null),
            "a layer named by a digest that is not SHA-256's" => (WithManifest(ManifestOf(config, "md5:abc")), null),
            "a missing layer" => (WithManifest(ManifestOf(config, other)), Has<FileNotFoundException>),
            "a layer shorter than a header that is not its digest's" => (WithManifest(ManifestOf(config, other), new() { [other] = "ab"u8.ToArray() }), null),
            "a layer that starts as gzip's do and is not gzip" => (WithManifest(ManifestOf(config, DigestOf(notGzip)), new() { [DigestOf(notGzip)] = notGzip }), Has<InvalidDataException>),
            _ => (WithManifest(ManifestOf(DigestOf(amd64), layer), new() { [DigestOf(amd64)] = amd64 }), Has<ImagePlatformException>),
        };
        var opts = NewOptions();
        var e = Record.Exception(() => Load(c.Path, opts));
        Assert.True(e is not null, $"{name}: loaded");
        Assert.True(c.Kind?.Invoke(e) ?? true, $"{name}: {e}, an error of another kind");
        CacheIsEmpty(opts, name);
    }

    private string IndexIsADirectory(Image image)
    {
        string path = LayoutOf(null, image.Blobs);
        Directory.CreateDirectory(Path.Combine(path, "index.json"));
        return path;
    }

    public static TheoryData<string> BrokenDockerArchives =>
    [
        "a manifest.json that is not JSON", "a manifest.json without images", "a missing configuration",
        "an image for another processor only", "a missing layer", "a layer that is a directory",
    ];

    // Load refuses an archive in Docker's older format, here as a directory, whose manifest.json does
    // not lead to an image for a machine.
    [Theory]
    [MemberData(nameof(BrokenDockerArchives))]
    public void LoadRefusesABrokenDockerArchive(string name)
    {
        var arm64 = Json(Config());
        var amd64 = Json(Config("amd64"));
        var layer = Layer(File("content", "x"));
        byte[] Manifest(string config, params string[] layers)
            => Json(new JsonArray(new JsonObject { ["Config"] = config, ["Layers"] = new JsonArray([.. layers.Select(l => (JsonNode)l)]) }));
        (Dictionary<string, byte[]> Files, Func<Exception, bool>? Kind) c = name switch
        {
            "a manifest.json that is not JSON" => (new() { ["manifest.json"] = "["u8.ToArray() }, Has<JsonException>),
            "a manifest.json without images" => (new() { ["manifest.json"] = "[]"u8.ToArray() }, null),
            "a missing configuration" => (new() { ["manifest.json"] = Manifest("config.json", "layer.tar") }, Has<FileNotFoundException>),
            "an image for another processor only" => (new() { ["manifest.json"] = Manifest("config.json", "layer.tar"), ["config.json"] = amd64, ["layer.tar"] = layer }, Has<ImagePlatformException>),
            "a missing layer" => (new() { ["manifest.json"] = Manifest("config.json", "layer.tar"), ["config.json"] = arm64 }, Has<FileNotFoundException>),
            _ => (new() { ["manifest.json"] = Manifest("config.json", "layer"), ["config.json"] = arm64, ["layer/file"] = layer }, e => e is UnauthorizedAccessException or IOException),
        };
        var opts = NewOptions();
        var e = Record.Exception(() => Load(DirectoryOf(c.Files), opts));
        Assert.True(e is not null, $"{name}: loaded");
        Assert.True(c.Kind?.Invoke(e) ?? true, $"{name}: {e}, an error of another kind");
        CacheIsEmpty(opts, name);
    }
}
