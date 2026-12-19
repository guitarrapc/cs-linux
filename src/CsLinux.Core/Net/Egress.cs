using System.Net;
using System.Net.Sockets;

namespace CsLinux.Net;

/// <summary>A verdict of the rules: none matched, an allow rule did, or a deny rule did.</summary>
internal enum Verdict { Unmatched, Allowed, Denied }

/// <summary>The compiled allow and deny rules of a machine (a port of go-linux's internal/netrule).</summary>
internal sealed class NetRules
{
    private sealed record Pattern(bool Any, IPNetwork? Prefix, string? Name, string? Suffix, string? Stem)
    {
        public bool MatchesName(string name) =>
            Any
            || (Suffix != null && name.EndsWith(Suffix, StringComparison.Ordinal) && name.Length > Suffix.Length)
            || (Stem != null && name.StartsWith(Stem, StringComparison.Ordinal) && name.Length > Stem.Length && name.IndexOf('.', Stem.Length) < 0)
            || (Name != null && Name == name);

        public bool MatchesAddr(IPAddress a) => Any || (Prefix is { } p && p.Contains(a));

        public bool Matches(IReadOnlyList<string> names, IPAddress a) => MatchesAddr(a) || names.Any(MatchesName);
    }

    private sealed record Rule(Pattern Pattern, int[] Ports, bool AllowPrivateIP)
    {
        public bool MatchesPort(int port) => Ports.Length == 0 || Ports.Contains(port);
    }

    private readonly List<Rule> _allow = [], _deny = [];

    public NetRules(IEnumerable<NetworkRule> allow, IEnumerable<NetworkRule> deny)
    {
        foreach (var r in allow) _allow.Add(new Rule(Parse(r.Host), [.. r.Ports], r.AllowPrivateIP));
        foreach (var r in deny) _deny.Add(new Rule(Parse(r.Host), [.. r.Ports], false));
    }

    public bool DeniesAll => _allow.Count == 0;

    internal static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>A host pattern: *, an address, a prefix (CIDR), a name, *.suffix or stem.*.</summary>
    internal static void Validate(string host) => Parse(host);

    private static Pattern Parse(string host)
    {
        string h = Normalize(host);
        if (h.Length == 0) throw new ArgumentException("empty host pattern");
        if (h == "*") return new Pattern(true, null, null, null, null);
        if (h.Contains('/') && IPNetwork.TryParse(h, out var prefix))
            return new Pattern(false, new IPNetwork(Mask(prefix.BaseAddress, prefix.PrefixLength), prefix.PrefixLength), null, null, null);
        if (IPAddress.TryParse(h, out var addr))
            return new Pattern(false, new IPNetwork(addr, addr.AddressFamily == AddressFamily.InterNetwork ? 32 : 128), null, null, null);
        string rest = h;
        Pattern p;
        if (h.StartsWith("*.", StringComparison.Ordinal))
        {
            rest = h[2..];
            p = new Pattern(false, null, null, "." + rest, null);
        }
        else if (h.EndsWith(".*", StringComparison.Ordinal))
        {
            rest = h[..^2];
            p = new Pattern(false, null, null, null, rest + ".");
        }
        else
        {
            p = new Pattern(false, null, h, null, null);
        }
        if (rest.Length == 0 || rest.AsSpan().IndexOfAny("*/ ") >= 0)
            throw new ArgumentException($"host pattern '{host}': a wildcard is a whole first or last label");
        return p;
    }

    private static IPAddress Mask(IPAddress a, int bits)
    {
        var b = a.GetAddressBytes();
        for (int i = 0; i < b.Length; i++)
        {
            int keep = Math.Clamp(bits - i * 8, 0, 8);
            b[i] &= (byte)(0xff00 >> keep);
        }
        return new IPAddress(b);
    }

    public Verdict NameVerdict(string name)
    {
        name = Normalize(name);
        if (_deny.Any(r => r.Ports.Length == 0 && r.Pattern.MatchesName(name))) return Verdict.Denied;
        return _allow.Any(r => r.Pattern.MatchesName(name)) ? Verdict.Allowed : Verdict.Unmatched;
    }

    public Verdict AddrVerdict(IReadOnlyList<string> names, IPEndPoint to)
    {
        var ip = to.Address.IsIPv4MappedToIPv6 ? to.Address.MapToIPv4() : to.Address;
        names = [.. names.Select(Normalize)];
        if (_deny.Any(r => r.MatchesPort(to.Port) && r.Pattern.Matches(names, ip))) return Verdict.Denied;
        bool priv = IsPrivate(ip);
        return _allow.Any(r => r.MatchesPort(to.Port) && r.Pattern.Matches(names, ip) && (!priv || r.AllowPrivateIP))
            ? Verdict.Allowed
            : Verdict.Unmatched;
    }

    private static readonly IPNetwork[] s_private =
    [
        IPNetwork.Parse("0.0.0.0/8"),       // "this host"
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),   // carrier-grade NAT, internal in many clouds
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),  // link-local
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),    // IETF protocol assignments
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("224.0.0.0/3"),     // multicast, reserved and broadcast
    ];

    /// <summary>An address of a private, loopback, link-local or otherwise internal network.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6) return IsPrivate(ip.MapToIPv4());
            var b = ip.GetAddressBytes();
            return IPAddress.IPv6Loopback.Equals(ip) || IPAddress.IPv6Any.Equals(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal
                || ip.IsIPv6Multicast || (b[0] & 0xfe) == 0xfc; // unique local
        }
        return s_private.Any(p => p.Contains(ip));
    }
}

/// <summary>
/// Where a machine's traffic leaves it: resolves names and makes connections on the host, each
/// only as the machine's rules (or its Permit) allow (a port of go-linux's internal/egress).
/// </summary>
/// <remarks>
/// A rule for a name permits addresses, not names: the guest is given the addresses the host
/// resolved for a name it may ask for, and its connections go to exactly those addresses, so a
/// name cannot resolve one way when it is judged and another way when it is used.
/// </remarks>
internal sealed class EgressBackend(NetRules rules, Func<NetworkDestination, CancellationToken, ValueTask<bool>>? permit,
    Func<NetworkDestination, CancellationToken, ValueTask<Stream>>? connect = null, Uri? proxy = null) : INetBackend
{
    /// <summary>Placeholder addresses for names the proxy resolves: 198.18.0.0/15 (benchmarking, never routed).</summary>
    private const uint PlaceholderBase = 0xc6120000, PlaceholderCount = 1 << 17;
    private readonly Dictionary<string, IPAddress> _placeholders = [];
    private uint _nextPlaceholder = 1;

    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Addresses whose names are remembered; the one resolved longest ago is forgotten first.</summary>
    private const int MaxResolved = 4096;
    private const int MaxNamesPerAddr = 16;

    private readonly object _mu = new();
    private readonly Dictionary<IPAddress, List<string>> _resolved = [];
    private readonly Queue<IPAddress> _order = new();

    /// <summary>The host's resolver and sockets in place of the real ones (tests: go-linux's egress.NewWith).</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>>? HostLookup { get; init; }
    internal Func<string, IPEndPoint, CancellationToken, Task<INetConn>>? HostDial { get; init; }

    internal const int MaxResolvedForTests = MaxResolved;

    internal (int Count, bool Knows) Resolved(IPAddress a)
    {
        lock (_mu) return (_resolved.Count, _resolved.ContainsKey(a));
    }

    internal void RememberForTests(IPAddress a, string name)
    {
        lock (_mu) Remember(a, name);
    }

    public async Task<IPAddress[]> LookupAsync(string name, CancellationToken ct)
    {
        switch (rules.NameVerdict(name))
        {
            case Verdict.Denied:
                throw new NameNotFoundException();
            case Verdict.Unmatched:
                if (permit == null || !await permit(new NetworkDestination("", [name], null, 0), ct).ConfigureAwait(false))
                    throw new NameNotFoundException();
                break;
        }
        if (proxy is not null) return [Placeholder(NetRules.Normalize(name))];
        IPAddress[] addrs;
        try
        {
            addrs = HostLookup is { } lookup
                ? await lookup(name, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new NameNotFoundException();
        }
        var v4 = addrs.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        lock (_mu)
        {
            foreach (var a in v4) Remember(a, name);
        }
        return v4;
    }

    /// <summary>The placeholder address of a name the proxy resolves; the oldest is reused once all are taken.</summary>
    private IPAddress Placeholder(string name)
    {
        lock (_mu)
        {
            if (_placeholders.TryGetValue(name, out var a)) return a;
            uint n = _nextPlaceholder++ % PlaceholderCount;
            if (n == 0) n = _nextPlaceholder++ % PlaceholderCount;
            a = new IPAddress(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(PlaceholderBase + n));
            // A reused address forgets its old name.
            if (_resolved.TryGetValue(a, out var old))
            {
                foreach (var o in old) _placeholders.Remove(o);
                old.Clear();
            }
            _placeholders[name] = a;
            Remember(a, name);
            return a;
        }
    }

    /// <summary>A TCP connection to <paramref name="host"/>:<paramref name="port"/> through the proxy (HTTP CONNECT).</summary>
    private static async Task<Stream> ProxyConnectAsync(Uri proxy, string host, int port, CancellationToken ct)
    {
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await s.ConnectAsync(proxy.IdnHost, proxy.Port > 0 ? proxy.Port : 80, ct).ConfigureAwait(false);
            var stream = new NetworkStream(s, ownsSocket: true);
            string target = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
            var req = new System.Text.StringBuilder($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n");
            if (proxy.UserInfo.Length > 0)
                req.Append("Proxy-Authorization: Basic ").Append(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(proxy.UserInfo)))).Append("\r\n");
            req.Append("\r\n");
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(req.ToString()), ct).ConfigureAwait(false);
            // The answer's head, a byte at a time: what follows it is the tunnel's.
            var head = new List<byte>();
            var one = new byte[1];
            while (head.Count < 8192)
            {
                if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0) throw new DestinationDeniedException();
                head.Add(one[0]);
                int n = head.Count;
                if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n') break;
            }
            string status = System.Text.Encoding.ASCII.GetString([.. head]).Split("\r\n")[0];
            var parts = status.Split(' ');
            if (parts.Length < 2 || parts[1].Length != 3 || parts[1][0] != '2') throw new DestinationDeniedException();
            return stream;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>Records that the guest was given an address for a name. _mu is held.</summary>
    private void Remember(IPAddress addr, string name)
    {
        if (!_resolved.TryGetValue(addr, out var names))
        {
            if (_order.Count >= MaxResolved) _resolved.Remove(_order.Dequeue());
            _order.Enqueue(addr);
            _resolved[addr] = names = [];
        }
        if (names.Contains(name)) return;
        if (names.Count >= MaxNamesPerAddr) names.RemoveAt(0);
        names.Add(name);
    }

    private async Task<INetConn> OpenAsync(string network, IPEndPoint to, CancellationToken ct)
    {
        string[] names;
        lock (_mu) names = _resolved.TryGetValue(to.Address, out var n) ? [.. n] : [];
        switch (rules.AddrVerdict(names, to))
        {
            case Verdict.Denied:
                throw new DestinationDeniedException();
            case Verdict.Unmatched:
                if (permit == null || !await permit(new NetworkDestination(network, names, to.Address, to.Port), ct).ConfigureAwait(false))
                    throw new DestinationDeniedException();
                break;
        }
        if (connect is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DialTimeout);
            var stream = await connect(new NetworkDestination(network, names, to.Address, to.Port), timeout.Token).ConfigureAwait(false)
                ?? throw new DestinationDeniedException();
            return new StreamConn(stream);
        }
        if (proxy is not null)
        {
            if (network != "tcp") throw new DestinationDeniedException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DialTimeout);
            bool placeholder = (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(to.Address.GetAddressBytes()) & 0xfffe0000) == PlaceholderBase;
            if (placeholder && names.Length == 0) throw new DestinationDeniedException();
            return new StreamConn(await ProxyConnectAsync(proxy, placeholder ? names[^1] : to.Address.ToString(), to.Port, timeout.Token).ConfigureAwait(false));
        }
        if (HostDial is { } dial) return await dial(network, to, ct).ConfigureAwait(false);
        var s = network == "tcp"
            ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            : new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DialTimeout);
            await s.ConnectAsync(to, timeout.Token).ConfigureAwait(false);
            return new SocketConn(s);
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    public Task<INetConn> DialTcpAsync(IPEndPoint to, CancellationToken ct) => OpenAsync("tcp", to, ct);

    public Task<INetConn> DialUdpAsync(IPEndPoint to, CancellationToken ct) => OpenAsync("udp", to, ct);
}

/// <summary>A connected host socket as the stack's backend end.</summary>
internal sealed class SocketConn(Socket s) : INetConn
{
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => s.ReceiveAsync(buffer, SocketFlags.None, ct);

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (s.SocketType == SocketType.Dgram)
        {
            await s.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
            return;
        }
        while (!data.IsEmpty)
        {
            int n = await s.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
            data = data[n..];
        }
    }

    public void ShutdownWrite() => s.Shutdown(SocketShutdown.Send);

    public void Dispose() => s.Dispose();
}

/// <summary>
/// A connection made by a stream of both ways (a guest's, one inside this process, or one a
/// <see cref="NetworkConfig.Connect"/> made) as the stack's backend end.
/// </summary>
internal sealed class StreamConn(Stream s) : INetConn
{
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => s.ReadAsync(buffer, ct);
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => s.WriteAsync(data, ct);

    /// <summary>Passes the guest's end of sending on, where the stream has a way to; otherwise its sending goes on.</summary>
    public void ShutdownWrite()
    {
        switch (s)
        {
            case GuestConnection g: g.ShutdownWrite(); break;
            case PipeConnection p: p.ShutdownWrite(); break;
            case NetworkStream n: n.Socket.Shutdown(SocketShutdown.Send); break;
        }
    }

    public void Dispose() => s.Dispose();
}
