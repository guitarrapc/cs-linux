using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's cmd_errors_test.go, for <see cref="GuestProcess"/>. Its misuse cases of an
/// os/exec-style Cmd (a stream set twice, a pipe asked for after the start) have nothing to
/// misuse here: a process is started whole and its streams are its own.
/// </summary>
public sealed class GuestProcessErrorsTests(MachineFixture fixture) : IClassFixture<MachineFixture>
{
    private Machine Vm => fixture.Machine;

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    /// <summary>A process refuses a signal it cannot send, and what needs a running program once the program has ended.</summary>
    [Fact]
    public async Task ProcessRefusesMisuse()
    {
        await using var p = await Vm.StartProcessAsync(new GuestCommand("sleep", "30"), Deadline());
        foreach (var name in new[] { "", "NOPE", "KIL", "40", "0", "65" })
            Assert.Throws<ArgumentException>(() => p.Signal(name));
        // Its names are the guest's, with or without SIG, and its numbers.
        p.Signal("sigterm");
        var status = await p.Exited.WaitAsync(Deadline());
        Assert.Equal(new GuestExitStatus(-1, 15), status);
        Assert.ThrowsAny<IOException>(() => p.Signal("TERM"));
        Assert.ThrowsAny<IOException>(() => p.WriteStdin("late"u8));
        // Closing an input that is gone is no failure.
        p.CloseStdin();
    }

    /// <summary>Stderr carries the program's standard error, and ends with it.</summary>
    [Fact]
    public async Task StderrCarriesTheStandardError()
    {
        await using var p = await Vm.StartProcessAsync(new GuestCommand("sh", "-c", "echo to stdout; echo to stderr >&2"), Deadline());
        var stdout = new StreamReader(p.Stdout).ReadToEndAsync();
        Assert.Equal("to stderr\n", await new StreamReader(p.Stderr).ReadToEndAsync());
        Assert.Equal("to stdout\n", await stdout);
        Assert.Equal(new GuestExitStatus(0, 0), await p.Exited);
    }

    /// <summary>A program a signal ended has exit code -1 and the signal.</summary>
    [Fact]
    public async Task ExitStatusNamesTheSignal()
    {
        var res = await Vm.ExecAsync(new GuestCommand("sh", "-c", "kill -KILL $$"), Deadline());
        Assert.Equal((-1, 9), (res.ExitCode, res.Signal));
    }

    /// <summary>The close of the input at the program's end is no failure: the end is told each time it is asked, and beside a stop.</summary>
    [Fact]
    public async Task StdinClosedAtTheEndIsNoFailure()
    {
        await using var exited = await Vm.StartProcessAsync(new GuestCommand("sh", "-c", "exit 3"), Deadline());
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(new GuestExitStatus(3, 0), await exited.Exited.WaitAsync(Deadline()));
            exited.CloseStdin();
        }

        await using var stopped = await Vm.StartProcessAsync(new GuestCommand("sleep", "30"), Deadline());
        var waited = stopped.Exited;
        stopped.Signal("TERM");
        stopped.CloseStdin();
        Assert.Equal(new GuestExitStatus(-1, 15), await waited.WaitAsync(Deadline()));
    }

    /// <summary>A command whose arguments do not fit the session's frame is refused with E2BIG, as a host program's Start is, and the machine goes on.</summary>
    [Fact]
    public async Task CommandTooLongIsE2BIG()
    {
        foreach (var cmd in new[] { new GuestCommand("echo", new string('a', 70000)), new GuestCommand("echo", new string('a', 40000), new string('a', 40000)) })
        {
            var e = await Assert.ThrowsAsync<GuestErrnoException>(() => Vm.ExecAsync(cmd, Deadline()));
            Assert.Equal(LinuxErrno.E2BIG, e.Errno);
        }
        Assert.Equal("alive\n", (await Vm.ExecAsync(new GuestCommand("echo", "alive"), Deadline())).Stdout);
    }

    /// <summary>What the guest refuses to start is a session error naming why, and the machine goes on.</summary>
    [Fact]
    public async Task GuestRefusalsNameWhy()
    {
        foreach (var (cmd, why) in new (GuestCommand, string)[]
        {
            (new GuestCommand("true") { Dir = "/nonexistent" }, "chdir /nonexistent"),
            (new GuestCommand("/nonexistent"), "exec /nonexistent"),
            (new GuestCommand("true") { User = "nobody-x" }, "nobody-x"),
            (new GuestCommand("true") { Env = ["NOEQ"] }, "ENV"),
            (new GuestCommand("echo", "a\0b"), "NUL"),
        })
        {
            var e = await Assert.ThrowsAsync<GuestSessionException>(() => Vm.ExecAsync(cmd, Deadline()));
            Assert.Contains(why, e.Message);
        }
        Assert.Equal("alive\n", (await Vm.ExecAsync(new GuestCommand("echo", "alive"), Deadline())).Stdout);
    }
}
