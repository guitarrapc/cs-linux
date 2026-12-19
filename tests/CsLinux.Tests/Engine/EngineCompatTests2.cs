using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace CsLinux.Tests.Engine;

public partial class EngineCompatTests
{
    /// <summary>The description the API gives of a path of a container (the X-Docker-Container-Path-Stat of a HEAD), with the answer's status.</summary>
    private static async Task<(HttpStatusCode, JsonObject?)> PathStatOf(TestDaemon d, string id, string path)
    {
        using var response = await d.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/containers/{id}/archive?path={path}"));
        if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, null);
        return (response.StatusCode, JsonNode.Parse(Convert.FromBase64String(response.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!.AsObject());
    }

    // Go's fs.FileMode bits, which docker's description has.
    private const uint ModeDir = 1u << 31, ModeSymlink = 1u << 27, ModeType = ModeDir | ModeSymlink;

    /// <summary>
    /// As docker's, a path's description tells a directory from a file and a link from both (docker
    /// cp reads it to decide where a copy goes), and a path that is not there is not found.
    /// </summary>
    [Fact]
    public async Task PathStatTellsWhatThePathIs()
    {
        using var d = new TestDaemon();
        string id = await d.Running("described");
        var (_, stderr, code) = await d.Exec(id, "sh", "-c", "busybox mkdir -p /tmp/dir && printf abc > /tmp/dir/file && busybox ln -s file /tmp/dir/link && busybox ln -s link /tmp/dir/chain && busybox ln -s /tmp/dir/chain /tmp/absolute && busybox ln -s ../dir/./link /tmp/dir/up && busybox ln -s loop /tmp/loop && busybox ln -s dir /tmp/dirlink");
        Assert.True(code == 0, stderr);
        foreach (var (path, mode, size, target, name) in new (string, uint, long, string, string)[]
        {
            ("/tmp/dir", ModeDir, -1, "", "dir"),
            ("/tmp/dir/file", 0, 3, "", "file"),
            // A link's target is where it leads, as docker's: every link on the way followed.
            ("/tmp/dir/link", ModeSymlink, -1, "/tmp/dir/file", "link"),
            ("/tmp/dir/chain", ModeSymlink, -1, "/tmp/dir/file", "chain"),
            ("/tmp/absolute", ModeSymlink, -1, "/tmp/dir/file", "absolute"),
            ("/tmp/dir/up", ModeSymlink, -1, "/tmp/dir/file", "up"),
            ("/tmp/dirlink", ModeSymlink, -1, "/tmp/dir", "dirlink"),
            // A path that ends in "/" or "/." is the directory it leads to, and one that ends in "/." is named ".".
            ("/tmp/dirlink/", ModeDir, -1, "", "dirlink"),
            ("/tmp/dirlink/.", ModeDir, -1, "", "."),
            ("/tmp/dir/.", ModeDir, -1, "", "."),
        })
        {
            var (status, stat) = await PathStatOf(d, id, path);
            Assert.True(status == HttpStatusCode.OK, $"{path}: status {(int)status}");
            uint m = stat!["mode"]!.GetValue<uint>();
            Assert.True((m & ModeType) == mode && (size < 0 || stat["size"]!.GetValue<long>() == size) && stat["linkTarget"].Str() == target && stat["name"].Str() == name,
                $"{path}: {stat.ToJsonString()}");
        }
        Assert.Equal(HttpStatusCode.InternalServerError, (await PathStatOf(d, id, "/tmp/dir/file/")).Item1);
        Assert.Equal(HttpStatusCode.InternalServerError, (await PathStatOf(d, id, "/tmp/loop")).Item1);
        Assert.Equal(HttpStatusCode.NotFound, (await PathStatOf(d, id, "/no/such/path")).Item1);
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", $"/containers/{id}/archive?path=/no/such/path")).Status);
        await d.Ask("DELETE", $"/containers/{id}?force=1");
    }

    /// <summary>
    /// As docker's, a container's network aliases are names its fellow containers find it by
    /// (compose's service names among them), and inspect shows them; a container is found while it runs only.
    /// </summary>
    [Fact]
    public async Task NetworkAliasesNameAContainer()
    {
        using var d = new TestDaemon();
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "proj_default" });
        static JsonObject Endpoint(params string[] aliases) => new() { ["EndpointsConfig"] = new JsonObject { ["proj_default"] = new JsonObject { ["Aliases"] = Json.Array(aliases) } } };
        string server = await d.Create("proj-db-1", new JsonObject
        {
            ["Cmd"] = Json.Array("exec nc -lk -p 9000 -e sh -c 'read line; echo \"db heard: $line\"'"),
            ["NetworkingConfig"] = Endpoint("db", "proj-db-1"),
        });
        await d.Start(server);
        string client = await d.Create("proj-app-1", new JsonObject
        {
            ["Cmd"] = Json.Array("while ! echo \"from $(hostname)\" | nc -w 2 db 9000; do sleep 0.1; done"),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "proj_default" },
            ["NetworkingConfig"] = Endpoint("app"),
        });
        await d.Start(client);
        Assert.Equal(0, await d.Wait(client));
        Assert.Equal("db heard: from proj-app-1\n", (await d.Logs(client)).Stdout);
        var endpoint = (await d.Ask("GET", $"/containers/{server}/json"))!["NetworkSettings"]!["Networks"]!["proj_default"]!;
        Assert.Equal("db proj-db-1", string.Join(' ', endpoint["Aliases"]!.AsArray().Select(a => a.Str())));
        Assert.Equal("proj-db-1 db", string.Join(' ', endpoint["DNSNames"]!.AsArray().Select(a => a.Str())));

        // Found on its network while it runs: not when it was only made (here booted for a copy),
        // nor once it has stopped.
        string cache = await d.Create("proj-cache-1", new JsonObject { ["Cmd"] = Json.Array("sleep 1000"), ["NetworkingConfig"] = Endpoint("cache") });
        Assert.Equal(HttpStatusCode.OK, (await d.Do("GET", $"/containers/{cache}/archive?path=/etc/hostname")).Status);
        async Task<bool> Resolves(string name) => (await d.Exec(server, "sh", "-c", "busybox nslookup " + name)).Code == 0;
        Assert.False(await Resolves("cache") || await Resolves("proj-cache-1"), "a container that was only made is found on its network");
        await d.Start(cache);
        Assert.True(await Resolves("cache") && await Resolves("proj-cache-1"), "a running container is not found on its network");
        await d.Ask("POST", $"/containers/{cache}/stop?t=0");
        Assert.False(await Resolves("cache") || await Resolves("proj-cache-1"), "a container that stopped is found on its network");
        await d.Start(cache);
        Assert.True(await Resolves("cache"), "a container started again is not found on its network");
        foreach (var c in new[] { cache, server }) await d.Ask("DELETE", $"/containers/{c}?force=1");
    }

    /// <summary>As docker's, a container named as compose names those of a project in a directory with "_" in its name runs on its network.</summary>
    [Fact]
    public async Task ContainerWithUnderscoreRunsOnANetwork()
    {
        using var d = new TestDaemon();
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "my_app_default" });
        string id = await d.Create("my_app-web-1", new JsonObject
        {
            ["Cmd"] = Json.Array("busybox nslookup my_app-web-1 > /dev/null"),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "my_app_default" },
        });
        var (status, answer) = await d.Do("POST", $"/containers/{id}/start");
        Assert.True(status == HttpStatusCode.NoContent, $"the start: status {(int)status}: {answer}");
        Assert.Equal(0, await d.Wait(id));
        await d.Ask("DELETE", $"/containers/{id}");
    }

    /// <summary>An exec's resize that comes while the exec starts waits for its start: it is never a failure of the server.</summary>
    [Fact]
    public async Task ExecResizeDuringItsStart()
    {
        using var d = new TestDaemon();
        string id = await d.Running("resized");
        for (int i = 0; i < 5; i++)
        {
            string exec = await d.ExecCreated(id, new JsonObject { ["Cmd"] = Json.Array("sleep", "1000"), ["Tty"] = true });
            var started = d.Do("POST", $"/exec/{exec}/start", new JsonObject { ["Detach"] = true });
            while (true)
            {
                var (status, answer) = await d.Do("POST", $"/exec/{exec}/resize?h=10&w=20");
                if (status == HttpStatusCode.OK) break;
                Assert.True(status == HttpStatusCode.Conflict, $"a resize while the exec starts: status {(int)status}: {answer}");
            }
            Assert.Equal(HttpStatusCode.OK, (await started).Status);
        }
        await d.Ask("DELETE", $"/containers/{id}?force=1");
    }

    /// <summary>As docker's, a container removed when it ends does not start again in the while before its removal: a start then is refused, never run.</summary>
    [Fact]
    public async Task AutoRemovedContainerDoesNotStartAgainBeforeItsRemoval()
    {
        using var d = new TestDaemon();
        for (int i = 0; i < 3; i++)
        {
            string id = await d.Create("", new JsonObject { ["Cmd"] = Json.Array("true"), ["HostConfig"] = new JsonObject { ["AutoRemove"] = true } });
            await d.Start(id);
            while (true)
            {
                var (status, answer) = await d.Do("POST", $"/containers/{id}/start");
                if (status == HttpStatusCode.NotFound) break;
                Assert.True(status is HttpStatusCode.NotModified or HttpStatusCode.Conflict, $"a start of a container that ends to be removed: status {(int)status}: {answer}");
                // Nor is it removed a second time: its removal is on its way.
                (status, answer) = await d.Do("DELETE", $"/containers/{id}");
                if (status == HttpStatusCode.NotFound) break;
                Assert.True(status == HttpStatusCode.Conflict, $"a removal of a container that ends to be removed: status {(int)status}: {answer}");
            }
        }
    }

    /// <summary>As docker's, a network is removed only when no container runs on it, whichever of a start and the removal comes first.</summary>
    [Fact]
    public async Task NetworkRemovalAndAStartDoNotBothSucceed()
    {
        using var d = new TestDaemon();
        for (int i = 0; i < 5; i++)
        {
            string network = (await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "contested" }))!["Id"].Str();
            string id = await d.Create("", new JsonObject { ["Cmd"] = Json.Array("sleep 1000"), ["HostConfig"] = new JsonObject { ["NetworkMode"] = "contested" } });
            var started = d.Do("POST", $"/containers/{id}/start");
            var (removal, _) = await d.Do("DELETE", "/networks/" + network);
            var (start, _) = await started;
            Assert.False(removal == HttpStatusCode.NoContent && start == HttpStatusCode.NoContent, "the network was removed and a container started on it");
            await d.Ask("DELETE", $"/containers/{id}?force=1");
            if (removal != HttpStatusCode.NoContent) await d.Ask("DELETE", "/networks/" + network);
        }
    }

    /// <summary>As docker's, the end of a container's run ends its execs: one that starts as the run ends is ended with it, or is refused.</summary>
    [Fact]
    public async Task ExecStartedAsARunEndsDoesNotOutliveIt()
    {
        using var d = new TestDaemon();
        string id = await d.Create("", new JsonObject { ["Cmd"] = Json.Array("sleep 0.3") });
        await d.Start(id);
        var execs = new List<string>();
        while (true)
        {
            // The run may end between any two requests: a refusal ends the loop.
            var (status, answer) = await d.Do("POST", $"/containers/{id}/exec", new JsonObject { ["Cmd"] = Json.Array("sleep", "1000") });
            if (status != HttpStatusCode.Created) break;
            string exec = JsonNode.Parse(answer)!["Id"].Str();
            if ((await d.Do("POST", $"/exec/{exec}/start", new JsonObject { ["Detach"] = true })).Status != HttpStatusCode.OK) break;
            execs.Add(exec);
        }
        Assert.Equal(0, await d.Wait(id));
        var deadline = DateTime.UtcNow.AddMinutes(1);
        foreach (var e in execs)
        {
            while ((await d.Ask("GET", $"/exec/{e}/json"))!["Running"]!.GetValue<bool>())
            {
                Assert.True(DateTime.UtcNow < deadline, $"exec {e} runs after its container's end");
                await Task.Delay(10);
            }
        }
        await d.Ask("DELETE", $"/containers/{id}");
    }

    /// <summary>As docker's, a running container that is removed is killed: a wait for its removal answers with the exit code of a killed program.</summary>
    [Fact]
    public async Task RemovedRunningContainerEndsKilled()
    {
        using var d = new TestDaemon();
        string id = await d.Running("removed-running");
        var waited = await d.Begin("POST", $"/containers/{id}/wait?condition=removed");
        await d.Ask("DELETE", $"/containers/{id}?force=1");
        Assert.Equal(137, await TestDaemon.ExitCodeOf(waited));
    }
}
