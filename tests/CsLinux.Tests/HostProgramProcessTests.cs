using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's process_test.go: what a host program does through its guest process.</summary>
public sealed class HostProgramProcessTests : HostedTestBase
{
    private const UnixFileMode Sticky = UnixFileMode.StickyBit, SetUser = UnixFileMode.SetUser;

    private static UnixFileMode Mode(string octal) => (UnixFileMode)Convert.ToInt32(octal, 8);

    [Fact]
    public async Task HostProgramSetsModesAndOwners()
    {
        string got = await HostedAsync(async p =>
        {
            async Task Show(string name)
            {
                var info = await p.StatAsync(name, followLinks: false);
                await WriteLineAsync(p, $"{name} {info.Kind} {Convert.ToString((int)info.Mode, 8)} {info.Uid}:{info.Gid}");
            }
            await p.ChangeDirectoryAsync("/tmp");
            var old = await p.SetUmaskAsync(Mode("027"));
            await WriteLineAsync(p, "umask " + Convert.ToString((int)old, 8));
            // A new file and a new directory get the mode asked for, less the umask.
            await using var @private = await p.OpenFileAsync("private", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create | GuestOpenFlags.Exclusive, Mode("600"));
            await using var shared = await p.OpenFileAsync("shared", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create | GuestOpenFlags.Exclusive, Mode("666"));
            await p.CreateDirectoryAsync("dir", Mode("777") | Sticky);
            foreach (var name in new[] { "private", "shared", "dir" }) await Show(name);
            // Modes and owners change by path and by open file. (The owner first: the kernel
            // drops the setuid bit of a file whose owner changes.)
            await p.SetOwnerAsync("private", 123, 456);
            await p.SetModeAsync("private", Mode("755") | SetUser);
            await shared.SetModeAsync(Mode("604"));
            await shared.SetOwnerAsync(-1, 7);
            // A link's own owner changes without following it, its target's by following it.
            await p.CreateSymbolicLinkAsync("dir", "link");
            await p.SetOwnerAsync("link", 5, 6, followLinks: false);
            await p.SetOwnerAsync("link", 8, -1);
            foreach (var name in new[] { "private", "shared", "dir", "link" }) await Show(name);
            Assert.IsType<FileNotFoundException>(await ErrorOf(() => p.SetModeAsync("absent", Mode("600"))));
        });
        Assert.Equal("""
            umask 22
            private File 600 0:0
            shared File 640 0:0
            dir Directory 1750 0:0
            private File 4755 123:456
            shared File 604 0:7
            dir Directory 1750 8:0
            link SymbolicLink 777 5:6

            """.ReplaceLineEndings("\n"), got);
    }

    [Fact]
    public async Task HostProgramKnowsWhoItsProcessIs()
    {
        var vm = Boot(async (p, ct) =>
        {
            // The guest's kernel names the process by the same number.
            string self = await p.ReadLinkAsync("/proc/self");
            await WriteLineAsync(p, $"pid:{self == p.Pid.ToString()} parent:{p.ParentPid} uid:{p.Uid} gid:{p.Gid}");
            return 0;
        });
        string got = await OutputAsync(vm, "hosted > /tmp/out; echo \"parent:$$\" | cat - /tmp/out");
        var lines = got.Split('\n');
        Assert.Equal($"pid:True {lines[0]} uid:0 gid:0", lines[1]);
    }

    [Fact]
    public async Task HostProgramChangesItsWorkingDirectory()
    {
        string got = await HostedAsync(async p =>
        {
            await p.CreateDirectoryAsync("/tmp/work", Mode("755"));
            await p.ChangeDirectoryAsync("/tmp/work");
            string dir = await p.GetDirectoryAsync();
            // Relative paths start there, and so do the process's children.
            await using var f = await p.OpenFileAsync("here", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create, Mode("644"));
            Assert.Equal(0, (await p.RunAsync(new GuestSpawn("ls", "/tmp/work"))).ExitCode);
            Assert.Equal(0, (await p.RunAsync(new GuestSpawn("pwd"))).ExitCode);
            await WriteLineAsync(p, "dir=" + dir);
            Assert.IsType<FileNotFoundException>(await ErrorOf(() => p.ChangeDirectoryAsync("/tmp/absent")));
        });
        Assert.Equal("here\n/tmp/work\ndir=/tmp/work\n", got);
    }

    [Fact]
    public async Task HostProgramStartsGuestPrograms()
    {
        string got = await HostedAsync(async p =>
        {
            // A child on two pipes: what the program writes to one is the child's input, and
            // the child's output comes back on the other.
            var (inRead, inWrite) = await p.CreatePipeAsync();
            var (outRead, outWrite) = await p.CreatePipeAsync();
            var child = await p.StartAsync(new GuestSpawn("sh", "-c", "tr a-z A-Z; echo \"$GREETING from $PWD\"; echo to stderr >&2; exit 3")
            {
                Env = ["PATH=/usr/bin:/bin", "GREETING=hello"],
                Dir = "/tmp",
                Stdin = inRead, Stdout = outWrite, Stderr = p.Stdout,
            });
            // The child has its ends: the program's own are closed, so that each side sees the other finish.
            await inRead.DisposeAsync();
            await outWrite.DisposeAsync();
            await inWrite.WriteAsync("piped in\n"u8.ToArray());
            await inWrite.DisposeAsync();
            string said = await new StreamReader(outRead).ReadToEndAsync();
            var status = await child.WaitAsync();
            await WriteLineAsync(p, $"{said}exit code {status.ExitCode}");
            Assert.Equal(LinuxErrno.ECHILD, GuestErrnoException.ErrnoOf((await ErrorOf(() => child.WaitAsync()))!));

            // A child that is ended by a signal.
            var sleeper = await p.StartAsync(new GuestSpawn("sleep", "1000"));
            await p.StatAsync($"/proc/{sleeper.Pid}");
            await sleeper.SignalAsync(15);
            await WriteLineAsync(p, $"signal {(await sleeper.WaitAsync()).Signal}");

            // Programs that cannot be started.
            await WriteLineAsync(p, $"absent: {await ErrorOf(() => p.StartAsync(new GuestSpawn("no-such-program"))) is FileNotFoundException}");
            await WriteLineAsync(p, $"not executable: {await ErrorOf(() => p.StartAsync(new GuestSpawn("/etc/passwd"))) is UnauthorizedAccessException}");
            await WriteLineAsync(p, $"nothing: {await ErrorOf(() => p.StartAsync(new GuestSpawn(""))) is FileNotFoundException}");
        });
        Assert.Equal("to stderr\nPIPED IN\nhello from /tmp\nexit code 3\nsignal 15\nabsent: True\nnot executable: True\nnothing: True\n", got);
    }

    /// <summary>A host program a host program starts is a process like any other: it runs on the host too.</summary>
    [Fact]
    public async Task HostProgramStartsAHostProgram()
    {
        var vm = Boot(async (p, ct) =>
        {
            if (p.Args.Count > 1)
            {
                await WriteLineAsync(p, "inner " + p.Args[1]);
                return 5;
            }
            var status = await p.RunAsync(new GuestSpawn("/usr/local/bin/hosted", "called"));
            await WriteLineAsync(p, $"outer saw exit status {status.ExitCode}");
            return 0;
        });
        Assert.Equal("inner called\nouter saw exit status 5\n", await OutputAsync(vm, "hosted"));
    }

    [Fact]
    public async Task HostProgramWaitsWithoutHoldingUpItsOtherOperations()
    {
        var vm = Boot(async (p, ct) =>
        {
            var input = new StreamReader(p.Stdin).ReadToEndAsync(ct);
            // While the read waits for input that has not come, the process's other operations go on.
            for (int i = 0; i < 50; i++) await p.StatAsync("/");
            await WriteLineAsync(p, "ready");
            await WriteLineAsync(p, "input=" + await input);
            return 0;
        });
        await using var hosted = await vm.StartProcessAsync(new GuestCommand("hosted"), Deadline());
        var said = new StreamReader(hosted.Stdout);
        Assert.Equal("ready", await said.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        // Only now does the read get its input.
        hosted.WriteStdin("typed late"u8);
        hosted.CloseStdin();
        Assert.Equal("input=typed late\n", await said.ReadToEndAsync());
        Assert.Equal(new GuestExitStatus(0, 0), await hosted.Exited);
    }

    [Fact]
    public async Task HostProgramDialsThroughTheGuestsNetwork()
    {
        using var allowed = new TcpListener(IPAddress.Loopback, 0);
        allowed.Start();
        _ = ServeAsync(allowed, "allowed\n");
        static async Task ServeAsync(TcpListener l, string body)
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var s = c.GetStream();
                _ = await s.ReadAsync(new byte[1024]);
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.0 200 OK\r\n\r\n{body}"));
            }
        }
        async Task<string> Fetch(HostProgramProcess p, string address)
        {
            GuestFile conn;
            try
            {
                conn = await p.DialAsync("tcp", address, TimeSpan.FromSeconds(5));
            }
            catch (IOException)
            {
                return "refused";
            }
            await using (conn)
            {
                await conn.WriteAsync("GET / HTTP/1.0\r\n\r\n"u8.ToArray());
                string answer = await new StreamReader(conn).ReadToEndAsync();
                return answer[(answer.IndexOf("\r\n\r\n") + 4)..].Trim();
            }
        }
        // The machine's rules decide what the program reaches: the connection is the guest's.
        // The documentation address 203.0.113.5 is carried to this process's server.
        string got = await HostedAsync(async p =>
        {
            await WriteLineAsync(p, "allowed: " + await Fetch(p, "203.0.113.5:80"));
            await WriteLineAsync(p, "another port: " + await Fetch(p, "203.0.113.5:81"));
            await WriteLineAsync(p, "another address: " + await Fetch(p, "203.0.113.6:80"));
            await WriteLineAsync(p, $"unknown network: {await ErrorOf(() => p.DialAsync("no-such-network", "x")) is not null}");
        }, config =>
        {
            config.Network.Allow.Add(new NetworkRule("203.0.113.5", 80));
            config.Network.Connect = async (to, ct) =>
            {
                var c = new TcpClient();
                await c.ConnectAsync((IPEndPoint)allowed.LocalEndpoint, ct);
                return c.GetStream();
            };
        });
        Assert.Equal("allowed: allowed\nanother port: refused\nanother address: refused\nunknown network: True\n", got);

        // A machine without a network rule reaches nothing.
        Assert.Equal("True\n", await HostedAsync(async p =>
            await WriteLineAsync(p, $"{await ErrorOf(() => p.DialAsync("tcp", "93.184.216.34:80", TimeSpan.FromSeconds(1))) is not null}")));
    }

    [Fact]
    public async Task HostProgramGetsTheKernelsErrors()
    {
        string got = await HostedAsync(async p =>
        {
            async Task Is(string what, Func<Task> call, LinuxErrno want)
                => await WriteLineAsync(p, $"{what}: {GuestErrnoException.ErrnoOf((await ErrorOf(call))!) == want}");
            var file = await p.OpenFileAsync("/tmp/file", GuestOpenFlags.WriteOnly | GuestOpenFlags.Create, Mode("644"));
            await Is("readlink of a file", () => p.ReadLinkAsync("/tmp/file"), LinuxErrno.EINVAL);
            await Is("read of a file open for writing", () => file.ReadAsync(new byte[8]).AsTask(), LinuxErrno.EBADF);
            await Is("read at an offset", () => file.ReadAtAsync(new byte[8], 0), LinuxErrno.EBADF);
            await Is("entries of a file", () => file.ReadDirectoryAsync(), LinuxErrno.ENOTDIR);
            await Is("seek in a pipe", () => p.Stdin.SeekAsync(0, SeekOrigin.Begin), LinuxErrno.ESPIPE);
            await file.DisposeAsync();
            // A closed file is refused before the guest is asked: its descriptor may be another file's by now.
            await WriteLineAsync(p, $"write to a closed file: {await ErrorOf(() => file.WriteAsync("late"u8.ToArray()).AsTask()) is ObjectDisposedException}");
            await WriteLineAsync(p, $"stat of a closed file: {await ErrorOf(() => file.StatAsync()) is ObjectDisposedException}");
            await Is("a path too long", () => p.StatAsync(string.Concat(Enumerable.Repeat("a/", 3000))), LinuxErrno.ENAMETOOLONG);
        });
        Assert.Equal("readlink of a file: True\nread of a file open for writing: True\nread at an offset: True\nentries of a file: True\n" +
            "seek in a pipe: True\nwrite to a closed file: True\nstat of a closed file: True\na path too long: True\n", got);
    }

    [Fact]
    public async Task HostProgramHasManyRequestsWaiting()
    {
        string got = await HostedAsync(async p =>
        {
            // More reads wait for input at once than the guest's end keeps ready to run side by
            // side; each gets its input in the end.
            const int count = 20;
            var pipes = new List<(GuestFile R, GuestFile W)>();
            var answers = new List<Task<string>>();
            for (int i = 0; i < count; i++)
            {
                var pipe = await p.CreatePipeAsync();
                pipes.Add(pipe);
                int n = i;
                answers.Add(Task.Run(async () => $"{n}:{await new StreamReader(pipe.Reader).ReadToEndAsync()}"));
            }
            // While they wait the process still answers.
            await p.StatAsync("/");
            for (int i = count - 1; i >= 0; i--)
            {
                await pipes[i].W.WriteAsync(Encoding.UTF8.GetBytes($"for {i}"));
                await pipes[i].W.DisposeAsync();
            }
            var seen = await Task.WhenAll(answers).WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"{i}:for {i}"), seen);
            await WriteLineAsync(p, "all read");
        });
        Assert.Equal("all read\n", got);
    }
}
