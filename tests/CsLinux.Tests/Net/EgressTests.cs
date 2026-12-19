using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Net;
using Xunit;

namespace CsLinux.Tests.Net;

/// <summary>The rules of what leaves a machine (go-linux internal/netrule netrule_test.go).</summary>
public class NetRuleTests
{
    private static NetRules Compile(NetworkRule[] allow, NetworkRule[]? deny = null) => new(allow, deny ?? []);
    private static IPEndPoint At(string s) => IPEndPoint.Parse(s);
    private static bool AllowsName(NetRules r, string name) => r.NameVerdict(name) == Verdict.Allowed;
    private static bool AllowsAddr(NetRules r, string[] names, string addr) => r.AddrVerdict(names, At(addr)) == Verdict.Allowed;

    [Fact]
    public void ZeroAccessDeniesEverything()
    {
        var a = Compile([]);
        Assert.True(a.DeniesAll);
        Assert.False(AllowsName(a, "example.com"));
        Assert.False(AllowsAddr(a, [], "93.184.216.34:443"));
    }

    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("example.com", "EXAMPLE.com.", true)]
    [InlineData("example.com", "a.example.com", false)]
    [InlineData("example.com", "notexample.com", false)]
    [InlineData("*.example.com", "a.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "badexample.com", false)]
    [InlineData("example.*", "example.org", true)]
    [InlineData("example.*", "example.co.uk", false)]
    [InlineData("example.*", "example.", false)]
    [InlineData("*", "anything.at.all", true)]
    [InlineData("203.0.113.7", "example.com", false)]
    public void NamePatterns(string pattern, string name, bool want) => Assert.Equal(want, AllowsName(Compile([new(pattern)]), name));

    [Fact]
    public void AddressesFollowTheNamesTheyWereResolvedFor()
    {
        var a = Compile([new("example.com", 443)]);
        Assert.True(AllowsAddr(a, ["example.com"], "93.184.216.34:443"));
        Assert.False(AllowsAddr(a, [], "93.184.216.34:443"));
        Assert.False(AllowsAddr(a, ["other.test"], "93.184.216.34:443"));
        Assert.False(AllowsAddr(a, ["example.com"], "93.184.216.34:80"));
    }

    [Theory]
    [InlineData("203.0.113.9:80", true)]
    [InlineData("203.0.114.9:80", false)]
    [InlineData("198.51.100.7:53", true)]
    [InlineData("198.51.100.7:443", false)]
    [InlineData("198.51.100.8:53", false)]
    public void AddressRules(string addr, bool want) =>
        Assert.Equal(want, AllowsAddr(Compile([new("203.0.113.0/24"), new("198.51.100.7", 53)]), [], addr));

    [Fact]
    public void DenyWinsOverAllow()
    {
        var a = Compile([NetworkRule.Any()], [new("*.internal.test"), new("203.0.113.0/24"), new("mail.test", 25)]);
        Assert.False(AllowsName(a, "db.internal.test"));
        Assert.True(AllowsName(a, "mail.test"));
        Assert.True(AllowsAddr(a, [], "93.184.216.34:443"));
        Assert.False(AllowsAddr(a, [], "203.0.113.5:443"));
        Assert.False(AllowsAddr(a, ["db.internal.test"], "93.184.216.34:443"));
        Assert.False(AllowsAddr(a, ["mail.test"], "93.184.216.34:25"));
        Assert.True(AllowsAddr(a, ["mail.test"], "93.184.216.34:587"));
        // One address serves an allowed and a denied name: denied.
        Assert.False(AllowsAddr(a, ["ok.test", "x.internal.test"], "93.184.216.34:443"));
    }

    [Fact]
    public void PrivateAddressesNeedTheirOwnPermission()
    {
        var open = Compile([NetworkRule.Any()]);
        foreach (var addr in new[] { "127.0.0.1:80", "10.1.2.3:80", "192.168.1.1:80", "172.16.0.1:80", "169.254.169.254:80", "100.64.0.1:80", "0.0.0.1:80", "224.0.0.1:80" })
            Assert.False(AllowsAddr(open, [], addr), $"Any reaches {addr} without AllowPrivateIP");
        // A name that resolves to a private address does not carry the guest there either.
        Assert.False(AllowsAddr(Compile([new("example.com")]), ["example.com"], "127.0.0.1:80"));
        var inside = Compile([new("10.0.0.0/8") { AllowPrivateIP = true }]);
        Assert.True(AllowsAddr(inside, [], "10.1.2.3:80"));
        Assert.False(AllowsAddr(inside, [], "192.168.1.1:80"));
        Assert.True(NetRules.IsPrivate(IPAddress.Parse("::1")));
        Assert.True(NetRules.IsPrivate(IPAddress.Parse("fd00::1")));
        Assert.True(NetRules.IsPrivate(IPAddress.Parse("::ffff:10.0.0.1")));
        Assert.False(NetRules.IsPrivate(IPAddress.Parse("2606:4700::1111")));
    }

    /// <summary>A rule's ports are its own: go-linux's TestRulesAreImmutable (rules there are derived with Port()).</summary>
    [Fact]
    public void RulesKeepTheirPorts()
    {
        var a = Compile([new("example.com")]);
        Assert.True(AllowsAddr(a, ["example.com"], "93.184.216.34:80"));
        var b = Compile([new("example.com", 443, 8443)]);
        Assert.True(AllowsAddr(b, ["example.com"], "93.184.216.34:8443"));
        Assert.True(AllowsAddr(b, ["example.com"], "93.184.216.34:443"));
        Assert.False(AllowsAddr(b, ["example.com"], "93.184.216.34:80"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.*.example.com")]
    [InlineData("*ample.com")]
    [InlineData("*.*")]
    public void CompileRejectsWhatIsNotARule(string host) => Assert.Throws<ArgumentException>(() => new NetworkRule(host));

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void CompileRejectsWhatIsNotAPort(int port) => Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkRule("example.com", port));

    [Fact]
    public void CompileRejectsNoRule() => Assert.Throws<ArgumentNullException>(() => new NetworkRule(null!));

    /// <summary>What no rule decides is Unmatched, for the machine's Permit to decide; a deny rule's Denied is final.</summary>
    [Fact]
    public void Verdicts()
    {
        var a = Compile([new("allowed.test"), new("*.corp.test")], [new("blocked.test"), new("allowed.test", 25)]);
        Assert.Equal(Verdict.Allowed, a.NameVerdict("allowed.test"));
        Assert.Equal(Verdict.Denied, a.NameVerdict("blocked.test"));
        Assert.Equal(Verdict.Unmatched, a.NameVerdict("other.test"));
        Assert.Equal(Verdict.Allowed, a.AddrVerdict(["allowed.test"], At("93.184.216.34:443")));
        Assert.Equal(Verdict.Denied, a.AddrVerdict(["allowed.test"], At("93.184.216.34:25")));
        Assert.Equal(Verdict.Denied, a.AddrVerdict(["blocked.test"], At("93.184.216.34:443")));
        Assert.Equal(Verdict.Unmatched, a.AddrVerdict([], At("93.184.216.34:443")));
        // An allow rule's pattern matches, but a private address needs AllowPrivateIP: the rules do not decide it.
        Assert.Equal(Verdict.Unmatched, a.AddrVerdict(["db.corp.test"], At("10.0.0.5:443")));
    }
}

/// <summary>Where a machine's traffic leaves it (go-linux internal/egress egress_test.go).</summary>
public class EgressTests
{
    /// <summary>A host network the test makes up: names and their addresses, and a record of what was asked of it.</summary>
    private sealed class FakeHost
    {
        public Dictionary<string, string[]> Names = [];
        public readonly List<string> Lookups = [], Dials = [];

        public EgressBackend Backend(NetworkRule[] allow, NetworkRule[]? deny = null,
            Func<NetworkDestination, CancellationToken, ValueTask<bool>>? permit = null,
            Func<NetworkDestination, CancellationToken, ValueTask<Stream>>? connect = null) =>
            new(new NetRules(allow, deny ?? []), permit, connect)
            {
                HostLookup = (name, _) =>
                {
                    lock (Lookups) Lookups.Add(name);
                    return Names.TryGetValue(name, out var list)
                        ? Task.FromResult(list.Select(IPAddress.Parse).ToArray())
                        : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
                },
                HostDial = (network, to, _) =>
                {
                    lock (Dials) Dials.Add($"{network} {to}");
                    return Task.FromResult<INetConn>(new PipeConn());
                },
            };
    }

    private static IPEndPoint At(string s) => IPEndPoint.Parse(s);

    [Fact]
    public async Task OnlyAllowedNamesReachTheHostsResolver()
    {
        var h = new FakeHost { Names = { ["example.com"] = ["93.184.216.34"], ["secret.test"] = ["203.0.113.1"] } };
        var b = h.Backend([new("example.com")]);
        Assert.Equal([IPAddress.Parse("93.184.216.34")], await b.LookupAsync("example.com", default));
        await Assert.ThrowsAsync<NameNotFoundException>(() => b.LookupAsync("secret.test", default));
        await Assert.ThrowsAsync<NameNotFoundException>(() => b.LookupAsync("missing.example.com", default));
        Assert.Equal(["example.com"], h.Lookups);
    }

    [Fact]
    public async Task ConnectionsGoOnlyWhereAnAllowedNameResolved()
    {
        var h = new FakeHost { Names = { ["example.com"] = ["93.184.216.34"] } };
        var b = h.Backend([new("example.com", 443)]);
        // Before the guest resolved the name, the address is no one's.
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialTcpAsync(At("93.184.216.34:443"), default));
        await b.LookupAsync("example.com", default);
        (await b.DialTcpAsync(At("93.184.216.34:443"), default)).Dispose();
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialTcpAsync(At("93.184.216.34:22"), default));
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialUdpAsync(At("8.8.8.8:53"), default));
        Assert.Equal(["tcp 93.184.216.34:443"], h.Dials);
    }

    [Fact]
    public async Task ANameResolvingToAPrivateAddressIsNotFollowed()
    {
        var h = new FakeHost { Names = { ["rebind.test"] = ["127.0.0.1"], ["intranet.test"] = ["10.0.0.5"] } };
        var b = h.Backend([new("rebind.test"), new("intranet.test") { AllowPrivateIP = true }]);
        await b.LookupAsync("rebind.test", default);
        await b.LookupAsync("intranet.test", default);
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialTcpAsync(At("127.0.0.1:80"), default));
        (await b.DialTcpAsync(At("10.0.0.5:80"), default)).Dispose();
    }

    /// <summary>Permit decides what no rule does, and only that: a deny rule's refusal and an allow rule's permission never reach it.</summary>
    [Fact]
    public async Task PermitDecidesWhatNoRuleDecides()
    {
        var asked = new List<string>();
        var h = new FakeHost
        {
            Names = { ["asked.test"] = ["93.184.216.34"], ["refused.test"] = ["203.0.113.9"], ["blocked.test"] = ["198.51.100.7"], ["allowed.test"] = ["198.51.100.8"] },
        };
        var b = h.Backend([new("allowed.test")], [new("blocked.test")], (to, _) =>
        {
            lock (asked) asked.Add($"{to.Network} [{string.Join(' ', to.Names)}] {to.Address}:{to.Port}");
            return ValueTask.FromResult(to.Names.Contains("asked.test") && to.Port != 25);
        });
        foreach (var (name, found) in new[] { ("asked.test", true), ("refused.test", false), ("blocked.test", false), ("allowed.test", true) })
        {
            bool ok = true;
            try
            {
                await b.LookupAsync(name, default);
            }
            catch (NameNotFoundException)
            {
                ok = false;
            }
            Assert.True(found == ok, $"lookup of {name}: found {ok}, want {found}");
        }
        (await b.DialTcpAsync(At("93.184.216.34:443"), default)).Dispose();
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialTcpAsync(At("93.184.216.34:25"), default));
        await Assert.ThrowsAsync<DestinationDeniedException>(() => b.DialUdpAsync(At("192.0.2.1:53"), default));
        Assert.Equal([" [asked.test] :0", " [refused.test] :0", "tcp [asked.test] 93.184.216.34:443", "tcp [asked.test] 93.184.216.34:25", "udp [] 192.0.2.1:53"], asked);
    }

    /// <summary>Connect carries what is allowed, in place of the host's sockets.</summary>
    [Fact]
    public async Task ConnectCarriesAllowedConnections()
    {
        var carried = new List<string>();
        var h = new FakeHost { Names = { ["api.test"] = ["93.184.216.34"] } };
        var b = h.Backend([new("api.test")], connect: (to, _) =>
        {
            carried.Add($"{to.Network} [{string.Join(' ', to.Names)}] {to.Address}:{to.Port}");
            return ValueTask.FromResult<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("from C#")));
        });
        await b.LookupAsync("api.test", default);
        using var conn = await b.DialTcpAsync(At("93.184.216.34:80"), default);
        var buf = new byte[64];
        int n = await conn.ReadAsync(buf, default);
        Assert.Equal("from C#", Encoding.ASCII.GetString(buf, 0, n));
        Assert.Equal(["tcp [api.test] 93.184.216.34:80"], carried);
        Assert.Empty(h.Dials);
    }

    [Fact]
    public void OldestResolvedAddressIsForgottenFirst()
    {
        var b = new FakeHost().Backend([NetworkRule.Any()]);
        var first = IPAddress.Parse("198.51.100.1");
        b.RememberForTests(first, "first.test");
        for (int i = 0; i < EgressBackend.MaxResolvedForTests; i++) b.RememberForTests(new IPAddress([203, 0, (byte)(i >> 8), (byte)i]), "bulk.test");
        Assert.Equal((EgressBackend.MaxResolvedForTests, false), b.Resolved(first));
    }

    [Fact]
    public async Task HostResolverAndSockets()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var served = Task.Run(async () =>
        {
            using var c = await l.AcceptSocketAsync();
            await c.SendAsync("hi"u8.ToArray());
        });
        var b = new EgressBackend(new NetRules([new("localhost") { AllowPrivateIP = true }], []), null);
        var addrs = await b.LookupAsync("localhost", default);
        Assert.NotEmpty(addrs);
        Assert.True(IPAddress.IsLoopback(addrs[0]));
        using var conn = await b.DialTcpAsync(new IPEndPoint(addrs[0], ((IPEndPoint)l.LocalEndpoint).Port), default);
        var buf = new byte[2];
        Assert.Equal(2, await conn.ReadAsync(buf, default));
        Assert.Equal("hi", Encoding.ASCII.GetString(buf));
        await served.WaitAsync(NetTestKit.Wait);
        // A host TCP connection can be half-closed.
        conn.ShutdownWrite();
    }
}
