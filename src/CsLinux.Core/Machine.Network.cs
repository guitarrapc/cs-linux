using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CsLinux;

public sealed partial class Machine
{
    /// <summary>
    /// Connects to an address inside the machine as a program of the guest would: "tcp" and
    /// "127.0.0.1:5432" for a server of the guest listening on its port 5432. It needs no network
    /// device: a program of the guest (BusyBox nc) makes the connection and its input and output
    /// carry it. The machine must be running.
    /// </summary>
    /// <exception cref="NotSupportedException">The network is not tcp, tcp4 or tcp6.</exception>
    /// <exception cref="IOException">The guest could not connect; the inner exception is a <see cref="SocketException"/>.</exception>
    public async Task<GuestConnection> DialAsync(string network, string address, CancellationToken cancellationToken = default)
    {
        if (network is not ("tcp" or "tcp4" or "tcp6"))
            throw new NotSupportedException($"network {network} is not supported (tcp only)");
        var (host, port) = SplitHostPort(address);
        // -v reports the connection on stderr; a refused one ends nc with status 1.
        var p = await StartProcessAsync(new GuestCommand("nc", "-v", host, port.ToString(System.Globalization.CultureInfo.InvariantCulture)) { Scope = GuestScope.System }, cancellationToken).ConfigureAwait(false);
        try
        {
            var report = new StringBuilder();
            var buf = new byte[256];
            while (true)
            {
                int n = await p.Stderr.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                report.Append(Encoding.UTF8.GetString(buf, 0, n));
                if (report.ToString().Contains(") open", StringComparison.Ordinal))
                    return new GuestConnection(p, address);
            }
            var status = await p.Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
            string detail = report.ToString().Trim();
            throw new IOException($"dial {network} {address}: the guest could not connect (nc exit {status.ExitCode}{(detail.Length > 0 ? ": " + detail : "")})",
                new SocketException((int)SocketError.ConnectionRefused));
        }
        catch
        {
            try { p.Signal("KILL"); } catch (IOException) { }
            await p.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Takes connections on a host address and carries each to an address of the guest (as
    /// <see cref="DialAsync"/> does), until the returned port is disposed. Port 0 picks a free port.
    /// </summary>
    public PublishedPort Publish(IPEndPoint hostEndPoint, string guestAddress)
    {
        SplitHostPort(guestAddress);
        var listener = new TcpListener(hostEndPoint);
        listener.Start();
        return new PublishedPort(this, listener, guestAddress);
    }

    internal static (string Host, ushort Port) SplitHostPort(string address)
    {
        int i = address.LastIndexOf(':');
        if (i < 0 || !ushort.TryParse(address.AsSpan(i + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ushort port) || port == 0)
            throw new ArgumentException($"expected host:port, got '{address}'", nameof(address));
        string host = address[..i];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        return (host.Length == 0 ? "127.0.0.1" : host, port);
    }
}

/// <summary>
/// A connection to an address of the guest (<see cref="Machine.DialAsync"/>). Disposing it ends
/// the connection; <see cref="ShutdownWrite"/> ends only the host's sending, as a TCP half-close.
/// </summary>
public sealed class GuestConnection : Stream
{
    private readonly GuestProcess _p;
    private int _disposed;

    internal GuestConnection(GuestProcess p, string address)
    {
        _p = p;
        RemoteAddress = address;
    }

    /// <summary>The guest address the connection was made to.</summary>
    public string RemoteAddress { get; }

    public override int Read(Span<byte> buffer) => _p.Stdout.Read(buffer);
    public override int Read(byte[] buffer, int offset, int count) => _p.Stdout.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _p.Stdout.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _p.Stdout.ReadAsync(buffer, offset, count, cancellationToken);

    public override void Write(ReadOnlySpan<byte> buffer) => _p.WriteStdin(buffer);
    public override void Write(byte[] buffer, int offset, int count) => _p.WriteStdin(buffer.AsSpan(offset, count));

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _p.WriteStdin(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        _p.WriteStdin(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    /// <summary>Ends the host's side of the connection; the guest's server reads end of file.</summary>
    public void ShutdownWrite() => _p.CloseStdin();

    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (!_p.Exited.IsCompleted)
        {
            try { _p.Signal("KILL"); } catch (IOException) { }
        }
        await _p.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}

/// <summary>A host port whose connections go to an address of the guest (<see cref="Machine.Publish"/>).</summary>
public sealed class PublishedPort : IAsyncDisposable, IDisposable
{
    private readonly Machine _machine;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    /// <summary>The guest-to-host halves of the connections being carried.</summary>
    private readonly ConcurrentDictionary<Task, byte> _downs = new();
    private volatile bool _draining;

    internal PublishedPort(Machine machine, TcpListener listener, string guestAddress)
    {
        _machine = machine;
        _listener = listener;
        GuestAddress = guestAddress;
        LocalEndPoint = (IPEndPoint)listener.LocalEndpoint;
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>The host address connections are taken on.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>The guest address they are carried to.</summary>
    public string GuestAddress { get; }

    /// <summary>Called with each connection that could not be carried (the guest refused it, the machine stopped).</summary>
    public event Action<Exception>? Failed;

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested || _draining)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(() => CarryAsync(client));
        }
    }

    private async Task CarryAsync(TcpClient client)
    {
        using (client)
        {
            GuestConnection guest;
            try
            {
                guest = await _machine.DialAsync("tcp", GuestAddress, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (!_stop.IsCancellationRequested) Failed?.Invoke(e);
                return;
            }
            await using (guest)
            {
                var outside = client.GetStream();
                using var end = _stop.Token.Register(() => client.Close());
                var up = Task.Run(async () =>
                {
                    try
                    {
                        await outside.CopyToAsync(guest, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                    try { guest.ShutdownWrite(); } catch (IOException) { }
                });
                Task down = Task.Run(async () =>
                {
                    try
                    {
                        await guest.CopyToAsync(outside, _stop.Token).ConfigureAwait(false);
                        client.Client.Shutdown(SocketShutdown.Send);
                    }
                    catch (Exception)
                    {
                        client.Close();
                    }
                });
                _downs[down] = 0;
                try
                {
                    await Task.WhenAll(up, down).ConfigureAwait(false);
                }
                finally
                {
                    _downs.TryRemove(down, out _);
                }
            }
        }
    }

    /// <summary>
    /// Stops taking connections and waits, at most <paramref name="timeout"/>, until what the
    /// guest has sent on the connections being carried has reached their host ends: what the
    /// guest wrote just before it stops would otherwise be lost with the machine.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        _draining = true;
        _listener.Stop();
        try
        {
            await Task.WhenAll(_downs.Keys).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener.Stop();
        await _accepting.ConfigureAwait(false);
        _stop.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
