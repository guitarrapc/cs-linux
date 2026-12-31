using System.Formats.Tar;
using System.Text;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's machine_errors_test.go.</summary>
public sealed class MachineErrorsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cslinux-errors-").FullName;
    private readonly List<IDisposable> _open = [];

    private Machine Boot(MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        if (c.ExecTimeout == default) c.ExecTimeout = TimeSpan.FromMinutes(2);
        var m = new Machine(c);
        _open.Add(m);
        _ = m.RunAsync();
        return m;
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>The machine refuses what the kernel cannot run: less memory than the kernel takes itself, and an image that is no whole number of sectors.</summary>
    [Fact]
    public void NewRefusesWhatTheKernelCannotRun()
    {
        Assert.ThrowsAny<ArgumentException>(() => new Machine(new MachineConfig { MemoryBytes = 1 << 20 }).Dispose());
        foreach (var size in new[] { 1000, 0 })
        {
            string file = Path.Combine(_dir, $"image-{size}");
            File.WriteAllBytes(file, new byte[size]);
            Exception? e = Record.Exception(() =>
            {
                using var image = DistroImage.Open(file);
                new Machine(new MachineConfig { Image = image }).Dispose();
            });
            Assert.True(e is ArgumentException or InvalidDataException or IOException, $"an image of {size} bytes: {e}");
        }
    }

    /// <summary>The guest is dialed again soon at first and less often the longer it takes: the host's dials are not what a slow guest spends its time on.</summary>
    [Fact]
    public void SlowGuestsAreDialedLessOften()
    {
        int dials = 0;
        for (var waited = TimeSpan.Zero; waited < TimeSpan.FromMinutes(1); dials++)
        {
            var again = Machine.RedialAfter(waited);
            Assert.InRange(again, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(Math.Max(2, waited.TotalMilliseconds / 100)));
            waited += again;
        }
        Assert.InRange(dials, 100, 1000);
    }

    /// <summary>A kernel that panics stops the machine: what ran, and what comes after, fail as on a stopped machine.</summary>
    [Fact]
    public async Task KernelPanicStopsTheMachine()
    {
        var vm = Boot();
        await vm.ExecAsync(new GuestCommand("true"), Deadline());
        var crash = await Record.ExceptionAsync(() => vm.ExecAsync(new GuestCommand("sh", "-c", "echo c > /proc/sysrq-trigger") { User = "root" }, Deadline()));
        Assert.True(crash is InvalidOperationException, $"a program that crashes the kernel: {crash}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ExecAsync(new GuestCommand("true"), Deadline()));
    }

    /// <summary>A missing image file is FileNotFoundException.</summary>
    [Fact]
    public void OpenImageFileOfAMissingFile()
        => Assert.ThrowsAny<FileNotFoundException>(() => DistroImage.Open(Path.Combine(_dir, "absent.erofs")).Dispose());

    /// <summary>A closed machine refuses its services: one closed before its guest came up, one that has run a program, and one whose guest's end is in place.</summary>
    [Fact]
    public async Task ClosedMachineRefusesItsServices()
    {
        var unbooted = new Machine(new MachineConfig());
        unbooted.Dispose();
        var fresh = Boot();
        await fresh.ExecAsync(new GuestCommand("true"), Deadline());
        fresh.Dispose();
        var used = Boot();
        var archive = new MemoryStream();
        await used.CopyFromAsync("/etc/passwd", archive, Deadline());
        used.Dispose();
        foreach (var (name, vm) in new[] { ("unbooted", unbooted), ("fresh", fresh), ("used", used) })
        {
            foreach (var (op, run) in new (string, Func<Task>)[]
            {
                ("Exec", () => vm.ExecAsync(new GuestCommand("true"), Deadline())),
                ("Dial", async () => (await vm.DialAsync("tcp", "127.0.0.1:80", Deadline())).Dispose()),
                ("CopyTo", () => vm.CopyToAsync("/tmp", new MemoryStream(archive.ToArray()), Deadline())),
                ("CopyFrom", () => vm.CopyFromAsync("/etc/passwd", new MemoryStream(), Deadline())),
            })
            {
                var e = await Record.ExceptionAsync(run).WaitAsync(TimeSpan.FromMinutes(2));
                Assert.True(e is InvalidOperationException or ObjectDisposedException, $"{op} of a closed {name} machine: {e}");
            }
        }
    }

    /// <summary>What is not a path of the machine is refused before the guest is asked; a name too long, by the guest.</summary>
    [Fact]
    public async Task CopyRefusesWhatIsNoPath()
    {
        var vm = Boot();
        foreach (var name in new[] { "", "/tmp/a\0b" })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => vm.CopyToAsync(name, new MemoryStream(), Deadline()));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => vm.CopyFromAsync(name, new MemoryStream(), Deadline()));
        }
        string tooLong = "/" + new string('a', 5000);
        var to = await Record.ExceptionAsync(() => vm.CopyToAsync(tooLong, new MemoryStream(OciKit.Layer(OciKit.File("f", "x"))), Deadline()));
        var from = await Record.ExceptionAsync(() => vm.CopyFromAsync(tooLong, new MemoryStream(), Deadline()));
        Assert.True(to is IOException && from is IOException, $"a name too long: {to}; {from}");
        Assert.Contains("name too long", to!.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The guest's copy end tells the error number it failed with by its exit code, above a base;
    /// any other code, or a signal, is a failure without one, which tells how the copy's end ended.
    /// </summary>
    [Fact]
    public async Task CopyErrorNumberIsTheExitCodeAboveItsBase()
    {
        var vm = Boot();
        // The guest's end is installed by the first copy.
        await vm.CopyFromAsync("/etc/passwd", Stream.Null, Deadline());
        foreach (var (end, want) in new (string, Type)[]
        {
            ("exit 1", typeof(GuestCommandException)), ("exit 2", typeof(GuestCommandException)), ("exit 64", typeof(GuestCommandException)),
            ("exit 255", typeof(GuestCommandException)), ("kill -9 $$", typeof(GuestCommandException)),
            ("exit 66", typeof(FileNotFoundException)), ("exit 84", typeof(DirectoryNotFoundException)), ("exit 77", typeof(UnauthorizedAccessException)),
        })
        {
            var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "rm -f \"$1\" && cat > \"$1\" && chmod 755 \"$1\"", "sh", "/usr/lib/cs-linux/copy") { User = "root" }, Deadline());
            p.WriteStdin(Encoding.UTF8.GetBytes("#!/bin/sh\necho failed >&2\n" + end + "\n"));
            p.CloseStdin();
            Assert.Equal(0, (await p.Exited).ExitCode);
            await p.DisposeAsync();
            var e = await Record.ExceptionAsync(() => vm.CopyFromAsync("/etc/passwd", Stream.Null, Deadline()));
            var got = e is IOException { InnerException: UnauthorizedAccessException } ? typeof(UnauthorizedAccessException) : e?.GetType();
            Assert.True(got == want && e!.Message.Contains("failed", StringComparison.Ordinal), $"a copy end that ends with {end}: {e}");
        }
    }

    /// <summary>An archive that fails to be read is the copy's failure, also when it fails between two entries, where what the guest read looks whole.</summary>
    [Fact]
    public async Task CopyToReportsTheArchivesReadError()
    {
        var vm = Boot();
        var first = new MemoryStream();
        using (var w = new TarWriter(first, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, "a") { DataStream = new MemoryStream("a"u8.ToArray()) };
            w.WriteEntry(entry);
        }
        // Without the archive's end: the entry, and then the source's failure.
        var bytes = first.ToArray()[..1024];
        var broken = new IOException("the archive's source broke");
        var e = await Record.ExceptionAsync(() => vm.CopyToAsync("/tmp/in", new FailingAfter(bytes, broken), Deadline()));
        Assert.Same(broken, e);
        // The machine serves the next copy.
        await vm.CopyToAsync("/tmp/in", new MemoryStream(OciKit.Layer(OciKit.File("b", "b"))), Deadline());
    }

    /// <summary>A stream that fails after what it gives.</summary>
    private sealed class FailingAfter(byte[] content, Exception error) : Stream
    {
        private int _at;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at == content.Length) throw error;
            int n = Math.Min(count, content.Length - _at);
            content.AsSpan(_at, n).CopyTo(buffer.AsSpan(offset));
            _at += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
