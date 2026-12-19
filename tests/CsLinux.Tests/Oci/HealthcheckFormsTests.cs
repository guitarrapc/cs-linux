using System.Text.Json.Nodes;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>go-linux's healthcheck_forms_test.go: the forms of an image's health check WaitHealthy takes.</summary>
public sealed class HealthcheckFormsTests : OciTestBase
{
    private Machine BootWithHealthcheck(params string[] test)
    {
        var section = new JsonObject
        {
            ["Entrypoint"] = new JsonArray("/bin/sh"),
            ["Healthcheck"] = new JsonObject { ["Test"] = new JsonArray([.. test.Select(t => (JsonNode)t)]) },
        };
        return Boot(Load(LayoutOf(Dir, Build(Config(section: section), Layer(Tools()))), NewOptions()));
    }

    /// <summary>
    /// WaitHealthy runs a check of the form "CMD", a program with its arguments, until it
    /// succeeds or the token is cancelled; a machine that has stopped cannot run it, which is its error.
    /// </summary>
    [Fact]
    public async Task WaitHealthyRunsAProgramOfTheImage()
    {
        var vm = BootWithHealthcheck("CMD", "/bin/sh", "-c", "test -e /tmp/ready");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.WaitHealthyAsync(new CancellationToken(canceled: true)));
        var made = await vm.ExecAsync(new GuestCommand("touch", "/tmp/ready") { User = "0", Dir = "/" }, cts.Token);
        Assert.True(made.ExitCode == 0, made.Stderr);
        await vm.WaitHealthyAsync(cts.Token);
        vm.Dispose();
        var stopped = await Record.ExceptionAsync(() => vm.WaitHealthyAsync(cts.Token));
        Assert.True(stopped is InvalidOperationException or ObjectDisposedException, $"the check of a closed machine: {stopped}");
    }

    /// <summary>A check of a form that is neither "CMD" nor "CMD-SHELL" with its command is refused.</summary>
    [Theory]
    [InlineData("CMD-SHELL")]
    [InlineData("CMD")]
    [InlineData("CMD-SHELL", "true", "extra")]
    [InlineData("SHELL", "true")]
    public async Task WaitHealthyRefusesACheckOfNoKnownForm(params string[] test)
    {
        var vm = BootWithHealthcheck(test);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.WaitHealthyAsync(new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token));
        Assert.Contains("no known form", e.Message);
    }

    /// <summary>A check of NONE is docker's way of having none.</summary>
    [Fact]
    public async Task WaitHealthyOfACheckOfNone()
    {
        var vm = BootWithHealthcheck("NONE");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.WaitHealthyAsync(new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token));
        Assert.Contains("no health check", e.Message);
    }
}
