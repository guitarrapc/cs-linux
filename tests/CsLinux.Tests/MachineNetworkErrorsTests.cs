using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's network_errors_test.go. Its deadline tests have no counterpart: a connection to a
/// server of this process is a <see cref="Stream"/> whose reads and writes take a cancellation
/// token instead.
/// </summary>
public sealed class MachineNetworkErrorsTests
{
    private static readonly IPNetwork Range = IPNetwork.Parse("198.18.0.0/15");

    /// <summary>
    /// A network's addresses are "name:port" with a name a machine could have, and a name and a
    /// port are one server's. A server's address is the one its name resolves to, in the network's range.
    /// </summary>
    [Fact]
    public async Task NetworkRefusesWhatIsNoMemberAddress()
    {
        var network = new MachineNetwork();
        using var l = network.Listen("api:80");
        foreach (var (what, call) in new (string, Action)[]
        {
            ("Listen without a port", () => network.Listen("api")),
            ("Listen on port 0", () => network.Listen("api:0")),
            ("Listen on a port of letters", () => network.Listen("api:http")),
            ("Listen on a port too large", () => network.Listen("api:65536")),
            ("Listen on a name of a space", () => network.Listen("api test:80")),
            ("Listen on a name that starts with a dash", () => network.Listen("-api:80")),
            ("Listen where a server is", () => network.Listen("API:80")),
        })
        {
            Assert.True(Record.Exception(call) is ArgumentException, $"{what} succeeded or failed otherwise");
        }
        await Assert.ThrowsAsync<ArgumentException>(() => network.DialAsync("api"));
        await Assert.ThrowsAsync<IOException>(() => network.DialAsync("other:80"));
        await Assert.ThrowsAsync<IOException>(() => network.DialAsync("api:81"));
        Assert.Equal(80, l.EndPoint.Port);
        Assert.True(Range.Contains(l.EndPoint.Address), $"the server's address: {l.EndPoint}");
        // Another port of the name is the same server's address.
        using var other = network.Listen("api:81");
        Assert.Equal(l.EndPoint.Address, other.EndPoint.Address);
    }

    /// <summary>
    /// A server of the process has a backlog of connections that wait for Accept: a Dial past it
    /// is refused. Those waiting when the server closes are ended, and the name is free again.
    /// </summary>
    [Fact]
    public async Task NetworkServerBacklogAndClose()
    {
        var network = new MachineNetwork();
        var l = network.Listen("api:80");
        var waiting = new List<Stream>();
        for (int i = 0; i < 64; i++) waiting.Add(await network.DialAsync("api:80"));
        await Assert.ThrowsAsync<IOException>(() => network.DialAsync("api:80"));
        l.Dispose();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            Assert.Equal(0, await waiting[0].ReadAsync(new byte[1], cts.Token));
        await Assert.ThrowsAsync<IOException>(() => network.DialAsync("api:80"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => l.AcceptAsync());
        foreach (var c in waiting) await c.DisposeAsync();
        using var again = network.Listen("api:80");
        await using var c2 = await network.DialAsync("api:80");
        await using var s2 = await again.AcceptAsync();
        Assert.Equal(again.EndPoint, s2.LocalEndPoint);
    }

    /// <summary>Each half of a connection to a server of the process ends on its own, as TCP's does.</summary>
    [Fact]
    public async Task NetworkConnectionHalfCloses()
    {
        var network = new MachineNetwork();
        using var l = network.Listen("api:80");
        await using var client = Assert.IsType<PipeConnection>(await network.DialAsync("api:80"));
        await using var server = await l.AcceptAsync();
        client.ShutdownWrite();
        Assert.Equal(0, await server.ReadAsync(new byte[1]));
        await server.WriteAsync("after\n"u8.ToArray());
        server.ShutdownWrite();
        Assert.Equal("after\n", await new StreamReader(client).ReadToEndAsync());
        Assert.Equal(l.EndPoint, client.RemoteEndPoint);
    }

    /// <summary>
    /// An address of the network's range that no member has leads nowhere, and is not looked
    /// for outside, though the machine's rules allow every address; datagrams to outside go as
    /// those rules allow.
    /// </summary>
    [Fact]
    public async Task MachineOnANetworkReachesNoAddressOfTheRangeWithoutAMember()
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var asked = new ConcurrentQueue<NetworkDestination>();
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2), Network = { Join = new MachineNetwork(), Name = "box" } };
        config.Network.Allow.Add(new NetworkRule("*") { AllowPrivateIP = true });
        config.Network.Connect = async (to, ct) =>
        {
            asked.Enqueue(to);
            if (to.Network != "udp") throw new IOException("no TCP outside in this test");
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await s.ConnectAsync(udp.LocalEndPoint!, ct);
            return new ConnectHookFixture.DatagramStream(s);
        };
        using var vm = new Machine(config);
        _ = vm.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var res = await vm.ExecAsync(new GuestCommand("sh", "-c", "echo x | nc -w 5 198.18.255.254 80"), cts.Token);
        Assert.NotEqual(0, res.ExitCode);
        Assert.DoesNotContain(asked, to => to.Address is { } a && Range.Contains(a));
        res = await vm.ExecAsync(new GuestCommand("sh", "-c", "echo datagram | nc -u -w 1 203.0.113.7 5353"), cts.Token);
        Assert.Equal(0, res.ExitCode);
        var buf = new byte[64];
        int n = await udp.ReceiveAsync(buf, SocketFlags.None, cts.Token);
        Assert.Equal("datagram", Encoding.UTF8.GetString(buf, 0, n).Trim());
    }
}
