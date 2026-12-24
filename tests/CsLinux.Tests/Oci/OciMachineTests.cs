using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>
/// A port of go-linux's oci/machine_test.go: machines on container images. go-linux's machine-wide
/// process policy (Config.Process) has no counterpart: the tests that set it give each command
/// its user and directory. Its io/fs view of a machine (FS) has none either, so the two FS tests
/// are not ported.
/// </summary>
public sealed class OciMachineTests : OciTestBase
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(1);

    private static async Task<ExecResult> Run(Machine vm, GuestCommand cmd)
    {
        using var cts = new CancellationTokenSource(Wait);
        return await vm.ExecAsync(cmd, cts.Token);
    }

    private static async Task<string> RootSh(Machine vm, string script, string dir = "/")
    {
        var r = await Run(vm, new GuestCommand("sh", "-c", script) { User = "root", Dir = dir });
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task MachineRunsAnImagesPrograms()
    {
        var vm = Boot(Load(Archived(Dir, LayoutOf(Dir, TestImage())), NewOptions()));
        // A program runs as the image's user, with the user's groups and home, in the image's
        // working directory, which is made for it, with the image's environment.
        Assert.Equal("1000:1000 1000 2000 /home/app /work/made hello /bin\napp 755\n",
            await Sh(vm, "echo \"$(id -u):$(id -g) $(id -G) $HOME $(pwd) $GREETING $PATH\"; stat -c '%U %a' ."));
        // The image's files are those of its layers, laid over each other.
        Assert.Equal("from the first layer\nnew\nfrom the first layer\ny\nnow a directory\n" +
            "data:\nadded-through-link\ndir\nkeep\nreplaced\nsecond-name\n\nemptied:\nnew\n" +
            "data\n2\ncat: can't open 'secret': Permission denied\n",
            await Sh(vm, """
                cd /; cat data/keep data/replaced data/second-name data/added-through-link data/dir/inside/deeper
                ls data emptied; readlink link; stat -c %h data/keep; cat secret 2>&1 || true
                """));
        // The kernel's file systems and the devices are where programs look for them.
        Assert.Equal("cat\n/dev/null\n/sys/kernel\n/tmp\n", await Sh(vm, "cat /proc/self/comm; ls -d /sys/kernel /dev/null /tmp; echo out > /dev/null"));
        // The image's own program: its entrypoint with its default arguments, or with those given.
        Assert.Equal("default arguments\n", (await Run(vm, vm.EntrypointCommand())).Stdout);
        Assert.Equal("given /bin/sh image\n", (await Run(vm, vm.EntrypointCommand("echo given $0 $SHARED"))).Stdout);
    }

    [Fact]
    public async Task CommandOverridesAnImagesConfiguration()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        const string show = "echo \"$(id -u):$(id -g) $(id -G) $(pwd) $SHARED $GREETING $HOME\"";
        foreach (var (user, want) in new[]
        {
            ("root", "0:0 0 / command hello /root\n"),
            ("app", "1000:1000 1000 2000 / command hello /home/app\n"),
            ("app:staff", "1000:50 50 / command hello /home/app\n"),
            ("1000:2000", "1000:2000 2000 / command hello /home/app\n"),
            ("4242", "7:7 7 / command hello /\n"),
            ("12345", "12345:0 0 / command hello /\n"),
            ("12345:extra", "12345:2000 2000 / command hello /\n"),
        })
        {
            var r = await Run(vm, new GuestCommand("sh", "-c", show) { User = user, Dir = "/", Env = ["SHARED=command"] });
            Assert.True(r.Stdout == want, $"as {user}: {r.Stdout} {r.Stderr}");
        }
        // What cannot run says why, with the exit codes of a shell.
        foreach (var (name, user, args, code, says) in new[]
        {
            ("a user the image does not have", "nobody", new[] { "id" }, 126, "the image has no user nobody"),
            ("a group the image does not have", "app:nogroup", ["id"], 126, "the image has no group nogroup"),
            ("a program the image does not have", null, ["no-such-program"], 127, "no-such-program: no such file or directory"),
            ("a file that is no program", null, ["/etc/passwd"], 126, "/etc/passwd: permission denied"),
        })
        {
            var r = await Run(vm, new GuestCommand(args[0], args[1..]) { User = user });
            Assert.True(r.ExitCode == code && r.Stderr.Contains(says), $"{name}: exit {r.ExitCode}, stderr {r.Stderr}");
        }
    }

    private OciImage Load(string path) => Load(path, NewOptions());

    [Fact]
    public async Task MachinesOfOneImageKeepTheirOwnChanges()
    {
        var image = Load(LayoutOf(Dir, TestImage()));
        var (first, second) = (Boot(image), Boot(image));
        await RootSh(first, "echo changed > data/keep && rm data/replaced && mkdir made && echo x > made/file");
        Assert.Equal("changed\ndata:\nadded-through-link\ndir\nkeep\nsecond-name\n\nmade:\nfile\n", await RootSh(first, "cat data/keep; ls data made"));
        Assert.Equal("from the first layer\nnew\nls: made: No such file or directory\n", await RootSh(second, "cat data/keep data/replaced; ls -d made 2>&1 || true"));
    }

    [Fact]
    public async Task ImageWithoutShellOrUsers()
    {
        // An image that is one program: no shell, no /etc, no directories but the root.
        var config = Config(section: new JsonObject { ["Entrypoint"] = new JsonArray("/busybox", "echo"), ["Cmd"] = new JsonArray("from", "the", "image"), ["User"] = "1234:5678" });
        var vm = Boot(Load(LayoutOf(Dir, Build(config, Layer(File("busybox", TestImages.BusyBox(), 0x1ED))))));
        var said = await Run(vm, vm.EntrypointCommand());
        Assert.Equal((0, "from the image\n"), (said.ExitCode, said.Stdout));
        var r = await Run(vm, new GuestCommand("/busybox", "sh", "-c", "/busybox id -u; /busybox id -g; echo \"$HOME $PATH\"; /busybox pwd"));
        Assert.Equal("1234\n5678\n/ /usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\n/\n", r.Stdout);
        // A machine without an image's program has none to run.
        var plain = Boot(Load(LayoutOf(Dir, Small("x"))));
        Assert.Throws<InvalidOperationException>(() => plain.EntrypointCommand());
    }

    [Fact]
    public async Task SnapshotOfAMachineOnAnImage()
    {
        var image = Load(LayoutOf(Dir, TestImage()));
        var vm = Boot(image);
        await RootSh(vm, "echo before the snapshot > /data/made");
        using var cts = new CancellationTokenSource(Wait);
        var snap = await vm.SnapshotAsync(cts.Token);
        var restored = Keep(Machine.Restore(snap, new MachineConfig { Image = image, ExecTimeout = Wait }));
        _ = restored.RunAsync();
        // The restored machine has the image's root with the changes made, and runs the image's
        // programs.
        Assert.Equal("before the snapshot\nfrom the first layer\n0\n", await RootSh(restored, "cat /data/made /data/keep; id -u"));
        // Another image is not the saved machine's.
        var other = Load(LayoutOf(Dir, Small("another\n")));
        Assert.Throws<ArgumentException>(() => Machine.Restore(snap, new MachineConfig { Image = other }).Dispose());
    }

    [Fact]
    public async Task ImagesProcessesAreItsOwn()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        // The image's programs see each other and the root's first process, and nothing of the
        // machine's own: its session service is not among them, and cannot be signalled.
        string got = await RootSh(vm, """
            sleep 100 & i=0; until [ "$(cat /proc/$!/comm)" = sleep ]; do i=$((i+1)); [ $i -lt 5000 ] || exit 3; done
            for p in /proc/[0-9]*; do cat $p/comm; done | sort | tr '\n' ' '; kill %1
            echo; kill -9 -1 2>/dev/null; echo survived
            """);
        var (names, rest) = (got[..got.IndexOf('\n')], got[(got.IndexOf('\n') + 1)..]);
        foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(name is "init" or "sh" or "sleep" or "cat" or "sort" or "tr", $"an image's program sees the process {name}");
        Assert.True(names.Contains("init ") && names.Contains("sleep ") && rest == "survived\n", $"the processes an image's program sees: {got}");
        Assert.Equal("still running programs\n", await RootSh(vm, "echo still running programs"));

        // A program that is hung up ends.
        using (var cut = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.ExecAsync(new GuestCommand("sh", "-c", "sleep 1000") { User = "root" }, cut.Token));
        // A program ended by a signal is reported with the signal.
        var r = await Run(vm, new GuestCommand("sh", "-c", "kill -TERM $$") { User = "root" });
        Assert.Equal(15, r.Signal);
        // Children that outlive their parent do not stay behind as processes that have ended.
        await RootSh(vm, "(sleep 0.2 &) ; true");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain("sleep", await RootSh(vm, "for p in /proc/[0-9]*; do cat $p/comm; done | sort | tr '\\n' ' '"));
    }

    [Fact]
    public async Task ImageKeepsExtendedAttributes()
    {
        // The capability to bind ports below 1024, as the kernel keeps it in a file's
        // security.capability attribute (struct vfs_cap_data, version 2, effective): the same
        // program with and without it.
        const string bindLowPorts = "\x01\x00\x00\x02\x00\x04\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00";
        Entry[] entries =
        [
            .. Tools(),
            File("etc/passwd", "root:x:0:0:root:/root:/bin/sh\napp:x:1000:1000:app:/:/bin/sh\n"),
            Xattr(File("caps/busybox", TestImages.BusyBox(), 0x1ED), "security.capability", bindLowPorts),
            Xattr(Xattr(File("noted", "x\n"), "user.note", "kept"), "other.space", "dropped"),
            Xattr(Dir("labelled/"), "trusted.label", "a directory's"),
        ];
        var vm = Boot(Load(LayoutOf(Dir, Build(Config(section: new JsonObject { ["User"] = "app", ["Env"] = new JsonArray("PATH=/bin") }), Layer(entries)))));

        // A user who is not root listens on port 80 with the program that has the capability, and
        // is refused with the one that has not. (It listens until its second is over.)
        const string listen = "/bin/busybox timeout 1 {0} nc -l -p 80 2>&1; true";
        string with = await Sh(vm, string.Format(listen, "/caps/busybox"));
        Assert.True(!with.Contains("denied") && with.Contains("Terminated"), $"listening on port 80 with the capability: {with}");
        Assert.Contains("Permission denied", await Sh(vm, string.Format(listen, "/bin/busybox")));

        // The attributes come out again with the files, and go in with them.
        async Task<IReadOnlyDictionary<string, string>> Attributes(string name)
        {
            var archive = new MemoryStream();
            using var cts = new CancellationTokenSource(Wait);
            await vm.CopyFromAsync(name, archive, cts.Token);
            archive.Position = 0;
            var entry = new TarReader(archive).GetNextEntry();
            return entry is PaxTarEntry pax ? pax.ExtendedAttributes : new Dictionary<string, string>();
        }
        foreach (var (name, record, value) in new[]
        {
            ("/noted", "SCHILY.xattr.user.note", "kept"),
            ("/labelled", "SCHILY.xattr.trusted.label", "a directory's"),
            ("/caps/busybox", "SCHILY.xattr.security.capability", bindLowPorts),
        })
        {
            var got = await Attributes(name);
            Assert.True(got.TryGetValue(record, out var v) && v == value, $"{name}: {record} is {(got.TryGetValue(record, out var w) ? w : "missing")}");
            Assert.False(got.ContainsKey("SCHILY.xattr.other.space"), $"{name}: an attribute of a name space the image cannot keep");
        }
        using (var cts = new CancellationTokenSource(Wait))
            await vm.CopyToAsync("/tmp/in", new MemoryStream(Layer(Xattr(File("copied", "y\n"), "trusted.origin", "the host"))), cts.Token);
        Assert.Equal("the host", (await Attributes("/tmp/in/copied")).GetValueOrDefault("SCHILY.xattr.trusted.origin"));
    }

    // A program of an image ended by a signal ends by it, whichever signal it is.
    [Fact]
    public async Task ImagesProgramEndsByItsSignal()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        foreach (int sig in new[] { 15, 10, 12, 1, 9 })
        {
            var r = await Run(vm, new GuestCommand("sh", "-c", $"kill -{sig} $$"));
            Assert.True(r.Signal == sig && r.ExitCode == -1, $"a program that ended by {sig}: exit {r.ExitCode}, signal {r.Signal}");
        }
    }

    private static async Task ReadLine(Stream s, string want)
    {
        var buf = new byte[want.Length];
        using var cts = new CancellationTokenSource(Wait);
        await s.ReadExactlyAsync(buf, cts.Token);
        Assert.Equal(want, Encoding.UTF8.GetString(buf));
    }

    [Fact]
    public async Task ImagesProgramIsKilledAndSignalled()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        // A program that takes no notice of the signals that ask it to end is ended all the same
        // when it is killed.
        await using var cmd = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "trap \"\" HUP TERM INT; echo $$ > /tmp/stubborn; echo started; while :; do sleep 1; done") { User = "root" });
        await ReadLine(cmd.Stdout, "started\n");
        var drained = cmd.Stdout.CopyToAsync(Stream.Null);
        var stderr = cmd.Stderr.CopyToAsync(Stream.Null);
        cmd.Signal("TERM");
        Assert.Equal("runs\n", await RootSh(vm, "sleep 0.3; kill -0 $(cat /tmp/stubborn) && echo runs"));
        cmd.Signal("KILL");
        var status = await cmd.Exited.WaitAsync(Wait);
        Assert.Equal(9, status.Signal);
        await drained.WaitAsync(Wait);
        bool gone = false;
        for (int i = 0; i < 50 && !gone; i++)
        {
            gone = await RootSh(vm, "kill -0 $(cat /tmp/stubborn) 2>/dev/null && echo runs; true") == "";
            if (!gone) await Task.Delay(100);
        }
        Assert.True(gone, "the killed program still runs");
        // A signal that the program handles reaches it.
        var r = await Run(vm, new GuestCommand("sh", "-c", "trap 'echo asked to end; exit 3' TERM; kill -TERM $$; sleep 5") { User = "root" });
        Assert.Equal(("asked to end\n", 3), (r.Stdout, r.ExitCode));
    }

    [Fact]
    public async Task ImagesConfigurationOfItsProgram()
    {
        // An image whose program is not ready before /tmp/go is there, says how to find that out, and wants
        // SIGINT to end.
        var section = new JsonObject
        {
            ["Env"] = new JsonArray("PATH=/bin"),
            ["Entrypoint"] = new JsonArray("/bin/sh", "-c", """
                trap 'echo stopped by INT > /tmp/stopped; exit 0' INT
                while [ ! -e /tmp/go ]; do sleep 0.05; done; touch /tmp/ready; nc -lk -p 9000 -e echo served &
                while :; do sleep 0.1; done
                """),
            ["ExposedPorts"] = new JsonObject { ["9000/tcp"] = new JsonObject(), ["53/udp"] = new JsonObject() },
            ["Volumes"] = new JsonObject { ["/var/data"] = new JsonObject() },
            ["StopSignal"] = "SIGINT",
            ["Healthcheck"] = new JsonObject { ["Test"] = new JsonArray("CMD-SHELL", "test -e /tmp/ready"), ["Interval"] = 30_000_000_000L, ["Retries"] = 3 },
        };
        var image = Load(LayoutOf(Dir, Build(Config(section: section), Layer(Tools()))));
        var said = image.Config;
        Assert.Equal(["53/udp", "9000/tcp"], said.ExposedPorts);
        Assert.Equal(["/var/data"], said.Volumes);
        Assert.Equal(2, said.StopSignal);
        Assert.Equal((TimeSpan.FromSeconds(30), 3), (said.Healthcheck!.Interval, said.Healthcheck.Retries));
        var vm = Boot(image);
        using var cts = new CancellationTokenSource(Wait);
        await using var program = await vm.StartProcessAsync(vm.EntrypointCommand(), cts.Token);
        // Not ready at once: the check fails until the program is.
        using (var early = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.WaitHealthyAsync(early.Token));
        await Sh(vm, "touch /tmp/go");
        await vm.WaitHealthyAsync(cts.Token);
        await vm.WaitForAsync("tcp", "127.0.0.1:9000", cts.Token);
        await using (var conn = await vm.DialAsync("tcp", "127.0.0.1:9000", cts.Token))
        {
            var answer = new MemoryStream();
            await conn.CopyToAsync(answer, cts.Token);
            Assert.Equal("served\n", Encoding.UTF8.GetString(answer.ToArray()));
        }
        using (var unserved = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.WaitForAsync("tcp", "127.0.0.1:9001", unserved.Token));

        // Stopped with the image's signal, the program ends itself.
        var output = program.Stdout.CopyToAsync(Stream.Null);
        program.Signal(said.StopSignalName);
        Assert.Equal(0, (await program.Exited.WaitAsync(Wait)).ExitCode);
        Assert.Equal("stopped by INT\n", await Sh(vm, "cat /tmp/stopped"));

        // An image without a check has none to wait for.
        var plain = Boot(Load(LayoutOf(Dir, Small("x"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => plain.WaitHealthyAsync(cts.Token));
    }

    [Fact]
    public async Task ImageWithoutANetworkFindsItsOwnNameAndNoOther()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        await Sh(vm, "true");
        // The machine's own name is in the image's files, and a question for any other name is
        // answered at once, with "no such name": a program does not wait for a name server that
        // is not there.
        var watch = Stopwatch.StartNew();
        Assert.Equal("own name at 127.0.0.1\nno such name\n", await Sh(vm, """
            name=$(hostname); [ "$name" = "$(cat /etc/hostname)" ] && while read address known; do [ "$known" != "$name" ] || echo "own name at $address"; done < /etc/hosts
            nslookup nowhere.test > /dev/null 2>&1 || echo "no such name"
            """));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"asking for a name took {watch.Elapsed}");
    }

    // KillImageProgramsAsync ends every program of the image's root with SIGKILL; a machine without
    // an image has none to end.
    [Fact]
    public async Task KillImageProgramsEndsTheImagesPrograms()
    {
        var vm = Boot(Load(LayoutOf(Dir, TestImage())));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using (var lasting = await vm.StartProcessAsync(new GuestCommand("sleep", "1000"), cts.Token))
        {
            await vm.KillImageProgramsAsync(cts.Token);
            Assert.Equal(9, (await lasting.Exited.WaitAsync(Wait)).Signal);
        }
        // A program whose start has returned is ended, even one the image's first process has not
        // started yet: KillImageProgramsAsync right after the start.
        for (int round = 0; round < 10; round++)
        {
            var started = new List<GuestProcess>();
            for (int i = 0; i < 3; i++) started.Add(await vm.StartProcessAsync(new GuestCommand("sleep", "1000"), cts.Token));
            await vm.KillImageProgramsAsync(cts.Token);
            foreach (var p in started)
            {
                Assert.Equal(9, (await p.Exited.WaitAsync(Wait)).Signal);
                await p.DisposeAsync();
            }
        }
        // The machine runs programs of the image after it as before.
        Assert.Equal("after\n", await Sh(vm, "echo after"));
        var plain = Keep(new Machine(new MachineConfig { ExecTimeout = Wait }));
        _ = plain.RunAsync();
        await plain.KillImageProgramsAsync(cts.Token);
    }
}
