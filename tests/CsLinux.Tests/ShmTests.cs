using Xunit;

namespace CsLinux.Tests;

/// <summary>Shared memory (kwshm): the host reads and writes the guest's shmem files in place.</summary>
public sealed class ShmTests
{
    private static async Task<(Machine Machine, Task<MachineExit> Run)> Boot(bool shm, int cpus = 1)
    {
        var m = new Machine(new MachineConfig { Shm = shm, Cpus = cpus, ExecTimeout = TimeSpan.FromSeconds(60) });
        var run = m.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await m.ExecAsync(new GuestCommand("true"), cts.Token);
        return (m, run);
    }

    [Fact]
    public async Task NoDeviceWithoutTheOption()
    {
        var (m, _) = await Boot(false);
        using var _m = m;
        Assert.Null(m.Shm);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "test -e /dev/kwshm || echo none"));
        Assert.Equal("none\n", r.Stdout);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OpenReadWriteRefreshClose(int cpus)
    {
        var (m, _) = await Boot(true, cpus);
        using var _m = m;
        var shm = m.Shm!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "test -c /dev/kwshm && echo dev"), cts.Token);
        Assert.Equal("dev\n", r.Stdout);
        Assert.True(shm.Ready);

        // A file of three pages and a bit, with a marker at each page's start.
        await m.ExecAsync(new GuestCommand("sh", "-c",
            "head -c 12300 /dev/zero > /dev/shm/t; for i in 0 1 2 3; do printf \"p$i\" | dd of=/dev/shm/t bs=1 seek=$((i*4096)) conv=notrunc 2>/dev/null; done"), cts.Token);
        var info = await shm.OpenAsync("t", cts.Token);
        Assert.Equal(12300, info.Size);
        Assert.True(info.Writable);
        Assert.False(info.Guest);
        Assert.Equal(info, shm.Info(info.Id));

        var all = new byte[20000];
        Assert.Equal(12300, shm.Read(info.Id, 0, all));
        for (int i = 0; i < 4; i++) Assert.Equal($"p{i}", System.Text.Encoding.ASCII.GetString(all, i * 4096, 2));
        // A read across a page boundary, and one past the end.
        var two = new byte[4];
        Assert.Equal(4, shm.Read(info.Id, 4094, two));
        Assert.Equal(new byte[] { 0, 0, (byte)'p', (byte)'1' }, two);
        Assert.Equal(0, shm.Read(info.Id, 12300, two));

        // The host's write is the file's content in the guest.
        Assert.Equal(5, shm.Write(info.Id, 8190, "hello"u8));
        r = await m.ExecAsync(new GuestCommand("sh", "-c", "dd if=/dev/shm/t bs=1 skip=8190 count=5 2>/dev/null"), cts.Token);
        Assert.Equal("hello", r.Stdout);

        // Growing the file makes the export stale until a refresh takes the new pages.
        Assert.False(await shm.IsStaleAsync(info.Id, cts.Token));
        await m.ExecAsync(new GuestCommand("sh", "-c", "head -c 5000 /dev/zero >> /dev/shm/t"), cts.Token);
        Assert.True(await shm.IsStaleAsync(info.Id, cts.Token));
        Assert.True(await shm.RefreshAsync(info.Id, cancellationToken: cts.Token));
        var refreshed = shm.Info(info.Id)!.Value;
        Assert.Equal(17300, refreshed.Size);
        Assert.True(refreshed.Generation > info.Generation);
        var five = new byte[5];
        Assert.Equal(5, shm.Read(info.Id, 8190, five));
        Assert.Equal("hello"u8.ToArray(), five);

        await Assert.ThrowsAsync<InvalidOperationException>(() => m.SnapshotAsync(cts.Token));
        await shm.CloseAsync(info.Id, cts.Token);
        Assert.Null(shm.Info(info.Id));
        Assert.Throws<ShmException>(() => shm.Read(info.Id, 0, two));
    }

    [Fact]
    public async Task CreateAndMissingFile()
    {
        var (m, _) = await Boot(true);
        using var _m = m;
        var shm = m.Shm!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var e = await Assert.ThrowsAsync<ShmException>(() => shm.OpenAsync("absent", cts.Token));
        Assert.Equal(2, e.Errno);
        await Assert.ThrowsAsync<ArgumentException>(() => shm.OpenAsync("a/b"));

        var info = await shm.CreateAsync("made", 10000, cancellationToken: cts.Token);
        Assert.Equal(10000, info.Size);
        shm.Write(info.Id, 9995, "end!!"u8);
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "stat -c %s /dev/shm/made; tail -c 5 /dev/shm/made"), cts.Token);
        Assert.Equal("10000\nend!!", r.Stdout);
    }
}
