using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>A machine with host programs.</summary>
public sealed class HostProgramFixture : IAsyncLifetime
{
    public Machine Machine { get; }
    private Task<MachineExit>? _run;

    public HostProgramFixture()
    {
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60), MaxHostPrograms = 4 };
        // Echoes its arguments, its uid and what it reads, upper-cased; exits with the number of arguments.
        config.Programs.Add(new HostProgram("/usr/local/bin/shout", async (p, ct) =>
        {
            var w = new StreamWriter(p.Stdout) { AutoFlush = true, NewLine = "\n" };
            await w.WriteLineAsync($"args={string.Join(',', p.Args.Skip(1))} uid={p.Uid} pid>1={p.Pid > 1}");
            string input = await new StreamReader(p.Stdin).ReadToEndAsync(ct);
            await w.WriteAsync(input.ToUpperInvariant());
            return p.Args.Count - 1;
        }));
        // Works on files the way the calling process would.
        config.Programs.Add(new HostProgram("/usr/local/bin/files", async (p, ct) =>
        {
            var w = new StreamWriter(p.Stdout) { AutoFlush = true, NewLine = "\n" };
            string dir = await p.GetDirectoryAsync();
            await p.CreateDirectoryAsync("made");
            await using (var f = await p.CreateAsync("made/note"))
                await f.WriteAsync(Encoding.UTF8.GetBytes("written by the host"), ct);
            await p.CreateSymbolicLinkAsync("note", "made/link");
            await p.RenameAsync("made/note", "made/note2");
            var info = await p.StatAsync("made/note2");
            string target = await p.ReadLinkAsync("made/link");
            await using var d = await p.OpenAsync("made");
            var names = (await d.ReadDirectoryAsync()).Select(e => e.Name + ":" + e.Kind).Order();
            string missing;
            try
            {
                await p.StatAsync("made/nothing");
                missing = "found";
            }
            catch (FileNotFoundException e)
            {
                missing = GuestErrnoException.ErrnoOf(e).ToString()!;
            }
            await w.WriteLineAsync($"dir={dir} size={info.Size} kind={info.Kind} link={target} entries={string.Join(' ', names)} missing={missing}");
            return 0;
        }));
        // Starts a guest program on a pipe and reports what it wrote and how it ended.
        config.Programs.Add(new HostProgram("/usr/local/bin/spawner", async (p, ct) =>
        {
            var (r, w) = await p.CreatePipeAsync();
            var child = await p.StartAsync(new GuestSpawn("sh", "-c", "echo from-child; exit 3") { Stdout = w });
            await w.DisposeAsync();
            string text = await new StreamReader(r).ReadToEndAsync(ct);
            var status = await child.WaitAsync();
            await r.DisposeAsync();
            await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes($"child said {text.Trim()} and exited {status.ExitCode}\n"), ct);
            return 0;
        }));
        // Waits until killed; its token tells it.
        config.Programs.Add(new HostProgram("/usr/local/bin/waiter", async (p, ct) =>
        {
            await p.Stdout.WriteAsync("waiting\n"u8.ToArray(), ct);
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }));
        config.Programs.Add(new HostProgram("/usr/local/bin/thrower", (p, ct) => throw new InvalidOperationException("broken")));
        Machine = new Machine(config);
    }

    public async Task InitializeAsync()
    {
        _run = Machine.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await Machine.ExecAsync(new GuestCommand("true"), cts.Token);
    }

    public Task DisposeAsync()
    {
        Machine.Dispose();
        return Task.CompletedTask;
    }
}

public sealed class HostProgramTests(HostProgramFixture fixture) : IClassFixture<HostProgramFixture>
{
    private readonly Machine _m = fixture.Machine;

    private Task<ExecResult> Sh(string script, string? user = null)
        => _m.ExecAsync(new GuestCommand("sh", "-c", script) { User = user, Dir = "/tmp" });

    [Fact]
    public async Task RunsWithArgsStdinAndExitCode()
    {
        var r = await Sh("echo hello | shout a b");
        Assert.Equal(2, r.ExitCode);
        Assert.Equal("args=a,b uid=0 pid>1=True\nHELLO\n", r.Stdout);
    }

    [Fact]
    public async Task FileOperationsAreTheProcesses()
    {
        var r = await Sh("rm -rf /tmp/w && mkdir /tmp/w && cd /tmp/w && files");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("dir=/tmp/w size=19 kind=File link=note entries=link:SymbolicLink note2:File missing=ENOENT\n", r.Stdout);
        Assert.Equal("written by the host", Encoding.UTF8.GetString(await _m.ReadFileAsync("/tmp/w/made/note2")));
    }

    [Fact]
    public async Task StartsGuestChildren()
    {
        var r = await Sh("spawner");
        Assert.Equal("child said from-child and exited 3\n", r.Stdout);
    }

    [Fact]
    public async Task KillCancelsTheProgram()
    {
        var r = await Sh("waiter > /tmp/waiter.out & pid=$!; while ! grep -q waiting /tmp/waiter.out 2>/dev/null; do sleep 0.05; done; kill $pid; wait $pid; echo status=$?");
        Assert.Equal("status=143\n", r.Stdout);
    }

    [Fact]
    public async Task AFailingProgramExits126()
    {
        var r = await Sh("thrower");
        Assert.Equal(126, r.ExitCode);
        Assert.Contains("InvalidOperationException: broken", r.Stderr);
    }

    [Fact]
    public async Task AnUnknownProgramFileCannotRun()
    {
        var r = await Sh("printf '\\177go-linux-program\\n/nowhere\\n' > /tmp/fake && chmod +x /tmp/fake && /tmp/fake");
        Assert.Equal(126, r.ExitCode);
        Assert.Contains("not a program of this machine's host", r.Stderr);
    }
}
