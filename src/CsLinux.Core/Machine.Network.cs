using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CsLinux;

public sealed partial class Machine
{
    /// <summary>The guest's end that takes the host's connections, under its go-linux name (a role of the guest's end of host programs).</summary>
    private const string GuestForward = "/usr/lib/cs-linux/forward";

    /// <summary>The AF_VSOCK port of the guest on which <see cref="GuestForward"/> listens.</summary>
    private const uint ForwardPort = 1018;

    /// <summary>The largest datagram a connection of datagrams carries.</summary>
    public const int MaxDatagram = 0xffff;

    private readonly SemaphoreSlim _forwarderStart = new(1, 1);

    /// <summary>
    /// Connects to an address inside the machine as a program of the guest would: "tcp" and
    /// "127.0.0.1:5432" for a server of the guest listening on its port 5432, "unix" and the guest
    /// path of a socket (in the base system's root: a socket of an OCI image is under the image's
    /// root), or "udp" and an address for datagrams: each <c>Write</c> of the connection is then one
    /// datagram to the address and each <c>Read</c> one from it, as with a connected UDP socket's
    /// <see cref="System.Net.Sockets.NetworkStream"/>. It needs no network device: the guest's end
    /// (go-linux's forwarder, started on first use) makes the connection and carries it over vsock.
    /// The token bounds the connecting, not the connection.
    /// </summary>
    /// <exception cref="NotSupportedException">The network is none of tcp, tcp4, tcp6, unix, udp, udp4 and udp6.</exception>
    /// <exception cref="IOException">The guest could not connect; the inner exception is a <see cref="SocketException"/>.</exception>
    public async Task<GuestConnection> DialAsync(string network, string address, CancellationToken cancellationToken = default)
    {
        bool datagrams = network switch
        {
            "tcp" or "tcp4" or "tcp6" or "unix" => false,
            "udp" or "udp4" or "udp6" => true,
            _ => throw new NotSupportedException($"network {network} is not supported (tcp, unix or udp)"),
        };
        ArgumentException.ThrowIfNullOrEmpty(address);
        await PrepareAsync(cancellationToken).ConfigureAwait(false);
        var conn = await DialForwarderAsync(cancellationToken).ConfigureAwait(false);
        uint errno;
        try
        {
            using var abandon = cancellationToken.Register(conn.Reset);
            // No time limit of the guest's own (0): the token ends the wait by resetting the connection.
            var request = new WireEncoder().String(network).String(address).U64(0).ToArray();
            await conn.WriteAsync(Frame(Wire.Dial, request)).ConfigureAwait(false);
            var header = new byte[Wire.HeaderBytes];
            await conn.ReadExactlyAsync(header).ConfigureAwait(false);
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            if (op != Wire.Reply || size < 4 || size > 64) throw new IOException("the guest's end answered a connection with something else");
            var payload = new byte[size];
            await conn.ReadExactlyAsync(payload).ConfigureAwait(false);
            errno = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        }
        catch (Exception e)
        {
            conn.Reset();
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            if (Exited) throw Stopped();
            throw new IOException($"dial {network} {address}: {e.Message}", e);
        }
        if (errno != 0)
        {
            conn.Dispose();
            var linux = (LinuxErrno)errno;
            throw new IOException($"dial {network} {address}: {GuestErrnoException.Describe(linux)}", new SocketException((int)SocketErrorOf(linux)));
        }
        return new GuestConnection(conn, network, address, datagrams);
    }

    private static byte[] Frame(uint op, byte[] payload)
    {
        var frame = new byte[Wire.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(frame, Wire.HeaderBytes);
        return frame;
    }

    private static SocketError SocketErrorOf(LinuxErrno errno) => errno switch
    {
        LinuxErrno.ECONNREFUSED => SocketError.ConnectionRefused,
        LinuxErrno.ETIMEDOUT => SocketError.TimedOut,
        LinuxErrno.EHOSTUNREACH => SocketError.HostUnreachable,
        LinuxErrno.ENETUNREACH => SocketError.NetworkUnreachable,
        LinuxErrno.ENOENT => SocketError.AddressNotAvailable,
        LinuxErrno.EACCES or LinuxErrno.EPERM => SocketError.AccessDenied,
        LinuxErrno.EINVAL => SocketError.InvalidArgument,
        (LinuxErrno)93 => SocketError.ProtocolNotSupported, // EPROTONOSUPPORT
        _ => SocketError.SocketError,
    };

    /// <summary>Connects to the guest's end that takes the host's connections, starting it if the guest does not run it.</summary>
    private async Task<VsockConnection> DialForwarderAsync(CancellationToken ct)
    {
        bool started = false;
        long start = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Exited) throw Stopped();
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _done.Token);
                return await _vsock.DialAsync(ForwardPort, linked.Token).ConfigureAwait(false);
            }
            catch (VsockException e) when (e.IsRefused)
            {
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw Stopped();
            }
            // Refused: nothing listens yet. A machine restored from a snapshot has the one of the
            // machine it was saved from.
            if (!started)
            {
                await _forwarderStart.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!_guestEndInstalled) await InstallGuestEndAsync().ConfigureAwait(false);
                    // A second one finds the port taken and leaves.
                    await RunFileCommandAsync("start the guest's end for connections",
                        new GuestCommand("sh", "-c", "setsid \"$1\" < /dev/null > /dev/null 2>&1 &", "sh", GuestForward) { User = "root", Dir = "/", Scope = GuestScope.System },
                        null, null, ct).ConfigureAwait(false);
                }
                finally
                {
                    _forwarderStart.Release();
                }
                started = true;
                start = Stopwatch.GetTimestamp();
            }
            await Task.Delay(RedialAfter(Stopwatch.GetElapsedTime(start)), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes TCP connections on a host address and carries each to an address of the guest (as
    /// <see cref="DialAsync"/> does), until the returned port is disposed. Port 0 picks a free port.
    /// </summary>
    public PublishedPort Publish(IPEndPoint hostEndPoint, string guestAddress) => Publish("tcp", hostEndPoint, guestAddress);

    /// <summary>
    /// Makes an address of the guest reachable from outside the machine, as <c>docker run -p</c>
    /// does: "tcp" takes connections on <paramref name="hostEndPoint"/> and carries each to
    /// <paramref name="guestAddress"/>; "udp" takes datagrams there, the datagrams of each sender
    /// being one flow to the guest's address whose answers go back to that sender (a flow without
    /// datagrams for a minute is forgotten). Port 0 picks a free port.
    /// </summary>
    /// <exception cref="NotSupportedException">The network is neither tcp nor udp.</exception>
    public PublishedPort Publish(string network, IPEndPoint hostEndPoint, string guestAddress)
    {
        ArgumentNullException.ThrowIfNull(hostEndPoint);
        SplitHostPort(guestAddress);
        if (network is not ("tcp" or "udp")) throw new NotSupportedException($"network {network} cannot be published (tcp or udp)");
        if (Exited) throw Stopped();
        var port = Listen(network, hostEndPoint, guestAddress);
        // The machine's end is the port's: a port published as it stopped is closed here.
        lock (_published) _published.Add(port);
        if (Exited) _ = port.DisposeAsync().AsTask();
        return port;
    }

    /// <summary>The ports published on the machine and not disposed yet: the machine's end closes them.</summary>
    private readonly List<PublishedPort> _published = [];

    internal void Unpublish(PublishedPort port)
    {
        lock (_published) _published.Remove(port);
    }

    /// <summary>Closes the published ports at the machine's end; any thread may call it.</summary>
    private void ClosePublished()
    {
        PublishedPort[] ports;
        lock (_published) ports = [.. _published];
        foreach (var p in ports) _ = p.DisposeAsync().AsTask();
    }

    private PublishedPort Listen(string network, IPEndPoint hostEndPoint, string guestAddress)
    {
        switch (network)
        {
            case "tcp":
                var listener = new TcpListener(hostEndPoint);
                listener.Start();
                return new PublishedPort(this, listener, guestAddress);
            case "udp":
                var socket = new Socket(hostEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    socket.Bind(hostEndPoint);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                return new PublishedPort(this, socket, guestAddress);
            default:
                throw new NotSupportedException($"network {network} cannot be published (tcp or udp)");
        }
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
/// A connection of datagrams (<see cref="IsDatagram"/>) sends each write as one datagram and
/// reads one datagram at a time; what of a datagram does not fit the buffer is lost.
/// </summary>
public sealed class GuestConnection : Stream
{
    private readonly VsockConnection _conn;
    /// <summary>One reader and one writer of datagrams at a time: each is a length and its bytes on the stream.</summary>
    private readonly SemaphoreSlim _reading = new(1, 1), _writing = new(1, 1);
    private byte[]? _datagram;

    internal GuestConnection(VsockConnection conn, string network, string address, bool datagrams)
    {
        _conn = conn;
        Network = network;
        RemoteAddress = address;
        IsDatagram = datagrams;
    }

    /// <summary>The network the connection was made on ("tcp", "unix", "udp", ...).</summary>
    public string Network { get; }

    /// <summary>The guest address the connection was made to.</summary>
    public string RemoteAddress { get; }

    /// <summary>Whether the connection carries datagrams (udp) rather than a stream of bytes.</summary>
    public bool IsDatagram { get; }

    public override int Read(Span<byte> buffer)
    {
        if (!IsDatagram) return _conn.Read(buffer);
        _reading.Wait();
        try
        {
            Span<byte> length = stackalloc byte[2];
            int got = _conn.Read(length);
            if (got == 0) return 0;
            if (got == 1) _conn.ReadExactly(length[1..]);
            int n = BinaryPrimitives.ReadUInt16LittleEndian(length);
            var datagram = _datagram ??= new byte[Machine.MaxDatagram];
            _conn.ReadExactly(datagram.AsSpan(0, n));
            int copied = Math.Min(n, buffer.Length);
            datagram.AsSpan(0, copied).CopyTo(buffer);
            return copied;
        }
        finally
        {
            _reading.Release();
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>Reads without holding a thread while nothing arrived.</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!IsDatagram) return await _conn.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        await _reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var length = new byte[2];
            int got = await _conn.ReadAsync(length, cancellationToken).ConfigureAwait(false);
            if (got == 0) return 0;
            // The rest of a datagram follows its length at once; it is read whole so the next one starts in place.
            if (got == 1) await _conn.ReadExactlyAsync(length.AsMemory(1), CancellationToken.None).ConfigureAwait(false);
            int n = BinaryPrimitives.ReadUInt16LittleEndian(length);
            var datagram = _datagram ??= new byte[Machine.MaxDatagram];
            await _conn.ReadExactlyAsync(datagram.AsMemory(0, n), CancellationToken.None).ConfigureAwait(false);
            int copied = Math.Min(n, buffer.Length);
            datagram.AsMemory(0, copied).CopyTo(buffer);
            return copied;
        }
        finally
        {
            _reading.Release();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!IsDatagram)
        {
            _conn.Write(buffer);
            return;
        }
        var framed = Framed(buffer);
        _writing.Wait();
        try
        {
            _conn.Write(framed);
        }
        finally
        {
            _writing.Release();
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>Writes without holding a thread while the guest has no room.</summary>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!IsDatagram)
        {
            await _conn.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }
        var framed = Framed(buffer.Span);
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Whole, as a datagram goes: a part of one would end the framing of the rest.
            await _conn.WriteAsync(framed, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writing.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>A datagram as the stream carries it: its length (2 bytes, little-endian), then its bytes.</summary>
    private static byte[] Framed(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length > Machine.MaxDatagram) throw new ArgumentException($"a datagram of {datagram.Length} bytes is larger than {Machine.MaxDatagram}", "buffer");
        var framed = new byte[2 + datagram.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)datagram.Length);
        datagram.CopyTo(framed.AsSpan(2));
        return framed;
    }

    /// <summary>Ends the host's side of the connection; the guest's server reads end of file.</summary>
    public void ShutdownWrite() => _conn.CloseWrite();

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
        if (disposing) _conn.Dispose();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A host port whose connections go to an address of the guest (<see cref="Machine.Publish"/>).</summary>
public sealed class PublishedPort : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan FlowIdle = TimeSpan.FromMinutes(1);

    private readonly Machine _machine;
    private readonly TcpListener? _listener;
    private readonly Socket? _udp;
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
        Network = "tcp";
        _accepting = Task.Run(AcceptAsync);
    }

    internal PublishedPort(Machine machine, Socket udp, string guestAddress)
    {
        _machine = machine;
        _udp = udp;
        GuestAddress = guestAddress;
        LocalEndPoint = (IPEndPoint)udp.LocalEndPoint!;
        Network = "udp";
        _accepting = Task.Run(CarryDatagramsAsync);
    }

    /// <summary>"tcp" or "udp".</summary>
    public string Network { get; }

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
                client = await _listener!.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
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
                // Known to a drain before the first byte can arrive, not once the copy has been running.
                var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _downs[sent.Task] = 0;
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
                    finally
                    {
                        sent.TrySetResult();
                    }
                });
                try
                {
                    await Task.WhenAll(up, down).ConfigureAwait(false);
                }
                finally
                {
                    _downs.TryRemove(sent.Task, out _);
                }
            }
        }
    }

    /// <summary>
    /// Carries the datagrams of the published address: each sender's to a connection of its own
    /// to the guest's address, and that connection's back to the sender.
    /// </summary>
    private async Task CarryDatagramsAsync()
    {
        var udp = _udp!;
        var flows = new ConcurrentDictionary<EndPoint, Flow>();
        var buf = new byte[Machine.MaxDatagram];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                SocketReceiveFromResult got;
                try
                {
                    got = await udp.ReceiveFromAsync(buf, new IPEndPoint(LocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0), _stop.Token).ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested || _draining)
                {
                    return;
                }
                catch (SocketException)
                {
                    // An ICMP error of an earlier answer: the socket goes on.
                    continue;
                }
                var sender = got.RemoteEndPoint;
                if (!flows.TryGetValue(sender, out var flow))
                {
                    GuestConnection guest;
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(30));
                        guest = await _machine.DialAsync("udp", GuestAddress, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        // The datagram is lost, as datagrams are.
                        if (!_stop.IsCancellationRequested) Failed?.Invoke(e);
                        continue;
                    }
                    flow = new Flow(guest);
                    flows[sender] = flow;
                    _ = Task.Run(() => AnswerAsync(udp, sender, flow, flows));
                }
                flow.Touch();
                try
                {
                    // A datagram the guest does not take is lost, as datagrams are.
                    await flow.Guest.WriteAsync(buf.AsMemory(0, got.ReceivedBytes)).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
            }
        }
        finally
        {
            foreach (var f in flows.Values) f.Guest.Dispose();
        }
    }

    /// <summary>Carries a flow's answers back to its sender, until the flow ends or idles.</summary>
    private async Task AnswerAsync(Socket udp, EndPoint sender, Flow flow, ConcurrentDictionary<EndPoint, Flow> flows)
    {
        using var idle = new Timer(_ => { if (flow.IdleFor > FlowIdle) flow.Guest.Dispose(); }, null, FlowIdle / 4, FlowIdle / 4);
        var answer = new byte[Machine.MaxDatagram];
        try
        {
            while (true)
            {
                int n = await flow.Guest.ReadAsync(answer).ConfigureAwait(false);
                if (n == 0 && !flow.Guest.IsDatagram) return;
                flow.Touch();
                await udp.SendToAsync(answer.AsMemory(0, n), sender).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            flows.TryRemove(new KeyValuePair<EndPoint, Flow>(sender, flow));
            flow.Guest.Dispose();
        }
    }

    private sealed class Flow(GuestConnection guest)
    {
        private long _last = Environment.TickCount64;
        public GuestConnection Guest { get; } = guest;
        public void Touch() => Volatile.Write(ref _last, Environment.TickCount64);
        public TimeSpan IdleFor => TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _last));
    }

    /// <summary>
    /// Stops taking connections and waits, at most <paramref name="timeout"/>, until what the
    /// guest has sent on the connections being carried has reached their host ends: what the
    /// guest wrote just before it stops would otherwise be lost with the machine.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        _draining = true;
        _listener?.Stop();
        _udp?.Dispose();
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
        _machine.Unpublish(this);
        _listener?.Stop();
        _udp?.Dispose();
        await _accepting.ConfigureAwait(false);
        _stop.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
