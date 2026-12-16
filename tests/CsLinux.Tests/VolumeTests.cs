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
