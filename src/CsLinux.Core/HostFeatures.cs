namespace CsLinux;

/// <summary>A feature of cs-linux that <see cref="HostFeatures"/> answers for. The ones marked "every host" work wherever cs-linux does.</summary>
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

    /// <summary><see cref="MachineConfig.Cpus"/> above 1. Every host; whether the CPUs have the block JIT depends on it.</summary>
    SeveralCpus,

    /// <summary><see cref="MachineConfig.Deterministic"/>: runs that repeat, recorded and replayed. Every host.</summary>
    Deterministic,

    /// <summary><see cref="MachineSandbox.Process"/>: the machine's engine in a locked process of its own.</summary>
    ProcessSandbox,

    /// <summary><see cref="MachineConfig.Image"/>: OCI images for linux/arm64, and distributions. Every host.</summary>
    Images,

    /// <summary><see cref="Engine.DockerDaemon"/>: the Docker Engine API. Every host.</summary>
    DockerApi,

    /// <summary><see cref="MachineConfig.Network"/> and published ports. Every host.</summary>
    Network,

    /// <summary><see cref="MachineConfig.Mounts"/>: host directories in the guest. Every host, with limits on Windows.</summary>
    SharedDirectories,

    /// <summary>Symbolic links that the guest makes in a host directory (<see cref="MachineConfig.Mounts"/>).</summary>
    SharedSymbolicLinks,

    /// <summary><see cref="MachineConfig.Disks"/> and <see cref="MachineConfig.Volumes"/>. Every host.</summary>
    Volumes,

    /// <summary><see cref="MachineSnapshot"/>, in memory or in a file. Every host.</summary>
    Snapshots,

    /// <summary><see cref="MachineConfig.FreePageReporting"/> and <see cref="MachineConfig.TrimInterval"/>: the guest's free memory given back. Every host.</summary>
    MemoryReturn,

    /// <summary><see cref="MachineConfig.Display"/>, with a keyboard and a pointer. Every host.</summary>
    Display,

    /// <summary><see cref="MachineConfig.Sound"/>. Every host.</summary>
    Sound,

    /// <summary><see cref="MachineConfig.Gpu"/>: a virtio-gpu, 2D by itself. Every host.</summary>
    Gpu,

    /// <summary><see cref="MachineConfig.Gl"/>: the guest's GL on the browser's GPU. Every host; the browser that shows the display must have WebGL2.</summary>
    Gl,

    /// <summary><see cref="MachineConfig.Va"/>: the guest's video decoded by the browser. Every host; the browser that shows the display must have WebCodecs.</summary>
    Va,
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
/// Which of cs-linux's features can be used by this process on this host (its system, its processor,
/// its setup, and how the program is built). <c>cslinux info</c> prints it.
/// </summary>
/// <remarks>
/// Each answer comes from the check the feature makes when a machine asks for it, and makes and
/// gives back what it needs where that is cheap (memory for code, a virtual machine), so a call can
/// take some milliseconds. A feature that needs nothing of the host is available without a check. It says nothing about options that rule each other out: those are the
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
        HostFeatureLack? lack = kind switch
        {
            HostFeatureKind.BlockJit => Jit.Block.BlockCpu.WhyNot(out detail),
            HostFeatureKind.RegionJit => Jit.JitHost.WhyNot(),
            HostFeatureKind.Hypervisor => Jit.Hv.HvCpu.WhyNot(out detail),
            HostFeatureKind.DirectExecution => Jit.Direct.DirectCpu.WhyNot(),
            HostFeatureKind.ProcessSandbox => Sandbox.EngineProcess.WhyNot(),
            HostFeatureKind.SharedSymbolicLinks => HostDirFs.WhyNoSymlinks(),
            _ when !Enum.IsDefined(kind) => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a HostFeatureKind"),
            // Managed code and the guest's kernel do these: they ask nothing special of the host.
            _ => null,
        };
        detail ??= kind switch
        {
            HostFeatureKind.SeveralCpus => $"up to {Machine.MaxCpus}, "
                + (Jit.Block.NativeCode.Supported ? "each with the block JIT" : "interpreted: the block JIT makes no machine code here")
                + $"; this process has {Environment.ProcessorCount} of the host's",
            HostFeatureKind.Images => "linux/arm64 images only",
            HostFeatureKind.SharedDirectories when OperatingSystem.IsWindows() => "without Linux permissions, and names are case-insensitive",
            HostFeatureKind.Gl => "if the browser that shows the display has WebGL2",
            HostFeatureKind.Va => "if the browser that shows the display has WebCodecs",
            _ => null,
        };
        return new HostFeature(kind, detail, lack);
    }
}
