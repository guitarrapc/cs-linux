using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/containers_test.go.</summary>
public class EngineContainersTests
{
    private const string MemTotal = "busybox awk '/^MemTotal:/ { print ($2 > 128 * 1024) ? \"more than 128 MiB\" : \"128 MiB or less\" }' /proc/meminfo";

    /// <summary>A container has the host directories it binds, read-only where the bind says so, and the memory it asks for.</summary>
    [Fact]
    public async Task ContainerHasItsBindsAndMemory()
    {
        using var d = new TestDaemon();
        string shared = OciKit.NewDir(d.Dir, "shared-"), written = OciKit.NewDir(d.Dir, "written-");
        File.WriteAllText(Path.Combine(shared, "note"), "from the host\n");
        string id = await d.Create("bound", new JsonObject
        {
            ["User"] = "root",
            ["Cmd"] = Json.Array("cat /mnt/shared/note; touch /mnt/shared/new 2>/dev/null || echo read-only; echo written > /mnt/written/out\n" + MemTotal),
            ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array(shared + ":/mnt/shared:ro", written + ":/mnt/written"), ["Memory"] = 256 << 20 },
        });
        await d.Start(id);
        Assert.Equal(0, await d.Wait(id));
        Assert.Equal("from the host\nread-only\nmore than 128 MiB\n", (await d.Logs(id)).Stdout);
        Assert.Equal("written\n", File.ReadAllText(Path.Combine(written, "out")));
        Assert.False(File.Exists(Path.Combine(shared, "new")));
        // The daemon's machines have its own memory otherwise.
        string small = await d.Create("small", new JsonObject { ["Cmd"] = Json.Array(MemTotal) });
        await d.Start(small);
        Assert.Equal(0, await d.Wait(small));
        Assert.Equal("128 MiB or less\n", (await d.Logs(small)).Stdout);
    }

    /// <summary>
    /// A container has as many processors as the processor time it asks for takes, and one when it asks
    /// for none; one that asks for more than a machine can have, or less than it can run on, is refused.
    /// </summary>
    [Fact]
    public async Task ContainerHasTheProcessorsItAsksFor()
    {
        using var d = new TestDaemon();
        foreach (var (name, nano, processors) in new[] { ("none", 0L, "1\n"), ("two", 2_000_000_000, "2\n"), ("one-and-a-half", 1_500_000_000, "2\n"), ("half", 500_000_000, "1\n") })
        {
            string id = await d.Create(name, new JsonObject
            {
                // The other CPUs come up once the machine first idles.
                ["Cmd"] = Json.Array("i=0; while [ $(busybox nproc) != " + processors.Trim() + " ] && [ $i -lt 100 ]; do busybox sleep 0.1; i=$((i+1)); done; busybox nproc"),
                ["HostConfig"] = new JsonObject { ["NanoCpus"] = nano },
            });
            Assert.Equal(nano, (await d.Ask("GET", $"/containers/{id}/json"))["HostConfig"]!["NanoCpus"]!.GetValue<long>());
            await d.Start(id);
            Assert.Equal(0, await d.Wait(id));
            Assert.Equal(processors, (await d.Logs(id)).Stdout);
        }
        foreach (var (nano, status) in new[] { (-1L, HttpStatusCode.BadRequest), (9_999_999, HttpStatusCode.BadRequest), (10_000_000, HttpStatusCode.Created), (16_000_000_000, HttpStatusCode.Created), (16_000_000_001, HttpStatusCode.BadRequest) })
            Assert.Equal(status, (await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["NanoCpus"] = nano } })).Status);
    }

    /// <summary>A start that cannot be done is refused with the reason, and leaves the container created, to be removed.</summary>
    [Fact]
    public async Task StartRefusesWhatCannotRun()
    {
        using var d = new TestDaemon();
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        string takenPort = ((IPEndPoint)taken.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string commandless = d.Load(OciKit.Small("no program\n"));
        string dir = OciKit.NewDir(d.Dir, "binds-");
        string file = Path.Combine(dir, "a-file");
        File.WriteAllText(file, "");
        foreach (var (name, config, status) in new (string, JsonObject, HttpStatusCode)[]
        {
            // A bind of a file, which docker serves, is not: a machine mounts directories.
            ("a bind of a file", new JsonObject { ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array(file + ":/data") } }, HttpStatusCode.BadRequest),
            ("a port another program has", new JsonObject
            {
                ["Image"] = d.Image,
                ["HostConfig"] = new JsonObject { ["PortBindings"] = new JsonObject { ["80/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = "127.0.0.1", ["HostPort"] = takenPort }) } },
            }, HttpStatusCode.InternalServerError),
        })
        {
            string id = (await d.Ask("POST", "/containers/create", config))!["Id"].Str();
            var (s, answer) = await d.Do("POST", $"/containers/{id}/start");
            Assert.True(s == status, $"{name}: status {(int)s}: {answer}");
            Assert.Equal("created", (await d.State(id)).Status);
            await d.Ask("DELETE", $"/containers/{id}");
        }
        // What cannot be a bind is refused when the container is made, as docker's refuses it.
        // (Unlike golinux's engine, a named volume is served: a disk of its own.)
        foreach (var (name, binds) in new[]
        {
            ("a bind that is not HOSTDIR:PATH", new[] { "only-one-part" }),
            ("a bind to a relative path", [dir + ":/data", dir + ":relative"]),
            ("a bind of more than three parts", [dir + ":/data:ro:more"]),
            ("a bind with a path for options", [dir + ":/data:/more"]),
        })
        {
            var (s, answer) = await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array(binds) } });
            Assert.True(s == HttpStatusCode.BadRequest, $"{name}: status {(int)s}: {answer}");
        }
        // As docker's: a container without a program is refused when it is made.
        var (st, a) = await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = commandless });
        Assert.True(st == HttpStatusCode.BadRequest, $"an image without a program: status {(int)st}: {a}");
    }

    /// <summary>As docker's, a bind of a host directory that is not there makes it.</summary>
    [Fact]
    public async Task BindMakesItsHostDirectory()
    {
        using var d = new TestDaemon();
        string missing = Path.Combine(d.Dir, "made", "here");
        string id = await d.Create("binds", new JsonObject
        {
            ["Cmd"] = Json.Array("echo written > /data/file"),
            ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array(missing + ":/data") },
        });
        await d.Start(id);
        Assert.Equal(0, await d.Wait(id));
        Assert.Equal("written\n", File.ReadAllText(Path.Combine(missing, "file")));
    }

    [Fact]
    public async Task CreateRefusesARequestThatIsNotJSON()
    {
        using var d = new TestDaemon();
        var response = await d.Http.PostAsync("/containers/create", new StringContent("{", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>With PublishAllPorts every port the image or the client exposes is published at a free port of the host, which inspect and the list tell.</summary>
    [Fact]
    public async Task PublishAllPortsPublishesEveryExposedPort()
    {
        using var d = new TestDaemon();
        string image = d.Load(OciKit.Build(OciKit.Config(section: new JsonObject
        {
            ["Env"] = Json.Array("PATH=/bin"),
            ["Entrypoint"] = Json.Array("/bin/sh", "-c"),
            ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
        }), OciKit.Layer(OciKit.Tools())));
        string id = (await d.Ask("POST", "/containers/create?name=exposed", new JsonObject
        {
            ["Image"] = image,
            ["Cmd"] = Json.Array("while :; do sleep 1; done"),
            ["ExposedPorts"] = new JsonObject { ["9000"] = new JsonObject() },
            ["HostConfig"] = new JsonObject { ["PublishAllPorts"] = true },
        }))!["Id"].Str();
        await d.Start(id);
        var ports = (await d.Ask("GET", "/containers/exposed/json"))!["NetworkSettings"]!["Ports"]!.AsObject();
        var published = new Dictionary<int, int>();
        foreach (var port in new[] { "9000/tcp", "8080/tcp" })
        {
            var bound = ports[port]!.AsArray();
            Assert.True(bound.Count == 1 && bound[0]!["HostIp"].Str() == "127.0.0.1", $"{port} published at {bound.ToJsonString()}");
            int host = int.Parse(bound[0]!["HostPort"].Str(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.NotEqual(0, host);
            published[int.Parse(port[..^4], System.Globalization.CultureInfo.InvariantCulture)] = host;
        }
        Assert.Equal(2, ports.Count);
        var listed = Assert.Single((await d.Ask("GET", "/containers/json"))!.AsArray())!;
        var listedPorts = listed["Ports"]!.AsArray();
        Assert.Equal(2, listedPorts.Count);
        foreach (var p in listedPorts)
        {
            Assert.True(p!["IP"].Str() == "127.0.0.1" && p["Type"].Str() == "tcp" && published[p["PrivatePort"]!.GetValue<int>()] == p["PublicPort"]!.GetValue<int>(), p.ToJsonString());
        }
        await d.Ask("DELETE", "/containers/exposed?force=1");
    }

    /// <summary>
    /// The list of containers has those that run, or all of them, the newest first, and those the
    /// filters let through: by name, ID, state and label, in the API's form of lists or its older
    /// form of sets.
    /// </summary>
    [Fact]
    public async Task ListFiltersContainers()
    {
        using var d = new TestDaemon();
        string network = (await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "backend" }))!["Id"].Str();
        string web = await d.Create("web-1", new JsonObject { ["Labels"] = new JsonObject { ["tier"] = "front" } });
        string db = await d.Create("db-1", new JsonObject
        {
            ["Labels"] = new JsonObject { ["tier"] = "back", ["keep"] = "" },
            ["Cmd"] = Json.Array("while :; do sleep 1; done"),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "backend" },
        });
        await d.Start(db);
        foreach (var (query, want) in new[]
        {
            ("", "/db-1"),
            ("all=1", "/db-1 /web-1"),
            ("all=1&filters={\"name\":[\"web\"]}", "/web-1"),
            ("all=1&filters={\"id\":[\"" + web[..10] + "\"]}", "/web-1"),
            ("filters={\"status\":[\"created\"]}", "/web-1"),
            ("all=1&filters={\"label\":[\"tier=back\"]}", "/db-1"),
            ("all=1&filters={\"label\":[\"keep\"]}", "/db-1"),
            ("all=1&filters={\"label\":[\"tier\"]}", "/db-1 /web-1"),
            ("all=1&filters={\"name\":{\"db\":true}}", "/db-1"),
        })
        {
            string q = string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(kv =>
            {
                int eq = kv.IndexOf('=');
                return kv[..eq] + "=" + Uri.EscapeDataString(kv[(eq + 1)..]);
            }));
            var containers = (await d.Ask("GET", "/containers/json?" + q))!.AsArray();
            string got = string.Join(' ', containers.Select(c => string.Join(',', c!["Names"]!.AsArray().Select(n => n.Str()))));
            Assert.True(got == want, $"{query}: {got}, want {want}");
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("GET", "/containers/json?filters=not-json")).Status);
        // What the list and inspect say of each.
        var all = (await d.Ask("GET", "/containers/json?all=1"))!.AsArray();
        Assert.True(all.Count == 2 && all[0]!["State"].Str() == "running" && all[0]!["Status"].Str().StartsWith("Up ", StringComparison.Ordinal)
            && all[1]!["State"].Str() == "created" && all[1]!["Status"].Str() == "Created" && all[1]!["Labels"]!["tier"].Str() == "front", all.ToJsonString());
        var inspected = (await d.Ask("GET", $"/containers/{db}/json"))!;
        Assert.Equal("back", inspected["Config"]!["Labels"]!["tier"].Str());
        var networks = inspected["NetworkSettings"]!["Networks"]!.AsObject();
        Assert.True(networks.Count == 1 && networks["backend"]!["NetworkID"].Str() == network, networks.ToJsonString());
        inspected = (await d.Ask("GET", $"/containers/{web}/json"))!;
        Assert.True(inspected["NetworkSettings"]!["Networks"]!.AsObject().ContainsKey("bridge"), inspected["NetworkSettings"]!.ToJsonString());
        // The daemon's own description counts them.
        var info = (await d.Ask("GET", "/info"))!;
        Assert.True(info["Containers"]!.GetValue<int>() == 2 && info["ContainersRunning"]!.GetValue<int>() == 1 && info["ContainersStopped"]!.GetValue<int>() == 1
            && info["Images"]!.GetValue<int>() == 1 && info["MemTotal"]!.GetValue<long>() == 128 << 20, info.ToJsonString());
        await d.Ask("DELETE", $"/containers/{db}?force=1");
    }

    /// <summary>Every request about a container names one that is there.</summary>
    [Fact]
    public async Task RequestsForAContainerThatIsNotThere()
    {
        using var d = new TestDaemon();
        foreach (var request in new[]
        {
            "POST /containers/nobody/attach?stream=1",
            "POST /containers/nobody/wait",
            "GET /containers/nobody/logs?stdout=1",
            "POST /containers/nobody/stop",
            "POST /containers/nobody/kill",
            "POST /containers/nobody/resize?h=1&w=1",
            "DELETE /containers/nobody",
            "PUT /containers/nobody/archive?path=/tmp",
            "GET /containers/nobody/archive?path=/tmp",
            "POST /exec/nothing/start",
            "POST /exec/nothing/resize?h=1&w=1",
        })
        {
            var (method, path) = (request[..request.IndexOf(' ')], request[(request.IndexOf(' ') + 1)..]);
            var (status, answer) = await d.Do(method, path);
            string? message = null;
            try
            {
                message = JsonNode.Parse(answer)?["message"]?.GetValue<string>();
            }
            catch (JsonException)
            {
            }
            Assert.True(status == HttpStatusCode.NotFound && !string.IsNullOrEmpty(message), $"{request}: status {(int)status}: {answer}");
        }
        // As docker's: an exec's request is read before its container is looked for.
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("POST", "/containers/nobody/exec", new JsonObject { ["Cmd"] = Json.Array("true") })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/containers/nobody/exec", new JsonObject())).Status);
    }
}
