using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// A machine whose connections to documentation addresses (which lead nowhere) the Connect hook
/// carries to servers of this process instead.
/// </summary>
public sealed class ConnectHookFixture : IAsyncLifetime
{
    public TcpListener Tcp { get; } = new(IPAddress.Loopback, 0);
    public Socket Udp { get; } = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    public ConcurrentQueue<NetworkDestination> Asked { get; } = new();
    public Machine Machine { get; }
    private readonly CancellationTokenSource _stop = new();

    public ConnectHookFixture()
    {
        Tcp.Start();
        Udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60) };
        config.Network.Allow.Add(new NetworkRule("203.0.113.0/24"));
        // 198.51.100.1 is allowed by Permit; the Connect hook is asked about it all the same.
        config.Network.Permit = (to, _) => ValueTask.FromResult(to.Address?.ToString() == "198.51.100.1");
        config.Network.Connect = async (to, ct) =>
        {
            Asked.Enqueue(to);
            if (to.Port == 9) throw new IOException("refused by the hook");
            if (to.Network == "udp")
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                await s.ConnectAsync(Udp.LocalEndPoint!, ct);
                return new DatagramStream(s);
            }
            var c = new TcpClient();
            await c.ConnectAsync((IPEndPoint)Tcp.LocalEndpoint, ct);
            return c.GetStream();
        };
        Machine = new Machine(config);
    }

    public async Task InitializeAsync()
    {
        _ = Task.Run(ServeTcpAsync);
        _ = Task.Run(EchoUdpAsync);
        _ = Machine.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await Machine.ExecAsync(new GuestCommand("true"), cts.Token);
    }

    /// <summary>Answers each connection with what it read, upper-cased, once the guest stopped sending.</summary>
    private async Task ServeTcpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await Tcp.AcceptTcpClientAsync(_stop.Token); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    var s = c.GetStream();
                    string got = await new StreamReader(s).ReadToEndAsync();
                    await s.WriteAsync(Encoding.UTF8.GetBytes("host says " + got.ToUpperInvariant()));
                }
            });
        }
    }

    private async Task EchoUdpAsync()
    {
        var buf = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var r = await Udp.ReceiveFromAsync(buf, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                await Udp.SendToAsync(Encoding.UTF8.GetBytes("echo " + Encoding.UTF8.GetString(buf, 0, r.ReceivedBytes)), r.RemoteEndPoint);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    public Task DisposeAsync()
    {
        _stop.Cancel();
        Machine.Dispose();
        Tcp.Stop();
        Udp.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A connected UDP socket as a stream of datagrams: each write sends one, each read returns one.</summary>
    internal sealed class DatagramStream(Socket s) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => s.ReceiveAsync(buffer, SocketFlags.None, ct);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await s.SendAsync(buffer, SocketFlags.None, ct);
        public override int Read(byte[] buffer, int offset, int count) => s.Receive(buffer, offset, count, SocketFlags.None);
        public override void Write(byte[] buffer, int offset, int count) => s.Send(buffer, offset, count, SocketFlags.None);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) s.Dispose();
            base.Dispose(disposing);
        }
    }
}

public sealed class ConnectHookTests(ConnectHookFixture fixture) : IClassFixture<ConnectHookFixture>
{
    private async Task<(int, string, string)> ShAsync(string script)
    {
        var r = await fixture.Machine.ExecAsync(new GuestCommand("sh", "-c", script));
        return (r.ExitCode, r.Stdout, r.Stderr);
    }

    [Fact]
    public async Task ATcpConnectionGoesWhereTheHookSays()
    {
        var (code, stdout, stderr) = await ShAsync("echo hello | nc 203.0.113.7 80");
        Assert.True(code == 0, stderr);
        Assert.Equal("host says HELLO\n", stdout);
        Assert.Contains(fixture.Asked, d => d.Network == "tcp" && d.Address!.ToString() == "203.0.113.7" && d.Port == 80);
    }

    [Fact]
    public async Task APermittedDestinationGoesThroughTheHookToo()
    {
        var (code, stdout, stderr) = await ShAsync("echo permit | nc 198.51.100.1 443");
        Assert.True(code == 0, stderr);
        Assert.Equal("host says PERMIT\n", stdout);
        // Neither a rule nor Permit allows this one: the hook is not asked.
        (code, _, _) = await ShAsync("echo no | nc -w 3 192.0.2.1 80");
        Assert.NotEqual(0, code);
        Assert.DoesNotContain(fixture.Asked, d => d.Address?.ToString() == "192.0.2.1");
    }

    [Fact]
    public async Task DatagramsGoWhereTheHookSays()
    {
        var (code, stdout, stderr) = await ShAsync("echo ping | nc -u -w 2 203.0.113.8 53");
        Assert.True(stdout.Contains("echo ping", StringComparison.Ordinal), $"exit {code}: {stdout} {stderr}");
        Assert.Contains(fixture.Asked, d => d.Network == "udp" && d.Address!.ToString() == "203.0.113.8" && d.Port == 53);
    }

    [Fact]
    public async Task AHookThatFailsRefusesTheConnection()
    {
        var (code, stdout, _) = await ShAsync("echo x | nc -w 3 203.0.113.9 9");
        Assert.NotEqual(0, code);
        Assert.Equal("", stdout);
    }
}
