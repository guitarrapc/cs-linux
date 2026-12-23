namespace CsLinux.Cli;

/// <summary>What <c>cslinux info</c> prints: <see cref="HostFeatures"/>' answers, with the options that use the features.</summary>
internal static class HostInfo
{
    /// <summary>A feature's name and the option (or the variable) that turns it on.</summary>
    internal static (string Name, string Option) Describe(HostFeatureKind kind) => kind switch
    {
        HostFeatureKind.BlockJit => ("block JIT", "--jit=block, the default"),
        HostFeatureKind.RegionJit => ("region JIT", "--jit=region"),
        HostFeatureKind.Hypervisor => ("hypervisor", "--hypervisor"),
        HostFeatureKind.DirectExecution => ("direct execution", "CSLINUX_DIRECT=1"),
        HostFeatureKind.SeveralCpus => ("several CPUs", "--cpus"),
        HostFeatureKind.Deterministic => ("repeatable runs", "--deterministic, --record, --replay"),
        HostFeatureKind.ProcessSandbox => ("process sandbox", "--sandbox"),
        HostFeatureKind.Images => ("container images and distributions", "run, --image, --distro"),
        HostFeatureKind.DockerApi => ("Docker Engine API", "dockerd"),
        HostFeatureKind.Network => ("network and published ports", "--allow, -p"),
        HostFeatureKind.SharedDirectories => ("shared directories", "-v"),
        HostFeatureKind.SharedSymbolicLinks => ("symbolic links in shared directories", "-v"),
        HostFeatureKind.Volumes => ("volumes and disks", "-v, --data, --disk"),
        HostFeatureKind.Snapshots => ("snapshots", "--save-snapshot, --restore"),
        HostFeatureKind.MemoryReturn => ("giving free memory back", "on by default, --trim"),
        HostFeatureKind.Display => ("display, keyboard and pointer", "--display"),
        HostFeatureKind.Sound => ("sound", "--sound"),
        HostFeatureKind.Gpu => ("GPU device", "--gpu"),
        HostFeatureKind.Gl => ("3D graphics", "--gl"),
        HostFeatureKind.Va => ("video decoding", "--va"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no name for the feature"),
    };

    internal static IEnumerable<string> Lines(IEnumerable<HostFeature> features)
    {
        const int Width = 15;
        string indent = new(' ', Width);
        foreach (var f in features)
        {
            string status = f.Status switch
            {
                HostFeatureStatus.Available => "available",
                HostFeatureStatus.NeedsSetup => "needs setup",
                _ => "not supported",
            };
            var (name, option) = Describe(f.Kind);
            yield return $"{status.PadRight(Width)}{name} ({option})";
            if ((f.Detail ?? f.Reason) is { } why) yield return indent + why;
            if (f.Fix is { } fix) yield return $"{indent}to fix it: {fix}";
        }
        yield return "";
        yield return "Some options do not go together, such as --sandbox and --display: cslinux --help says which.";
    }
}
