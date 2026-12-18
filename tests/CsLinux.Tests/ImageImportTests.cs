using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Engine;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// Images brought in from other container engines: archives as <c>docker save</c> and
/// <c>podman save</c> write them (<see cref="OciImage.LoadArchive"/>), an engine's API
/// (<see cref="OciImage.ImportAsync"/>), and <c>docker load</c> through the engine API.
/// </summary>
public sealed class ImageImportTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-import-").FullName;
    private OciOptions Options => new() { CacheDirectory = Path.Combine(_temp, "cache") };

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static Dictionary<string, object> Config(string arch, string greeting) => new()
    {
        ["architecture"] = arch,
        ["os"] = "linux",
        ["config"] = new Dictionary<string, object> { ["Env"] = new[] { "GREETING=" + greeting }, ["Cmd"] = new[] { "/bin/true" } },
    };

    private static byte[] SmallLayer(string text) => TestImages.Layer(tar =>
    {
        TestImages.Dir(tar, "etc");
        TestImages.File(tar, "etc/greeting", Encoding.UTF8.GetBytes(text));
    });

    /// <summary>A Docker archive (manifest.json) of the given images, each with its tags, as a tar.</summary>
    private static byte[] DockerArchive(params (string Arch, string Greeting, string[] Tags)[] images)
    {
        var ms = new MemoryStream();
        using (var tar = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
        {
            var manifest = new List<object>();
            foreach (var (arch, greeting, tags) in images)
            {
                var config = JsonSerializer.SerializeToUtf8Bytes(Config(arch, greeting));
                var layer = SmallLayer(greeting);
                string configName = "blobs/sha256/" + Convert.ToHexStringLower(SHA256.HashData(config));
                string layerName = "blobs/sha256/" + Convert.ToHexStringLower(SHA256.HashData(layer));
                TestImages.File(tar, configName, config);
                TestImages.File(tar, layerName, layer);
                manifest.Add(new Dictionary<string, object> { ["Config"] = configName, ["RepoTags"] = tags, ["Layers"] = new[] { layerName } });
            }
            TestImages.File(tar, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        }
        return ms.ToArray();
    }

    /// <summary>An OCI layout of one linux/arm64 image named as containerd names one, as a tar.</summary>
    private byte[] LayoutArchive(string name)
    {
        string dir = Path.Combine(_temp, "layout-" + Guid.NewGuid().ToString("N"));
        TestImages.WriteLayout(dir, Config("arm64", "from a layout"), SmallLayer("from a layout"));
        var index = JsonNode.Parse(File.ReadAllBytes(Path.Combine(dir, "index.json")))!;
        index["manifests"]![0]!["annotations"] = new JsonObject
        {
            ["io.containerd.image.name"] = name,
            ["org.opencontainers.image.ref.name"] = "latest",
        };
        File.WriteAllText(Path.Combine(dir, "index.json"), index.ToJsonString());
        var ms = new MemoryStream();
        TarFile.CreateFromDirectory(dir, ms, includeBaseDirectory: false);
        return ms.ToArray();
    }

    private static byte[] Gzip(byte[] b)
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(b);
        return ms.ToArray();
    }

    [Fact]
    public async Task ADockerArchiveLoadsWithItsTagsAndPassesOverOtherPlatforms()
    {
        var archive = DockerArchive(("amd64", "x64", ["example/app:x64"]), ("arm64", "arm", ["example/app:1", "registry.local:5000/app:v2"]));
        var loaded = Assert.Single(await OciImage.LoadArchiveAsync(new MemoryStream(Gzip(archive)), Options));
        Assert.Equal(["example/app:1", "registry.local:5000/app:v2"], loaded.References);
        using (var image = OciImage.Open("example/app:1", Options))
        {
            Assert.Equal(loaded.Id, image.Id);
            Assert.Equal(["GREETING=arm"], image.Config.Env);
        }
        using (var image = OciImage.Open("docker.io/example/app:1", Options)) Assert.Equal(loaded.Id, image.Id);
        Assert.Throws<FileNotFoundException>(() => OciImage.Open("example/app:x64", Options));
        var listed = Assert.Single(OciImage.List(Options));
        Assert.Equal(["example/app:1", "registry.local:5000/app:v2"], listed.References);
        // Nothing of the load is left in the cache but the image.
        Assert.Empty(Directory.GetFiles(Path.Combine(_temp, "cache"), "*.part"));
    }

    [Fact]
    public async Task ATagMovesToTheImageLoadedLast()
    {
        var first = Assert.Single(await OciImage.LoadArchiveAsync(new MemoryStream(DockerArchive(("arm64", "one", ["app:latest"]))), Options));
        var second = Assert.Single(await OciImage.LoadArchiveAsync(new MemoryStream(DockerArchive(("arm64", "two", ["app"]))), Options));
        Assert.NotEqual(first.Id, second.Id);
        using var image = OciImage.Open("app", Options);
        Assert.Equal(second.Id, image.Id);
    }

    [Fact]
    public async Task AnOciLayoutTarTakesContainerdsName()
    {
        var loaded = Assert.Single(await OciImage.LoadArchiveAsync(new MemoryStream(LayoutArchive("docker.io/library/alpine:3.21")), Options));
        Assert.Equal(["docker.io/library/alpine:3.21"], loaded.References);
        using var image = OciImage.Open("alpine:3.21", Options);
        Assert.Equal(loaded.Id, image.Id);
    }

    [Fact]
    public async Task AnArchiveWithNoArm64ImageIsAPlatformError()
    {
        var e = await Assert.ThrowsAsync<ImagePlatformException>(() => OciImage.LoadArchiveAsync(new MemoryStream(DockerArchive(("amd64", "x64", ["app:x64"]))), Options));
        Assert.Contains("linux/amd64", e.Message);
        Assert.Empty(OciImage.List(Options));
    }

    [Fact]
    public void EngineHostsFollowTheEnvironmentOrTheEnginesSocket()
    {
        Assert.Matches("^(unix|npipe|tcp)://", OciImage.EngineHost("docker"));
        Assert.Matches("^(unix|npipe|tcp)://", OciImage.EngineHost("podman"));
        Assert.Throws<ArgumentException>(() => OciImage.EngineHost("containerd"));
    }

    /// <summary>
    /// An engine's API on a socket that answers <c>GET /images/get</c> with one archive (or 404
    /// for another name), and records the requests' targets.
    /// </summary>
    private sealed class FakeEngine : IDisposable
    {
        private readonly Socket _listener;
        private readonly byte[] _archive;
        private readonly string _name;
        public List<string> Targets { get; } = [];
        public string Host { get; }

        public FakeEngine(byte[] archive, string name, bool unix, string temp)
        {
            _archive = archive;
            _name = name;
            if (unix)
            {
                string path = Path.Combine(temp, "engine.sock");
                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(path));
                Host = "unix://" + path;
            }
            else
            {
                _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                Host = "tcp://" + _listener.LocalEndPoint;
            }
            _listener.Listen();
            _ = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (true)
            {
                Socket c;
                try
                {
                    c = await _listener.AcceptAsync();
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    return;
                }
                using var s = new NetworkStream(c, ownsSocket: true);
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await s.ReadAsync(one) == 1) head.Append((char)one[0]);
                string target = head.ToString().Split(' ')[1];
                lock (Targets) Targets.Add(target);
                var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://e" + target).Query);
                byte[] body;
                string status;
                if (query["names"] == _name)
                    (status, body) = ("200 OK", _archive);
                else
                    (status, body) = ("404 Not Found", Encoding.UTF8.GetBytes($"{{\"message\":\"reference does not exist: {query["names"]}\"}}"));
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/x-tar\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                await s.WriteAsync(body);
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImagesComeFromAnEnginesApi(bool unix)
    {
        if (unix && OperatingSystem.IsWindows()) return;
        using var engine = new FakeEngine(DockerArchive(("arm64", "engine", ["myapp:dev"])), "myapp:dev", unix, _temp);
        var loaded = Assert.Single(await OciImage.ImportAsync("myapp:dev", engine.Host, Options));
        Assert.Equal(["myapp:dev"], loaded.References);
        using (var image = OciImage.Open("myapp:dev", Options)) Assert.Equal(["GREETING=engine"], image.Config.Env);
        string target = Assert.Single(engine.Targets);
        Assert.StartsWith("/images/get?", target);
        Assert.Contains("platform=" + Uri.EscapeDataString("{\"os\":\"linux\",\"architecture\":\"arm64\"}"), target);

        var e = await Assert.ThrowsAsync<FileNotFoundException>(() => OciImage.ImportAsync("nothere", engine.Host, Options));
        Assert.Contains("reference does not exist: nothere", e.Message);
    }

    [Fact]
    public async Task AnEngineIsReachedOnlyByItsOwnSchemes()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => OciImage.ImportAsync("alpine", "ssh://user@host", Options));
        await Assert.ThrowsAsync<ArgumentException>(() => OciImage.ImportAsync("alpine", "https://host", Options));
        await Assert.ThrowsAsync<ArgumentException>(() => OciImage.ImportAsync("alpine&names=other", "tcp://127.0.0.1:1", Options));
    }

    [Fact]
    public async Task DockerLoadThroughTheEngineApi()
    {
        using var daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions { Images = Options, Network = new NetworkConfig(), VolumeDirectory = Path.Combine(_temp, "volumes") });
        using var http = new HttpClient { BaseAddress = new Uri("http://" + daemon.Host["tcp://".Length..] + "/v1.47/") };
        var r = await http.PostAsync("images/load?quiet=1", new ByteArrayContent(DockerArchive(("arm64", "loaded", ["loaded/app:1"]))));
        string said = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, said);
        Assert.Equal("Loaded image: loaded/app:1\n", JsonNode.Parse(said.Split('\n')[0])!["stream"]!.GetValue<string>());
        var images = JsonNode.Parse(await http.GetStringAsync("images/json"))!.AsArray();
        Assert.Equal("loaded/app:1", Assert.Single(images)!["RepoTags"]![0]!.GetValue<string>());

        r = await http.PostAsync("images/load", new ByteArrayContent(DockerArchive(("amd64", "x64", ["x64:1"]))));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("linux/amd64", await r.Content.ReadAsStringAsync());
    }
}
