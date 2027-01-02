using System.Diagnostics;
using CsLinux.Cli;
using CsLinux;

// The CLI's own lines end with "\n" on every platform, as go-linux's do, so its output is the
// same on Windows as on Linux. Guest output, copied through raw, keeps whatever bytes it carries.
// --jit=none runs on cslinux's own decoded-form interpreter in the CLI (one CPU; docs/speed.md);
// CSLINUX_INTERP=kwemu runs kwemu's instead. The library's default stays kwemu's. Before any
// machine is made: the library reads the variable once.
if (Environment.GetEnvironmentVariable("CSLINUX_INTERP") is null or "") Environment.SetEnvironmentVariable("CSLINUX_INTERP", "decoded");
Console.Out.NewLine = "\n";
Console.Error.NewLine = "\n";

const string Usage = """
    usage: cslinux run [options] <image> [args...]
           cslinux pull [--from docker|podman|<engine address>] <image>...
           cslinux load [-i <file>]
           cslinux save -o <file> <image>
           cslinux images
           cslinux rmi <image>...
           cslinux dockerd [-H <address>]
           cslinux info
           cslinux version
           cslinux [options]
           cslinux [options] -c <command>
           cslinux [options] -- <program> [args...]

    Boots a Linux machine inside this process. Without a command its console is connected to
    the terminal. With one, the command runs in the guest (through its session service), its
    output and exit code become cslinux's, and the machine stops. With --image and no command,
    the image's entrypoint runs.

    options:
      -m, --memory <MiB>      guest memory (default: 256)
          --cpus <n>          guest CPUs (default 1, at most 16); more than one runs the SMP kernel,
                              one instance per CPU on threads of its own (--jit=block on each).
                              A fraction (0.5, 1.5; at least 0.01) limits the processor time the
                              machine may use, on as many CPUs as that takes
          --trim <seconds>    every <seconds>, give the host memory behind the guest's free pages
                              back to the operating system (pauses the guest a few milliseconds)
          --no-free-page-reporting
                              offer no virtio balloon: the guest's free memory is not given back
                              while it runs (by default the kernel reports free 256 KiB blocks and
                              the host gives their memory back at once, with no pause)
          --cmdline <text>    kernel command line (default: the kernel's own)
          --initrd <file>     initramfs (cpio) in place of the kernel's base one
          --disk <file>       attach a disk image (repeatable; /dev/wda, /dev/wdb, ...)
          --disk-ro <file>    attach a disk image read-only
          --data <file>       a persistent data disk, made on first use: with --distro, the
                              distribution's changes (what apt or apk installed) are kept there
                              instead of in memory, for the next boot with the same file
          --image <image>     run in a linux/arm64 OCI image: a reference (alpine, ghcr.io/o/r:tag),
                              pulled once and cached; or a path: an OCI image layout (a directory
                              or a tar of one), a docker save archive, or a converted image.
                              The cache is CSLINUX_IMAGE_CACHE, or the user's cache directory;
                              CSLINUX_REGISTRY_USER and CSLINUX_REGISTRY_PASSWORD log in to pull
          --distro <name|file> boot a distribution as the root, under an overlay kept in memory:
                              alpine (apk) or debian (apt), downloaded once from unkernel's release
                              and cached, or an image file (erofs or ext4 labelled kwroot). Without
                              it the root is the base system (BusyBox, no package manager)
          --jit[=block|region|none]
                              how the guest's code runs: block (the default) translates each hot
                              basic block to machine code, where this host can run code it writes
                              (else the guest CPU interprets); region (also plain --jit) compiles
                              hot regions through the guest CPU's JIT to .NET code; none: the
                              guest CPU interprets everything (on one CPU, cslinux's own
                              interpreter; CSLINUX_INTERP=kwemu for kwemu's)
          --jit-memory <MiB>  the most memory the block JIT's machine code may take (64-1024,
                              default 1024); when it is full, all of it is made again
          --hypervisor        run the guest's code unchanged in a virtual machine (up to 15 CPUs):
                              macOS on Apple silicon (the executable needs the hypervisor
                              entitlement) or Linux on arm64 with KVM (access to /dev/kvm);
                              where there is none, the guest's code runs by --jit
          --direct            run the guest's own code on this computer's processor, unchanged, in
                              processes that have the guest's memory and little else; its kernel
                              runs as always. Several times faster for long work. Linux 6.12 or
                              later on arm64 with 4 KiB pages (cslinux info says whether here);
                              elsewhere, and with --hypervisor or --deterministic, it says why not
                              and the code runs by --jit. The guest then has this processor's
                              instructions. --direct=none: not even with CSLINUX_DIRECT=1
          --sandbox           run the machine's engine in a process of its own that can open no file,
                              make no connection and start no program (Linux, seccomp and Landlock),
                              a second wall around the guest. Fails where there is no such wall.
                              Not with --display, --hypervisor or --deterministic. On Linux it is
                              the default of cslinux run, which says so where it runs without;
                              --sandbox=none turns it off
          --deterministic     run on virtual time with seeded randomness, one CPU at a time, so a
                              run repeats exactly (for reproducing failures)
          --record <file>     --deterministic, and write which idle took each host event to <file>
          --replay <file>     --deterministic, giving host events to the idles <file> recorded, so
                              the run repeats the recorded one instruction for instruction
          --display[=<w>x<h>] give the guest a display (/dev/fb0, default 1024x768) with an evdev
                              keyboard, mouse and tablet, shown by a web page that cslinux serves
          --display=window    show each Wayland app of the guest as a window of its own in that
                              page (wland's relay, kw.wayland=1; Debian; with --gpu --gl GL apps
                              draw on the page's GPU); run apps plainly or with `wland CMD`
          --sound             give the guest a sound card (ALSA hw:0,0, playback), played by the
                              display's page (needs --display)
          --gpu               give the guest a virtio-gpu (/dev/dri/card0, KMS) on the display, so
                              KMS clients (Wayland compositors, X's modesetting) show there (needs --display)
          --gl                offload the guest's GL to the display page's WebGL2 through unkernel's
                              virglrenderer, downloaded on first use: with --gpu as virgl 3D on the
                              virtio-gpu, else for Mesa's virpipe driver (needs --display)
          --va                decode the guest's video (VA-API: VP9, H.264, AV1, HEVC) with the
                              display page's WebCodecs; implies --gpu (needs --display)
          --display-vnc <port>
                              show what a VNC server in the guest draws (its TCP port, no password)
                              once one listens there, instead of /dev/fb0; implies --display
          --display-listen [<ip>:]<port>
                              where that page is served (default 127.0.0.1:6080; port 0: any)
          --display-wait      boot once a page shows the display, so that programs that start
                              with the machine find its GL and video decoding (needs --display)
      -v, --volume <host>:<guest>[:ro]
                              mount a host directory at a guest path (repeatable; :ro for read-only).
                              A name that is no directory (pgdata:/var/lib/postgresql/data) is a
                              volume, as docker's: a disk of its own, ext4, made on first use
                              and kept in the cache directory (a file: <file>.img:<guest>)
      -c, --command <text>    run <text> with sh -c in the guest
      -e, --env KEY=VALUE     environment of the command (repeatable)
      -w, --workdir <dir>     working directory of the command
      -u, --user <user>       user the command runs as
      -t, --tty               run the command on a terminal (pty) of the guest
          --put <host>:<dir>  copy a host file or directory into a guest directory first (repeatable)
          --get <path>:<host> copy a guest file or directory into a host directory afterwards (repeatable)
      -p, --publish [<ip>:]<host port>:<guest port>[/udp]
                              carry connections to a host port (on 127.0.0.1 unless <ip> is
                              given) to a port of the guest, TCP or with /udp datagrams (repeatable)
          --allow <host>[:<port>]
                              let the guest reach a host: a name, *.suffix, an address, a
                              prefix (10.0.0.0/8) or * for every host (repeatable; default: no
                              network). The guest gets eth0 (10.0.2.15) and a DNS server
          --deny <host>[:<port>]
                              block a host whatever --allow says (repeatable)
          --allow-private-ip  let --allow rules cover private and loopback addresses too
          --proxy <url>       make the guest's TCP connections through this HTTP proxy (CONNECT),
                              which also resolves the names (e.g. --proxy "$HTTPS_PROXY"); UDP is refused
          --console           also show the guest's console (boot log) on stderr
          --save-snapshot <file>
                              once the command has exited, save the machine to <file>, every
                              process it left running included (start them with `&`), for
                              --restore in this or another process. Needs a command (-c or --)
          --restore <file>    continue a machine --save-snapshot saved instead of booting one:
                              its processes and files go on, and the command (or the console)
                              runs in it. Give the same --image (or none) and, for --allow, a
                              snapshot saved with a network; memory and CPUs are the snapshot's
          --timeout <sec>     stop the machine after this many seconds

    commands (like docker's):
      run       run an image's program: the options above, then the image, then the arguments
                to its entrypoint (in place of its Cmd). Also --entrypoint <program>, --as-init
                (the program is process 1 of the image's root, for systemd and other inits,
                which work only so), and -i, which is taken and ignored (stdin is always given to the program). Memory is
                512 MiB unless -m says otherwise. Ctrl-C sends the image's stop signal, and
                SIGKILL 10 s later; a second Ctrl-C stops the machine
      pull      pull images to the cache and print their sizes. With --from, copy them from a
                container engine of this computer instead of a registry, under the names it
                has for them: docker (DOCKER_HOST, else Docker's socket), podman
                (CONTAINER_HOST, else Podman's socket), or an address (unix://PATH,
                npipe:////./pipe/NAME, tcp://HOST:PORT). Only the engine's linux/arm64 variant
                is taken (pull it there with --platform linux/arm64)
      load      load the images of a tar (docker save, podman save, an OCI layout's tar; plain,
                gzip or zstd) from <file> or stdin into the cache, under the names it gives
                them, as docker load does: `docker save alpine | cslinux load`
      save      write an image to a file in the converted form, which --image and run take
      images    list the images of the cache
      rmi       remove images from the cache
      dockerd   serve the Docker Engine API, for the docker command and its libraries: each
                container is a machine of this process. -H is tcp://HOST:PORT or unix://PATH
                (default tcp://127.0.0.1:2375); use it with DOCKER_HOST set to the same
      info      list cslinux's features: whether each can be used on this host, and the option
                that uses it or the reason why it cannot be
      version   print cslinux's version
    """;

if (args.Length == 1 && args[0] == "version")
{
    Console.WriteLine("cslinux " + Version());
    return 0;
}
if (args.Length > 0 && args[0] == "info")
{
    if (args.Length > 1)
    {
        bool help = args[1] is "-h" or "--help";
        if (!help) Console.Error.WriteLine($"cslinux: info: unexpected argument {args[1]}");
        (help ? Console.Out : Console.Error).WriteLine(Usage);
        return help ? 0 : 2;
    }
    foreach (var line in HostInfo.Lines(HostFeatures.CheckAll())) Console.WriteLine(line);
    return 0;
}

if (args.Length > 0 && args[0] is "pull" or "load" or "save" or "images" or "rmi")
{
    try
    {
        return ImageCommand(args[0], args[1..]);
    }
    catch (Exception e) when (e is ArgumentException or FormatException or IOException or InvalidDataException or UnauthorizedAccessException
        or CsLinux.Oci.ImageConversionException or CsLinux.Oci.ImagePlatformException)
    {
        Console.Error.WriteLine("cslinux: " + e.Message);
        if (e is ArgumentException) Console.Error.WriteLine(Usage);
        return e is ArgumentException ? 2 : 1;
    }
}
if (args.Length > 0 && args[0] == "dockerd")
{
    string address = "tcp://127.0.0.1:2375";
    for (int i = 1; i < args.Length; i++)
    {
        if (args[i] is "-H" or "--host" && i + 1 < args.Length) address = args[++i];
        else if (args[i] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        else
        {
            Console.Error.WriteLine($"cslinux: dockerd: unexpected argument {args[i]}");
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }
    CsLinux.Engine.DockerDaemon daemon;
    try
    {
        daemon = CsLinux.Engine.DockerDaemon.Listen(address, new CsLinux.Engine.EngineOptions { Images = ImageOptions() });
    }
    catch (Exception e) when (e is ArgumentException or FormatException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine("cslinux: " + e.Message);
        return e is System.Net.Sockets.SocketException ? 1 : 2;
    }
    using (daemon)
    {
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
        Console.Error.WriteLine($"cslinux: serving the Docker Engine API; use it with DOCKER_HOST={daemon.Host}");
        await done.Task;
    }
    return 0;
}
bool runMode = args.Length > 0 && args[0] == "run";

var config = new MachineConfig { Jit = GuestJit.BasicBlock, JitWarmup = 5_000_000 };
string[]? program = null;
var env = new List<string>();
string? workdir = null, user = null, entrypoint = null;
bool asInit = false;
string[]? runArgs = null;
bool showConsole = false, tty = false;
var puts = new List<(string Host, string Guest)>();
var gets = new List<(string Guest, string Host)>();
var publish = new List<(string Network, System.Net.IPEndPoint Host, string Guest)>();
var allow = new List<string>();
var deny = new List<string>();
bool allowPrivate = false;
double? timeout = null;
string? saveSnapshot = null;
MachineSnapshot? restore = null;
var displayListen = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 6080);
bool displayWait = false;
MachineSandbox? sandbox = null;
bool? direct = null;
bool sandboxByDefault = false;
string? noSandbox = null, imageName = null;
try
{
    if (runMode) config.MemoryBytes = 512UL << 20;
    for (int i = runMode ? 1 : 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "-m" or "--memory": config.MemoryBytes = ulong.Parse(Next()) << 20; break;
            case "--trim": config.TrimInterval = TimeSpan.FromSeconds(double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture)); break;
            case "--cpus": (config.Cpus, config.CpuLimit) = CliArgs.Cpus(Next()); break;
            case "--jit-memory": config.JitCodeBytes = long.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) << 20; break;
            case "--cmdline": config.Cmdline = Next(); break;
            case "--no-free-page-reporting": config.FreePageReporting = false; break;
            case "--initrd": config.Initrd = File.ReadAllBytes(Next()); break;
            case "--disk": config.Disks.Add(new Disk(File.Open(Next(), FileMode.Open, FileAccess.ReadWrite))); break;
            case "--disk-ro": config.Disks.Add(new Disk(File.OpenRead(Next()), readOnly: true)); break;
            case "--data": config.Disks.Add(Disk.Data(Next())); break;
            case "--image": (config.Image, imageName) = (null, Next()); break;
            case "--distro": (config.Image, imageName) = (DistroImage.Open(DistroPath(Next())), null); break;
            case "--jit" or "--jit=region": config.Jit = GuestJit.Region; break;
            case "--jit=block": config.Jit = GuestJit.BasicBlock; break;
            case "--jit=none" or "--no-jit": config.Jit = GuestJit.None; break;
            case "--sandbox" or "--sandbox=process": sandbox = MachineSandbox.Process; break;
            case "--sandbox=none": sandbox = MachineSandbox.None; break;
            case "--direct": direct = true; break;
            case "--direct=none": direct = false; break;
            case "--hypervisor": config.Hypervisor = true; break;
            case "--deterministic": config.Deterministic = true; break;
            case "--record": config.Deterministic = true; config.DeterministicRecord = Next(); break;
            case "--replay": config.Deterministic = true; config.DeterministicReplay = Next(); break;
            case "-v" or "--volume":
                switch (CliArgs.ParseVolume(Next()))
                {
                    case Mount m: config.Mounts.Add(m); break;
                    case Volume v: config.Volumes.Add(v); break;
                }
                break;
            case "-c" or "--command": program = ["sh", "-c", Next()]; break;
            case "-e" or "--env": env.Add(Next()); break;
            case "-w" or "--workdir": workdir = Next(); break;
            case "-u" or "--user": user = Next(); break;
            case "-p" or "--publish": publish.Add(CliArgs.ParsePublish(Next())); break;
            case "--allow": allow.Add(Next()); break;
            case "--deny": deny.Add(Next()); break;
            case "--allow-private-ip": allowPrivate = true; break;
            case "--proxy": config.Network.Proxy = CliArgs.ParseProxy(Next()); break;
            case "--console": showConsole = true; break;
            case "--save-snapshot": saveSnapshot = Next(); break;
            case "--restore":
                using (var f = File.OpenRead(Next())) restore = MachineSnapshot.Read(f);
                break;
            case "--display": config.Display = DisplaySize.Default; break;
            case "--display=window": config.Display = DisplaySize.Default; config.Wayland = true; break;
            case var a when a.StartsWith("--display="): config.Display = DisplaySize.Parse(a["--display=".Length..]); break;
            case "--display-vnc":
                config.DisplayVncPort = int.TryParse(Next(), System.Globalization.CultureInfo.InvariantCulture, out int vncPort) && vncPort is > 0 and <= 65535
                    ? vncPort : throw new ArgumentException("--display-vnc needs a port of the guest");
                config.Display ??= DisplaySize.Default;
                break;
            case "--display-listen": displayListen = CliArgs.ParseListen(Next()); break;
            case "--display-wait": displayWait = true; break;
            case "--sound": config.Sound = true; break;
            case "--gpu": config.Gpu = true; break;
            case "--gl": config.Gl = true; break;
            case "--va": config.Va = config.Gpu = true; break;
            case "-t" or "--tty": tty = true; break;
            case "--put": { var (a, b) = CliArgs.SplitPair(Next(), hostFirst: true); puts.Add((a, b)); break; }
            case "--get": { var (a, b) = CliArgs.SplitPair(Next(), hostFirst: false); gets.Add((a, b)); break; }
            case "--timeout": timeout = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--" when !runMode: program = args[(i + 1)..]; i = args.Length; break;
            case "--entrypoint" when runMode: entrypoint = Next(); break;
            case "--as-init" when runMode: asInit = true; break;
            case "-i" or "--interactive" when runMode: break;
            case var a when runMode && (!a.StartsWith('-') || (a == "--" && i + 1 < args.Length)):
                if (a == "--") i++;
                imageName = args[i];
                runArgs = args[(i + 1)..];
                i = args.Length;
                break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
    foreach (var spec in allow) config.Network.Allow.Add(CliArgs.ParseRule("--allow", spec, allowPrivate));
    foreach (var spec in deny) config.Network.Deny.Add(CliArgs.ParseRule("--deny", spec, false));
    // Only when asked (CSLINUX_DIRECT=1 asks for every machine; --direct=none is above it).
    if (direct is { } asked) config.DirectExecution = asked;
    if (sandbox is { } wall) config.Sandbox = wall;
    else if (runMode && OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CSLINUX_SANDBOX")))
    {
        // An image's program runs behind the process wall where the system has one, unless told otherwise.
        string? why = CliArgs.NoSandbox(config);
        if (why is null) (config.Sandbox, sandboxByDefault) = (MachineSandbox.Process, true);
        else noSandbox = $"cslinux: running without the process sandbox: {why} (--sandbox=none leaves this line out)";
    }
    // The options say what machine it is: its base system boots while an image that is not in the cache is prepared.
    if (imageName != null) config.Image = OpenImage(imageName, showConsole || restore != null ? null : config);
    if (runMode)
    {
        if (config.Image is not CsLinux.Oci.OciImage runImage || runArgs is null) throw new ArgumentException("run needs an image");
        if (program != null) throw new ArgumentException("run takes the program after the image, not -c");
        var c = runImage.Config;
        program = entrypoint != null ? [entrypoint, .. runArgs] : [.. c.Entrypoint, .. runArgs.Length > 0 ? runArgs : c.Cmd];
        if (program.Length == 0) throw new ArgumentException("the image names no program (no Entrypoint or Cmd): give one after the image");
    }
    if (program is { Length: 0 }) throw new ArgumentException("no program after --");
    if (program == null && config.Image is CsLinux.Oci.OciImage image)
    {
        var c = image.Config;
        program = [.. c.Entrypoint, .. c.Cmd];
        if (program.Length == 0) throw new ArgumentException("the image names no program (no Entrypoint or Cmd): give one with -c or --");
    }
    if (allowPrivate && allow.Count == 0) throw new ArgumentException("--allow-private-ip needs --allow");
    if (config.Network.Proxy is not null && allow.Count == 0) throw new ArgumentException("--proxy needs --allow");
    if (displayListen.Port != 6080 || !displayListen.Address.Equals(System.Net.IPAddress.Loopback))
        if (config.Display is null) throw new ArgumentException("--display-listen needs --display");
    if (displayWait && config.Display is null) throw new ArgumentException("--display-wait needs --display");
    if (config.Gpu && config.Display is null) throw new ArgumentException("--gpu needs --display");
    if (config.Gl && config.Display is null) throw new ArgumentException("--gl needs --display (its page renders the GL)");
    if (config.Va && config.Display is null) throw new ArgumentException("--va needs --display (its page decodes the video)");
    if (config.Sound && config.Display is null) throw new ArgumentException("--sound needs --display (its page plays the sound)");
    if (program == null && (tty || puts.Count > 0 || gets.Count > 0)) throw new ArgumentException("-t, --put and --get need a command (-c or --)");
    if (saveSnapshot != null && program == null) throw new ArgumentException("--save-snapshot needs a command (-c or --)");
    if (saveSnapshot != null || restore != null)
    {
        // What a snapshot cannot carry: disks (their contents would no longer match the guest's
        // view of them), devices kept by the host or a page, and the run modes of their own.
        string flag = restore != null ? "--restore" : "--save-snapshot";
        if (config.Disks.Count > 0 || config.Volumes.Count > 0) throw new ArgumentException($"{flag} cannot be used with --disk, --data or volumes");
        if (config.Display != null || config.Sound || config.Gpu || config.Gl || config.Va) throw new ArgumentException($"{flag} cannot be used with --display, --sound, --gpu, --gl or --va");
        if (config.Hypervisor || config.Deterministic) throw new ArgumentException($"{flag} cannot be used with --hypervisor, --deterministic, --record or --replay");
    }
}
catch (Exception e) when (e is ArgumentException or FormatException or IOException or InvalidDataException)
{
    Console.Error.WriteLine("cslinux: " + e.Message);
    // The usage helps with a wrong argument, not with a file or an image that failed.
    if (e is ArgumentException or FormatException) Console.Error.WriteLine(Usage);
    return e is ArgumentException or FormatException ? 2 : 1;
}

if (noSandbox != null) Console.Error.WriteLine(noSandbox);

// Where Android or a package manager would not work, say why once (on stderr, before the machine starts).
string? hint = CliArgs.AndroidHint(asInit, config.Cpus, program) ?? CliArgs.Hint(config.Image is null, allow.Count > 0, program);
if (hint != null) Console.Error.WriteLine("cslinux: " + hint);

// The console's shell on the base system: exit and Ctrl-D stop the machine instead of respawning it
// (also in a machine saved for --restore, which may continue at the console).
if ((program == null || saveSnapshot != null) && config.Initrd == null && config.Image == null && restore == null)
    config.Initrd = ConsoleShell.EndOnExit(LinuxWasm2Cs.KernelBundle.Initrd);
var sw = Stopwatch.StartNew();
// The machine stops without unmounting: write the guest's caches to its disks first.
bool writable = config.Disks.Any(d => !d.ReadOnly) || config.Volumes.Any(v => !v.ReadOnly);
config.Console = program == null ? Console.OpenStandardOutput() : showConsole ? Console.OpenStandardError() : null;
// A fraction limits a restored machine too, which has the saved one's CPUs.
if (restore != null && config.CpuLimit != null) config.Cpus = 1;
Machine machine;
try
{
    machine = restore != null ? Machine.Restore(restore, config) : new Machine(config);
}
catch (ArgumentException e) when (restore != null)
{
    Console.Error.WriteLine("cslinux: --restore: " + e.Message);
    return 2;
}
catch (Exception e) when (e is ArgumentException or SandboxException)
{
    // A configuration the machine cannot have (too little memory for the kernel): told, not a crash.
    Console.Error.WriteLine("cslinux: " + e.Message + (e is SandboxException && sandboxByDefault ? " (--sandbox=none runs the image without the process sandbox)" : ""));
    return 1;
}
using var _machine = machine;
using var viewer = config.Display is null ? null : StartViewer(machine, displayListen);
if (config.Display is not null && viewer is null) return 1;
using var cts = new CancellationTokenSource();
if (timeout is double t) cts.CancelAfter(TimeSpan.FromSeconds(t));
if (displayWait && viewer is not null)
{
    // The guest asks for GL and video decoding as its programs start, and without a page they
    // fall back to the CPU for good (Mesa's software rendering, a software decoder).
    Console.Error.WriteLine($"cslinux: waiting for the display page at {viewer.Address}");
    using var waitStop = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; waitStop.Cancel(); };
    Console.CancelKeyPress += onCancel;
    try
    {
        await viewer.Shown.WaitAsync(CancellationTokenSource.CreateLinkedTokenSource(cts.Token, waitStop.Token).Token);
    }
    catch (OperationCanceledException)
    {
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }
}
// With a program, the first Ctrl-C or SIGTERM stops it as docker stop does (with the image's stop
// signal, then SIGKILL after 10 s), and what it wrote reaches the disks; the next stops the machine.
using var stop = new CancellationTokenSource();
void Interrupt()
{
    if (program != null && !stop.IsCancellationRequested) stop.Cancel();
    else cts.Cancel();
}
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Interrupt();
};
using var onTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c =>
{
    c.Cancel = true;
    Interrupt();
});

if (program != null)
{
    var size = tty ? Terminal.Size() : default;
    var command = new GuestCommand(program[0], program[1..])
    {
        Env = env, Dir = workdir, User = user, AsInit = asInit,
        Terminal = tty ? new GuestTerminal(size.Rows, size.Cols, Environment.GetEnvironmentVariable("TERM")) : null,
    };
    string stopSignal = (config.Image as CsLinux.Oci.OciImage)?.Config.StopSignalName ?? "TERM";
    return await RunProgram(machine, command, puts, gets, publish, tty, stopSignal, writable, saveSnapshot, stop.Token, cts.Token);
}

bool raw = !Console.IsInputRedirected && Terminal.TryEnterRaw();
try
{
    var run = machine.RunAsync(cts.Token);
    using var published = Publish(machine, publish);
    var input = new Thread(() =>
    {
        var stdin = Console.OpenStandardInput();
        var buf = new byte[256];
        int n;
        while ((n = stdin.Read(buf)) > 0)
        {
            // Ctrl-] stops the machine (the guest gets Ctrl-C itself in raw mode).
            int stop = Array.IndexOf(buf, (byte)0x1d, 0, n);
            if (stop >= 0)
            {
                if (writable) Sync(machine, cts.Token).Wait(TimeSpan.FromSeconds(10));
                cts.Cancel();
                return;
            }
            machine.Input(buf.AsSpan(0, n));
        }
        // The end of piped input: Ctrl-D at the start of a line, the console's end of file. The
        // shell's line editing asks for the cursor position (ESC [6n) at each prompt and takes
        // what arrives next as the answer: a new line first, and the Ctrl-D once it has read it.
        machine.Input("\n"u8);
        Thread.Sleep(200);
        machine.Input("\x04"u8);
    }) { IsBackground = true };
    input.Start();
    if (config.Mounts.Count > 0)
    {
        // The mounts are made before the first program the host runs: run one once the guest is up.
        _ = Task.Run(async () =>
        {
            try
            {
                await machine.ExecAsync(new GuestCommand("true"), cts.Token);
            }
            catch (GuestCommandException e)
            {
                Console.Error.Write($"\r\ncslinux: {e.Message}\r\n");
            }
            catch (Exception)
            {
            }
        });
    }
    var exit = await run;
    if (raw) Terminal.Restore();
    Console.Error.WriteLine($"\n[cslinux: {exit.Kind} (code {exit.Code}) after {sw.Elapsed.TotalSeconds:F1}s]");
    if (exit.Kind == ExitKind.Panic) Console.Error.WriteLine(exit.Message);
    return exit.Kind == ExitKind.Halt ? 0 : 1;
}
catch (IOException e)
{
    if (raw) { Terminal.Restore(); raw = false; }
    Console.Error.WriteLine("cslinux: " + e.Message);
    return 1;
}
finally
{
    if (raw) Terminal.Restore();
}

/// <summary>Runs one program in the guest with the host's stdin, stdout and stderr; returns its exit code.</summary>
static async Task<int> RunProgram(Machine machine, GuestCommand command, List<(string Host, string Guest)> puts, List<(string Guest, string Host)> gets,
    List<(string Network, System.Net.IPEndPoint Host, string Guest)> publish, bool tty, string stopSignal, bool sync, string? saveSnapshot,
    CancellationToken stop, CancellationToken ct)
{
    var run = machine.RunAsync(ct);
    Published ports;
    try
    {
        ports = Publish(machine, publish);
    }
    catch (IOException e)
    {
        Console.Error.WriteLine("cslinux: " + e.Message);
        return 125;
    }
    using var published = ports;
    bool raw = false;
    try
    {
        foreach (var (host, guest) in puts) await Copy.PutAsync(machine, host, guest, ct);
        raw = tty && !Console.IsInputRedirected && Terminal.TryEnterRaw();
        await using var p = await machine.StartProcessAsync(command, ct);
        // No thread of the pool may wait for the program: on a host of one or two processors the pool
        // has no other, and all else queued there (the 9P server's connection) waits for its new one.
        var output = new CommandOutput(name => Signal(p, name), Stop);
        var stdout = output.CopyAsync(p.Stdout, RedirectedOutput.Open(1));
        var stderr = output.CopyAsync(p.Stderr, RedirectedOutput.Open(2));
        if (Console.IsInputRedirected || tty)
        {
            _ = Task.Factory.StartNew(() =>
            {
                var stdin = Console.OpenStandardInput();
                var buf = new byte[16384];
                int n;
                bool lineStart = true;
                try
                {
                    while ((n = stdin.Read(buf)) > 0)
                {
                    // Ctrl-] hangs the session up (on a terminal the program gets Ctrl-C itself).
                    if (raw && Array.IndexOf(buf, (byte)0x1d, 0, n) >= 0) { _ = p.DisposeAsync(); return; }
                    p.WriteStdin(buf.AsSpan(0, n));
                    lineStart = buf[n - 1] == (byte)'\n';
                }
                }
                catch (IOException)
                {
                }
                // A terminal's input has no end: Ctrl-D at the start of a line is its end of file
                // (a line is ended first only if the input left one open: the terminal echoes it).
                if (tty)
                {
                    try { p.WriteStdin(lineStart ? "\x04"u8 : "\n\x04"u8); } catch (IOException) { }
                }
                p.CloseStdin();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        else
        {
            p.CloseStdin();
        }
        using var kill = ct.Register(() => Signal(p, "KILL"));
        using var stopping = stop.Register(Stop);
        void Stop()
        {
            Signal(p, stopSignal);
            _ = Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => Signal(p, "KILL"), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
        var status = await p.Exited.WaitAsync(ct);
        await Task.WhenAll(stdout, stderr);
        // As a container's other processes end with its first, so do the image's; a machine
        // being saved keeps them, so that they go on where it is restored.
        if (saveSnapshot == null) await machine.KillImageProgramsAsync(ct);
        // What the guest sent on published ports just before the command ended still reaches the host.
        await published.DrainAsync(TimeSpan.FromSeconds(2));
        if (raw) { Terminal.Restore(); raw = false; }
        foreach (var (guest, host) in gets) await Copy.GetAsync(machine, guest, host, ct);
        if (sync) await Sync(machine, ct);
        if (saveSnapshot != null) await SaveSnapshot(machine, saveSnapshot, ct);
        if (output.Stopped) return CommandOutput.ReaderGoneCode;
        return status.Signal != 0 ? 128 + status.Signal : status.ExitCode;
    }
    catch (Exception e)
    {
        if (raw) { Terminal.Restore(); raw = false; }
        // The command failed because the machine stopped: its end, which comes just after, says why.
        if (!run.IsCompleted) ((IAsyncResult)run).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(2));
        var exit = run.IsCompletedSuccessfully ? run.Result : null;
        if (exit is { Kind: ExitKind.Panic })
        {
            Console.Error.WriteLine("cslinux: kernel panic: " + exit.Message);
            return 125;
        }
        if (run.IsFaulted && run.Exception?.InnerException is { } failed)
        {
            // The kernel trapped (memory it was given that is no kernel's, as a broken snapshot's).
            Console.Error.WriteLine("cslinux: " + failed.Message);
            return 125;
        }
        if (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("cslinux: timed out");
            return 124;
        }
        Console.Error.WriteLine("cslinux: " + e.Message);
        return 125;
    }
}

/// <summary>Saves the machine to a file (through a temporary file beside it, so a failed save leaves no half-written one).</summary>
static async Task SaveSnapshot(Machine machine, string path, CancellationToken ct)
{
    MachineSnapshot snapshot;
    for (int attempt = 1; ; attempt++)
    {
        try
        {
            snapshot = await machine.SnapshotAsync(ct);
            break;
        }
        catch (SnapshotBlockedException) when (attempt < 3)
        {
        }
    }
    CsLinux.Cli.OutputFile.Write(path, snapshot.WriteTo);
}

static void Signal(GuestProcess p, string name)
{
    try
    {
        p.Signal(name);
    }
    catch (Exception e) when (e is IOException or ObjectDisposedException)
    {
    }
}

/// <summary>pull, save, images and rmi: the commands on the image cache.</summary>
static int ImageCommand(string name, string[] args)
{
    var options = ImageOptions();
    switch (name)
    {
        case "pull":
        {
            string? from = null;
            var references = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--from") from = i + 1 < args.Length ? args[++i] : throw new ArgumentException("--from needs docker, podman or an engine's address");
                else if (args[i].StartsWith("--from=", StringComparison.Ordinal)) from = args[i]["--from=".Length..];
                else if (args[i].StartsWith('-')) throw new ArgumentException($"pull: unexpected argument {args[i]}");
                else references.Add(args[i]);
            }
            if (references.Count == 0) throw new ArgumentException("pull needs an image");
            if (from != null)
            {
                string host = from is "docker" or "podman" ? CsLinux.Oci.OciImage.EngineHost(from) : from;
                foreach (var reference in references)
                {
                    try
                    {
                        PrintLoaded(CsLinux.Oci.OciImage.ImportAsync(reference, host, options).GetAwaiter().GetResult());
                    }
                    catch (CsLinux.Oci.ImagePlatformException e)
                    {
                        throw new IOException($"{reference}: {e.Message}; pull its linux/arm64 variant into the engine first (--platform linux/arm64)", e);
                    }
                }
                return 0;
            }
            foreach (var reference in references)
            {
                using var image = Pull(reference, options);
                Console.WriteLine($"{reference}: {image.Size / (1024.0 * 1024):F1} MiB");
            }
            return 0;
        }
        case "load":
        {
            string? input = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "-i" or "--input") input = i + 1 < args.Length ? args[++i] : throw new ArgumentException("-i needs a file");
                else if (args[i] is "-q" or "--quiet") { }
                else throw new ArgumentException($"load: unexpected argument {args[i]}");
            }
            if (input == null && !Console.IsInputRedirected) throw new ArgumentException("load reads a tar from stdin, or from -i <file>");
            if (input != null && Directory.Exists(input))
            {
                PrintLoaded(CsLinux.Oci.OciImage.LoadArchive(input, options));
                return 0;
            }
            using var stream = input == null ? Console.OpenStandardInput() : File.OpenRead(input);
            PrintLoaded(CsLinux.Oci.OciImage.LoadArchiveAsync(stream, options).GetAwaiter().GetResult());
            return 0;
        }
        case "save":
        {
            string? output = null, reference = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "-o" or "--output") output = i + 1 < args.Length ? args[++i] : throw new ArgumentException("-o needs a file");
                else if (reference == null && !args[i].StartsWith('-')) reference = args[i];
                else throw new ArgumentException($"save: unexpected argument {args[i]}");
            }
            if (output == null || reference == null) throw new ArgumentException("save needs -o <file> and an image");
            using var image = OpenImage(reference);
            CsLinux.Cli.OutputFile.Write(output, image.WriteTo);
            return 0;
        }
        case "images":
            if (args.Length != 0) throw new ArgumentException("images takes no arguments");
            // Listed before the header: a cache that cannot be read prints nothing but its error.
            var listed = CsLinux.Oci.OciImage.List(options).ToList();
            Console.WriteLine($"{"IMAGE ID",-14}{"SIZE",-12}{"CONVERTED",-22}REFERENCES");
            foreach (var i in listed)
            {
                Console.WriteLine($"{i.Id[..Math.Min(12, i.Id.Length)],-14}{$"{i.Size / (1024.0 * 1024):F1} MiB",-12}{i.Converted.ToLocalTime():yyyy-MM-dd HH:mm:ss}{"",-3}{string.Join(", ", i.References)}");
            }
            return 0;
        default:
            if (args.Length == 0) throw new ArgumentException("rmi needs an image");
            int status = 0;
            foreach (var reference in args)
            {
                try
                {
                    CsLinux.Oci.OciImage.Remove(reference, options);
                    Console.WriteLine(reference);
                }
                catch (FileNotFoundException e)
                {
                    Console.Error.WriteLine("cslinux: " + e.Message);
                    status = 1;
                }
            }
            return status;
    }
}

/// <summary>The release's version, or "(devel)" for a build of a checkout.</summary>
static string Version()
{
    foreach (var m in System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(Program).Assembly))
        if (m.Key == "CslinuxVersion") return "v" + m.Value;
    return "(devel)";
}

/// <summary>Tells of loaded images as docker load does.</summary>
static void PrintLoaded(IReadOnlyList<CsLinux.Oci.LoadedImage> loaded)
{
    foreach (var image in loaded)
    {
        if (image.References.Count == 0) Console.WriteLine($"Loaded image ID: sha256:{image.Id}");
        foreach (var name in image.References) Console.WriteLine($"Loaded image: {name}");
    }
}

static CsLinux.Oci.OciOptions ImageOptions(MachineConfig? bootAhead = null) => new()
{
    BootAhead = bootAhead,
    CacheDirectory = Environment.GetEnvironmentVariable("CSLINUX_IMAGE_CACHE"),
    Username = Environment.GetEnvironmentVariable("CSLINUX_REGISTRY_USER"),
    Password = Environment.GetEnvironmentVariable("CSLINUX_REGISTRY_PASSWORD"),
};

/// <summary>Pulls an image from its registry, or loads one from a path.</summary>
static CsLinux.Oci.OciImage Pull(string reference, CsLinux.Oci.OciOptions options)
{
    if (File.Exists(reference) || Directory.Exists(reference)) return OpenImage(reference);
    try
    {
        return CsLinux.Oci.OciImage.PullAsync(reference, options).GetAwaiter().GetResult();
    }
    catch (HttpRequestException e)
    {
        throw new IOException($"pull {reference}: {e.Message}", e);
    }
}

/// <summary>Starts the published ports; disposing the result stops them.</summary>
static Published Publish(Machine machine, List<(string Network, System.Net.IPEndPoint Host, string Guest)> publish)
{
    var ports = new List<PublishedPort>();
    foreach (var (network, host, guest) in publish)
    {
        PublishedPort port;
        try
        {
            port = machine.Publish(network, host, guest);
        }
        catch (System.Net.Sockets.SocketException e)
        {
            foreach (var p in ports) p.Dispose();
            throw new IOException($"-p {host}: {e.Message}", e);
        }
        port.Failed += e => Console.Error.Write($"\r\ncslinux: {host} -> {guest}: {e.Message}\r\n");
        ports.Add(port);
    }
    return new Published(ports);
}

/// <summary>Serves the machine's display; null (with the reason on stderr) when the address is taken.</summary>
static CsLinux.Viewer.DisplayViewer? StartViewer(Machine machine, System.Net.IPEndPoint endpoint)
{
    try
    {
        var viewer = CsLinux.Viewer.DisplayViewer.Start(machine, endpoint);
        Console.Error.WriteLine($"cslinux: display at {viewer.Address}");
        return viewer;
    }
    catch (System.Net.Sockets.SocketException e)
    {
        Console.Error.WriteLine($"cslinux: --display-listen {endpoint}: {e.Message}");
        return null;
    }
}

/// <summary>An image from a path (a converted image file, or one to convert and cache), or a reference (cached, or pulled).</summary>
// sync in the guest, so that what it wrote to its disks is in their files before the machine stops.
static async Task Sync(Machine machine, CancellationToken ct)
{
    try
    {
        await machine.SyncAsync(ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        Console.Error.WriteLine($"cslinux: sync before stopping failed: {e.Message}");
    }
}

// --distro's value: a file, else a distribution's name (fetched once into the cache).
static string DistroPath(string value)
{
    if (File.Exists(value) || !Distros.IsName(value)) return value;
    return Distros.FetchAsync(value, (file, size) => Console.Error.WriteLine($"cslinux: downloading {file} ({size / 1048576.0:F0} MB) from unkernel {Distros.Release}"))
        .GetAwaiter().GetResult();
}

static CsLinux.Oci.OciImage OpenImage(string path, MachineConfig? bootAhead = null)
{
    var options = ImageOptions(bootAhead);
    if (!File.Exists(path) && !Directory.Exists(path))
    {
        // A path (/dir, ./dir, ../dir, C:\dir) names a file, never an image to pull.
        if (Path.IsPathRooted(path) || path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal)
            || path.StartsWith(".\\", StringComparison.Ordinal) || path.StartsWith("..\\", StringComparison.Ordinal))
            throw new FileNotFoundException($"{path}: no such file or directory", path);
        try
        {
            return CsLinux.Oci.OciImage.Open(path, options);
        }
        catch (FileNotFoundException)
        {
            Console.Error.WriteLine($"cslinux: pulling {path}");
            return Pull(path, options);
        }
    }
    if (File.Exists(path))
    {
        // A converted image is an EROFS file system: its superblock's magic is at 1024.
        using var f = File.OpenRead(path);
        var magic = new byte[4];
        f.Position = 1024;
        if (f.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && BitConverter.ToUInt32(magic) == 0xE0F5E1E2)
            return CsLinux.Oci.OciImage.Read(path);
    }
    return CsLinux.Oci.OciImage.Load(path, options);
}

/// <summary>Copies between host paths and the guest with tar archives.</summary>
static class Copy
{
    public static async Task PutAsync(Machine machine, string hostPath, string guestDir, CancellationToken ct)
    {
        var tar = new MemoryStream();
        hostPath = Path.GetFullPath(hostPath);
        if (Directory.Exists(hostPath))
        {
            await System.Formats.Tar.TarFile.CreateFromDirectoryAsync(hostPath, tar, includeBaseDirectory: true, ct);
        }
        else
        {
            await using var w = new System.Formats.Tar.TarWriter(tar, leaveOpen: true);
            await w.WriteEntryAsync(hostPath, Path.GetFileName(hostPath), ct);
        }
        tar.Position = 0;
        await machine.CopyToAsync(guestDir, tar, ct);
    }

    public static async Task GetAsync(Machine machine, string guestPath, string hostDir, CancellationToken ct)
    {
        var tar = new MemoryStream();
        await machine.CopyFromAsync(guestPath, tar, ct);
        tar.Position = 0;
        Directory.CreateDirectory(hostDir);
        await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(tar, hostDir, overwriteFiles: true, ct);
    }
}

/// <summary>Puts the host terminal in raw mode so keys reach the guest as typed.</summary>
static class Terminal
{
    public static (ushort Rows, ushort Cols) Size()
    {
        try
        {
            if (!Console.IsOutputRedirected) return ((ushort)Console.WindowHeight, (ushort)Console.WindowWidth);
        }
        catch (IOException)
        {
        }
        return (24, 80);
    }

    private static string? s_saved;

    public static bool TryEnterRaw()
    {
        if (OperatingSystem.IsWindows()) return WindowsConsole.TryEnterRaw();
        s_saved = Stty("-g")?.Trim();
        if (string.IsNullOrEmpty(s_saved)) return false;
        Stty("raw -echo");
        return true;
    }

    public static void Restore()
    {
        if (OperatingSystem.IsWindows()) WindowsConsole.Restore();
        if (s_saved != null) Stty(s_saved);
        s_saved = null;
    }

    private static string? Stty(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("stty", args) { RedirectStandardOutput = true, UseShellExecute = false };
            psi.Environment["LC_ALL"] = "C";
            using var p = Process.Start(psi)!;
            // stty acts on its stdin, which it inherits: the terminal.
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? o : null;
        }
        catch
        {
            return null;
        }
    }
}

sealed class Published(List<PublishedPort> ports) : IDisposable
{
    public Task DrainAsync(TimeSpan timeout) => Task.WhenAll(ports.Select(p => p.DrainAsync(timeout)));

    public void Dispose()
    {
        foreach (var p in ports) p.Dispose();
    }
}

