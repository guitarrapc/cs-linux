using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>Two machines on a network, and a server of this process on it.</summary>
public sealed class MachineNetworkFixture : IAsyncLifetime
{
    public MachineNetwork Network { get; } = new();
    public Machine Db { get; }
    public Machine App { get; }
    public NetworkListener Host { get; }

    public MachineNetworkFixture()
    {
        Db = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60), Network = { Join = Network, Name = "db", Aliases = { "database" } } });
        App = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60), Network = { Join = Network, Name = "app" } });
        Host = Network.Listen("hostsvc:7000");
    }

    public async Task InitializeAsync()
    {
        _ = Db.RunAsync();
        _ = App.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await Task.WhenAll(Db.ExecAsync(new GuestCommand("true"), cts.Token), App.ExecAsync(new GuestCommand("true"), cts.Token));
    }

    public Task DisposeAsync()
    {
        Host.Dispose();
        App.Dispose();
        Db.Dispose();
        return Task.CompletedTask;
    }
}

public sealed class MachineNetworkTests(MachineNetworkFixture fixture) : IClassFixture<MachineNetworkFixture>
{
    /// <summary>Runs a server on db's port until it has answered one connection.</summary>
    private static Task<GuestProcess> ServeOnceAsync(Machine m, int port, string answer)
        => m.StartProcessAsync(new GuestCommand("sh", "-c", $"echo {answer} | nc -l -p {port}"));

    private static async Task<string> ConnectAsync(Machine from, string host, int port)
    {
        // The server may not listen yet: try for a while.
        for (int i = 0; ; i++)
        {
            var r = await from.ExecAsync(new GuestCommand("sh", "-c", $"nc {host} {port} </dev/null"));
            if (r.ExitCode == 0 && r.Stdout.Length > 0) return r.Stdout;
            if (i == 50) return $"exit {r.ExitCode}: {r.Stdout}{r.Stderr}";
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task MachinesReachEachOtherByName()
    {
        await using var server = await ServeOnceAsync(fixture.Db, 5000, "from-db");
        Assert.Equal("from-db\n", await ConnectAsync(fixture.App, "db", 5000));
        await using var again = await ServeOnceAsync(fixture.Db, 5001, "by-alias");
        Assert.Equal("by-alias\n", await ConnectAsync(fixture.App, "database", 5001));
        var lookup = await fixture.App.ExecAsync(new GuestCommand("nslookup", "db"));
        Assert.Contains("198.18.", lookup.Stdout);
    }

    [Fact]
    public async Task AServerOfTheProcessIsOnTheNetwork()
    {
        var accepted = Task.Run(async () =>
        {
            await using var c = await fixture.Host.AcceptAsync();
            await c.WriteAsync("from the host\n"u8.ToArray());
            c.ShutdownWrite();
            return c.RemoteEndPoint;
        });
        Assert.Equal("from the host\n", await ConnectAsync(fixture.App, "hostsvc", 7000));
        Assert.StartsWith("198.18.", (await accepted.WaitAsync(TimeSpan.FromSeconds(30))).Address.ToString());
    }

    [Fact]
    public async Task TheProcessDialsAMachineByName()
    {
        await using var server = await fixture.Db.StartProcessAsync(new GuestCommand("sh", "-c", "echo dialed | nc -l -p 5100"));
        for (int i = 0; ; i++)
        {
            try
            {
                await using var c = await fixture.Network.DialAsync("db:5100");
                // The server (nc -l) ends when this end has finished sending, as with TCP.
                Assert.IsType<GuestConnection>(c).ShutdownWrite();
                var text = await new StreamReader(c, Encoding.UTF8).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("dialed\n", text);
                break;
            }
            catch (IOException) when (i < 50)
            {
                await Task.Delay(200);
            }
        }
        await Assert.ThrowsAsync<IOException>(() => fixture.Network.DialAsync("nobody:1"));
    }

    [Fact]
    public async Task ADisconnectedMachineIsNotFound()
    {
        fixture.Network.Disconnect(fixture.Db);
        try
        {
            var r = await fixture.App.ExecAsync(new GuestCommand("sh", "-c", "nc db 5200 </dev/null"));
            Assert.NotEqual(0, r.ExitCode);
        }
        finally
        {
            fixture.Network.Connect(fixture.Db);
        }
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Network = { Join = fixture.Network, Name = "db" } }));
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Network = { Join = fixture.Network, Name = "-bad" } }));
    }
}
