using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's oci/load_test.go.</summary>
public sealed class OciLoadTests : OciTestBase
{
    [Fact]
    public async Task LoadTakesTheVariantForTheMachine()
    {
        string path = Layout(Dir, ("linux/amd64", Small("for amd64\n", "amd64")), ("linux/arm64", Small("for arm64\n")));
        var vm = Boot(Load(path, NewOptions()));
        Assert.Equal("for arm64\n", await Sh(vm, "cat /content"));

        // An image without a variant for a machine is refused, with the reason.
        string other = Layout(Dir, ("linux/amd64", Small("x", "amd64")));
        Assert.Throws<ImagePlatformException>(() => Load(other, NewOptions()));
    }

    [Fact]
    public async Task LoadReadsADockerArchive()
    {
        // The archive format of older Docker versions: manifest.json names the configuration and
        // the layers, which are not compressed.
        var lower = Layer([.. Tools(), File("content", "lower\n"), File("removed", "x")]);
        var upper = Layer(File("content", "upper\n"), File(".wh.removed", ""));
        var config = Config(section: new JsonObject { ["Cmd"] = new JsonArray("/bin/cat", "/content") });
        var manifest = new JsonArray(new JsonObject { ["Config"] = "config.json", ["RepoTags"] = new JsonArray("test:latest"), ["Layers"] = new JsonArray("one/layer.tar", "two/layer.tar") });
        string path = Path.Combine(Dir, "docker.tar");
        using (var f = System.IO.File.Create(path))
        using (var w = new TarWriter(f, TarEntryFormat.Pax))
            foreach (var (name, content) in new[] { ("manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString())), ("config.json", Encoding.UTF8.GetBytes(config.ToJsonString())), ("one/layer.tar", lower), ("two/layer.tar", upper) })
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content), Mode = (UnixFileMode)0x1A4 });
        var vm = Boot(Load(path, NewOptions()));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var said = await vm.ExecAsync(vm.EntrypointCommand(), cts.Token);
        Assert.Equal((0, "upper\n"), (said.ExitCode, said.Stdout));
        Assert.Contains("No such file", await Sh(vm, "ls /removed 2>&1 || true"));
    }

    [Fact]
    public void LoadConvertsAnImageOnce()
    {
        var opts = NewOptions();
        string path = LayoutOf(Dir, Small("once\n"));
        var first = Load(path, opts);
        var converted = Converted(opts);
        Assert.Single(converted);
        var before = System.IO.File.GetLastWriteTimeUtc(converted[0]);
        // The same image again, from another place: the cache's file is taken as it is.
        var second = Load(Archived(Dir, path), opts);
        Assert.Equal(converted, Converted(opts));
        Assert.Equal(before, System.IO.File.GetLastWriteTimeUtc(converted[0]));
        Assert.Equal(first.Size, second.Size);
        // Another image has a file of its own.
        Load(LayoutOf(Dir, Small("another\n")), opts);
        Assert.Equal(2, Converted(opts).Length);
    }

    public static TheoryData<string> NoImages => ["a file that is no archive", "an archive without an image", "a missing file", "a layer with a path out of root", "an image without layers' blobs"];

    [Theory]
    [MemberData(nameof(NoImages))]
    public void LoadRefusesWhatIsNoImage(string name)
    {
        string path;
        switch (name)
        {
            case "a file that is no archive":
                path = Path.Combine(Dir, "text");
                System.IO.File.WriteAllText(path, "not an archive");
                break;
            case "an archive without an image": path = Archived(Dir, NewDir(Dir, "empty-")); break;
            case "a missing file": path = Path.Combine(Dir, "absent"); break;
            case "a layer with a path out of root": path = LayoutOf(Dir, Build(Config(), Layer(File("../outside", "x")))); break;
            default:
                var image = Build(Config(), Layer(File("x", "x")));
                path = LayoutOf(Dir, new Image { Blobs = new() { [image.Manifest] = image.Blobs[image.Manifest] }, Manifest = image.Manifest });
                break;
        }
        var e = Record.Exception(() => Load(path, NewOptions()));
        Assert.True(e is not null, $"{name}: loaded");
    }

    [Fact]
    public async Task PullGetsAnImageFromARegistry()
    {
        using var r = new TestRegistry();
        var (raw, blobs) = Index(("linux/amd64", Small("for amd64\n", "amd64")), ("linux/arm64", Small("pulled\n")));
        foreach (var (d, b) in blobs) r.Blobs[d] = b;
        r.Tags["team/app:v1"] = raw;
        var single = Small("private\n");
        r.Add(single);
        r.Tags["private/app:latest"] = single.Blobs[single.Manifest];
        var opts = NewOptions();

        var image = Keep(await OciImage.PullAsync(r.Host + "/team/app:v1", opts));
        var vm = Boot(image);
        Assert.Equal("pulled\n", await Sh(vm, "cat /content"));
        // Pulled again, the registry is asked which image the tag names, and no blob.
        lock (r) r.Asked.Clear();
        (await OciImage.PullAsync(r.Host + "/team/app:v1", opts)).Dispose();
        lock (r) Assert.DoesNotContain(r.Asked.Keys, k => k.StartsWith("blobs ", StringComparison.Ordinal));

        // An image by its digest, a tag left out, and one that takes a user's name and password.
        var me = new OciOptions { CacheDirectory = opts.CacheDirectory, Username = "me", Password = "secret" };
        (await OciImage.PullAsync(r.Host + "/private/app@" + single.Manifest, me)).Dispose();
        // A tag and a digest: the digest names the image, as with docker pull, whatever the tag,
        // and the repository is the name before it.
        lock (r) r.Repositories.Clear();
        (await OciImage.PullAsync(r.Host + "/private/app:anything@" + single.Manifest, me)).Dispose();
        lock (r) Assert.Equal(["private/app"], r.Repositories.Keys);
        (await OciImage.PullAsync(r.Host + "/private/app", me)).Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => OciImage.PullAsync(r.Host + "/private/app", opts));
        await Assert.ThrowsAnyAsync<Exception>(() => OciImage.PullAsync(r.Host + "/team/app:absent", opts));
    }

    [Theory]
    [InlineData("a layer")]
    [InlineData("the configuration")]
    [InlineData("the manifest")]
    public async Task PullRefusesContentThatIsNotItsDigests(string swapped)
    {
        var image = Small("content\n");
        using var r = new TestRegistry();
        r.Add(image);
        foreach (var (d, blob) in r.Blobs.ToList())
        {
            switch (swapped)
            {
                case "a layer" when blob is [0x1f, 0x8b, ..]:
                    r.Blobs[d] = Gzipped(Layer(File("content", "swapped\n")));
                    break;
                case "the configuration" when Encoding.UTF8.GetString(blob).Contains("\"architecture\""):
                    r.Blobs[d] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(blob).Replace("/bin", "/xyz"));
                    break;
            }
        }
        if (swapped == "the manifest") r.Blobs[image.Manifest] = [(byte)' ', .. r.Blobs[image.Manifest]];
        var opts = NewOptions();
        await Assert.ThrowsAnyAsync<Exception>(() => OciImage.PullAsync(r.Host + "/team/app@" + image.Manifest, opts));
        Assert.Empty(Converted(opts));
    }

    [Theory]
    [InlineData("")]
    [InlineData(":tag")]
    [InlineData("name@sha256:short")]
    [InlineData("has space:tag")]
    [InlineData("name:")]
    [InlineData("name:@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("name:has space@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public async Task PullRefusesWhatIsNoReference(string reference)
        => await Assert.ThrowsAnyAsync<Exception>(() => OciImage.PullAsync(reference, NewOptions()));

    // go-linux's TestPullOfPublicImages pulls the images GO_LINUX_TEST_PULL names; here
    // CSLINUX_TEST_PULL. Without the variable it does nothing: the suite needs no network.
    [Fact]
    public async Task PullOfPublicImages()
    {
        var refs = (Environment.GetEnvironmentVariable("CSLINUX_TEST_PULL") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var reference in refs)
        {
            var image = Keep(await OciImage.PullAsync(reference, new OciOptions { CacheDirectory = Environment.GetEnvironmentVariable("CSLINUX_TEST_CACHE") ?? NewOptions().CacheDirectory }));
            var vm = Boot(image, new MachineConfig { MemoryBytes = 512 << 20 });
            await Sh(vm, "cat /etc/os-release; id; pwd; ls / | tr '\\n' ' '");
        }
    }

    [Fact]
    public async Task LoadReadsLayersCompressedWithZstd()
    {
        // The layers of OciKit are gzip's; these were compressed with the zstd command
        // (testdata/layer.tar.zst, from go-linux: one file, hello.txt).
        var compressed = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Oci", "testdata", "layer.tar.zst"));
        var image = Build(Config(), Layer(Tools()));
        var manifest = JsonNode.Parse(image.Blobs[image.Manifest])!.AsObject();
        image.Blobs.Remove(image.Manifest);
        image.Blobs[DigestOf(compressed)] = compressed;
        manifest["layers"]!.AsArray().Add(new JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+zstd", ["digest"] = DigestOf(compressed), ["size"] = compressed.Length });
        var raw = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        image.Manifest = DigestOf(raw);
        image.Blobs[image.Manifest] = raw;
        var vm = Boot(Load(LayoutOf(Dir, image), NewOptions()));
        Assert.StartsWith("ef2dc74aef928ca1d2bac28e9ee173d14b099eceb14acf820ac9e927464ceed3", await Sh(vm, "/bin/busybox sha256sum < /hello.txt"));
    }

    [Fact]
    public async Task CacheListsAndRemovesImages()
    {
        using var r = new TestRegistry();
        var (one, two) = (Small("one\n"), Small("two\n"));
        r.Add(one);
        r.Add(two);
        r.Tags["team/app:v1"] = one.Blobs[one.Manifest];
        r.Tags["team/app:stable"] = one.Blobs[one.Manifest];
        r.Tags["team/other:latest"] = two.Blobs[two.Manifest];
        var opts = NewOptions();
        foreach (var reference in new[] { "/team/app:v1", "/team/app:stable", "/team/other" })
            (await OciImage.PullAsync(r.Host + reference, opts)).Dispose();
        // And one that no reference names.
        Load(LayoutOf(Dir, Small("loaded\n")), opts);

        Dictionary<string, List<string>> Listed()
        {
            var out_ = new Dictionary<string, List<string>>();
            foreach (var image in OciImage.List(opts))
            {
                Assert.True(image.Size > 0 && image.Converted != default && image.Id.Length == 64, $"a listed image: {image}");
                string key = string.Join(' ', image.References);
                (out_.TryGetValue(key, out var l) ? l : out_[key] = []).Add(image.Id);
            }
            return out_;
        }
        string app = $"{r.Host}/team/app:stable {r.Host}/team/app:v1", other = r.Host + "/team/other";
        var got = Listed();
        Assert.True(got.Count == 3 && got.ContainsKey(app) && got.ContainsKey(other) && got.ContainsKey(""), "the cache: " + string.Join(", ", got.Keys));
        // One of an image's two references is removed and the image stays; the other takes the
        // image with it.
        OciImage.Remove(r.Host + "/team/app:v1", opts);
        var after = Listed();
        Assert.True(after.Count == 3 && after.ContainsKey(r.Host + "/team/app:stable"), "after one of two references was removed: " + string.Join(", ", after.Keys));
        OciImage.Remove(r.Host + "/team/app:stable", opts);
        // By the start of its ID, and with its reference.
        string loaded = got[""][0], pulled = got[other][0];
        OciImage.Remove(loaded[..12], opts);
        OciImage.Remove(pulled, opts);
        Assert.Empty(Listed());
        Assert.Throws<FileNotFoundException>(() => OciImage.Remove(r.Host + "/team/app:v1", opts));
        // Pulled again, an image is converted again.
        (await OciImage.PullAsync(r.Host + "/team/other", opts)).Dispose();
        Assert.True(Listed().ContainsKey(other));
    }
}
