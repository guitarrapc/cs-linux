using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>Host-side fixes that follow go-linux's (erofs, the host directory's file system).</summary>
public sealed class HostFixesTests
{
    private static ErofsNode Tree(string name) => new()
    {
        Mode = Erofs.ModeDirectory | 0x1ED,
        Entries = new()
        {
            ["sub"] = new ErofsNode { Mode = Erofs.ModeDirectory | 0x1ED, Entries = new() { [name] = new ErofsNode { Mode = Erofs.ModeSymlink | 0x1FF, Target = "x" } } },
            ["link"] = new ErofsNode { Mode = Erofs.ModeSymlink | 0x1FF, Target = "sub" },
        },
    };

    private static byte[] Build(Func<ErofsBuilder, long> finish)
    {
        string path = Path.GetTempFileName();
        try
        {
            long size;
            using (var file = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite))
            using (var b = new ErofsBuilder(file))
                size = finish(b);
            return File.ReadAllBytes(path).AsSpan(0, (int)size).ToArray();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnErofsFinishThatFailsLeavesNothingOnTheTreeForTheNext()
    {
        var built = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var fresh = Build(b => b.Finish(Tree("ok"), "t", built));
        var retried = Build(b =>
        {
            var root = Tree("a/b");
            Assert.Throws<ErofsUnrepresentableException>(() => b.Finish(root, "t", built));
            var sub = root.Entries!["sub"];
            sub.Entries!["ok"] = sub.Entries["a/b"];
            sub.Entries.Remove("a/b");
            return b.Finish(root, "t", built);
        });
        Assert.Equal(fresh, retried);
    }

    [Fact]
    public void SetAttrMakesAReadOnlyFileWritableAndTruncatesItInOneRequest()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var fs = new HostDirFs(dir);
            string ro = Path.Combine(dir, "ro"), rw = Path.Combine(dir, "rw");
            File.WriteAllText(ro, "content");
            File.WriteAllText(rw, "content");
            if (OperatingSystem.IsWindows()) File.SetAttributes(ro, FileAttributes.ReadOnly);
            else File.SetUnixFileMode(ro, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            // Granting write comes before the truncation; taking it away comes after.
            fs.SetAttr("/ro", new P9SetAttr(0x1A4, 0, null, null));
            Assert.Equal(0, new FileInfo(ro).Length);
            fs.SetAttr("/rw", new P9SetAttr(0x124, 0, null, null));
            Assert.Equal(0, new FileInfo(rw).Length);
            if (OperatingSystem.IsWindows()) Assert.True(File.GetAttributes(rw).HasFlag(FileAttributes.ReadOnly));
            else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(rw));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }
}
