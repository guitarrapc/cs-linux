using System.Buffers.Binary;
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Engine;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

public sealed class EngineFixture : IDisposable
{
    public string Temp { get; } = Directory.CreateTempSubdirectory("cslinux-engine-").FullName;
    public DockerDaemon Daemon { get; }
    public string ImageId { get; }
    public HttpClient Http { get; }
    public IPEndPoint EndPoint { get; }

    public EngineFixture()
    {
        var options = new OciOptions { CacheDirectory = Path.Combine(Temp, "cache") };
        using (var image = OciImage.Load(TestImages.Build(Temp), options)) ImageId = image.Id!;
        Daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions { Images = options, Network = new NetworkConfig(), VolumeDirectory = Path.Combine(Temp, "volumes") });
        EndPoint = IPEndPoint.Parse(Daemon.Host["tcp://".Length..]);
        Http = new HttpClient { BaseAddress = new Uri("http://" + EndPoint + "/v1.47/"), Timeout = TimeSpan.FromMinutes(2) };
    }

    public void Dispose()
    {
        Http.Dispose();
        Daemon.Dispose();
        Directory.Delete(Temp, recursive: true);
    }
}

public sealed class EngineTests(EngineFixture fixture) : IClassFixture<EngineFixture>
{
    private readonly HttpClient _http = fixture.Http;

    private async Task<string> CreateAsync(string? name, string script, Action<JsonObject>? more = null)
    {
        var request = new JsonObject
        {
            ["Image"] = fixture.ImageId,
            ["Entrypoint"] = new JsonArray("/bin/sh", "-c"),
            ["Cmd"] = new JsonArray(script),
        };
        more?.Invoke(request);
        var r = await _http.PostAsync("containers/create" + (name is null ? "" : "?name=" + name), JsonContent.Create(request));
        Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!["Id"]!.GetValue<string>();
    }

    private async Task StartAsync(string id)
    {
        var r = await _http.PostAsync($"containers/{id}/start", null);
        Assert.True(r.StatusCode == HttpStatusCode.NoContent, await r.Content.ReadAsStringAsync());
    }

    private async Task<int> WaitAsync(string id)
    {
        var r = await _http.PostAsync($"containers/{id}/wait", null);
        return (await r.Content.ReadFromJsonAsync<JsonObject>())!["StatusCode"]!.GetValue<int>();
    }

    private async Task<JsonObject> InspectAsync(string id) => (await _http.GetFromJsonAsync<JsonObject>($"containers/{id}/json"))!;

    /// <summary>Splits the API's multiplexed stream into its stdout and stderr.</summary>
    private static (string Stdout, string Stderr) Demux(byte[] data)
    {
        var o = new StringBuilder();
        var e = new StringBuilder();
        for (int i = 0; i + 8 <= data.Length;)
        {
            int n = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i + 4));
            (data[i] == 2 ? e : o).Append(Encoding.UTF8.GetString(data, i + 8, n));
            i += 8 + n;
        }
        return (o.ToString(), e.ToString());
    }

    /// <summary>Sends a request whose answer takes the connection over (attach, exec), and gives the connection after the answer's head.</summary>
    private async Task<(Socket, Stream)> HijackAsync(string path, string? body = null)
    {
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(fixture.EndPoint);
        var stream = new NetworkStream(s);
        var bytes = Encoding.UTF8.GetBytes(body ?? "");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /v1.47/{path} HTTP/1.1\r\nHost: docker\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\n\r\n"));
        await stream.WriteAsync(bytes);
        // The head, to its empty line, a byte at a time: what follows is the stream.
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            Assert.Equal(1, await stream.ReadAsync(one));
            head.Append((char)one[0]);
        }
        Assert.StartsWith("HTTP/1.1 101", head.ToString());
        return (s, stream);
    }

    [Fact]
    public async Task VersionAndImagesAreServed()
    {
        Assert.Equal("OK", await _http.GetStringAsync("_ping"));
        var version = (await _http.GetFromJsonAsync<JsonObject>("version"))!;
        Assert.Equal("1.47", version["ApiVersion"]!.GetValue<string>());
        var images = (await _http.GetFromJsonAsync<JsonArray>("images/json"))!;
        Assert.Contains(images, i => i!["Id"]!.GetValue<string>() == "sha256:" + fixture.ImageId);
        var image = (await _http.GetFromJsonAsync<JsonObject>($"images/{fixture.ImageId}/json"))!;
        Assert.Equal("app", image["Config"]!["User"]!.GetValue<string>());
        Assert.Equal("SIGINT", image["Config"]!["StopSignal"]!.GetValue<string>());
        var missing = await _http.GetAsync("containers/nope/json");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("No such container", (await missing.Content.ReadFromJsonAsync<JsonObject>())!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task AContainerRunsWaitsAndKeepsItsLogs()
    {
        string id = await CreateAsync("logs", "echo out; echo err >&2; id -un; exit 3", r => r["Env"] = new JsonArray("X=1"));
        var conflict = await _http.PostAsync("containers/create?name=logs", JsonContent.Create(new JsonObject { ["Image"] = fixture.ImageId }));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("created", (await InspectAsync(id))["State"]!["Status"]!.GetValue<string>());
        await StartAsync(id);
        Assert.Equal(3, await WaitAsync(id));
        var (stdout, stderr) = Demux(await _http.GetByteArrayAsync($"containers/{id}/logs?stdout=1&stderr=1"));
        Assert.Equal("out\napp\n", stdout);
        Assert.Equal("err\n", stderr);
        var state = (await InspectAsync(id))["State"]!;
        Assert.Equal("exited", state["Status"]!.GetValue<string>());
        Assert.Equal(3, state["ExitCode"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"containers/{id}")).StatusCode);
    }

    [Fact]
    public async Task ExecRunsBesideTheContainersProgram()
    {
        string id = await CreateAsync(null, "echo ready; while :; do sleep 1; done", r => r["Env"] = new JsonArray("FROM_CONTAINER=yes"));
        await StartAsync(id);
        var create = await _http.PostAsync($"containers/{id}/exec", JsonContent.Create(new JsonObject
        {
            ["Cmd"] = new JsonArray("sh", "-c", "echo $FROM_CONTAINER $FROM_EXEC; pwd; exit 7"),
            ["Env"] = new JsonArray("FROM_EXEC=too"),
            ["AttachStdout"] = true, ["AttachStderr"] = true,
        }));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        string exec = (await create.Content.ReadFromJsonAsync<JsonObject>())!["Id"]!.GetValue<string>();
        var (socket, stream) = await HijackAsync($"exec/{exec}/start", "{\"Detach\":false,\"Tty\":false}");
        using (socket)
        {
            var output = new MemoryStream();
            await stream.CopyToAsync(output);
            Assert.Equal("yes too\n/home/app\n", Demux(output.ToArray()).Stdout);
        }
        var inspect = (await _http.GetFromJsonAsync<JsonObject>($"exec/{exec}/json"))!;
        Assert.Equal(7, inspect["ExitCode"]!.GetValue<int>());
        Assert.False(inspect["Running"]!.GetValue<bool>());
        // The removal of a running container kills it (137).
        Assert.Equal(HttpStatusCode.Conflict, (await _http.DeleteAsync($"containers/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"containers/{id}?force=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"exec/{exec}/json")).StatusCode);
    }

    [Fact]
    public async Task StopSendsTheImagesStopSignal()
    {
        // The image's stop signal is SIGINT.
        string id = await CreateAsync(null, "trap 'exit 5' INT; echo ready; while :; do sleep 1; done");
        await StartAsync(id);
        var logs = await _http.GetStreamAsync($"containers/{id}/logs?follow=1&stdout=1");
        var buf = new byte[256];
        var seen = new StringBuilder();
        while (!seen.ToString().Contains("ready", StringComparison.Ordinal))
        {
            int n = await logs.ReadAsync(buf);
            Assert.True(n > 0);
            seen.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync($"containers/{id}/stop?t=30", null)).StatusCode);
        Assert.Equal(5, (await InspectAsync(id))["State"]!["ExitCode"]!.GetValue<int>());
        // A container that does not run is not stopped again.
        Assert.Equal(HttpStatusCode.NotModified, (await _http.PostAsync($"containers/{id}/stop", null)).StatusCode);
        await _http.DeleteAsync($"containers/{id}");
    }

    [Fact]
    public async Task AttachBeforeTheStartGivesTheProgramItsInput()
    {
        // As docker run -i: the client attaches, then starts the container, then writes.
        string id = await CreateAsync(null, "read line; echo \"run: $line\"; exit ${#line}", r =>
        {
            r["OpenStdin"] = true;
            r["AttachStdin"] = true;
            r["StdinOnce"] = true;
        });
        var (socket, stream) = await HijackAsync($"containers/{id}/attach?stream=1&stdin=1&stdout=1&stderr=1");
        using (socket)
        {
            await StartAsync(id);
            await stream.WriteAsync("four\n"u8.ToArray());
            socket.Shutdown(SocketShutdown.Send);
            var output = new MemoryStream();
            await stream.CopyToAsync(output);
            Assert.Equal("run: four\n", Demux(output.ToArray()).Stdout);
        }
        Assert.Equal(4, await WaitAsync(id));
        await _http.DeleteAsync($"containers/{id}");
    }

    [Fact]
    public async Task FilesAreCopiedInAndOut()
    {
        // Files go into a container before its start too, as testcontainers puts them.
        string id = await CreateAsync(null, "cat /tmp/in/note; echo done > /tmp/out");
        var tar = new MemoryStream();
        using (var w = new TarWriter(tar, leaveOpen: true))
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "in") { Mode = (UnixFileMode)0x1ED });
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "in/note") { DataStream = new MemoryStream("from the host\n"u8.ToArray()) });
        }
        var put = await _http.PutAsync($"containers/{id}/archive?path=/tmp", new ByteArrayContent(tar.ToArray()));
        Assert.True(put.StatusCode == HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PutAsync($"containers/{id}/archive?path=/nowhere", new ByteArrayContent(tar.ToArray()))).StatusCode);
        await StartAsync(id);
        Assert.Equal(0, await WaitAsync(id));
        Assert.Equal("from the host\n", Demux(await _http.GetByteArrayAsync($"containers/{id}/logs?stdout=1")).Stdout);
        var get = await _http.GetAsync($"containers/{id}/archive?path=/tmp/out");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var stat = JsonNode.Parse(Convert.FromBase64String(get.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!;
        Assert.Equal("out", stat["name"]!.GetValue<string>());
        Assert.Equal(5, stat["size"]!.GetValue<long>());
        using var reader = new TarReader(await get.Content.ReadAsStreamAsync());
        var entry = reader.GetNextEntry()!;
        Assert.Equal("out", entry.Name);
        Assert.Equal("done\n", new StreamReader(entry.DataStream!).ReadToEnd());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"containers/{id}/archive?path=/tmp/none")).StatusCode);
        await _http.DeleteAsync($"containers/{id}");
    }

    [Fact]
    public async Task ContainersOnANetworkReachEachOtherByName()
    {
        var created = await _http.PostAsync("networks/create", JsonContent.Create(new JsonObject { ["Name"] = "backend" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        void On(JsonObject r, params string[] aliases)
        {
            r["HostConfig"] = new JsonObject { ["NetworkMode"] = "backend" };
            r["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { ["backend"] = new JsonObject { ["Aliases"] = Strings(aliases) } } };
        }
        string server = await CreateAsync("server", "echo from-server | nc -l -p 8000", r => On(r, "web"));
        await StartAsync(server);
        // The client tries for a while: the server may not listen yet.
        string client = await CreateAsync("client", "i=0; while [ $i -lt 100 ]; do nc web 8000 </dev/null && exit 0; i=$((i+1)); sleep 0.2; done; exit 1", r => On(r));
        await StartAsync(client);
        Assert.Equal(0, await WaitAsync(client));
        Assert.Equal("from-server\n", Demux(await _http.GetByteArrayAsync($"containers/{client}/logs?stdout=1")).Stdout);
        var networks = (await InspectAsync(server))["NetworkSettings"]!["Networks"]!["backend"]!;
        Assert.Equal(["server", "web"], networks["DNSNames"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(0, await WaitAsync(server));
        await _http.DeleteAsync($"containers/{client}");
        await _http.DeleteAsync($"containers/{server}");
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync("networks/backend")).StatusCode);
    }

    private static JsonArray Strings(string[] list) => [.. list.Select(s => (JsonNode?)JsonValue.Create(s))];

    [Fact]
    public async Task AUdpPortIsPublished()
    {
        string id = await CreateAsync(null, "exec /bin/busybox ntpd -n -l", r =>
        {
            r["User"] = "root";
            r["HostConfig"] = new JsonObject { ["PortBindings"] = new JsonObject { ["123/udp"] = new JsonArray(new JsonObject { ["HostIp"] = "127.0.0.1", ["HostPort"] = "" }) } };
        });
        await StartAsync(id);
        try
        {
            var binding = (await InspectAsync(id))["NetworkSettings"]!["Ports"]!["123/udp"]![0]!;
            int port = int.Parse(binding["HostPort"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
            using var client = new UdpClient();
            client.Connect(IPAddress.Loopback, port);
            var request = new byte[48];
            request[0] = 4 << 3 | 3;
            // The server may not listen yet: ask again until it answers.
            for (int i = 0; ; i++)
            {
                await client.SendAsync(request);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    var got = await client.ReceiveAsync(cts.Token);
                    Assert.Equal(48, got.Buffer.Length);
                    Assert.Equal(4, got.Buffer[0] & 7);
                    break;
                }
                catch (OperationCanceledException) when (i < 20)
                {
                }
            }
        }
        finally
        {
            await _http.DeleteAsync($"containers/{id}?force=1");
        }
    }

    [Fact]
    public async Task AnAutoRemovedContainerGoesWhenItEnds()
    {
        string id = await CreateAsync(null, "exit 0", r => r["HostConfig"] = new JsonObject { ["AutoRemove"] = true });
        var wait = _http.PostAsync($"containers/{id}/wait?condition=removed", null);
        await StartAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await wait).StatusCode);
        for (int i = 0; i < 100 && (await _http.GetAsync($"containers/{id}/json")).StatusCode != HttpStatusCode.NotFound; i++) await Task.Delay(100);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"containers/{id}/json")).StatusCode);
        var all = (await _http.GetFromJsonAsync<JsonArray>("containers/json?all=1"))!;
        Assert.DoesNotContain(all, c => c!["Id"]!.GetValue<string>() == id);
    }

    [Fact]
    public async Task NamedVolumesKeepDataAcrossContainers()
    {
        string name = "vol-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _http.PostAsync("volumes/create", JsonContent.Create(new JsonObject { ["Name"] = name, ["Labels"] = new JsonObject { ["app"] = "test" } }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // A volume that is empty takes what the image has at its path, as docker's (the test image has /data).
        string writer = await CreateAsync(null, "ls /data; echo kept > /data/note", r =>
        {
            // The image's user is app; its /data is root's, as the volume's is now.
            r["User"] = "root";
            r["HostConfig"] = new JsonObject { ["Binds"] = new JsonArray(name + ":/data") };
        });
        await StartAsync(writer);
        Assert.Equal(0, await WaitAsync(writer));
        Assert.Equal("kept\nkept2\nnew\n", Demux(await _http.GetByteArrayAsync($"containers/{writer}/logs?stdout=1")).Stdout);
        var mounts = (await InspectAsync(writer))["Mounts"]!.AsArray();
        Assert.Equal("volume", mounts.Single()!["Type"]!.GetValue<string>());
        Assert.Equal(name, mounts.Single()!["Name"]!.GetValue<string>());
        // In use while a container names it, running or not.
        Assert.Equal(HttpStatusCode.Conflict, (await _http.DeleteAsync($"volumes/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"containers/{writer}")).StatusCode);

        string reader = await CreateAsync(null, "cat /data/note; touch /data/other 2>/dev/null || echo read-only", r =>
        {
            r["User"] = "root";
            r["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = name, ["Target"] = "/data", ["ReadOnly"] = true }),
            };
        });
        await StartAsync(reader);
        Assert.Equal(0, await WaitAsync(reader));
        Assert.StartsWith("kept\n", Demux(await _http.GetByteArrayAsync($"containers/{reader}/logs?stdout=1")).Stdout);
        Assert.EndsWith("read-only\n", Demux(await _http.GetByteArrayAsync($"containers/{reader}/logs?stdout=1")).Stdout);
        await _http.DeleteAsync($"containers/{reader}");

        var listed = (await _http.GetFromJsonAsync<JsonObject>("volumes?filters=" + Uri.EscapeDataString("{\"label\":[\"app=test\"]}")))!;
        Assert.Contains(listed["Volumes"]!.AsArray(), v => v!["Name"]!.GetValue<string>() == name);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"volumes/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"volumes/{name}")).StatusCode);
    }

    [Fact]
    public async Task AnAnonymousVolumeGoesWithItsContainer()
    {
        string id = await CreateAsync(null, "echo x > /scratch/f", r =>
        {
            r["User"] = "root";
            r["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Target"] = "/scratch" }),
            };
        });
        string volume = (await InspectAsync(id))["Mounts"]!.AsArray().Single()!["Name"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"volumes/{volume}")).StatusCode);
        await StartAsync(id);
        Assert.Equal(0, await WaitAsync(id));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"containers/{id}?v=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"volumes/{volume}")).StatusCode);
    }

    [Fact]
    public async Task NetworksAreListedByLabel()
    {
        string name = "net-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _http.PostAsync("networks/create", JsonContent.Create(new JsonObject { ["Name"] = name, ["Labels"] = new JsonObject { ["project"] = name } }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var listed = (await _http.GetFromJsonAsync<JsonArray>("networks?filters=" + Uri.EscapeDataString($"{{\"label\":[\"project={name}\"]}}")))!;
        Assert.Equal(name, listed.Single()!["Name"]!.GetValue<string>());
        await _http.DeleteAsync($"networks/{name}");
    }
}
