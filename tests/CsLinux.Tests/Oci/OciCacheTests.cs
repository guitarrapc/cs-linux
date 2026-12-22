using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>A port of go-linux's oci/cache_test.go.</summary>
public sealed class OciCacheTests : OciTestBase
{
    /// <summary>The file of the cache that holds the image of an ID.</summary>
    private static string CachedFile(OciOptions o, string id)
    {
        var files = Directory.GetFiles(o.CacheDirectory!, id + ".*");
        Assert.Single(files);
        return files[0];
    }

    // go-linux's TestCacheIsInTheUsersCacheDirectory is in OciCacheHomeTests, which changes the
    // process's environment.

    // A cache directory that cannot be made fails each use of the cache, with the reason: a
    // directory cannot be made below a file.
    [Theory]
    [InlineData("Load")]
    [InlineData("Pull")]
    [InlineData("List")]
    [InlineData("FindReference")]
    [InlineData("Open")]
    [InlineData("Remove")]
    public async Task CacheDirectoryThatCannotBeMade(string use)
    {
        string file = Path.Combine(Dir, "file");
        System.IO.File.WriteAllBytes(file, []);
        var opts = new OciOptions { CacheDirectory = Path.Combine(file, "cache") };
        var image = Small("nowhere to keep");
        using var r = new TestRegistry();
        r.Add(image);
        r.Tags["team/app:v1"] = image.Blobs[image.Manifest];
        string layout = LayoutOf(Dir, image);
        Func<Task> act = use switch
        {
            "Load" => () => Task.FromResult(Load(layout, opts)),
            "Pull" => async () => Keep(await OciImage.PullAsync(r.Host + "/team/app:v1", opts)),
            "List" => () => Task.FromResult(OciImage.List(opts)),
            "FindReference" => () => Task.FromResult(OciImage.FindReference("team/app", opts)),
            "Open" => () => Task.FromResult(Keep(OciImage.Open("team/app", opts))),
            _ => () =>
            {
                OciImage.Remove("team/app", opts);
                return Task.CompletedTask;
            },
        };
        var e = await Assert.ThrowsAnyAsync<IOException>(act);
        Assert.IsNotType<FileNotFoundException>(e);
    }

    // Open and FindReference take an image by a reference Pull was given for it; Open by its ID, by
    // the start of its ID, and by its ID named as docker names one too; what the cache does not
    // have is not found.
    [Theory]
    [InlineData("cache")]
    [InlineData("cache[1]")]
    [InlineData("cache[")]
    [InlineData("*?")]
    public async Task OpenAndFindAnImageOfTheCache(string dir)
    {
        if (OperatingSystem.IsWindows() && dir == "*?") return; // no file of Windows has * or ? in its name
        var image = Small("cached");
        image = Build(Config(section: new System.Text.Json.Nodes.JsonObject { ["Env"] = new System.Text.Json.Nodes.JsonArray("PATH=/bin"), ["Cmd"] = new System.Text.Json.Nodes.JsonArray("cached") }), Layer([.. Tools(), File("content", "cached")]));
        using var r = new TestRegistry();
        r.Add(image);
        r.Tags["team/app:v1"] = image.Blobs[image.Manifest];
        string reference = r.Host + "/team/app:v1";
        var opts = new OciOptions { CacheDirectory = Path.Combine(NewDir(Dir, "d-"), dir) };
        var pulled = Keep(await OciImage.PullAsync(reference, opts));
        var images = OciImage.List(opts);
        Assert.Single(images);
        string id = images[0].Id;
        Assert.Equal([reference], images[0].References);
        foreach (var name in new[] { reference, id, id[..7], "sha256:" + id })
        {
            using (var opened = OciImage.Open(name, opts))
            {
                Assert.Equal(pulled.Size, opened.Size);
                Assert.Equal(["cached"], opened.Config.Cmd);
            }
            // FindReference takes a reference, never an ID's start.
            Assert.Equal(name == reference ? id : null, OciImage.FindReference(name, opts));
        }
        foreach (var name in new[] { "team/other:v1", "sha256:", "0123456789abcdef" })
        {
            Assert.Throws<FileNotFoundException>(() => OciImage.Open(name, opts).Dispose());
            Assert.Null(OciImage.FindReference(name, opts));
        }
        OciImage.Remove(reference, opts);
        Assert.Empty(OciImage.List(opts));
    }

    // A reference whose image's file has gone from the cache names no image there.
    [Fact]
    public async Task ReferenceOfARemovedFileIsNotCached()
    {
        var image = Small("removed behind the cache's back");
        using var r = new TestRegistry();
        r.Add(image);
        r.Tags["team/app:v1"] = image.Blobs[image.Manifest];
        string reference = r.Host + "/team/app:v1";
        var opts = NewOptions();
        (await OciImage.PullAsync(reference, opts)).Dispose();
        string id = OciImage.FindReference(reference, opts)!;
        System.IO.File.Delete(CachedFile(opts, id));
        Assert.Throws<FileNotFoundException>(() => OciImage.Open(reference, opts).Dispose());
        Assert.Null(OciImage.FindReference(reference, opts));
    }

    // The start of an ID that several images' IDs start with names none of them: Open and Remove
    // refuse it, and remove nothing.
    [Fact]
    public void StartOfSeveralIDsIsRefused()
    {
        var opts = NewOptions();
        // Of 17 images, two have IDs that start with the same hexadecimal digit.
        for (int i = 0; i < 17; i++) Load(LayoutOf(Dir, Small($"image {i}")), opts);
        var images = OciImage.List(opts);
        Assert.Equal(17, images.Count);
        string shared = images.GroupBy(i => i.Id[..1]).First(g => g.Count() > 1).Key;
        // As a reference (a pull's of an image named in hexadecimal digits) it is one the cache
        // holds nothing for.
        Assert.Null(OciImage.FindReference(shared, opts));
        var e = Assert.ThrowsAny<Exception>(() => OciImage.Open(shared, opts).Dispose());
        Assert.IsNotType<FileNotFoundException>(e);
        Assert.ThrowsAny<Exception>(() => OciImage.Remove(shared, opts));
        Assert.Equal(17, OciImage.List(opts).Count);
    }

    // A file of the cache that is not a converted image is reported, not taken for the image.
    [Fact]
    public void DamagedFileOfTheCacheIsReported()
    {
        var opts = NewOptions();
        string path = LayoutOf(Dir, Small("damaged"));
        // Populate the cache, then release the image so its backing file is no longer held open:
        // on Windows a mapped cache file could not be overwritten to damage it.
        OciImage.Load(path, opts).Dispose();
        var images = OciImage.List(opts);
        Assert.Single(images);
        System.IO.File.WriteAllText(CachedFile(opts, images[0].Id), "damaged");
        Assert.ThrowsAny<Exception>(() => Load(path, opts));
        var e = Assert.ThrowsAny<Exception>(() => OciImage.Open(images[0].Id, opts).Dispose());
        Assert.IsNotType<FileNotFoundException>(e);
    }
}

[Collection(nameof(EnvironmentChanges))]
public sealed class OciCacheHomeTests : OciTestBase
{
    // Without a directory of its own the cache is in the user's cache directory.
    [Fact]
    public void CacheIsInTheUsersCacheDirectory()
    {
        if (OperatingSystem.IsWindows()) return; // %LocalAppData% is read once by .NET
        string home = NewDir(Dir, "home-");
        var names = new[] { "HOME", "XDG_CACHE_HOME" };
        var saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", Path.Combine(home, ".cache"));
            string user = OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches") : Path.Combine(home, ".cache");
            Load(LayoutOf(Dir, Small("default cache")), new OciOptions());
            var images = OciImage.List(new OciOptions());
            Assert.Single(images);
            Assert.Single(Directory.GetFiles(Path.Combine(user, "cs-linux", "images"), images[0].Id + ".*"));
        }
        finally
        {
            for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], saved[i]);
        }
    }
}
