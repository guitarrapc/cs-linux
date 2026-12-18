using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// A registry on 127.0.0.1 that serves one OCI layout as repository "test/app", behind a token
/// service that wants user "u" with password "p", the way Docker Hub's does.
/// </summary>
public sealed class FakeRegistry : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _layout;
    private readonly CancellationTokenSource _stop = new();
    public string Host { get; }
    public int BlobRequests;

    public FakeRegistry(string layout)
    {
        _layout = layout;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Host = $"127.0.0.1:{port}";
        _listener.Prefixes.Add($"http://{Host}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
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
                Answer(c);
            }
            catch (Exception)
            {
                c.Response.StatusCode = 500;
            }
            c.Response.Close();
        }
    }

    private void Answer(HttpListenerContext c)
    {
        string path = c.Request.Url!.AbsolutePath;
        if (path == "/token")
        {
            string want = "Basic " + Convert.ToBase64String("u:p"u8.ToArray());
            if (c.Request.Headers["Authorization"] != want || c.Request.QueryString["scope"] != "repository:test/app:pull")
            {
                c.Response.StatusCode = 401;
                return;
            }
            Write(c, "application/json", "{\"token\":\"secret-token\"}"u8.ToArray());
            return;
        }
        if (c.Request.Headers["Authorization"] != "Bearer secret-token")
        {
            c.Response.StatusCode = 401;
            c.Response.AddHeader("WWW-Authenticate", $"Bearer realm=\"http://{Host}/token\",service=\"fake\",scope=\"repository:test/app:pull\"");
            return;
        }
        const string prefix = "/v2/test/app/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            c.Response.StatusCode = 404;
            return;
        }
        string rest = path[prefix.Length..];
        if (rest.StartsWith("manifests/", StringComparison.Ordinal))
        {
            string tag = rest["manifests/".Length..];
            byte[] doc;
            if (tag.StartsWith("sha256:", StringComparison.Ordinal)) doc = Blob(tag);
            else if (tag == "v1") doc = File.ReadAllBytes(Path.Combine(_layout, "index.json"));
            else
            {
                c.Response.StatusCode = 404;
                return;
            }
            Write(c, "application/vnd.oci.image.index.v1+json", doc);
            return;
        }
        if (rest.StartsWith("blobs/", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref BlobRequests);
            Write(c, "application/octet-stream", Blob(rest["blobs/".Length..]));
            return;
        }
        c.Response.StatusCode = 404;
    }

    private byte[] Blob(string digest) => File.ReadAllBytes(Path.Combine(_layout, "blobs", "sha256", digest["sha256:".Length..]));

    private static void Write(HttpListenerContext c, string type, byte[] body)
    {
        c.Response.StatusCode = 200;
        c.Response.ContentType = type;
        c.Response.ContentLength64 = body.Length;
        c.Response.OutputStream.Write(body);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
    }
}

public sealed class RegistryTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-registry-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Theory]
    [InlineData("alpine", "registry-1.docker.io/library/alpine:latest")]
    [InlineData("alpine:3.20", "registry-1.docker.io/library/alpine:3.20")]
    [InlineData("docker.io/library/alpine", "registry-1.docker.io/library/alpine:latest")]
    [InlineData("user/app:1", "registry-1.docker.io/user/app:1")]
    [InlineData("ghcr.io/owner/repo:tag", "ghcr.io/owner/repo:tag")]
    [InlineData("localhost:5000/app", "localhost:5000/app:latest")]
    [InlineData("app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "registry-1.docker.io/library/app@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("python:3.13-alpine@sha256:0000000000000000000000000000000000000000000000000000000000000000", "registry-1.docker.io/library/python@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("localhost:5000/team/app:v1@sha256:0000000000000000000000000000000000000000000000000000000000000000", "localhost:5000/team/app@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("localhost:5000/app@sha256:0000000000000000000000000000000000000000000000000000000000000000", "localhost:5000/app@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    public void ReferencesParseAsDockerDoes(string reference, string full)
        => Assert.Equal(full, ImageReference.Parse(reference).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("app@sha256:12")]
    [InlineData("a b")]
    [InlineData("name:@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("name:has space@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
    public void BadReferencesAreRefused(string reference) => Assert.False(ImageReference.TryParse(reference, out _));

    [Fact]
    public void ChallengeFieldsAreRead()
    {
        var f = RegistryClient.ChallengeFields("realm=\"https://auth.example/token\",service=\"x\", scope=\"repository:a/b:pull\"");
        Assert.Equal("https://auth.example/token", f["realm"]);
        Assert.Equal("repository:a/b:pull", f["scope"]);
    }

    [Fact]
    public async Task PullsWithATokenAndCachesByReference()
    {
        string layout = TestImages.Build(_temp);
        using var registry = new FakeRegistry(layout);
        var options = new OciOptions { CacheDirectory = Path.Combine(_temp, "cache"), Username = "u", Password = "p" };
        string reference = $"{registry.Host}/test/app:v1";
        using (var image = await OciImage.PullAsync(reference, options))
        {
            Assert.Equal("app", image.Config.User);
            Assert.NotNull(image.Id);
        }
        int blobs = registry.BlobRequests;
        // A second pull finds the conversion: only the manifest is asked for.
        using (var again = await OciImage.PullAsync(reference, options))
            Assert.Equal(blobs, registry.BlobRequests);
        var cached = Assert.Single(OciImage.List(options));
        Assert.Equal([reference], cached.References);
        using (var opened = OciImage.Open(reference, options)) Assert.Equal(cached.Id, opened.Id);
        using (var byId = OciImage.Open(cached.Id[..12], options)) Assert.Equal(cached.Id, byId.Id);
        OciImage.Remove(reference, options);
        Assert.Empty(OciImage.List(options));
    }

    [Fact]
    public async Task AWrongPasswordIsRefused()
    {
        string layout = TestImages.Build(_temp);
        using var registry = new FakeRegistry(layout);
        var options = new OciOptions { CacheDirectory = Path.Combine(_temp, "cache"), Username = "u", Password = "wrong" };
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => OciImage.PullAsync($"{registry.Host}/test/app:v1", options));
        Assert.Contains("token service", e.Message);
    }
}
