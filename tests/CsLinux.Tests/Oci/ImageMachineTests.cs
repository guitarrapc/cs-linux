using System.Formats.Tar;
using CsLinux.Oci;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>
/// go-linux's image_test.go: machines on images with mounts, programs and a network; dialing
/// and publishing guest servers; copying files in and out; programs on a terminal.
/// </summary>
public sealed class ImageMachineTests : OciTestBase
{
    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private OciImage TestImageLoaded() => Load(LayoutOf(Dir, TestImage()), NewOptions());

    private Machine BootBase(MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        c.ExecTimeout ??= TimeSpan.FromMinutes(2);
        var m = Keep(new Machine(c));
        _ = m.RunAsync();
        return m;
    }

    /// <summary>Serves on a guest port: each connection's first line comes back as "guest heard: line"; returns once it listens.</summary>
    private static async Task ServeInGuest(Machine vm, int port)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", $"""
            nc -lk -p {port} -e sh -c 'read line; echo "guest heard: $line"' >/dev/null 2>&1 &
            while ! nc -z 127.0.0.1 {port} 2>/dev/null; do sleep 0.05; done
            """) { User = "root" }, Deadline());
        Assert.True(r.ExitCode == 0, r.Stderr);
    }

    private static async Task<string> Ask(IPEndPoint at, string line)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(at);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        return await new StreamReader(s).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task ImageWithMountsProgramsAndNetwork()
    {
        string host = System.IO.Directory.CreateDirectory(Path.Combine(this.Dir, "host")).FullName;
        System.IO.File.WriteAllText(Path.Combine(host, "from-host"), "the host's file\n");
        using var served = new TcpListener(IPAddress.Loopback, 0);
        served.Start();
        _ = Task.Run(async () =>
        {
            using var c = await served.AcceptTcpClientAsync();
            var s = c.GetStream();
            _ = await s.ReadAsync(new byte[4096]);
            await s.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 17\r\n\r\nover the network\n"u8.ToArray());
        });
        var config = new MachineConfig { MemoryBytes = 128UL << 20 };
        // The paths are the image's: a mount point in a directory of the image, a program beside the image's own.
        config.Mounts.Add(new Mount(host, "/data/shared"));
        config.Programs.Add(new HostProgram("/bin/hosted", async (p, ct) =>
        {
            // The program sees the image's root, as the process it is.
            await using (var content = await p.OpenAsync("/data/keep")) await content.CopyToAsync(p.Stdout, ct);
            await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes($"uid {p.Uid} in {await p.GetDirectoryAsync()}\n"), ct);
            return 0;
        }));
        config.Network.Allow.Add(new NetworkRule("203.0.113.9", 80));
        config.Network.Connect = async (to, ct) =>
        {
            var c = new TcpClient();
            await c.ConnectAsync((IPEndPoint)served.LocalEndpoint, ct);
            return c.GetStream();
        };
        var vm = Boot(TestImageLoaded(), config);
        Assert.Equal("the host's file\nfrom the first layer\nuid 1000 in /work/made\nover the network\n", await Sh(vm, """
            cat /data/shared/from-host && echo "from the image" > /data/shared/from-guest
            hosted
            wget -T 5 -qO- http://203.0.113.9/
            """));
        Assert.Equal("from the image\n", System.IO.File.ReadAllText(Path.Combine(host, "from-guest")));

        // What the host changes reaches a watch in the image's root as in the base's (HostEditsTests).
        await using var watch = await vm.StartProcessAsync(new GuestCommand("busybox", "inotifyd", "-", "/data/shared:cwn"), Deadline());
        await vm.ExecAsync(new GuestCommand("sh", "-c", "while ! ls -l /proc/[0-9]*/fd 2>/dev/null | busybox grep -q inotify; do sleep 0.05; done; sleep 0.2"), Deadline());
        System.IO.File.WriteAllText(Path.Combine(host, "from-host"), "changed\n");
        var events = new byte[4096];
        int n = 0;
        while (!Encoding.UTF8.GetString(events, 0, n).Contains("w\t/data/shared\tfrom-host")) n += await watch.Stdout.ReadAsync(events.AsMemory(n), Deadline());
        Assert.Equal("changed\n", await Sh(vm, "cat /data/shared/from-host"));
    }

    /// <summary>A published port stops listening at its disposal, before the machine's.</summary>
    [Fact]
    public async Task PublishedPortCloses()
    {
        var vm = BootBase();
        await ServeInGuest(vm, 7000);
        var port = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:7000");
        using (var c = new TcpClient()) await c.ConnectAsync(port.LocalEndPoint);
        await port.DisposeAsync();
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var c = new TcpClient();
            await c.ConnectAsync(port.LocalEndPoint);
        });
    }

    [Fact]
    public async Task DialReachesAServerOfTheGuest()
    {
        // A machine without a network: the connection needs none.
        var vm = BootBase();
        await ServeInGuest(vm, 7000);
        for (int i = 0; i < 3; i++)
        {
            await using var conn = await vm.DialAsync("tcp", "127.0.0.1:7000", Deadline());
            await conn.WriteAsync("hello from the host\n"u8.ToArray());
            Assert.Equal("guest heard: hello from the host\n", await new StreamReader(conn).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        }
        // Where nothing listens the guest's kernel refuses, and a network that is none is refused before the guest is asked.
        await Assert.ThrowsAnyAsync<IOException>(() => vm.DialAsync("tcp", "127.0.0.1:7001", Deadline()));
        await Assert.ThrowsAnyAsync<Exception>(() => vm.DialAsync("ip", "127.0.0.1:1", Deadline()));
        // A read that waits ends with its token.
        await using (var conn = await vm.DialAsync("tcp", "127.0.0.1:7000", Deadline()))
        using (var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conn.ReadAsync(new byte[1], soon.Token).AsTask());
        // A token that is over ends the connecting.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.DialAsync("tcp", "127.0.0.1:7000", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task PublishMakesAGuestServerReachableOnTheHost()
    {
        var vm = BootBase(new MachineConfig { MemoryBytes = 128UL << 20 });
        await ServeInGuest(vm, 7000);
        var published = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:7000");
        // Several connections at once, each with its own answer.
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Ask(published.LocalEndPoint, $"connection {i}")));
        for (int i = 0; i < 8; i++) Assert.Equal($"guest heard: connection {i}\n", answers[i]);
        // A published address whose guest address has no server takes the connection and ends it.
        var empty = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:7001");
        using (var c = new TcpClient())
        {
            await c.ConnectAsync(empty.LocalEndPoint);
            Assert.Equal("", await new StreamReader(c.GetStream()).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        }
        // The machine's end is the address's.
        vm.Dispose();
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var c = new TcpClient();
            await c.ConnectAsync(published.LocalEndPoint);
        });
        var e = Record.Exception(() => vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:7000"));
        Assert.True(e is InvalidOperationException or ObjectDisposedException, $"publishing on a machine that has ended: {e?.GetType().Name ?? "published"}");
    }

    [Fact]
    public async Task PublishReachesAServerOfAnImage()
    {
        var vm = Boot(TestImageLoaded());
        // The image's own server, started as the image's program would be.
        await using var server = await vm.StartProcessAsync(vm.EntrypointCommand("exec nc -lk -p 8080 -e sh -c 'read line; echo \"$(id -un) heard: $line\"'"), Deadline());
        var published = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:8080");
        // The server takes a moment to listen: until then a connection is closed, or reset, without an answer.
        string answer = "";
        for (int i = 0; i < 100 && answer.Length == 0; i++)
        {
            try
            {
                answer = await Ask(published.LocalEndPoint, "over the published address");
            }
            catch (IOException)
            {
            }
            if (answer.Length == 0) await Task.Delay(50);
        }
        Assert.Equal("app heard: over the published address\n", answer);
    }

    /// <summary>
    /// GuestCommand.AsInit: the program is process 1 of the image's root, as a docker container's
    /// first is, with the programs started after it in its PID namespace.
    /// </summary>
    [Fact]
    public async Task ProgramThatIsProcessOne()
    {
        var vm = Boot(TestImageLoaded());
        // Before it, programs run under the root's own init.
        Assert.NotEqual("1\n", await Sh(vm, "echo $$"));
        const string Report = "trap 'exit 7' TERM; echo $$ $(readlink /proc/self/ns/pid) $(id -u):$(id -g) $PWD $VAR; while :; do sleep 0.05; done";
        for (int round = 0; round < 2; round++)
        {
            await using var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", Report) { AsInit = true, User = "7:8", Dir = "/tmp", Env = ["VAR=x y"] }, Deadline());
            var reader = new StreamReader(p.Stdout);
            string[] said = (await reader.ReadLineAsync(Deadline()))!.Split(' ');
            Assert.Equal("1", said[0]);
            Assert.Equal(["7:8", "/tmp", "x", "y"], said[2..]);
            // A later program is beside it: the same namespace, whose /proc the root has.
            Assert.Equal($"{said[1]}\nsh\n", await Sh(vm, "readlink /proc/self/ns/pid; cat /proc/1/comm"));
            // Only one program can be it.
            var second = await vm.ExecAsync(new GuestCommand("true") { AsInit = true }, Deadline());
            Assert.Equal(126, second.ExitCode);
            // The others end with it.
            await using var other = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "echo up; exec sleep 1000"), Deadline());
            Assert.Equal("up", await new StreamReader(other.Stdout).ReadLineAsync(Deadline()));
            p.Signal("TERM");
            Assert.Equal(new GuestExitStatus(7, 0), await p.Exited.WaitAsync(Deadline()));
            Assert.Equal(9, (await other.Exited.WaitAsync(Deadline())).Signal);
            // And the root's own namespace is back, with its /proc, for another round.
            string after = await Sh(vm, "readlink /proc/self/ns/pid; echo $$");
            Assert.DoesNotContain(said[1], after);
            Assert.False(after.EndsWith("\n1\n"), after);
        }
        // A program that does not start leaves nothing behind either.
        var missing = await vm.ExecAsync(new GuestCommand("no-such-program") { AsInit = true }, Deadline());
        Assert.Equal(127, missing.ExitCode);
        var ends = await vm.ExecAsync(new GuestCommand("sh", "-c", "exit 3") { AsInit = true }, Deadline());
        Assert.Equal(3, ends.ExitCode);
        // Its root is a mount namespace's own: what it mounts, the programs beside it see, and the root loses with it.
        await using (var mounter = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "set -e; b=/bin/busybox; $b mkdir /mnt; $b mount -t tmpfs none /mnt; $b cp $b /mnt/busybox; echo up; read end") { AsInit = true, User = "root" }, Deadline()))
        {
            Assert.Equal("up", await new StreamReader(mounter.Stdout).ReadLineAsync(Deadline()));
            var seen = await vm.ExecAsync(new GuestCommand("/mnt/busybox", "sh", "-c", "/bin/busybox grep -c ' / / ' /proc/self/mountinfo; exec /mnt/busybox readlink /proc/self/exe") { User = "root" }, Deadline());
            Assert.True(seen.Stdout == "1\n/mnt/busybox\n", seen.Stdout + seen.Stderr);
            mounter.CloseStdin();
            await mounter.Exited.WaitAsync(Deadline());
        }
        Assert.Equal("", await Sh(vm, "ls /mnt"));
        // On a terminal, as docker run -t gives one.
        var tty = await vm.ExecAsync(new GuestCommand("sh", "-c", "[ -t 0 ] && echo $$ > /tmp/tty") { AsInit = true, Terminal = new GuestTerminal() }, Deadline());
        Assert.Equal(0, tty.ExitCode);
        Assert.Equal("1\n", await Sh(vm, "cat /tmp/tty"));
    }

    [Theory]
    [InlineData("the base system")]
    [InlineData("an image")]
    public async Task CopyCarriesFilesInAndOut(string on)
    {
        var vm = on == "an image" ? Boot(TestImageLoaded()) : BootBase();
        var archive = new MemoryStream(Layer(
            Dir("conf/", 0x1E8),
            Owned(File("conf/app.ini", "key = value\n", 0x1A0), 1000, 1000),
            File("conf/run.sh", "#!/bin/sh\necho ran\n", 0x9ED),
            Symlink("conf/current", "app.ini"),
            Hardlink("conf/same", "conf/app.ini"),
            // Where a directory on the way is missing, and a path that tries to leave the directory.
            File("deep/er/file", "deep\n"),
            File("../../outside", "stays inside\n")));
        await vm.CopyToAsync("/opt/made/here", archive, Deadline());
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", """
            cd /opt/made/here && stat -c '%n %a %u:%g %h' conf conf/app.ini conf/run.sh conf/same deep/er/file outside
            readlink conf/current; cat conf/current outside; conf/run.sh; [ -e /outside ] || echo absent
            """) { User = "root", Dir = "/" }, Deadline());
        Assert.Equal("conf 750 0:0 2\nconf/app.ini 640 1000:1000 2\nconf/run.sh 4755 0:0 1\nconf/same 640 1000:1000 2\ndeep/er/file 644 0:0 1\noutside 644 0:0 1\n" +
            "app.ini\nkey = value\nstays inside\nran\nabsent\n", r.Stdout + r.Stderr);

        // Out again: a tree under its own name, and one file.
        var listed = new List<string>();
        foreach (var (e, content) in await EntriesOf(vm, "/opt/made/here/conf"))
            listed.Add($"{e.Name} {Convert.ToString((int)e.Mode, 8)} {e.Uid}:{e.Gid} \"{e.LinkName}\" \"{content}\"");
        listed.Sort(StringComparer.Ordinal);
        Assert.Equal([
            "conf/ 750 0:0 \"\" \"\"",
            "conf/app.ini 640 1000:1000 \"\" \"key = value\n\"",
            "conf/current 777 0:0 \"app.ini\" \"\"",
            "conf/run.sh 4755 0:0 \"\" \"#!/bin/sh\necho ran\n\"",
            "conf/same 640 1000:1000 \"\" \"key = value\n\"",
        ], listed);
        Assert.Equal(["file"], (await EntriesOf(vm, "/opt/made/here/deep/er/file")).Select(x => x.Entry.Name));
        // As docker cp's: a path that ends in "/." is the directory's contents under ".", and one
        // that ends in "/" or "/." is the directory a link at its end leads to, under the name asked.
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("busybox", "ln", "-s", "/opt/made/here/deep", "/opt/made/linked") { User = "root", Dir = "/" }, Deadline())).ExitCode);
        foreach (var (name, want) in new (string, string[])[]
        {
            ("/opt/made/here/deep/.", ["./", "./er/", "./er/file"]),
            ("/opt/made/linked/", ["linked/", "linked/er/", "linked/er/file"]),
            ("/opt/made/linked/.", ["./", "./er/", "./er/file"]),
            ("/opt/made/linked", ["linked"]),
        })
        {
            Assert.Equal(want, (await EntriesOf(vm, name)).Select(x => x.Entry.Name).Order(StringComparer.Ordinal));
        }
        // A file the kernel makes up as it is read, whose size says nothing of it, is all there.
        var version = Assert.Single(await EntriesOf(vm, "/proc/version"));
        Assert.Equal("version", version.Entry.Name);
        Assert.StartsWith("Linux version ", version.Content);
        // What is not there says so; a file's "/." is no directory; what is no archive fails.
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => vm.CopyFromAsync("/opt/made/here/deep/er/file/.", Stream.Null, Deadline()));
        await Assert.ThrowsAsync<FileNotFoundException>(() => vm.CopyFromAsync("/no/such/file", Stream.Null, Deadline()));
        await Assert.ThrowsAnyAsync<IOException>(() => vm.CopyToAsync("/opt", new MemoryStream("not an archive"u8.ToArray()), Deadline()));
    }

    /// <summary>The guest file-system service works inside an image's root: the review's rename/link semantics hold there too.</summary>
    [Fact]
    public async Task FileOperationsRunInsideTheImageRoot()
    {
        var vm = Boot(TestImageLoaded());
        await vm.CreateDirectoryAsync("/opt/fs/dir", parents: true, cancellationToken: Deadline());
        await vm.WriteFileAsync("/opt/fs/a", "hi"u8.ToArray(), Deadline());
        // rename(2) to the same path keeps it; an ordinary rename moves it.
        await vm.MoveAsync("/opt/fs/dir", "/opt/fs/dir", Deadline());
        Assert.True(await vm.ExistsAsync("/opt/fs/dir", Deadline()));
        await vm.MoveAsync("/opt/fs/a", "/opt/fs/b", Deadline());
        Assert.Equal("hi", Encoding.UTF8.GetString(await vm.ReadFileAsync("/opt/fs/b", Deadline())));
        // The link is made inside the image, not on the host or at a wrong place; a link at an existing dir is refused.
        await vm.CreateSymbolicLinkAsync("/opt/fs/link", "b", Deadline());
        Assert.Equal("b", await vm.ReadLinkAsync("/opt/fs/link", Deadline()));
        await Assert.ThrowsAnyAsync<IOException>(() => vm.CreateSymbolicLinkAsync("/opt/fs/dir", "x", Deadline()));
        await vm.CreateHardLinkAsync("/opt/fs/hard", "/opt/fs/b", Deadline());
        Assert.Equal(2, (await vm.StatAsync("/opt/fs/b", cancellationToken: Deadline())).Links);
        // The path is image-relative: the host must not have gained an /opt/fs.
        Assert.False(System.IO.Directory.Exists("/opt/fs"));
    }

    private static async Task<List<(TarEntry Entry, string Content)>> EntriesOf(Machine vm, string path)
    {
        var tree = new MemoryStream();
        await vm.CopyFromAsync(path, tree, Deadline());
        tree.Position = 0;
        var list = new List<(TarEntry, string)>();
        using var r = new TarReader(tree);
        while (r.GetNextEntry() is { } e)
            list.Add((e, e.DataStream is { } d ? new StreamReader(d).ReadToEnd() : ""));
        return list;
    }

    /// <summary>Draining a published port waits for what the guest sends before its side ends: a machine disposed right after it loses nothing.</summary>
    [Fact]
    public async Task PublishedPortDrainPassesOnWhatTheGuestSent()
    {
        var vm = BootBase();
        var published = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:9000");
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("sh", "-c", """
            nc -l -p 9000 -e sh -c 'echo hello; read line; sleep 1; echo "heard: $line"' >/dev/null 2>&1 &
            until busybox grep -q ':2328 00000000:0000 0A' /proc/net/tcp; do sleep 0.01; done
            """), Deadline())).ExitCode);
        using var c = new TcpClient();
        await c.ConnectAsync(published.LocalEndPoint);
        var s = c.GetStream();
        var reader = new StreamReader(s);
        // The greeting tells the connection is carried.
        Assert.Equal("hello", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        await s.WriteAsync("through the port\n"u8.ToArray());
        var answered = reader.ReadToEndAsync();
        // The guest's server answers a second later; the machine is disposed as soon as the drain returns.
        await published.DrainAsync(TimeSpan.FromMinutes(1));
        vm.Dispose();
        // A port drained already is drained all the same.
        await published.DrainAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("heard: through the port\n", await answered.WaitAsync(TimeSpan.FromMinutes(1)));
    }

    /// <summary>A drain waits no longer than its timeout for a guest's side that does not end.</summary>
    [Fact]
    public async Task PublishedPortDrainEndsWithItsTimeout()
    {
        var vm = BootBase();
        var published = vm.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:9000");
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("sh", "-c", """
            nc -l -p 9000 -e sh -c 'echo hello; sleep 1000' >/dev/null 2>&1 &
            until busybox grep -q ':2328 00000000:0000 0A' /proc/net/tcp; do sleep 0.01; done
            """), Deadline())).ExitCode);
        using var c = new TcpClient();
        await c.ConnectAsync(published.LocalEndPoint);
        Assert.Equal("hello", await new StreamReader(c.GetStream()).ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await published.DrainAsync(TimeSpan.FromMilliseconds(300));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the drain took {watch.Elapsed}");
    }

    [Fact]
    public async Task DialAndPublishCarryDatagrams()
    {
        var vm = BootBase();
        // A server of datagrams in the guest that answers every sender: the base system's time server (NTP, port 123).
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("sh", "-c", "ntpd -n -l > /dev/null 2>&1 & sleep 0.3") { User = "root" }, Deadline())).ExitCode);
        // A client's request (version 4, mode 3) is answered by a server's packet (mode 4) of the same 48 bytes.
        static async Task AskNtp(Func<byte[], Task> send, Func<byte[], Task<int>> receive)
        {
            var request = new byte[48];
            request[0] = 4 << 3 | 3;
            await send(request);
            var answer = new byte[1500];
            int n = await receive(answer).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(n == 48 && (answer[0] & 7) == 4, $"an answer of {n} bytes that starts with {answer[0]:x}");
        }
        // Directly, each write a datagram and each read one.
        await using (var direct = await vm.DialAsync("udp", "127.0.0.1:123", Deadline()))
            for (int i = 0; i < 3; i++)
                await AskNtp(b => direct.WriteAsync(b).AsTask(), b => direct.ReadAsync(b).AsTask());
        // Through a published address, from several senders at once: each gets the answers to its own datagrams.
        var published = vm.Publish("udp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:123");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await sender.ConnectAsync(published.LocalEndPoint);
            for (int i = 0; i < 3; i++)
                await AskNtp(async b => await sender.SendAsync(b), async b => await sender.ReceiveAsync(b));
        }));
        Assert.Throws<NotSupportedException>(() => vm.Publish("sctp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:123"));
    }

    [Fact]
    public async Task MachineOnANetworkIsCalledByItsName()
    {
        var vm = Boot(TestImageLoaded(), new MachineConfig { Network = { Join = new MachineNetwork(), Name = "web-1" } });
        // The image's programs see the name, and find the machine by it without asking a name server.
        Assert.Equal("web-1\nweb-1\n127.0.0.1\n", await Sh(vm, "cat /proc/sys/kernel/hostname /etc/hostname; while read address name; do [ $name != web-1 ] || echo $address; done < /etc/hosts"));
    }

    [Fact]
    public async Task ImageWhoseEtcIsALink()
    {
        // Android's: an absolute link, to be followed within the image's root.
        var image = Build(Config(section: new JsonObject { ["Env"] = new JsonArray("PATH=/bin") }), Layer(
        [
            .. Tools(),
            File("system/etc/hosts", "127.0.0.1 localhost\n"),
            Symlink("etc", "/system/etc"),
        ]));
        var vm = Boot(Load(LayoutOf(Dir, image), NewOptions()), new MachineConfig { Network = { Join = new MachineNetwork(), Name = "web-1" } });
        Assert.Equal("/system/etc\nweb-1\n127.0.0.1 localhost\n127.0.0.1 web-1\n", await Sh(vm, "readlink /etc; cat /system/etc/hostname /system/etc/hosts"));
        // Nothing was written through the link into the base system.
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", "[ ! -e /system ] && echo absent") { User = "root", Scope = GuestScope.System }, Deadline());
        Assert.Equal("absent\n", r.Stdout);
    }

    [Theory]
    [InlineData("the base system")]
    [InlineData("an image")]
    public async Task ProgramOnATerminal(string on)
    {
        var vm = on == "an image" ? Boot(TestImageLoaded()) : BootBase();
        // What a program sees of its terminal. A terminal ends its lines with a carriage return
        // too, and has one stream for output and errors.
        await using (var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "[ -t 0 ] && [ -t 1 ] && [ -t 2 ] && echo \"a terminal of $(stty size) for $TERM\"; echo to stderr >&2")
        { Terminal = new GuestTerminal(40, 132, "vt100") }, Deadline()))
        {
            Assert.Equal("a terminal of 40 132 for vt100\r\nto stderr\r\n", await new StreamReader(p.Stdout).ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1)));
            Assert.Equal(0, (await p.Exited).ExitCode);
        }
        // An interactive shell: it has job control, hears of a new window size, and its foreground
        // program is interrupted by the terminal's interrupt key.
        await using var shell = await vm.StartProcessAsync(new GuestCommand("sh") { Terminal = new GuestTerminal() }, Deadline());
        var screen = new StringBuilder();
        var reading = Task.Run(async () =>
        {
            var buf = new byte[4096];
            int n;
            while ((n = await shell.Stdout.ReadAsync(buf)) > 0)
                lock (screen) screen.Append(Encoding.UTF8.GetString(buf, 0, n));
        });
        async Task Type(string line, string until)
        {
            shell.WriteStdin(Encoding.UTF8.GetBytes(line));
            for (int i = 0; i < 200; i++)
            {
                lock (screen) if (screen.ToString().Contains(until)) return;
                await Task.Delay(50);
            }
            lock (screen) Assert.Fail($"after {line} the terminal did not show {until}:\n{screen}");
        }
        await Type("stty size; echo first-done\n", "24 80\r\nfirst-done");
        shell.Resize(50, 100);
        await Type("stty size; echo second-done\n", "50 100\r\nsecond-done");
        await Type("sh -c 'echo now-running; exec sleep 1000'\n", "\nnow-running");
        await Type("\x03", "^C");
        await Type("echo interrupted-with-$?\n", "interrupted-with-130");
        await Type("exit 7\n", "exit 7");
        Assert.Equal(7, (await shell.Exited.WaitAsync(TimeSpan.FromMinutes(1))).ExitCode);
    }
}
