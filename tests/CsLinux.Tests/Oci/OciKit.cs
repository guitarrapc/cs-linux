using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests.Oci;

/// <summary>
/// Container images for tests, a port of go-linux's internal/ocitest: layers, images, indexes, and
/// the layouts and archives they come in.
/// </summary>
internal static class OciKit
{
    /// <summary>A new directory in dir.</summary>
    public static string NewDir(string dir, string prefix) => Directory.CreateDirectory(Path.Combine(dir, prefix + Guid.NewGuid().ToString("N")[..8])).FullName;

    /// <summary>One entry of a layer's archive.</summary>
    internal sealed record Entry(TarEntryType Type, string Name, string Content = "", int Mode = 0x1A4, string Link = "", int Uid = 0, int Gid = 0, Dictionary<string, string>? Pax = null);

    public static Entry File(string name, string content, int mode = 0x1A4) => new(TarEntryType.RegularFile, name, content, mode);
    public static Entry File(string name, byte[] content, int mode = 0x1A4) => new(TarEntryType.RegularFile, name, Encoding.Latin1.GetString(content), mode);
    public static Entry Dir(string name, int mode = 0x1ED) => new(TarEntryType.Directory, name, Mode: mode);
    public static Entry Symlink(string name, string target) => new(TarEntryType.SymbolicLink, name, Mode: 0x1FF, Link: target);
    public static Entry Hardlink(string name, string target) => new(TarEntryType.HardLink, name, Link: target);
    public static Entry Owned(Entry e, int uid, int gid) => e with { Uid = uid, Gid = gid };

    public static Entry Xattr(Entry e, string name, string value)
        => e with { Pax = new Dictionary<string, string>(e.Pax ?? []) { ["SCHILY.xattr." + name] = value } };

    private static readonly Lazy<byte[]> s_busybox = new(TestImages.BusyBox);

    /// <summary>The programs of the test images: BusyBox under the names the tests call.</summary>
    public static Entry[] Tools()
    {
        var entries = new List<Entry> { Dir("bin/"), File("bin/busybox", s_busybox.Value, 0x1ED) };
        foreach (var name in new[] { "sh", "cat", "ls", "id", "env", "pwd", "echo", "stat", "readlink", "sleep", "true", "touch", "nc", "tr", "stty", "nslookup", "hostname", "mkdir", "rm", "wget", "sort", "getfattr", "setfattr", "kill", "ps" })
            entries.Add(Symlink("bin/" + name, "busybox"));
        return [.. entries];
    }

    /// <summary>The archive of a layer (not compressed).</summary>
    public static byte[] Layer(params Entry[] entries)
    {
        var out_ = new MemoryStream();
        using (var w = new TarWriter(out_, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var e in entries)
            {
                var t = e.Pax is null ? new PaxTarEntry(e.Type, e.Name) : new PaxTarEntry(e.Type, e.Name, e.Pax);
                t.Mode = (UnixFileMode)e.Mode;
                t.Uid = e.Uid;
                t.Gid = e.Gid;
                t.ModificationTime = DateTimeOffset.UnixEpoch.AddDays(1);
                if (e.Type is TarEntryType.SymbolicLink or TarEntryType.HardLink) t.LinkName = e.Link;
                if (e.Type == TarEntryType.RegularFile) t.DataStream = new MemoryStream(Encoding.Latin1.GetBytes(e.Content));
                w.WriteEntry(t);
            }
        return out_.ToArray();
    }

    public static byte[] Gzipped(byte[] content)
    {
        var out_ = new MemoryStream();
        using (var z = new GZipStream(out_, CompressionLevel.Fastest, leaveOpen: true)) z.Write(content);
        return out_.ToArray();
    }

    public static string DigestOf(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>An image as its blobs, by their digests, with the digest of its manifest.</summary>
    internal sealed class Image
    {
        public Dictionary<string, byte[]> Blobs = [];
        public string Manifest = "";
    }

    /// <summary>The configuration of an image for a machine, with what it says of its programs.</summary>
    public static JsonObject Config(string architecture = "arm64", JsonObject? section = null)
        => new() { ["architecture"] = architecture, ["os"] = "linux", ["config"] = section ?? new JsonObject() };

    /// <summary>An image of a configuration and layers, which it compresses with gzip.</summary>
    public static Image Build(JsonObject config, params byte[][] layers)
    {
        var image = new Image();
        JsonObject Put(string kind, byte[] blob)
        {
            image.Blobs[DigestOf(blob)] = blob;
            return new JsonObject { ["mediaType"] = kind, ["digest"] = DigestOf(blob), ["size"] = blob.Length };
        }
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
            ["config"] = Put("application/vnd.oci.image.config.v1+json", Encoding.UTF8.GetBytes(config.ToJsonString())),
            ["layers"] = new JsonArray([.. layers.Select(l => (JsonNode)Put("application/vnd.oci.image.layer.v1.tar+gzip", Gzipped(l)))]),
        };
        image.Manifest = Put("application/vnd.oci.image.manifest.v1+json", Encoding.UTF8.GetBytes(manifest.ToJsonString()))["digest"]!.GetValue<string>();
        return image;
    }

    /// <summary>An image with its programs and one file of its own, /content.</summary>
    public static Image Small(string content, string architecture = "arm64")
        => Build(Config(architecture, new JsonObject { ["Env"] = new JsonArray("PATH=/bin") }), Layer([.. Tools(), File("content", content)]));

    /// <summary>An image of one file, /content, whose Cmd is its content (go-linux's plainImage).</summary>
    public static Image Plain(string content, string architecture = "arm64")
        => Build(Config(architecture, new JsonObject { ["Cmd"] = new JsonArray(content) }), Layer(File("content", content)));

    /// <summary>
    /// The image most tests run: programs, users, and files that its second layer changes. Its
    /// configuration names a user, an environment, a working directory that the image does not
    /// have, and a program.
    /// </summary>
    public static Image TestImage()
    {
        Entry[] lower =
        [
            .. Tools(),
            Dir("etc/"),
            File("etc/passwd", "root:x:0:0:root:/root:/bin/sh\napp:x:1000:1000:app:/home/app:/bin/sh\n4242:x:7:7:named like a number:/:/bin/sh\n"),
            File("etc/group", "root:x:0:\napp:x:1000:\nextra:x:2000:app,other\nstaff:x:50:\n"),
            Owned(Dir("home/app/", 0x1E8), 1000, 1000),
            File("data/keep", "from the first layer\n"),
            File("data/replaced", "old\n"),
            File("data/removed", "gone\n"),
            File("data/dir/inside", "x\n"),
            File("emptied/old1", "x\n"),
            File("emptied/sub/old2", "x\n"),
            Symlink("link", "data"),
            Hardlink("data/second-name", "data/keep"),
            File("secret", "for root\n", 0x180),
        ];
        Entry[] upper =
        [
            File("data/replaced", "new\n"),
            File("data/.wh.removed", ""),
            // Through the link of the layer below.
            File("link/added-through-link", "y\n"),
            // A directory that hides what was in it, and what it has now.
            Dir("emptied/"),
            File("emptied/new", "z\n"),
            File("emptied/.wh..wh..opq", ""),
            // A directory where a file was.
            File("data/dir/inside/deeper", "now a directory\n"),
        ];
        var config = Config(section: new JsonObject
        {
            ["User"] = "app",
            ["Env"] = new JsonArray("GREETING=hello", "PATH=/bin", "SHARED=image"),
            ["Entrypoint"] = new JsonArray("/bin/sh", "-c"),
            ["Cmd"] = new JsonArray("echo default arguments"),
            ["WorkingDir"] = "/work/made",
        });
        return Build(config, Layer(lower), Layer(upper));
    }

    /// <summary>An index of images, each for a platform ("linux/arm64"), with the blobs of all of them.</summary>
    public static (byte[] Index, Dictionary<string, byte[]> Blobs) Index(params (string Platform, Image Image)[] images)
    {
        var blobs = new Dictionary<string, byte[]>();
        var manifests = new JsonArray();
        foreach (var (platform, image) in images)
        {
            foreach (var (d, b) in image.Blobs) blobs[d] = b;
            var (os, arch) = (platform[..platform.IndexOf('/')], platform[(platform.IndexOf('/') + 1)..]);
            manifests.Add(new JsonObject
            {
                ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
                ["digest"] = image.Manifest,
                ["size"] = image.Blobs[image.Manifest].Length,
                ["platform"] = new JsonObject { ["os"] = os, ["architecture"] = arch },
            });
        }
        var index = new JsonObject { ["schemaVersion"] = 2, ["mediaType"] = "application/vnd.oci.image.index.v1+json", ["manifests"] = manifests };
        return (Encoding.UTF8.GetBytes(index.ToJsonString()), blobs);
    }

    /// <summary>Writes images as an OCI image layout, in a new directory of dir.</summary>
    public static string Layout(string dir, params (string Platform, Image Image)[] images)
    {
        string root = NewDir(dir, "layout-");
        var (index, blobs) = Index(images);
        WriteLayout(root, index, blobs);
        return root;
    }

    public static void WriteLayout(string root, byte[] index, Dictionary<string, byte[]> blobs)
    {
        Directory.CreateDirectory(Path.Combine(root, "blobs", "sha256"));
        System.IO.File.WriteAllText(Path.Combine(root, "oci-layout"), "{\"imageLayoutVersion\":\"1.0.0\"}");
        System.IO.File.WriteAllBytes(Path.Combine(root, "index.json"), index);
        foreach (var (d, b) in blobs) System.IO.File.WriteAllBytes(Path.Combine(root, "blobs", "sha256", d["sha256:".Length..]), b);
    }

    /// <summary>The layout of one image for the machine.</summary>
    public static string LayoutOf(string dir, Image image) => Layout(dir, ("linux/arm64", image));

    /// <summary>A directory as a tar file, as docker save writes an image layout.</summary>
    public static string Archived(string dir, string root)
    {
        string path = Path.Combine(NewDir(dir, "archive-"), "image.tar");
        TarFile.CreateFromDirectory(root, path, includeBaseDirectory: false);
        return path;
    }
}

/// <summary>
/// A registry serving images as registries do, to clients that got a token from its token service
/// (go-linux's oci tests' <c>serveRegistry</c>): a repository whose name holds "private" wants user
/// "me" with password "secret".
/// </summary>
internal sealed class TestRegistry : IDisposable
{
    private const string Token = "a-token";
    private readonly HttpListener _listener;
    public string Host { get; }

    /// <summary>The manifests by tag ("repository:tag"), everything by digest.</summary>
    public readonly Dictionary<string, byte[]> Tags = [], Blobs = [];

    /// <summary>Requests by what they ask ("blobs sha256:..."), and by repository.</summary>
    public readonly Dictionary<string, int> Asked = [], Repositories = [];

    /// <summary>Answers a request first, when it returns true (a test's own failure).</summary>
    public Func<HttpListenerContext, bool>? Before;

    public TestRegistry()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Host = $"127.0.0.1:{port}";
        _listener.Prefixes.Add($"http://{Host}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public void Add(OciKit.Image image)
    {
        lock (this)
            foreach (var (d, b) in image.Blobs) Blobs[d] = b;
    }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext c;
            try
            {
                c = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                lock (this)
                    if (Before?.Invoke(c) != true) Answer(c);
            }
            catch (Exception)
            {
                c.Response.StatusCode = 500;
            }
            try
            {
                c.Response.Close();
            }
            catch (Exception)
            {
                // The test's answer ended the connection.
            }
        }
    }

    private void Count(Dictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;

    private void Answer(HttpListenerContext c)
    {
        var req = c.Request;
        string path = req.Url!.AbsolutePath;
        if (path == "/token")
        {
            string scope = req.QueryString["scope"] ?? "";
            Count(Asked, "token " + scope);
            string? auth = req.Headers["Authorization"];
            bool me = auth == "Basic " + Convert.ToBase64String("me:secret"u8.ToArray());
            if (req.QueryString["service"] != "test registry" || (scope.Contains("private") && !me))
            {
                c.Response.StatusCode = 401;
                return;
            }
            Write(c, Encoding.UTF8.GetBytes($"{{\"token\":\"{Token}\"}}"));
            return;
        }
        if (!path.StartsWith("/v2/", StringComparison.Ordinal))
        {
            c.Response.StatusCode = 404;
            return;
        }
        var parts = path["/v2/".Length..].Split('/');
        if (parts.Length < 3)
        {
            c.Response.StatusCode = 404;
            return;
        }
        string repository = string.Join('/', parts[..^2]), kind = parts[^2], name = parts[^1];
        if (req.Headers["Authorization"] != "Bearer " + Token)
        {
            c.Response.AddHeader("WWW-Authenticate", $"Bearer realm=\"http://{Host}/token\",service=\"test registry\",scope=\"repository:{repository}:pull\"");
            c.Response.StatusCode = 401;
            return;
        }
        Count(Asked, kind + " " + name);
        Count(Repositories, repository);
        if (!Blobs.TryGetValue(name, out var content) && !(kind == "manifests" && Tags.TryGetValue(repository + ":" + name, out content)))
        {
            c.Response.StatusCode = 404;
            return;
        }
        if (kind == "manifests")
        {
            string media = JsonNode.Parse(content)?["mediaType"]?.GetValue<string>() ?? "application/vnd.oci.image.manifest.v1+json";
            c.Response.ContentType = media;
        }
        Write(c, content);
    }

    private static void Write(HttpListenerContext c, byte[] content)
    {
        c.Response.ContentLength64 = content.Length;
        c.Response.OutputStream.Write(content);
    }
}

/// <summary>What go-linux's oci tests share: a cache of the test's own, machines on images.</summary>
public abstract class OciTestBase : IDisposable
{
    protected readonly string Dir = Directory.CreateTempSubdirectory("cslinux-oci-").FullName;
    private readonly List<IDisposable> _open = [];

    protected OciOptions NewOptions() => new() { CacheDirectory = OciKit.NewDir(Dir, "cache-") };

    protected T Keep<T>(T d) where T : IDisposable
    {
        lock (_open) _open.Add(d);
        return d;
    }

    /// <summary>Loads the image of an archive or layout, disposed with the test.</summary>
    protected OciImage Load(string path, OciOptions options) => Keep(OciImage.Load(path, options));

    /// <summary>Boots a machine on an image.</summary>
    protected Machine Boot(MachineImage image, MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        c.Image = image;
        if (c.ExecTimeout == default) c.ExecTimeout = TimeSpan.FromMinutes(2);
        var m = Keep(new Machine(c));
        _ = m.RunAsync();
        return m;
    }

    /// <summary>Runs a script in the machine and returns its standard output; it must exit with 0.</summary>
    protected static async Task<string> Sh(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>The converted images in a cache.</summary>
    protected static string[] Converted(OciOptions o) => Directory.GetFiles(o.CacheDirectory!, "*.erofs");

    public virtual void Dispose()
    {
        lock (_open)
            for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>An HTTP server on 127.0.0.1 that answers every request with a handler (Go's httptest.Server).</summary>
internal sealed class TestHttp : IDisposable
{
    private readonly HttpListener _listener;
    public string Host { get; }

    public TestHttp(Action<HttpListenerContext> handle)
    {
        // HttpListener cannot pick a free port itself: one found free may be taken before it listens there.
        for (int tries = 0; ; tries++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Host = $"127.0.0.1:{port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://{Host}/");
            try
            {
                _listener.Start();
                break;
            }
            catch (HttpListenerException) when (tries < 10)
            {
            }
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext c;
                try
                {
                    c = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() =>
                {
                    try
                    {
                        handle(c);
                        c.Response.Close();
                    }
                    catch (Exception)
                    {
                        c.Response.Abort();
                    }
                });
            }
        });
    }

    public static void Write(HttpListenerContext c, byte[] body)
    {
        c.Response.ContentLength64 = body.Length;
        c.Response.OutputStream.Write(body);
    }

    /// <summary>Serves the content of each path below /v2/ ("team/app/manifests/v1"), to anyone; other paths are not found.</summary>
    public static TestHttp Content(Dictionary<string, byte[]> content) => new(c =>
    {
        string path = c.Request.Url!.AbsolutePath;
        if (path.StartsWith("/v2/", StringComparison.Ordinal) && content.TryGetValue(path[4..], out var body)) Write(c, body);
        else c.Response.StatusCode = 404;
    });

    public void Dispose() => _listener.Close();
}
