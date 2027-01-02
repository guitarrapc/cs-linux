using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Net;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's snapshot_test.go: snapshots of running machines and the machines restored from them.</summary>
public sealed class SnapshotRestoreTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-restore-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private Machine Boot(MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        c.ExecTimeout ??= TimeSpan.FromMinutes(2);
        var vm = new Machine(c);
        _open.Add(vm);
        _ = vm.RunAsync();
        return vm;
    }

    private Machine Restore(MachineSnapshot snapshot, MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        c.ExecTimeout ??= TimeSpan.FromMinutes(2);
        var vm = Machine.Restore(snapshot, c);
        _open.Add(vm);
        _ = vm.RunAsync();
        return vm;
    }

    /// <summary>
    /// A snapshot of the machine. The kernel refuses one while a kernel thread waits for longer than two seconds
    /// (about 1 in 500 with directories mounted), and the machine runs on: it is asked again, as the CLI does.
    /// </summary>
    private static async Task<MachineSnapshot> Snap(Machine vm)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await vm.SnapshotAsync(Deadline());
            }
            catch (SnapshotBlockedException) when (attempt < 3)
            {
            }
        }
    }

    /// <summary>Runs a script as root and returns what it printed.</summary>
    private static async Task<string> Output(Machine vm, string script)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script) { User = "root" }, Deadline());
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task SnapshotTakenRightAfterNewWaitsForTheGuest()
    {
        var vm = Boot();
        Assert.Equal("up\n", await Output(Restore(await Snap(vm)), "echo up"));
    }

    [Fact]
    public async Task RestoredMachinesStartFromTheSnapshotAndDiverge()
    {
        var vm = Boot();
        await Output(vm, "echo template > /tmp/state");
        var snap = await Snap(vm);
        await Output(vm, "echo original > /tmp/state");
        // The snapshot goes through its file form on the way.
        var file = new MemoryStream();
        snap.WriteTo(file);
        Assert.True(file.Length < (long)snap.MemoryBytes / 2, $"the snapshot file has {file.Length} bytes for a machine of {snap.MemoryBytes}: unused memory was not left out");
        file.Position = 0;
        var read = MachineSnapshot.Read(file);
        Machine a = Restore(read), b = Restore(read);
        Assert.Equal("template\n", await Output(a, "cat /tmp/state; echo a > /tmp/state"));
        Assert.Equal("template\n", await Output(b, "cat /tmp/state"));
        Assert.Equal("a\n", await Output(a, "cat /tmp/state"));
        Assert.Equal("original\n", await Output(vm, "cat /tmp/state"));
        // A restored machine can be saved in turn.
        Assert.Equal("a\n", await Output(Restore(await Snap(a)), "cat /tmp/state"));
    }

    [Fact]
    public async Task MachinesRestoredFromOneSnapshotShareItsMemory()
    {
        // go-linux's TestRestoredKernelsShareTheSnapshotsMemory: from the second restore on, the
        // snapshot's pages are a file that each machine maps copy-on-write.
        if (!OperatingSystem.IsLinux()) return;
        var vm = Boot();
        await Output(vm, "echo template > /tmp/state");
        var snap = await Snap(vm);
        static bool Mapped() => File.ReadAllText("/proc/self/maps").Contains("cslinux-snapshot-");
        Machine a = Restore(snap);
        Assert.Equal("template\n", await Output(a, "cat /tmp/state; echo a > /tmp/state"));
        Machine b = Restore(snap), c = Restore(snap);
        Assert.True(Mapped(), "no restored machine maps the snapshot's image");
        Assert.Equal("template\n", await Output(b, "cat /tmp/state; echo b > /tmp/state"));
        Assert.Equal("template\n", await Output(c, "cat /tmp/state"));
        Assert.Equal("a\n", await Output(a, "cat /tmp/state"));
        Assert.Equal("b\n", await Output(b, "cat /tmp/state"));
        // Writes in one stay its own: a page copied there is a page the others still read the image's.
        await Output(c, "dd if=/dev/urandom of=/tmp/big bs=1M count=8 2>/dev/null; sync");
        Assert.Equal("b\n", await Output(b, "cat /tmp/state"));
        Assert.Equal("", await Output(b, "ls /tmp/big 2>/dev/null || true"));
    }

    [Fact]
    public async Task SnapshotKeepsBackgroundProgramsAndEndsCommands()
    {
        var vm = Boot();
        await Output(vm, """
            setsid sh -c 'n=0; while :; do n=$((n+1)); echo $n > /tmp/next; mv /tmp/next /tmp/tick; sleep 0.01; done' >/dev/null 2>&1 &
            while [ ! -s /tmp/tick ]; do sleep 0.01; done
            """);
        // A program a process of the host runs when the snapshot is taken.
        await using var held = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "echo $$ > /tmp/held; exec sleep 600"), Deadline());
        await Output(vm, "while [ ! -s /tmp/held ]; do sleep 0.01; done");
        var snap = await Snap(vm);
        var restored = Restore(snap);
        Assert.Equal("ticking\n", await Output(restored, "a=$(cat /tmp/tick); sleep 0.3; [ $(cat /tmp/tick) -gt $a ] && echo ticking"));
        // Nobody holds the other end of the process's program there: it ends.
        Assert.Equal("ended\n", await Output(restored, "for i in $(seq 100); do kill -0 $(cat /tmp/held) 2>/dev/null || { echo ended; exit; }; sleep 0.05; done; echo alive"));
        // In the saved machine it runs on, and its process still controls it.
        Assert.Equal("alive\n", await Output(vm, "kill -0 $(cat /tmp/held) && echo alive"));
        held.Signal("TERM");
        Assert.Equal(new GuestExitStatus(-1, 15), await held.Exited.WaitAsync(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task RestoreMountsTheConfigsDirectories()
    {
        string first = Directory.CreateDirectory(Path.Combine(_temp, "first")).FullName, second = Directory.CreateDirectory(Path.Combine(_temp, "second")).FullName;
        string third = Directory.CreateDirectory(Path.Combine(_temp, "third")).FullName;
        File.WriteAllText(Path.Combine(first, "name"), "first\n");
        File.WriteAllText(Path.Combine(second, "name"), "second\n");
        File.WriteAllText(Path.Combine(third, "hello"), "from a third\n");
        var config = new MachineConfig();
        config.Mounts.Add(new Mount(first, "/work"));
        config.Mounts.Add(new Mount(first, "/gone"));
        var vm = Boot(config);
        // A program that sits in the mount and holds a file of it open.
        Assert.Equal("first\n", await Output(vm, "cd /work && setsid sh -c 'exec 3<name; while :; do sleep 0.05; done' >/dev/null 2>&1 &\nsleep 0.1; cat /work/name"));
        var snap = await Snap(vm);
        // Another directory at the same path, a new mount, and one less.
        var next = new MachineConfig();
        next.Mounts.Add(new Mount(second, "/work"));
        next.Mounts.Add(new Mount(third, "/data"));
        var restored = Restore(snap, next);
        Assert.Equal("second\nfrom a third\n", await Output(restored, "cat /work/name /data/hello"));
        Assert.Equal("0\n2\n", await Output(restored, "echo written > /work/new; ls /gone | wc -l; grep -c ' 9p ' /proc/mounts"));
        Assert.Equal("written\n", File.ReadAllText(Path.Combine(second, "new")));
        Assert.False(File.Exists(Path.Combine(first, "new")), "the restored machine wrote into the saved machine's directory");
        // The saved machine keeps its own mounts.
        Assert.Equal("first\nfirst\n", await Output(vm, "cat /work/name /gone/name"));
    }

    /// <summary>
    /// A volume inside of a host directory is still there after a restore, which mounts the directory anew, and
    /// as it was saved: one that is empty is not given the root's files and mode again, as a new one is.
    /// </summary>
    [Theory]
    [InlineData("echo kept > /work/vol/note", "755\nnote\n")]
    [InlineData("chmod 700 /work/vol", "700\n")]
    public async Task RestoreKeepsAVolumeInsideOfADirectory(string change, string expected)
    {
        string first = Directory.CreateDirectory(Path.Combine(_temp, "outer")).FullName;
        string disk = Path.Combine(_temp, "inner.img");
        MachineConfig Config(string volume)
        {
            var c = new MachineConfig();
            c.Volumes.Add(new Volume(volume, "/work/vol"));
            c.Mounts.Add(new Mount(first, "/work"));
            return c;
        }
        const string Look = "stat -c %a /work/vol; ls -A /work/vol";
        var vm = Boot(Config(disk));
        Assert.Equal(expected, await Output(vm, $"{change}; sync; {Look}"));
        var snap = await Snap(vm);
        // The restored machine has the disk as it was saved, in a file of its own.
        vm.Dispose();
        string copy = Path.Combine(_temp, "copy.img");
        File.Copy(disk, copy);
        var restored = Restore(snap, Config(copy));
        Assert.Equal(expected, await Output(restored, Look));
        Assert.Contains(" /work/vol ext4 ", await Output(restored, "cat /proc/mounts"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(first, "vol")));
    }

    [Fact]
    public async Task RestoredMachineFollowsItsOwnNetworkConfig()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await server.AcceptTcpClientAsync();
                var s = c.GetStream();
                _ = await s.ReadAsync(new byte[4096]);
                await s.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 20\r\n\r\nhello from the host\n"u8.ToArray());
            }
        });
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        MachineConfig OnWorld(bool allowed)
        {
            var c = new MachineConfig();
            if (allowed) c.Network.Allow.Add(new NetworkRule("service.test"));
            c.Network.HostLookup = (name, _) => name == "service.test"
                ? Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
            c.Network.HostDial = async (net, to, ct) =>
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, to.Port), ct);
                return new SocketConn(s);
            };
            return c;
        }
        string fetch = $"wget -q -T 5 -O - http://service.test:{port}/ 2>&1 || echo failed";
        var vm = Boot(OnWorld(true));
        Assert.Equal("hello from the host\n", await Output(vm, fetch));
        var snap = await Snap(vm);
        Assert.Equal("hello from the host\n", await Output(Restore(snap, OnWorld(true)), fetch));
        // The saved machine reached the site; a restored one without the rule does not, by name or by the address the guest was given.
        var closed = Restore(snap, OnWorld(false));
        Assert.EndsWith("failed\n", await Output(closed, fetch));
        Assert.EndsWith("failed\n", await Output(closed, $"wget -q -T 5 -O - http://93.184.216.34:{port}/ 2>&1 || echo failed"));
    }

    // go-linux also refuses another memory size; here a restored machine's memory is always the snapshot's
    // (MachineConfig.MemoryBytes is not used), as Machine.Restore documents.
    [Fact]
    public async Task RestoreRefusesAConfigThatDoesNotFitTheSnapshot()
    {
        var vm = Boot();
        var snap = await Snap(vm);
        var network = new MachineConfig();
        network.Network.Allow.Add(NetworkRule.Any());
        string image = Path.Combine(_temp, "image");
        File.WriteAllBytes(image, new byte[4096]);
        using var other = DistroImage.Open(image);
        var mount = new MachineConfig();
        foreach (var (what, config) in new (string, Func<MachineConfig>)[]
        {
            ("a network the machine had not", () => network),
            ("an image the machine had not", () => new MachineConfig { Image = other }),
            ("an invalid mount", () => { var c = new MachineConfig(); c.Mounts.Add(new Mount(_temp, "relative")); return c; }),
        })
        {
            var e = Record.Exception(() =>
            {
                var c = config();
                Machine.Restore(snap, c).Dispose();
            });
            Assert.True(e is ArgumentException or InvalidDataException, $"Restore accepted a config with {what}: {e?.GetType().Name}");
        }
    }

    [Fact]
    public async Task ReadSnapshotRefusesBrokenFiles()
    {
        var vm = Boot(new MachineConfig { MemoryBytes = 128UL << 20 });
        var file = new MemoryStream();
        (await Snap(vm)).WriteTo(file);
        byte[] good = file.ToArray();
        byte[] Replaced(string from, string to)
        {
            string latin = Encoding.Latin1.GetString(good);
            Assert.Contains(from, latin);
            return Encoding.Latin1.GetBytes(latin.Replace(from, to));
        }
        byte[] flipped = Replaced("\"memoryBytes\":134217728", "\"memoryBytes\":999999999");
        byte[] huge = Replaced("\"memoryBytes\":134217728", "\"memoryBytes\":1099511627776");
        foreach (var (what, data) in new (string, byte[])[]
        {
            ("an empty file", []),
            ("another file", "#!/bin/sh\necho not a snapshot\n"u8.ToArray()),
            ("a truncated file", good[..(good.Length / 2)]),
            ("a changed memory size", flipped),
            ("a claimed terabyte of RAM", huge[..(huge.Length / 2)]),
        })
        {
            Assert.True(Record.Exception(() => MachineSnapshot.Read(new MemoryStream(data))) is not null, $"Read accepted {what}");
        }
        Assert.NotNull(MachineSnapshot.Read(new MemoryStream(good)));
    }

    [Fact]
    public async Task SnapshotOfAStoppedMachine()
    {
        var vm = Boot();
        await vm.ExecAsync(new GuestCommand("true"), Deadline());
        vm.Dispose();
        var e = await Record.ExceptionAsync(() => vm.SnapshotAsync(Deadline()));
        Assert.True(e is InvalidOperationException or ObjectDisposedException, $"Snapshot after Dispose: {e}");
    }

    [Fact]
    public async Task SnapshotBlockedByAStoppedProgram()
    {
        var vm = Boot();
        await Output(vm, "setsid sh -c 'echo $$ > /tmp/stopped; kill -STOP $$' >/dev/null 2>&1 & sleep 0.2");
        await Assert.ThrowsAsync<SnapshotBlockedException>(() => vm.SnapshotAsync(Deadline()));
        await Output(vm, "kill -CONT $(cat /tmp/stopped); sleep 0.1");
        await Snap(vm);
    }

    [Fact]
    public async Task SnapshotsOfABusyMachine()
    {
        string dir = Directory.CreateDirectory(Path.Combine(_temp, "busy")).FullName;
        var config = new MachineConfig();
        config.Mounts.Add(new Mount(dir, "/work"));
        var vm = Boot(config);
        // Programs in every state a snapshot meets: one computes, one pipes, one writes a mounted host directory, one sleeps.
        await Output(vm, """
            for job in 'while :; do :; done' \
                'while :; do seq 1 2000 | sort -rn | tail -n 1 > /tmp/piping && mv /tmp/piping /tmp/piped; done' \
                'n=0; while :; do n=$((n+1)); echo $n > /work/next && mv /work/next /work/count; done' \
                'while :; do sleep 0.01; done'; do
                setsid sh -c "$job" >/dev/null 2>&1 &
            done
            while [ ! -s /work/count ] || [ ! -s /tmp/piped ]; do sleep 0.01; done
            """);
        using var stop = new CancellationTokenSource();
        // While snapshots are taken from several tasks, programs run.
        var ran = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var r = await vm.ExecAsync(new GuestCommand("sh", "-c", "seq 1 500 | wc -l"), Deadline());
                Assert.Equal("500\n", r.Stdout);
            }
        });
        int blocked = 0;
        var takers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            var taken = new List<MachineSnapshot>();
            for (int i = 0; i < 5; i++)
            {
                // A machine in the middle of its work may refuse: it then runs on, and is asked again.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        taken.Add(await vm.SnapshotAsync(Deadline()));
                        break;
                    }
                    catch (SnapshotBlockedException) when (attempt < 5)
                    {
                        Interlocked.Increment(ref blocked);
                    }
                }
            }
            return taken;
        })).ToArray();
        var snaps = (await Task.WhenAll(takers)).SelectMany(s => s).ToList();
        stop.Cancel();
        await ran;
        Assert.Equal(15, snaps.Count);
        // The machine went on through all of it, and a snapshot of it resumes with its programs: the pipe job runs on (its files are in the machine's memory).
        Assert.Equal("running\n", await Output(vm, "a=$(cat /work/count); for i in $(seq 1500); do [ $(cat /work/count) -gt $a ] && { echo running; exit; }; sleep 0.02; done; echo stuck"));
        var restored = Restore(snaps[^1]);
        Assert.Equal("1\n", await Output(restored, "rm /tmp/piped; for i in $(seq 1500); do [ -s /tmp/piped ] && { cat /tmp/piped; exit; }; sleep 0.02; done; echo stuck"));
    }

    [Fact]
    public async Task AbandonedSnapshotLeavesTheMachineUsable()
    {
        var vm = Boot();
        await Output(vm, "true");
        for (int i = 0; i < 20; i++)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.SnapshotAsync(new CancellationToken(canceled: true)));
        foreach (var wait in new[] { TimeSpan.FromTicks(500), TimeSpan.FromTicks(5000), TimeSpan.FromMilliseconds(2) })
        {
            using var cts = new CancellationTokenSource(wait);
            try
            {
                await vm.SnapshotAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
        Assert.Equal("up\n", await Output(Restore(await Snap(vm)), "echo up"));
    }
}
