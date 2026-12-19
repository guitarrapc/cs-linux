using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>go-linux's engine/networks_test.go.</summary>
public class EngineNetworksTests
{
    /// <summary>A network is created once by its name, listed and inspected by its name or ID, and is gone once removed.</summary>
    [Fact]
    public async Task NetworksAreCreatedListedAndRemoved()
    {
        using var d = new TestDaemon();
        string created = (await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "front" }))!["Id"].Str();
        Assert.Equal(HttpStatusCode.Conflict, (await d.Do("POST", "/networks/create", new JsonObject { ["Name"] = "front" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await d.Do("POST", "/networks/create", new JsonObject { ["Driver"] = "bridge" })).Status);
        // docker's own networks are listed beside those made, and are not removed.
        async Task<string> Drivers()
        {
            var listed = (await d.Ask("GET", "/networks"))!.AsArray();
            foreach (var n in listed) Assert.True(n!["Scope"].Str() == "local" && n["Id"].Str() != "", n.ToJsonString());
            return string.Join(' ', listed.Select(n => n!["Name"].Str() + "=" + n["Driver"].Str()).Order(StringComparer.Ordinal));
        }
        Assert.Equal("bridge=bridge front=bridge host=host none=null", await Drivers());
        Assert.Equal(HttpStatusCode.Forbidden, (await d.Do("DELETE", "/networks/bridge")).Status);
        foreach (var name in new[] { "front", created })
        {
            var inspected = (await d.Ask("GET", "/networks/" + name))!;
            Assert.True(inspected["Id"].Str() == created && inspected["Name"].Str() == "front", inspected.ToJsonString());
        }
        await d.Ask("DELETE", "/networks/front");
        Assert.Equal(HttpStatusCode.NotFound, (await d.Do("DELETE", "/networks/front")).Status);
        Assert.Equal("bridge=bridge host=host none=null", await Drivers());
    }

    /// <summary>A network keeps while a container runs on it, as docker's does; once the container has stopped, it can be removed.</summary>
    [Fact]
    public async Task NetworkOfARunningContainerIsKept()
    {
        using var d = new TestDaemon();
        await d.Ask("POST", "/networks/create", new JsonObject { ["Name"] = "busy" });
        string id = await d.Create("member", new JsonObject { ["Cmd"] = Json.Array("sleep 600"), ["HostConfig"] = new JsonObject { ["NetworkMode"] = "busy" } });
        await d.Start(id);
        Assert.Equal(HttpStatusCode.Forbidden, (await d.Do("DELETE", "/networks/busy")).Status);
        await d.Ask("POST", $"/containers/{id}/kill");
        await d.Wait(id);
        await d.Ask("DELETE", "/networks/busy");
    }
}
