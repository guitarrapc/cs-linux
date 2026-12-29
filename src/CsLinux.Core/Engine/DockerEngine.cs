using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Oci;

namespace CsLinux.Engine;

/// <summary>How a <see cref="DockerEngine"/> runs containers.</summary>
public sealed class EngineOptions
{
    /// <summary>Where images are cached and how they are pulled.</summary>
    public OciOptions Images { get; set; } = new();

    /// <summary>
    /// What a container may reach outside. Null is every public host, as a container of
    /// docker's default network reaches; a <see cref="NetworkConfig"/> without rules is no
    /// network at all.
    /// </summary>
    public NetworkConfig? Network { get; set; }

    /// <summary>The memory of a container that asks for none; zero is 512 MiB.</summary>
    public ulong MemoryBytes { get; set; }

    /// <summary>
    /// The address of the host a published port listens on when the client names none; null is
    /// 127.0.0.1, this computer only (docker's own default is every address).
    /// </summary>
    public string? PublishAddress { get; set; }

    /// <summary>
    /// Where volumes are kept (a file NAME.img for each); null is <see cref="Volume.Directory"/>,
    /// where the cslinux command keeps its named volumes.
    /// </summary>
    public string? VolumeDirectory { get; set; }

    /// <summary>Takes the failures no request is answered with (the end of a container's run, an automatic removal); null is stderr.</summary>
    public Action<string>? ErrorLog { get; set; }
}

/// <summary>
/// Serves the Docker Engine API on cs-linux machines: a client of docker (the docker command
/// with DOCKER_HOST set, or a library that speaks the API) runs containers that are machines of
/// this process, with no docker daemon anywhere. <see cref="DockerDaemon"/> listens for it.
/// </summary>
/// <remarks>
/// A container is one machine on its image. What is served is what running containers takes:
/// images (pull, list, inspect, remove), containers (create, start, attach, wait, logs, inspect,
/// list, stop, restart, kill, remove, resize), exec, copying files in and out, networks, and
/// volumes (create, list, inspect, remove, prune; a volume is a disk of one machine at a time).
/// Building images, events and the rest of the API are answered with "not found". This is go-linux's
/// engine package, ported.
/// </remarks>
public sealed partial class DockerEngine : IDisposable
{
    /// <summary>The version of the API the engine answers as.</summary>
    public const string ApiVersion = "1.47";

    private readonly EngineOptions _opts;
    private readonly object _lock = new();
    private readonly Dictionary<string, Container> _containers = [];
    private readonly Dictionary<string, Execution> _execs = [];
    private readonly Dictionary<string, EngineNetwork> _networks = [];

    public DockerEngine(EngineOptions? options = null)
    {
        _opts = options ?? new EngineOptions();
        foreach (var name in Predefined.Keys)
        {
            var n = new EngineNetwork(NewId(), name, DateTimeOffset.UtcNow);
            _networks[n.Id] = n;
        }
    }

    private ulong MemoryBytes => _opts.MemoryBytes == 0 ? 512UL << 20 : _opts.MemoryBytes;
    private string PublishAddress => string.IsNullOrEmpty(_opts.PublishAddress) ? "127.0.0.1" : _opts.PublishAddress;

    /// <summary>Ends every container and releases their images.</summary>
    public void Dispose()
    {
        List<Container> all;
        lock (_lock)
        {
            all = [.. _containers.Values];
            _containers.Clear();
        }
        Task.WhenAll(all.Select(c => c.ReleaseAsync())).GetAwaiter().GetResult();
    }

    /// <summary>Serves the requests of one connection, until it ends or is taken over.</summary>
    public Task ServeConnectionAsync(Stream connection, CancellationToken cancellationToken = default)
        => HttpConnection.ServeAsync(connection, HandleAsync, cancellationToken);

    private void Log(string message)
    {
        if (_opts.ErrorLog is { } log) log(message);
        else Console.Error.WriteLine(message);
    }

    internal async Task HandleAsync(HttpRequest r, HttpResponse w)
    {
        // A path may start with the version of the API the client speaks ("/v1.47/containers/json").
        if (r.Path.StartsWith("/v", StringComparison.Ordinal))
        {
            int slash = r.Path.IndexOf('/', 2);
            if (slash > 2 && r.Path.AsSpan(2, slash - 2).IndexOfAnyExcept("0123456789.") < 0) r.Path = r.Path[slash..];
        }
        try
        {
            var handler = Route(r) ?? throw EngineException.NotFound("page not found");
            await handler(r, w).ConfigureAwait(false);
        }
        catch (Exception e) when (!w.Started)
        {
            int status = e switch
            {
                EngineException k => k.Status,
                JsonException => 400,
                _ => 500,
            };
            w.Json(status, new JsonObject { ["message"] = e.Message });
        }
        catch (Exception e)
        {
            // The answer has begun: there is no status left to tell the failure with.
            Log($"engine: {r.Method} {r.Path}: {e.Message}");
            w.CloseAfter();
        }
    }

    private Func<HttpRequest, HttpResponse, Task>? Route(HttpRequest r)
    {
        string m = r.Method == "HEAD" ? "GET" : r.Method;
        var seg = r.Path.Trim('/').Split('/');
        string S(int i) => i < seg.Length ? seg[i] : "";
        Func<HttpRequest, HttpResponse, Task>? With(string key, string value, Func<HttpRequest, HttpResponse, Task> h)
        {
            r.Values[key] = value;
            return h;
        }
        switch (S(0))
        {
            case "_ping" when seg.Length == 1:
                return Ping;
            case "version" when seg.Length == 1 && m == "GET":
                return Sync(Version);
            case "info" when seg.Length == 1 && m == "GET":
                return Sync(Info);
            case "images":
                if (seg.Length == 2 && S(1) == "create" && m == "POST") return ImagePull;
                if (seg.Length == 2 && S(1) == "load" && m == "POST") return ImageLoad;
                if (seg.Length == 2 && S(1) == "json" && m == "GET") return Sync(ImageList);
                if (seg.Length >= 2 && m == "GET") return With("name", string.Join('/', seg[1..]), Sync(ImageInspect));
                if (seg.Length >= 2 && m == "DELETE") return With("name", string.Join('/', seg[1..]), Sync(ImageRemove));
                return null;
            case "containers":
                if (seg.Length == 2 && S(1) == "create" && m == "POST") return ContainerCreate;
                if (seg.Length == 2 && S(1) == "json" && m == "GET") return ContainerList;
                if (seg.Length == 2 && m == "DELETE") return With("id", S(1), ContainerRemove);
                if (seg.Length != 3) return null;
                r.Values["id"] = S(1);
                return (m, S(2)) switch
                {
                    ("GET", "json") => ContainerInspect,
                    ("POST", "start") => ContainerStart,
                    ("POST", "attach") => ContainerAttach,
                    ("POST", "wait") => ContainerWait,
                    ("GET", "logs") => ContainerLogs,
                    ("POST", "stop") => ContainerStop,
                    ("POST", "restart") => ContainerRestart,
                    ("POST", "kill") => ContainerKill,
                    ("POST", "resize") => ContainerResize,
                    ("PUT", "archive") => ArchivePut,
                    ("GET", "archive") => ArchiveGet,
                    ("POST", "exec") => ExecCreate,
                    _ => null,
                };
            case "exec" when seg.Length == 3:
                r.Values["id"] = S(1);
                return (m, S(2)) switch
                {
                    ("POST", "start") => ExecStart,
                    ("GET", "json") => Sync(ExecInspect),
                    ("POST", "resize") => ExecResize,
                    _ => null,
                };
            case "volumes":
                if (seg.Length == 1 && m == "GET") return Sync(VolumeList);
                if (seg.Length == 2 && S(1) == "create" && m == "POST") return Sync(VolumeCreate);
                if (seg.Length == 2 && S(1) == "prune" && m == "POST") return Sync(VolumePrune);
                if (seg.Length == 2 && m == "GET") return With("name", S(1), Sync(VolumeInspect));
                if (seg.Length == 2 && m == "DELETE") return With("name", S(1), Sync(VolumeRemove));
                return null;
            case "networks":
                if (seg.Length == 1 && m == "GET") return Sync(NetworkList);
                if (seg.Length == 2 && S(1) == "create" && m == "POST") return Sync(NetworkCreate);
                if (seg.Length == 2 && m == "GET") return With("id", S(1), Sync(NetworkInspect));
                if (seg.Length == 2 && m == "DELETE") return With("id", S(1), NetworkRemove);
                return null;
        }
        return null;
    }

    private static Func<HttpRequest, HttpResponse, Task> Sync(Action<HttpRequest, HttpResponse> h) => (r, w) =>
    {
        h(r, w);
        return Task.CompletedTask;
    };

    /// <summary>A new identifier of a container, an exec or a network: 64 hexadecimal digits.</summary>
    internal static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>Reads a request's JSON body; an empty one is an empty object.</summary>
    internal static JsonObject ReadJson(HttpRequest r, int max = 8 << 20)
    {
        var ms = new MemoryStream();
        var buf = new byte[16384];
        int n;
        while ((n = r.Body.Read(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > max) throw EngineException.BadRequest("the request is too large");
        }
        if (ms.Length == 0) return [];
        try
        {
            return JsonNode.Parse(ms.ToArray()) as JsonObject ?? throw EngineException.BadRequest("the request is not a JSON object");
        }
        catch (JsonException e)
        {
            throw EngineException.BadRequest("the request: " + e.Message);
        }
    }

    /// <summary>A time as the API writes one.</summary>
    internal static string Stamp(DateTimeOffset t)
        => t == default ? "0001-01-01T00:00:00Z" : t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    internal static JsonArray Strings(IEnumerable<string>? list) => [.. (list ?? []).Select(s => (JsonNode?)JsonValue.Create(s))];

    private Task Ping(HttpRequest r, HttpResponse w)
    {
        w.Header("Content-Type", "text/plain; charset=utf-8");
        w.Send(200, r.Method == "HEAD" ? default : "OK"u8);
        return Task.CompletedTask;
    }

    private void Version(HttpRequest r, HttpResponse w) => w.Json(200, new JsonObject
    {
        ["Version"] = "cs-linux", ["ApiVersion"] = ApiVersion, ["MinAPIVersion"] = "1.24",
        ["Os"] = "linux", ["Arch"] = "arm64", ["GoVersion"] = ".NET " + Environment.Version,
        ["Components"] = new JsonArray(new JsonObject
        {
            ["Name"] = "Engine", ["Version"] = "cs-linux",
            ["Details"] = new JsonObject
            {
                ["ApiVersion"] = ApiVersion, ["MinAPIVersion"] = "1.24", ["Os"] = "linux", ["Arch"] = "arm64",
                ["GoVersion"] = ".NET " + Environment.Version, ["GitCommit"] = "", ["KernelVersion"] = "", ["Experimental"] = "false",
            },
        }),
    });

    private void Info(HttpRequest r, HttpResponse w)
    {
        List<Container> all;
        lock (_lock) all = [.. _containers.Values];
        int running = all.Count(c => c.Running);
        w.Json(200, new JsonObject
        {
            ["ID"] = "cs-linux", ["Name"] = "cs-linux", ["ServerVersion"] = "cs-linux",
            ["Containers"] = all.Count, ["ContainersRunning"] = running, ["ContainersStopped"] = all.Count - running,
            ["Images"] = OciImage.List(_opts.Images).Count, ["OSType"] = "linux", ["Architecture"] = "aarch64",
            ["OperatingSystem"] = "cs-linux", ["NCPU"] = Math.Min(Environment.ProcessorCount, Machine.MaxCpus), ["MemTotal"] = MemoryBytes, ["Driver"] = "erofs",
        });
    }

    /// <summary>What a container may reach outside.</summary>
    private NetworkConfig Outside()
    {
        // Each machine has a config of its own: a network to join is set on it.
        var config = new NetworkConfig();
        if (_opts.Network is { } n)
        {
            foreach (var r in n.Allow) config.Allow.Add(r);
            foreach (var r in n.Deny) config.Deny.Add(r);
            config.Permit = n.Permit;
        }
        else
        {
            config.Allow.Add(NetworkRule.Any());
        }
        return config;
    }

    // Images.

    /// <summary>An image's name as a client gives it to pull: a name and a tag or digest.</summary>
    private static string Reference(string name, string tag) => tag switch
    {
        "" => name,
        _ when tag.StartsWith("sha256:", StringComparison.Ordinal) => name + "@" + tag,
        _ => name + ":" + tag,
    };

    /// <summary>
    /// Pulls an image, and tells of it as docker does: a line of JSON for each step, a failure as
    /// a line too, since the answer has begun by then.
    /// </summary>
    private async Task ImagePull(HttpRequest r, HttpResponse w)
    {
        if (r.Q("fromImage") == "") throw EngineException.BadRequest("only pulling an image is served (fromImage)");
        string reference = Reference(r.Q("fromImage"), r.Q("tag"));
        using var lines = w.Stream(200, "application/json");
        void Say(JsonObject line)
        {
            lines.Write(System.Text.Encoding.UTF8.GetBytes(line.ToJsonString() + "\n"));
            lines.Flush();
        }
        Say(new JsonObject { ["status"] = $"Pulling {reference} (linux/arm64)" });
        try
        {
            // As docker's, the status tells whether the pull brought an image the reference did not name before.
            string? before = OciImage.FindReference(reference, _opts.Images);
            using (await OciImage.PullAsync(reference, _opts.Images).ConfigureAwait(false)) { }
            string? after = OciImage.FindReference(reference, _opts.Images);
            Say(new JsonObject
            {
                ["status"] = before != null && before == after
                    ? "Status: Image is up to date for " + reference
                    : "Status: Downloaded newer image for " + reference,
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Say(new JsonObject { ["error"] = e.Message, ["errorDetail"] = new JsonObject { ["message"] = e.Message } });
        }
    }

    /// <summary>
    /// Loads the images of a tar in the request's body (as <c>docker load</c> sends one) into the
    /// cache, under the names it gives them, and tells of each as docker does: a line of JSON.
    /// Only the linux/arm64 images of the archive are loaded.
    /// </summary>
    private async Task ImageLoad(HttpRequest r, HttpResponse w)
    {
        IReadOnlyList<LoadedImage> loaded;
        try
        {
            loaded = await OciImage.LoadArchiveAsync(r.Body, _opts.Images).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or ImagePlatformException or ImageConversionException or FileNotFoundException)
        {
            throw EngineException.BadRequest(e.Message);
        }
        var lines = new System.Text.StringBuilder();
        foreach (var image in loaded)
        {
            if (image.References.Count == 0) lines.Append(new JsonObject { ["stream"] = $"Loaded image ID: {ImageId(image.Id)}\n" }.ToJsonString()).Append('\n');
            foreach (var name in image.References)
                lines.Append(new JsonObject { ["stream"] = $"Loaded image: {name}\n" }.ToJsonString()).Append('\n');
        }
        w.Header("Content-Type", "application/json");
        w.Send(200, System.Text.Encoding.UTF8.GetBytes(lines.ToString()));
    }

    private static string ImageId(string id) => "sha256:" + id;

    /// <summary>An image's references as docker lists them: from API 1.43 on, none is an empty list.</summary>
    private static JsonArray RepoTags(IReadOnlyList<string> references) => Strings(references);

    private void ImageList(HttpRequest r, HttpResponse w)
    {
        var images = new JsonArray();
        foreach (var i in OciImage.List(_opts.Images))
        {
            images.Add((JsonNode)new JsonObject
            {
                ["Id"] = ImageId(i.Id), ["RepoTags"] = RepoTags(i.References), ["RepoDigests"] = new JsonArray(),
                ["Created"] = i.Converted.ToUnixTimeSeconds(), ["Size"] = i.Size, ["SharedSize"] = -1, ["Containers"] = -1,
                ["Labels"] = new JsonObject(),
            });
        }
        w.Json(200, images);
    }

    /// <summary>The cache's image of a name, with the cache's record of it, or the API's "no such image".</summary>
    internal (OciImage Image, CachedImage Cached) CachedImage(string name)
    {
        OciImage image;
        try
        {
            image = OciImage.Open(name, _opts.Images);
        }
        catch (FileNotFoundException)
        {
            throw EngineException.NotFound("No such image: " + name);
        }
        catch (ArgumentException e)
        {
            throw EngineException.NotFound(e.Message);
        }
        var cached = OciImage.List(_opts.Images).FirstOrDefault(c => c.Id == image.Id);
        if (cached is null)
        {
            image.Dispose();
            throw EngineException.NotFound("No such image: " + name);
        }
        return (image, cached);
    }

    /// <summary>A list as the API writes sets: an object whose members are the list's entries.</summary>
    private static JsonObject Members(IEnumerable<string> list)
    {
        var set = new JsonObject();
        foreach (var e in list) set[e] = new JsonObject();
        return set;
    }

    /// <summary>An image's configuration as the API writes one.</summary>
    private static JsonObject ImageConfigJson(ImageConfig c)
    {
        var config = new JsonObject
        {
            ["User"] = c.User, ["Env"] = Strings(c.Env), ["Cmd"] = Strings(c.Cmd), ["Entrypoint"] = Strings(c.Entrypoint),
            ["WorkingDir"] = c.WorkingDir, ["ExposedPorts"] = Members(c.ExposedPorts), ["Volumes"] = Members(c.Volumes),
            ["Labels"] = new JsonObject(),
        };
        if (c.StopSignal != 0) config["StopSignal"] = "SIG" + c.StopSignalName;
        if (c.Healthcheck is { } h)
        {
            config["Healthcheck"] = new JsonObject
            {
                ["Test"] = Strings(h.Test), ["Interval"] = h.Interval.Ticks * 100, ["Timeout"] = h.Timeout.Ticks * 100,
                ["StartPeriod"] = h.StartPeriod.Ticks * 100, ["Retries"] = h.Retries,
            };
        }
        return config;
    }

    private void ImageInspect(HttpRequest r, HttpResponse w)
    {
        string name = r.Values["name"];
        if (!name.EndsWith("/json", StringComparison.Ordinal)) throw EngineException.NotFound("page not found");
        var (image, cached) = CachedImage(name[..^5]);
        using (image)
        {
            w.Json(200, new JsonObject
            {
                ["Id"] = ImageId(cached.Id), ["RepoTags"] = RepoTags(cached.References), ["RepoDigests"] = new JsonArray(),
                ["Created"] = Stamp(cached.Converted), ["Size"] = image.Size,
                ["Architecture"] = "arm64", ["Os"] = "linux", ["Config"] = ImageConfigJson(image.Config),
                ["RootFS"] = new JsonObject { ["Type"] = "layers", ["Layers"] = new JsonArray() },
            });
        }
    }

    private void ImageRemove(HttpRequest r, HttpResponse w)
    {
        string name = r.Values["name"];
        try
        {
            OciImage.Remove(name, _opts.Images);
        }
        catch (FileNotFoundException)
        {
            throw EngineException.NotFound("No such image: " + name);
        }
        w.Json(200, new JsonArray(new JsonObject { ["Untagged"] = name }));
    }
}
