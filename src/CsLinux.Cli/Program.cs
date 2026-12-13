using System.Diagnostics;
using CsLinux;

const string Usage = """
    usage: cslinux [options]
           cslinux [options] -c <command>
           cslinux [options] -- <program> [args...]

    Boots a Linux machine inside this process. Without a command its console is connected to
    the terminal. With one, the command runs in the guest (through its session service), its
    output and exit code become cslinux's, and the machine stops. With --image and no command,
    the image's entrypoint runs.

    options:
      -m, --memory <MiB>      guest memory (default: 256)
          --cmdline <text>    kernel command line (default: the kernel's own)
          --initrd <file>     initramfs (cpio) in place of the kernel's base one
          --disk <file>       attach a disk image (repeatable; /dev/wda, /dev/wdb, ...)
          --disk-ro <file>    attach a disk image read-only
          --image <image>     run in a linux/arm64 OCI image: a reference (alpine, ghcr.io/o/r:tag),
                              pulled once and cached; or a path: an OCI image layout (a directory
                              or a tar of one), a docker save archive, or a converted image.
                              The cache is CSLINUX_IMAGE_CACHE, or the user's cache directory;
                              CSLINUX_REGISTRY_USER and CSLINUX_REGISTRY_PASSWORD log in to pull
      -v, --volume <host>:<guest>[:ro]
                              mount a host directory at a guest path (repeatable; :ro for read-only)
      -c, --command <text>    run <text> with sh -c in the guest
      -e, --env KEY=VALUE     environment of the command (repeatable)
      -w, --workdir <dir>     working directory of the command
      -u, --user <user>       user the command runs as
      -t, --tty               run the command on a terminal (pty) of the guest
          --put <host>:<dir>  copy a host file or directory into a guest directory first (repeatable)
          --get <path>:<host> copy a guest file or directory into a host directory afterwards (repeatable)
      -p, --publish [<ip>:]<host port>:<guest port>
                              carry connections to a host port (on 127.0.0.1 unless <ip> is
                              given) to a TCP port of the guest (repeatable)
          --allow <host>[:<port>]
                              let the guest reach a host: a name, *.suffix, an address, a
                              prefix (10.0.0.0/8) or * for every host (repeatable; default: no
                              network). The guest gets eth0 (10.0.2.15) and a DNS server
          --deny <host>[:<port>]
                              block a host whatever --allow says (repeatable)
          --allow-private-ip  let --allow rules cover private and loopback addresses too
          --console           also show the guest's console (boot log) on stderr
          --timeout <sec>     stop the machine after this many seconds
    """;

var config = new MachineConfig();
string[]? program = null;
var env = new List<string>();
string? workdir = null, user = null;
bool showConsole = false, tty = false;
var puts = new List<(string Host, string Guest)>();
var gets = new List<(string Guest, string Host)>();
var publish = new List<(System.Net.IPEndPoint Host, string Guest)>();
var allow = new List<string>();
var deny = new List<string>();
bool allowPrivate = false;
double? timeout = null;
try
{
    for (int i = 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "-m" or "--memory": config.MemoryBytes = ulong.Parse(Next()) << 20; break;
            case "--cmdline": config.Cmdline = Next(); break;
            case "--initrd": config.Initrd = File.ReadAllBytes(Next()); break;
            case "--disk": config.Disks.Add(new Disk(File.Open(Next(), FileMode.Open, FileAccess.ReadWrite))); break;
            case "--disk-ro": config.Disks.Add(new Disk(File.OpenRead(Next()), readOnly: true)); break;
            case "--image": config.Image = OpenImage(Next()); break;
            case "-v" or "--volume": config.Mounts.Add(ParseVolume(Next())); break;
            case "-c" or "--command": program = ["sh", "-c", Next()]; break;
            case "-e" or "--env": env.Add(Next()); break;
            case "-w" or "--workdir": workdir = Next(); break;
            case "-u" or "--user": user = Next(); break;
            case "-p" or "--publish": publish.Add(ParsePublish(Next())); break;
            case "--allow": allow.Add(Next()); break;
            case "--deny": deny.Add(Next()); break;
            case "--allow-private-ip": allowPrivate = true; break;
            case "--console": showConsole = true; break;
            case "-t" or "--tty": tty = true; break;
            case "--put": { var (a, b) = SplitPair(Next()); puts.Add((a, b)); break; }
            case "--get": { var (a, b) = SplitPair(Next()); gets.Add((a, b)); break; }
            case "--timeout": timeout = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--": program = args[(i + 1)..]; i = args.Length; break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
    if (program is { Length: 0 }) throw new ArgumentException("no program after --");
    if (program == null && config.Image is { } image)
    {
        var c = image.Config;
        program = [.. c.Entrypoint, .. c.Cmd];
        if (program.Length == 0) throw new ArgumentException("the image names no program (no Entrypoint or Cmd): give one with -c or --");
    }
    foreach (var spec in allow) config.Network.Allow.Add(ParseRule("--allow", spec, allowPrivate));
    foreach (var spec in deny) config.Network.Deny.Add(ParseRule("--deny", spec, false));
    if (allowPrivate && allow.Count == 0) throw new ArgumentException("--allow-private-ip needs --allow");
    if (program == null && (tty || puts.Count > 0 || gets.Count > 0)) throw new ArgumentException("-t, --put and --get need a command (-c or --)");
}
catch (Exception e) when (e is ArgumentException or FormatException or IOException or InvalidDataException)
{
    Console.Error.WriteLine("cslinux: " + e.Message);
    // The usage helps with a wrong argument, not with a file or an image that failed.
    if (e is ArgumentException or FormatException) Console.Error.WriteLine(Usage);
    return 2;
}

var sw = Stopwatch.StartNew();
config.Console = program == null ? Console.OpenStandardOutput() : showConsole ? Console.OpenStandardError() : null;
using var machine = new Machine(config);
using var cts = new CancellationTokenSource();
if (timeout is double t) cts.CancelAfter(TimeSpan.FromSeconds(t));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

if (program != null)
{
    var size = tty ? Terminal.Size() : default;
    var command = new GuestCommand(program[0], program[1..])
    {
        Env = env, Dir = workdir, User = user,
        Terminal = tty ? new GuestTerminal(size.Rows, size.Cols, Environment.GetEnvironmentVariable("TERM")) : null,
    };
    return await RunProgram(machine, command, puts, gets, publish, tty, cts.Token);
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
            if (stop >= 0) { cts.Cancel(); return; }
            machine.Input(buf.AsSpan(0, n));
        }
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
    List<(System.Net.IPEndPoint Host, string Guest)> publish, bool tty, CancellationToken ct)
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
        using var kill = ct.Register(() => { try { p.Signal("KILL"); } catch (IOException) { } });
        var status = await p.Exited.WaitAsync(ct);
        await Task.WhenAll(stdout, stderr);
        // What the guest sent on published ports just before the command ended still reaches the host.
        await published.DrainAsync(TimeSpan.FromSeconds(2));
        if (raw) { Terminal.Restore(); raw = false; }
        foreach (var (guest, host) in gets) await Copy.GetAsync(machine, guest, host, ct);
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

/// <summary>Starts the published ports; disposing the result stops them.</summary>
static Published Publish(Machine machine, List<(System.Net.IPEndPoint Host, string Guest)> publish)
{
    var ports = new List<PublishedPort>();
    foreach (var (host, guest) in publish)
    {
        var port = machine.Publish(host, guest);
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

/// <summary>Parses <c>[ip:]hostport:guestport</c>.</summary>
static (System.Net.IPEndPoint, string) ParsePublish(string v)
{
    int i = v.LastIndexOf(':');
    if (i <= 0) throw new ArgumentException($"--publish: expected [ip:]hostport:guestport, got '{v}'");
    string guestPort = v[(i + 1)..], rest = v[..i];
    int j = rest.LastIndexOf(':');
    string ip = j < 0 ? "127.0.0.1" : rest[..j].Trim('[', ']');
    string hostPort = j < 0 ? rest : rest[(j + 1)..];
    if (!ushort.TryParse(guestPort, out ushort gp) || gp == 0 || !ushort.TryParse(hostPort, out ushort hp))
        throw new ArgumentException($"--publish: bad port in '{v}'");
    return (new System.Net.IPEndPoint(System.Net.IPAddress.Parse(ip), hp), "127.0.0.1:" + gp);
}

/// <summary>Parses <c>host:guest[:ro]</c>; the host path may hold colons itself (C:\dir).</summary>
static Mount ParseVolume(string v)
{
    bool readOnly = false;
    if (v.EndsWith(":ro", StringComparison.Ordinal)) { readOnly = true; v = v[..^3]; }
    else if (v.EndsWith(":rw", StringComparison.Ordinal)) v = v[..^3];
    int i = v.LastIndexOf(':');
    if (i <= 0 || i == v.Length - 1) throw new ArgumentException($"expected <host>:<guest>[:ro], got '{v}'");
    string host = Path.GetFullPath(v[..i]);
    if (!Directory.Exists(host)) throw new ArgumentException($"--volume: {v[..i]} is not a directory");
    return new Mount(host, v[(i + 1)..], readOnly);
}

static (string, string) SplitPair(string v)
{
    int i = v.LastIndexOf(':');
    if (i <= 0 || i == v.Length - 1) throw new ArgumentException($"expected <from>:<to>, got '{v}'");
    return (v[..i], v[(i + 1)..]);
}

/// <summary>Copies between host paths and the guest with tar archives.</summary>
/// <summary>An image from a path (a converted image file, or one to convert and cache), or a reference (cached, or pulled).</summary>
static CsLinux.Oci.OciImage OpenImage(string path)
{
    var options = new CsLinux.Oci.OciOptions
    {
        CacheDirectory = Environment.GetEnvironmentVariable("CSLINUX_IMAGE_CACHE"),
        Username = Environment.GetEnvironmentVariable("CSLINUX_REGISTRY_USER"),
        Password = Environment.GetEnvironmentVariable("CSLINUX_REGISTRY_PASSWORD"),
    };
    if (!File.Exists(path) && !Directory.Exists(path))
    {
        try
        {
            return CsLinux.Oci.OciImage.Open(path, options);
        }
        catch (FileNotFoundException)
        {
            Console.Error.WriteLine($"cslinux: pulling {path}");
            try
            {
                return CsLinux.Oci.OciImage.PullAsync(path, options).GetAwaiter().GetResult();
            }
            catch (HttpRequestException e)
            {
                throw new IOException($"pull {path}: {e.Message}", e);
            }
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
        if (OperatingSystem.IsWindows()) return false;
        s_saved = Stty("-g")?.Trim();
        if (string.IsNullOrEmpty(s_saved)) return false;
        Stty("raw -echo");
        return true;
    }

    public static void Restore()
    {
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

