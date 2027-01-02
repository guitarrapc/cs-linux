using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CsLinux.Cli;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Cli;

/// <summary>
/// cslinux run in a process of its own, as a user runs it (go-linux's cmd/golinux tests'
/// <c>command</c>), with a home and a cache of the test's own.
/// </summary>
internal sealed class CliRun : IDisposable
{
    public string Home { get; } = Directory.CreateTempSubdirectory("cslinux-cli-").FullName;

    /// <summary>The CLI's assembly, which the test project's reference to it puts beside the tests.</summary>
    private static readonly string Cli = Path.Combine(AppContext.BaseDirectory, "cslinux.dll");

    public ProcessStartInfo StartInfo(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(Cli);
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["HOME"] = Home;
        info.Environment["XDG_CACHE_HOME"] = Path.Combine(Home, ".cache");
        info.Environment["LocalAppData"] = Path.Combine(Home, "AppData", "Local");
        info.Environment.Remove("CSLINUX_IMAGE_CACHE");
        info.Environment.Remove("TERM");
        return info;
    }

    /// <summary>Runs cslinux with args and stdin; returns its exit code and output.</summary>
    public (int Code, string Stdout, string Stderr) Run(string stdin, params string[] args) => Run(StartInfo(args), stdin);

    public static (int Code, string Stdout, string Stderr) Run(ProcessStartInfo info, string stdin = "")
    {
        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        if (!p.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"cslinux {string.Join(' ', info.ArgumentList.Skip(1))} did not end");
        }
        return (p.ExitCode, stdout.Result, stderr.Result);
    }

    /// <summary>The test image as an OCI image layout, a path cslinux takes for an image.</summary>
    public string TestImage() => OciKit.LayoutOf(OciKit.NewDir(Home, "layout-"), OciKit.TestImage());

    public void Dispose()
    {
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>go-linux's cmd/golinux tests of the parsers of run's options (main_test.go).</summary>
public class CliArgsTests
{
    [Fact]
    public void HintForAndroidOnOneCpu()
    {
        string[] android = ["/init", "qemu=1", "androidboot.hardware=redroid"];
        Assert.Contains("--cpus 2", CliArgs.AndroidHint(true, 1, android), StringComparison.Ordinal);
        Assert.Null(CliArgs.AndroidHint(true, 4, android));
        Assert.Null(CliArgs.AndroidHint(false, 1, android));
        Assert.Null(CliArgs.AndroidHint(true, 1, ["/sbin/init"]));
        Assert.Null(CliArgs.AndroidHint(true, 1, null));
    }

    [Fact]
    public void HintForAShellWithoutNetwork()
    {
        // `cslinux --image debian -t` runs the image's bash: apt there needs --allow, as at the console.
        foreach (var program in new[] { ["bash"], ["/bin/bash"], ["/bin/sh", "-l"], ["sh", "-i"], ["apt-get", "install", "procps"], (string[]?)null })
        {
            Assert.True(CliArgs.Hint(false, false, program) is string h && h.Contains("--allow", StringComparison.Ordinal), string.Join(' ', program ?? ["(console)"]));
            Assert.Null(CliArgs.Hint(false, true, program));
        }
        // A program or a shell given a command or a script says nothing.
        foreach (var program in new[] { ["sh", "-c", "ls"], ["bash", "-lc", "ls"], ["bash", "run.sh"], ["nginx", "-g", "daemon off;"], new[] { "python3" } })
            Assert.Null(CliArgs.Hint(false, false, program));
    }

    /// <summary>A whole number is that many guest CPUs; a fraction limits their processor time too, on as many as it takes.</summary>
    [Fact]
    public void ParseCpus()
    {
        Assert.Equal((2, null), CliArgs.Cpus("2"));
        Assert.Equal((2, null), CliArgs.Cpus("2.0"));
        Assert.Equal((2, 1.5), CliArgs.Cpus("1.5"));
        Assert.Equal((1, 0.5), CliArgs.Cpus(".5"));
        foreach (string s in new[] { "", "two", "1,5", "1e400", "NaN" }) Assert.Throws<FormatException>(() => CliArgs.Cpus(s));
    }

    [Fact]
    public void ParsePort()
    {
        foreach (var (spec, network, host, guest) in new[]
        {
            ("8080:80", "tcp", "127.0.0.1:8080", "127.0.0.1:80"),
            ("0:5432", "tcp", "127.0.0.1:0", "127.0.0.1:5432"),
            ("0.0.0.0:8080:80", "tcp", "0.0.0.0:8080", "127.0.0.1:80"),
            ("[::1]:8080:80", "tcp", "[::1]:8080", "127.0.0.1:80"),
            ("5353:53/udp", "udp", "127.0.0.1:5353", "127.0.0.1:53"),
            ("127.0.0.1:1:2/tcp", "tcp", "127.0.0.1:1", "127.0.0.1:2"),
        })
        {
            var (n, h, g) = CliArgs.ParsePublish(spec);
            Assert.True((n, h.ToString(), g) == (network, host, guest), $"{spec}: {n} {h} {g}");
        }
        foreach (var spec in new[] { "", "80", "a:80", "80:b", "8080:0", "8080:80/sctp", ":8080:80", "70000:80" })
            Assert.ThrowsAny<Exception>(() => CliArgs.ParsePublish(spec));
    }

    [Fact]
    public void ParseVolume()
    {
        // As docker's: a relative path (./ or ../) is made absolute. A host directory must be
        // there (go-linux's takes any path).
        string root = Directory.CreateTempSubdirectory("cslinux-volume-").FullName;
        try
        {
            string host = Directory.CreateDirectory(Path.Combine(root, "host", "dir")).FullName;
            string relative = Path.GetRelativePath(Environment.CurrentDirectory, host);
            // (On another drive than the working directory's, the "relative" path is absolute.)
            if (!relative.StartsWith('.') && !Path.IsPathRooted(relative)) relative = "./" + relative;
            foreach (var (spec, guest, readOnly) in new[]
            {
                (host + ":/data", "/data", false),
                (relative + ":/data:ro", "/data", true),
                (host + ":/data:rw", "/data", false),
                (host + ":/data:ro", "/data", true),
            })
            {
                var m = Assert.IsType<Mount>(CliArgs.ParseVolume(spec));
                Assert.True((m.HostPath, m.GuestPath, m.ReadOnly) == (host, guest, readOnly), $"{spec}: {m.HostPath} {m.GuestPath} {m.ReadOnly}");
            }
            foreach (var spec in new[] { "", host, host + ":relative", ":/data", ":/data:ro", host + ":ro", host + ":/data:x", host + ":/b:ro:more", host + ":/b:/c", host + ":ro:/b", root + "/missing:/data" })
                Assert.ThrowsAny<ArgumentException>(() => CliArgs.ParseVolume(spec));
            // Unlike golinux, a name that is no directory names a volume: a disk of its own.
            var v = Assert.IsType<Volume>(CliArgs.ParseVolume("a-volume:/data"));
            Assert.Equal("/data", v.GuestPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AllowRule()
    {
        foreach (var spec in new[] { "*", "example.com", "example.com:443", "*.example.com:80" })
            CliArgs.ParseRule("--allow", spec, false);
        foreach (var spec in new[] { "", ":443", "example.com:0", "example.com:https" })
        {
            var e = Record.Exception(() => CliArgs.ParseRule("--allow", spec, false));
            Assert.True(e is ArgumentException, $"{spec}: read as a rule");
        }
    }
}

/// <summary>go-linux's cmd/golinux tests of the command as a whole (usage, version, run, images).</summary>
public class CliTests
{
    private const string Usage = "usage: cslinux run [options] <image> [args...]";

    /// <summary>
    /// The first argument names a subcommand; one it does not have, or one without what it needs,
    /// tells how it is used and ends with 2. Unlike golinux's, no argument boots the console.
    /// </summary>
    [Fact]
    public void MainRunsTheSubcommandItIsGiven()
    {
        using var cli = new CliRun();
        foreach (var (args, code, stdout, usage) in new (string[], int, string, bool)[]
        {
            (["build", "."], 2, "", true),
            (["pull"], 2, "", true),
            (["rmi"], 2, "", true),
            (["run"], 2, "", true),
            (["save", "alpine"], 2, "", true),
            (["dockerd", "-h"], 0, Usage, false),
            (["images"], 0, "IMAGE ID SIZE CONVERTED REFERENCES", false),
            (["-m", "1", "-c", "true"], 1, "", false),
        })
        {
            var (c, o, e) = cli.Run("", args);
            string told = string.Join(' ', o.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            bool fine = c == code && (stdout == "" ? o == "" : told.StartsWith(stdout, StringComparison.Ordinal))
                && (!usage || e.Contains(Usage, StringComparison.Ordinal)) && (code == 0 || e.StartsWith("cslinux: ", StringComparison.Ordinal));
            Assert.True(fine, $"cslinux {string.Join(' ', args)}: exit code {c}, stdout {o}, stderr {e}");
        }
    }

    /// <summary>Without a command the console boots the kernel on this side's terminal: its shell reads stdin, and exit stops the machine.</summary>
    [Fact]
    public void ConsoleBootsTheKernelOnTheTerminal()
    {
        using var cli = new CliRun();
        var (code, stdout, stderr) = cli.Run("echo hi from the $((40+2)) console\nexit\n");
        Assert.True(code == 0 && stdout.Contains("Linux version", StringComparison.Ordinal) && stdout.Contains("hi from the 42 console", StringComparison.Ordinal),
            $"exit code {code}, stdout {stdout}, stderr {stderr}");
    }

    /// <summary>A kernel panic ends the command with 125 and the panic's message.</summary>
    [Fact]
    public void ConsoleEndsWithAKernelPanic()
    {
        using var cli = new CliRun();
        var (code, _, stderr) = cli.Run("", "-u", "root", "-c", "echo c > /proc/sysrq-trigger");
        Assert.True(code == 125 && stderr.Contains("cslinux: kernel panic: sysrq triggered crash", StringComparison.Ordinal), $"exit code {code}, stderr {stderr}");
    }

    /// <summary>What it cannot boot it tells, with 1 (a file that is not there, too little memory).</summary>
    [Fact]
    public void ConsoleRefusesWhatItCannotBoot()
    {
        using var cli = new CliRun();
        foreach (var args in new[] { new[] { "--initrd", Path.Combine(cli.Home, "no-such-initrd") }, ["-m", "1"], ["--disk", Path.Combine(cli.Home, "no-such-disk")] })
        {
            var (c, o, e) = cli.Run("", args);
            Assert.True(c == 1 && o == "" && e.StartsWith("cslinux: ", StringComparison.Ordinal), $"cslinux {string.Join(' ', args)}: exit code {c}, stdout {o}, stderr {e}");
        }
    }

    /// <summary>A -p port another program has is told, not an unhandled exception: 125 with a program (docker run's own failures), 1 at the console.</summary>
    [Fact]
    public void APublishedPortThatIsTakenIsTold()
    {
        using var cli = new CliRun();
        using var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        string port = $"{((System.Net.IPEndPoint)taken.LocalEndpoint).Port}:80";
        foreach (var (args, code) in new (string[], int)[] { (["-p", port, "-c", "true"], 125), (["-p", port], 1) })
        {
            var (c, _, e) = cli.Run("", args);
            Assert.True(c == code && e.Contains("cslinux: -p 127.0.0.1:", StringComparison.Ordinal) && !e.Contains("   at ", StringComparison.Ordinal),
                $"cslinux {string.Join(' ', args)}: exit code {c}, stderr {e}");
        }
    }

    /// <summary>On Linux run puts the engine in a process of its own by default, and says where it does not; no other command changes.</summary>
    [Fact]
    public async Task RunHasTheProcessSandboxByDefault()
    {
        if (!OperatingSystem.IsLinux() || CsLinux.Sandbox.SeccompFilter.Missing() is not null) return;
        using var cli = new CliRun();
        string image = cli.TestImage();
        foreach (var (args, env, walled, told) in new (string[], string?, bool, string)[]
        {
            (["run", image, "echo up; cat"], null, true, ""),
            (["run", "--sandbox=none", image, "echo up; cat"], null, false, ""),
            (["run", image, "echo up; cat"], "none", false, ""),
            (["run", "--deterministic", image, "echo up; cat"], null, false, "without the process sandbox: --deterministic"),
            (["-c", "echo up; cat"], null, false, ""),
            (["--sandbox", "-c", "echo up; cat"], null, true, ""),
        })
        {
            var info = cli.StartInfo(args);
            info.Environment.Remove("CSLINUX_SANDBOX");
            if (env is not null) info.Environment["CSLINUX_SANDBOX"] = env;
            using var p = Process.Start(info)!;
            var stderr = p.StandardError.ReadToEndAsync();
            string? up = await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1));
            // The engine is a child of the CLI's process.
            string children = string.Concat(Directory.GetDirectories($"/proc/{p.Id}/task").Select(t =>
            {
                try { return File.ReadAllText(t + "/children"); }
                catch (IOException) { return ""; }
            }));
            p.StandardInput.Close();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            string e = await stderr;
            Assert.True(up == "up" && p.ExitCode == 0 && walled == (children.Trim().Length > 0) && (told == "" ? e == "" : e.Contains(told, StringComparison.Ordinal)),
                $"cslinux {string.Join(' ', args)}: exit code {p.ExitCode}, stdout {up}, stderr {e}, children {children}");
        }
        // Asked for, it is never left out.
        var (code, _, no) = cli.Run("", "run", "--sandbox", "--deterministic", image, "true");
        Assert.True(code == 1 && no.Contains("Deterministic does not work with MachineSandbox.Process", StringComparison.Ordinal), $"exit code {code}, stderr {no}");
    }

    [Fact]
    public void VersionPrintsCslinuxsVersion()
    {
        using var cli = new CliRun();
        var (code, stdout, stderr) = cli.Run("", "version");
        Assert.True(code == 0 && stdout.StartsWith("cslinux ", StringComparison.Ordinal) && stdout.Trim().Length > "cslinux".Length && stderr == "",
            $"{code} {stdout} {stderr}");
    }

    [Fact]
    public void RunGivesTheProgramItsInputAndOutput()
    {
        using var cli = new CliRun();
        var (code, stdout, stderr) = cli.Run("typed\n", "run", "-i", "-e", "ADDED=by the flag", "-w", "/tmp", "-u", "root", cli.TestImage(),
            "read line; echo \"got $line as $(id -un) in $(pwd) with $ADDED\"; echo to stderr >&2; exit 3");
        Assert.True(code == 3 && stdout == "got typed as root in /tmp with by the flag\n" && stderr == "to stderr\n",
            $"exit code {code}, stdout {stdout}, stderr {stderr}");
    }

    /// <summary>
    /// The program is the image's entrypoint with its arguments or those given, or the one
    /// --entrypoint names; run ends as it does, with 128 and the signal for one a signal ended.
    /// </summary>
    [Fact]
    public void RunEndsAsTheProgramDoes()
    {
        using var cli = new CliRun();
        string image = cli.TestImage();
        foreach (var (args, code, stdout) in new (string[], int, string)[]
        {
            ([image], 0, "default arguments\n"),
            (["--entrypoint", "echo", image, "a", "b"], 0, "a b\n"),
            (["--allow", "example.com:443", "--allow", "*", image, "exit 7"], 7, ""),
            ([image, "kill -TERM $$"], 128 + 15, ""),
        })
        {
            var (c, o, e) = cli.Run("", ["run", .. args]);
            Assert.True(c == code && o == stdout && e == "", $"run {string.Join(' ', args)}: exit code {c}, stdout {o}, stderr {e}");
        }
    }

    /// <summary>-v mounts a directory of the host, read-only with :ro; -m gives the machine its memory.</summary>
    [Fact]
    public void RunMountsHostDirectories()
    {
        using var cli = new CliRun();
        string shared = OciKit.NewDir(cli.Home, "shared-"), written = OciKit.NewDir(cli.Home, "written-");
        File.WriteAllText(Path.Combine(shared, "note"), "from the host\n");
        var (code, stdout, stderr) = cli.Run("", "run", "-u", "root", "-m", "128", "-v", shared + ":/mnt/shared:ro", "-v", written + ":/mnt/written", cli.TestImage(),
            "cat /mnt/shared/note; touch /mnt/shared/new 2>/dev/null || echo read-only; echo written > /mnt/written/out\n"
            + "busybox awk '/^MemTotal:/ { print ($2 > 128 * 1024) ? \"more than 128 MiB\" : \"128 MiB or less\" }' /proc/meminfo");
        Assert.True(code == 0 && stdout == "from the host\nread-only\n128 MiB or less\n" && stderr == "", $"exit code {code}, stdout {stdout}, stderr {stderr}");
        Assert.Equal("written\n", File.ReadAllText(Path.Combine(written, "out")));
    }

    /// <summary>-t runs the program on a terminal of the machine: one stream for output and errors; without a terminal on this side, of the default size.</summary>
    [Fact]
    public void RunOnATerminal()
    {
        using var cli = new CliRun();
        var info = cli.StartInfo("run", "-t", cli.TestImage(), "[ -t 0 ] && [ -t 1 ] && [ -t 2 ] && echo \"a terminal of $(stty size) for $TERM\"; echo to stderr >&2");
        info.Environment["TERM"] = "vt100";
        var (code, stdout, stderr) = CliRun.Run(info);
        Assert.True(code == 0 && stdout == "a terminal of 24 80 for vt100\r\nto stderr\r\n" && stderr == "", $"exit code {code}, stdout {stdout}, stderr {stderr}");
    }

    /// <summary>-p publishes a port of the machine on a port of this computer, which run tells on its standard error.</summary>
    [Fact]
    public async Task RunPublishesPorts()
    {
        using var cli = new CliRun();
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var p = Process.Start(cli.StartInfo("run", "-p", $"{port}:9000", cli.TestImage(),
            "nc -l -p 9000 -e sh -c 'read line; echo \"heard: $line\"' &\n"
            + "i=0; until busybox grep -q ':2328 00000000:0000 0A' /proc/net/tcp; do i=$((i+1)); [ $i -lt 1200 ] || exit 3; sleep 0.1; done\n"
            + "echo listening; wait"))!;
        try
        {
            var first = await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Assert.Equal("listening", first);
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                var s = client.GetStream();
                await s.WriteAsync("hello\n"u8.ToArray());
                var reply = await new StreamReader(s).ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1));
                Assert.Equal("heard: hello", reply);
            }
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            string stderr = await p.StandardError.ReadToEndAsync();
            Assert.True(p.ExitCode == 0, $"exit code {p.ExitCode}, stderr {stderr}");
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }

    /// <summary>An interrupt (Ctrl-C) sends the program the image's stop signal: run ends as the program does.</summary>
    [Fact]
    public async Task RunStopsTheProgramWhenInterrupted()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliRun();
        using var p = Process.Start(cli.StartInfo("run", cli.TestImage(),
            "trap 'echo stopped; exit 5' TERM; echo running; while :; do sleep 0.1; done"))!;
        try
        {
            Assert.Equal("running", await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)));
            using (var kill = Process.Start("kill", ["-INT", p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])) kill.WaitForExit();
            var rest = await p.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(p.ExitCode == 5 && rest == "stopped\n", $"exit code {p.ExitCode}, stdout {rest}, stderr {await p.StandardError.ReadToEndAsync()}");
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// A command whose output nobody reads any more ends as in a shell's pipe: by SIGPIPE, also one that is
    /// not the first process; as it chooses if it takes the signal; and by force if it ignores it and writes on.
    /// One that ignores it and writes no more goes on to its end.
    /// </summary>
    [Theory]
    [InlineData("yes", 141, "")]
    [InlineData("yes | cat; echo not reached >&2", 141, "")]
    [InlineData("trap 'echo taken >&2; exit 7' PIPE; while :; do echo y; done", 7, "taken\n")]
    [InlineData("trap '' PIPE; while :; do echo y; done", 141, "")]
    [InlineData("trap '' PIPE; echo y; read line; echo y; sleep 3; echo done >&2; exit 3", 3, "done\n")]
    public async Task ACommandEndsWhenNobodyReadsItsOutput(string script, int code, string stderr)
    {
        using var cli = new CliRun();
        using var p = Process.Start(cli.StartInfo("-c", script))!;
        try
        {
            Assert.Equal("y", await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)));
            p.StandardOutput.Close();
            // Only to the command that waits for it: the others may have ended by now.
            if (script.Contains("read line", StringComparison.Ordinal)) p.StandardInput.Write("go on\n");
            p.StandardInput.Close();
            string errors = await p.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(1));
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(p.ExitCode == code && errors == stderr, $"exit code {p.ExitCode}, stderr {errors}");
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }

    /// <summary>A reader that takes nothing yet holds up its own stream alone, not the one who starts the copies.</summary>
    [Fact]
    public async Task AnOutputNobodyTakesYetDoesNotHoldUpItsCaller()
    {
        using var taken = new ManualResetEventSlim();
        var output = new CommandOutput(_ => { }, () => { });
        // The command's output is there already, so that reading it does not wait.
        var blocked = new BlockedStream(taken);
        var starting = Task.Factory.StartNew(() => output.CopyAsync(new MemoryStream([1, 2, 3]), blocked), TaskCreationOptions.LongRunning);
        try
        {
            var copy = await starting.WaitAsync(TimeSpan.FromSeconds(30));
            var errors = new MemoryStream();
            await output.CopyAsync(new MemoryStream([4]), errors).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([4], errors.ToArray());
            Assert.False(copy.IsCompleted);
            taken.Set();
            await copy.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([1, 2, 3], blocked.ToArray());
        }
        finally
        {
            taken.Set();
        }
    }

    private sealed class BlockedStream(ManualResetEventSlim taken) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            taken.Wait();
            base.Write(buffer);
        }
    }

    /// <summary>What run cannot do it tells, and ends with 2 for a wrong argument or 1 for an image it cannot have.</summary>
    [Fact]
    public void RunRefusesWhatItCannotDo()
    {
        using var cli = new CliRun();
        string image = cli.TestImage();
        foreach (var (args, code) in new (string[], int)[]
        {
            (["-p", "80", image], 2),
            (["-v", "relative", image], 2),
            (["--allow", "example.com:https", image], 2),
            (["--no-such-flag", image], 2),
            ([Path.Combine(cli.Home, "no-such-layout")], 1),
        })
        {
            var (c, o, e) = cli.Run("", ["run", .. args]);
            Assert.True(c == code && o == "" && e.StartsWith("cslinux: ", StringComparison.Ordinal), $"run {string.Join(' ', args)}: exit code {c}, stdout {o}, stderr {e}");
        }
    }

    /// <summary>
    /// pull puts images into the cache, from a registry or from a layout; images lists them by
    /// ID, size, the time they were converted and their references; rmi takes them out again.
    /// </summary>
    [Fact]
    public void PullImagesAndRemoveThem()
    {
        using var cli = new CliRun();
        using var registry = new TestRegistry();
        var pushed = OciKit.Small("pulled\n");
        registry.Add(pushed);
        registry.Tags["team/app:v1"] = pushed.Blobs[pushed.Manifest];
        string reference = registry.Host + "/team/app:v1", layout = cli.TestImage();

        var (code, stdout, stderr) = cli.Run("", "pull", reference, layout);
        var lines = stdout.TrimEnd('\n').Split('\n');
        Assert.True(code == 0 && stderr == "" && lines.Length == 2 && lines[0].StartsWith(reference + ": ", StringComparison.Ordinal)
            && lines[1].StartsWith(layout + ": ", StringComparison.Ordinal) && lines.All(l => l.EndsWith(" MiB", StringComparison.Ordinal)),
            $"pull: exit code {code}, stdout {stdout}, stderr {stderr}");

        (code, stdout, stderr) = cli.Run("", "images");
        var rows = stdout.TrimEnd('\n').Split('\n');
        Assert.True(code == 0 && stderr == "" && rows.Length == 3, $"images: exit code {code}, stdout {stdout}, stderr {stderr}");
        string pulledId = pushed.Manifest["sha256:".Length..][..12];
        var pulledRow = Assert.Single(rows, r => r.StartsWith(pulledId, StringComparison.Ordinal));
        Assert.EndsWith(reference, pulledRow);
        string loadedId = rows.Skip(1).Single(r => !r.StartsWith(pulledId, StringComparison.Ordinal)).Split(' ')[0];

        (code, _, stderr) = cli.Run("", "rmi", reference, loadedId);
        Assert.True(code == 0 && stderr == "", $"rmi: exit code {code}, stderr {stderr}");
        (_, stdout, _) = cli.Run("", "images");
        Assert.Single(stdout.TrimEnd('\n').Split('\n'));
        // What is not there is an error.
        (code, _, stderr) = cli.Run("", "rmi", "no-such-image:latest");
        Assert.True(code == 1 && stderr != "", $"rmi of an image that is not there: exit code {code}, stderr {stderr}");
        (code, stdout, stderr) = cli.Run("", "pull", registry.Host + "/team/app:v2");
        Assert.True(code == 1 && stdout == "" && stderr != "", $"pull of a tag the registry does not have: exit code {code}, stdout {stdout}, stderr {stderr}");
    }

    /// <summary>save writes an image to one file, which OciImage.Read makes a runnable image of again; it needs the file's name, an image there is, and a file it can make.</summary>
    [Fact]
    public async Task SaveWritesAnImageThatReadOpens()
    {
        using var cli = new CliRun();
        string layout = cli.TestImage();
        string saved = Path.Combine(cli.Home, "image.erofs");
        var (code, stdout, stderr) = cli.Run("", "save", "-o", saved, layout);
        Assert.True(code == 0 && stdout == "" && stderr == "", $"save: exit code {code}, stdout {stdout}, stderr {stderr}");
        using (var image = CsLinux.Oci.OciImage.Read(new MemoryStream(File.ReadAllBytes(saved))))
        {
            Assert.Equal("app", image.Config.User);
            Assert.Equal("/work/made", image.Config.WorkingDir);
            using var machine = new Machine(new MachineConfig { Image = image, MemoryBytes = 128 << 20 });
            _ = machine.RunAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var r = await machine.ExecAsync(new GuestCommand("cat", "/data/keep"), cts.Token);
            Assert.Equal("from the first layer\n", r.Stdout);
        }

        string missing = Path.Combine(cli.Home, "missing", "image.erofs");
        foreach (var (args, want) in new (string[], int)[]
        {
            ([layout], 2),
            (["-o", saved], 2),
            (["-o", saved, Path.Combine(cli.Home, "no-such-layout")], 1),
            (["-o", missing, layout], 1),
        })
        {
            var (c, _, e) = cli.Run("", ["save", .. args]);
            Assert.True(c == want && e != "", $"save {string.Join(' ', args)}: exit code {c}, stderr {e}");
        }
        Assert.False(File.Exists(missing));
    }

    /// <summary>A save that fails while it writes leaves the image that was there, and nothing beside it.</summary>
    [Fact]
    public void AFailedSaveKeepsTheExistingImage()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliRun();
        string layout = cli.TestImage(), dir = Directory.CreateDirectory(Path.Combine(cli.Home, "out")).FullName;
        string saved = Path.Combine(dir, "image.erofs");
        Assert.Equal((0, "", ""), cli.Run("", "save", "-o", saved, layout));
        byte[] before = File.ReadAllBytes(saved);
        Assert.True(before.Length > 1024);

        // No file can grow past 1 KiB, and the write that would gets an error instead of a signal.
        var info = Shell(cli, "ulimit -f 1; trap '' XFSZ; exec \"$@\"", "save", "-o", saved, layout);
        info.Environment["DOTNET_EnableWriteXorExecute"] = "0"; // (its memory file has a size too)
        var (code, stdout, stderr) = CliRun.Run(info);
        Assert.True(code == 1 && stdout == "" && stderr.StartsWith("cslinux: ", StringComparison.Ordinal), $"save past the limit: exit code {code}, stdout {stdout}, stderr {stderr}");
        Assert.Equal(before, File.ReadAllBytes(saved));
        Assert.Equal([saved], Directory.GetFileSystemEntries(dir));
    }

    /// <summary>A file that is replaced keeps its permissions, and a link the file it names.</summary>
    [Fact]
    public void SaveKeepsPermissionsAndLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliRun();
        string layout = cli.TestImage(), target = Path.Combine(cli.Home, "target"), link = Path.Combine(cli.Home, "image.erofs");
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.WriteAllText(target, "old");
        File.SetUnixFileMode(target, Mode);
        File.CreateSymbolicLink(link, target);
        Assert.Equal((0, "", ""), cli.Run("", "save", "-o", link, layout));
        Assert.Equal(target, new FileInfo(link).LinkTarget);
        Assert.Equal(Mode, File.GetUnixFileMode(target));
        using (CsLinux.Oci.OciImage.Read(File.OpenRead(target))) { }

        // A file nobody may write is not replaced (root may write it).
        if (Environment.UserName == "root") return;
        File.WriteAllText(link, "keep");
        File.SetUnixFileMode(target, UnixFileMode.UserRead);
        var (code, _, stderr) = cli.Run("", "save", "-o", link, layout);
        Assert.True(code == 1 && stderr != "", $"save to a read-only file: exit code {code}, stderr {stderr}");
        Assert.Equal("keep", File.ReadAllText(target));
    }

    /// <summary>Standard output and a pipe get the image, and stay what they are.</summary>
    [Fact]
    public void SaveWritesToWhatIsNotAFile()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliRun();
        string layout = cli.TestImage(), saved = Path.Combine(cli.Home, "image.erofs");
        Assert.Equal((0, "", ""), cli.Run("", "save", "-o", saved, layout));
        byte[] want = File.ReadAllBytes(saved);

        // After what the shell wrote there.
        string redirected = Path.Combine(cli.Home, "stdout");
        Assert.Equal((0, "", ""), CliRun.Run(Shell(cli, $"{{ printf before; \"$@\"; }} > '{redirected}'", "save", "-o", "/dev/stdout", layout)));
        Assert.Equal([.. "before"u8, .. want], File.ReadAllBytes(redirected));

        string pipe = Path.Combine(cli.Home, "pipe"), read = Path.Combine(cli.Home, "read");
        Assert.Equal((0, "", ""), CliRun.Run(Shell(cli, $"mkfifo '{pipe}'; cat '{pipe}' > '{read}' & \"$@\" || exit; wait; test -p '{pipe}'", "save", "-o", pipe, layout)));
        Assert.Equal(want, File.ReadAllBytes(read));
    }

    /// <summary>The command run by a shell script, as its <c>"$@"</c>.</summary>
    private static ProcessStartInfo Shell(CliRun cli, string script, params string[] args)
    {
        var info = cli.StartInfo(args);
        string[] command = [info.FileName, .. info.ArgumentList];
        info.FileName = "/bin/bash";
        info.ArgumentList.Clear();
        foreach (string a in new[] { "-c", script, "sh" }.Concat(command)) info.ArgumentList.Add(a);
        return info;
    }

    /// <summary>Without a cache directory it can make, the command has no images to list, pull or remove.</summary>
    [Fact]
    public void ImagesNeedACacheDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliRun();
        string layout = cli.TestImage();
        string home = Path.Combine(cli.Home, "a-file");
        File.WriteAllText(home, "in the way\n");
        foreach (var args in new[] { new[] { "images" }, ["pull", layout], ["rmi", "alpine"] })
        {
            var info = cli.StartInfo(args);
            info.Environment["HOME"] = home;
            info.Environment["XDG_CACHE_HOME"] = Path.Combine(home, ".cache");
            var (c, o, e) = CliRun.Run(info);
            Assert.True(c == 1 && o == "" && e != "", $"{args[0]}: exit code {c}, stdout {o}, stderr {e}");
        }
    }

    /// <summary>dockerd serves the Docker Engine API at -H; an address it cannot serve at it refuses.</summary>
    [Fact]
    public async Task DockerdServesTheEngineAPI()
    {
        using var cli = new CliRun();
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var p = Process.Start(cli.StartInfo("dockerd", "-H", $"tcp://127.0.0.1:{port}"))!;
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            string? ping = null;
            for (int i = 0; i < 300 && ping is null; i++)
            {
                try
                {
                    ping = await http.GetStringAsync("/_ping");
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(100);
                }
            }
            Assert.Equal("OK", ping);
            string version = await http.GetStringAsync("/version");
            Assert.Contains("\"ApiVersion\"", version);
        }
        finally
        {
            p.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void DockerdRefusesAnAddress()
    {
        using var cli = new CliRun();
        foreach (var address in new[] { "ftp://127.0.0.1:1", "tcp://not an address" })
        {
            var (c, o, e) = cli.Run("", "dockerd", "-H", address);
            Assert.True(c != 0 && o == "" && e.StartsWith("cslinux: ", StringComparison.Ordinal), $"dockerd -H {address}: exit code {c}, stdout {o}, stderr {e}");
        }
    }
}
