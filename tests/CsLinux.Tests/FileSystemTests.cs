using System.Text;
using Xunit;

namespace CsLinux.Tests;

public sealed class FileSystemTests(MachineFixture fixture) : IClassFixture<MachineFixture>
{
    private Machine M => fixture.Machine;

    private static string Dir([System.Runtime.CompilerServices.CallerMemberName] string name = "") => "/tmp/fs-" + name;

    [Fact]
    public async Task StatDescribesFilesDirectoriesAndLinks()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d + "/sub", parents: true);
        await M.WriteFileAsync(d + "/a.txt", "hello"u8.ToArray());
        await M.CreateSymbolicLinkAsync(d + "/link", "a.txt");

        var file = await M.StatAsync(d + "/a.txt");
        Assert.Equal(GuestFileKind.File, file.Kind);
        Assert.Equal(5, file.Size);
        Assert.Equal("a.txt", file.Name);
        Assert.Equal(0, file.Uid);

        Assert.Equal(GuestFileKind.Directory, (await M.StatAsync(d + "/sub")).Kind);
        Assert.Equal(GuestFileKind.File, (await M.StatAsync(d + "/link")).Kind);
        var link = await M.StatAsync(d + "/link", followLinks: false);
        Assert.Equal(GuestFileKind.SymbolicLink, link.Kind);
        Assert.Equal("a.txt", await M.ReadLinkAsync(d + "/link"));
    }

    [Fact]
    public async Task ReadDirectoryListsEntriesSortedEvenWithOddNames()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d, parents: true);
        await M.WriteFileAsync(d + "/b", "1"u8.ToArray());
        await M.WriteFileAsync(d + "/a b", "22"u8.ToArray());
        await M.WriteFileAsync(d + "/new\nline", "333"u8.ToArray());
        await M.CreateDirectoryAsync(d + "/c");
        await M.CreateSymbolicLinkAsync(d + "/dangling", "nowhere");

        var entries = await M.ReadDirectoryAsync(d);
        Assert.Equal(["a b", "b", "c", "dangling", "new\nline"], entries.Select(e => e.Name));
        Assert.Equal(2, entries[0].Size);
        Assert.Equal(GuestFileKind.Directory, entries[2].Kind);
        Assert.Equal(GuestFileKind.SymbolicLink, entries[3].Kind);
        Assert.Equal(3, entries[4].Size);
        Assert.Equal(d + "/b", entries[1].Path);
        Assert.Empty(await M.ReadDirectoryAsync(d + "/c"));
    }

    [Fact]
    public async Task ChangesFilesInPlace()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, parents: true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, (await M.StatAsync(d)).Mode);

        await M.WriteFileAsync(d + "/f", "content"u8.ToArray());
        await M.SetModeAsync(d + "/f", UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.SetUser);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.SetUser, (await M.StatAsync(d + "/f")).Mode);

        await M.SetOwnerAsync(d + "/f", 1000, 1001);
        var st = await M.StatAsync(d + "/f");
        Assert.Equal((1000, 1001), (st.Uid, st.Gid));

        var t = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await M.SetTimesAsync(d + "/f", t.AddDays(1), t);
        st = await M.StatAsync(d + "/f");
        Assert.Equal(t, st.ModifiedTime);
        Assert.Equal(t.AddDays(1), st.AccessTime);

        await M.CreateHardLinkAsync(d + "/hard", d + "/f");
        Assert.Equal(2, (await M.StatAsync(d + "/f")).Links);

        await M.MoveAsync(d + "/f", d + "/g");
        Assert.False(await M.ExistsAsync(d + "/f"));
        Assert.Equal("content", Encoding.UTF8.GetString(await M.ReadFileAsync(d + "/g")));

        await M.DeleteAsync(d + "/g");
        Assert.False(await M.ExistsAsync(d + "/g"));
        await Assert.ThrowsAnyAsync<IOException>(() => M.DeleteAsync(d)); // not empty: "hard" is left
        await M.DeleteAsync(d, recursive: true);
        Assert.False(await M.ExistsAsync(d));
        await M.DeleteAsync(d, recursive: true); // nothing there: no error
    }

    [Fact]
    public async Task ErrorsAreDotNetExceptions()
    {
        string d = Dir();
        await Assert.ThrowsAsync<FileNotFoundException>(() => M.StatAsync(d + "/missing"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => M.ReadDirectoryAsync(d + "/missing"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => M.ReadFileAsync(d + "/missing"));
        await M.WriteFileAsync(d + "/file", "x"u8.ToArray());
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => M.ReadDirectoryAsync(d + "/file"));
        await Assert.ThrowsAnyAsync<IOException>(() => M.CreateDirectoryAsync(d + "/file"));
        await Assert.ThrowsAnyAsync<IOException>(() => M.ReadLinkAsync(d + "/file"));
    }

    [Fact]
    public async Task WaitForReturnsOnceAServerListens()
    {
        var wait = M.WaitForAsync("tcp", "127.0.0.1:7070");
        await Task.Delay(500);
        Assert.False(wait.IsCompleted);
        await using var server = await M.StartProcessAsync(new GuestCommand("nc", "-l", "-p", "7070"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await wait.WaitAsync(cts.Token);
    }
}
