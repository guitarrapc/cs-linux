using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>Machines with one host program each, /usr/local/bin/hosted, as go-linux's tests of the root package boot them.</summary>
public abstract class HostedTestBase : IDisposable
{
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
    }

    protected static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    /// <summary>A machine with one host program, /usr/local/bin/hosted.</summary>
    protected Machine Boot(Func<HostProgramProcess, CancellationToken, Task<int>> run, Action<MachineConfig>? configure = null)
    {
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) };
        config.Programs.Add(new HostProgram("/usr/local/bin/hosted", run));
        configure?.Invoke(config);
        var m = new Machine(config);
        _open.Add(m);
        _ = m.RunAsync();
        return m;
    }

    /// <summary>Runs <paramref name="script"/> as root and returns its output; a failure, or anything on its standard error, fails the test.</summary>
    protected static async Task<string> OutputAsync(Machine vm, string script)
    {
        var res = await vm.ExecAsync(new GuestCommand("sh", "-c", script) { User = "root" }, Deadline());
        Assert.True(res.ExitCode == 0 && res.Stderr.Length == 0, $"{script}: exit {res.ExitCode}, stderr {res.Stderr}");
        return res.Stdout;
    }

    /// <summary>Runs a host program as root in a machine of its own and returns what it wrote; a step that fails writes to its standard error, which fails the test.</summary>
    protected async Task<string> HostedAsync(Func<HostProgramProcess, Task> run, Action<MachineConfig>? configure = null)
        => await OutputAsync(Boot(async (p, ct) =>
        {
            try
            {
                await run(p);
                return 0;
            }
            catch (Exception e)
            {
                await p.Stderr.WriteAsync(Encoding.UTF8.GetBytes(e + "\n"), ct);
                return 1;
            }
        }, configure), "hosted");

    /// <summary>Writes a line to a host program's standard output.</summary>
    protected static Task WriteLineAsync(HostProgramProcess p, string line) => p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask();

    /// <summary>The exception <paramref name="what"/> throws, or null.</summary>
    protected static async Task<Exception?> ErrorOf(Func<Task> what)
    {
        try
        {
            await what();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }
}

/// <summary>go-linux's process_errors_test.go: what a host program's process refuses, and the errors it passes on.</summary>
public sealed class HostProgramErrorsTests : HostedTestBase
{
    /// <summary>
    /// A process refuses what cannot be a path, a program or an address of the guest before the
    /// guest is asked, as the guest's kernel would refuse it, and passes on the errors the guest's
    /// kernel gives, those this package names and the others by number.
    /// </summary>
    [Fact]
    public async Task HostProgramGetsErrorsOfWhatItAsks()
    {
        string got = await HostedAsync(async p =>
        {
            await p.CreateDirectoryAsync("/tmp/dir", (UnixFileMode)0x1ED);
            var child = await p.StartAsync(new GuestSpawn("/bin/true"));
            Assert.Equal(0, (await child.WaitAsync()).ExitCode);
            Assert.Equal(0, (await p.RunAsync(new GuestSpawn("/bin/mkfifo", "/tmp/fifo"))).ExitCode);
            // A pipe of the guest that nothing reads, which a write that must not wait cannot
            // open: ENXIO, a number this package does not name, whose text is the kernel's number.
            var noReader = await ErrorOf(() => p.OpenFileAsync("/tmp/fifo", GuestOpenFlags.WriteOnly | GuestOpenFlags.NonBlocking));
            var enxio = Assert.IsType<GuestErrnoException>(noReader);
            Assert.Equal((LinuxErrno)6, enxio.Errno);
            Assert.EndsWith("Linux error 6", enxio.Message);

            string tooLong = "/" + new string('a', 5000);
            var cases = new (string What, Func<Task> Call, LinuxErrno Want)[]
            {
                ("stat of an empty path", () => p.StatAsync(""), LinuxErrno.ENOENT),
                ("stat of a path with a NUL", () => p.StatAsync("/tmp\0"), LinuxErrno.EINVAL),
                ("stat of a path too long", () => p.StatAsync(tooLong), LinuxErrno.ENAMETOOLONG),
                ("mkdir where a directory is", () => p.CreateDirectoryAsync("/tmp/dir"), LinuxErrno.EEXIST),
                ("rename of a missing file", () => p.RenameAsync("/tmp/absent", "/tmp/other"), LinuxErrno.ENOENT),
                ("rename to an empty path", () => p.RenameAsync("/tmp/dir", ""), LinuxErrno.ENOENT),
                ("link from a path with a NUL", () => p.LinkAsync("/tmp/dir\0", "/tmp/other"), LinuxErrno.EINVAL),
                ("symlink to a path with a NUL", () => p.CreateSymbolicLinkAsync("/tmp\0", "/tmp/link"), LinuxErrno.EINVAL),
                ("symlink at an empty path", () => p.CreateSymbolicLinkAsync("/tmp", ""), LinuxErrno.ENOENT),
                ("symlink where a directory is", () => p.CreateSymbolicLinkAsync("/tmp", "/tmp/dir"), LinuxErrno.EEXIST),
                ("symlink to a target too long", () => p.CreateSymbolicLinkAsync(tooLong, "/tmp/long"), LinuxErrno.ENAMETOOLONG),
                // What does not fit a request is refused, and the process goes on.
                ("start with arguments larger than a request", () => p.StartAsync(new GuestSpawn("/bin/echo", new string('a', 2 << 20))), LinuxErrno.E2BIG),
                ("dial of an address larger than a request", () => p.DialAsync("tcp", new string('a', 2 << 20) + ":1"), LinuxErrno.E2BIG),
                ("stat after the refusals", () => p.StatAsync("/tmp/absent"), LinuxErrno.ENOENT),
                ("dial of an address with a NUL", () => p.DialAsync("tcp", "127.0.0.1:1\0", TimeSpan.FromSeconds(1)), LinuxErrno.EINVAL),
                ("start of a program with a NUL", () => p.StartAsync(new GuestSpawn("/bin/echo", "a\0b")), LinuxErrno.EINVAL),
                ("start in a directory with a NUL", () => p.StartAsync(new GuestSpawn("/bin/true") { Dir = "/\0" }), LinuxErrno.EINVAL),
                ("signal to a child already waited for", () => child.SignalAsync(15), LinuxErrno.ESRCH),
            };
            var missed = new List<string>();
            foreach (var (what, call, want) in cases)
            {
                var e = await ErrorOf(call);
                if (e is null || GuestErrnoException.ErrnoOf(e) != want) missed.Add($"{what}: {e?.GetType().Name} {e?.Message?[..Math.Min(e.Message.Length, 120)]}, want {want}");
            }
            Assert.True(missed.Count == 0, string.Join("\n", missed));
            // ENOENT is also a FileNotFoundException, as a host file's is.
            Assert.IsType<FileNotFoundException>(await ErrorOf(() => p.StatAsync("/tmp/absent")));
            await p.Stdout.WriteAsync("ok\n"u8.ToArray());
        });
        Assert.Equal("ok\n", got);
    }

    /// <summary>A file of one process is none of another's: Start refuses to give it to a child.</summary>
    [Fact]
    public async Task HostProgramCannotGiveAChildAnotherProcesssFile()
    {
        var kept = new TaskCompletionSource<GuestFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? refused = null;
        var vm = Boot(async (p, ct) =>
        {
            if (p.Args.Count > 1)
            {
                // The first run keeps a file open until the second has tried it.
                kept.SetResult(await p.OpenAsync("/etc/passwd"));
                await release.Task.WaitAsync(ct);
                return 0;
            }
            var other = await kept.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            refused = await ErrorOf(() => p.StartAsync(new GuestSpawn("/bin/true") { Stdout = other }));
            release.SetResult();
            return 0;
        });
        var keeper = vm.ExecAsync(new GuestCommand("hosted", "keep"), Deadline());
        var res = await vm.ExecAsync(new GuestCommand("hosted"), Deadline());
        Assert.Equal(0, res.ExitCode);
        Assert.Equal(0, (await keeper).ExitCode);
        Assert.True(refused is not null && GuestErrnoException.ErrnoOf(refused) == LinuxErrno.EBADF, $"Start with a file of another process: {refused}");
    }

    /// <summary>
    /// A host program's files are synced and named by how they were opened, a link's own times
    /// change with SetTimes without following it, and a working directory that was removed has no name.
    /// </summary>
    [Fact]
    public async Task HostProgramSyncsFilesAndChangesALinksTimes()
    {
        var mtime = DateTimeOffset.FromUnixTimeSeconds(1_100_000_000);
        string got = await HostedAsync(async p =>
        {
            await using (var file = await p.OpenFileAsync("/tmp/file", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create, (UnixFileMode)0x1A4))
            {
                await file.WriteAsync("synced\n"u8.ToArray());
                await file.SyncAsync();
                await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(file.Name));
            }
            await p.CreateSymbolicLinkAsync("file", "/tmp/link");
            await p.SetTimesAsync("/tmp/link", null, mtime, followLinks: false);
            var link = await p.StatAsync("/tmp/link", followLinks: false);
            var target = await p.StatAsync("/tmp/link");
            await p.CreateDirectoryAsync("/tmp/gone");
            await p.ChangeDirectoryAsync("/tmp/gone");
            await p.RemoveAsync("/tmp/gone");
            var removed = await ErrorOf(() => p.GetDirectoryAsync());
            await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(
                $" link:{link.ModifiedTime == mtime} target:{target.ModifiedTime == mtime} removed:{removed is FileNotFoundException}\n"));
        });
        Assert.Equal("/tmp/file link:True target:False removed:True\n", got);
    }

    /// <summary>ReadDirectory tells each kind of file by its entry, as Stat does by the file's mode.</summary>
    [Fact]
    public async Task HostProgramReadsEveryKindOfFile()
    {
        var vm = Boot(async (p, ct) =>
        {
            await using var dir = await p.OpenAsync("/tmp/kinds");
            var w = new StringBuilder();
            foreach (var (name, kind) in await dir.ReadDirectoryAsync())
            {
                if (name is "." or "..") continue;
                var info = await p.StatAsync("/tmp/kinds/" + name, followLinks: false);
                w.Append($"{name} {kind} {info.Kind}\n");
            }
            await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(w.ToString()), ct);
            return 0;
        });
        string got = await OutputAsync(vm, "mkdir /tmp/kinds && cd /tmp/kinds && mkfifo fifo && mknod block b 7 0 && mknod char c 1 3 && ln -s fifo link && mkdir sub && touch file && hosted | sort");
        Assert.Equal("""
            block BlockDevice BlockDevice
            char CharacterDevice CharacterDevice
            fifo Fifo Fifo
            file File File
            link SymbolicLink SymbolicLink
            sub Directory Directory

            """.ReplaceLineEndings("\n"), got);
    }

    /// <summary>A process whose program has returned is gone: whatever is asked of it fails with GuestProcessGoneException.</summary>
    [Fact]
    public async Task ProcessIsGoneWhenItsProgramReturns()
    {
        var kept = new TaskCompletionSource<HostProgramProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = Boot((p, ct) =>
        {
            kept.SetResult(p);
            return Task.FromResult(0);
        });
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("hosted"), Deadline())).ExitCode);
        var p = await kept.Task.WaitAsync(TimeSpan.FromMinutes(1));
        var cases = new (string What, Func<Task> Call)[]
        {
            ("GetDirectory", () => p.GetDirectoryAsync()),
            ("SetUmask", () => p.SetUmaskAsync((UnixFileMode)0x12)),
            ("CreatePipe", () => p.CreatePipeAsync()),
            ("Stat", () => p.StatAsync("/")),
            ("Start", () => p.StartAsync(new GuestSpawn("/bin/true"))),
            ("Dial", () => p.DialAsync("tcp", "127.0.0.1:1")),
            ("Write", () => p.Stdout.WriteAsync("x"u8.ToArray()).AsTask()),
        };
        foreach (var (what, call) in cases)
        {
            var e = await ErrorOf(call);
            Assert.True(e is GuestProcessGoneException, $"{what} of a gone process: {e}");
        }
    }
}
