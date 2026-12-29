using System.Net;

namespace CsLinux;

/// <summary>
/// What a machine may reach: allow rules and deny rules. It is deny-by-default: an empty
/// config permits nothing (and the guest has no network interface), a matching deny rule
/// always wins, and what no allow rule matches is denied unless <see cref="Permit"/> says yes.
/// </summary>
/// <remarks>
/// With at least one allow rule, or a <see cref="Permit"/>, the guest gets a network interface
/// (eth0) on a virtual subnet of its own (10.0.2.15/24, gateway 10.0.2.2), with a DNS server
/// (10.0.2.3) that answers for the names the rules allow. Its TCP connections and UDP flows
/// leave through the host's sockets, each one judged by the rules; nothing comes in from
/// outside but the answers. The rules see names, addresses and ports, not what is said inside
/// a connection. A rule for a name permits the addresses the host resolved for it when the
/// guest asked, so a name cannot resolve one way when judged and another way when used.
/// </remarks>
public sealed class NetworkConfig
{
    /// <summary>The permitted destinations.</summary>
    public IList<NetworkRule> Allow { get; } = [];

    /// <summary>Destinations to block, whatever the allow rules say.</summary>
    public IList<NetworkRule> Deny { get; } = [];

    /// <summary>
    /// Decides about the destinations no rule decides: what no allow rule matches (or one matches
    /// but the address is private and the rule does not allow private addresses) and no deny rule
    /// blocks. It is asked when the guest resolves a name (<see cref="NetworkDestination.Names"/>
    /// holds the name, the address is null), where false makes the name not exist for the guest,
    /// and when it opens a TCP connection or a UDP flow, where false refuses it. Null denies them
    /// all. It may be called from several threads at once and may take its time: the guest's
    /// connection waits (a name lookup gives up after 10 s).
    /// </summary>
    public Func<NetworkDestination, CancellationToken, ValueTask<bool>>? Permit { get; set; }

    /// <summary>
    /// Makes the host's end of a TCP connection or UDP flow the rules or <see cref="Permit"/>
    /// allowed (go-linux's <c>Connect</c>): a connection of the host's network to somewhere else, or
    /// one to a server in this process. Null connects through the host's sockets to the address the
    /// guest asked for. A UDP flow's stream has to keep datagrams apart: each write sends one, each
    /// read returns one. The guest's end of sending reaches a <see cref="System.Net.Sockets.NetworkStream"/>,
    /// a <see cref="GuestConnection"/> or a <see cref="PipeConnection"/> as a half-close; other streams
    /// only see the connection's end. Throwing (or returning null) refuses the guest's connection.
    /// It may be called from several threads at once; the guest's connection waits, 30 s at most.
    /// </summary>
    public Func<NetworkDestination, CancellationToken, ValueTask<Stream>>? Connect { get; set; }

    /// <summary>
    /// An HTTP proxy that every TCP connection of the guest goes through (with CONNECT), for a
    /// host whose network is reached only through one, such as http://proxy.example:3128 (with
    /// user:password@ for Basic authentication). The proxy resolves the names: a name the rules
    /// allow resolves for the guest to a placeholder address of its own in 198.18.0.0/15, and a
    /// connection to it asks the proxy for the name. The rules still judge every name and
    /// connection. UDP flows are refused (the guest's DNS is answered by the machine itself).
    /// <see cref="Connect"/>, when set, makes the connections instead.
    /// </summary>
    public Uri? Proxy { get; set; }

    /// <summary>
    /// A network of machines to join: its machines reach each other by their <see cref="Name"/>s
    /// (and <see cref="Aliases"/>), on every TCP port, whatever the rules say of the outside.
    /// </summary>
    public MachineNetwork? Join { get; set; }

    /// <summary>The machine's name on <see cref="Join"/>: letters, digits, '-', '_' and '.', starting with a letter or a digit.</summary>
    public string? Name { get; set; }

    /// <summary>More names the machine resolves by on <see cref="Join"/>, as docker's network aliases (several machines may share one).</summary>
    public IList<string> Aliases { get; } = [];

    /// <summary>
    /// The machine joins <see cref="Join"/> taken off it, as a docker container that has not
    /// started yet: <see cref="MachineNetwork.Connect"/> puts it on.
    /// </summary>
    public bool Disconnected { get; set; }

    /// <summary>The host's resolver and sockets in place of the real ones (tests: go-linux's NewOnNetwork).</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>>? HostLookup { get; set; }
    internal Func<string, IPEndPoint, CancellationToken, Task<Net.INetConn>>? HostDial { get; set; }

    /// <summary>Tests: every DHCP reply has the UDP checksum 0 (<see cref="Net.NetStack.ZeroDhcpSums"/>).</summary>
    internal bool ZeroDhcpSums { get; set; }

    /// <summary>Whether the guest gets a network interface at all.</summary>
    internal bool Enabled => Allow.Count > 0 || Permit != null || Join != null;
}

/// <summary>
/// A destination pattern: "*" (any host), a name ("example.com"), a name with a wildcard first
/// or last label ("*.example.com", "example.*"), an address or a prefix ("10.1.2.0/24"),
/// optionally narrowed to ports.
/// </summary>
public sealed class NetworkRule
{
    public NetworkRule(string host, params int[] ports)
    {
        ArgumentNullException.ThrowIfNull(host);
        Net.NetRules.Validate(host);
        foreach (int p in ports)
            if (p is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(ports), $"rule for '{host}': {p} is not a port");
        Host = host;
        Ports = [.. ports];
    }

    /// <summary>Every host (on the given ports, or all).</summary>
    public static NetworkRule Any(params int[] ports) => new("*", ports);

    public string Host { get; }
    /// <summary>The ports the rule covers; empty for all.</summary>
    public IReadOnlyList<int> Ports { get; }

    /// <summary>
    /// For an allow rule: also allow private, loopback, link-local and other internal addresses,
    /// which an allow rule otherwise does not cover even when its pattern matches them.
    /// </summary>
    public bool AllowPrivateIP { get; init; }

    public override string ToString() => Ports.Count == 0 ? Host : $"{Host}:{string.Join(',', Ports)}";
}

/// <summary>A destination the guest wants to reach, as <see cref="NetworkConfig.Permit"/> is asked about it.</summary>
/// <param name="Network">"tcp" or "udp"; empty for a name lookup.</param>
/// <param name="Names">The names the guest resolved to the address (or the name it looks up).</param>
/// <param name="Address">The address; null for a name lookup.</param>
/// <param name="Port">The port; 0 for a name lookup.</param>
public sealed record NetworkDestination(string Network, IReadOnlyList<string> Names, IPAddress? Address, int Port);
