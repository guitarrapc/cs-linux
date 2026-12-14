using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsLinux.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>Builds small linux/arm64 images from the base initramfs's BusyBox (a static arm64 executable).</summary>
public static class TestImages
{
    public static byte[] BusyBox()
    {
        var d = LinuxWasm2Cs.KernelBundle.Initrd;
        int i = 0;
        while (i + 110 <= d.Length)
        {
            int F(int k) => Convert.ToInt32(Encoding.ASCII.GetString(d, i + 6 + 8 * k, 8), 16);
            int size = F(6), nameSize = F(11);
            string name = Encoding.ASCII.GetString(d, i + 110, nameSize - 1);
            i = (i + 110 + nameSize + 3) & ~3;
            if (name == "TRAILER!!!") break;
            if (name == "bin/busybox") return d.AsSpan(i, size).ToArray();
            i = (i + size + 3) & ~3;
        }
        throw new InvalidOperationException("the initramfs has no bin/busybox");
    }

    /// <summary>A gzip-compressed tar layer of the given entries.</summary>
    public static byte[] Layer(Action<TarWriter> write, bool zstd = false)
    {
        var ms = new MemoryStream();
        using (Stream z = zstd ? new ZstandardStream(ms, CompressionLevel.Fastest, leaveOpen: true) : new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(z, TarEntryFormat.Pax, leaveOpen: true))
            write(tar);
        return ms.ToArray();
    }

    public static void File(TarWriter tar, string name, byte[] content, int mode = 0x1A4 /* 0644 */)
    {
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content), Mode = (UnixFileMode)mode, ModificationTime = DateTimeOffset.UnixEpoch.AddDays(1) });
    }

    public static void Dir(TarWriter tar, string name, int mode = 0x1ED)
        => tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name) { Mode = (UnixFileMode)mode });

    public static void Link(TarWriter tar, string name, string target)
        => tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target });

    /// <summary>Writes an OCI image layout into dir: an index, a manifest, a configuration and the layers.</summary>
    public static void WriteLayout(string dir, object config, params byte[][] layers)
    {
        string blobs = Path.Combine(dir, "blobs", "sha256");
        Directory.CreateDirectory(blobs);
        string Blob(byte[] b)
        {
            string hex = Convert.ToHexStringLower(SHA256.HashData(b));
            System.IO.File.WriteAllBytes(Path.Combine(blobs, hex), b);
            return "sha256:" + hex;
        }
        var configBytes = JsonSerializer.SerializeToUtf8Bytes(config);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
            ["config"] = new Dictionary<string, object> { ["mediaType"] = "application/vnd.oci.image.config.v1+json", ["digest"] = Blob(configBytes), ["size"] = configBytes.Length },
            ["layers"] = layers.Select(l => new Dictionary<string, object> { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+gzip", ["digest"] = Blob(l), ["size"] = l.Length }).ToArray(),
        });
        var index = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["schemaVersion"] = 2,
            ["manifests"] = new[]
            {
                new Dictionary<string, object> { ["mediaType"] = "application/vnd.oci.image.manifest.v1+json", ["digest"] = Blob(manifest), ["size"] = manifest.Length, ["platform"] = new Dictionary<string, string> { ["architecture"] = "arm64", ["os"] = "linux" } },
            },
        });
        System.IO.File.WriteAllBytes(Path.Combine(dir, "index.json"), index);
        System.IO.File.WriteAllText(Path.Combine(dir, "oci-layout"), "{\"imageLayoutVersion\":\"1.0.0\"}");
    }

    /// <summary>The test image: BusyBox, a user "app" (uid 1000), and a few files over two layers.</summary>
    public static string Build(string root)
    {
        var busybox = BusyBox();
        var base1 = Layer(tar =>
        {
            Dir(tar, "bin");
            File(tar, "bin/busybox", busybox, 0x1ED);
            foreach (var applet in new[] { "sh", "echo", "cat", "id", "pwd", "ls", "env", "ps", "sleep", "stat", "touch", "true", "nc" })
                Link(tar, "bin/" + applet, "busybox");
            Dir(tar, "etc");
            File(tar, "etc/passwd", Encoding.UTF8.GetBytes("root:x:0:0:root:/root:/bin/sh\napp:x:1000:1000:app:/home/app:/bin/sh\n"));
            File(tar, "etc/group", Encoding.UTF8.GetBytes("root:x:0:\napp:x:1000:\n"));
            Dir(tar, "home");
            Dir(tar, "home/app");
            Dir(tar, "data");
            File(tar, "data/old", "old"u8.ToArray());
            File(tar, "data/kept", "kept"u8.ToArray());
            Dir(tar, "gone");
            File(tar, "gone/x", "x"u8.ToArray());
        });
        var layer2 = Layer(tar =>
        {
            File(tar, "data/.wh.old", []);
            File(tar, "data/new", "new in layer 2"u8.ToArray());
            File(tar, "gone/.wh..wh..opq", []);
            File(tar, "gone/y", "y"u8.ToArray());
            tar.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "data/kept2") { LinkName = "data/kept" });
        }, zstd: true);
        var config = new Dictionary<string, object>
        {
            ["architecture"] = "arm64",
            ["os"] = "linux",
            ["config"] = new Dictionary<string, object>
            {
                ["User"] = "app",
                ["Env"] = new[] { "PATH=/bin", "GREETING=hello from the image" },
                ["Entrypoint"] = new[] { "/bin/sh", "-c", "echo \"$GREETING: $*\"", "entry" },
                ["Cmd"] = new[] { "default", "args" },
                ["WorkingDir"] = "/home/app",
                ["ExposedPorts"] = new Dictionary<string, object> { ["8080/tcp"] = new { } },
                ["StopSignal"] = "SIGINT",
                ["Healthcheck"] = new Dictionary<string, object> { ["Test"] = new[] { "CMD", "true" }, ["Interval"] = 2_000_000_000L, ["Retries"] = 3 },
            },
        };
        string dir = Path.Combine(root, "layout");
        WriteLayout(dir, config, base1, layer2);
        return dir;
    }
}

public sealed class OciImageFixture : IAsyncLifetime
{
    public string Temp { get; } = Directory.CreateTempSubdirectory("cslinux-oci-").FullName;
    public OciOptions Options => new() { CacheDirectory = Path.Combine(Temp, "cache") };
    public OciImage Image { get; }
    public Machine Machine { get; }

    public OciImageFixture()
    {
        Image = OciImage.Load(TestImages.Build(Temp), Options);
        var config = new MachineConfig { Image = Image, ExecTimeout = TimeSpan.FromSeconds(60) };
        config.Programs.Add(new HostProgram("/usr/local/bin/hostprog", async (p, ct) =>
        {
            await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes($"host program as {p.Uid} in {await p.GetDirectoryAsync()}\n"), ct);
            return 0;
        }));
        Machine = new Machine(config);
    }

    public async Task InitializeAsync()
    {
        _ = Machine.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await Machine.ExecAsync(new GuestCommand("true"), cts.Token);
        Assert.True(r.ExitCode == 0, r.Stderr);
    }

    public Task DisposeAsync()
    {
        Machine.Dispose();
        Image.Dispose();
        Directory.Delete(Temp, recursive: true);
        return Task.CompletedTask;
    }
}

public sealed class OciImageTests(OciImageFixture fixture) : IClassFixture<OciImageFixture>
{
    private readonly Machine _m = fixture.Machine;

    [Fact]
    public void TheConfigurationIsRead()
    {
        var c = fixture.Image.Config;
        Assert.Equal("app", c.User);
        Assert.Equal("/home/app", c.WorkingDir);
        Assert.Equal(["8080/tcp"], c.ExposedPorts);
        Assert.Equal(2, c.StopSignal);
        Assert.Equal(["CMD", "true"], c.Healthcheck!.Test);
        Assert.Equal(TimeSpan.FromSeconds(2), c.Healthcheck.Interval);
    }

    [Fact]
    public void TheConversionIsCachedAndReopens()
    {
        var cached = Assert.Single(OciImage.List(fixture.Options));
        Assert.Equal(fixture.Image.Id, cached.Id);
        using var again = OciImage.Load(Path.Combine(fixture.Temp, "layout"), fixture.Options);
        Assert.Equal(fixture.Image.Size, again.Size);
        string file = Path.Combine(fixture.Temp, "copy.img");
        using (var f = System.IO.File.Create(file)) fixture.Image.WriteTo(f);
        using var read = OciImage.Read(file);
        Assert.Equal(fixture.Image.Config.Entrypoint, read.Config.Entrypoint);
    }

    [Fact]
    public async Task ProgramsRunAsTheImageSays()
    {
        var r = await _m.ExecAsync(new GuestCommand("sh", "-c", "id -un; pwd; echo $GREETING; echo pid=$$"));
        Assert.True(r.ExitCode == 0, r.Stderr);
        Assert.Equal("app\n/home/app\nhello from the image\n", string.Join('\n', r.Stdout.Split('\n')[..3]) + "\n");
        // The image's programs have a PID namespace of their own.
        Assert.Matches(@"pid=\d+\n$", r.Stdout);
        var root = await _m.ExecAsync(new GuestCommand("id", "-u") { User = "root", Dir = "/" });
        Assert.Equal("0\n", root.Stdout);
    }

    [Fact]
    public async Task TheEntrypointTakesCmdOrArgs()
    {
        Assert.Equal("hello from the image: default args\n", (await _m.ExecAsync(_m.EntrypointCommand())).Stdout);
        Assert.Equal("hello from the image: x\n", (await _m.ExecAsync(_m.EntrypointCommand("x"))).Stdout);
    }

    [Fact]
    public async Task LayersAndWhiteoutsAreApplied()
    {
        var r = await _m.ExecAsync(new GuestCommand("sh", "-c", "cd /data && ls; cat new; echo; ls /gone; stat -c %h kept"));
        Assert.Equal("kept\nkept2\nnew\nnew in layer 2\ny\n2\n", r.Stdout);
    }

    [Fact]
    public async Task FileOperationsAreInTheImage()
    {
        await _m.WriteFileAsync("/scratch/written", "via the file API"u8.ToArray());
        var r = await _m.ExecAsync(new GuestCommand("cat", "/scratch/written"));
        Assert.Equal("via the file API", r.Stdout);
        Assert.Equal("kept", Encoding.UTF8.GetString(await _m.ReadFileAsync("/data/kept")));
        var info = await _m.StatAsync("/home/app");
        Assert.True(info.IsDirectory);
        // The image's files change in memory only: the image is read-only.
        await _m.DeleteAsync("/scratch/written");
        Assert.False(await _m.ExistsAsync("/scratch/written"));
    }

    [Fact]
    public async Task WaitHealthyRunsTheImagesCheck()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await _m.WaitHealthyAsync(cts.Token);
    }

    [Fact]
    public async Task KillImageProgramsEndsTheOnesLeftRunning()
    {
        var started = await _m.ExecAsync(new GuestCommand("sh", "-c", "sleep 300 >/dev/null 2>&1 </dev/null & echo $!"));
        string pid = started.Stdout.Trim();
        Assert.Equal(0, (await _m.ExecAsync(new GuestCommand("sh", "-c", "kill -0 " + pid))).ExitCode);
        await _m.KillImageProgramsAsync();
        Assert.NotEqual(0, (await _m.ExecAsync(new GuestCommand("sh", "-c", "kill -0 " + pid))).ExitCode);
        // Programs start in the image as before.
        Assert.Equal("hi\n", (await _m.ExecAsync(new GuestCommand("echo", "hi"))).Stdout);
    }

    [Fact]
    public async Task HostProgramsAreInTheImage()
    {
        var r = await _m.ExecAsync(new GuestCommand("hostprog") { Env = ["PATH=/usr/local/bin:/bin"] });
        Assert.True(r.ExitCode == 0, r.Stderr);
        Assert.Equal("host program as 1000 in /home/app\n", r.Stdout);
    }
}
