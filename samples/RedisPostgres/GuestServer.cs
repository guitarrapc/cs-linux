using System.Diagnostics;
using System.Net;
using CsLinux;
using CsLinux.Oci;

namespace RedisPostgres;

/// <summary>What one guest server runs: an OCI image, its port, and where its data lives.</summary>
public sealed record GuestServerOptions
{
    /// <summary>A name for logs and for the data disk's file (&lt;name&gt;.img).</summary>
    public required string Name { get; init; }

    /// <summary>The image, as <c>docker pull</c> takes it.</summary>
    public required string Image { get; init; }

    /// <summary>The port the image's program listens on in the guest.</summary>
    public required int Port { get; init; }

    /// <summary>The guest's memory.</summary>
    public int MemoryMiB { get; init; } = 256;

    /// <summary>Environment of the image's program, added to the image's own (KEY=VALUE).</summary>
    public IReadOnlyList<string> Env { get; init; } = [];

    /// <summary>
    /// The directory the data disk is kept in; null keeps everything in the guest's memory, gone
    /// when the machine stops.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>Where the data disk is mounted in the image's root (the image's VOLUME).</summary>
    public string? DataPath { get; init; }
}

/// <summary>
/// A server of an OCI image in a cs-linux machine, as <c>docker run -d -p 127.0.0.1::PORT -v
/// data:PATH IMAGE</c> would run it, but in this process: the image's entrypoint runs in the
/// guest, and its port is published on a free port of the host's loopback.
/// </summary>
public sealed class GuestServer : IAsyncDisposable
{
    private readonly OciImage _image;
    private readonly Machine _machine;
    private readonly GuestProcess _server;
    private readonly PublishedPort _port;
    private readonly ILogger _log;
    private readonly Task _logs;

    private GuestServer(GuestServerOptions options, OciImage image, Machine machine, GuestProcess server, PublishedPort port, ILogger log, Task logs, TimeSpan startup)
    {
        Options = options;
        _image = image;
        _machine = machine;
        _server = server;
        _port = port;
        _log = log;
        _logs = logs;
        Startup = startup;
    }

    public GuestServerOptions Options { get; }

    /// <summary>Where the host reaches the guest's port.</summary>
    public IPEndPoint EndPoint => _port.LocalEndPoint;

    /// <summary>From the image pull to the guest's port taking connections.</summary>
    public TimeSpan Startup { get; }

    public static async Task<GuestServer> StartAsync(GuestServerOptions options, ILogger log, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();

        // Pulled once, converted to an EROFS file in the user's cache directory, shared by every
        // machine on the image.
        var image = await OciImage.PullAsync(options.Image, cancellationToken: cancellationToken);
        var config = new MachineConfig
        {
            Image = image,
            MemoryBytes = (ulong)options.MemoryMiB << 20,
            Jit = GuestJit.BasicBlock,
        };
        bool persistent = options.DataDirectory is not null && options.DataPath is not null;
        if (persistent)
        {
            // An ext4 disk (labelled kwdata), made from the kernel's template on first use: 4 GiB,
            // sparse, so it takes only what the guest writes.
            Directory.CreateDirectory(options.DataDirectory!);
            config.Disks.Add(Disk.Data(Path.Combine(options.DataDirectory!, options.Name + ".img")));
        }

        var machine = new Machine(config);
        try
        {
            _ = machine.RunAsync(cancellationToken);
            log.LogInformation("{Name}: booted {Image} in {Elapsed} ms", options.Name, options.Image, clock.ElapsedMilliseconds);

            var entrypoint = machine.EntrypointCommand();
            var command = persistent
                // Mount the data disk at the image's volume, enter the working directory again (it
                // may be the volume), then run the entrypoint in place of this shell, so that it is
                // the process the host signals.
                ? new GuestCommand("/bin/sh", ["-c", "mkdir -p \"$1\" && mount \"$(findfs LABEL=kwdata)\" \"$1\" && cd \"$PWD\" && shift && exec \"$@\"", "sh", options.DataPath!, .. entrypoint.Args])
                {
                    User = "root",
                    Env = options.Env,
                }
                : new GuestCommand(entrypoint.Args[0], entrypoint.Args.Skip(1)) { Env = options.Env };
            var server = await machine.StartProcessAsync(command, cancellationToken);
            var logs = Task.WhenAll(PumpAsync(server.Stdout, options.Name, log), PumpAsync(server.Stderr, options.Name, log));

            string guestAddress = $"127.0.0.1:{options.Port}";
            var ready = machine.WaitForAsync("tcp", guestAddress, cancellationToken);
            if (await Task.WhenAny(ready, server.Exited) != ready)
            {
                var exit = await server.Exited;
                throw new InvalidOperationException($"{options.Name}: the image's program exited ({exit}) before it listened on {guestAddress}");
            }
            await ready;

            var port = machine.Publish(new IPEndPoint(IPAddress.Loopback, 0), guestAddress);
            var started = new GuestServer(options, image, machine, server, port, log, logs, clock.Elapsed);
            log.LogInformation("{Name}: {GuestAddress} of the guest is {HostEndPoint} of the host, {Elapsed} ms after start",
                options.Name, guestAddress, started.EndPoint, (int)started.Startup.TotalMilliseconds);
            return started;
        }
        catch
        {
            machine.Dispose();
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stops the server as <c>docker stop</c> does (SIGTERM, then the machine goes after 10 s),
    /// flushes the data disk, and stops the machine.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _port.DisposeAsync();
        try
        {
            _server.Signal("TERM");
            await _server.Exited.WaitAsync(TimeSpan.FromSeconds(10));
            using var sync = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _machine.ExecAsync(new GuestCommand("sync") { User = "root" }, sync.Token);
            _log.LogInformation("{Name}: stopped", Options.Name);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            _log.LogWarning("{Name}: did not stop in time ({Message}); stopping the machine", Options.Name, e.Message);
        }
        await _server.DisposeAsync();
        _machine.Dispose();
        _image.Dispose();
        await _logs.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { });
    }

    private static async Task PumpAsync(Stream stream, string name, ILogger log)
    {
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.Length > 0) log.LogInformation("{Name} | {Line}", name, line);
        }
    }
}
