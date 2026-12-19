using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using CsLinux.Engine;
using CsLinux.Oci;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/engine_test.go.</summary>
public class EngineBasicsTests
{
    [Fact]
    public async Task ContainerRunsToItsEnd()
    {
        using var d = new TestDaemon();
        string id = await d.Create("once", new JsonObject
        {
            ["Cmd"] = Json.Array("echo to stdout as $(id -un) with $ADDED; echo to stderr >&2; exit 4"),
            ["Env"] = Json.Array("ADDED=the client's"),
        });
        // The client waits before it starts, as docker's does: the wait's answer begins, and ends
        // with the program's.
        var waiting = await d.Begin("POST", $"/containers/{id}/wait?condition=next-exit");
        await d.Start(id);
        Assert.Equal(4, await TestDaemon.ExitCodeOf(waiting));
        // The image's entrypoint (sh -c) ran the client's command, as the image's user.
        Assert.Equal(("to stdout as app with the client's\n", "to stderr\n"), await d.Logs(id));
        var inspected = (await d.Ask("GET", "/containers/once/json"))!;
        Assert.Equal("/once", inspected["Name"].Str());
        Assert.Equal(("exited", false, 4), await d.State(id));
        // Listed among all, not among the running; gone once removed.
        Assert.Empty((await d.Ask("GET", "/containers/json"))!.AsArray());
        var listed = Assert.Single((await d.Ask("GET", "/containers/json?all=1"))!.AsArray())!;
        Assert.Equal(id, listed["Id"].Str());
        Assert.Equal("/once", listed["Names"]![0].Str());
        Assert.Equal("exited", listed["State"].Str());
        Assert.StartsWith("Exited (4)", listed["Status"].Str());
        await d.Ask("DELETE", "/containers/" + id[..12]);
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", "/containers/once/json")).Status);
    }

    [Fact]
    public async Task ContainerServesExecAndFiles()
    {
        using var d = new TestDaemon();
        string id = await d.Create("server", new JsonObject
        {
            ["Cmd"] = Json.Array("exec nc -lk -p 9000 -e sh -c 'read line; echo \"heard: $line\"'"),
            ["HostConfig"] = new JsonObject { ["PortBindings"] = new JsonObject { ["9000/tcp"] = new JsonArray(new JsonObject { ["HostPort"] = "" }) } },
        });
        await d.Start(id);
        // The port the client did not choose is the one the container tells.
        var bound = (await d.Ask("GET", $"/containers/{id}/json"))!["NetworkSettings"]!["Ports"]!["9000/tcp"]!.AsArray();
        Assert.Single(bound);
        Assert.Equal("127.0.0.1", bound[0]!["HostIp"].Str());
        int port = int.Parse(bound[0]!["HostPort"].Str(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotEqual(0, port);
        string answer = "";
        for (int i = 0; i < 100 && answer.Length == 0; i++)
        {
            try
            {
                using var conn = new TcpClient();
                await conn.ConnectAsync(IPAddress.Loopback, port);
                var s = conn.GetStream();
                // A connection that comes before the container's server listens is ended at once.
                await s.WriteAsync("through the port\n"u8.ToArray());
                answer = await new StreamReader(s).ReadToEndAsync();
            }
            catch (IOException)
            {
            }
            if (answer.Length == 0) await Task.Delay(50);
        }
        Assert.Equal("heard: through the port\n", answer);

        // A program beside the container's own.
        Assert.Equal(("beside\n", "oops\n", 3), await d.Exec(id, "sh", "-c", "echo beside; echo oops >&2; exit 3"));
        var (_, stderr, code) = await d.Exec(id, "no-such-program");
        Assert.True(code == 127 && stderr.Contains("no-such-program", StringComparison.Ordinal), $"{stderr}, exit code {code}");

        // Files in, and out again: into a directory that is there, as docker's has it.
        Assert.Equal(0, (await d.Exec(id, "busybox", "mkdir", "/tmp/in")).Code);
        var put = await d.Http.PutAsync($"/containers/{id}/archive?path=/tmp/in", new ByteArrayContent(OciKit.Layer(OciKit.File("note.txt", "copied in\n"))));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal("copied in\n", (await d.Exec(id, "cat", "/tmp/in/note.txt")).Stdout);
        var got = await d.Http.GetAsync($"/containers/{id}/archive?path=/tmp/in/note.txt");
        Assert.Equal(HttpStatusCode.OK, got.StatusCode);
        using (var tar = new TarReader(await got.Content.ReadAsStreamAsync()))
        {
            var entry = tar.GetNextEntry()!;
            Assert.Equal("note.txt", entry.Name);
            Assert.Equal("copied in\n", new StreamReader(entry.DataStream!).ReadToEnd());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", $"/containers/{id}/archive?path=/no/such")).Status);

        // Stopped, the container keeps its files for its next start.
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("DELETE", $"/containers/{id}")).Status);
        await d.Ask("POST", $"/containers/{id}/stop?t=5");
        await d.Start(id);
        Assert.Equal("copied in\n", (await d.Exec(id, "cat", "/tmp/in/note.txt")).Stdout);
        await d.Ask("DELETE", $"/containers/{id}?force=1");
    }

    [Fact]
    public async Task ContainerTakesItsInputFromAnAttachedClient()
    {
        using var d = new TestDaemon();
        string id = await d.Create("reader", new JsonObject
        {
            ["Entrypoint"] = Json.Array("cat"), ["OpenStdin"] = true, ["StdinOnce"] = true, ["AttachStdin"] = true,
        });
        // As docker run -i: attach, then start, then write and end the input.
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdin=1&stdout=1&stderr=1");
        await d.Start(id);
        await h.Write("typed by the client\n");
        h.CloseWrite();
        Assert.Equal("typed by the client\n", (await TestDaemon.Streams(h.Stream)).Stdout);
        Assert.Equal(0, await d.Wait(id));
    }

    [Fact]
    public async Task ContainersOfANetworkFindEachOther()
    {
        using var d = new TestDaemon();
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "backend" });
        string server = await d.Create("db", new JsonObject
        {
            ["Cmd"] = Json.Array("exec nc -lk -p 9000 -e sh -c 'read line; echo \"db heard: $line\"'"),
            ["HostConfig"] = new JsonObject { ["NetworkMode"] = "backend" },
        });
        await d.Start(server);
        string client = await d.Create("app", new JsonObject
        {
            ["Cmd"] = Json.Array("while ! echo \"from $(hostname)\" | nc -w 2 db 9000; do sleep 0.1; done"),
            ["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { ["backend"] = new JsonObject() } },
        });
        await d.Start(client);
        Assert.Equal(0, await d.Wait(client));
        Assert.Equal("db heard: from app\n", (await d.Logs(client)).Stdout);
        // As docker's: a container of a network that is not there is refused when it is made.
        var (status, _) = await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["NetworkMode"] = "nowhere" } });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task WhatIsNotThere()
    {
        using var d = new TestDaemon();
        foreach (var (method, path, body) in new (string, string, JsonNode?)[]
        {
            ("POST", "/containers/create", new JsonObject { ["Image"] = "no-such-image:latest" }),
            ("POST", "/containers/nobody/start", null),
            ("GET", "/containers/nobody/json", null),
            ("GET", "/images/no-such/json", null),
            ("GET", "/exec/nothing/json", null),
            ("GET", "/networks/nowhere", null),
            // (golinux has no volumes, so its /volumes is not there; cslinux's has them.)
            ("GET", "/volumes/nothing", null),
        })
        {
            var (status, answer) = await d.Do(method, path, body);
            Assert.True(status == HttpStatusCode.NotFound, $"{method} {path}: status {(int)status}: {answer}");
        }
        await d.Create("taken", new JsonObject());
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", "/containers/create?name=taken", new JsonObject { ["Image"] = d.Image })).Status);
        // What the daemon tells of itself and its images.
        var version = (await d.Ask("GET", "/version"))!;
        Assert.True(version["ApiVersion"].Str() != "" && version["Os"].Str() == "linux" && version["Arch"].Str() == "arm64", version.ToJsonString());
        var image = Assert.Single((await d.Ask("GET", "/images/json"))!.AsArray())!;
        Assert.Equal("sha256:" + d.Image, image["Id"].Str());
        Assert.NotEqual(0, image["Size"]!.GetValue<long>());
        var inspected = (await d.Ask("GET", $"/images/{d.Image[..12]}/json"))!;
        Assert.Equal("app", inspected["Config"]!["User"].Str());
        Assert.Equal(2, inspected["Config"]!["Entrypoint"]!.AsArray().Count);
        using var head = await d.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/_ping"));
        Assert.True(head.Headers.Contains("Api-Version"), head.ToString());
    }

    [Fact]
    public async Task ListenServesOnAPortOfItsOwn()
    {
        string dir = Directory.CreateTempSubdirectory("cslinux-engine-").FullName;
        try
        {
            var daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions { Images = new OciOptions { CacheDirectory = dir } });
            Assert.StartsWith("tcp://", daemon.Host);
            string address = daemon.Host["tcp://".Length..];
            using var http = new HttpClient();
            Assert.Equal("OK", await http.GetStringAsync($"http://{address}/_ping"));
            daemon.Dispose();
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync($"http://{address}/_ping"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
