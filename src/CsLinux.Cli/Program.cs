using System.Diagnostics;
using CsLinux;

const string Usage = """
    usage: cslinux run [options] <image> [args...]
           cslinux pull [--from docker|podman|<engine address>] <image>...
           cslinux load [-i <file>]
           cslinux save -o <file> <image>
           cslinux images
           cslinux rmi <image>...
           cslinux dockerd [-H <address>]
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
                              one instance per CPU on threads of its own (--jit=block on each)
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
                              guest CPU interprets everything
          --hypervisor        run the guest's code unchanged in a virtual machine (macOS on Apple
                              silicon, up to 15 CPUs; the executable needs the hypervisor
                              entitlement);
                              where there is none, the guest's code runs by --jit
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
                to its entrypoint (in place of its Cmd). Also --entrypoint <program>, and -i,
                which is taken and ignored (stdin is always given to the program). Memory is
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
      version   print cslinux's version
    """;

if (args.Length == 1 && args[0] == "version")
{
    // The release's version, or "(devel)" for a build of a checkout.
    string? version = null;
    foreach (var m in System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(Program).Assembly))
        if (m.Key == "CslinuxVersion") version = "v" + m.Value;
    Console.WriteLine("cslinux " + (version ?? "(devel)"));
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

var config = new MachineConfig { Jit = GuestJit.BasicBlock, JitWarmup = 30_000_000 };
string[]? program = null;
var env = new List<string>();
string? workdir = null, user = null, entrypoint = null;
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
            case "--cpus": config.Cpus = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--cmdline": config.Cmdline = Next(); break;
            case "--no-free-page-reporting": config.FreePageReporting = false; break;
            case "--initrd": config.Initrd = File.ReadAllBytes(Next()); break;
            case "--disk": config.Disks.Add(new Disk(File.Open(Next(), FileMode.Open, FileAccess.ReadWrite))); break;
            case "--disk-ro": config.Disks.Add(new Disk(File.OpenRead(Next()), readOnly: true)); break;
            case "--data": config.Disks.Add(Disk.Data(Next())); break;
            case "--image": config.Image = OpenImage(Next()); break;
            case "--distro": config.Image = DistroImage.Open(DistroPath(Next())); break;
            case "--jit" or "--jit=region": config.Jit = GuestJit.Region; break;
            case "--jit=block": config.Jit = GuestJit.BasicBlock; break;
            case "--jit=none" or "--no-jit": config.Jit = GuestJit.None; break;
            case "--hypervisor": config.Hypervisor = true; break;
            case "--deterministic": config.Deterministic = true; break;
            case "--record": config.Deterministic = true; config.DeterministicRecord = Next(); break;
            case "--replay": config.Deterministic = true; config.DeterministicReplay = Next(); break;
            case "-v" or "--volume":
                switch (ParseVolume(Next()))
                {
                    case Mount m: config.Mounts.Add(m); break;
                    case Volume v: config.Volumes.Add(v); break;
                }
                break;
            case "-c" or "--command": program = ["sh", "-c", Next()]; break;
            case "-e" or "--env": env.Add(Next()); break;
            case "-w" or "--workdir": workdir = Next(); break;
            case "-u" or "--user": user = Next(); break;
            case "-p" or "--publish": publish.Add(ParsePublish(Next())); break;
            case "--allow": allow.Add(Next()); break;
            case "--deny": deny.Add(Next()); break;
            case "--allow-private-ip": allowPrivate = true; break;
            case "--proxy": config.Network.Proxy = ParseProxy(Next()); break;
            case "--console": showConsole = true; break;
            case "--save-snapshot": saveSnapshot = Next(); break;
            case "--restore":
                using (var f = File.OpenRead(Next())) restore = MachineSnapshot.Read(f);
                break;
            case "--display": config.Display = DisplaySize.Default; break;
            case "--display=window": config.Display = DisplaySize.Default; config.Wayland = true; break;
            case var a when a.StartsWith("--display="): config.Display = DisplaySize.Parse(a["--display=".Length..]); break;
            case "--display-listen": displayListen = ParseListen(Next()); break;
            case "--display-wait": displayWait = true; break;
            case "--sound": config.Sound = true; break;
            case "--gpu": config.Gpu = true; break;
            case "--gl": config.Gl = true; break;
            case "--va": config.Va = config.Gpu = true; break;
            case "-t" or "--tty": tty = true; break;
            case "--put": { var (a, b) = SplitPair(Next(), hostFirst: true); puts.Add((a, b)); break; }
            case "--get": { var (a, b) = SplitPair(Next(), hostFirst: false); gets.Add((a, b)); break; }
            case "--timeout": timeout = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--" when !runMode: program = args[(i + 1)..]; i = args.Length; break;
            case "--entrypoint" when runMode: entrypoint = Next(); break;
            case "-i" or "--interactive" when runMode: break;
            case var a when runMode && (!a.StartsWith('-') || (a == "--" && i + 1 < args.Length)):
                if (a == "--") i++;
                config.Image = OpenImage(args[i]);
                runArgs = args[(i + 1)..];
                i = args.Length;
                break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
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
    foreach (var spec in allow) config.Network.Allow.Add(ParseRule("--allow", spec, allowPrivate));
    foreach (var spec in deny) config.Network.Deny.Add(ParseRule("--deny", spec, false));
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
    return 2;
}

// Where a package manager would not work, say why once (on stderr, before the machine starts).
string? hint = Hint(config.Image is null, allow.Count > 0, program);
if (hint != null) Console.Error.WriteLine("cslinux: " + hint);

// The console's shell on the base system: exit and Ctrl-D stop the machine instead of respawning it
// (also in a machine saved for --restore, which may continue at the console).
if ((program == null || saveSnapshot != null) && config.Initrd == null && config.Image == null && restore == null)
    config.Initrd = ConsoleShell.EndOnExit(LinuxWasm2Cs.KernelBundle.Initrd);
var sw = Stopwatch.StartNew();
// The machine stops without unmounting: write the guest's caches to its disks first.
bool writable = config.Disks.Any(d => !d.ReadOnly) || config.Volumes.Any(v => !v.ReadOnly);
config.Console = program == null ? Console.OpenStandardOutput() : showConsole ? Console.OpenStandardError() : null;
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
        Env = env, Dir = workdir, User = user,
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
    using var published = Publish(machine, publish);
    bool raw = false;
    try
    {
        foreach (var (host, guest) in puts) await Copy.PutAsync(machine, host, guest, ct);
        raw = tty && !Console.IsInputRedirected && Terminal.TryEnterRaw();
        await using var p = await machine.StartProcessAsync(command, ct);
        var stdout = Task.Run(() => p.Stdout.CopyTo(Console.OpenStandardOutput()));
        var stderr = Task.Run(() => p.Stderr.CopyTo(Console.OpenStandardError()));
        if (Console.IsInputRedirected || tty)
        {
            _ = Task.Run(() =>
            {
                var stdin = Console.OpenStandardInput();
                var buf = new byte[16384];
                int n;
                try
                {
                    while ((n = stdin.Read(buf)) > 0)
                {
                    // Ctrl-] hangs the session up (on a terminal the program gets Ctrl-C itself).
                    if (raw && Array.IndexOf(buf, (byte)0x1d, 0, n) >= 0) { _ = p.DisposeAsync(); return; }
                    p.WriteStdin(buf.AsSpan(0, n));
                }
                }
                catch (IOException)
                {
                }
                // A terminal's input has no end: Ctrl-D at the start of a line is its end of file.
                if (tty)
                {
                    try { p.WriteStdin("\n\x04"u8); } catch (IOException) { }
                }
                p.CloseStdin();
            });
        }
        else
        {
            p.CloseStdin();
        }
        using var kill = ct.Register(() => Signal(p, "KILL"));
        using var stopping = stop.Register(() =>
        {
            Signal(p, stopSignal);
            _ = Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => Signal(p, "KILL"), TaskContinuationOptions.OnlyOnRanToCompletion);
        });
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
        return status.Signal != 0 ? 128 + status.Signal : status.ExitCode;
    }
    catch (Exception e)
    {
        if (raw) { Terminal.Restore(); raw = false; }
        var exit = run.IsCompletedSuccessfully ? run.Result : null;
        if (exit is { Kind: ExitKind.Panic })
        {
            Console.Error.WriteLine("cslinux: kernel panic: " + exit.Message);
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
    string full = Path.GetFullPath(path), temp = full + ".tmp" + Environment.ProcessId;
    try
    {
        using (var f = File.Create(temp)) snapshot.WriteTo(f);
        File.Move(temp, full, overwrite: true);
    }
    finally
    {
        File.Delete(temp);
    }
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
            string temp = output + ".tmp";
            using (var f = File.Create(temp)) image.WriteTo(f);
            File.Move(temp, output, overwrite: true);
            return 0;
        }
        case "images":
            if (args.Length != 0) throw new ArgumentException("images takes no arguments");
            Console.WriteLine($"{"IMAGE ID",-14}{"SIZE",-12}{"CONVERTED",-22}REFERENCES");
            foreach (var i in CsLinux.Oci.OciImage.List(options))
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

/// <summary>Tells of loaded images as docker load does.</summary>
static void PrintLoaded(IReadOnlyList<CsLinux.Oci.LoadedImage> loaded)
{
    foreach (var image in loaded)
    {
        if (image.References.Count == 0) Console.WriteLine($"Loaded image ID: sha256:{image.Id}");
        foreach (var name in image.References) Console.WriteLine($"Loaded image: {name}");
    }
}

static CsLinux.Oci.OciOptions ImageOptions() => new()
{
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
        var port = machine.Publish(network, host, guest);
        port.Failed += e => Console.Error.Write($"\r\ncslinux: {host} -> {guest}: {e.Message}\r\n");
        ports.Add(port);
    }
    return new Published(ports);
}

/// <summary>Parses <c>host[:port]</c> or <c>*</c>; an IPv6 address or prefix goes in brackets with a port.</summary>
static CsLinux.NetworkRule ParseRule(string option, string spec, bool allowPrivate)
{
    string host = spec;
    int[] ports = [];
    int colon = spec.LastIndexOf(':');
    bool bracketed = spec.StartsWith('[');
    if (colon > 0 && (bracketed ? spec[colon - 1] == ']' : spec.IndexOf(':') == colon))
    {
        if (!int.TryParse(spec.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new ArgumentException($"{option} {spec}: want HOST[:PORT] or *");
        host = spec[..colon];
        ports = [port];
    }
    host = host.Trim('[', ']');
    try
    {
        return new CsLinux.NetworkRule(host, ports) { AllowPrivateIP = allowPrivate };
    }
    catch (ArgumentException e)
    {
        throw new ArgumentException($"{option} {spec}: {e.Message}");
    }
}

/// <summary>Parses <c>[ip:]hostport:guestport[/udp]</c>.</summary>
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

/// <summary>An HTTP proxy's URL: http://[user:password@]host[:port].</summary>
static Uri ParseProxy(string spec)
{
    if (!Uri.TryCreate(spec.Contains("://") ? spec : "http://" + spec, UriKind.Absolute, out var u) || u.Scheme != "http" || u.Host.Length == 0)
        throw new FormatException($"--proxy {spec}: want http://host:port");
    return u;
}

/// <summary>[ip:]port, the address a server listens on (127.0.0.1 without an ip).</summary>
static System.Net.IPEndPoint ParseListen(string spec)
{
    int colon = spec.LastIndexOf(':');
    var ip = System.Net.IPAddress.Loopback;
    if (colon >= 0 && !System.Net.IPAddress.TryParse(spec[..colon].Trim('[', ']'), out ip!))
        throw new FormatException($"--display-listen {spec}: not an address");
    if (!ushort.TryParse(spec.AsSpan(colon + 1), out ushort port)) throw new FormatException($"--display-listen {spec}: not a port");
    return new System.Net.IPEndPoint(ip, port);
}

static (string, System.Net.IPEndPoint, string) ParsePublish(string spec)
{
    string v = spec, network = "tcp";
    int slash = v.LastIndexOf('/');
    if (slash >= 0)
    {
        network = v[(slash + 1)..];
        v = v[..slash];
        if (network is not ("tcp" or "udp")) throw new ArgumentException($"--publish: {spec}: the protocol is tcp or udp");
    }
    int i = v.LastIndexOf(':');
    if (i <= 0) throw new ArgumentException($"--publish: expected [ip:]hostport:guestport, got '{v}'");
    string guestPort = v[(i + 1)..], rest = v[..i];
    int j = rest.LastIndexOf(':');
    string ip = j < 0 ? "127.0.0.1" : rest[..j].Trim('[', ']');
    string hostPort = j < 0 ? rest : rest[(j + 1)..];
    if (!ushort.TryParse(guestPort, out ushort gp) || gp == 0 || !ushort.TryParse(hostPort, out ushort hp))
        throw new ArgumentException($"--publish: bad port in '{v}'");
    return (network, new System.Net.IPEndPoint(System.Net.IPAddress.Parse(ip), hp), "127.0.0.1:" + gp);
}

/// <summary>Parses <c>host:guest[:ro]</c>; the host path may hold colons itself (C:\dir).</summary>
// -v's value: a host directory (a Mount), or a volume (a disk of its own): a name, kept in
// Volume.Directory, or a file (*.img, or one that exists).
static object ParseVolume(string v)
{
    bool readOnly = false;
    if (v.EndsWith(":ro", StringComparison.Ordinal)) { readOnly = true; v = v[..^3]; }
    else if (v.EndsWith(":rw", StringComparison.Ordinal)) v = v[..^3];
    int i = v.LastIndexOf(':');
    if (i <= 0 || i == v.Length - 1) throw new ArgumentException($"expected <host>:<guest>[:ro] or <volume>:<guest>[:ro], got '{v}'");
    string source = v[..i], guest = v[(i + 1)..];
    if (Volume.IsName(source) && !Directory.Exists(source) && !File.Exists(source) && !source.EndsWith(".img", StringComparison.Ordinal))
        return Volume.Named(source, guest, readOnly);
    if (File.Exists(source) || source.EndsWith(".img", StringComparison.Ordinal)) return new Volume(source, guest, readOnly);
    string host = Path.GetFullPath(source);
    if (!Directory.Exists(host)) throw new ArgumentException($"--volume: {source} is not a directory");
    return new Mount(host, guest, readOnly);
}

/// <summary>
/// Splits <c>from:to</c> at the colon that ends or starts the guest path: the host path may hold
/// colons itself (C:\dir), so --put splits at the last colon and --get at the first.
/// </summary>
static (string, string) SplitPair(string v, bool hostFirst)
{
    int i = hostFirst ? v.LastIndexOf(':') : v.IndexOf(':');
    if (i <= 0 || i == v.Length - 1) throw new ArgumentException($"expected <from>:<to>, got '{v}'");
    return (v[..i], v[(i + 1)..]);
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

// A hint when apk or apt would fail: the base system has neither, and without --allow the
// guest has no network. Only for the console and for commands that use them.
static string? Hint(bool baseSystem, bool network, string[]? program)
{
    bool console = program == null;
    bool packages = program != null && System.Text.RegularExpressions.Regex.IsMatch(string.Join(' ', program), @"\b(apk|apt|apt-get)\b");
    if (!console && !packages) return null;
    if (baseSystem && console) return "the base system is BusyBox, with no package manager: --distro alpine (apk) or --distro debian (apt) boots one, --allow '*' gives it the network";
    if (baseSystem) return "the base system has no apk or apt: add --distro alpine or --distro debian (and --allow '*' for the network)";
    if (!network) return "the guest has no network, so apk and apt can't download: add --allow '*' (or --allow <host> for each mirror)";
    return null;
}

static CsLinux.Oci.OciImage OpenImage(string path)
{
    var options = ImageOptions();
    if (!File.Exists(path) && !Directory.Exists(path))
    {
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

