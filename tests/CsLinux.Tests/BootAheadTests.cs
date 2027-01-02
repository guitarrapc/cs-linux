using System.Diagnostics;
using System.Runtime.CompilerServices;
using CsLinux.Oci;
using CsLinux.Tests.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests;

/// <summary>A machine that boots while its image is prepared (<see cref="OciOptions.BootAhead"/>).</summary>
public sealed class BootAheadTests : OciTestBase
{
    private MachineConfig Config() => new() { BootTemplateDirectory = Path.Combine(Dir, "templates"), ExecTimeout = TimeSpan.FromMinutes(2) };

    private OciOptions Ahead(MachineConfig config) => new() { CacheDirectory = NewDir(Dir, "cache-"), BootAhead = config };

    private string[] Templates() => Directory.Exists(Path.Combine(Dir, "templates")) ? Directory.GetFiles(Path.Combine(Dir, "templates")) : [];

    /// <summary>Runs a script in the base system, outside the image's root.</summary>
    private static async Task<string> System(Machine m, string script)
        => (await m.ExecAsync(new GuestCommand("sh", "-c", script) { User = "root", Dir = "/", Scope = GuestScope.System }, default)).Stdout;

    [Theory]
    [InlineData(1, MachineSandbox.None)]
    [InlineData(2, MachineSandbox.None)]
    [InlineData(1, MachineSandbox.Process)]
    public async Task AMachineStartsFromWhatBootedWhileItsImageWasPrepared(int cpus, MachineSandbox sandbox)
    {
        if (sandbox == MachineSandbox.Process && Sandbox.SeccompFilter.Missing() != null) return;
        var config = Config();
        (config.Cpus, config.Sandbox) = (cpus, sandbox);
        var options = Ahead(config);
        string layout = LayoutOf(Dir, TestImage());
        using (var image = OciImage.Load(layout, options))
        {
            config.Image = image;
            Assert.True(BootTemplates.Expects(config));
            using var m = Boot(image, config);
            Assert.True(m.StartedFromTemplate);
            Assert.False(BootTemplates.Expects(config));
            Assert.Equal("new\n", await Sh(m, "cat /data/replaced"));
            // The disk is the image's file system, and zeros to the size every image's disk has.
            Assert.Equal($"{OciImage.DiskBytes / 1024}\n", await System(m, "awk '$4 == \"wda\" { print $3 }' /proc/partitions"));
            Assert.Equal("4096\n0\n", await System(m, "dd if=/dev/wda bs=4096 skip=16777215 2>/dev/null > /tmp/end; wc -c < /tmp/end; tr -d '\\0' < /tmp/end | wc -c"));
        }
        Assert.Single(Templates());

        // The image is in the cache now: nothing boots for it, and the template's file is there.
        using var again = OciImage.Load(layout, options);
        config.Image = again;
        Assert.False(BootTemplates.Expects(config));
        using var second = Boot(again, config);
        Assert.True(second.StartedFromTemplate);
        Assert.Equal("new\n", await Sh(second, "cat /data/replaced"));
        Assert.Single(Templates());
    }

    /// <summary>The snapshot of the boot is large, and nothing keeps it once its one machine has it: that one's is mapped from the template's file.</summary>
    [Fact]
    public async Task WhatBootedAheadIsLetGoOnceItIsTaken()
    {
        var config = Config();
        using var image = OciImage.Load(LayoutOf(Dir, TestImage()), Ahead(config));
        config.Image = image;
        var made = Made(config);
        using var m = Boot(image, config);
        Assert.True(m.StartedFromTemplate);
        Assert.False(BootTemplates.Expects(config));
        // The timer of the entry would end a minute after the boot.
        for (var t = Stopwatch.StartNew(); made.IsAlive; await Task.Delay(50))
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.True(t.Elapsed < TimeSpan.FromSeconds(20), "the snapshot is still held");
        }
        Assert.Equal("new\n", await Sh(m, "cat /data/replaced"));

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference Made(MachineConfig config) => new(BootTemplates.Awaited(config)!.GetAwaiter().GetResult());
    }

    [Fact]
    public async Task TheImageOfTheCallerMayGoBeforeTheBootEnds()
    {
        var config = Config();
        var options = Ahead(config);
        string layout = LayoutOf(Dir, TestImage());
        OciImage.Load(layout, options).Dispose();
        using var image = OciImage.Load(layout, options);
        config.Image = image;
        Assert.True(BootTemplates.Expects(config));
        using var m = Boot(image, config);
        Assert.Equal("from the first layer\n", await Sh(m, "cat /data/keep"));
    }

    [Fact]
    public async Task AMachineOfAnotherKindBootsItsOwn()
    {
        var config = Config();
        using var image = OciImage.Load(LayoutOf(Dir, TestImage()), Ahead(config));
        config.MemoryBytes += 64UL << 20;
        config.Image = image;
        Assert.False(BootTemplates.Expects(config));
        using var m = Boot(image, config);
        Assert.Equal("new\n", await Sh(m, "cat /data/replaced"));
    }

    [Fact]
    public void AnImageThatCannotBePreparedStartsNothing()
    {
        var config = Config();
        string layout = LayoutOf(Dir, TestImage());
        foreach (var blob in Directory.GetFiles(Path.Combine(layout, "blobs", "sha256")))
            if (new FileInfo(blob).Length > 100_000) global::System.IO.File.WriteAllBytes(blob, global::System.IO.File.ReadAllBytes(blob)[..50_000]);
        var options = Ahead(config);
        Assert.ThrowsAny<Exception>(() => OciImage.Load(layout, options));
        Assert.Empty(Converted(options));
        Assert.Empty(Templates());
    }

    [Fact]
    public async Task AKindWithoutTemplatesBootsAsBefore()
    {
        var config = Config();
        config.BootTemplate = false;
        using var image = OciImage.Load(LayoutOf(Dir, TestImage()), Ahead(config));
        using var m = Boot(image, config);
        Assert.False(m.StartedFromTemplate);
        Assert.Equal("new\n", await Sh(m, "cat /data/replaced"));
    }
}
