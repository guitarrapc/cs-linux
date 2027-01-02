using System.Text;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

public sealed class VolumeTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-volume-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static async Task<string> ShAsync(Machine m, string script, string user = "root")
    {
        using var cts = new CancellationTokenSource(Timeout);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script) { User = user }, cts.Token);
        Assert.True(r.ExitCode == 0, $"{script}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task AVolumeIsMountedInTheImageAndKeptBetweenMachines()
    {
        using var image = OciImage.Load(TestImages.Build(_temp), new OciOptions { CacheDirectory = Path.Combine(_temp, "cache") });
        string file = Path.Combine(_temp, "vol.img");
        for (int boot = 0; boot < 2; boot++)
        {
            var config = new MachineConfig { Image = image, ExecTimeout = Timeout };
            config.Volumes.Add(new Volume(file, "/var/lib/state/"));
            using var m = new Machine(config);
            _ = m.RunAsync();
            if (boot == 0)
            {
                // A new volume is empty, as docker's, and its owners are the guest's.
                Assert.Equal("", await ShAsync(m, "ls -A /var/lib/state"));
                Assert.Contains(" /var/lib/state ext4 rw", await ShAsync(m, "cat /proc/mounts"));
                int app = int.Parse(await ShAsync(m, "id -u", user: "app"));
                await m.SetOwnerAsync("/var/lib/state", app, app);
                await m.SetModeAsync("/var/lib/state", (UnixFileMode)0b111_000_000);
                await ShAsync(m, "echo kept > /var/lib/state/note", user: "app");
                await m.SyncAsync();
            }
            else
            {
                Assert.Equal("kept\n", await ShAsync(m, "cat /var/lib/state/note", user: "app"));
                var info = await m.StatAsync("/var/lib/state");
                Assert.Equal(int.Parse(await ShAsync(m, "id -u", user: "app")), info.Uid);
                Assert.Equal((UnixFileMode)0b111_000_000, info.Mode & (UnixFileMode)0b111_111_111);
            }
        }
        // Sparse, from the kernel's template, labelled so that the base system does not take it for its data disk.
        Assert.Equal(4L << 30, new FileInfo(file).Length);
        using (var f = File.OpenRead(file))
        {
            var label = new byte[16];
            f.Position = 1024 + 0x78;
            f.ReadExactly(label);
            Assert.Equal(Volume.Label, Encoding.ASCII.GetString(label).TrimEnd('\0'));
        }

        var readOnly = new MachineConfig { Image = image, ExecTimeout = Timeout };
        readOnly.Volumes.Add(new Volume(file, "/v", readOnly: true));
        using var ro = new Machine(readOnly);
        _ = ro.RunAsync();
        Assert.Equal("kept\n", await ShAsync(ro, "cat /v/note"));
        using var cts = new CancellationTokenSource(Timeout);
        var write = await ro.ExecAsync(new GuestCommand("sh", "-c", "echo x > /v/other") { User = "root" }, cts.Token);
        Assert.NotEqual(0, write.ExitCode);
    }

    [Fact]
    public async Task AnEmptyVolumeTakesTheImagesFilesUnlessNoCopy()
    {
        using var image = OciImage.Load(TestImages.Build(_temp), new OciOptions { CacheDirectory = Path.Combine(_temp, "cache") });
        foreach (bool noCopy in new[] { false, true })
        {
            var config = new MachineConfig { Image = image, ExecTimeout = Timeout };
            config.Volumes.Add(new Volume(Path.Combine(_temp, $"copy-{noCopy}.img"), "/data") { NoCopy = noCopy });
            using var m = new Machine(config);
            _ = m.RunAsync();
            Assert.Equal(noCopy ? "" : "kept\nkept2\nnew\n", await ShAsync(m, "ls -A /data"));
        }
    }

    /// <summary>
    /// A volume inside of a host directory is not hidden by it, whatever order they are written in, and
    /// takes the image's files, as docker's (node_modules in an application's directory, for one).
    /// </summary>
    [Fact]
    public async Task AVolumeInsideOfAHostDirectoryIsNotHidden()
    {
        string layout = Path.Combine(_temp, "layout");
        TestImages.WriteLayout(layout, new Dictionary<string, object>
        {
            ["architecture"] = "arm64", ["os"] = "linux",
            ["config"] = new Dictionary<string, object> { ["Env"] = new[] { "PATH=/bin" }, ["Cmd"] = new[] { "/bin/sh" } },
        }, TestImages.Layer(tar =>
        {
            TestImages.Dir(tar, "bin");
            TestImages.File(tar, "bin/busybox", TestImages.BusyBox(), 0x1ED);
            foreach (var applet in new[] { "sh", "echo", "ls", "stat" }) TestImages.Link(tar, "bin/" + applet, "busybox");
            TestImages.Dir(tar, "etc");
            TestImages.File(tar, "etc/passwd", "root:x:0:0:root:/:/bin/sh\n"u8.ToArray());
            TestImages.Dir(tar, "app");
            TestImages.File(tar, "app/hidden", []);
            TestImages.Dir(tar, "app/deps", 0x1C0 /* 0700 */);
            TestImages.File(tar, "app/deps/lib", []);
        }));
        using var image = OciImage.Load(layout, new OciOptions { CacheDirectory = Path.Combine(_temp, "cache") });
        string host = Directory.CreateDirectory(Path.Combine(_temp, "host")).FullName, inner = Directory.CreateDirectory(Path.Combine(_temp, "inner")).FullName;
        File.WriteAllText(Path.Combine(host, "main"), "");
        File.WriteAllText(Path.Combine(inner, "innermost"), "");
        var config = new MachineConfig { Image = image, ExecTimeout = Timeout };
        config.Mounts.Add(new Mount(inner, "/app/deps/more"));
        config.Volumes.Add(new Volume(Path.Combine(_temp, "deps.img"), "/app/deps"));
        config.Mounts.Add(new Mount(host, "/app"));
        using var m = new Machine(config);
        _ = m.RunAsync();
        Assert.Equal("deps\nmain\n", await ShAsync(m, "ls -A /app"));
        Assert.Equal("lib\nmore\n", await ShAsync(m, "ls -A /app/deps"));
        Assert.Equal("700\n", await ShAsync(m, "stat -c %a /app/deps"));
        Assert.Equal("innermost\n", await ShAsync(m, "ls -A /app/deps/more"));
        // What the guest writes to the volume stays out of the host directory.
        await ShAsync(m, "echo x > /app/deps/note");
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(host, "deps")));
    }

    /// <summary>
    /// Volumes are filled at a place of the base system's /run, which a mount of the machine may cover, here
    /// a read-only one: with the volume inside of it, or beside it.
    /// </summary>
    [Theory]
    [InlineData("/run/cs-linux", "/run/cs-linux/vol")]
    [InlineData("/run/cs-linux", "/srv/a/b/c")]
    [InlineData("/run/cs-linux/volume-wda", "/run/cs-linux/volume-wda/vol")]
    public async Task AMountMayCoverThePlaceWhereVolumesAreFilled(string directory, string volume)
    {
        string host = Directory.CreateDirectory(Path.Combine(_temp, "covering")).FullName;
        Directory.CreateDirectory(Path.Combine(host, "vol"));
        var config = new MachineConfig { ExecTimeout = Timeout };
        config.Mounts.Add(new Mount(host, directory, readOnly: true));
        config.Volumes.Add(new Volume(Path.Combine(_temp, "covered.img"), volume));
        using var m = new Machine(config);
        _ = m.RunAsync();
        await ShAsync(m, $"echo x > {volume}/note");
        Assert.Equal("vol\n", await ShAsync(m, $"ls -A {directory}"));
        Assert.Contains($" {volume} ext4 rw", await ShAsync(m, "cat /proc/mounts"));
        Assert.Equal(["vol"], Directory.EnumerateFileSystemEntries(host, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void VolumesAreChecked()
    {
        Assert.Throws<ArgumentException>(() => new Volume(Path.Combine(_temp, "a.img"), "/"));
        Assert.Throws<ArgumentException>(() => new Volume(Path.Combine(_temp, "a.img"), "relative"));
        Assert.Throws<ArgumentException>(() => Volume.Named("../x", "/x"));
        Assert.True(Volume.IsName("pgdata"));
        Assert.False(Volume.IsName("./pgdata"));
        var config = new MachineConfig();
        config.Volumes.Add(new Volume(Path.Combine(_temp, "a.img"), "/x"));
        config.Volumes.Add(new Volume(Path.Combine(_temp, "b.img"), "/x/"));
        Assert.Throws<ArgumentException>(() => new Machine(config));
    }
}
