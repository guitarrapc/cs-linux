using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CsLinux.Oci;

/// <summary>
/// An image reference as docker takes one: [registry/]repository[:tag|@digest]. Docker Hub
/// (registry-1.docker.io, its "library/" namespace for single names) and the tag "latest" are
/// the defaults. A port of go-linux's oci reference parsing (MIT, Copyright (c) Masaaki Goshima).
/// </summary>
internal readonly record struct ImageReference(string Registry, string Repository, string Tag)
{
    private const string DefaultRegistry = "registry-1.docker.io";
    private const string DockerHub = "docker.io";

    public static bool TryParse(string reference, out ImageReference parsed)
    {
        parsed = default;
        string registry = DefaultRegistry, tag = "latest", name = reference;
        int at = name.IndexOf('@');
        if (at >= 0)
        {
            try
            {
                OciImage.DigestHex(name[(at + 1)..]);
            }
            catch (InvalidDataException)
            {
                return false;
            }
            (name, tag) = (name[..at], name[(at + 1)..]);
            // A tag before the digest (name:tag@digest) names nothing the digest does not:
            // docker pull takes the image by the digest. The tag is held to what a tag may be.
            int tagColon = name.LastIndexOf(':');
            if (tagColon > name.LastIndexOf('/'))
            {
                string extra = name[(tagColon + 1)..];
                if (extra.Length == 0 || extra.AsSpan().IndexOfAny(" \t\n?#") >= 0) return false;
                name = name[..tagColon];
            }
        }
        else
        {
            int colon = name.LastIndexOf(':');
            if (colon > name.LastIndexOf('/')) (name, tag) = (name[..colon], name[(colon + 1)..]);
        }
        int slash = name.IndexOf('/');
        if (slash >= 0)
        {
            string first = name[..slash];
            if (first.AsSpan().IndexOfAny('.', ':') >= 0 || first == "localhost")
            {
                registry = first == DockerHub ? DefaultRegistry : first;
                name = name[(slash + 1)..];
            }
        }
        // A repository has names between its slashes (go-linux takes "" as "library/").
        if (name.Length == 0 || name.Split('/').Any(part => part.Length == 0)) return false;
        if (registry == DefaultRegistry && !name.Contains('/')) name = "library/" + name;
        if (name.Length == 0 || tag.Length == 0 || (name + tag).AsSpan().IndexOfAny(" \t\n?#") >= 0) return false;
        parsed = new ImageReference(registry, name, tag);
        return true;
    }

    public static ImageReference Parse(string reference)
        => TryParse(reference, out var r) ? r : throw new ArgumentException($"oci: \"{reference}\" is not an image reference");

    public bool IsDigest => Tag.StartsWith("sha256:", StringComparison.Ordinal);

    public override string ToString() => $"{Registry}/{Repository}{(IsDigest ? "@" : ":")}{Tag}";
}

/// <summary>
/// The distribution API of one repository: manifests (an index's linux/arm64 entry) and blobs,
/// with a bearer token from the registry's token service once it asks for one. A port of
/// go-linux's oci/registry.go.
/// </summary>
internal sealed class RegistryClient
{
    private static readonly HttpClient Shared = new();
    private static readonly string[] ManifestTypes =
    [
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.v2+json",
    ];

    private readonly ImageReference _ref;
    private readonly OciOptions? _options;
    private readonly CancellationToken _ct;
    private readonly HttpClient _client;
    private readonly string _scheme;
    private string? _token;

    public RegistryClient(ImageReference reference, OciOptions? options, CancellationToken ct)
    {
        _ref = reference;
        _options = options;
        _ct = ct;
        _client = options?.HttpClient ?? Shared;
        string host = reference.Registry.Split(':')[0];
        _scheme = host is "localhost" or "127.0.0.1" ? "http" : "https";
    }

    /// <summary>The image's manifest for linux/arm64, and its digest: the image's key in the cache.</summary>
    public (ManifestDocument Manifest, string Digest) Manifest(string tag, int depth)
    {
        if (depth > OciImage.MaxIndexDepth) throw new InvalidDataException("oci: indexes nested too deeply");
        byte[] raw;
        using (var response = Get("manifests/" + tag, ManifestTypes))
        using (var body = response.Content.ReadAsStream(_ct))
            raw = OciImage.ReadDocument(body, "the manifest");
        string digest = OciImage.DigestOf(raw);
        if (tag.StartsWith("sha256:", StringComparison.Ordinal) && digest != tag.ToLowerInvariant())
            throw new InvalidDataException($"oci: the registry's manifest is not the content of {tag}");
        ManifestDocument m;
        try
        {
            m = JsonSerializer.Deserialize(raw, OciJson.Default.ManifestDocument) ?? throw new InvalidDataException("oci: an empty manifest");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"oci: the manifest: {e.Message}", e);
        }
        if (m.Manifests is not { Count: > 0 }) return (m, digest);
        var chosen = OciImage.PlatformOf(m);
        OciImage.DigestHex(chosen.Digest);
        return Manifest(chosen.Digest, depth + 1);
    }

    /// <summary>A blob, checked against its digest as it is read.</summary>
    public Stream Blob(string digest)
    {
        string want = OciImage.DigestHex(digest);
        var response = Get("blobs/" + digest, []);
        return new VerifiedStream(new ResponseStream(response, response.Content.ReadAsStream(_ct)), want);
    }

    private HttpResponseMessage Get(string what, string[] accept)
    {
        string address = $"{_scheme}://{_ref.Registry}/v2/{_ref.Repository}/{what}";
        for (int attempt = 0; ; attempt++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            foreach (var kind in accept) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(kind));
            if (_token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            // A blob's answer is read as it comes: its headers are enough to go on.
            var response = _client.Send(request, HttpCompletionOption.ResponseHeadersRead, _ct);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            // The header as the registry wrote it: .NET's parsed form drops a challenge with a
            // parameter of no value ("flag"), which registries may send.
            string? challenge = response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var raw) ? raw.FirstOrDefault() : null;
            var status = response.StatusCode;
            response.Dispose();
            if (status != HttpStatusCode.Unauthorized || attempt > 0 || challenge is null)
                throw new HttpRequestException($"the registry answered {(int)status} {status} for {what}", null, status);
            Authorize(challenge);
        }
    }

    private void Authorize(string challenge)
    {
        int space = challenge.IndexOf(' ');
        string scheme = space < 0 ? challenge : challenge[..space];
        if (!scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException($"the registry wants authorization of a kind that is not known: \"{challenge}\"");
        var fields = ChallengeFields(space < 0 ? "" : challenge[(space + 1)..]);
        if (!fields.TryGetValue("realm", out var realmText) || !Uri.TryCreate(realmText, UriKind.Absolute, out var realm)
            || (realm.Scheme != "https" && realm.Scheme != _scheme) || realm.Host.Length == 0)
            throw new HttpRequestException($"the registry names no token service: \"{challenge}\"");
        var query = new StringBuilder(realm.Query.TrimStart('?'));
        foreach (var key in new[] { "service", "scope" })
        {
            if (fields.TryGetValue(key, out var v) && v.Length > 0)
                query.Append(query.Length > 0 ? "&" : "").Append(key).Append('=').Append(Uri.EscapeDataString(v));
        }
        var uri = new UriBuilder(realm) { Query = query.ToString() }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(_options?.Username))
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.Username + ":" + _options.Password)));
        using var response = _client.Send(request, _ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"the registry's token service answered {(int)response.StatusCode} {response.StatusCode}", null, response.StatusCode);
        using var body = response.Content.ReadAsStream(_ct);
        try
        {
            using var doc = JsonDocument.Parse(OciImage.ReadDocument(body, "the token"));
            string? token = doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrEmpty(token) && doc.RootElement.TryGetProperty("access_token", out var a) && a.ValueKind == JsonValueKind.String) token = a.GetString();
            _token = string.IsNullOrEmpty(token) ? throw new HttpRequestException("the registry's token service gave no token") : token;
        }
        catch (JsonException e)
        {
            throw new HttpRequestException($"the registry's token service: {e.Message}", e);
        }
    }

    /// <summary>The name="value" fields of a challenge, by lower-case name.</summary>
    internal static Dictionary<string, string> ChallengeFields(string parameters)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string rest = parameters;
        while (rest.Length > 0)
        {
            rest = rest.TrimStart(' ', '\t', ',');
            int eq = rest.IndexOf('=');
            if (eq < 0) break;
            string name = rest[..eq].Trim().ToLowerInvariant();
            rest = rest[(eq + 1)..];
            var value = new StringBuilder();
            if (rest.StartsWith('"'))
            {
                int i = 1;
                for (; i < rest.Length && rest[i] != '"'; i++)
                {
                    if (rest[i] == '\\' && i + 1 < rest.Length) i++;
                    value.Append(rest[i]);
                }
                rest = rest[Math.Min(i + 1, rest.Length)..];
            }
            else
            {
                int end = rest.IndexOf(',');
                if (end < 0) end = rest.Length;
                value.Append(rest[..end].Trim());
                rest = rest[end..];
            }
            fields[name] = value.ToString();
        }
        return fields;
    }

    /// <summary>A response's body that disposes the response with it.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream body) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => body.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => body.Read(buffer);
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
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
