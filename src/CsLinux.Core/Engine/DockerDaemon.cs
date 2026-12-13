using System.Net;
using System.Net.Sockets;

namespace CsLinux.Engine;

/// <summary>
/// A <see cref="DockerEngine"/> that listens: what a client of docker connects to. A test that
/// uses docker through a library has its containers run in its own process this way:
/// <code>
/// using var daemon = DockerDaemon.Listen("127.0.0.1:0");
/// Environment.SetEnvironmentVariable("DOCKER_HOST", daemon.Host);
/// </code>
/// The address is reachable by whoever reaches the computer's address it is on, without a
/// password: keep it on 127.0.0.1, or on a unix socket.
/// </summary>
public sealed class DockerDaemon : IDisposable
{
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Stream> _connections = [];
    private readonly Task _accepting;
    private readonly string? _socketPath;

    private DockerDaemon(Socket listener, DockerEngine engine, string host, string? socketPath)
    {
        _listener = listener;
        Engine = engine;
        Host = host;
        _socketPath = socketPath;
        _accepting = AcceptAsync();
    }

    public DockerEngine Engine { get; }

    /// <summary>The daemon's address as the DOCKER_HOST variable takes it: tcp://HOST:PORT or unix://PATH.</summary>
    public string Host { get; }

    /// <summary>
    /// Starts an engine on an address: tcp://HOST:PORT (HOST:PORT alone is tcp's, as dockerd
    /// takes it; port 0 is a free one) or unix://PATH.
    /// </summary>
    public static DockerDaemon Listen(string address, EngineOptions? options = null)
    {
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        string network = scheme < 0 ? "tcp" : address[..scheme], where = scheme < 0 ? address : address[(scheme + 3)..];
        Socket listener;
        string host;
        string? socketPath = null;
        switch (network)
        {
            case "tcp":
                var endPoint = IPEndPoint.Parse(where);
                listener = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                listener.Bind(endPoint);
                var bound = (IPEndPoint)listener.LocalEndPoint!;
                host = "tcp://" + bound;
                break;
            case "unix":
                where = Path.GetFullPath(where);
                listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(where));
                socketPath = where;
                host = "unix://" + where;
                break;
            default:
                throw new ArgumentException($"want tcp://HOST:PORT or unix://PATH, got {address}");
        }
        listener.Listen(128);
        return new DockerDaemon(listener, new DockerEngine(options), host, socketPath);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket s;
            try
            {
                s = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            if (s.AddressFamily != AddressFamily.Unix) s.NoDelay = true;
            var stream = new NetworkStream(s, ownsSocket: true);
            lock (_connections) _connections.Add(stream);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Engine.ServeConnectionAsync(stream, _stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_connections) _connections.Remove(stream);
                    stream.Dispose();
                }
            });
        }
    }

    /// <summary>Stops listening, ends the connections of the daemon's clients and ends its containers.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        lock (_connections)
            foreach (var c in _connections) c.Dispose();
        try
        {
            _accepting.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
        Engine.Dispose();
        if (_socketPath != null)
        {
            try { File.Delete(_socketPath); } catch (IOException) { }
        }
    }
}
