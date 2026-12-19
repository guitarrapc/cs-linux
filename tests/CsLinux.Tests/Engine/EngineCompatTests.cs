using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/compat_test.go: where the engine does as docker's does.</summary>
public partial class EngineCompatTests
{
    private static TcpListener Taken(out string port)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        port = ((IPEndPoint)l.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return l;
    }

    private static string FreePort()
    {
        using var l = Taken(out string port);
        l.Stop();
        return port;
    }

    private static JsonObject PortBinding(string port) => new()
    {
        ["PortBindings"] = new JsonObject { ["80/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = "127.0.0.1", ["HostPort"] = port }) },
    };

    /// <summary>
    /// A stop signal that cannot be sent is followed by the kill a while later: the stop does not
    /// fail. A real-time signal is one this engine cannot send.
    /// </summary>
    [Fact]
    public async Task StopWithASignalThatCannotBeSentKills()
    {
        using var d = new TestDaemon();
        string id = await d.Create("stubborn", new JsonObject { ["Cmd"] = Json.Array("while :; do sleep 1; done"), ["StopSignal"] = "40" });
        await d.Start(id);
        var (status, answer) = await d.Do("POST", $"/containers/{id}/stop?t=1");
        Assert.True(status == HttpStatusCode.NoContent, $"stop: status {(int)status}: {answer}");
        var got = await d.State(id);
        Assert.True(got is ("exited", _, 128 + 9), got.ToString());
    }

    /// <summary>A stop that names its signal (docker stop -s) sends that one.</summary>
    [Fact]
    public async Task StopSendsTheSignalItNames()
    {
        using var d = new TestDaemon();
        string id = await d.Create("signalled", new JsonObject { ["Cmd"] = Json.Array("trap 'exit 5' USR1; echo ready; while :; do sleep 1; done") });
        await d.Start(id);
        await (await d.Follow(id)).Until("ready");
        Assert.Equal(HttpStatusCode.NoContent, (await d.Do("POST", $"/containers/{id}/stop?signal=SIGUSR1&t=30")).Status);
        Assert.Equal(5, (await d.State(id)).ExitCode);
    }

    /// <summary>
    /// docker start -ai of a container that has ended: the client waits for the next exit and
    /// attaches before it starts, and gets the next run's output, gives it its input, and learns its exit code.
    /// </summary>
    [Fact]
    public async Task StartAttachedToAContainerThatEnded()
    {
        using var d = new TestDaemon();
        string id = await d.Create("again", new JsonObject
        {
            ["Cmd"] = Json.Array("read line; echo \"run: $line\"; exit ${#line}"),
            ["OpenStdin"] = true, ["AttachStdin"] = true, ["StdinOnce"] = true,
        });
        foreach (var input in new[] { "one", "three" })
        {
            var waiting = await d.Begin("POST", $"/containers/{id}/wait?condition=next-exit");
            var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdin=1&stdout=1&stderr=1");
            await d.Start(id);
            await h.Write(input + "\n");
            h.CloseWrite();
            var (stdout, _) = await new Output(h.Stream, raw: false).Rest();
            Assert.Equal("run: " + input + "\n", stdout);
            Assert.Equal(input.Length, await TestDaemon.ExitCodeOf(waiting));
        }
    }

    /// <summary>A container whose network was removed while it did not run does not start again: a network made again under the name is another one.</summary>
    [Fact]
    public async Task RestartOnARemovedNetworkIsRefused()
    {
        using var d = new TestDaemon();
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "net" });
        string id = await d.Create("member", new JsonObject { ["Cmd"] = Json.Array("true"), ["HostConfig"] = new JsonObject { ["NetworkMode"] = "net" } });
        await d.Start(id);
        await d.Wait(id);
        await d.Ask("DELETE", "/networks/net");
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "net" });
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("POST", $"/containers/{id}/start")).Status);
    }

    /// <summary>A wait for a container's removal tells the code of its last run, though the container was restarted after the wait began.</summary>
    [Fact]
    public async Task WaitForRemovalTellsTheLastRun()
    {
        using var d = new TestDaemon();
        string id = await d.Create("twice", new JsonObject { ["Cmd"] = Json.Array("[ -e /tmp/again ] && exit 7; touch /tmp/again; exit 3") });
        await d.Start(id);
        Assert.Equal(3, await d.Wait(id));
        var removal = await d.Begin("POST", $"/containers/{id}/wait?condition=removed");
        await d.Start(id);
        Assert.Equal(7, await d.Wait(id));
        await d.Ask("DELETE", $"/containers/{id}");
        Assert.Equal(7, await TestDaemon.ExitCodeOf(removal));
    }

    /// <summary>As docker's, only a running container has a terminal to resize.</summary>
    [Fact]
    public async Task ResizeOfAContainerThatDoesNotRun()
    {
        using var d = new TestDaemon();
        string id = await d.Create("still", new JsonObject { ["Tty"] = true, ["Cmd"] = Json.Array("true") });
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", $"/containers/{id}/resize?h=40&w=100")).Status);
        await d.Start(id);
        await d.Wait(id);
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", $"/containers/{id}/resize?h=40&w=100")).Status);
    }

    /// <summary>As docker's, a container removed when it ends is removed when it cannot start, too: here, because its port is another program's.</summary>
    [Fact]
    public async Task AutoRemovedContainerThatCannotStartIsRemoved()
    {
        using var d = new TestDaemon();
        using var taken = Taken(out string port);
        var host = PortBinding(port);
        host["AutoRemove"] = true;
        string id = await d.Create("doomed", new JsonObject { ["Cmd"] = Json.Array("true"), ["HostConfig"] = host });
        Assert.Equal(HttpStatusCode.InternalServerError, (await d.Do("POST", $"/containers/{id}/start")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", $"/containers/{id}/json")).Status);
    }

    /// <summary>A wait for the next exit of a container that runs is for the end of the run in progress.</summary>
    [Fact]
    public async Task WaitForTheNextExitOfARunningContainer()
    {
        using var d = new TestDaemon();
        string id = await d.Create("running", new JsonObject { ["Cmd"] = Json.Array("echo ready; read line; exit 9"), ["OpenStdin"] = true });
        await d.Start(id);
        await (await d.Follow(id)).Until("ready");
        var waiting = await d.Begin("POST", $"/containers/{id}/wait?condition=next-exit");
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdin=1");
        await h.Write("go on\n");
        Assert.Equal(9, await TestDaemon.ExitCodeOf(waiting));
    }

    /// <summary>A client attached before the start of a container removed when it ends gets its output, however soon it ends and goes.</summary>
    [Fact]
    public async Task AttachedClientGetsTheOutputOfAContainerThatEndsAtOnce()
    {
        using var d = new TestDaemon();
        string id = await d.Create("brief", new JsonObject { ["Cmd"] = Json.Array("echo brief"), ["HostConfig"] = new JsonObject { ["AutoRemove"] = true } });
        // A copy boots the machine, so that the start is quick.
        using (var head = await d.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/containers/{id}/archive?path=/etc/passwd"))) { }
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdout=1&stderr=1");
        await d.Start(id);
        Assert.Equal("brief\n", (await new Output(h.Stream, raw: false).Rest()).Stdout);
    }

    /// <summary>A restart stops a container that runs, as stop does, and starts it again.</summary>
    [Fact]
    public async Task RestartStopsAndStartsAgain()
    {
        using var d = new TestDaemon();
        string id = await d.Create("again", new JsonObject { ["Cmd"] = Json.Array("trap 'exit 0' TERM; echo run; while :; do sleep 1; done") });
        await d.Start(id);
        await (await d.Follow(id)).Until("run");
        await d.Ask("POST", $"/containers/{id}/restart?t=30");
        Assert.Equal("running", (await d.State(id)).Status);
        // The second run's output follows the first's.
        await (await d.Follow(id)).Until("run\nrun\n");
        await d.Ask("POST", $"/containers/{id}/kill");
    }

    /// <summary>A restart keeps a container that is removed when it ends: the restart is no end of it.</summary>
    [Fact]
    public async Task RestartKeepsAnAutoRemovedContainer()
    {
        using var d = new TestDaemon();
        string id = await d.Create("kept", new JsonObject
        {
            ["Cmd"] = Json.Array("trap 'exit 0' TERM; echo run; while :; do sleep 1; done"),
            ["HostConfig"] = new JsonObject { ["AutoRemove"] = true },
        });
        await d.Start(id);
        await (await d.Follow(id)).Until("run");
        await d.Ask("POST", $"/containers/{id}/restart?t=30");
        Assert.Equal("running", (await d.State(id)).Status);
        await d.Ask("POST", $"/containers/{id}/kill");
    }

    /// <summary>A client attached to a run follows that run to its end, not on into a restart's: its stream ends with the stop.</summary>
    [Fact]
    public async Task AttachEndsWithTheRunARestartStops()
    {
        using var d = new TestDaemon();
        string id = await d.Create("restarted", new JsonObject { ["Cmd"] = Json.Array("trap 'exit 0' TERM; echo run; while :; do sleep 1; done") });
        await d.Start(id);
        await (await d.Follow(id)).Until("run");
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdout=1");
        await d.Ask("POST", $"/containers/{id}/restart?t=30");
        Assert.Equal("", (await new Output(h.Stream, raw: false).Rest()).Stdout);
        await d.Ask("POST", $"/containers/{id}/kill");
    }

    /// <summary>A bind's options are docker's: a comma list, of which ro makes it read-only and the others change nothing on a machine.</summary>
    [Fact]
    public async Task BindOptionsAreDockers()
    {
        using var d = new TestDaemon();
        string dir = OciKit.NewDir(d.Dir, "bind-");
        foreach (var (options, want) in new[] { ("cached", "rw"), ("z", "rw"), ("ro,Z", "ro"), ("rw,rprivate", "rw") })
        {
            string id = await d.Create("", new JsonObject
            {
                ["Cmd"] = Json.Array("touch /data/f 2>/dev/null && echo rw || echo ro"),
                ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array($"{dir}:/data:{options}") },
            });
            await d.Start(id);
            await d.Wait(id);
            Assert.True((await d.Logs(id)).Stdout == want + "\n", $"a bind with {options}");
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/containers/create", new JsonObject
        {
            ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["Binds"] = Json.Array(dir + ":/data:nosuch") },
        })).Status);
    }

    /// <summary>As docker's, a container that does not run holds no port of the host: another container publishes the port after its stop.</summary>
    [Fact]
    public async Task StoppedContainerGivesItsPortsBack()
    {
        using var d = new TestDaemon();
        string port = FreePort();
        JsonObject Config() => new() { ["Cmd"] = Json.Array("while :; do sleep 1; done"), ["HostConfig"] = PortBinding(port) };
        string first = await d.Create("first", Config());
        await d.Start(first);
        await d.Ask("POST", $"/containers/{first}/stop?t=0");
        string second = await d.Create("second", Config());
        var (status, answer) = await d.Do("POST", $"/containers/{second}/start");
        Assert.True(status == HttpStatusCode.NoContent, $"a start on the port of a stopped container: status {(int)status}: {answer}");
        await d.Ask("POST", $"/containers/{second}/kill");
    }

    /// <summary>As docker's, the logs of a container that never started are not followed, and a wait's condition is one of docker's.</summary>
    [Fact]
    public async Task LogsOfACreatedContainerAndWaitConditions()
    {
        using var d = new TestDaemon();
        string id = await d.Create("created", new JsonObject { ["Cmd"] = Json.Array("echo hello") });
        var (status, answer) = await d.Do("GET", $"/containers/{id}/logs?follow=1&stdout=1");
        Assert.True(status == HttpStatusCode.OK && answer.Length == 0, $"the followed logs of a created container: status {(int)status}: {answer}");
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", $"/containers/{id}/wait?condition=sometime")).Status);
    }

    /// <summary>A wait that began before a restart answers with the end of the run the restart stopped, every such wait.</summary>
    [Fact]
    public async Task WaitsAnswerTheRunARestartStops()
    {
        using var d = new TestDaemon();
        string id = await d.Create("restarted", new JsonObject { ["Cmd"] = Json.Array("trap 'exit 7' TERM; echo run; while :; do sleep 1; done") });
        await d.Start(id);
        await (await d.Follow(id)).Until("run");
        var ending = await d.Begin("POST", $"/containers/{id}/wait");
        var next = await d.Begin("POST", $"/containers/{id}/wait?condition=next-exit");
        await d.Ask("POST", $"/containers/{id}/restart?t=30");
        Assert.Equal(7, await TestDaemon.ExitCodeOf(ending));
        Assert.Equal(7, await TestDaemon.ExitCodeOf(next));
        await d.Ask("POST", $"/containers/{id}/kill");
    }

    /// <summary>As docker's, a container on the network none has no network, where one on the default network reaches out.</summary>
    [Fact]
    public async Task ContainerOnTheNetworkNoneHasNone()
    {
        using var d = new TestDaemon(null, withNetwork: true);
        foreach (var (mode, want) in new[] { ("", "eth0 lo"), ("none", "lo") })
        {
            string id = await d.Create("", new JsonObject { ["Cmd"] = Json.Array("echo $(ls /sys/class/net)"), ["HostConfig"] = new JsonObject { ["NetworkMode"] = mode } });
            await d.Start(id);
            await d.Wait(id);
            Assert.True((await d.Logs(id)).Stdout == want + "\n", $"the network devices of a container on \"{mode}\": {(await d.Logs(id)).Stdout}");
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/containers/create", new JsonObject
        {
            ["Image"] = d.Image,
            ["HostConfig"] = new JsonObject { ["PortBindings"] = new JsonObject { ["80/tcp"] = new JsonArray(new JsonObject { ["HostPort"] = "eighty" }) } },
        })).Status);
    }

    /// <summary>The size of a file of a container, as docker cp gives it.</summary>
    private static async Task<long> ArchivedSize(TestDaemon d, string id, string path)
    {
        var response = await d.Http.GetAsync($"/containers/{id}/archive?path={path}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var tar = new TarReader(await response.Content.ReadAsStreamAsync());
        return tar.GetNextEntry()!.Length;
    }

    /// <summary>As docker's, the end of a container's first process ends its other processes: a program it left running stops with it.</summary>
    [Fact]
    public async Task StopEndsTheProgramsAContainerLeftRunning()
    {
        using var d = new TestDaemon();
        string id = await d.Create("parent", new JsonObject { ["Cmd"] = Json.Array("(while :; do echo x >> /tmp/alive; sleep 0.2; done) & echo run; while :; do sleep 1; done") });
        await d.Start(id);
        await (await d.Follow(id)).Until("run");
        await d.Ask("POST", $"/containers/{id}/stop?t=0");
        long before = await ArchivedSize(d, id, "/tmp/alive");
        await Task.Delay(1000);
        Assert.Equal(before, await ArchivedSize(d, id, "/tmp/alive"));
    }

    /// <summary>
    /// HostConfig.Mounts (docker run --mount) of the type bind are served as Binds are; a source
    /// that is not there, and a relative target, are refused when the container is made. (Unlike
    /// golinux's, a mount of the type volume is served.)
    /// </summary>
    [Fact]
    public async Task MountsOfTypeBind()
    {
        using var d = new TestDaemon();
        string dir = OciKit.NewDir(d.Dir, "mount-");
        File.WriteAllText(Path.Combine(dir, "f"), "mounted\n");
        string id = await d.Create("mounted", new JsonObject
        {
            ["Cmd"] = Json.Array("cat /mnt/f; touch /mnt/g 2>/dev/null && echo rw || echo ro"),
            ["HostConfig"] = new JsonObject { ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "bind", ["Source"] = dir, ["Target"] = "/mnt", ["ReadOnly"] = true }) },
        });
        await d.Start(id);
        await d.Wait(id);
        Assert.Equal("mounted\nro\n", (await d.Logs(id)).Stdout);
        foreach (var (name, mount) in new[]
        {
            ("a source not there", new JsonObject { ["Type"] = "bind", ["Source"] = Path.Combine(dir, "missing"), ["Target"] = "/data" }),
            ("a relative target", new JsonObject { ["Type"] = "bind", ["Source"] = dir, ["Target"] = "data" }),
            ("a tmpfs", new JsonObject { ["Type"] = "tmpfs", ["Target"] = "/data" }),
        })
        {
            var (status, answer) = await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = d.Image, ["HostConfig"] = new JsonObject { ["Mounts"] = new JsonArray(mount) } });
            Assert.True(status == HttpStatusCode.BadRequest, $"{name}: status {(int)status}: {answer}");
        }
    }

    /// <summary>As docker's, an exec runs once: a second start is refused.</summary>
    [Fact]
    public async Task ExecRunsOnce()
    {
        using var d = new TestDaemon();
        string id = await d.Running("execs");
        string exec = await d.ExecCreated(id, new JsonObject { ["Cmd"] = Json.Array("true") });
        await d.Ask("POST", $"/exec/{exec}/start", new JsonObject { ["Detach"] = true });
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", $"/exec/{exec}/start", new JsonObject { ["Detach"] = true })).Status);
        await d.Ask("DELETE", $"/containers/{id}?force=1");
    }

    /// <summary>A client attached before a start that fails is let go, its stream ended: there is no run to follow.</summary>
    [Fact]
    public async Task AttachBeforeAFailedStartEnds()
    {
        using var d = new TestDaemon();
        using var taken = Taken(out string port);
        string id = await d.Create("unlucky", new JsonObject { ["Cmd"] = Json.Array("true"), ["HostConfig"] = PortBinding(port) });
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdout=1");
        Assert.Equal(HttpStatusCode.InternalServerError, (await d.Do("POST", $"/containers/{id}/start")).Status);
        Assert.Equal("", (await new Output(h.Stream, raw: false).Rest()).Stdout);
    }
}
