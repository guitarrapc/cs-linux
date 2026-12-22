using Xunit;

namespace CsLinux.Tests;

// The file-operation semantics bugs the Dec 2026 review found, now that MoveAsync and the link
// methods go through guest system calls (renameat/symlinkat/linkat) instead of BusyBox commands.
public sealed class ReviewFileOpsTests(MachineFixture fixture) : IClassFixture<MachineFixture>
{
    private Machine M => fixture.Machine;
    private static string Dir([System.Runtime.CompilerServices.CallerMemberName] string name = "") => "/tmp/fsreview-" + name;

    /// <summary>rename(2) to the same path succeeds and keeps the directory (P1-1).</summary>
    [Fact]
    public async Task MoveToTheSamePathKeepsTheDirectory()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d, parents: true);
        await M.MoveAsync(d, d);
        Assert.True(await M.ExistsAsync(d));
        Assert.Equal(GuestFileKind.Directory, (await M.StatAsync(d)).Kind);
    }

    /// <summary>A move that fails leaves the destination untouched instead of deleting it (P1-1).</summary>
    [Fact]
    public async Task AFailedMoveDoesNotDestroyTheDestination()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d + "/dest", parents: true);
        await M.WriteFileAsync(d + "/dest/keep", "data"u8.ToArray());
        // Renaming a non-existent source onto a non-empty directory must fail and keep the dest.
        await Assert.ThrowsAnyAsync<IOException>(() => M.MoveAsync(d + "/missing", d + "/dest"));
        Assert.True(await M.ExistsAsync(d + "/dest"));
        Assert.Equal("data", System.Text.Encoding.UTF8.GetString(await M.ReadFileAsync(d + "/dest/keep")));
        // Renaming a file onto a non-empty directory fails too; the directory survives.
        await M.WriteFileAsync(d + "/file", "x"u8.ToArray());
        await Assert.ThrowsAnyAsync<IOException>(() => M.MoveAsync(d + "/file", d + "/dest"));
        Assert.Equal("data", System.Text.Encoding.UTF8.GetString(await M.ReadFileAsync(d + "/dest/keep")));
    }

    /// <summary>A symbolic link at an existing directory is refused, not made inside it (P2-2).</summary>
    [Fact]
    public async Task SymbolicLinkAtAnExistingDirectoryIsRefused()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d, parents: true);
        await Assert.ThrowsAnyAsync<IOException>(() => M.CreateSymbolicLinkAsync(d, "/tmp/target"));
        // Nothing was created inside the directory.
        Assert.Empty(await M.ReadDirectoryAsync(d));
    }

    /// <summary>A hard link at a name that already exists is refused, not made inside a directory there (P2-2).</summary>
    [Fact]
    public async Task HardLinkAtAnExistingNameIsRefused()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d + "/dir", parents: true);
        await M.WriteFileAsync(d + "/file", "x"u8.ToArray());
        await Assert.ThrowsAnyAsync<IOException>(() => M.CreateHardLinkAsync(d + "/dir", d + "/file"));
        Assert.Empty(await M.ReadDirectoryAsync(d + "/dir"));
    }

    /// <summary>The ordinary paths still work through the service: a plain rename and a usable symlink.</summary>
    [Fact]
    public async Task OrdinaryMoveAndLinkStillWork()
    {
        string d = Dir();
        await M.CreateDirectoryAsync(d, parents: true);
        await M.WriteFileAsync(d + "/a", "hello"u8.ToArray());
        await M.MoveAsync(d + "/a", d + "/b");
        Assert.False(await M.ExistsAsync(d + "/a"));
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(await M.ReadFileAsync(d + "/b")));
        await M.CreateSymbolicLinkAsync(d + "/link", "b");
        Assert.Equal("b", await M.ReadLinkAsync(d + "/link"));
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(await M.ReadFileAsync(d + "/link")));
        await M.CreateHardLinkAsync(d + "/hard", d + "/b");
        Assert.Equal(2, (await M.StatAsync(d + "/b")).Links);
    }
}
