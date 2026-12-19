using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's program_test.go: host programs as programs of the guest.</summary>
public sealed class HostProgramRunTests : HostedTestBase
{
    private static UnixFileMode Mode(string octal) => (UnixFileMode)Convert.ToInt32(octal, 8);

    private static async Task<string> Sh(Machine vm, string script)
    {
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script), Deadline());
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task HostProgramRunsAsAGuestProcess()
    {
        var vm = Boot(async (p, ct) =>
        {
            string dir = await p.GetDirectoryAsync();
            string color = p.Env.FirstOrDefault(kv => kv.StartsWith("COLOR=", StringComparison.Ordinal))?[6..] ?? "";
            await WriteLineAsync(p, $"args=[{string.Join(' ', p.Args.Select(a => $"\"{a}\""))}] dir={dir} color={color}");
            string input = await new StreamReader(p.Stdin).ReadToEndAsync(ct);
            await p.Stderr.WriteAsync(Encoding.UTF8.GetBytes($"input={input.ReplaceLineEndings("\\n")}\n"), ct);
            return 7;
        });
        // The program's name is what the shell called it by; the pipe and the redirection are the guest's.
        Assert.Equal("args=[\"hosted\" \"one\" \"two words\"] dir=/tmp color=red\ncode=7\ninput=from a pipe\\n\n",
            await Sh(vm, "cd /tmp && echo from a pipe | COLOR=red hosted one 'two words' 2>err; echo code=$?; cat err"));

        // A process of its own runs it like any program of the guest.
        await using var cmd = await vm.StartProcessAsync(new GuestCommand("/usr/local/bin/hosted"), Deadline());
        cmd.WriteStdin("typed"u8);
        cmd.CloseStdin();
        var stdout = new StreamReader(cmd.Stdout).ReadToEndAsync();
        Assert.Equal("input=typed\n", await new StreamReader(cmd.Stderr).ReadToEndAsync());
        Assert.StartsWith("args=[\"/usr/local/bin/hosted\"] ", await stdout);
        Assert.Equal(7, (await cmd.Exited).ExitCode);
    }

    [Fact]
    public async Task HostProgramWorksOnTheGuestsFiles()
    {
        var vm = Boot(async (p, ct) =>
        {
            // Relative paths start at the process's working directory.
            await p.CreateDirectoryAsync("work", Mode("755"));
            await using (var f = await p.OpenFileAsync("work/data", GuestOpenFlags.ReadWrite | GuestOpenFlags.Create | GuestOpenFlags.Exclusive, Mode("644")))
            {
                await f.WriteAsync("0123456789"u8.ToArray(), ct);
                await f.WriteAtAsync("AB"u8.ToArray(), 4);
                await f.SeekAsync(-3, SeekOrigin.End);
                string tail = await new StreamReader(f, leaveOpen: true).ReadToEndAsync(ct);
                var part = new byte[4];
                Assert.Equal(4, await f.ReadAtAsync(part, 2));
                await f.TruncateAsync(8);
                var info = await f.StatAsync();
                Assert.Equal(("789", "23AB", 8L, GuestFileKind.File), (tail, Encoding.ASCII.GetString(part), info.Size, info.Kind));
            }
            Assert.Equal(LinuxErrno.EEXIST, GuestErrnoException.ErrnoOf((await ErrorOf(() => p.OpenFileAsync("work/data", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create | GuestOpenFlags.Exclusive)))!));

            await p.CreateSymbolicLinkAsync("data", "work/link");
            await p.LinkAsync("work/data", "work/twin");
            await p.RenameAsync("work/twin", "/tmp/work/moved");
            var through = await p.StatAsync("work/link");
            var link = await p.StatAsync("work/link", followLinks: false);
            Assert.Equal(("data", GuestFileKind.File, GuestFileKind.SymbolicLink, 2), (await p.ReadLinkAsync("work/link"), through.Kind, link.Kind, through.Links));
            var when = new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);
            await p.SetTimesAsync("work/data", null, when);
            Assert.Equal(when, (await p.StatAsync("work/data")).ModifiedTime);

            await using (var dir = await p.OpenAsync("/tmp/work"))
            {
                var names = new List<string>();
                foreach (var (name, kind) in await dir.ReadDirectoryAsync())
                    if (name is not ("." or ".."))
                        names.Add($"{name}:{kind}:{(await p.StatAsync("/tmp/work/" + name, followLinks: false)).Size}");
                names.Sort(StringComparer.Ordinal);
                Assert.Equal("data:File:8 link:SymbolicLink:4 moved:File:8", string.Join(' ', names));
            }

            Assert.Equal(LinuxErrno.ENOTEMPTY, GuestErrnoException.ErrnoOf((await ErrorOf(() => p.RemoveAsync("work")))!));
            Assert.Equal(LinuxErrno.EISDIR, GuestErrnoException.ErrnoOf((await ErrorOf(() => p.UnlinkAsync("work")))!));
            Assert.Equal(LinuxErrno.ENOTDIR, GuestErrnoException.ErrnoOf((await ErrorOf(() => p.RemoveDirectoryAsync("work/data")))!));
            Assert.Equal(LinuxErrno.ELOOP, GuestErrnoException.ErrnoOf((await ErrorOf(() => p.OpenFileAsync("work/link", GuestOpenFlags.ReadOnly | GuestOpenFlags.NoFollow)))!));
            foreach (var name in new[] { "work/data", "work/link", "work/moved", "work" }) await p.RemoveAsync(name);
            Assert.IsType<FileNotFoundException>(await ErrorOf(() => p.StatAsync("work")));
            return 0;
        });
        Assert.Equal("", await Sh(vm, "cd /tmp && hosted && ls -A /tmp"));
    }

    [Fact]
    public async Task HostProgramReadsALargeDirectoryAndFile()
    {
        var vm = Boot(async (p, ct) =>
        {
            int count;
            await using (var dir = await p.OpenAsync("/tmp/many"))
                count = (await dir.ReadDirectoryAsync()).Count(e => e.Name is not ("." or ".."));
            long size;
            await using (var f = await p.OpenAsync("/tmp/big"))
            {
                var counter = new MemoryStream();
                await f.CopyToAsync(counter, ct);
                size = counter.Length;
            }
            await using (var output = await p.OpenFileAsync("/tmp/copy", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create, Mode("644")))
                await output.WriteAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("abcdefg", 1 << 19))), ct);
            await WriteLineAsync(p, $"{count} entries, {size} bytes");
            return 0;
        });
        // Names long enough that the entries need several requests, and a file and a write of more than one request each.
        Assert.Equal("3000 entries, 3145728 bytes\n3670016\nabcdefg", await Sh(vm, """
            mkdir /tmp/many && cd /tmp/many && for i in $(seq 3000); do : > "a-rather-long-name-of-a-file-number-$i"; done
            dd if=/dev/zero of=/tmp/big bs=1M count=3 2>/dev/null; hosted; wc -c < /tmp/copy; tail -c 7 /tmp/copy
            """));
    }

    [Fact]
    public async Task KilledHostProgramIsCancelled()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = Boot(async (p, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
            ended.SetResult(await ErrorOf(() => p.Stdout.WriteAsync("late"u8.ToArray()).AsTask()));
            return 0;
        });
        using var cancel = new CancellationTokenSource();
        var exec = vm.ExecAsync(new GuestCommand("hosted"), cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromMinutes(1));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exec);
        var late = await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(late is GuestProcessGoneException, $"write of a program whose process is gone: {late}");
    }

    [Fact]
    public async Task ClosedMachineCancelsItsHostPrograms()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = Boot(async (p, ct) =>
        {
            started.SetResult();
            await ct.WaitHandle.WaitOneAsync();
            ended.SetResult();
            return 0;
        });
        var exec = vm.ExecAsync(new GuestCommand("hosted"), Deadline());
        await started.Task.WaitAsync(TimeSpan.FromMinutes(1));
        vm.Dispose();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var e = await Record.ExceptionAsync(() => exec);
        Assert.True(e is InvalidOperationException or ObjectDisposedException, $"the Exec of the program: {e}");
    }

    [Fact]
    public async Task MaxHostPrograms()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = Boot(async (p, ct) =>
        {
            if (Interlocked.Increment(ref running) == 2) two.SetResult();
            await release.Task;
            return 0;
        }, c => c.MaxHostPrograms = 2);
        var first = new[] { vm.ExecAsync(new GuestCommand("hosted"), Deadline()), vm.ExecAsync(new GuestCommand("hosted"), Deadline()) };
        await two.Task.WaitAsync(TimeSpan.FromMinutes(1));
        var over = await vm.ExecAsync(new GuestCommand("hosted"), Deadline());
        Assert.True(over.ExitCode == 126 && over.Stderr.Contains("MaxHostPrograms"), $"a host program over the limit: {over}");
        release.SetResult();
        foreach (var r in await Task.WhenAll(first)) Assert.Equal(0, r.ExitCode);
        // The ended ones made room.
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("hosted"), Deadline())).ExitCode);
    }

    [Fact]
    public async Task FileThatIsNoHostProgram()
    {
        var vm = Boot((p, ct) => Task.FromResult(0));
        foreach (var script in new[]
        {
            // A file of the guest's own that starts like a program's, small and large.
            @"printf '\177go-linux-program\n/usr/bin/other\n' > /tmp/own; chmod +x /tmp/own; /tmp/own",
            @"{ printf '\177go-linux-program\n'; dd if=/dev/zero bs=1k count=64 2>/dev/null; } > /tmp/large; chmod +x /tmp/large; /tmp/large",
        })
        {
            var r = await vm.ExecAsync(new GuestCommand("sh", "-c", script), Deadline());
            Assert.True(r.ExitCode == 126 && r.Stderr.Contains("not a program of this machine's host"), $"{script}: {r}");
        }
        // A copy of a program's file is the program.
        Assert.Equal("ran\n", await Sh(vm, "cp /usr/local/bin/hosted /tmp/copy && /tmp/copy && echo ran"));
    }

    [Fact]
    public async Task ProgramFileReplacesWhatIsAtItsPath()
    {
        // /bin/hostname is a symbolic link to the base system's BusyBox: the program takes the link's place, not BusyBox's.
        var vm = Boot(async (p, ct) =>
        {
            await WriteLineAsync(p, "from the host");
            return 0;
        }, c =>
        {
            c.Programs.Add(new HostProgram("/bin/hostname", async (p, ct) =>
            {
                await WriteLineAsync(p, "from the host");
                return 0;
            }));
            c.Programs.Add(new HostProgram("/opt/tools/bin/deep", (_, _) => Task.FromResult(3)));
        });
        Assert.Equal("from the host\nbusybox works\n3\n", await Sh(vm, "hostname; busybox true && echo busybox works; /opt/tools/bin/deep; echo $?"));
    }

    [Fact]
    public async Task RestoredMachineHasTheConfigsPrograms()
    {
        static HostProgram Say(string path, string text) => new(path, async (p, ct) =>
        {
            await WriteLineAsync(p, text);
            return 0;
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) };
        config.Programs.Add(Say("/usr/bin/kept", "old kept"));
        config.Programs.Add(Say("/usr/bin/dropped", "old dropped"));
        config.Programs.Add(Say("/usr/bin/replaced", "old replaced"));
        config.Programs.Add(new HostProgram("/usr/bin/waits", async (p, ct) =>
        {
            started.TrySetResult();
            await ct.WaitHandle.WaitOneAsync();
            return 0;
        }));
        using var vm = new Machine(config);
        _ = vm.RunAsync();
        // The guest puts a file of its own where one program was, and one host program runs while the snapshot is taken.
        await vm.ExecAsync(new GuestCommand("sh", "-c", "printf '#!/bin/sh\\necho the guest own\\n' > /usr/bin/replaced; chmod +x /usr/bin/replaced; (waits; echo waits=$? > /tmp/waits) > /dev/null 2>&1 &") { User = "root" }, Deadline());
        await started.Task.WaitAsync(TimeSpan.FromMinutes(1));
        var snapshot = await vm.SnapshotAsync(Deadline());

        var next = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) };
        next.Programs.Add(Say("/usr/bin/kept", "new kept"));
        next.Programs.Add(Say("/usr/bin/added", "new added"));
        using (var restored = Machine.Restore(snapshot, next))
        {
            _ = restored.RunAsync();
            Assert.Equal("new kept\nnew added\nthe guest own\ndropped=127\nwaits=126\n", await Sh(restored, """
                kept; added; replaced; dropped 2>/dev/null; echo dropped=$?
                while [ ! -e /tmp/waits ]; do sleep 0.1; done; cat /tmp/waits
                """));
        }
        // The saved machine goes on with its own.
        Assert.Equal("old kept\nold dropped\n", await Sh(vm, "kept; dropped"));

        // A machine restored without programs runs none of the saved ones.
        using var bare = Machine.Restore(snapshot, new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) });
        _ = bare.RunAsync();
        Assert.Equal("127\n/usr/bin/replaced\n", await Sh(bare, "kept 2>/dev/null; echo $?; ls /usr/bin/kept /usr/bin/replaced 2>/dev/null; true"));
    }

    [Fact]
    public async Task HostProgramRunsWhereverItsProcessHasItsRoot()
    {
        // A process confined to a directory tree (chroot) runs a program's file there, and the program sees that tree.
        var vm = Boot(async (p, ct) =>
        {
            string dir = await p.GetDirectoryAsync();
            bool inside = await ErrorOf(() => p.StatAsync("/only-here")) is null;
            bool outside = await ErrorOf(() => p.StatAsync("/usr/local/bin/hosted")) is null;
            await WriteLineAsync(p, $"dir={dir} inside:{inside} outside:{outside}");
            return 0;
        });
        Assert.Equal("dir=/ inside:True outside:False\n", await OutputAsync(vm,
            "mkdir /tmp/root && cp /usr/local/bin/hosted /tmp/root/hosted && touch /tmp/root/only-here && chroot /tmp/root /hosted"));
    }

    [Fact]
    public void ProgramConfigIsValidatedBeforeBoot()
    {
        static Task<int> Run(HostProgramProcess p, CancellationToken ct) => Task.FromResult(0);
        Assert.Throws<ArgumentException>(() => new HostProgram("bin/tool", Run));
        Assert.Throws<ArgumentException>(() => new HostProgram("/", Run));
        Assert.Throws<ArgumentException>(() => new HostProgram("/..", Run));
        Assert.Throws<ArgumentNullException>(() => new HostProgram("/bin/tool", null!));
        var twice = new MachineConfig();
        twice.Programs.Add(new HostProgram("/bin/tool", Run));
        twice.Programs.Add(new HostProgram("/bin/../bin/tool", Run));
        Assert.Throws<ArgumentException>(() => new Machine(twice).Dispose());
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { MaxHostPrograms = -1 }).Dispose());
    }
}

internal static class WaitHandleExtensions
{
    /// <summary>Completes when the handle is signaled, without holding a thread.</summary>
    public static Task WaitOneAsync(this WaitHandle handle)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => done.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        done.Task.ContinueWith(_ => registration.Unregister(null), TaskScheduler.Default);
        return done.Task;
    }
}
