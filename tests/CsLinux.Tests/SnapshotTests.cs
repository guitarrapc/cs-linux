using System.Text;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

public sealed class SnapshotTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-snap-").FullName;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    private static MachineSnapshot RoundTrip(MachineSnapshot snapshot)
    {
        var buffer = new MemoryStream();
        snapshot.WriteTo(buffer);
        buffer.Position = 0;
        return MachineSnapshot.Read(buffer);
    }

    [Fact]
    public async Task ARestoredMachineGoesOnFromTheSnapshot()
    {
        MachineSnapshot snapshot;
        using (var m = new Machine(new MachineConfig { ExecTimeout = Timeout }))
        {
            _ = m.RunAsync();
            await ShAsync(m, "echo saved > /tmp/note; (while :; do echo x >> /tmp/ticks; sleep 1; done) >/dev/null 2>&1 &");
            snapshot = RoundTrip(await m.SnapshotAsync());
            Assert.True((ulong)snapshot.StoredBytes < snapshot.MemoryBytes);
            // What the machine does after the snapshot is not in it.
            await ShAsync(m, "echo later > /tmp/note");
        }

        // Each restored machine is a copy of its own.
        for (int i = 0; i < 2; i++)
        {
            using var r = Machine.Restore(snapshot, new MachineConfig { ExecTimeout = Timeout });
            _ = r.RunAsync();
            Assert.Equal("saved\n", await ShAsync(r, "cat /tmp/note"));
            int before = (await ShAsync(r, "cat /tmp/ticks")).Length;
            await ShAsync(r, $"echo mine-{i} > /tmp/note; sleep 2");
            Assert.Equal($"mine-{i}\n", await ShAsync(r, "cat /tmp/note"));
            // The process started before the snapshot still runs.
            Assert.True((await ShAsync(r, "cat /tmp/ticks")).Length > before);
        }
    }

    [Fact]
    public async Task AMachineTakesMoreThanOneSnapshot()
    {
        using var m = new Machine(new MachineConfig { ExecTimeout = Timeout });
        _ = m.RunAsync();
        await ShAsync(m, "echo 1 > /tmp/n");
        var first = await m.SnapshotAsync();
        await ShAsync(m, "echo 2 > /tmp/n");
        var second = await m.SnapshotAsync();
        Assert.Equal("2\n", await ShAsync(m, "cat /tmp/n"));

        using var r = Machine.Restore(first, new MachineConfig { ExecTimeout = Timeout });
        _ = r.RunAsync();
        Assert.Equal("1\n", await ShAsync(r, "cat /tmp/n"));
        // A restored machine takes snapshots too.
        await ShAsync(r, "echo 3 > /tmp/n");
        var third = await r.SnapshotAsync();
        r.Dispose();

        foreach (var (s, want) in new[] { (second, "2\n"), (third, "3\n") })
        {
            using var again = Machine.Restore(s, new MachineConfig { ExecTimeout = Timeout });
            _ = again.RunAsync();
            Assert.Equal(want, await ShAsync(again, "cat /tmp/n"));
        }
    }

    [Fact]
    public async Task AMachineInAnImageIsRestoredWithItsMountsAndPrograms()
    {
        using var image = OciImage.Load(TestImages.Build(_temp), new OciOptions { CacheDirectory = Path.Combine(_temp, "cache") });
        string shared = Directory.CreateDirectory(Path.Combine(_temp, "shared")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(_temp, "other")).FullName;
        File.WriteAllText(Path.Combine(shared, "f"), "first\n");
        File.WriteAllText(Path.Combine(other, "f"), "second\n");

        MachineConfig Config(string dir, string word)
        {
            var c = new MachineConfig { Image = image, ExecTimeout = Timeout };
            c.Mounts.Add(new Mount(dir, "/data"));
            c.Programs.Add(new HostProgram("/usr/local/bin/hello", async (p, ct) =>
            {
                await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(word + "\n"), ct);
                return 0;
            }));
            return c;
        }

        MachineSnapshot snapshot;
        using (var m = new Machine(Config(shared, "before")))
        {
            _ = m.RunAsync();
            Assert.Equal("before\nfirst\n", await ShAsync(m, "/usr/local/bin/hello; cat /data/f"));
            await ShAsync(m, "echo kept > /tmp/marker");
            snapshot = RoundTrip(await m.SnapshotAsync());
        }

        // The new config's mounts and programs take the old ones' places.
        using var r = Machine.Restore(snapshot, Config(other, "after"));
        _ = r.RunAsync();
        Assert.Equal("kept\nafter\nsecond\n", await ShAsync(r, "cat /tmp/marker; /usr/local/bin/hello; cat /data/f"));
    }

    [Fact]
    public async Task ASnapshotIsRestoredOnlyWithItsImage()
    {
        using var image = OciImage.Load(TestImages.Build(_temp), new OciOptions { CacheDirectory = Path.Combine(_temp, "cache") });
        using var m = new Machine(new MachineConfig { ExecTimeout = Timeout });
        _ = m.RunAsync();
        await ShAsync(m, "true");
        var snapshot = await m.SnapshotAsync();

        Assert.Throws<ArgumentException>(() => Machine.Restore(snapshot, new MachineConfig { Image = image }));
        Assert.Throws<ArgumentException>(() => Machine.Restore(snapshot, new MachineConfig { Network = { Join = new MachineNetwork() } }));
        Assert.Throws<InvalidOperationException>(() => new Machine(new MachineConfig()).SnapshotAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public void ABrokenSnapshotFileIsRefused()
    {
        Assert.ThrowsAny<InvalidDataException>(() => MachineSnapshot.Read(new MemoryStream(Encoding.UTF8.GetBytes("not a cs-linux snapshot file at all"))));
    }
}
