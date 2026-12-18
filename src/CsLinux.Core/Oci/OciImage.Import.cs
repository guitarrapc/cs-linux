using System.IO.Compression;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;

namespace CsLinux.Oci;

/// <summary>An image an archive brought into the cache, with the references it was tagged by.</summary>
/// <param name="Id">The image's id in the cache.</param>
/// <param name="References">The archive's names for it, now names of the cache too (none for an untagged one).</param>
public sealed record LoadedImage(string Id, IReadOnlyList<string> References);

public sealed partial class OciImage
{
    /// <summary>The annotation containerd and Docker name an image of an OCI layout by ("docker.io/library/alpine:latest").</summary>
    private const string ContainerdName = "io.containerd.image.name";
    /// <summary>The OCI annotation for an image's name; often only a tag ("latest"), sometimes a whole reference.</summary>
    private const string RefName = "org.opencontainers.image.ref.name";

    /// <summary>
    /// Brings every linux/arm64 image of an archive into the cache, as <c>docker load</c> does:
    /// an OCI image layout (a directory, or a tar of one) or a Docker archive (<c>docker save</c>,
    /// <c>podman save</c>). Unlike <see cref="Load"/>, the names the archive gives its images
    /// (a Docker archive's RepoTags, an OCI layout's name annotations) become references of the
    /// cache, so <see cref="Open"/> finds them by those names; a name the cache had for another
    /// image moves to the loaded one. Images for other platforms are passed over; an archive with
    /// none for linux/arm64 is an <see cref="ImagePlatformException"/>.
    /// </summary>
    public static IReadOnlyList<LoadedImage> LoadArchive(string path, OciOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var files = ImageFiles.OpenPath(path);
        var loaded = new List<LoadedImage>();
        Exception? mismatch = null;
        foreach (var (source, names) in ArchiveImages(files, path))
        {
            (ImageSource Source, string Key) image;
            try
            {
                image = source();
            }
            catch (ImagePlatformException e)
            {
                mismatch = e;
                continue;
            }
            catch (FileNotFoundException)
            {
                // An index names a linux/arm64 variant whose content the archive leaves out, as an
                // engine's save of another platform of a multi-platform image does.
                mismatch = new ImagePlatformException("the archive names a linux/arm64 variant but does not hold it (save the image's linux/arm64 variant)");
                continue;
            }
            using (Cached(image.Key, options, () => image.Source)) { }
            var references = new List<string>();
            foreach (var name in names)
            {
                if (!ImageReference.TryParse(name, out var parsed)) continue;
                Remember(options, parsed, name, image.Key);
                references.Add(name);
            }
            loaded.Add(new LoadedImage(DigestHex(image.Key), references));
        }
        if (loaded.Count == 0) throw mismatch ?? new InvalidDataException("oci: the archive has no image");
        return loaded;
    }

    /// <summary>
    /// <see cref="LoadArchive(string, OciOptions?)"/> from a stream: a tar as <c>docker save</c>
    /// writes one, plain, gzip or zstd compressed (as <c>docker load</c> takes it). The stream is
    /// kept in a file of the cache directory while it loads, and removed after.
    /// </summary>
    public static async Task<IReadOnlyList<LoadedImage>> LoadArchiveAsync(Stream archive, OciOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        string part = Path.Combine(CacheDir(options), $"load.{Guid.NewGuid():N}.part");
        try
        {
            var head = new byte[4];
            int n = await archive.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            Stream raw = new PrefixedStream(head.AsMemory(0, n), archive);
            Stream tar = raw;
            if (n >= 2 && head[0] == 0x1f && head[1] == 0x8b) tar = new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true);
            else if (n == 4 && head is [0x28, 0xb5, 0x2f, 0xfd]) tar = new ZstandardStream(raw, CompressionMode.Decompress, leaveOpen: true);
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                try
                {
                    await tar.CopyToAsync(file, 1 << 20, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (tar != raw) await tar.DisposeAsync().ConfigureAwait(false);
                }
            }
            return await Task.Run(() => LoadArchive(part, options), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(part);
        }
    }

    /// <summary>The images of an archive, each to be read, with the names the archive gives it.</summary>
    private static List<(Func<(ImageSource, string)> Source, List<string> Names)> ArchiveImages(ImageFiles f, string name)
    {
        var images = new List<(Func<(ImageSource, string)>, List<string>)>();
        if (f.Exists("index.json"))
        {
            var index = Document(f, "index.json", OciJson.Default.Manifest).Doc;
            foreach (var d in index.Manifests ?? [])
            {
                var names = new List<string>();
                if (d.Annotations?.GetValueOrDefault(ContainerdName) is { Length: > 0 } full) names.Add(full);
                // A bare tag ("latest") names no repository: only a whole reference is taken.
                else if (d.Annotations?.GetValueOrDefault(RefName) is { Length: > 0 } refName && refName.AsSpan().IndexOfAny('/', ':') >= 0) names.Add(refName);
                var one = new ManifestDocument { Manifests = [d] };
                images.Add((() => LayoutSource(f, one, 0), names));
            }
            return images;
        }
        foreach (var image in DockerImages(f, name))
        {
            var m = image;
            images.Add((() => DockerSource(f, m), m.RepoTags ?? []));
        }
        return images;
    }

    /// <summary>
    /// The address of a container engine's API on this computer, as <see cref="ImportAsync"/>
    /// takes it: <c>docker</c> is <c>DOCKER_HOST</c>, else Docker's own socket (a named pipe on
    /// Windows); <c>podman</c> is <c>CONTAINER_HOST</c>, else Podman's socket (the user's, then the
    /// system's, on Linux; the default machine's on macOS and Windows).
    /// </summary>
    public static string EngineHost(string engine)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        static string FirstSocket(params string[] paths) => "unix://" + (paths.FirstOrDefault(File.Exists) ?? paths[0]);
        switch (engine)
        {
            case "docker":
                if (Env("DOCKER_HOST") is { } docker) return docker;
                if (OperatingSystem.IsWindows()) return "npipe:////./pipe/docker_engine";
                return FirstSocket("/var/run/docker.sock", Path.Combine(home, ".docker", "run", "docker.sock"));
            case "podman":
                if (Env("CONTAINER_HOST") is { } podman) return podman;
                if (OperatingSystem.IsWindows()) return "npipe:////./pipe/podman-machine-default";
                if (OperatingSystem.IsMacOS())
                {
                    // Podman 5 forwards the machine's API in the temporary directory; older ones under its data.
                    string machines = Path.Combine(home, ".local", "share", "containers", "podman", "machine");
                    return FirstSocket(Path.Combine(Path.GetTempPath(), "podman", "podman-machine-default-api.sock"),
                        Path.Combine(machines, "podman-machine-default", "podman.sock"),
                        Path.Combine(machines, "applehv", "podman.sock"),
                        Path.Combine(machines, "podman.sock"));
                }
                return Env("XDG_RUNTIME_DIR") is { } run
                    ? FirstSocket(Path.Combine(run, "podman", "podman.sock"), "/run/podman/podman.sock")
                    : "unix:///run/podman/podman.sock";
            default:
                throw new ArgumentException($"oci: no such container engine: {engine} (docker or podman)");
        }
    }

    /// <summary>
    /// Brings an image from a container engine on this computer (Docker, or Podman through its
    /// Docker-compatible API) into the cache: the engine writes it as <c>docker save</c> does
    /// (its linux/arm64 variant, where the engine keeps several), and it loads as
    /// <see cref="LoadArchiveAsync"/> loads one, under the names the engine has for it. Nothing
    /// is written to the engine. <paramref name="host"/> is <c>unix://PATH</c>,
    /// <c>npipe:////./pipe/NAME</c> or <c>tcp://HOST:PORT</c> (plain HTTP, as an engine serves on
    /// a trusted address; one that wants TLS is not spoken to), as <see cref="EngineHost"/> gives.
    /// </summary>
    public static async Task<IReadOnlyList<LoadedImage>> ImportAsync(string reference, string host, OciOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(reference);
        ArgumentException.ThrowIfNullOrEmpty(host);
        if (reference.AsSpan().IndexOfAny(" \t\r\n?#&") >= 0) throw new ArgumentException($"oci: \"{reference}\" is not an image reference");
        using var client = EngineClient(host);
        // The engine's newest API (no version in the path): an older one leaves out the platform.
        string platform = Uri.EscapeDataString("{\"os\":\"linux\",\"architecture\":\"arm64\"}");
        string uri = $"http://engine/images/get?names={Uri.EscapeDataString(reference)}&platform={platform}";
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new IOException($"oci: the container engine at {host}: {e.Message}", e);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                string message = body;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                        message = m.GetString() ?? body;
                }
                catch (JsonException)
                {
                    // Not the API's error document: the body as it is.
                }
                if (message.Length > 512) message = message[..512];
                var error = $"oci: the container engine at {host}: {reference}: {message.Trim()} ({(int)response.StatusCode})";
                throw (int)response.StatusCode == 404 ? new FileNotFoundException(error, reference) : new IOException(error);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await LoadArchiveAsync(stream, options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A client whose every request goes to the engine at <paramref name="host"/>.</summary>
    private static HttpClient EngineClient(string host)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        if (host.StartsWith("unix://", StringComparison.Ordinal))
        {
            string path = host["unix://".Length..];
            handler.ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        else if (host.StartsWith("npipe://", StringComparison.Ordinal))
        {
            // npipe:////./pipe/NAME (Docker's spelling), or npipe://./pipe/NAME.
            string path = host["npipe://".Length..].Replace('\\', '/').TrimStart('/');
            const string prefix = "./pipe/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length)
                throw new ArgumentException($"oci: {host} is no named pipe of this computer (npipe:////./pipe/NAME)");
            string name = path[prefix.Length..];
            handler.ConnectCallback = async (_, ct) =>
            {
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(ct).ConfigureAwait(false);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            };
        }
        else if (host.StartsWith("tcp://", StringComparison.Ordinal))
        {
            if (Environment.GetEnvironmentVariable("DOCKER_TLS_VERIFY") is { Length: > 0 } tls && tls != "0")
                throw new ArgumentException($"oci: {host} wants TLS (DOCKER_TLS_VERIFY), which cs-linux does not speak to an engine; use its socket");
            string address = host["tcp://".Length..].TrimEnd('/');
            if (address.Length == 0 || address.Contains('/')) throw new ArgumentException($"oci: {host} is not tcp://HOST:PORT");
            var target = new Uri("http://" + address);
            handler.ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(target.Host, target.IsDefaultPort ? 2375 : target.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        else
        {
            handler.Dispose();
            throw new ArgumentException($"oci: {host}: a container engine is reached by unix://, npipe:// or tcp:// (not ssh:// or another)");
        }
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
