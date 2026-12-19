using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's oci/pull_errors_test.go.</summary>
public sealed class OciPullErrorsTests : OciTestBase
{
    private static byte[] Json(JsonNode n) => Encoding.UTF8.GetBytes(n.ToJsonString());

    private static JsonObject DescriptorOf(string digest, string platform) => new()
    {
        ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
        ["digest"] = digest,
        ["size"] = 0,
        ["platform"] = new JsonObject { ["os"] = platform[..platform.IndexOf('/')], ["architecture"] = platform[(platform.IndexOf('/') + 1)..] },
    };

    private static byte[] IndexOf(JsonObject manifest)
        => Json(new JsonObject { ["schemaVersion"] = 2, ["mediaType"] = "application/vnd.oci.image.index.v1+json", ["manifests"] = new JsonArray(manifest) });

    private static byte[] ManifestOf(string config, string layer) => Json(new JsonObject
    {
        ["schemaVersion"] = 2,
        ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
        ["config"] = new JsonObject { ["mediaType"] = "application/vnd.oci.image.config.v1+json", ["digest"] = config, ["size"] = 0 },
        ["layers"] = new JsonArray(new JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+gzip", ["digest"] = layer, ["size"] = 0 }),
    });

    /// <summary>The content of the repository team/app with the image's blobs and its manifest, by its digest and by the tag v1.</summary>
    private static Dictionary<string, byte[]> RepositoryOf(Image image)
    {
        var content = new Dictionary<string, byte[]> { ["team/app/manifests/v1"] = image.Blobs[image.Manifest] };
        foreach (var (d, b) in image.Blobs)
        {
            content["team/app/blobs/" + d] = b;
            content["team/app/manifests/" + d] = b;
        }
        return content;
    }

    private static Dictionary<string, byte[]> With(Dictionary<string, byte[]> content, Dictionary<string, byte[]>? more = null)
    {
        var d = new Dictionary<string, byte[]>(content);
        foreach (var (k, v) in more ?? []) d[k] = v;
        return d;
    }

    /// <summary>The repository's content with the tag v1 naming manifest, and manifest's blob there by its digest.</summary>
    private static Dictionary<string, byte[]> Tagged(Dictionary<string, byte[]> content, byte[] manifest)
        => With(content, new() { ["team/app/manifests/v1"] = manifest, ["team/app/manifests/" + DigestOf(manifest)] = manifest });

    private static Dictionary<string, byte[]> BlobOf(byte[] content) => new() { ["team/app/blobs/" + DigestOf(content)] = content };

    private static byte[] Padded(byte[] doc)
    {
        int end = Array.LastIndexOf(doc, (byte)'}');
        return [.. doc[..end], .. ",\"padding\":\""u8, .. Enumerable.Repeat((byte)'a', 8 << 20), .. "\"}"u8];
    }

    private static bool Has<T>(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is T) return true;
        return false;
    }

    private static void CacheIsEmpty(OciOptions o, string what)
    {
        var left = Directory.EnumerateFileSystemEntries(o.CacheDirectory!).Select(Path.GetFileName).Where(n => n != "references").ToList();
        Assert.True(left.Count == 0, $"{what}: the cache has {string.Join(", ", left)}");
    }

    public static TheoryData<string> BrokenImages =>
    [
        "a missing configuration", "a missing layer", "a manifest larger than a document may be", "a manifest that is not JSON",
        "an index without a variant for the machine", "an index naming a variant by another digest", "indexes nested deeper than any tool writes",
        "a configuration named by another digest", "a configuration larger than a document may be", "a configuration that is not JSON",
        "a configuration for another processor",
    ];

    // Pull refuses an image whose manifests or blobs a registry gives are not what they have to be,
    // and says why; the cache is left without a file of it.
    [Theory]
    [MemberData(nameof(BrokenImages))]
    public async Task PullRefusesABrokenImage(string name)
    {
        var image = Plain("pulled");
        var m = JsonNode.Parse(image.Blobs[image.Manifest])!;
        string config = m["config"]!["digest"]!.GetValue<string>(), layer = m["layers"]![0]!["digest"]!.GetValue<string>();
        var whole = RepositoryOf(image);
        Dictionary<string, byte[]> Without(string key)
        {
            var d = new Dictionary<string, byte[]>(whole);
            d.Remove(key);
            return d;
        }
        var large = Padded(Json(Config()));
        var amd64 = Json(Config("amd64"));
        var notJson = "not JSON"u8.ToArray();
        (Dictionary<string, byte[]> Content, Func<Exception, bool>? Kind) c = name switch
        {
            "a missing configuration" => (Without("team/app/blobs/" + config), null),
            "a missing layer" => (Without("team/app/blobs/" + layer), null),
            "a manifest larger than a document may be" => (Tagged(whole, Padded(ManifestOf(config, layer))), null),
            "a manifest that is not JSON" => (Tagged(whole, notJson), Has<JsonException>),
            "an index without a variant for the machine" => (Tagged(whole, IndexOf(DescriptorOf(image.Manifest, "linux/amd64"))), Has<ImagePlatformException>),
            "an index naming a variant by another digest" => (Tagged(whole, IndexOf(DescriptorOf("md5:abc", "linux/arm64"))), null),
            "indexes nested deeper than any tool writes" => (Chain(whole, image.Manifest), null),
            "a configuration named by another digest" => (Tagged(whole, ManifestOf("md5:abc", layer)), null),
            "a configuration larger than a document may be" => (With(Tagged(whole, ManifestOf(DigestOf(large), layer)), BlobOf(large)), null),
            "a configuration that is not JSON" => (With(Tagged(whole, ManifestOf(DigestOf(notJson), layer)), BlobOf(notJson)), Has<JsonException>),
            _ => (With(Tagged(whole, ManifestOf(DigestOf(amd64), layer)), BlobOf(amd64)), Has<ImagePlatformException>),
        };
        using var server = TestHttp.Content(c.Content);
        var opts = NewOptions();
        var e = await Record.ExceptionAsync(() => OciImage.PullAsync(server.Host + "/team/app:v1", opts));
        Assert.True(e is not null, $"{name}: pulled");
        Assert.True(c.Kind?.Invoke(e) ?? true, $"{name}: {e}, an error of another kind");
        CacheIsEmpty(opts, name);
    }

    /// <summary>A chain of indexes, each naming the one before for the machine, the last tagged v1.</summary>
    private static Dictionary<string, byte[]> Chain(Dictionary<string, byte[]> whole, string manifest)
    {
        var chain = new Dictionary<string, byte[]>(whole);
        string next = manifest;
        for (int i = 0; i < 10; i++)
        {
            var index = IndexOf(DescriptorOf(next, "linux/arm64"));
            next = DigestOf(index);
            chain["team/app/manifests/" + next] = index;
        }
        chain["team/app/manifests/v1"] = chain["team/app/manifests/" + next];
        return chain;
    }

    // A manifest that the registry breaks off is an error, not a shorter manifest.
    [Fact]
    public async Task PullRefusesAManifestCutShort()
    {
        var image = Plain("cut short");
        var manifest = image.Blobs[image.Manifest];
        using var server = new TestHttp(c =>
        {
            // The length said is the whole manifest's; half of it comes, and the connection ends.
            c.Response.ContentLength64 = manifest.Length;
            c.Response.OutputStream.Write(manifest, 0, manifest.Length / 2);
            c.Response.OutputStream.Flush();
            throw new IOException("cut");
        });
        var opts = NewOptions();
        var e = await Record.ExceptionAsync(() => OciImage.PullAsync(server.Host + "/team/app:v1", opts));
        Assert.NotNull(e);
        Assert.True(Has<IOException>(e) || Has<HttpRequestException>(e), e.ToString());
        CacheIsEmpty(opts, "a manifest cut short");
    }

    /// <summary>An address of the host's loopback where nothing listens.</summary>
    private static string ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return $"127.0.0.1:{port}";
    }

    // Pull reports a registry it cannot reach: one whose address is not one, and one that takes no
    // connection.
    [Fact]
    public async Task PullReportsARegistryItCannotReach()
    {
        var opts = NewOptions();
        Assert.NotNull(await Record.ExceptionAsync(() => OciImage.PullAsync("localhost:port/team/app:v1", opts)));
        var e = await Record.ExceptionAsync(() => OciImage.PullAsync(ClosedPort() + "/team/app:v1", opts));
        Assert.True(Has<SocketException>(e) && e is not null, $"nothing listening: {e}");
        CacheIsEmpty(opts, "a registry it cannot reach");
    }

    /// <summary>
    /// Serves image as the repository team/app, its tag v1, to clients that send the token
    /// "a-token". Others get the challenge, in which %s is the registry's own address; the token
    /// service at /token answers with token.
    /// </summary>
    private static TestHttp ServeBehindToken(Image image, string challenge, Action<HttpListenerContext> token)
    {
        var content = RepositoryOf(image);
        return new TestHttp(c =>
        {
            string path = c.Request.Url!.AbsolutePath;
            if (path == "/token")
            {
                token(c);
                return;
            }
            if (c.Request.Headers["Authorization"] != "Bearer a-token")
            {
                c.Response.AddHeader("WWW-Authenticate", challenge.Replace("%s", c.Request.Url.Authority));
                c.Response.StatusCode = 401;
                return;
            }
            if (path.StartsWith("/v2/", StringComparison.Ordinal) && content.TryGetValue(path[4..], out var body)) TestHttp.Write(c, body);
            else c.Response.StatusCode = 404;
        });
    }

    private static Action<HttpListenerContext> Answer(string body) => c => TestHttp.Write(c, Encoding.UTF8.GetBytes(body));

    public static TheoryData<string> NoTokens =>
    [
        "a challenge of another scheme", "a challenge without a token service", "a token service of another scheme",
        "a token service that is not there", "a token service answering no JSON", "a token service giving no token",
    ];

    // Pull refuses a registry whose challenge or token service does not lead to a token.
    [Theory]
    [MemberData(nameof(NoTokens))]
    public async Task PullRefusesAChallengeWithoutAToken(string name)
    {
        var image = Plain("behind a token");
        string refused = ClosedPort();
        var token = Answer("{\"token\":\"a-token\"}");
        (string Challenge, Action<HttpListenerContext> Token, Func<Exception, bool>? Kind) c = name switch
        {
            "a challenge of another scheme" => ("Basic realm=\"registry\"", token, null),
            "a challenge without a token service" => ("Bearer service=\"registry\"", token, null),
            "a token service of another scheme" => ("Bearer realm=ftp://%s/token", token, null),
            "a token service that is not there" => ($"Bearer realm=\"http://{refused}/token\"", token, Has<SocketException>),
            "a token service answering no JSON" => ("Bearer realm=\"http://%s/token\"", Answer("not JSON"), Has<JsonException>),
            _ => ("Bearer realm=\"http://%s/token\"", Answer("{}"), null),
        };
        using var server = ServeBehindToken(image, c.Challenge, c.Token);
        var opts = NewOptions();
        var e = await Record.ExceptionAsync(() => OciImage.PullAsync(server.Host + "/team/app:v1", opts));
        Assert.True(e is not null, $"{name}: pulled");
        Assert.True(c.Kind?.Invoke(e) ?? true, $"{name}: {e}, an error of another kind");
        CacheIsEmpty(opts, name);
    }

    // A challenge's parameters may be quoted, with a backslash before a quote inside, or not, and
    // be followed by one without a value; a token service may give its token as access_token, as
    // OAuth 2 does.
    [Fact]
    public async Task PullReadsAChallengeAsRegistriesWriteThem()
    {
        var image = Plain("behind a token");
        var asked = new List<string>();
        using var server = ServeBehindToken(image, "Bearer realm=http://%s/token,service=\"the \\\"test\\\" registry\",scope=repository:team/app:pull,flag", c =>
        {
            lock (asked) asked.Add(c.Request.QueryString["service"] + " " + c.Request.QueryString["scope"]);
            Answer("{\"access_token\":\"a-token\"}")(c);
        });
        using var pulled = await OciImage.PullAsync(server.Host + "/team/app:v1", NewOptions());
        Assert.Equal(["behind a token"], pulled.Config.Cmd);
        lock (asked) Assert.Equal("the \"test\" registry repository:team/app:pull", asked.FirstOrDefault());
    }

    /// <summary>Carries every request to a test server, whatever its host, and keeps the URLs they were for.</summary>
    private sealed class Rerouted(string to) : DelegatingHandler(new HttpClientHandler())
    {
        public readonly List<string> Asked = [];

        private void Route(HttpRequestMessage request)
        {
            lock (Asked) Asked.Add(request.RequestUri!.ToString());
            request.RequestUri = new UriBuilder(request.RequestUri) { Scheme = "http", Host = to.Split(':')[0], Port = int.Parse(to.Split(':')[1]) }.Uri;
            request.Headers.Host = null;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Route(request);
            return base.Send(request, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Route(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    // A reference without a registry is Docker Hub's, without a name space its library's, and
    // without a tag "latest", as docker pull reads one: Pull asks registry-1.docker.io over HTTPS,
    // and the cache knows the image by each spelling of the reference.
    [Fact]
    public async Task PullReadsAReferenceAsDockerPullDoes()
    {
        var image = Plain("from Docker Hub");
        var content = new Dictionary<string, byte[]> { ["library/alpine/manifests/latest"] = image.Blobs[image.Manifest] };
        foreach (var (d, b) in image.Blobs) content["library/alpine/blobs/" + d] = b;
        using var server = new TestHttp(c =>
        {
            string path = c.Request.Url!.AbsolutePath;
            if (path == "/token")
            {
                TestHttp.Write(c, "{\"token\":\"a-token\"}"u8.ToArray());
                return;
            }
            if (c.Request.Headers["Authorization"] != "Bearer a-token")
            {
                c.Response.AddHeader("WWW-Authenticate", "Bearer realm=\"https://auth.docker.io/token\",service=\"registry.docker.io\",scope=\"repository:library/alpine:pull\"");
                c.Response.StatusCode = 401;
                return;
            }
            if (path.StartsWith("/v2/", StringComparison.Ordinal) && content.TryGetValue(path[4..], out var body)) TestHttp.Write(c, body);
            else c.Response.StatusCode = 404;
        });
        var route = new Rerouted(server.Host);
        using var http = new HttpClient(route);
        var opts = NewOptions();
        opts = new OciOptions { CacheDirectory = opts.CacheDirectory, HttpClient = http };
        foreach (var reference in new[] { "alpine", "docker.io/library/alpine:latest" })
            (await OciImage.PullAsync(reference, opts)).Dispose();
        List<string> asked;
        lock (route.Asked) asked = [.. route.Asked];
        const string manifest = "https://registry-1.docker.io/v2/library/alpine/manifests/latest";
        Assert.True(asked.Count >= 3 && asked[0] == manifest && asked[1].StartsWith("https://auth.docker.io/token?", StringComparison.Ordinal) && asked[2] == manifest,
            "asked for " + string.Join(", ", asked));
        string id = OciImage.List(opts).Single().Id;
        foreach (var name in new[] { "alpine", "alpine:latest", "library/alpine", "docker.io/library/alpine:latest" })
            Assert.Equal(id, OciImage.FindReference(name, opts));
        Assert.Equal(["docker.io/library/alpine:latest"], OciImage.List(opts).Single().References);
    }
}
