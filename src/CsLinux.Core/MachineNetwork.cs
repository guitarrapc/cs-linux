using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;
using CsLinux.Net;

namespace CsLinux;

/// <summary>
/// A network of machines, as a docker network is one of containers: the machines whose
/// <see cref="NetworkConfig.Join"/> names it reach each other by their names, on every TCP port.
/// </summary>
/// <example>
/// <code>
/// var backend = new MachineNetwork();
/// var db = new Machine(new MachineConfig { Image = postgres, Network = { Join = backend, Name = "db" } });
/// var app = new Machine(new MachineConfig { Image = application, Network = { Join = backend, Name = "app" } });
/// // A program of app connects to db:5432.
/// </code>
/// </example>
/// <remarks>
/// To a program, a machine of the network is a name that resolves to an address, and a connection
/// to that address arrives in the other machine at the same port of its loopback interface: a
/// server that listens on all of its machine's addresses, or on 127.0.0.1, gets it. The network
/// carries nothing else, and its machines reach nothing through it but each other; what they reach
/// outside is still what their Allow and Deny rules say. A machine leaves the network when it is
/// disposed. Servers of this process can be on the network too (<see cref="Listen"/>), and
/// <see cref="DialAsync"/> connects this process to a member by name. This is go-linux's
/// linux.Network.
/// </remarks>
public sealed class MachineNetwork
{
    /// <summary>
    /// The addresses of a network's members are taken from 198.18.0.0/15, which is set aside for
    /// tests of network devices and belongs to no host of the Internet (RFC 2544).
    /// </summary>
    internal static readonly IPNetwork MemberAddresses = IPNetwork.Parse("198.18.0.0/15");

    /// <summary>How many connections a server of this process may have waiting for its accept.</summary>
    private const int Backlog = 64;

    private sealed class Member(Machine? vm, IPAddress address, IReadOnlyList<string> aliases)
    {
        public Machine? Vm { get; } = vm;
        public IPAddress Address { get; } = address;
        public IReadOnlyList<string> Aliases { get; } = aliases;
        /// <summary>A machine <see cref="Disconnect"/> took off: its name, aliases and address lead nowhere until <see cref="Connect"/>.</summary>
        public bool Disconnected;
        public Dictionary<ushort, NetworkListener> Services { get; } = [];
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Member> _members = [];
    private uint _assigned;

    /// <summary>The form in which names are compared: lower case, without the dot that ends a full name.</summary>
    private static string Key(string name) => name.TrimEnd('.').ToLowerInvariant();

    /// <summary>
    /// A name to look up on a network: letters, digits, '-', '_' and '.', as docker's network
    /// aliases have, and at most a host name's length.
    /// </summary>
    internal static void ValidateAlias(string name)
    {
        if (name.Length is 0 or > 253 || name[0] == '.' || name[^1] == '.' || name.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_.") >= 0)
            throw new ArgumentException($"\"{name}\" cannot be a machine's alias on a network");
    }

    /// <summary>
    /// A member's name: what an alias has (compose's container names have "_"), no longer than
    /// the host name it also is (63), and beginning with a letter or a digit.
    /// </summary>
    internal static void ValidateName(string name)
    {
        ValidateAlias(name);
        if (name.Length > 63 || !char.IsAsciiLetterOrDigit(name[0]))
            throw new ArgumentException($"\"{name}\" cannot be a machine's name on a network");
    }

    /// <summary>Gives out the next address of the range, the range's own left out. _lock is held.</summary>
    private IPAddress Assign()
    {
        _assigned++;
        var first = MemberAddresses.BaseAddress.GetAddressBytes();
        uint number = ((uint)first[0] << 24 | (uint)first[1] << 16 | (uint)first[2] << 8 | first[3]) + _assigned;
        var address = new IPAddress([(byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number]);
        if (!MemberAddresses.Contains(address)) throw new InvalidOperationException("the network has given out all of its addresses");
        return address;
    }

    /// <summary>Puts a machine on the network under a name.</summary>
    internal void Join(string name, IReadOnlyList<string> aliases, bool disconnected, Machine vm)
    {
        ValidateName(name);
        foreach (var a in aliases) ValidateAlias(a);
        lock (_lock)
        {
            string key = Key(name);
            if (_members.ContainsKey(key)) throw new ArgumentException($"the network has a member named \"{key}\" already");
            _members[key] = new Member(vm, Assign(), [.. aliases.Select(Key)]) { Disconnected = disconnected };
        }
    }

    /// <summary>Takes a machine off the network.</summary>
    internal void Leave(Machine vm)
    {
        lock (_lock)
            foreach (var (name, m) in _members.ToList())
                if (m.Vm == vm) _members.Remove(name);
    }

    /// <summary>
    /// Takes a machine of the network off it for a while, as docker does a container that stops:
    /// its name and aliases resolve no more, and nothing on the network reaches its address, until
    /// <see cref="Connect"/>. It keeps its name and address meanwhile, and its own programs still
    /// reach the network.
    /// </summary>
    public void Disconnect(Machine machine) => SetConnected(machine, false);

    /// <summary>Puts a machine <see cref="Disconnect"/> took off the network back.</summary>
    public void Connect(Machine machine) => SetConnected(machine, true);

    private void SetConnected(Machine machine, bool connected)
    {
        lock (_lock)
        {
            var m = _members.Values.FirstOrDefault(m => m.Vm == machine) ?? throw new InvalidOperationException("the machine is not on the network");
            m.Disconnected = !connected;
        }
    }

    /// <summary>The addresses a name resolves to: of the member of that name, or else of each machine of that alias (in the order they joined).</summary>
    internal IPAddress[]? Named(string name)
    {
        string key = Key(name);
        lock (_lock)
        {
            if (_members.TryGetValue(key, out var m) && !m.Disconnected) return [m.Address];
            var held = Holders(key);
            return held.Count > 0 ? [.. held.Select(h => h.Address)] : null;
        }
    }

    /// <summary>The connected machines that have an alias, in the order of their addresses. _lock is held.</summary>
    private List<Member> Holders(string alias)
        => [.. _members.Values.Where(m => m.Vm != null && !m.Disconnected && m.Aliases.Contains(alias)).OrderBy(m => m.Address.GetAddressBytes(), ByteOrder.Instance)];

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static readonly ByteOrder Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }

    private Member? At(IPAddress address)
    {
        lock (_lock) return _members.Values.FirstOrDefault(m => m.Address.Equals(address) && !m.Disconnected);
    }

    /// <summary>The address of a member by its own name, connected or not.</summary>
    internal IPAddress? Own(string name)
    {
        lock (_lock) return _members.TryGetValue(Key(name), out var m) ? m.Address : null;
    }

    private Member? MemberNamed(string name)
    {
        string key = Key(name);
        lock (_lock)
        {
            if (_members.TryGetValue(key, out var m) && !m.Disconnected) return m;
            var held = Holders(key);
            return held.Count > 0 ? held[0] : null;
        }
    }

    /// <summary>
    /// Puts a server of this process on the network: the machines resolve the name of
    /// <paramref name="address"/> ("name:port") as they do a machine's name, and their TCP
    /// connections to that port arrive at the returned listener. Several ports may share a name,
    /// which a machine cannot have at the same time; the name leaves the network with the
    /// disposal of its last listener.
    /// </summary>
    public NetworkListener Listen(string address)
    {
        var (host, port) = MemberAddress(address);
        ValidateName(host);
        lock (_lock)
        {
            string key = Key(host);
            if (!_members.TryGetValue(key, out var m)) _members[key] = m = new Member(null, Assign(), []);
            else if (m.Vm != null) throw new ArgumentException($"\"{key}\" is the name of a machine of the network");
            if (m.Services.ContainsKey(port)) throw new ArgumentException($"the network has a server at {key}:{port} already");
            var l = new NetworkListener(this, key, port, new IPEndPoint(m.Address, port));
            m.Services[port] = l;
            return l;
        }
    }

    internal void Unlisten(NetworkListener l)
    {
        lock (_lock)
        {
            if (_members.TryGetValue(l.Name, out var m) && m.Services.TryGetValue(l.Port, out var held) && held == l)
            {
                m.Services.Remove(l.Port);
                if (m.Services.Count == 0) _members.Remove(l.Name);
            }
        }
    }

    /// <summary>
    /// Connects this process to a member of the network by name (<paramref name="address"/> is
    /// "name:port"): to a machine, at that port of its loopback interface, as its fellow machines
    /// connect to it; or to a server of this process.
    /// </summary>
    public async Task<Stream> DialAsync(string address, CancellationToken cancellationToken = default)
    {
        var (host, port) = MemberAddress(address);
        var m = MemberNamed(host) ?? throw new IOException($"the network has no member named \"{host}\"");
        if (m.Vm != null) return await m.Vm.DialAsync("tcp", "127.0.0.1:" + port, cancellationToken).ConfigureAwait(false);
        return ConnectService(m, port, new IPEndPoint(IPAddress.Any, 0));
    }

    private Stream ConnectService(Member m, ushort port, IPEndPoint from)
    {
        NetworkListener? l;
        lock (_lock) m.Services.TryGetValue(port, out l);
        if (l is null) throw new IOException($"no server of the network listens at {m.Address} port {port}");
        var (client, server) = PipeConnection.Pair(from, l.EndPoint);
        if (!l.Offer(server))
        {
            client.Dispose();
            server.Dispose();
            throw new IOException($"the server at {l.Name}:{port} is closed or has {Backlog} connections waiting");
        }
        return client;
    }

    private static (string Host, ushort Port) MemberAddress(string address)
    {
        int colon = address.LastIndexOf(':');
        if (colon <= 0 || !ushort.TryParse(address.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ushort port) || port == 0)
            throw new ArgumentException($"\"{address}\" is not name:port");
        string host = address[..colon];
        ValidateAlias(host);
        return (host, port);
    }

    /// <summary>Carries the traffic of a machine on the network: to the network's members itself, and everything else as the machine's rules have it.</summary>
    internal sealed class Backend(MachineNetwork network, string name, INetBackend outside) : INetBackend
    {
        public Task<IPAddress[]> LookupAsync(string host, CancellationToken ct)
            => network.Named(host) is { } addrs ? Task.FromResult(addrs) : outside.LookupAsync(host, ct);

        public async Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct)
        {
            if (!MemberAddresses.Contains(to.Address)) return await outside.DialTcpAsync(to, ct).ConfigureAwait(false);
            // An address of the network is a member of it or nothing: it is never looked for outside.
            var m = network.At(to.Address) ?? throw new DestinationDeniedException();
            if (m.Vm != null)
            {
                try
                {
                    return new StreamConn(await m.Vm.DialAsync("tcp", "127.0.0.1:" + to.Port, ct).ConfigureAwait(false));
                }
                catch (IOException)
                {
                    throw new DestinationDeniedException();
                }
            }
            var from = network.Own(name) is { } self ? new IPEndPoint(self, 0) : new IPEndPoint(IPAddress.Any, 0);
            try
            {
                return new StreamConn(network.ConnectService(m, (ushort)to.Port, from));
            }
            catch (IOException)
            {
                throw new DestinationDeniedException();
            }
        }

        public Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct)
            => MemberAddresses.Contains(to.Address) ? Task.FromException<INetConn>(new DestinationDeniedException()) : outside.DialUdpAsync(to, ct);
    }

    /// <summary>A connection made by a stream of both ways (a guest's, or one inside this process) as the stack's backend end.</summary>
    private sealed class StreamConn(Stream s) : INetConn
    {
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => s.ReadAsync(buffer, ct);
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => s.WriteAsync(data, ct);

        public void ShutdownWrite()
        {
            switch (s)
            {
                case GuestConnection g: g.ShutdownWrite(); break;
                case PipeConnection p: p.ShutdownWrite(); break;
            }
        }

        public void Dispose() => s.Dispose();
    }

    internal static int MaxWaiting => Backlog;
}

/// <summary>A server of this process on a <see cref="MachineNetwork"/>, at a name and a port.</summary>
public sealed class NetworkListener : IDisposable
{
    private readonly MachineNetwork _network;
    private readonly Channel<PipeConnection> _waiting = Channel.CreateBounded<PipeConnection>(MachineNetwork.MaxWaiting);

    internal NetworkListener(MachineNetwork network, string name, ushort port, IPEndPoint endPoint)
    {
        _network = network;
        Name = name;
        Port = port;
        EndPoint = endPoint;
    }

    public string Name { get; }
    public ushort Port { get; }
    /// <summary>The server's address on the network.</summary>
    public IPEndPoint EndPoint { get; }

    internal bool Offer(PipeConnection c) => _waiting.Writer.TryWrite(c);

    /// <summary>The next connection of a member; <see cref="ObjectDisposedException"/> once the listener is disposed.</summary>
    public async Task<PipeConnection> AcceptAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _waiting.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(NetworkListener));
        }
    }

    /// <summary>Takes the server off the network; connections waiting for their accept are refused.</summary>
    public void Dispose()
    {
        _network.Unlisten(this);
        if (_waiting.Writer.TryComplete())
            while (_waiting.Reader.TryRead(out var c)) c.Dispose();
    }
}

/// <summary>
/// One end of a connection inside this process: each direction is a pipe of its own, so an end
/// can finish sending (<see cref="ShutdownWrite"/>) and still read, as TCP's can.
/// </summary>
public sealed class PipeConnection : Stream
{
    private readonly PipeReader _in;
    private readonly PipeWriter _out;

    private PipeConnection(PipeReader input, PipeWriter output, IPEndPoint local, IPEndPoint remote)
    {
        _in = input;
        _out = output;
        LocalEndPoint = local;
        RemoteEndPoint = remote;
    }

    public IPEndPoint LocalEndPoint { get; }
    /// <summary>The other end's address: for a server's connection, the connecting machine's address on the network.</summary>
    public IPEndPoint RemoteEndPoint { get; }

    internal static (PipeConnection Client, PipeConnection Server) Pair(IPEndPoint client, IPEndPoint server)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        return (new PipeConnection(toClient.Reader, toServer.Writer, client, server), new PipeConnection(toServer.Reader, toClient.Writer, server, client));
    }

    /// <summary>Finishes sending: the other end reads to the end of what was sent, then 0.</summary>
    public void ShutdownWrite() => _out.Complete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            ReadResult r;
            try
            {
                r = await _in.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
            var data = r.Buffer;
            if (!data.IsEmpty)
            {
                int n = (int)Math.Min(buffer.Length, data.Length);
                data.Slice(0, n).CopyTo(buffer.Span);
                _in.AdvanceTo(data.GetPosition(n));
                return n;
            }
            _in.AdvanceTo(data.End);
            if (r.IsCompleted || r.IsCanceled) return 0;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        var tmp = new byte[buffer.Length];
        int n = ReadAsync(tmp).AsTask().GetAwaiter().GetResult();
        tmp.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var r = await _out.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (r.IsCompleted) throw new IOException("the connection's other end is closed");
    }

    public override void Write(ReadOnlySpan<byte> buffer) => WriteAsync(buffer.ToArray()).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _out.Complete();
            _in.Complete();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
