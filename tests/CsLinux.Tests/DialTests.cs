using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

public sealed class DialTests(MachineFixture fixture) : IClassFixture<MachineFixture>
{
    private Machine M => fixture.Machine;

    private async Task RootAsync(string script)
    {
        var r = await M.ExecAsync(new GuestCommand("sh", "-c", script) { User = "root" });
        Assert.True(r.ExitCode == 0, r.Stderr);
    }

    /// <summary>An NTP client's request (version 4, mode 3); the server's answer is 48 bytes of mode 4.</summary>
    private static byte[] NtpRequest()
    {
        var request = new byte[48];
        request[0] = 4 << 3 | 3;
        return request;
    }

    private static void AssertNtpAnswer(byte[] answer, int n)
    {
        Assert.Equal(48, n);
        Assert.Equal(4, answer[0] & 7);
    }

    private async Task StartNtpdAsync() => await RootAsync("pidof ntpd >/dev/null || { ntpd -n -l >/dev/null 2>&1 & sleep 0.3; }");

    [Fact]
    public async Task DatagramsGoToAGuestServerAndBack()
    {
        await StartNtpdAsync();
        await using var c = await M.DialAsync("udp", "127.0.0.1:123");
        Assert.True(c.IsDatagram);
        for (int i = 0; i < 3; i++)
        {
            await c.WriteAsync(NtpRequest());
            var answer = new byte[1500];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            AssertNtpAnswer(answer, await c.ReadAsync(answer, cts.Token));
        }
    }

    [Fact]
    public async Task APublishedUdpPortAnswersEachSender()
    {
        await StartNtpdAsync();
        await using var port = M.Publish("udp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:123");
        Assert.Equal("udp", port.Network);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var sender = new UdpClient();
            sender.Connect(port.LocalEndPoint);
            for (int i = 0; i < 3; i++)
            {
                await sender.SendAsync(NtpRequest());
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var got = await sender.ReceiveAsync(cts.Token);
                AssertNtpAnswer(got.Buffer, got.Buffer.Length);
            }
        }));
        Assert.Throws<NotSupportedException>(() => M.Publish("sctp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:123"));
    }

    [Fact]
    public async Task TcpCarriesBothWaysWithAHalfClose()
    {
        await RootAsync("(nc -l -p 7171 -e sh -c 'cat | tr a-z A-Z') >/dev/null 2>&1 & sleep 0.3");
        await using var c = await M.DialAsync("tcp", "127.0.0.1:7171");
        await c.WriteAsync(Encoding.UTF8.GetBytes("shout\n"));
        c.ShutdownWrite();
        Assert.Equal("SHOUT\n", await new StreamReader(c).ReadToEndAsync());
    }

    [Fact]
    public async Task ARefusedConnectionSaysWhy()
    {
        var e = await Assert.ThrowsAsync<IOException>(() => M.DialAsync("tcp", "127.0.0.1:1"));
        Assert.Equal(SocketError.ConnectionRefused, Assert.IsType<SocketException>(e.InnerException).SocketErrorCode);
        await Assert.ThrowsAsync<IOException>(() => M.DialAsync("unix", "/tmp/no-such.sock"));
        await Assert.ThrowsAsync<NotSupportedException>(() => M.DialAsync("sctp", "127.0.0.1:1"));
    }
}
