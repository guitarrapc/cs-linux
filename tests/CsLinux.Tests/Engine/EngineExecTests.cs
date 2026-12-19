using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>
/// go-linux's engine/exec_test.go. (TestStreamsNeedAConnectionToTakeOver is golinux's http.Handler
/// served over HTTP/2; cslinux's daemon speaks HTTP/1.1 only, where every connection can be taken over.)
/// </summary>
public class EngineExecTests
{
    /// <summary>
    /// An exec is refused for a container that does not run and for a request without a program;
    /// one created for a container that is gone by its start does not start.
    /// </summary>
    [Fact]
    public async Task ExecRefusesWhatCannotRun()
    {
        using var d = new TestDaemon();
        string created = await d.Create("created", new JsonObject());
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", $"/containers/{created}/exec", new JsonObject { ["Cmd"] = Json.Array("true") })).Status);
        string id = await d.Running("running");
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", $"/containers/{id}/exec", new JsonObject { ["Env"] = Json.Array("A=b") })).Status);
        var response = await d.Http.PostAsync($"/containers/{id}/exec", new StringContent("not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        string orphan = await d.ExecCreated(id, new JsonObject { ["Cmd"] = Json.Array("true") });
        await d.Ask("DELETE", $"/containers/{id}?force=1");
        // As docker's: a container's execs go with it.
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("POST", $"/exec/{orphan}/start", new JsonObject { ["Detach"] = true })).Status);
    }

    /// <summary>An exec on a terminal has one stream, as the terminal shows it, and hears of a resize of its window.</summary>
    [Fact]
    public async Task ExecOnATerminalIsResized()
    {
        using var d = new TestDaemon();
        string id = await d.Running("terminal");
        string exec = await d.ExecCreated(id, new JsonObject
        {
            ["Cmd"] = Json.Array("sh", "-c", "echo \"size $(stty size)\"; read line; stty size; echo to stderr >&2"),
            ["Tty"] = true, ["AttachStdin"] = true, ["AttachStdout"] = true,
        });
        var h = await d.Upgrade($"/exec/{exec}/start", new JsonObject { ["Detach"] = false, ["Tty"] = true });
        var screen = new Output(h.Stream, raw: true);
        // Without ConsoleSize, 24 by 80, a machine's terminal of no size.
        await screen.Until("size 24 80\r\n");
        await d.Ask("POST", $"/exec/{exec}/resize?h=30&w=90");
        await h.Write("\n");
        var (shown, _) = await screen.Rest();
        Assert.EndsWith("30 90\r\nto stderr\r\n", shown);
        var inspected = (await d.Ask("GET", $"/exec/{exec}/json"))!;
        var pc = inspected["ProcessConfig"]!.AsObject();
        string? entrypoint = (pc["entrypoint"] ?? pc["Entrypoint"])?.GetValue<string>();
        bool tty = (pc["tty"] ?? pc["Tty"])?.GetValue<bool>() ?? false;
        Assert.True(inspected["ExitCode"]!.GetValue<int>() == 0 && entrypoint == "sh" && tty, inspected.ToJsonString());
    }

    /// <summary>An exec with an input reads what the client writes, to its end.</summary>
    [Fact]
    public async Task ExecReadsTheClientsInput()
    {
        using var d = new TestDaemon();
        string id = await d.Running("input");
        string exec = await d.ExecCreated(id, new JsonObject { ["Cmd"] = Json.Array("cat"), ["AttachStdin"] = true, ["AttachStdout"] = true });
        var h = await d.Upgrade($"/exec/{exec}/start", new JsonObject { ["Detach"] = false });
        await h.Write("fed to the exec\n");
        h.CloseWrite();
        Assert.Equal(("fed to the exec\n", ""), await TestDaemon.Streams(h.Stream));
    }

    /// <summary>A detached exec runs on its own; a client without an upgrade gets the stream of another all the same, behind a plain answer.</summary>
    [Fact]
    public async Task ExecDetachedAndWithoutUpgrade()
    {
        using var d = new TestDaemon();
        string id = await d.Running("background");
        string detached = await d.ExecCreated(id, new JsonObject { ["Cmd"] = Json.Array("sh", "-c", "echo from the background > /tmp/detached") });
        var (status, answer) = await d.Do("POST", $"/exec/{detached}/start", new JsonObject { ["Detach"] = true });
        Assert.True(status == HttpStatusCode.OK && answer.Length == 0, $"a detached exec's start: status {(int)status}: {answer}");
        string waiter = await d.ExecCreated(id, new JsonObject
        {
            ["Cmd"] = Json.Array("sh", "-c", "while [ ! -s /tmp/detached ]; do sleep 0.1; done; cat /tmp/detached"),
            ["AttachStdout"] = true,
        });
        var h = await d.Upgrade($"/exec/{waiter}/start", upgrading: false);
        Assert.True(h.Status == 200 && h.Head.Contains("Content-Type: application/vnd.docker.multiplexed-stream", StringComparison.OrdinalIgnoreCase), h.Head);
        Assert.Equal(("from the background\n", ""), await TestDaemon.Streams(h.Stream));
    }

    /// <summary>
    /// Files are copied to and from a container, before its start as well, as clients do: a HEAD
    /// tells of a file without its archive, and what is no archive or names no path is refused.
    /// </summary>
    [Fact]
    public async Task ArchiveOfAContainer()
    {
        using var d = new TestDaemon();
        string created = await d.Create("unstarted", new JsonObject { ["Cmd"] = Json.Array("cat /tmp/before") });
        var put = await d.Http.PutAsync($"/containers/{created}/archive?path=/tmp", new ByteArrayContent(OciKit.Layer(OciKit.File("before", "copied\n"))));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        await d.Start(created);
        Assert.Equal(0, await d.Wait(created));
        Assert.Equal("copied\n", (await d.Logs(created)).Stdout);
        string id = await d.Running("copied");
        using (var head = await d.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/containers/{id}/archive?path=/etc/passwd")))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            var stat = JsonNode.Parse(Convert.FromBase64String(head.Headers.GetValues("X-Docker-Container-Path-Stat").Single()))!;
            Assert.Equal("passwd", stat["name"]?.Str() ?? stat["Name"].Str());
        }
        // As docker's: a body that is no archive is the server's failure, a request without a
        // path the client's.
        foreach (var (name, path, status) in new[]
        {
            ("no archive", $"/containers/{id}/archive?path=/tmp", HttpStatusCode.InternalServerError),
            ("no path", $"/containers/{id}/archive", HttpStatusCode.BadRequest),
            ("a path not there", $"/containers/{id}/archive?path=/no/such/dir", HttpStatusCode.NotFound),
            ("a file's path", $"/containers/{id}/archive?path=/etc/passwd", HttpStatusCode.BadRequest),
            ("a path through a file", $"/containers/{id}/archive?path=/etc/passwd/x", HttpStatusCode.InternalServerError),
            ("a file's path and /", $"/containers/{id}/archive?path=/etc/passwd/", HttpStatusCode.InternalServerError),
        })
        {
            var r = await d.Http.PutAsync(path, new ByteArrayContent("not an archive"u8.ToArray()));
            Assert.True(r.StatusCode == status, $"an archive put with {name}: status {(int)r.StatusCode}, want {(int)status}: {await r.Content.ReadAsStringAsync()}");
        }
    }
}
