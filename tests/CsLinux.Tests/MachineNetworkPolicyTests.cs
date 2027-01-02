using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Net;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's network_test.go: what a machine's network config lets the guest reach, and
/// networks of machines. Its "world" is here too: names with public addresses whose services
/// really run on the host's loopback, so that the tests need no network; the rules judge the
/// names and the public addresses.
/// </summary>
public sealed class MachineNetworkPolicyTests : IDisposable
{
    private static readonly Dictionary<string, string> WorldNames = new()
    {
        ["service.test"] = "93.184.216.34",
        ["intranet.test"] = "10.20.30.40",
    };

    private static readonly IPNetwork Range = IPNetwork.Parse("198.18.0.0/15");
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private T Keep<T>(T d) where T : IDisposable
    {
        _open.Add(d);
        return d;
    }

    private Machine Boot(MachineConfig config)
    {
        config.ExecTimeout ??= TimeSpan.FromMinutes(2);
        var vm = Keep(new Machine(config));
        _ = vm.RunAsync();
        return vm;
    }

    /// <summary>A machine on the world: its host resolver knows <see cref="WorldNames"/>, and its host sockets connect to the loopback at the port asked for.</summary>
    private Machine BootOnWorld(Action<NetworkConfig> network, bool template = true)
    {
        var config = new MachineConfig { MemoryBytes = 128UL << 20, BootTemplate = template };
        network(config.Network);
        config.Network.HostLookup = (name, _) => WorldNames.TryGetValue(name, out var a)
            ? Task.FromResult(new[] { IPAddress.Parse(a) })
            : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
        config.Network.HostDial = async (net, to, ct) =>
        {
            var s = net == "tcp" ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, to.Port), ct);
            return new SocketConn(s);
        };
        return Boot(config);
    }

    /// <summary>
    /// The guest's DHCP client takes replies whose UDP checksum is 0, which one transaction ID in
    /// 65536 gets (sent as 0xffff, they left the guest without a network).
    /// </summary>
    [Fact]
    public async Task GuestTakesADhcpReplyWhoseChecksumIsZero()
    {
        var vm = BootOnWorld(n =>
        {
            n.Allow.Add(NetworkRule.Any());
            n.ZeroDhcpSums = true;
        }, template: false); // a template has its address already
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", "/usr/lib/kw/net wait && ip -4 addr show eth0") { User = "root" }, Deadline());
        Assert.True(r.ExitCode == 0, r.Stderr + r.Stdout);
        Assert.Contains("10.0.2.15", r.Stdout);
    }

    /// <summary>Serves body to every HTTP request of a new server on the host's loopback; its port.</summary>
    private int ServeHttp(string body)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _open.Add(new Stopper(l.Stop));
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try
                {
                    c = await l.AcceptTcpClientAsync();
                }
                catch
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var req = new StringBuilder();
                        var buf = new byte[1024];
                        while (!req.ToString().Contains("\r\n\r\n"))
                        {
                            int n = await s.ReadAsync(buf);
                            if (n == 0) return;
                            req.Append(Encoding.ASCII.GetString(buf, 0, n));
                        }
                        string host = req.ToString().Split("\r\n").FirstOrDefault(h => h.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?[5..].Trim() ?? "";
                        var text = body.Replace("{host}", host);
                        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.0 200 OK\r\nContent-Length: {text.Length}\r\n\r\n{text}"));
                    }
                });
            }
        });
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class Stopper(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }

    private static async Task<string> Sh(Machine vm, string script)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script), Deadline());
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>Runs a script that the config must stop, and fails the test if it succeeds or prints <paramref name="leak"/>.</summary>
    private static async Task Fails(Machine vm, string script, string leak)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script), Deadline());
        Assert.False(r.ExitCode == 0 || r.Stdout.Contains(leak), $"{script}: got through the network config: {r}");
    }

    private static string Fetch(string host, int port) => $"wget -T 5 -qO- http://{host}:{port}/";

    /// <summary>Serves on a guest port: each connection's first line comes back as "guest heard: line".</summary>
    private static async Task ServeInGuest(Machine vm, int port)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", $"""
            nc -lk -p {port} -e sh -c 'read line; echo "guest heard: $line"' >/dev/null 2>&1 &
            while ! nc -z 127.0.0.1 {port} 2>/dev/null; do sleep 0.05; done
            """) { User = "root" }, Deadline());
        Assert.Equal(0, r.ExitCode);
    }

    /// <summary>Permit decides what no rule decides, and Connect carries the connection to a server of this process.</summary>
    [Fact]
    public async Task PermitAndConnectReachAServerInThisProcess()
    {
        int port = ServeHttp("in-process {host}");
        var asked = new ConcurrentQueue<string>();
        var vm = BootOnWorld(n =>
        {
            n.Deny.Add(new NetworkRule("intranet.test"));
            n.Permit = (to, _) =>
            {
                asked.Enqueue($"{to.Network} [{string.Join(' ', to.Names)}] {to.Port}");
                return ValueTask.FromResult(to.Names.Contains("service.test"));
            };
            n.Connect = async (to, ct) =>
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port, ct);
                return c.GetStream();
            };
        });
        Assert.Equal("in-process service.test", await Sh(vm, "wget -T 5 -qO- http://service.test/"));
        // A deny rule wins, and Permit is not asked.
        await Fails(vm, "wget -T 5 -qO- http://intranet.test/", "in-process");
        Assert.DoesNotContain(asked, a => a.Contains("intranet"));
        Assert.Contains("tcp [service.test] 80", asked);
    }

    [Fact]
    public async Task MachineHasNoNetworkByDefault()
    {
        var vm = Boot(new MachineConfig());
        Assert.Equal("lo\n", await Sh(vm, "ls /sys/class/net"));
    }

    [Fact]
    public async Task ANameAndAPort()
    {
        int allowed = ServeHttp("allowed\n"), other = ServeHttp("other\n");
        var vm = BootOnWorld(n => n.Allow.Add(new NetworkRule("service.test", allowed)));
        Assert.Equal("allowed\n", await Sh(vm, Fetch("service.test", allowed)));
        await Fails(vm, Fetch("service.test", other), "other");
        // A name outside the rules does not resolve, and its address is not reachable by number either.
        await Fails(vm, Fetch("intranet.test", allowed), "allowed");
        await Fails(vm, Fetch("10.20.30.40", allowed), "allowed");
        await Fails(vm, Fetch("93.184.216.35", allowed), "allowed");
    }

    [Fact]
    public async Task AnAddressTheGuestDidNotResolve()
    {
        int allowed = ServeHttp("allowed\n");
        var vm = BootOnWorld(n => n.Allow.Add(new NetworkRule("service.test")));
        // The name's address, before the guest asked for the name.
        await Fails(vm, Fetch("93.184.216.34", allowed), "allowed");
        await Sh(vm, Fetch("service.test", allowed));
        Assert.Equal("allowed\n", await Sh(vm, Fetch("93.184.216.34", allowed)));
    }

    [Fact]
    public async Task APrivateAddress()
    {
        int allowed = ServeHttp("allowed\n");
        var vm = BootOnWorld(n => n.Allow.Add(NetworkRule.Any()));
        Assert.Equal("allowed\n", await Sh(vm, Fetch("service.test", allowed)));
        await Fails(vm, Fetch("intranet.test", allowed), "allowed");
        var @private = BootOnWorld(n => n.Allow.Add(new NetworkRule("intranet.test") { AllowPrivateIP = true }));
        Assert.Equal("allowed\n", await Sh(@private, Fetch("intranet.test", allowed)));
    }

    [Fact]
    public async Task ADenyRuleOverAnAllowRule()
    {
        int allowed = ServeHttp("allowed\n"), other = ServeHttp("other\n");
        var vm = BootOnWorld(n =>
        {
            n.Allow.Add(NetworkRule.Any());
            n.Deny.Add(new NetworkRule("service.test", other));
        });
        Assert.Equal("allowed\n", await Sh(vm, Fetch("service.test", allowed)));
        await Fails(vm, Fetch("service.test", other), "other");
    }

    [Fact]
    public void InvalidNetworkConfigIsRefusedBeforeBoot()
    {
        var e = Record.Exception(() =>
        {
            var c = new MachineConfig();
            c.Network.Allow.Add(new NetworkRule("a.*.example.com"));
            new Machine(c).Dispose();
        });
        Assert.IsAssignableFrom<ArgumentException>(e);
    }

    [Fact]
    public async Task MachinesOfANetworkReachEachOtherByName()
    {
        var network = new MachineNetwork();
        Machine On(string name) => Boot(new MachineConfig { Network = { Join = network, Name = name } });
        Machine db = On("db"), app = On("app");
        await ServeInGuest(db, 7000);
        await ServeInGuest(app, 7000);
        async Task<string> Ask(Machine vm, string host) => (await vm.ExecAsync(new GuestCommand("sh", "-c", $"echo from $(hostname) | nc -w 30 {host} 7000"), Deadline())).Stdout;
        // Each finds the other by its name, itself by its own, and names in any case.
        Assert.Equal("guest heard: from app\n", await Ask(app, "db"));
        Assert.Equal("guest heard: from db\n", await Ask(db, "app"));
        Assert.Equal("guest heard: from app\n", await Ask(app, "app"));
        Assert.Equal("guest heard: from app\n", await Ask(app, "DB"));
        // A port nobody listens on is refused, a name that is no machine's does not resolve, and the network leads nowhere else.
        await Fails(app, "echo x | nc -w 5 db 7001", "heard");
        await Fails(app, "echo x | nc -w 5 other 7000", "heard");
        await Fails(app, "echo x | nc -w 5 93.184.216.34 80", "heard");
        // A machine that is not on the network does not find its machines.
        await Fails(Boot(new MachineConfig()), "echo x | nc -w 5 db 7000", "heard");
        // A machine that has ended has left: its name is free again.
        db.Dispose();
        await Fails(app, "echo x | nc -w 5 db 7000", "heard");
        var again = On("db");
        await ServeInGuest(again, 7000);
        Assert.Equal("guest heard: from app\n", await Ask(app, "db"));
    }

    /// <summary>
    /// A machine's aliases are names it is found by too, as a docker container's network aliases
    /// are: several machines may share one, which resolves to the address of each, and a member's
    /// own name comes before an alias.
    /// </summary>
    [Fact]
    public async Task AliasesNameMachinesOfANetwork()
    {
        var network = new MachineNetwork();
        Machine On(string name, params string[] aliases)
        {
            var c = new MachineConfig { Network = { Join = network, Name = name } };
            foreach (var a in aliases) c.Network.Aliases.Add(a);
            return Boot(c);
        }
        Machine first = On("web-1", "web", "my_web.local"), second = On("web-2", "web", "app"), app = On("app");
        await ServeInGuest(first, 7000);
        async Task<string[]> Lookup(string name)
            => (await Sh(app, $"busybox nslookup {name} | busybox awk '/^Address/ && !/:53$/ {{print $NF}}' | busybox sort")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] one = await Lookup("web-1"), two = await Lookup("web-2");
        Assert.True(one.Length == 1 && two.Length == 1, $"the machines' own names: {string.Join(',', one)}; {string.Join(',', two)}");
        string[] both = [.. one.Concat(two).Order(StringComparer.Ordinal)];
        Assert.Equal(both, await Lookup("web"));
        Assert.Equal(one, await Lookup("MY_WEB.local"));
        var appIs = await Lookup("app");
        Assert.True(appIs.Length == 1 && appIs[0] != two[0], $"a name that is a machine's and another's alias: {string.Join(',', appIs)}");
        // A connection by an alias arrives, from a machine and from this process.
        Assert.Equal("guest heard: hi\n", await Sh(app, "echo hi | nc -w 30 my_web.local 7000"));
        await (await network.DialAsync("my_web.local:7000", Deadline())).DisposeAsync();
        // A machine taken off the network is found by none of its names, and is reached at its address no more, until it is put back.
        network.Disconnect(first);
        Assert.Equal(two, await Lookup("web"));
        Assert.Empty(await Lookup("web-1"));
        Assert.Equal("", (await app.ExecAsync(new GuestCommand("sh", "-c", $"echo hi | nc -w 5 {one[0]} 7000"), Deadline())).Stdout);
        network.Connect(first);
        Assert.Equal(one, await Lookup("web-1"));
        Assert.Throws<InvalidOperationException>(() => network.Disconnect(Boot(new MachineConfig())));
        // A machine that joins disconnected is found by none of its names from its start, until Connect.
        var laterConfig = new MachineConfig { Network = { Join = network, Name = "later", Aliases = { "web" }, Disconnected = true } };
        var later = Boot(laterConfig);
        await Sh(later, "true");
        Assert.Empty(await Lookup("later"));
        Assert.Equal(2, (await Lookup("web")).Length);
        network.Connect(later);
        Assert.Equal(3, (await Lookup("web")).Length);
        later.Dispose();
        // The alias leaves with each machine that has it.
        first.Dispose();
        Assert.Equal(two, await Lookup("web"));
        second.Dispose();
        Assert.Empty(await Lookup("web"));
    }

    /// <summary>A machine's name has what docker's container names have: compose names a project's containers after its directory, "_" and all.</summary>
    [Theory]
    [InlineData("my_app-db-1")]
    [InlineData("db.local")]
    public async Task NamesOfANetworkAreDockers(string name)
    {
        var vm = Boot(new MachineConfig { Network = { Join = new MachineNetwork(), Name = name } });
        Assert.Equal(name + "\nfound\n", await Sh(vm, $"hostname; busybox nslookup {name} > /dev/null && echo found"));
    }

    /// <summary>A server of this process is a member of a network, as docker compose's services are: the machines find it by its name, and this process finds the machines by theirs.</summary>
    [Fact]
    public async Task ServersOfTheProcessOnANetwork()
    {
        var network = new MachineNetwork();
        var api = network.Listen("api:8080");
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                PipeConnection c;
                try
                {
                    c = await api.AcceptAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                await using (c)
                {
                    var buf = new byte[4096];
                    var req = new StringBuilder();
                    while (!req.ToString().Contains("\r\n\r\n"))
                    {
                        int n = await c.ReadAsync(buf);
                        if (n == 0) break;
                        req.Append(Encoding.ASCII.GetString(buf, 0, n));
                    }
                    string text = "api answers " + c.RemoteEndPoint.Address;
                    await c.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.0 200 OK\r\nContent-Length: {text.Length}\r\n\r\n{text}"));
                }
            }
        });
        var app = Boot(new MachineConfig { Network = { Join = network, Name = "app" } });
        string got = await Sh(app, "wget -T 30 -qO- http://api:8080/");
        Assert.True(got.StartsWith("api answers ", StringComparison.Ordinal) && Range.Contains(IPAddress.Parse(got[12..])), $"the guest got {got}");
        // Another port of the name is refused, and a machine cannot take the name, nor the server a machine's.
        await Fails(app, "wget -T 5 -qO- http://api:8081/", "api answers");
        Assert.ThrowsAny<ArgumentException>(() => new Machine(new MachineConfig { Network = { Join = network, Name = "api" } }).Dispose());
        Assert.ThrowsAny<ArgumentException>(() => network.Listen("app:9000"));

        // This process reaches the machine by its name.
        await ServeInGuest(app, 7000);
        await using (var conn = await network.DialAsync("app:7000", Deadline()))
        {
            await conn.WriteAsync("from the process\n"u8.ToArray());
            Assert.Equal("guest heard: from the process\n", await new StreamReader(conn).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        }

        // The name leaves with its last listener, which ends the serving.
        api.Dispose();
        await serving.WaitAsync(TimeSpan.FromMinutes(1));
        await Fails(app, "wget -T 30 -qO- http://api:8080/", "api answers");
    }

    /// <summary>A connection to a server of the process carries TCP's half-close: the server reads to the end of what was sent, and still answers.</summary>
    [Fact]
    public async Task ServerOfTheProcessSeesTheEndOfARequest()
    {
        var network = new MachineNetwork();
        using var l = network.Listen("upper:7");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                PipeConnection c;
                try
                {
                    c = await l.AcceptAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    await using (c)
                    {
                        string input = await new StreamReader(c, leaveOpen: true).ReadToEndAsync();
                        await c.WriteAsync(Encoding.UTF8.GetBytes(input.ToUpperInvariant()));
                    }
                });
            }
        });
        var app = Boot(new MachineConfig { Network = { Join = network, Name = "app" } });
        // From a machine: nc sends its input, finishes sending, and reads.
        Assert.Equal("WHOLE REQUEST", await Sh(app, "printf 'whole request' | nc upper 7"));
        // From this process.
        await using var conn = Assert.IsType<PipeConnection>(await network.DialAsync("upper:7", Deadline()));
        await conn.WriteAsync("from cs"u8.ToArray());
        conn.ShutdownWrite();
        Assert.Equal("FROM CS", await new StreamReader(conn).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void NetworkNamesAreValidatedBeforeBoot()
    {
        var network = new MachineNetwork();
        Keep(new Machine(new MachineConfig { Network = { Join = network, Name = "taken" } }));
        foreach (var (what, configure) in new (string, Action<NetworkConfig>)[]
        {
            ("a name that is taken", n => { n.Join = network; n.Name = "Taken"; }),
            ("no name", n => n.Join = network),
            ("a name with a space", n => { n.Join = network; n.Name = "a b"; }),
            ("a name that is long", n => { n.Join = network; n.Name = new string('a', 64); }),
            ("a name that starts odd", n => { n.Join = network; n.Name = "-a"; }),
            ("a name without network", n => n.Name = "lonely"),
            ("an alias with a space", n => { n.Join = network; n.Name = "spaced"; n.Aliases.Add("a b"); }),
            ("an alias that is empty", n => { n.Join = network; n.Name = "empty"; n.Aliases.Add(""); }),
            ("aliases without network", n => n.Aliases.Add("lonely")),
            ("disconnected from no network", n => n.Disconnected = true),
        })
        {
            var e = Record.Exception(() =>
            {
                var c = new MachineConfig();
                configure(c.Network);
                new Machine(c).Dispose();
            });
            Assert.True(e is ArgumentException, $"{what}: {e?.GetType().Name ?? "booted"}");
        }
    }
}
