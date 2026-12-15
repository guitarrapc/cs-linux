using System.Formats.Tar;
using System.Text;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>A small distribution image: BusyBox as its init and tools, an erofs file system labelled kwroot.</summary>
public sealed class DistroImageFixture : IDisposable
{
    public string Temp { get; } = Directory.CreateTempSubdirectory("cslinux-distro-").FullName;
    public string Path { get; }

    public DistroImageFixture()
    {
        var tar = new MemoryStream();
        using (var w = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            TestImages.Dir(w, "bin");
            TestImages.File(w, "bin/busybox", TestImages.BusyBox(), 0x1ED);
            foreach (var applet in new[] { "sh", "echo", "cat", "id", "ls", "ps", "sleep", "true", "rm", "mkdir", "mount", "umount", "hostname", "chmod", "nc", "sed", "stat", "touch", "mv", "ln", "tar", "head", "uname", "mountpoint", "chown", "cp", "dd", "find", "grep", "kill", "printf", "readlink", "test", "[", "env", "wc", "xargs", "basename", "dirname", "sync" })
                TestImages.Link(w, "bin/" + applet, "busybox");
            TestImages.Dir(w, "sbin");
            TestImages.Link(w, "sbin/init", "../bin/busybox");
            TestImages.Dir(w, "etc");
            TestImages.File(w, "etc/inittab", Encoding.UTF8.GetBytes("::sysinit:/usr/lib/kw/rc\n::respawn:/usr/bin/kwbox tty serve\n"));
            TestImages.File(w, "etc/passwd", Encoding.UTF8.GetBytes("root:x:0:0:root:/root:/bin/sh\n"));
            TestImages.File(w, "etc/group", Encoding.UTF8.GetBytes("root:x:0:\n"));
            TestImages.File(w, "etc/os-release", Encoding.UTF8.GetBytes("ID=testdistro\n"));
            foreach (var d in new[] { "dev", "proc", "sys", "run", "tmp", "root", "usr", "usr/lib", "usr/local", "usr/local/bin" }) TestImages.Dir(w, d);
            TestImages.File(w, "usr/lib/kw-distro", Encoding.UTF8.GetBytes("testdistro\n"));
        }
        tar.Position = 0;
        Path = System.IO.Path.Combine(Temp, "distro.erofs");
        using var file = File.OpenHandle(Path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var tree = new RootFsTree(file);
        tree.Apply(tar);
        long size = tree.Finish("kwroot", DateTimeOffset.UnixEpoch);
        RandomAccess.SetLength(file, (size + 511) / 512 * 512);
    }

    public void Dispose() => Directory.Delete(Temp, recursive: true);
}

public sealed class DistroImageTests(DistroImageFixture fixture) : IClassFixture<DistroImageFixture>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task AMachineBootsADistribution()
    {
        using var image = DistroImage.Open(fixture.Path);
        string shared = Directory.CreateDirectory(System.IO.Path.Combine(fixture.Temp, "shared-" + Guid.NewGuid())).FullName;
        File.WriteAllText(System.IO.Path.Combine(shared, "f"), "from the host\n");
        var config = new MachineConfig { Image = image, ExecTimeout = Timeout };
        config.Mounts.Add(new Mount(shared, "/data"));
        config.Programs.Add(new HostProgram("/usr/local/bin/hello", async (p, ct) =>
        {
            await p.Stdout.WriteAsync("hello from the host\n"u8.ToArray(), ct);
            return 0;
        }));
        using var m = new Machine(config);
        _ = m.RunAsync();

        // The root is the distribution's, writable over it, with the kw layer's tools.
        Assert.Equal("ID=testdistro\n", await ShAsync(m, "cat /etc/os-release"));
        Assert.Contains("name=testdistro", await ShAsync(m, "cat /run/kw-base"));
        Assert.Equal("changed\n", await ShAsync(m, "echo changed > /etc/os-release; cat /etc/os-release"));
        Assert.Equal("from the host\nhello from the host\n", await ShAsync(m, "cat /data/f; /usr/local/bin/hello"));

        // Each machine has its own changes.
        using var other = new Machine(new MachineConfig { Image = image, ExecTimeout = Timeout });
        _ = other.RunAsync();
        Assert.Equal("ID=testdistro\n", await ShAsync(other, "cat /etc/os-release"));
    }

    [Fact]
    public async Task ADistributionMachineIsRestoredWithItsImage()
    {
        using var image = DistroImage.Open(fixture.Path);
        MachineSnapshot snapshot;
        using (var m = new Machine(new MachineConfig { Image = image, ExecTimeout = Timeout }))
        {
            _ = m.RunAsync();
            await ShAsync(m, "echo saved > /root/note");
            snapshot = await m.SnapshotAsync();
        }
        using var r = Machine.Restore(snapshot, new MachineConfig { Image = image, ExecTimeout = Timeout });
        _ = r.RunAsync();
        Assert.Equal("saved\nID=testdistro\n", await ShAsync(r, "cat /root/note /etc/os-release"));
        Assert.Throws<ArgumentException>(() => Machine.Restore(snapshot));
    }

    [Fact]
    public async Task ADataDiskKeepsTheDistributionsChanges()
    {
        using var image = DistroImage.Open(fixture.Path);
        string data = System.IO.Path.Combine(fixture.Temp, "data-" + Guid.NewGuid() + ".img");
        for (int boot = 0; boot < 2; boot++)
        {
            var disk = Disk.Data(data);
            try
            {
                var config = new MachineConfig { Image = image, ExecTimeout = Timeout };
                config.Disks.Add(disk);
                using var m = new Machine(config);
                _ = m.RunAsync();
                if (boot == 0)
                {
                    // Made from the kernel's template: an ext4 file system labelled kwdata.
                    Assert.Contains("/data/distros/testdistro/upper", await ShAsync(m, "cat /proc/mounts"));
                    await ShAsync(m, "echo kept > /root/note; sync");
                }
                else
                {
                    Assert.Equal("kept\n", await ShAsync(m, "cat /root/note"));
                }
            }
            finally
            {
                disk.Stream.Dispose();
            }
        }
        Assert.Equal(4L << 30, new FileInfo(data).Length);
    }

    [Fact]
    public void AFileThatIsNoDiskIsRefused()
    {
        string path = System.IO.Path.Combine(fixture.Temp, "odd.img");
        File.WriteAllBytes(path, new byte[1000]);
        Assert.Throws<InvalidDataException>(() => DistroImage.Open(path));
        Assert.Throws<FileNotFoundException>(() => DistroImage.Open(System.IO.Path.Combine(fixture.Temp, "absent.img")));
    }

    [Fact]
    public async Task AMachineOnANetworkIsCalledByItsName()
    {
        using var m = new Machine(new MachineConfig { ExecTimeout = Timeout, Network = { Join = new MachineNetwork(), Name = "db" } });
        _ = m.RunAsync();
        Assert.Equal("db\n", await ShAsync(m, "hostname"));
    }

    [Fact]
    public async Task DistrosNameUnkernelsImages()
    {
        Assert.Equal(["alpine", "debian"], Distros.Names);
        Assert.True(Distros.IsName("debian"));
        Assert.False(Distros.IsName("debian.erofs"));
        await Assert.ThrowsAsync<ArgumentException>(() => Distros.FetchAsync("ubuntu"));
    }
}
