using System.Net;
using System.Text.Json.Nodes;
using CsLinux.Engine;
using CsLinux.Oci;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/images_test.go and daemon_test.go.</summary>
public class EngineImagesTests
{
    /// <summary>Pulls an image through the daemon and returns the lines of JSON its answer had.</summary>
    private static async Task<List<JsonObject>> Pulled(TestDaemon d, string query)
    {
        var response = await d.Begin("POST", "/images/create?" + query);
        string body = await response.Content.ReadAsStringAsync();
        return [.. body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    private static string Lines(List<JsonObject> lines) => string.Join(" | ", lines.Select(l => l.ToJsonString()));

    /// <summary>
    /// An image pulled from a registry, by tag or by digest, is in the cache under its reference:
    /// listed, inspected, run, and removed by it. A pull that fails says so in its answer, which has begun.
    /// </summary>
    [Fact]
    public async Task ImagePulledFromARegistry()
    {
        using var d = new TestDaemon();
        using var registry = new TestRegistry();
        var pushed = OciKit.Small("pulled\n");
        var other = OciKit.Small("for amd64\n", "amd64");
        var (index, blobs) = OciKit.Index(("linux/amd64", other), ("linux/arm64", pushed));
        foreach (var (k, v) in blobs) registry.Blobs[k] = v;
        registry.Tags["team/app:v1"] = index;
        string host = registry.Host, reference = host + "/team/app:v1";

        // As docker's: the first pull brings the image, the next finds it.
        var lines = await Pulled(d, $"fromImage={host}/team/app&tag=v1");
        Assert.True(lines.Count == 2 && lines[0]["status"].Str() == $"Pulling {reference} (linux/arm64)" && lines[1]["status"].Str() == "Status: Downloaded newer image for " + reference, Lines(lines));
        lines = await Pulled(d, $"fromImage={host}/team/app&tag=v1");
        Assert.True(lines.Count == 2 && lines[1]["status"].Str() == "Status: Image is up to date for " + reference, Lines(lines));
        var images = (await d.Ask("GET", "/images/json"))!.AsArray();
        Assert.Equal(2, images.Count);
        foreach (var image in images)
        {
            var tags = image!["RepoTags"]!.AsArray();
            if (image["Id"].Str() == pushed.Manifest) Assert.Equal(reference, Assert.Single(tags).Str());
            else Assert.Empty(tags);
        }
        Assert.Equal(reference, Assert.Single((await d.Ask("GET", $"/images/{reference}/json"))!["RepoTags"]!.AsArray()).Str());
        string created = (await d.Ask("POST", "/containers/create", new JsonObject { ["Image"] = reference, ["Cmd"] = Json.Array("cat", "/content") }))!["Id"].Str();
        await d.Start(created);
        Assert.Equal(0, await d.Wait(created));
        Assert.Equal("pulled\n", (await d.Logs(created)).Stdout);

        // By digest, the reference has it in place of a tag.
        var byDigest = await Pulled(d, $"fromImage={host}/team/app&tag={pushed.Manifest}");
        Assert.True(byDigest.Count == 2 && byDigest[0]["status"].Str() == $"Pulling {host}/team/app@{pushed.Manifest} (linux/arm64)", Lines(byDigest));
        // Without a tag, it is the image the registry calls latest, which this one does not have.
        var failed = await Pulled(d, $"fromImage={host}/team/app");
        Assert.True(failed.Count == 2 && failed[0]["status"].Str() == $"Pulling {host}/team/app (linux/arm64)", Lines(failed));
        Assert.True(failed[1]["error"]?.Str() is { Length: > 0 } error && failed[1]["errorDetail"]?["message"]?.Str() == error, Lines(failed));
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/images/create?fromSrc=-")).Status);

        var untagged = (await d.Ask("DELETE", $"/images/{reference}"))!.AsArray();
        Assert.Equal(reference, Assert.Single(untagged)!["Untagged"].Str());
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("DELETE", $"/images/{reference}")).Status);
    }

    /// <summary>What an image's configuration says is what inspect tells of it.</summary>
    [Fact]
    public async Task ImageInspectTellsTheConfiguration()
    {
        using var d = new TestDaemon();
        string id = d.Load(OciKit.Build(OciKit.Config(section: new JsonObject
        {
            ["Env"] = Json.Array("PATH=/bin"),
            ["Cmd"] = Json.Array("sh"),
            ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
            ["Volumes"] = new JsonObject { ["/data"] = new JsonObject() },
            ["StopSignal"] = "SIGUSR1",
            ["Healthcheck"] = new JsonObject { ["Test"] = Json.Array("CMD", "true"), ["Interval"] = 5_000_000_000L, ["Retries"] = 3 },
        }), OciKit.Layer(OciKit.Tools())));
        var inspected = (await d.Ask("GET", $"/images/sha256:{id}/json"))!;
        Assert.True(inspected["Id"].Str() == "sha256:" + id && inspected["Architecture"].Str() == "arm64" && inspected["Os"].Str() == "linux"
            && inspected["RepoTags"]!.AsArray().Count == 0, inspected.ToJsonString());
        var c = inspected["Config"]!;
        Assert.Equal("sh", Assert.Single(c["Cmd"]!.AsArray()).Str());
        Assert.True(c["ExposedPorts"]!.AsObject().Count == 1 && c["ExposedPorts"]!.AsObject().ContainsKey("8080/tcp"), c.ToJsonString());
        Assert.True(c["Volumes"]!.AsObject().Count == 1 && c["Volumes"]!.AsObject().ContainsKey("/data"), c.ToJsonString());
        Assert.Equal("SIGUSR1", c["StopSignal"].Str());
        var h = c["Healthcheck"]!;
        Assert.True(h["Test"]!.AsArray().Count == 2 && h["Test"]![1].Str() == "true" && h["Interval"]!.GetValue<long>() == 5_000_000_000L && h["Retries"]!.GetValue<int>() == 3, h.ToJsonString());
        // An image's path is answered under /json only.
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", $"/images/sha256:{id}")).Status);
    }

    /// <summary>
    /// A cache that cannot be made is the daemon's failure, not "no such image": listing, running
    /// and removing images fail, and so does the daemon's own description, which counts the images.
    /// </summary>
    [Fact]
    public async Task ImageCacheThatCannotBeMade()
    {
        if (OperatingSystem.IsWindows()) return;
        string dir = Directory.CreateTempSubdirectory("cslinux-engine-").FullName;
        try
        {
            string blocked = Path.Combine(dir, "a-file");
            File.WriteAllText(blocked, "in the way\n");
            using var daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions { Images = new OciOptions { CacheDirectory = Path.Combine(blocked, "images") } });
            using var http = new HttpClient { BaseAddress = new Uri("http://" + daemon.Host["tcp://".Length..]) };
            foreach (var (method, path, body) in new (string, string, string?)[]
            {
                ("GET", "/images/json", null),
                ("GET", "/images/alpine/json", null),
                ("POST", "/containers/create", "{\"Image\":\"alpine\"}"),
                ("DELETE", "/images/alpine", null),
                ("GET", "/info", null),
            })
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.InternalServerError, $"{method} {path}: status {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A daemon of the default options gives each machine 512 MiB, and has nothing yet.</summary>
    [Fact]
    public async Task DaemonDescribesItsDefaults()
    {
        string dir = Directory.CreateTempSubdirectory("cslinux-engine-").FullName;
        try
        {
            using var daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions { Images = new OciOptions { CacheDirectory = dir } });
            using var http = new HttpClient { BaseAddress = new Uri("http://" + daemon.Host["tcp://".Length..]) };
            var info = JsonNode.Parse(await http.GetStringAsync("/info"))!;
            Assert.True(info["Images"]!.GetValue<int>() == 0 && info["Containers"]!.GetValue<int>() == 0 && info["MemTotal"]!.GetValue<long>() == 512L << 20, info.ToJsonString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
