using Xunit;

namespace CsLinux.Tests;

/// <summary>Run alone: <see cref="ATemplateReadsInPlaceOfAMapping"/> turns <see cref="BootTemplates.MapFiles"/> off for the process,
/// which other tests' restores read (SnapshotRestoreTests.MachinesRestoredFromOneSnapshotShareItsMemory).</summary>
[Collection("EnvironmentChanges")]
public sealed class BootTemplateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cslinux-tmpl-").FullName;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private MachineConfig Config(string? dir = null) => new() { ExecTimeout = Timeout, BootTemplateDirectory = dir ?? Path.Combine(_dir, "templates") };

    private static async Task<string> ShAsync(Machine m, string script)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script), cts.Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public void TemplateNamesAreFnv1a128()
    {
        // FNV-1a 128 of "hello" and of nothing (its offset basis).
        Assert.Equal("e3e1efd54283d94f7081314b599d31b3", BootTemplates.Name("hello"u8));
        Assert.Equal("6c62272e07bb014262b821756295c58d", BootTemplates.Name([]));
        var a = BootTemplates.Key(new MachineConfig());
        var b = BootTemplates.Key(new MachineConfig { MemoryBytes = new MachineConfig().MemoryBytes * 2 });
        Assert.NotNull(a);
        Assert.Equal(32, a.Length);
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, BootTemplates.Key(new MachineConfig { Cpus = 2 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task MachinesOfAKindStartFromOneTemplateAndGoTheirOwnWays(int cpus)
    {
        var host = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        File.WriteAllText(Path.Combine(host, "f"), "from the host\n");
        var outputs = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            var config = Config();
            config.Cpus = cpus;
            // A mount is the machine's own: it is put in after the template resumes.
            config.Mounts.Add(new Mount(host, "/mnt/share", readOnly: true));
            using var m = new Machine(config);
            Assert.True(m.StartedFromTemplate);
            _ = m.RunAsync();
            Assert.Equal("from the host\n", await ShAsync(m, "cat /mnt/share/f"));
            Assert.Equal("", await ShAsync(m, "ls /tmp"));
            Assert.Equal($"{cpus}\n", await ShAsync(m, "nproc"));
            await ShAsync(m, $"echo {i} > /tmp/mine");
            outputs.Add(await ShAsync(m, "head -c 16 /dev/urandom | od -An -tx1"));
        }
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "templates"), "*.tmpl"));
        // Each machine's random numbers are its own, not the template's.
        Assert.NotEqual(outputs[0], outputs[1]);
    }

    [Fact]
    public async Task AProcessKeepsATemplateWhoseFileWasRemoved()
    {
        using (var first = new Machine(Config()))
        {
            _ = first.RunAsync();
            Assert.Equal("ok\n", await ShAsync(first, "echo ok"));
        }
        // Another kind's template, past the directory's limit, removes the oldest file; another process may too.
        foreach (var file in Directory.GetFiles(Path.Combine(_dir, "templates"), "*.tmpl")) File.Delete(file);
        using var m = new Machine(Config());
        Assert.True(m.StartedFromTemplate);
        _ = m.RunAsync();
        Assert.Equal("ok\n", await ShAsync(m, "echo ok"));
    }

    [Fact]
    public async Task AMachineWithoutTemplatesBoots()
    {
        var config = Config();
        config.BootTemplate = false;
        using var m = new Machine(config);
        Assert.False(m.StartedFromTemplate);
        _ = m.RunAsync();
        Assert.Equal("ok\n", await ShAsync(m, "echo ok"));
        Assert.False(Directory.Exists(Path.Combine(_dir, "templates")));
    }

    [Fact]
    public async Task AMachineWithAConsoleBootsToShowIt()
    {
        var config = Config();
        var console = new MemoryStream();
        config.Console = console;
        using var m = new Machine(config);
        Assert.False(m.StartedFromTemplate);
        _ = m.RunAsync();
        await ShAsync(m, "true");
        Assert.Contains("Linux version", System.Text.Encoding.UTF8.GetString(console.ToArray()));
    }

    [Fact]
    public async Task ADamagedTemplateIsMadeAgain()
    {
        string dir = Path.Combine(_dir, "damaged");
        using (var m = new Machine(Config(dir)))
        {
            _ = m.RunAsync();
            await ShAsync(m, "true");
        }
        string file = Assert.Single(Directory.GetFiles(dir, "*.tmpl"));
        long size = new FileInfo(file).Length;
        // Cut short, as a full disk leaves it; read by a new directory's first machine (this process keeps a directory's templates).
        string other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(other);
        using (var src = File.OpenRead(file))
        using (var dst = File.Create(Path.Combine(other, Path.GetFileName(file))))
        {
            var half = new byte[size / 2];
            src.ReadExactly(half);
            dst.Write(half);
        }
        using var again = new Machine(Config(other));
        Assert.True(again.StartedFromTemplate);
        _ = again.RunAsync();
        Assert.Equal("ok\n", await ShAsync(again, "echo ok"));
        Assert.True(new FileInfo(Path.Combine(other, Path.GetFileName(file))).Length > size / 2);
    }

    [Fact]
    public void ATemplateWithACorruptHeaderIsRefused()
    {
        // The kernel's name with a length that is none: refused as any damage is, so that it is made again.
        string file = Path.Combine(_dir, "corrupt.tmpl");
        using (var w = new BinaryWriter(File.Create(file)))
        {
            w.Write("cs-linux template\n"u8);
            w.Write(BootTemplates.Format);
            w.Write([0xff, 0xff, 0xff, 0xff, 0xff, 0xff]);
        }
        using var f = File.OpenRead(file);
        var e = Assert.Throws<InvalidDataException>(() => BootTemplates.Read(f, file));
        Assert.Contains("corrupt", e.Message);
    }

    [Fact]
    public async Task ATemplatedMachineRunsTheBlockJit()
    {
        var config = Config();
        config.Jit = GuestJit.BasicBlock;
        using var m = new Machine(config);
        Assert.True(m.StartedFromTemplate);
        _ = m.RunAsync();
        Assert.Equal("100000\n", await ShAsync(m, "i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done; echo $i"));
    }

    [Fact]
    public async Task ATemplateReadsInPlaceOfAMapping()
    {
        // Windows' way: the template's memory is read into the machine's, not mapped.
        string dir = Path.Combine(_dir, "read");
        using (var m = new Machine(Config(dir)))
        {
            _ = m.RunAsync();
            await ShAsync(m, "echo made > /tmp/x");
        }
        BootTemplates.MapFiles = false;
        try
        {
            // A new directory's first machine of the kind reads the file this one wrote.
            string other = Path.Combine(_dir, "read2");
            Directory.CreateDirectory(other);
            string file = Assert.Single(Directory.GetFiles(dir, "*.tmpl"));
            File.Copy(file, Path.Combine(other, Path.GetFileName(file)));
            using var again = new Machine(Config(other));
            Assert.True(again.StartedFromTemplate);
            _ = again.RunAsync();
            Assert.Equal("", await ShAsync(again, "ls /tmp"));
            Assert.Equal("ok\n", await ShAsync(again, "echo ok; seq 20000 | sort -r > /tmp/s; wc -l < /tmp/s >/dev/null"));
        }
        finally
        {
            BootTemplates.MapFiles = true;
        }
    }

    /// <summary>
    /// Machines that start at the same time from one template use one open file, whose stream still has what was
    /// read ahead of its header: a FileStream asked for its handle seeks back over that, and not for two at once.
    /// </summary>
    [Fact]
    public void MachinesThatStartTogetherShareATemplatesFile()
    {
        string path = Path.Combine(_dir, "shared");
        File.WriteAllBytes(path, new byte[1 << 16]);
        for (int i = 0; i < 300; i++)
        {
            using var f = File.OpenRead(path);
            f.ReadByte();
            var stored = new MachineSnapshot.StoredMemory(path, f, 0, []);
            using var together = new Barrier(4);
            var threads = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
            {
                together.SignalAndWait();
                return stored.Handle.IsInvalid;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Assert.All(threads, t => Assert.False(t.Result));
        }
    }
}
