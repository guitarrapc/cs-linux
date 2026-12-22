using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/lifecycle_test.go.</summary>
public class EngineLifecycleTests
{
    /// <summary>
    /// A container that runs is not started again, and one that has ended is neither killed nor
    /// stopped; a kill sends the signal it names, and SIGKILL when it names none.
    /// </summary>
    [Fact]
    public async Task KillSendsTheSignalItNames()
    {
        using var d = new TestDaemon();
        string id = await d.Create("signalled", new JsonObject { ["Cmd"] = Json.Array("trap 'echo got USR1; exit 5' USR1; echo ready; while :; do sleep 1; done") });
        await d.Start(id);
        Assert.Equal(HttpStatusCode.NotModified, (await d.Do("POST", $"/containers/{id}/start")).Status);
        await (await d.Follow(id)).Until("ready\n");
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", $"/containers/{id}/kill?signal=SIGNOTHING")).Status);
        await d.Ask("POST", $"/containers/{id}/kill?signal=SIGUSR1");
        Assert.Equal(5, await d.Wait(id));
        Assert.Equal("ready\ngot USR1\n", (await d.Logs(id)).Stdout);
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", $"/containers/{id}/kill")).Status);
        Assert.Equal(HttpStatusCode.NotModified, (await d.Do("POST", $"/containers/{id}/stop")).Status);

        string killed = await d.Create("killed", new JsonObject { ["Cmd"] = Json.Array("while :; do sleep 1; done") });
        await d.Start(killed);
        await d.Ask("POST", $"/containers/{killed}/kill");
        Assert.Equal(128 + 9, await d.Wait(killed));
    }

    /// <summary>A stop sends the container's own stop signal, and kills a program that is still there when the grace period ends.</summary>
    [Fact]
    public async Task StopUsesTheContainersStopSignal()
    {
        using var d = new TestDaemon();
        string graceful = await d.Create("graceful", new JsonObject
        {
            ["StopSignal"] = "SIGUSR1",
            ["Cmd"] = Json.Array("trap 'echo stopping; exit 3' USR1; echo ready; while :; do sleep 1; done"),
        });
        await d.Start(graceful);
        await (await d.Follow(graceful)).Until("ready\n");
        await d.Ask("POST", $"/containers/{graceful}/stop?t=60");
        var got = await d.State(graceful);
        Assert.True(got is ("exited", _, 3), got.ToString());
        Assert.Equal("ready\nstopping\n", (await d.Logs(graceful)).Stdout);

        string stubborn = await d.Create("stubborn", new JsonObject
        {
            ["StopSignal"] = "USR2",
            ["Cmd"] = Json.Array("trap '' USR2; echo ready; while :; do sleep 1; done"),
        });
        await d.Start(stubborn);
        await (await d.Follow(stubborn)).Until("ready\n");
        await d.Ask("POST", $"/containers/{stubborn}/stop?t=0");
        got = await d.State(stubborn);
        Assert.True(got is ("exited", _, 128 + 9), got.ToString());

        // A stop signal that is none is the client's mistake, refused when the container is made,
        // as docker's; so is one a stop names, and the container runs on.
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/containers/create", new JsonObject { ["Image"] = d.Image, ["StopSignal"] = "SIGNOTHING" })).Status);
        string running = await d.Running("mistaken");
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", $"/containers/{running}/stop?signal=SIGNOTHING")).Status);
        Assert.True((await d.State(running)).Running);
        await d.Ask("DELETE", $"/containers/{running}?force=true");
    }

    /// <summary>A wait for a container's removal ends with it: for a container that never started, and for one that has ended.</summary>
    [Fact]
    public async Task WaitEndsWhenTheContainerIsRemoved()
    {
        using var d = new TestDaemon();
        string never = await d.Create("never-started", new JsonObject());
        var waiting = await d.Begin("POST", $"/containers/{never}/wait?condition=removed");
        await d.Ask("DELETE", $"/containers/{never}");
        Assert.Equal(0, await TestDaemon.ExitCodeOf(waiting));

        string ended = await d.Create("ended", new JsonObject { ["Cmd"] = Json.Array("exit 6") });
        await d.Start(ended);
        Assert.Equal(6, await d.Wait(ended));
        waiting = await d.Begin("POST", $"/containers/{ended}/wait?condition=removed");
        // The connection ends with this answer, and says so: a client must not send its next request there.
        Assert.True(waiting.Headers.ConnectionClose);
        await d.Ask("DELETE", $"/containers/{ended}");
        Assert.Equal(6, await TestDaemon.ExitCodeOf(waiting));
    }

    /// <summary>
    /// A container that is removed automatically (docker run --rm) is gone once it has ended; the
    /// client's waits for its end and for its removal end then, with the code it ended with.
    /// </summary>
    [Fact]
    public async Task AutoRemovedContainerIsGoneAfterItsEnd()
    {
        using var d = new TestDaemon();
        string id = await d.Create("transient", new JsonObject { ["Cmd"] = Json.Array("echo once; exit 3"), ["HostConfig"] = new JsonObject { ["AutoRemove"] = true } });
        var removal = await d.Begin("POST", $"/containers/{id}/wait?condition=removed");
        var end = await d.Begin("POST", $"/containers/{id}/wait?condition=next-exit");
        await d.Start(id);
        Assert.Equal(3, await TestDaemon.ExitCodeOf(removal));
        Assert.Equal(3, await TestDaemon.ExitCodeOf(end));
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("GET", $"/containers/{id}/json")).Status);
        Assert.Empty((await d.Ask("GET", "/containers/json?all=1"))!.AsArray());
    }

    /// <summary>A container on a terminal has one stream of output, as the terminal shows it, which its logs and an attached client get as it is.</summary>
    [Fact]
    public async Task ContainerOnATerminal()
    {
        using var d = new TestDaemon();
        string id = await d.Create("tty", new JsonObject { ["Tty"] = true, ["Cmd"] = Json.Array("[ -t 0 ] && [ -t 1 ] && echo \"a terminal of $(stty size)\"; echo to stderr >&2") });
        await d.Start(id);
        Assert.Equal(0, await d.Wait(id));
        // A terminal made without ConsoleSize is 24 by 80.
        const string shown = "a terminal of 24 80\r\nto stderr\r\n";
        var response = await d.Begin("GET", $"/containers/{id}/logs?stdout=1&stderr=1");
        Assert.Equal("application/vnd.docker.raw-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(shown, await response.Content.ReadAsStringAsync());
        // An attached client that asks for the logs gets them; of a container that has ended,
        // without its stream, which would be its next run's (docker start -a).
        var h = await d.Upgrade($"/containers/{id}/attach?logs=1&stream=0&stdout=1&stderr=1", new JsonObject());
        Assert.Contains("Content-Type: application/vnd.docker.raw-stream", h.Head, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(shown, (await new Output(h.Stream, raw: true).Rest()).Stdout);
    }

    /// <summary>A resize tells the program on a container's terminal the new size of its window.</summary>
    [Fact]
    public async Task ResizeTellsTheContainersTerminal()
    {
        using var d = new TestDaemon();
        string id = await d.Create("resized", new JsonObject { ["Tty"] = true, ["OpenStdin"] = true, ["AttachStdin"] = true, ["Cmd"] = Json.Array("echo ready; read line; stty size") });
        var h = await d.Upgrade($"/containers/{id}/attach?stream=1&stdin=1&stdout=1&stderr=1");
        await d.Start(id);
        var screen = new Output(h.Stream, raw: true);
        await screen.Until("ready");
        await d.Ask("POST", $"/containers/{id}/resize?h=40&w=100");
        await h.Write("\n");
        await screen.Until("40 100");
        Assert.Equal(0, await d.Wait(id));
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("POST", "/containers/nobody/resize?h=40&w=100")).Status);
    }

    /// <summary>What a client asks of a container's logs is what it gets: the standard output alone, or its errors alone.</summary>
    [Fact]
    public async Task LogsGiveTheStreamsAskedFor()
    {
        using var d = new TestDaemon();
        string id = await d.Create("both", new JsonObject { ["Cmd"] = Json.Array("echo out; echo err >&2") });
        await d.Start(id);
        Assert.Equal(0, await d.Wait(id));
        foreach (var (query, want) in new[] { ("stdout=1", ("out\n", "")), ("stderr=1", ("", "err\n")), ("stdout=1&stderr=1", ("out\n", "err\n")) })
        {
            var response = await d.Http.GetAsync($"/containers/{id}/logs?{query}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(want, TestDaemon.Streams(await response.Content.ReadAsByteArrayAsync()));
        }
    }

    /// <summary>The output of a restarted container goes on: logs that follow it follow the new run, after what the runs before wrote.</summary>
    [Fact]
    public async Task RestartedContainersOutputIsFollowed()
    {
        using var d = new TestDaemon();
        string id = await d.Create("again", new JsonObject { ["Cmd"] = Json.Array("echo run; sleep 1; echo later") });
        await d.Start(id);
        Assert.Equal(0, await d.Wait(id));
        await d.Start(id);
        var response = await d.Http.GetAsync($"/containers/{id}/logs?follow=1&stdout=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("run\nlater\nrun\nlater\n", ""), TestDaemon.Streams(await response.Content.ReadAsByteArrayAsync()));
    }
}
