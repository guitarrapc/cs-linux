using System.Runtime.InteropServices;
using CsLinux.Cli;
using CsLinux.Tests.Cli;
using Xunit;
using Xunit.Abstractions;

namespace CsLinux.Tests;

/// <summary>What <see cref="HostFeatures"/> says of this host is what a machine that asks for the feature finds.</summary>
public class HostFeaturesTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryFeatureHasAnAnswer()
    {
        var all = HostFeatures.CheckAll();
        foreach (var line in HostInfo.Lines(all)) output.WriteLine(line);
        Assert.Equal(Enum.GetValues<HostFeatureKind>(), all.Select(f => f.Kind));
        foreach (var f in all)
        {
            Assert.Equal(f.IsAvailable, f.Reason is null);
            if (f.Status != HostFeatureStatus.NeedsSetup) Assert.Null(f.Fix);
            if (!f.IsAvailable) Assert.Null(f.Detail);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => HostFeatures.Check((HostFeatureKind)99));
    }

    [Theory]
    [InlineData(GuestJit.BasicBlock, HostFeatureKind.BlockJit)]
    [InlineData(GuestJit.Region, HostFeatureKind.RegionJit)]
    public async Task AJitIsOnWhereItIsAvailable(GuestJit jit, HostFeatureKind kind)
    {
        using var vm = new Machine(new MachineConfig { Jit = jit, Sandbox = MachineSandbox.None, BootTemplate = false });
        Assert.Equal(HostFeatures.Check(kind).IsAvailable, vm.JitStats.Enabled);
        await RunsAProgram(vm);
    }

    [Fact]
    public async Task TheHypervisorRunsAMachineWhereItIsAvailable()
    {
        var before = HostFeatures.Check(HostFeatureKind.Hypervisor);
        using var vm = new Machine(new MachineConfig { Hypervisor = true, Sandbox = MachineSandbox.None });
        Assert.Equal(before.IsAvailable, vm.RunsInHypervisor);
        // Asking does not disturb the machine that has it.
        Assert.Equal(before.Status, HostFeatures.Check(HostFeatureKind.Hypervisor).Status);
        await RunsAProgram(vm);
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) Assert.Equal(HostFeatureStatus.Unsupported, before.Status);
    }

    private static async Task RunsAProgram(Machine vm)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var run = vm.RunAsync(stop.Token);
        Assert.Equal(0, (await vm.ExecAsync(new GuestCommand("true"), stop.Token)).ExitCode);
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30)).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Fact]
    public void DirectExecutionRunsAMachineWhereItIsAvailable()
    {
        // Only with CSLINUX_DIRECT=1, which this process reads once.
        if (!Jit.Direct.DirectCpu.Enabled) return;
        using var vm = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock });
        Assert.Equal(HostFeatures.Check(HostFeatureKind.DirectExecution).IsAvailable, vm.Direct != null);
    }

    [Fact]
    public async Task TheProcessSandboxStartsWhereItIsAvailable()
    {
        var f = HostFeatures.Check(HostFeatureKind.ProcessSandbox);
        var config = new MachineConfig { Sandbox = MachineSandbox.Process };
        if (!f.IsAvailable)
        {
            Assert.Throws<SandboxException>(() => new Machine(config));
            return;
        }
        using var vm = new Machine(config);
        Assert.NotNull(vm.EngineProcessId);
        await RunsAProgram(vm);
    }

    [Fact]
    public void InfoPrintsTheAnswers()
    {
        using var cli = new CliRun();
        var (code, stdout, stderr) = cli.Run("", "info");
        Assert.True(code == 0 && stderr == "" && stdout.StartsWith("cslinux ", StringComparison.Ordinal), $"{code} {stdout} {stderr}");
        Assert.Contains("available      display, keyboard and pointer (--display)\n", stdout);
        foreach (var kind in Enum.GetValues<HostFeatureKind>())
        {
            var (name, option) = HostInfo.Describe(kind);
            Assert.Contains($"{name} ({option})\n", stdout);
        }
        // The CLI is built for NativeAOT, so with dynamic code off, whatever runs it.
        Assert.Contains("not supported  region JIT", stdout);
        (code, _, stderr) = cli.Run("", "info", "more");
        Assert.True(code == 2 && stderr.Contains("unexpected argument more", StringComparison.Ordinal), $"{code} {stderr}");
    }

    [Fact]
    public void InfoSaysWhatTurnsMachineCodeOff()
    {
        using var cli = new CliRun();
        var info = cli.StartInfo("info");
        info.Environment["CSLINUX_BBJIT_NATIVE"] = "0";
        var (code, stdout, _) = CliRun.Run(info);
        Assert.Equal(0, code);
        if (Jit.Block.NativeCode.Supported) Assert.Contains("needs setup    block JIT (--jit=block, the default)\n               CSLINUX_BBJIT_NATIVE=0", stdout);
    }
}
