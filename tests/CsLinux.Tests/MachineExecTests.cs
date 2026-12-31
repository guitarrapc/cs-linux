using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// go-linux's linux_test.go: running programs in a machine. Its Process config (a machine-wide
/// environment and directory) has no counterpart: each command gives its own; and its os/exec
/// Cmd tests are <see cref="GuestProcessErrorsTests"/>'.
/// </summary>
public sealed class MachineExecTests : IDisposable
{
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private Machine Boot(MachineConfig? config = null)
    {
        var c = config ?? new MachineConfig();
        c.ExecTimeout ??= TimeSpan.FromMinutes(2);
        var vm = new Machine(c);
        _open.Add(vm);
        _ = vm.RunAsync();
        return vm;
    }

    [Fact]
    public async Task ExecReturnsOutputAndExitCode()
    {
        var vm = Boot();
        Assert.Equal(new ExecResult("Linux aarch64\n", "", 0, 0), await vm.ExecAsync(new GuestCommand("uname", "-sm"), Deadline()));
        Assert.Equal(new ExecResult("", "oops\n", 7, 0), await vm.ExecAsync(new GuestCommand("sh", "-c", "echo oops >&2; exit 7"), Deadline()));
        var killed = await vm.ExecAsync(new GuestCommand("sh", "-c", "kill -KILL $$"), Deadline());
        Assert.Equal((-1, 9), (killed.ExitCode, killed.Signal));
        // A program that cannot be started is an error.
        await Assert.ThrowsAsync<GuestSessionException>(() => vm.ExecAsync(new GuestCommand("no-such-program"), Deadline()));
    }

    /// <summary>The base system turns the guest's address space layout randomization off unless the config asks for it.</summary>
    [Theory]
    [InlineData(false, "0\n")]
    [InlineData(true, "2\n")]
    public async Task AddressRandomization(bool randomize, string want)
    {
        var vm = Boot(new MachineConfig { RandomizeAddresses = randomize });
        Assert.Equal(want, (await vm.ExecAsync(new GuestCommand("cat", "/proc/sys/kernel/randomize_va_space"), Deadline())).Stdout);
    }

    [Fact]
    public async Task CommandSetsEnvironmentAndDirectory()
    {
        var vm = Boot();
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", "echo $COLOR $SHAPE $PWD ${HOST_SECRET:-unset}") { Env = ["COLOR=red", "SHAPE=round"], Dir = "/tmp" }, Deadline());
        Assert.Equal("red round /tmp unset\n", r.Stdout);
        await using var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "echo $COLOR $PWD; cat") { Env = ["COLOR=blue"], Dir = "/" }, Deadline());
        p.WriteStdin("from stdin\n"u8);
        p.CloseStdin();
        Assert.Equal("blue /\nfrom stdin\n", await new StreamReader(p.Stdout).ReadToEndAsync());
        Assert.Equal(1, (await vm.ExecAsync(new GuestCommand("false"), Deadline())).ExitCode);
    }

    [Fact]
    public async Task HostEnvironmentIsNotPassedOn()
    {
        Environment.SetEnvironmentVariable("CS_LINUX_HOST_SECRET", "leaked");
        try
        {
            var vm = Boot();
            Assert.DoesNotContain("CS_LINUX_HOST_SECRET", (await vm.ExecAsync(new GuestCommand("env"), Deadline())).Stdout);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CS_LINUX_HOST_SECRET", null);
        }
    }

    [Fact]
    public async Task TimeoutHangsTheProgramUp()
    {
        var vm = Boot(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(3) });
        // The limit bounds every Exec of the machine, and on a busy runner a short program can take as long:
        // the others here are started processes, which it does not bound.
        async Task<string> Run(string script)
        {
            await using var p = await vm.StartProcessAsync(new GuestCommand("sh", "-c", script), Deadline());
            p.CloseStdin();
            string output = await new StreamReader(p.Stdout).ReadToEndAsync(Deadline());
            await p.Exited.WaitAsync(Deadline());
            return output;
        }
        // Bring the guest up first so the limit times the program alone.
        await Run("true");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => vm.ExecAsync(new GuestCommand("sh", "-c", "while :; do :; done"), Deadline()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the timeout took {watch.Elapsed} to take effect");
        // The machine goes on, and the hung-up program is gone.
        Assert.Equal("0\n", await Run("sleep 0.2; ps | grep -c '[w]hile :'"));
    }

    [Fact]
    public async Task OutputLimit()
    {
        var vm = Boot(new MachineConfig { MaxExecOutputBytes = 1000 });
        var r = await vm.ExecAsync(new GuestCommand("sh", "-c", "head -c 600 /dev/zero | tr '\\0' a; head -c 300 /dev/zero | tr '\\0' b >&2"), Deadline());
        Assert.Equal((600, 300), (r.Stdout.Length, r.Stderr.Length));
        await Assert.ThrowsAsync<ExecOutputLimitException>(() => vm.ExecAsync(new GuestCommand("sh", "-c", "yes"), Deadline()));
        // The machine goes on.
        Assert.Equal("after\n", (await vm.ExecAsync(new GuestCommand("echo", "after"), Deadline())).Stdout);
    }

    [Fact]
    public async Task StoppedMachineRefusesPrograms()
    {
        var vm = Boot();
        await vm.ExecAsync(new GuestCommand("true"), Deadline());
        vm.Dispose();
        var e = await Record.ExceptionAsync(() => vm.ExecAsync(new GuestCommand("true"), Deadline()));
        Assert.True(e is InvalidOperationException or ObjectDisposedException, $"Exec after Dispose: {e}");
    }

    [Fact]
    public async Task GuestPowerOffEndsRunningPrograms()
    {
        var vm = Boot();
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ExecAsync(new GuestCommand("sh", "-c", "sleep 0.1; poweroff -f") { User = "root" }, Deadline()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ExecAsync(new GuestCommand("true"), Deadline()));
    }
}
