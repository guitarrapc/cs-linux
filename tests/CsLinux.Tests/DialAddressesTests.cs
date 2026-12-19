using System.Net;
using System.Net.Sockets;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's dial_addresses_test.go.</summary>
public sealed class DialAddressesTests(MachineFixture fixture) : IClassFixture<MachineFixture>
{
    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token;

    /// <summary>A connection Dial makes names the guest's address it was made to and its network.</summary>
    [Fact]
    public async Task DialConnectionNamesItsEnds()
    {
        // A datagram socket connects to any address: nothing has to listen.
        await using var conn = await fixture.Machine.DialAsync("udp", "127.0.0.1:9", Deadline());
        Assert.Equal(("udp", "127.0.0.1:9", true), (conn.Network, conn.RemoteAddress, conn.IsDatagram));
    }

    /// <summary>Publish reports an address of the host it cannot listen on, and a guest address or network it cannot carry to.</summary>
    [Fact]
    public void PublishReportsAnAddressItCannotListenOn()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var e = Assert.ThrowsAny<SocketException>(() => fixture.Machine.Publish("tcp", (IPEndPoint)taken.LocalEndpoint, "127.0.0.1:80"));
        Assert.Equal(SocketError.AddressAlreadyInUse, e.SocketErrorCode);
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        e = Assert.ThrowsAny<SocketException>(() => fixture.Machine.Publish("udp", (IPEndPoint)udp.LocalEndPoint!, "127.0.0.1:80"));
        Assert.Equal(SocketError.AddressAlreadyInUse, e.SocketErrorCode);
        Assert.Throws<NotSupportedException>(() => fixture.Machine.Publish("sctp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:80"));
        foreach (var guest in new[] { "127.0.0.1", "127.0.0.1:99999", "127.0.0.1:http", "127.0.0.1:0" })
            Assert.ThrowsAny<ArgumentException>(() => fixture.Machine.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), guest));
    }
}
