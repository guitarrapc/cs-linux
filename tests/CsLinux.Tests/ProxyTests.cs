using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>NetworkConfig.Proxy: the guest's TCP connections through an HTTP proxy (CONNECT).</summary>
public sealed class ProxyTests
{
    [Fact]
    public async Task TheProxyGetsTheNameAndCarriesTheConnection()
    {
        // A proxy that answers every CONNECT itself: 200, then "hello <target>\n".
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var targets = new List<string>();
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                var c = await listener.AcceptTcpClientAsync();
                _ = Task.Run(async () =>
                {
                    using var _ = c;
                    var s = c.GetStream();
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n") && await s.ReadAsync(one) == 1) head.Append((char)one[0]);
                    string target = head.ToString().Split(' ')[1];
                    lock (targets) targets.Add(target);
                    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 Connection established\r\n\r\nhello {target}\n"));
                });
            }
        });
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60) };
        config.Network.Allow.Add(new NetworkRule("*.example.test"));
        config.Network.Proxy = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        using var m = new Machine(config);
        _ = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "nslookup www.example.test | grep -c 198.18.; nc www.example.test 443 </dev/null"), cts.Token);
        Assert.Equal("1\nhello www.example.test:443\n", r.Stdout);

        // A name the rules do not allow does not resolve, and nothing reaches the proxy.
        var denied = await m.ExecAsync(new GuestCommand("sh", "-c", "nslookup other.test >/dev/null 2>&1 || echo nx"), cts.Token);
        Assert.Equal("nx\n", denied.Stdout);
        lock (targets) Assert.Equal(["www.example.test:443"], targets);
        listener.Stop();
    }
}
