// Serves an HTTP server of an OCI image (Apache httpd by default) from AWS Lambda Web Functions,
// or from anything else that gives a process a port to listen on: the image runs in a cs-linux
// machine of this process, and its port is published on AWS_LAMBDA_HTTP_ENDPOINT.
//
//   main prepare IMAGE DIR [--port N] [--no-snapshot]   (at build time)
//   main                                                (in Lambda; DIR is the binary's directory)
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using CsLinux;
using CsLinux.Oci;

var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
double SinceStart() => (DateTime.UtcNow - started).TotalMilliseconds;

if (args is ["prepare", var reference, var dir, .. var rest])
{
    int port = rest is ["--port", var p, ..] ? int.Parse(p) : 80;
    await Prepare(reference, dir, port, snapshot: !rest.Contains("--no-snapshot"));
    return 0;
}
if (args.Length > 0)
{
    Console.Error.WriteLine("usage: main prepare IMAGE DIR [--port N] [--no-snapshot] | main");
    return 2;
}
return await Serve();

// Pulls the image (arm64: the guest's architecture, whatever the host's) into DIR/image.img and,
// unless told not to, saves DIR/image.snap: the machine with the server already taking connections,
// which Lambda restores instead of booting and starting the server on every cold start.
async Task Prepare(string reference, string dir, int port, bool snapshot)
{
    Directory.CreateDirectory(dir);
    var clock = Stopwatch.StartNew();
    using (var pulled = await OciImage.PullAsync(reference))
    using (var file = File.Create(Path.Combine(dir, ImageFile)))
        pulled.WriteTo(file);
    Log($"{reference}: {new FileInfo(Path.Combine(dir, ImageFile)).Length >> 20} MiB image in {clock.ElapsedMilliseconds} ms");
    File.WriteAllText(Path.Combine(dir, PortFile), port.ToString());
    File.Delete(Path.Combine(dir, SnapshotFile));
    if (!snapshot) return;

    using var image = OciImage.Read(Path.Combine(dir, ImageFile));
    using var machine = new Machine(Config(image));
    _ = machine.RunAsync();
    // The server writes its output to a file of the guest: a process the host started would lose
    // its output streams with the host that started it, and the restored machine has a new host.
    await StartServer(machine, port, toFile: true);
    // Let the server settle (httpd starts its workers after it listens) before it is saved.
    await Task.Delay(1000);
    var saved = await machine.SnapshotAsync();
    using (var file = File.Create(Path.Combine(dir, SnapshotFile)))
        saved.WriteTo(file);
    Log($"snapshot: {saved.StoredBytes >> 20} MiB of guest memory, {new FileInfo(Path.Combine(dir, SnapshotFile)).Length >> 20} MiB file, {clock.ElapsedMilliseconds} ms");
}

async Task<int> Serve()
{
    string endpoint = Environment.GetEnvironmentVariable("AWS_LAMBDA_HTTP_ENDPOINT") is { Length: > 0 } e ? e : "127.0.0.1:3000";
    string dir = Environment.GetEnvironmentVariable("CSLINUX_LAMBDA_DIR") is { Length: > 0 } d ? d : AppContext.BaseDirectory;
    int port = int.Parse(File.ReadAllText(Path.Combine(dir, PortFile)).Trim());
    bool restore = Environment.GetEnvironmentVariable("CSLINUX_LAMBDA_SNAPSHOT") != "0" && File.Exists(Path.Combine(dir, SnapshotFile));

    // Lambda sends SIGTERM and kills the process a second later.
    using var stop = new CancellationTokenSource();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });

    using var image = OciImage.Read(Path.Combine(dir, ImageFile));
    Machine machine;
    Task run;
    if (restore)
    {
        MachineSnapshot snapshot;
        using (var file = File.OpenRead(Path.Combine(dir, SnapshotFile)))
            snapshot = MachineSnapshot.Read(file);
        machine = Machine.Restore(snapshot, Config(image));
        run = machine.RunAsync(stop.Token);
        // The server is running already; its output is in the guest's file.
        _ = machine.StartProcessAsync(new GuestCommand("tail", "-n", "+1", "-F", LogPath), stop.Token)
            .ContinueWith(t => { if (t.IsCompletedSuccessfully) Pump(t.Result.Stdout, Console.Out); }, TaskScheduler.Default);
        await machine.WaitForAsync("tcp", $"127.0.0.1:{port}", stop.Token);
    }
    else
    {
        machine = new Machine(Config(image));
        run = machine.RunAsync(stop.Token);
        await StartServer(machine, port, toFile: false);
    }
    using (machine)
    {
        await using var published = machine.Publish(IPEndPoint.Parse(endpoint), $"127.0.0.1:{port}");
        Log($"ready: {(restore ? "restored" : "booted")} in {SinceStart():F0} ms since the process started; guest :{port} is {published.LocalEndPoint}; rss {Rss("VmRSS")} MiB");
        // Until Lambda stops the environment, or the guest stops (then the process exits, and
        // Lambda gives the next request a new environment).
        await Task.WhenAny(run, Task.Delay(Timeout.Infinite, stop.Token)).ContinueWith(_ => { }, TaskScheduler.Default);
        if (!stop.IsCancellationRequested)
        {
            Log($"the machine stopped: {(run.Exception?.InnerException?.Message ?? "the guest shut down")}");
            return 1;
        }
        Log($"stopping; peak rss {Rss("VmHWM")} MiB");
    }
    return 0;
}

static MachineConfig Config(OciImage image) => new()
{
    Image = image,
    MemoryBytes = (ulong)(Environment.GetEnvironmentVariable("CSLINUX_LAMBDA_MEMORY_MIB") is { Length: > 0 } m ? ulong.Parse(m) : 256) << 20,
    // The block JIT: guest code translated to native code (the CLI's default).
    Jit = Environment.GetEnvironmentVariable("CSLINUX_LAMBDA_JIT") == "none" ? GuestJit.None : GuestJit.BasicBlock,
    // No outbound network: the guest serves, it does not call out. Published ports still work.
};

static async Task StartServer(Machine machine, int port, bool toFile)
{
    var entrypoint = machine.EntrypointCommand();
    if (toFile)
    {
        // Started in a session of its own (setsid, in the background), so that the restored
        // machine's server is no program of the saving host's session: that session hangs up
        // when the restored machine starts without that host, and httpd takes SIGHUP for a restart.
        var r = await machine.ExecAsync(new GuestCommand("/bin/sh", ["-c", $"setsid \"$@\" >>{LogPath} 2>&1 </dev/null & exit 0", "sh", .. entrypoint.Args]));
        if (r.ExitCode != 0) throw new InvalidOperationException($"the image's program did not start: {r.Stderr}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await machine.WaitForAsync("tcp", $"127.0.0.1:{port}", timeout.Token);
        return;
    }
    var server = await machine.StartProcessAsync(entrypoint);
    Pump(server.Stdout, Console.Out);
    Pump(server.Stderr, Console.Error);
    var ready = machine.WaitForAsync("tcp", $"127.0.0.1:{port}");
    if (await Task.WhenAny(ready, server.Exited) != ready)
        throw new InvalidOperationException($"the image's program exited ({await server.Exited}) before it listened on :{port}");
    await ready;
}

static void Pump(Stream from, TextWriter to) => _ = Task.Run(async () =>
{
    using var reader = new StreamReader(from);
    while (await reader.ReadLineAsync() is { } line) to.WriteLine(line);
});

static string Rss(string field)
{
    foreach (var line in File.ReadLines("/proc/self/status"))
        if (line.StartsWith(field + ":")) return (long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) >> 10).ToString();
    return "?";
}

static void Log(string message) => Console.Error.WriteLine("cslinux-lambda: " + message);

partial class Program
{
    const string ImageFile = "image.img";
    const string SnapshotFile = "image.snap";
    const string PortFile = "image.port";
    // In the image's root: the image's own /tmp, of the machine's memory.
    const string LogPath = "/tmp/cslinux-server.log";
}
