using System.Reflection;
using CsLinux.Bundles;

namespace CsLinux.Cli;

/// <summary>
/// <c>cslinux bundle</c>'s own command line: what of it is not <c>cslinux run</c>'s, and the words of
/// the options that are, which the bundle keeps.
/// </summary>
internal sealed class BundleRequest
{
    /// <summary>Options that name files of the maker's computer, or a run's own business: a bundle cannot keep them.</summary>
    private static readonly HashSet<string> s_refused =
        ["-c", "--command", "--image", "--distro", "--initrd", "--disk", "--disk-ro", "--data", "--record", "--replay", "--restore", "--save-snapshot", "--put", "--get", "-t", "--tty"];

    public string? Output { get; set; }
    public string? Name { get; set; }
    public string? Stub { get; set; }
    public bool Template { get; set; } = true;
    public string? Image { get; set; }
    public List<string> Options { get; } = [];
    public string[] Args { get; set; } = [];

    /// <summary>Checks an option of the run's that the bundle is to keep.</summary>
    public static void Check(string option)
    {
        if (option is "-t" or "--tty") throw new ArgumentException("bundle: -t is not needed: a bundle's program has a terminal when the bundle has one");
        if (s_refused.Contains(option)) throw new ArgumentException($"bundle: {option} cannot be kept in a bundle");
    }

    /// <summary>The bundle's name: --name, else the file's without its extension.</summary>
    public string BundleName()
    {
        string name = Name ?? Path.GetFileName(Output!);
        if (Name is null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!Volume.IsName(name)) throw new ArgumentException($"bundle: name '{name}': letters, digits, '.', '_' and '-', starting with a letter or digit (--name gives one)");
        return name;
    }

    /// <summary>Makes the bundle, and says what a person who gives it away should know.</summary>
    public void Make(CsLinux.Oci.OciImage image, MachineConfig config, bool console, string version)
    {
        string? self = BundleRun.OwnFile();
        string stub = Stub ?? self ?? throw new ArgumentException("bundle: this cslinux is not a native executable, which a bundle is made of: give one with --stub <cslinux>");
        // The template is of this build of cslinux: another stub makes its own at its first run.
        var manifest = new BundleManifest
        {
            Name = BundleName(), MadeBy = version, Created = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            Image = Image!, ImageId = image.Id, Options = Options, Args = [.. Args],
        };
        if (File.Exists(Output) && Path.GetFullPath(stub) == Path.GetFullPath(Output!)) throw new ArgumentException("bundle: -o names the cslinux the bundle is made of");
        BundleWriter.Write(Output!, stub, image, manifest, Template && Stub is null && !console ? config : null);

        static string MiB(long n) => (n / (1024.0 * 1024)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " MiB";
        long total = new FileInfo(Output!).Length;
        Console.WriteLine($"{Output}: {MiB(total)} (image {MiB(manifest.ImageFile.Length)}{(manifest.Template is { } t ? $", boot template {MiB(t.Length)}" : "")})");
        foreach (var m in config.Mounts) Console.WriteLine($"  asks to mount the host's {m.HostPath} at {m.GuestPath}{(m.ReadOnly ? " (read-only)" : "")}");
        foreach (var line in Notes(image.Config, config)) Console.WriteLine("  " + line);
    }

    private IEnumerable<string> Notes(CsLinux.Oci.ImageConfig image, MachineConfig config)
    {
        foreach (var v in image.Volumes)
            if (!config.Volumes.Any(x => x.GuestPath == v.TrimEnd('/')) && !config.Mounts.Any(x => x.GuestPath == v.TrimEnd('/')))
                yield return $"{v} is lost at each exit (the image calls it a volume): -v data:{v} keeps it";
        var published = Published().ToHashSet();
        foreach (var p in image.ExposedPorts)
        {
            string port = p.EndsWith("/tcp", StringComparison.Ordinal) ? p[..^4] : p;
            if (!published.Contains(port)) yield return $"port {p} is not published (the image exposes it): -p <host port>:{port} does";
        }
        for (int i = 0; i + 1 < Options.Count; i++)
            if (Options[i] is "-e" or "--env" && Options[i + 1].Contains('='))
            {
                yield return "the values of -e can be read in the file: -e NAME, without a value, takes the variable of whoever runs it";
                break;
            }
    }

    // The guest ports of -p, as an image's configuration writes them ("80", "53/udp").
    private IEnumerable<string> Published()
    {
        for (int i = 0; i + 1 < Options.Count; i++)
            if (Options[i] is "-p" or "--publish")
            {
                var (network, _, guest) = CliArgs.ParsePublish(Options[i + 1]);
                yield return guest[(guest.LastIndexOf(':') + 1)..] + (network == "udp" ? "/udp" : "");
            }
    }
}

/// <summary>This executable as a bundle: its image, and the command line <c>cslinux run</c> gets for it.</summary>
internal sealed class BundleRun(BundleFile file)
{
    /// <summary>The word that, as the first argument, starts options of cslinux's own.</summary>
    public const string Word = "--cslinux";

    private const string Usage = """
        usage: <program> [args...]
               <program> --cslinux [options] [-- args...]
               <program> --cslinux --info|--licenses|--verify|--version|--help

        This program is a bundle: a Linux image (linux/arm64) and cslinux, which runs it. Its
        arguments are the image's program's. When the first one is --cslinux, options of
        `cslinux run` follow, up to --, over the ones the bundle was made with: -m, --cpus, -p,
        -v, -e, -w, -u, --allow, --jit, --hypervisor, ... (docs/bundles.md and docs/cli.md of
        https://github.com/guitarrapc/cs-linux).

              --allow-access  let the bundle use what it asks for of this computer (host
                          directories, variables, the network) without a question
              --info      what the bundle holds, and the options it was made with
              --licenses  the licenses of cslinux and of the Linux kernel in it
              --verify    check the bundle's contents against its digests
              --version   the version of cslinux in it
        """;

    public BundleFile File { get; } = file;
    public string Name => File.Manifest.Name;

    /// <summary>The words of the command line in front of the image: the bundle's options, then from <see cref="OwnOptions"/> on the run's.</summary>
    public string[] CommandLine { get; private set; } = [];
    /// <summary>Where the run's own options start in <see cref="CommandLine"/>.</summary>
    public int OwnOptions { get; private set; }
    /// <summary>Where the image is in <see cref="CommandLine"/>; the program's arguments follow.</summary>
    public int ImageAt { get; private set; }

    // Not RuntimeFeature.IsDynamicCodeSupported: PublishAot turns that off for `dotnet run` as well.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location is what is asked about.")]
    private static bool IsNative => typeof(BundleRun).Assembly.Location.Length == 0;

    /// <summary>This process's executable, when it is a native cslinux; null under the .NET runtime.</summary>
    public static string? OwnFile()
    {
        if (!IsNative) return null;
        // The file that runs, whatever its name has become since.
        if (OperatingSystem.IsLinux() && System.IO.File.Exists("/proc/self/exe")) return "/proc/self/exe";
        return Environment.ProcessPath;
    }

    /// <summary>The bundle this process is, or null for cslinux itself.</summary>
    public static BundleRun? Find()
    {
        // Under the .NET runtime (the tests) the executable is dotnet's: a variable names the bundle.
        string? path = IsNative ? OwnFile() : Environment.GetEnvironmentVariable("CSLINUX_TEST_BUNDLE");
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            return BundleFile.Open(path) is { } f ? new BundleRun(f) : null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or FileNotFoundException)
        {
            // An executable that may be run and not read is no bundle that could work, and cslinux needs no file.
            return null;
        }
    }

    /// <summary>
    /// Makes <see cref="CommandLine"/> of the program's arguments; returns an exit code instead when
    /// they ask about the bundle.
    /// </summary>
    public int? Read(string[] args, string version)
    {
        var m = File.Manifest;
        string[] own = [], rest = args;
        if (args.Length > 0 && args[0] == Word)
        {
            int end = Array.IndexOf(args, "--");
            own = end < 0 ? args[1..] : args[1..end];
            rest = end < 0 ? [] : args[(end + 1)..];
            if (own is [var question] && end < 0 && Answer(question, version) is int code) return code;
        }
        CommandLine = ["run", .. m.Options, .. own, m.Image, .. rest.Length > 0 ? rest : [.. m.Args]];
        OwnOptions = 1 + m.Options.Count;
        ImageAt = OwnOptions + own.Length;
        return null;
    }

    private int? Answer(string question, string version)
    {
        switch (question)
        {
            case "--help" or "-h":
                Console.WriteLine(Usage);
                return 0;
            case "--version":
                Console.WriteLine("cslinux " + version);
                return 0;
            case "--info":
                Info(version);
                return 0;
            case "--licenses":
                Licenses(Console.Out);
                return 0;
            case "--verify":
                var bad = File.Verify();
                foreach (var b in bad) Console.Error.WriteLine($"{Name}: the {b} is damaged");
                if (bad.Count > 0) return 1;
                Console.WriteLine($"{Name}: ok");
                return 0;
            default:
                return null;
        }
    }

    private void Info(string version)
    {
        var m = File.Manifest;
        using var image = File.OpenImage();
        var c = image.Config;
        void Line(string name, string value) => Console.WriteLine($"{name + ":",-12}{value}");
        Line("name", m.Name);
        Line("image", m.Image + (m.ImageId is null ? "" : $" ({m.ImageId[..Math.Min(12, m.ImageId.Length)]})"));
        Line("made", $"{m.Created} by cslinux {m.MadeBy}; runs cslinux {version}");
        Line("options", Quote(m.Options));
        Line("args", m.Args.Count > 0 ? Quote(m.Args) : "the image's");
        Line("entrypoint", Quote(c.Entrypoint));
        Line("cmd", Quote(c.Cmd));
        if (c.ExposedPorts.Count > 0) Line("exposes", string.Join(' ', c.ExposedPorts));
        if (c.Volumes.Count > 0) Line("volumes", string.Join(' ', c.Volumes));
        Line("data", VolumeDirectory);
        Line("size", $"{File.Length} bytes: cslinux {File.StubLength}, image {m.ImageFile.Length}, boot template {m.Template?.Length ?? 0}");
    }

    internal static string Quote(IEnumerable<string> words)
        => string.Join(' ', words.Select(w => w.Length > 0 && w.All(c => char.IsAsciiLetterOrDigit(c) || "-_=+:,./@%*".Contains(c)) ? w : "'" + w.Replace("'", "'\\''") + "'"));

    /// <summary>The licenses and notices of the executable, which a release's archive has beside it and a bundle within it.</summary>
    internal static void Licenses(TextWriter output)
    {
        var assembly = typeof(BundleRun).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("notices/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            output.WriteLine($"==> {name["notices/".Length..].Replace('\\', '/')} <==");
            output.WriteLine();
            using var r = new StreamReader(assembly.GetManifestResourceStream(name)!);
            output.WriteLine(r.ReadToEnd());
        }
        output.WriteLine("The programs of the bundled image have licenses of their own.");
    }

    /// <summary>Where the bundle's named volumes are: a directory of its own, so that they are never another program's.</summary>
    public string VolumeDirectory => VolumeDirectoryOf(Name);

    public static string VolumeDirectoryOf(string name) => Path.Combine(Volume.Directory, "bundles", name);

    /// <summary>
    /// -v's value in a bundle: a name is always a volume of the bundle's, and a path (./dir, ../dir,
    /// ~/dir, /dir) a host directory, or a volume's file (*.img), from where the bundle runs. Which
    /// it is does not depend on what is in the current directory, as <see cref="CliArgs.ParseVolume"/>'s does.
    /// </summary>
    /// <param name="running">Whether the bundle runs now: the directory must exist.</param>
    internal static object ParseVolume(string v, string name, bool running)
    {
        if (!BindSpec.Split(v, out string source, out var parts) || source == "" || parts.Length > 2 || !parts[0].StartsWith('/')
            || (parts.Length == 2 && parts[1] is not ("ro" or "rw")))
            throw new ArgumentException($"expected <host>:<guest>[:ro] or <volume>:<guest>[:ro], got '{v}'");
        bool readOnly = parts.Length == 2 && parts[1] == "ro";
        if (Volume.IsName(source)) return new Volume(Path.Combine(VolumeDirectoryOf(name), source + ".img"), parts[0], readOnly);
        string host = source is "~" || source.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), source[1..]) : source;
        if (source.EndsWith(".img", StringComparison.Ordinal)) return new Volume(host, parts[0], readOnly);
        // As written until it runs, for the summary: it is another directory there.
        if (!running) return new Mount(source, parts[0], readOnly);
        if (!Directory.Exists(host)) throw new ArgumentException($"--volume: {source} is not a directory");
        return new Mount(Path.GetFullPath(host), parts[0], readOnly);
    }

    /// <summary>The variables of this process that the bundle's own entries (before <paramref name="own"/>) pass on.</summary>
    internal static IEnumerable<string> HostVariables(List<string> env, int own)
    {
        var given = env.Skip(own).Select(e => e.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
        return env.Take(own).Where(e => !e.Contains('=') && !given.Contains(e) && Environment.GetEnvironmentVariable(e) is not null).Distinct();
    }

    /// <summary>
    /// The environment for the program: NAME alone is this process's variable, when it has one, and
    /// the run's own entries (from <paramref name="own"/> on) take the place of the bundle's.
    /// </summary>
    internal static List<string> Environ(List<string> env, int own)
    {
        static string NameOf(string e) => e.IndexOf('=') is >= 0 and var i ? e[..i] : e;
        var given = env.Skip(own).Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var result = new List<string>();
        for (int i = 0; i < env.Count; i++)
        {
            if (i < own && given.Contains(NameOf(env[i]))) continue;
            if (env[i].Contains('=')) result.Add(env[i]);
            else if (Environment.GetEnvironmentVariable(env[i]) is { } value) result.Add(env[i] + "=" + value);
        }
        return result;
    }
}
