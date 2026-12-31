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

    /// <summary><see cref="MachineConfig.DirectExecution"/>: the guest's code in processes of the host (docs/speed.md).</summary>
    DirectExecution,

    /// <summary><see cref="MachineConfig.Cpus"/> above 1. Every host; whether the CPUs have the block JIT depends on it.</summary>
    SeveralCpus,

    /// <summary><see cref="MachineConfig.Deterministic"/>: runs that repeat, recorded and replayed. Every host.</summary>
    Deterministic,

    /// <summary><see cref="MachineSandbox.Process"/>: the machine's engine in a locked process of its own.</summary>
    ProcessSandbox,

    /// <summary><see cref="MachineConfig.Image"/>: OCI images for linux/arm64, and distributions. Every host.</summary>
    Images,

    /// <summary><see cref="Oci.OciImage.PullAsync"/>: images from a registry, over HTTPS. Every host.</summary>
    Pull,

    /// <summary><see cref="Engine.DockerDaemon"/>: the Docker Engine API. Every host.</summary>
    DockerApi,

    /// <summary><see cref="MachineConfig.Network"/>: what the guest may reach, nothing until a rule allows it. Every host.</summary>
    Network,

    /// <summary><see cref="Machine.Publish(System.Net.IPEndPoint, string, string)"/>: ports of the guest on the host. Every host.</summary>
    Ports,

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

    /// <summary>It can be used here, and a machine refuses it to the guest until its configuration allows it (<see cref="MachineConfig.Network"/>'s rules).</summary>
    NeedsPermission,

    /// <summary>This system and processor can have it, but something of their setup is in the way: see <see cref="HostFeature.Fix"/>.</summary>
    NeedsSetup,

    /// <summary>This system, processor or build of the program cannot have it.</summary>
    Unavailable,

    /// <summary>cs-linux does not have it for this system. <see cref="HostFeatures.CheckAll"/> leaves such a feature out, except <see cref="HostFeatureKind.BlockJit"/>.</summary>
    NotImplemented,
}

/// <summary>What this host says of one feature.</summary>
public sealed record HostFeature
{
    internal HostFeature(HostFeatureKind kind, string? detail, HostFeatureLack? lack)
        => (Kind, Status, Detail, Reason, Fix) = (kind, lack?.Status ?? (kind == HostFeatureKind.Network ? HostFeatureStatus.NeedsPermission : HostFeatureStatus.Available), lack is null ? detail : null, lack?.Reason, lack?.Fix);

    public HostFeatureKind Kind { get; }
    public HostFeatureStatus Status { get; }

    /// <summary>Whether nothing of the host is in the way: a machine that asks for it, or allows it, has it.</summary>
    public bool IsAvailable => Status is HostFeatureStatus.Available or HostFeatureStatus.NeedsPermission;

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
    public static HostFeatureLack Unavailable(string reason) => new(HostFeatureStatus.Unavailable, reason);
    public static HostFeatureLack NotImplemented(string reason) => new(HostFeatureStatus.NotImplemented, reason);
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
    /// <summary>
    /// Asks about every feature that cs-linux has for this system, in the order of <see cref="HostFeatureKind"/>:
    /// one that is <see cref="HostFeatureStatus.NotImplemented"/> is left out, except <see cref="HostFeatureKind.BlockJit"/>,
    /// whose absence makes every machine slower.
    /// </summary>
    public static IReadOnlyList<HostFeature> CheckAll()
        => [.. Enum.GetValues<HostFeatureKind>().Select(Check).Where(IsListed)];

    internal static bool IsListed(HostFeature f) => f.Status != HostFeatureStatus.NotImplemented || f.Kind == HostFeatureKind.BlockJit;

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
        // Not a deterministic machine, whose random numbers are its own.
        if (kind != HostFeatureKind.Deterministic) lack ??= NoOpenSsl();
        detail ??= kind switch
        {
            HostFeatureKind.SeveralCpus => $"up to {Machine.MaxCpus}" + (Jit.Block.NativeCode.Supported ? "" : ", interpreted: the block JIT makes no machine code here"),
            HostFeatureKind.Images => "linux/arm64 images only",
            HostFeatureKind.SharedDirectories when OperatingSystem.IsWindows() => "no Linux permissions, case-insensitive names",
            HostFeatureKind.Gl => "needs WebGL2 in the browser that shows the display",
            HostFeatureKind.Va => "needs WebCodecs in the browser that shows the display",
            _ => null,
        };
        return new HostFeature(kind, detail, lack);
    }

    /// <summary>
    /// On Linux, .NET's random numbers (a guest's too), SHA-256 and HTTPS are OpenSSL's, and the runtime ends
    /// the process at the first use where it finds none: why, or null. Asked by the names the runtime looks for.
    /// </summary>
    private static HostFeatureLack? NoOpenSsl()
    {
        if (!OperatingSystem.IsLinux()) return null;
        string?[] versions = [Environment.GetEnvironmentVariable("CLR_OPENSSL_VERSION_OVERRIDE"), "4", "3", "1.1"];
        foreach (var version in versions)
        {
            if (string.IsNullOrEmpty(version) || !System.Runtime.InteropServices.NativeLibrary.TryLoad("libssl.so." + version, out nint library)) continue;
            System.Runtime.InteropServices.NativeLibrary.Free(library);
            return null;
        }
        return HostFeatureLack.NeedsSetup("OpenSSL (libssl) is not installed", null);
    }
}
