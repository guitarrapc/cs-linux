namespace CsLinux.Cli;

/// <summary>What <c>cslinux info</c> prints: <see cref="HostFeatures"/>' answers, one line each, with the options that use the features.</summary>
internal static class HostInfo
{
    /// <summary>A feature's name and the option (or the variable) that uses it.</summary>
    internal static (string Name, string Option) Describe(HostFeatureKind kind) => kind switch
    {
        HostFeatureKind.BlockJit => ("block-jit", "--jit=block (the default)"),
        HostFeatureKind.RegionJit => ("region-jit", "--jit=region"),
        HostFeatureKind.Hypervisor => ("hypervisor", "--hypervisor"),
        HostFeatureKind.DirectExecution => ("direct", "--direct (the default where it is available)"),
        HostFeatureKind.SeveralCpus => ("cpus", "--cpus <n>"),
        HostFeatureKind.Deterministic => ("deterministic", "--deterministic, --record, --replay"),
        HostFeatureKind.ProcessSandbox => ("sandbox", "--sandbox"),
        HostFeatureKind.Images => ("images", "cslinux run, --image, --distro"),
        HostFeatureKind.Pull => ("pull", "cslinux pull <image>"),
        HostFeatureKind.DockerApi => ("dockerd", "cslinux dockerd"),
        HostFeatureKind.Network => ("network", "--allow <host>"),
        HostFeatureKind.Ports => ("ports", "-p <host port>:<guest port>"),
        HostFeatureKind.SharedDirectories => ("shares", "-v <host>:<guest>"),
        HostFeatureKind.SharedSymbolicLinks => ("share-symlinks", "-v <host>:<guest>"),
        HostFeatureKind.Volumes => ("volumes", "-v <name>:<guest>, --data, --disk"),
        HostFeatureKind.Snapshots => ("snapshots", "--save-snapshot, --restore"),
        HostFeatureKind.MemoryReturn => ("memory-return", "on by default, --trim"),
        HostFeatureKind.Display => ("display", "--display"),
        HostFeatureKind.Sound => ("sound", "--sound"),
        HostFeatureKind.Gpu => ("gpu", "--gpu"),
        HostFeatureKind.Gl => ("gl", "--gl"),
        HostFeatureKind.Va => ("video-decode", "--va"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no name for the feature"),
    };

    internal static string Status(HostFeatureStatus status) => status switch
    {
        HostFeatureStatus.Available => "available",
        HostFeatureStatus.NeedsPermission => "needs permission",
        HostFeatureStatus.NeedsSetup => "needs setup",
        HostFeatureStatus.Unavailable => "unavailable",
        HostFeatureStatus.NotImplemented => "not implemented",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "no name for the status"),
    };

    internal static IEnumerable<string> Lines(IEnumerable<HostFeature> features)
    {
        yield return Line("FEATURE", "STATUS", "OPTION OR REASON");
        foreach (var f in features)
        {
            var (name, option) = Describe(f.Kind);
            string last = f.IsAvailable ? f.Detail is null ? option : $"{option}; {f.Detail}"
                : f.Fix is null ? f.Reason! : $"{f.Reason}; to fix: {f.Fix}";
            yield return Line(name, Status(f.Status), last);
        }
    }

    private static string Line(string feature, string status, string last) => $"{feature,-16}{status,-18}{last}";
}
