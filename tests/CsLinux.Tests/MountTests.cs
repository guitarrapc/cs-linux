using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's mount_test.go: host directories mounted in the guest. Its io/fs mounts (an fs.FS
/// with or without write methods) have no counterpart: a mount here is a host directory.
/// </summary>
public sealed class MountTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-mount-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private Machine Boot(params Mount[] mounts)
    {
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) };
        foreach (var m in mounts) config.Mounts.Add(m);
        var vm = new Machine(config);
        _open.Add(vm);
        _ = vm.RunAsync();
        return vm;
    }

    private static async Task<ExecResult> Run(Machine vm, string script)
        => await vm.ExecAsync(new GuestCommand("sh", "-c", script), Deadline());

    private static async Task<string> Sh(Machine vm, string script)
    {
        var r = await Run(vm, script);
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    private string NewDir(string name) => Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;

    /// <summary>A directory mounted inside of another is seen there, whichever is written first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMountInsideOfAnotherIsNotHidden(bool innerFirst)
    {
        string outer = NewDir("outer"), inner = NewDir("inner"), beside = NewDir("beside");
        File.WriteAllText(Path.Combine(outer, "a"), "");
        File.WriteAllText(Path.Combine(inner, "b"), "");
        File.WriteAllText(Path.Combine(beside, "c"), "");
        // /mnt/outer-2 starts like /mnt/outer and is not inside of it.
        Mount[] mounts = [new(inner, "/mnt/outer/in/side"), new(beside, "/mnt/outer-2"), new(outer, "/mnt/outer")];
        if (!innerFirst) Array.Reverse(mounts);
        var vm = Boot(mounts);
        Assert.Equal("a\nin\n", await Sh(vm, "ls /mnt/outer"));
        Assert.Equal("b\n", await Sh(vm, "ls /mnt/outer/in/side"));
        Assert.Equal("c\n", await Sh(vm, "ls /mnt/outer-2"));
        await Sh(vm, "echo x > /mnt/outer/in/side/new");
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(inner, "new")));
        // As docker's, the mount point is made in the outer directory; what is in it stays the inner one's.
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(outer, "in", "side")));
    }

    [Fact]
    public async Task HostDirMountReadsAndWritesTheHostDirectory()
    {
        string root = NewDir("rw");
        File.WriteAllText(Path.Combine(root, "hello.txt"), "from the host\n");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var vm = Boot(new Mount(root, "/mnt/host"));

        Assert.Equal("from the host\n", await Sh(vm, "cat /mnt/host/hello.txt"));
        Assert.Equal("hello.txt\nsub\n", await Sh(vm, "ls /mnt/host"));
        Assert.Equal("from the host\n", await Sh(vm, """
            cd /mnt/host &&
            echo from the guest > sub/new.txt &&
            echo more >> sub/new.txt &&
            mkdir -p deep/er &&
            mv hello.txt deep/er/moved.txt &&
            ln -s moved.txt deep/er/link &&
            chmod 600 sub/new.txt &&
            cat deep/er/link
            """));
        Assert.Equal("from the guest\nmore\n", File.ReadAllText(Path.Combine(root, "sub", "new.txt")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(root, "sub", "new.txt")));
        Assert.Equal("from the host\n", File.ReadAllText(Path.Combine(root, "deep", "er", "moved.txt")));
        Assert.Equal("moved.txt", new FileInfo(Path.Combine(root, "deep", "er", "link")).LinkTarget);

        await Sh(vm, "rm -r /mnt/host/deep /mnt/host/sub");
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));

        // A large file crosses many messages in both directions.
        await Sh(vm, "dd if=/dev/urandom of=/tmp/big bs=1024 count=3000 2>/dev/null && cp /tmp/big /mnt/host/big && cmp /tmp/big /mnt/host/big");
        Assert.Equal(3000 << 10, new FileInfo(Path.Combine(root, "big")).Length);
    }

    [Fact]
    public async Task HostDirMountKeepsTheGuestInsideTheDirectory()
    {
        string outside = NewDir("outside");
        File.WriteAllText(Path.Combine(outside, "secret"), "host secret");
        string root = NewDir(Path.Combine("outside", "shared"));
        // Links out of the directory, made on the host and by the guest.
        File.CreateSymbolicLink(Path.Combine(root, "absolute"), Path.Combine(outside, "secret"));
        Directory.CreateSymbolicLink(Path.Combine(root, "up"), "..");
        var vm = Boot(new Mount(root, "/mnt/host"));
        foreach (var script in new[]
        {
            "cat /mnt/host/absolute",
            "cat /mnt/host/up/secret",
            "cat /mnt/host/../secret",
            "ln -s ../secret /mnt/host/mine && cat /mnt/host/mine",
        })
        {
            var r = await Run(vm, script);
            Assert.False(r.ExitCode == 0 || r.Stdout.Contains("host secret"), $"{script}: reached the host's file: {r}");
        }
    }

    [Fact]
    public async Task HostDirMountShowsWhoMadeAFile()
    {
        string root = NewDir("owners");
        if (!new HostDirFs(root).Stat("/").Id.IsKnown) return; // a host file system without creation times
        File.WriteAllText(Path.Combine(root, "host"), "");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        var vm = Boot(new Mount(root, "/m"), new Mount(root, "/again"));
        async Task<string> As(string user, string script)
        {
            var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script) { User = user, Dir = "/" }, Deadline());
            Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
            return r.Stdout;
        }
        Task<string> AsRoot(string script) => As("root", script);
        await AsRoot("echo db:x:70:71::/:/bin/sh >> /etc/passwd && echo db:x:71: >> /etc/group && echo one:x:1000:1000::/:/bin/sh >> /etc/passwd");
        // As a database's start does: root gives the directory away, and the server's user works in it.
        // chmod: only the owner can, whatever the bits say.
        await AsRoot("chown 70:71 /m/data && chmod 700 /m/data && touch /m/root");
        await As("db", "umask 077; cd /m/data && mkdir d && echo x > d/f && chmod 640 d/f && ln -s f d/l && mv d/f d/g");
        if (OperatingSystem.IsWindows())
        {
            // Windows keeps no permission bits.
            Assert.Equal("70:71\n70:71\n70:71\n0:0\n1000:1000\n", await AsRoot("stat -c %u:%g /m/data /m/data/d /m/data/d/g /m/root /m/host"));
            return;
        }
        Assert.Equal("70:71 700 /m/data\n70:71 700 /m/data/d\n70:71 640 /m/data/d/g\n70:71 777 /m/data/d/l\n0:0 644 /m/root\n1000:1000 644 /m/host\n",
            await AsRoot("stat -c '%u:%g %a %n' /m/data /m/data/d /m/data/d/g /m/data/d/l /m/root /m/host"));
        // The other mount of the directory shows the same.
        Assert.Equal("70:71\n0:0\n", await AsRoot("stat -c %u:%g /again/data /again/root"));
        // Another user is kept out of what is not theirs, and the host's files are still those of user 1000.
        await As("one", "! ls /m/data 2>/dev/null");
        await As("one", "echo y > /m/host");
    }

    [Fact]
    public async Task ReadOnlyMountRefusesChanges()
    {
        string root = NewDir("ro");
        File.WriteAllText(Path.Combine(root, "file"), "kept");
        var vm = Boot(new Mount(root, "/ro", readOnly: true));
        Assert.Equal("kept", await Sh(vm, "cat /ro/file"));
        foreach (var script in new[] { "echo x > /ro/file", "echo x > /ro/new", "rm /ro/file", "mkdir /ro/dir", "mv /ro/file /ro/other", "chmod 600 /ro/file", "touch /ro/file" })
        {
            var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script) { User = "root" }, Deadline());
            Assert.True(r.ExitCode != 0, $"{script} succeeded on a read-only mount");
        }
        Assert.Equal("kept", File.ReadAllText(Path.Combine(root, "file")));
        Assert.Single(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void MountPolicyIsValidatedBeforeBoot()
    {
        string dir = NewDir("policy");
        foreach (var (what, mounts) in new (string, Func<Mount[]>)[]
        {
            ("relative path", () => [new Mount(dir, "mnt")]),
            ("root", () => [new Mount(dir, "/")]),
            ("no directory", () => [new Mount(Path.Combine(dir, "absent"), "/mnt")]),
            ("twice", () => [new Mount(dir, "/mnt"), new Mount(dir, "/mnt/")]),
            ("a comma", () => [new Mount(dir, "/mnt,x")]),
        })
        {
            var e = Record.Exception(() =>
            {
                var config = new MachineConfig();
                foreach (var m in mounts()) config.Mounts.Add(m);
                new Machine(config).Dispose();
            });
            Assert.True(e is ArgumentException or DirectoryNotFoundException, $"{what}: {e?.GetType().Name ?? "accepted"}");
        }
    }
}
