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
        // All but those cs-linux does not have for this system; the block JIT is listed even then.
        Assert.Equal(Enum.GetValues<HostFeatureKind>().Where(k => k == HostFeatureKind.BlockJit || HostFeatures.Check(k).Status != HostFeatureStatus.NotImplemented), all.Select(f => f.Kind));
        foreach (var kind in Enum.GetValues<HostFeatureKind>()) Assert.NotEmpty(HostInfo.Describe(kind).Option);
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
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) Assert.Equal(HostFeatureStatus.Unavailable, before.Status);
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
        // Asked for, a host that cannot runs the machine as without it (and says why on stderr).
        bool can = HostFeatures.Check(HostFeatureKind.DirectExecution).IsAvailable;
        using var vm = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock, DirectExecution = true, Sandbox = MachineSandbox.None });
        Assert.Equal(can, vm.RunsDirectly);
        Assert.Equal(can, vm.DirectLack is null);
        // Not asked for, no machine has it, whatever CSLINUX_DIRECT says; nor has one that repeats its runs.
        using var plain = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock, DirectExecution = false, Sandbox = MachineSandbox.None });
        Assert.False(plain.RunsDirectly);
        Assert.Null(plain.DirectLack);
        using var repeatable = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock, DirectExecution = true, Deterministic = true, Sandbox = MachineSandbox.None });
        Assert.False(repeatable.RunsDirectly);
        Assert.NotNull(repeatable.DirectLack);
        // The machine that boots for a template is the kernel's work alone.
        Assert.False(BootTemplates.MachineOf(new MachineConfig { DirectExecution = true }, null).DirectExecution);
        // The engine in a process of its own tells its maker.
        if (!HostFeatures.Check(HostFeatureKind.ProcessSandbox).IsAvailable) return;
        using var walled = new Machine(new MachineConfig { Jit = GuestJit.BasicBlock, DirectExecution = true, Sandbox = MachineSandbox.Process });
        Assert.Equal(can && Sandbox.SeccompFilter.LandlockVersion() >= 6, walled.RunsDirectly);
        Assert.Equal(walled.RunsDirectly, walled.DirectLack is null);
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
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(code == 0 && stderr == "" && lines[0] == "FEATURE         STATUS            OPTION OR REASON", $"{code} {stdout} {stderr}");
        // A line for each feature, in order.
        Assert.Equal(HostFeatures.CheckAll().Select(f => HostInfo.Describe(f.Kind).Name), lines[1..].Select(l => l.Split(' ')[0]));
        Assert.Contains("network         needs permission  --allow <host>", lines);
        Assert.Contains("display         available         --display", lines);
        // The CLI is built for NativeAOT, so with dynamic code off, whatever runs it.
        Assert.Contains(lines, l => l.StartsWith("region-jit      unavailable       needs .NET's JIT", StringComparison.Ordinal));
        (code, _, stderr) = cli.Run("", "info", "more");
        Assert.True(code == 2 && stderr.Contains("unexpected argument more", StringComparison.Ordinal), $"{code} {stderr}");
    }

    [Fact]
    public void OfWhatIsNotImplementedOnlyTheBlockJitIsListed()
    {
        var listed = Enum.GetValues<HostFeatureKind>()
            .Select(k => new HostFeature(k, null, HostFeatureLack.NotImplemented("no such code"))).Where(HostFeatures.IsListed);
        Assert.Equal(["block-jit       not implemented   no such code"], HostInfo.Lines(listed).Skip(1));
    }

    [Fact]
    public void InfoSaysThatAnIntelMacInterprets()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var cli = new CliRun();
        var (code, stdout, _) = cli.Run("", "info");
        Assert.Equal(0, code);
        Assert.Contains("block-jit       not implemented   cs-linux makes no machine code on macOS on x64, so the guest's CPU is interpreted, which is slower", stdout);
    }

    [Fact]
    public void InfoSaysWhatTurnsMachineCodeOff()
    {
        using var cli = new CliRun();
        var info = cli.StartInfo("info");
        info.Environment["CSLINUX_BBJIT_NATIVE"] = "0";
        var (code, stdout, _) = CliRun.Run(info);
        Assert.Equal(0, code);
        if (Jit.Block.NativeCode.Supported) Assert.Contains("block-jit       needs setup       CSLINUX_BBJIT_NATIVE=0", stdout);
    }
}
