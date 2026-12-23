namespace CsLinux;

/// <summary>A feature that not every host has (<see cref="HostFeatures"/>).</summary>
public enum HostFeatureKind
{
    /// <summary><see cref="GuestJit.BasicBlock"/>: the guest's code translated to the host's.</summary>
    BlockJit,

    /// <summary><see cref="GuestJit.Region"/>: the guest's hot code compiled by .NET's JIT.</summary>
    RegionJit,

    /// <summary><see cref="MachineConfig.Hypervisor"/>: the guest's code in a virtual machine of the host's hypervisor.</summary>
    Hypervisor,

    /// <summary>CSLINUX_DIRECT=1: the guest's code in processes of the host (docs/speed.md).</summary>
    DirectExecution,

    /// <summary><see cref="MachineSandbox.Process"/>: the machine's engine in a locked process of its own.</summary>
    ProcessSandbox,

    /// <summary>Symbolic links that the guest makes in a host directory (<see cref="MachineConfig.Mounts"/>).</summary>
    SharedSymbolicLinks,
}

/// <summary>Whether this host has a feature (<see cref="HostFeature.Status"/>).</summary>
public enum HostFeatureStatus
{
    /// <summary>It can be used here.</summary>
    Available,

    /// <summary>This system and processor can have it, but something of their setup is in the way: see <see cref="HostFeature.Fix"/>.</summary>
    NeedsSetup,

    /// <summary>This system, processor or build of the program cannot have it.</summary>
    Unsupported,
}

/// <summary>What this host says of one feature.</summary>
public sealed record HostFeature
{
    internal HostFeature(HostFeatureKind kind, string? detail, HostFeatureLack? lack)
        => (Kind, Status, Detail, Reason, Fix) = (kind, lack?.Status ?? HostFeatureStatus.Available, lack is null ? detail : null, lack?.Reason, lack?.Fix);

    public HostFeatureKind Kind { get; }
    public HostFeatureStatus Status { get; }
    public bool IsAvailable => Status == HostFeatureStatus.Available;

    /// <summary>Where it is available: what does it here, and its limits on this host; null when there is nothing to say.</summary>
    public string? Detail { get; }

    /// <summary>Where it is not available: why. Text for people, which may change.</summary>
    public string? Reason { get; }

    /// <summary>With <see cref="HostFeatureStatus.NeedsSetup"/>: what would make it available, if that is known. Text for people, which may change.</summary>
    public string? Fix { get; }
}

/// <summary>Why a feature cannot be used on this host: what the feature itself finds before it starts.</summary>
internal sealed record HostFeatureLack(HostFeatureStatus Status, string Reason, string? Fix = null)
{
    public static HostFeatureLack Unsupported(string reason) => new(HostFeatureStatus.Unsupported, reason);
    public static HostFeatureLack NeedsSetup(string reason, string? fix) => new(HostFeatureStatus.NeedsSetup, reason, fix);

    public override string ToString() => Fix is null ? Reason : $"{Reason} ({Fix})";
}

/// <summary>
/// Which features that depend on the host (its system, its processor, its setup, and how the
/// program is built) can be used by this process. <c>cslinux info</c> prints it.
/// </summary>
/// <remarks>
/// Each answer comes from the check the feature makes when a machine asks for it, and makes and
/// gives back what it needs where that is cheap (memory for code, a virtual machine), so a call can
/// take some milliseconds. It says nothing about options that rule each other out: those are the
/// machine's to refuse.
/// </remarks>
public static class HostFeatures
{
    /// <summary>Asks about every feature, in the order of <see cref="HostFeatureKind"/>.</summary>
    public static IReadOnlyList<HostFeature> CheckAll() => [.. Enum.GetValues<HostFeatureKind>().Select(Check)];

    /// <summary>Asks about one feature.</summary>
    public static HostFeature Check(HostFeatureKind kind)
    {
        string? detail = null;
        var lack = kind switch
        {
            HostFeatureKind.BlockJit => Jit.Block.BlockCpu.WhyNot(out detail),
            HostFeatureKind.RegionJit => Jit.JitHost.WhyNot(),
            HostFeatureKind.Hypervisor => Jit.Hv.HvCpu.WhyNot(out detail),
            HostFeatureKind.DirectExecution => Jit.Direct.DirectCpu.WhyNot(),
            HostFeatureKind.ProcessSandbox => Sandbox.EngineProcess.WhyNot(),
            HostFeatureKind.SharedSymbolicLinks => HostDirFs.WhyNoSymlinks(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a HostFeatureKind"),
        };
        return new HostFeature(kind, detail, lack);
    }
}
