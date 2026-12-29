using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using CsLinux.Oci;

namespace CsLinux.Engine;

/// <summary>A port of a container: its number and protocol.</summary>
internal readonly record struct ContainerPort(ushort Number, string Protocol)
{
    /// <summary>Reads a port as the API names one: NUMBER or NUMBER/PROTOCOL, tcp when it names none.</summary>
    public static ContainerPort Parse(string name)
    {
        int slash = name.IndexOf('/');
        string number = slash < 0 ? name : name[..slash], protocol = slash < 0 ? "tcp" : name[(slash + 1)..];
        if (protocol == "") protocol = "tcp";
        if (!ushort.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out ushort n) || n == 0 || protocol is not ("tcp" or "udp"))
            throw EngineException.BadRequest($"the port \"{name}\" is not NUMBER, NUMBER/tcp or NUMBER/udp");
        return new ContainerPort(n, protocol);
    }

    /// <summary>The port as the API names it: "80/tcp".</summary>
    public string Name => Number.ToString(CultureInfo.InvariantCulture) + "/" + Protocol;
}

/// <summary>A port of a container published at an address of the host.</summary>
internal sealed record PublishedContainerPort(ContainerPort Port, string HostIP, int HostPort);

/// <summary>Where a client asks a port to be published.</summary>
internal sealed record PortBinding(string HostIP, string HostPort);

/// <summary>A mount of HostConfig.Mounts (docker run --mount): of its types, bind and volume are served.</summary>
internal sealed record MountRequest(string Type, string Source, string Target, bool ReadOnly, bool NoCopy = false);

/// <summary>A directory of the host (or, with <paramref name="IsVolume"/>, a named volume) bound to a path of the container.</summary>
internal sealed record Bind(string Host, string Guest, bool ReadOnly, bool IsVolume = false, bool NoCopy = false);

/// <summary>What a client says of a container it creates: the members of the API's request this engine takes.</summary>
internal sealed class CreateRequest
{
    public string User = "", Image = "", WorkingDir = "", StopSignal = "";
    public bool AttachStdin, Tty, OpenStdin, StdinOnce;
    public List<string> Env = [], Cmd = [];
    public List<string>? Entrypoint;
    public Dictionary<string, string> Labels = [];
    public List<string> ExposedPorts = [];
    public List<string> Binds = [];
    public string NetworkMode = "";
    public Dictionary<string, List<PortBinding>> PortBindings = [];
    public JsonNode? PortBindingsJson;
    public bool PublishAllPorts, AutoRemove;
    /// <summary>HostConfig.Init given as false (docker run --init=false): the program is process 1 itself, without the engine's init over it.</summary>
    public bool NoInit;
    public long Memory;
    /// <summary>HostConfig.NanoCpus (docker run --cpus): the processor time it may use, in billionths of a processor; 0 is no limit.</summary>
    public long NanoCpus;
    public List<MountRequest> Mounts = [];
    /// <summary>The networks of NetworkingConfig.EndpointsConfig, with the aliases the container has there.</summary>
    public Dictionary<string, List<string>> Endpoints = [];

    public static CreateRequest From(JsonObject o)
    {
        var r = new CreateRequest
        {
            User = Str(o, "User"), Image = Str(o, "Image"), WorkingDir = Str(o, "WorkingDir"), StopSignal = Str(o, "StopSignal"),
            AttachStdin = Bool(o, "AttachStdin"), Tty = Bool(o, "Tty"), OpenStdin = Bool(o, "OpenStdin"), StdinOnce = Bool(o, "StdinOnce"),
            Env = List(o, "Env") ?? [], Cmd = List(o, "Cmd") ?? [], Entrypoint = List(o, "Entrypoint"),
            ExposedPorts = o["ExposedPorts"] is JsonObject ports ? [.. ports.Select(p => p.Key)] : [],
        };
        if (o["Labels"] is JsonObject labels)
            foreach (var (k, v) in labels) r.Labels[k] = v?.GetValue<string>() ?? "";
        if (o["HostConfig"] is JsonObject h)
        {
            r.Binds = List(h, "Binds") ?? [];
            r.NetworkMode = Str(h, "NetworkMode");
            r.PublishAllPorts = Bool(h, "PublishAllPorts");
            r.AutoRemove = Bool(h, "AutoRemove");
            r.NoInit = h["Init"] is JsonValue init && init.TryGetValue(out bool wanted) && !wanted;
            r.Memory = h["Memory"] is JsonValue m && m.TryGetValue(out long mem) ? mem : 0;
            r.NanoCpus = h["NanoCpus"] is JsonValue nano && nano.TryGetValue(out long cpus) ? cpus : 0;
            if (h["PortBindings"] is JsonObject pb)
            {
                r.PortBindingsJson = pb.DeepClone();
                foreach (var (name, list) in pb)
                {
                    r.PortBindings[name] = list is JsonArray a
                        ? [.. a.OfType<JsonObject>().Select(b => new PortBinding(Str(b, "HostIp"), Str(b, "HostPort")))]
                        : [];
                }
            }
            if (h["Mounts"] is JsonArray mounts)
            {
                foreach (var mo in mounts.OfType<JsonObject>())
                    r.Mounts.Add(new MountRequest(Str(mo, "Type"), Str(mo, "Source"), Str(mo, "Target"), Bool(mo, "ReadOnly"),
                        mo["VolumeOptions"] is JsonObject vo && Bool(vo, "NoCopy")));
            }
        }
        if (o["NetworkingConfig"]?["EndpointsConfig"] is JsonObject endpoints)
        {
            foreach (var (name, e) in endpoints)
                r.Endpoints[name] = (e as JsonObject) is { } eo ? List(eo, "Aliases") ?? [] : [];
        }
        // An entrypoint of one empty string (docker run --entrypoint "") is none: the image's is replaced by nothing.
        if (r.Entrypoint is [""]) r.Entrypoint = [];
        return r;
    }

    internal static string Str(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : "";
    internal static bool Bool(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out bool b) && b;
    internal static List<string>? List(JsonObject o, string name) => o[name] switch
    {
        JsonArray a => [.. a.Select(x => x?.GetValue<string>() ?? "")],
        JsonValue v when v.TryGetValue(out string? s) => [s],
        _ => null,
    };

    /// <summary>Says what of the request cannot be, if anything.</summary>
    public void Validate()
    {
        if (NanoCpus != 0 && NanoCpus is < (long)(Machine.MinCpuLimit * 1e9) or > Machine.MaxCpus * 1_000_000_000L)
            throw EngineException.BadRequest(string.Create(CultureInfo.InvariantCulture, $"{NanoCpus / 1e9} CPUs: a container has {Machine.MinCpuLimit} to {Machine.MaxCpus}"));
        foreach (var text in Binds) ParseBind(text);
        foreach (var (name, list) in PortBindings)
        {
            var port = ContainerPort.Parse(name);
            foreach (var b in list)
            {
                if (b.HostPort != "" && !ushort.TryParse(b.HostPort, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    throw EngineException.BadRequest($"the host port \"{b.HostPort}\" of {name} is not a port");
                if (b.HostIP != "" && !IPAddress.TryParse(b.HostIP, out _))
                    throw EngineException.BadRequest($"the host address \"{b.HostIP}\" of {name} is not an address");
            }
        }
        if (StopSignal != "" && Signals.Parse(StopSignal) is null) throw EngineException.BadRequest($"invalid signal: {StopSignal}");
        // As docker's: a bind mount's source is a directory that is there, a volume's a name (or
        // none, for an anonymous one); tmpfs, which this engine has none of, is refused.
        foreach (var m in Mounts)
        {
            if (m.Type == "volume")
            {
                if (m.Source != "" && !Volume.IsName(m.Source))
                    throw EngineException.BadRequest($"invalid volume name \"{m.Source}\": only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
                if (!m.Target.StartsWith('/') || m.Target.TrimEnd('/') == "")
                    throw EngineException.BadRequest($"the volume mount at \"{m.Target}\": the target is an absolute path other than /");
                continue;
            }
            if (m.Type != "bind") throw EngineException.BadRequest($"mounts of type \"{m.Type}\" are not served; bind and volume mounts are");
            if (!Path.IsPathFullyQualified(m.Source) || !m.Target.StartsWith('/'))
                throw EngineException.BadRequest($"the bind mount of \"{m.Source}\" at \"{m.Target}\": both are absolute paths");
            if (!Directory.Exists(m.Source))
                throw EngineException.BadRequest("invalid mount config for type \"bind\": bind source path is no directory: " + m.Source);
        }
    }

    /// <summary>Reads a bind as the API writes one: HOSTDIR:PATH[:OPTIONS].</summary>
    public static Bind ParseBind(string text)
    {
        if (!BindSpec.Split(text, out string host, out var parts) || parts.Length > 2 || parts[0] == "")
            throw EngineException.BadRequest($"the bind \"{text}\" is not HOSTDIR:PATH[:OPTIONS]");
        // As docker's: the container's path is absolute ("invalid volume specification").
        if (!parts[0].StartsWith('/'))
            throw EngineException.BadRequest($"the bind \"{text}\": the container's path \"{parts[0]}\" is not absolute");
        bool readOnly = false, noCopy = false;
        // As docker's: a comma list of options, of which ro (and nocopy, for a volume) matter here;
        // SELinux's labels, a desktop's file sharing and propagation have nothing to change on a machine.
        if (parts.Length == 2)
        {
            foreach (var option in parts[1].Split(','))
            {
                switch (option)
                {
                    case "ro": readOnly = true; break;
                    case "nocopy": noCopy = true; break;
                    case "rw" or "z" or "Z" or "cached" or "delegated" or "consistent" or "shared" or "rshared"
                        or "slave" or "rslave" or "private" or "rprivate":
                        break;
                    default: throw EngineException.BadRequest($"the bind \"{text}\": the option \"{option}\" is not one of docker's");
                }
            }
        }
        // As docker's: a source that is no absolute path is a named volume's.
        if (!Path.IsPathFullyQualified(host))
        {
            if (!Volume.IsName(host))
                throw EngineException.BadRequest($"the bind \"{text}\": \"{host}\" is neither a volume's name ([a-zA-Z0-9][a-zA-Z0-9_.-]) nor an absolute path");
            return new Bind(host, parts[0], readOnly, IsVolume: true, NoCopy: noCopy);
        }
        return new Bind(host, parts[0], readOnly);
    }
}

/// <summary>One container: a machine on its image, once started, and the image's program in it.</summary>
internal sealed class Container(DockerEngine engine, string id, string name, CreateRequest request, OciImage image, string imageId)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public CreateRequest Request { get; } = request;
    public OciImage Image { get; } = image;
    public string ImageId { get; } = imageId;
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public DockerEngine Engine { get; } = engine;

    /// <summary>Guards the state below; held across a start, which boots the machine.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    // The container's machine, from its first start (or copy) to its removal: a container that has exited keeps its files.
    public Machine? Vm;
    // The image's program of the last start, and what it wrote.
    public GuestProcess? Program;
    public Output Out { get; } = new();
    // The input the next (or this) run reads: a client may attach and write before the start.
    public InputPipe? Input;
    // "created", "running", "exited", or "removing" for one removed when it ended, until its removal.
    public volatile string State = "created";
    public int ExitCode;
    public DateTimeOffset Started, Finished;
    // Ended completes when the program of the last start has ended; Next when the next start has
    // started (or failed: it is replaced then); Removed when the container is no more.
    public TaskCompletionSource Ended = Signal();
    public TaskCompletionSource Next = Signal();
    public TaskCompletionSource Removed { get; } = Signal();
    // The addresses the container's ports are published at while it runs.
    public List<PublishedContainerPort> Ports = [];
    // A restart stops the program: the container is kept though it is removed when it ends, as docker's.
    public bool Restarting;
    // The network its machine joined, null for none.
    public EngineNetwork? Network;

    public static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Running => State == "running";

    /// <summary>The network of a start on its way (set and cleared under the engine's lock): it is not removed meanwhile.</summary>
    public EngineNetwork? StartingOn { get; set; }
    public bool IsRemoved => Removed.Task.IsCompleted;

    /// <summary>
    /// The program a container runs and its arguments: the image's entrypoint and arguments, each
    /// of which the container's own replaces. A container with an entrypoint of its own has none of
    /// the image's arguments.
    /// </summary>
    public string[] Command()
    {
        var said = Image.Config;
        IEnumerable<string> entrypoint = said.Entrypoint, args = said.Cmd;
        if (Request.Entrypoint != null)
        {
            entrypoint = Request.Entrypoint;
            args = [];
        }
        if (Request.Cmd.Count > 0) args = Request.Cmd;
        return [.. entrypoint, .. args];
    }

    /// <summary>Ends the container's machine and lets go of its image.</summary>
    public async Task ReleaseAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var vm = Vm;
        var program = Program;
        bool running = State == "running";
        var ended = Ended;
        Vm = null;
        // The removal is known before anything is let go: a start or a copy that comes for the container now finds it removed.
        Removed.TrySetResult();
        Gate.Release();
        if (running && program != null)
        {
            // As docker's: a running container that is removed is killed, and ends as one killed does (137), before its machine goes.
            DockerEngine.TrySignal(program, "KILL");
            try
            {
                await ended.Task.WaitAsync(DockerEngine.KillWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
        if (vm != null)
        {
            if (vm.HasVolumes && !vm.Exited)
            {
                try
                {
                    using var cts = new CancellationTokenSource(DockerEngine.KillWait);
                    await vm.SyncAsync(cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A machine that cannot sync any more has nothing left to write.
                }
            }
            await Task.Run(vm.Dispose).ConfigureAwait(false);
        }
        Image.Dispose();
    }

    /// <summary>
    /// A start of the container after the one at <paramref name="since"/>: true once one started, false when
    /// it failed or the container was removed without one. <paramref name="next"/> is <see cref="Next"/>'s
    /// task as it was with that start: a start that failed since then has replaced it.
    /// </summary>
    public async Task<bool> WaitStartAsync(DateTimeOffset since, Task next)
    {
        await Task.WhenAny(next, Removed.Task).ConfigureAwait(false);
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A removed container may have started and ended before.
            return Started != since;
        }
        finally
        {
            Gate.Release();
        }
    }
}

public sealed partial class DockerEngine
{
    /// <summary>How long a program whose kill could not be sent has to end before the failure is told.</summary>
    internal static readonly TimeSpan KillWait = TimeSpan.FromSeconds(10);

    internal static bool TrySignal(GuestProcess p, string name)
    {
        try
        {
            p.Signal(name);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The container of an ID, of the start of one that only one container has, or of a name.</summary>
    private Container Find(string name)
    {
        lock (_lock)
        {
            var matched = new List<Container>();
            foreach (var (id, c) in _containers)
            {
                if (id == name || c.Name == name.TrimStart('/')) return c;
                if (name != "" && id.StartsWith(name, StringComparison.Ordinal)) matched.Add(c);
            }
            if (matched.Count == 1) return matched[0];
        }
        throw EngineException.NotFound("No such container: " + name);
    }

    private Task ContainerCreate(HttpRequest r, HttpResponse w)
    {
        var request = CreateRequest.From(ReadJson(r));
        var (image, cached) = CachedImage(request.Image);
        string id = NewId();
        string name = r.Q("name");
        if (name == "") name = "machine-" + id[..12];
        var c = new Container(this, id, name, request, image, cached.Id);
        try
        {
            // As docker's: a container without a program, and what cannot be a bind, a published port or a stop signal, are refused when it is made.
            if (c.Command().Length == 0) throw EngineException.BadRequest("no command specified");
            request.Validate();
            NetworkOf(request);
            CreateVolumesOf(request);
            if (request.OpenStdin) c.Input = new InputPipe();
            lock (_lock)
            {
                foreach (var other in _containers.Values)
                {
                    if (other.Name == c.Name) throw EngineException.Conflict($"Conflict. The container name \"/{c.Name}\" is already in use by container \"{other.Id}\".");
                    // The list is in the order of creation, which the times tell.
                    if (c.Created <= other.Created) c.Created = other.Created.AddTicks(1);
                }
                _containers[c.Id] = c;
            }
        }
        catch
        {
            image.Dispose();
            throw;
        }
        w.Json(201, new JsonObject { ["Id"] = c.Id, ["Warnings"] = new JsonArray() });
        return Task.CompletedTask;
    }

    /// <summary>Boots the container's machine. The container's gate is held.</summary>
    private void Boot(Container c)
    {
        var request = c.Request;
        var config = new MachineConfig
        {
            Image = c.Image,
            MemoryBytes = request.Memory > 0 ? (ulong)request.Memory : MemoryBytes,
            // As many CPUs as the processor time asked for takes, as go-linux's daemon has.
            Cpus = request.NanoCpus > 0 ? (int)Math.Ceiling(request.NanoCpus / 1e9) : 1,
            CpuLimit = request.NanoCpus > 0 ? request.NanoCpus / 1e9 : null,
            // As docker's: a container on the network none reaches nothing.
            Network = request.NetworkMode == "none" ? new NetworkConfig() : Outside(),
        };
        var on = NetworkOf(request);
        if (on != null)
        {
            // As docker's: a container is found on its network while it runs, not when it was only
            // made (and booted for a copy) or has stopped.
            config.Network.Join = on.Network;
            config.Network.Name = c.Name;
            foreach (var (endpoint, aliases) in request.Endpoints)
                if (endpoint == on.Name || endpoint == on.Id)
                    foreach (var a in aliases) config.Network.Aliases.Add(a);
            config.Network.Disconnected = true;
        }
        foreach (var text in request.Binds)
        {
            var b = CreateRequest.ParseBind(text);
            if (b.IsVolume)
            {
                config.Volumes.Add(VolumeFor(b.Host, b.Guest, b.ReadOnly, b.NoCopy));
                continue;
            }
            // As docker's: a host directory that is not there is made. A bind of a file is not served: a machine mounts directories.
            if (File.Exists(b.Host)) throw EngineException.BadRequest($"the bind \"{text}\": binds are of directories");
            Directory.CreateDirectory(b.Host);
            config.Mounts.Add(new Mount(b.Host, b.Guest, b.ReadOnly));
        }
        foreach (var m in request.Mounts)
        {
            if (m.Type == "volume") config.Volumes.Add(VolumeFor(m.Source, m.Target, m.ReadOnly, m.NoCopy));
            else config.Mounts.Add(new Mount(m.Source, m.Target, m.ReadOnly));
        }
        Machine vm;
        try
        {
            vm = new Machine(config);
        }
        catch (IOException e)
        {
            // A volume that another container's machine has: a volume is one machine's disk at a time.
            throw EngineException.Conflict(e.Message);
        }
        _ = vm.RunAsync();
        c.Vm = vm;
        c.Network = on;
    }

    /// <summary>
    /// Publishes the container's ports on its machine for a run, as docker's: those the client
    /// binds, and with -P every port the image or the client exposes, at a free port of the host.
    /// </summary>
    private (List<PublishedPort>, List<PublishedContainerPort>) Publish(Container c)
    {
        var request = c.Request;
        var bindings = new Dictionary<ContainerPort, List<PortBinding>>();
        foreach (var (name, list) in request.PortBindings) bindings[ContainerPort.Parse(name)] = list;
        if (request.PublishAllPorts)
        {
            foreach (var name in request.ExposedPorts.Concat(c.Image.Config.ExposedPorts))
            {
                var port = ContainerPort.Parse(name);
                bindings.TryAdd(port, [new PortBinding("", "")]);
            }
        }
        var listening = new List<PublishedPort>();
        var ports = new List<PublishedContainerPort>();
        foreach (var (port, list) in bindings)
        {
            foreach (var b in list)
            {
                string host = b.HostIP == "" ? PublishAddress : b.HostIP;
                int hostPort = b.HostPort == "" ? 0 : int.Parse(b.HostPort, CultureInfo.InvariantCulture);
                try
                {
                    var published = c.Vm!.Publish(port.Protocol, new IPEndPoint(IPAddress.Parse(host), hostPort), "127.0.0.1:" + port.Number.ToString(CultureInfo.InvariantCulture));
                    listening.Add(published);
                    ports.Add(new PublishedContainerPort(port, host, published.LocalEndPoint.Port));
                }
                catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException or FormatException)
                {
                    Unpublish(listening);
                    throw new EngineException(500, $"publish port {port.Name}: {e.Message}");
                }
            }
        }
        return (listening, ports);
    }

    private static void Unpublish(List<PublishedPort> listening)
    {
        foreach (var p in listening) p.Dispose();
    }

    private async Task ContainerStart(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        bool started;
        try
        {
            started = await StartAsync(c).ConfigureAwait(false);
        }
        catch when (c.Request.AutoRemove)
        {
            // As docker's: a container removed when it ends is removed when it cannot start too.
            await RemoveAsync(c, anonymousVolumes: true).ConfigureAwait(false);
            throw;
        }
        w.Send(started ? 204 : 304);
    }

    /// <summary>Starts the container's program; false for one that runs already.</summary>
    private async Task<bool> StartAsync(Container c)
    {
        await c.Gate.WaitAsync().ConfigureAwait(false);
        bool failed = true, woke = false;
        try
        {
            switch (c.State)
            {
                case "running": failed = false; return false;
                case "removing": throw EngineException.Conflict("container is marked for removal and cannot be started");
            }
            if (c.IsRemoved) throw EngineException.NotFound("No such container: " + c.Id);
            var args = c.Command();
            if (args.Length == 0) throw EngineException.BadRequest("no command specified");
            // (A container that never ran is on the network its request names.)
            if ((c.Vm is null ? NetworkOf(c.Request) : c.Network) is { } on)
            {
                // The network may have been removed since the container was made (or ran): as
                // docker's, the container does not start. The start is claimed under the lock
                // a network's removal takes, so that only one of the two is done.
                lock (_lock)
                {
                    if (!_networks.ContainsKey(on.Id)) throw EngineException.NotFound($"network {on.Name} not found");
                    c.StartingOn = on;
                }
            }
            if (c.Vm is null) Boot(c);
            var (listening, ports) = Publish(c);
            var request = c.Request;
            var command = new GuestCommand(args[0], args[1..])
            {
                Env = request.Env,
                User = request.User == "" ? null : request.User,
                Dir = request.WorkingDir == "" ? null : request.WorkingDir,
                Terminal = request.Tty ? new GuestTerminal() : null,
                AsInit = request.NoInit,
            };
            InputPipe? input = null;
            if (request.OpenStdin)
            {
                // The run's input, which a client that attaches while it runs writes to too.
                input = c.Input ?? new InputPipe();
                c.Input = input;
            }
            // Those who follow the output of a restarted container follow the new run; what it wrote before stays.
            c.Out.Resume();
            c.Network?.Network.Connect(c.Vm!);
            GuestProcess program;
            try
            {
                program = await c.Vm!.StartProcessAsync(command).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                c.Out.End();
                c.Input = input;
                Unpublish(listening);
                DisconnectQuietly(c.Network, c.Vm!);
                throw e as EngineException ?? new EngineException(500, e.Message);
            }
            var pumps = Task.WhenAll(c.Out.PumpAsync(program.Stdout, Output.Stdout), c.Out.PumpAsync(program.Stderr, Output.Stderr));
            if (input != null) _ = input.PumpAsync(program);
            else program.CloseStdin();
            // A run is told from the one before by its start, which is after the container's creation too.
            var now = DateTimeOffset.UtcNow;
            if (now <= c.Created) now = c.Created.AddTicks(1);
            if (now <= c.Started) now = c.Started.AddTicks(1);
            c.Program = program;
            c.State = "running";
            c.Started = now;
            c.Ports = ports;
            var ended = Container.Signal();
            c.Ended = ended;
            _ = WatchRunAsync(c, program, pumps, listening, input, ended, c.Vm!);
            failed = false;
            woke = true;
            return true;
        }
        finally
        {
            if (c.StartingOn != null)
                lock (_lock)
                    c.StartingOn = null;
            // A start wakes those who wait for one (an attach before it), and so does one that failed: there is none to wait for.
            if (failed || woke)
            {
                c.Next.TrySetResult();
                c.Next = Container.Signal();
            }
            c.Gate.Release();
        }
    }

    /// <summary>Takes a machine off its network; a machine that was closed has left it.</summary>
    private static void DisconnectQuietly(EngineNetwork? on, Machine vm)
    {
        try
        {
            on?.Network.Disconnect(vm);
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal static async Task<int> ExitCodeOf(GuestProcess p)
    {
        try
        {
            var s = await p.Exited.ConfigureAwait(false);
            return s.Signal != 0 ? 128 + s.Signal : s.ExitCode;
        }
        catch (Exception)
        {
            return 255;
        }
    }

    /// <summary>The end of a run: the container's other programs end, its ports go back, and its state says so.</summary>
    private async Task WatchRunAsync(Container c, GuestProcess program, Task pumps, List<PublishedPort> listening, InputPipe? input, TaskCompletionSource ended, Machine vm)
    {
        int code = await ExitCodeOf(program).ConfigureAwait(false);
        await pumps.ConfigureAwait(false);
        bool autoRemove;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // As docker's: the end of a container's first process ends its other processes, those
            // it left behind and those of execs. A machine that was closed has none left.
            if (!vm.Exited)
            {
                try
                {
                    using var cts = new CancellationTokenSource(KillWait);
                    await vm.KillImageProgramsAsync(cts.Token).ConfigureAwait(false);
                    // What the run wrote to its volumes is in their files once it has ended.
                    if (vm.HasVolumes) await vm.SyncAsync(cts.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (!vm.Exited)
                {
                    Log($"engine: the end of container {c.Id}'s run: {e.Message}");
                }
                catch (Exception)
                {
                }
            }
            // A container that does not run holds no port of the host, and is off its network till its next start.
            Unpublish(listening);
            DisconnectQuietly(c.Network, vm);
            c.State = "exited";
            c.ExitCode = code;
            c.Finished = DateTimeOffset.UtcNow;
            c.Ports = [];
            // The output ends with the state, under the gate a restart takes: a restart's output goes on after this end.
            c.Out.End();
            if (input != null)
            {
                // The run's input is done with. The next run has an input of its own, which a client
                // may attach to before it starts (docker start -ai).
                input.Complete();
                c.Input = new InputPipe();
            }
            autoRemove = c.Request.AutoRemove && !c.Restarting;
            // As docker's: a container that is to be removed does not start again before its removal.
            if (autoRemove) c.State = "removing";
        }
        finally
        {
            c.Gate.Release();
        }
        ended.TrySetResult();
        await program.DisposeAsync().ConfigureAwait(false);
        if (autoRemove)
        {
            try
            {
                await RemoveAsync(c, anonymousVolumes: true).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log($"engine: the removal of container {c.Id}: {e.Message}");
            }
        }
    }

    /// <summary>Takes a container off the list and ends its machine, once.</summary>
    /// <summary>
    /// Removes the container; with <paramref name="anonymousVolumes"/> (docker rm -v, and a
    /// container removed when it ends) its anonymous volumes go with it, as docker's.
    /// </summary>
    private async Task RemoveAsync(Container c, bool anonymousVolumes)
    {
        bool listed;
        lock (_lock)
        {
            listed = _containers.Remove(c.Id);
            // Its execs go with it, and the output they kept.
            foreach (var (id, e) in _execs.ToList())
                if (e.Container == c) _execs.Remove(id);
        }
        if (listed) await c.ReleaseAsync().ConfigureAwait(false);
        if (listed && anonymousVolumes) RemoveAnonymousVolumesOf(c.Request);
    }

    /// <summary>Reads a resize request's rows (h) and columns (w).</summary>
    private static (ushort Rows, ushort Cols) TerminalSize(HttpRequest r)
    {
        if (!int.TryParse(r.Q("h"), CultureInfo.InvariantCulture, out int rows)) throw EngineException.BadRequest($"the height \"{r.Q("h")}\" is not a number");
        if (!int.TryParse(r.Q("w"), CultureInfo.InvariantCulture, out int cols)) throw EngineException.BadRequest($"the width \"{r.Q("w")}\" is not a number");
        return ((ushort)Math.Clamp(rows, 0, ushort.MaxValue), (ushort)Math.Clamp(cols, 0, ushort.MaxValue));
    }

    private async Task ContainerAttach(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        bool raw = c.Request.Tty, running;
        InputPipe? stdin;
        DateTimeOffset started;
        Task next;
        int from;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            stdin = c.Input;
            running = c.State == "running";
            started = c.Started;
            next = c.Next.Task;
            from = c.Out.Position;
        }
        finally
        {
            c.Gate.Release();
        }
        bool logs = r.Flag("logs"), stream = r.Flag("stream"), stdout = r.Flag("stdout"), stderr = r.Flag("stderr");
        w.Hijack(r, Output.StreamType(raw));
        var conn = w.Connection;
        if (r.Flag("stdin") && stdin != null)
        {
            _ = Task.Run(async () =>
            {
                var buf = new byte[16384];
                try
                {
                    int n;
                    while ((n = await conn.ReadAsync(buf).ConfigureAwait(false)) > 0) stdin.Write(buf.AsSpan(0, n));
                }
                catch (Exception)
                {
                    return;
                }
                // The client's input has ended: so has the program's, for a container run with one client's input.
                if (c.Request.StdinOnce) stdin.Complete();
            });
        }
        if (running && stream)
        {
            // What the program wrote before, if asked, and then what it writes, in one copy.
            await c.Out.CopyToAsync(conn, logs ? 0 : from, true, raw, stdout, stderr, CancellationToken.None).ConfigureAwait(false);
        }
        else if (logs)
        {
            // What the program wrote: a container that does not run writes no more until its next start.
            await c.Out.CopyToAsync(conn, 0, false, raw, stdout, stderr, CancellationToken.None).ConfigureAwait(false);
        }
        if (running || !stream) return;
        // A client attaches to a container that does not run before it starts it (docker start -a): the stream is the next run's.
        if (!await c.WaitStartAsync(started, next).ConfigureAwait(false)) return;
        await c.Out.CopyToAsync(conn, from, true, raw, stdout, stderr, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ContainerWait(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        string condition = r.Q("condition");
        if (condition is not ("" or "not-running" or "next-exit" or "removed")) throw EngineException.BadRequest($"invalid condition: \"{condition}\"");
        // As docker's conditions: not-running (the default) is the end of the run in progress, or the
        // state of not running; next-exit the end of the run in progress, or of the next run of one
        // that does not run; removed the container's removal. The run waited for is the one of the
        // request's arrival: the state is read before the answer begins, which a client takes for
        // the wait being in place (and may then start the container).
        DateTimeOffset since;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            since = c.State == "running" ? default : c.Started;
        }
        finally
        {
            c.Gate.Release();
        }
        var aborted = r.WatchClose();
        using var answer = w.Stream(200, "application/json");
        void Answer(int code)
        {
            answer.Write(System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["StatusCode"] = code, ["Error"] = null }.ToJsonString() + "\n"));
        }
        try
        {
            while (true)
            {
                string state;
                Task? wait = null;
                Task ended, next;
                DateTimeOffset started;
                int code;
                await c.Gate.WaitAsync(aborted).ConfigureAwait(false);
                try
                {
                    (state, ended, next, started, code) = (c.State, c.Ended.Task, c.Next.Task, c.Started, c.ExitCode);
                }
                finally
                {
                    c.Gate.Release();
                }
                if (condition == "removed") { }
                else if (condition == "next-exit" && state != "running" && started == since) wait = next;
                else if (state == "running") wait = ended;
                else
                {
                    Answer(code);
                    return;
                }
                var done = await Task.WhenAny(wait ?? Task.Delay(Timeout.Infinite, aborted), c.Removed.Task).WaitAsync(aborted).ConfigureAwait(false);
                if (done == c.Removed.Task)
                {
                    Answer(await ExitAfterRemovalAsync(c).ConfigureAwait(false));
                    return;
                }
                // The end of the run waited for is the answer, whatever starts after it (a restart's start).
                if (wait == ended)
                {
                    await c.Gate.WaitAsync(aborted).ConfigureAwait(false);
                    code = c.ExitCode;
                    c.Gate.Release();
                    Answer(code);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The code a removed container ended with: a running one's program ends with its machine.</summary>
    private static async Task<int> ExitAfterRemovalAsync(Container c)
    {
        if (c.State == "running") await c.Ended.Task.ConfigureAwait(false);
        return c.ExitCode;
    }

    private async Task ContainerLogs(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        // As docker's: the logs of a container that never started are not followed; there is no run to follow.
        bool follow = r.Flag("follow") && c.State != "created";
        var stop = follow ? r.WatchClose() : CancellationToken.None;
        using var body = w.Stream(200, Output.StreamType(c.Request.Tty));
        await c.Out.CopyToAsync(body, 0, follow, c.Request.Tty, r.Flag("stdout"), r.Flag("stderr"), stop).ConfigureAwait(false);
    }

    private async Task ContainerStop(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        w.Send(await StopAsync(c, r).ConfigureAwait(false) ? 204 : 304);
    }

    /// <summary>Stops a container that runs, as stop does, and starts it again.</summary>
    private async Task ContainerRestart(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        c.Restarting = true;
        try
        {
            await StopAsync(c, r).ConfigureAwait(false);
        }
        finally
        {
            // The flag covers the stop's end only: the next run's is as any.
            c.Restarting = false;
        }
        try
        {
            await StartAsync(c).ConfigureAwait(false);
        }
        catch when (c.Request.AutoRemove)
        {
            await RemoveAsync(c, anonymousVolumes: true).ConfigureAwait(false);
            throw;
        }
        w.Send(204);
    }

    /// <summary>A signal's name as a program is sent one ("TERM"), or null for one that has no name here.</summary>
    private static string? SignalName(string text)
    {
        var n = Signals.Parse(text) ?? throw EngineException.BadRequest($"invalid signal: {text}");
        string name = Signals.Name(n);
        return char.IsAsciiDigit(name[0]) ? null : name;
    }

    /// <summary>Stops the container's program as a stop request says (its t and signal); false for a container that does not run.</summary>
    private async Task<bool> StopAsync(Container c, HttpRequest r)
    {
        GuestProcess? program;
        Task ended;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (c.State != "running") return false;
            (program, ended) = (c.Program, c.Ended.Task);
        }
        finally
        {
            c.Gate.Release();
        }
        // As docker's: t seconds to end before the kill, 10 when the request names none, and no end of waiting for a negative t.
        var grace = TimeSpan.FromSeconds(10);
        if (int.TryParse(r.Q("t"), CultureInfo.InvariantCulture, out int t)) grace = t < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(t);
        // The signal the request names (docker stop -s), else the container's own, else the image's, else SIGTERM.
        string? stop = c.Image.Config.StopSignalName;
        foreach (var text in new[] { c.Request.StopSignal, r.Q("signal") })
            if (text != "") stop = SignalName(text);
        // As docker's: a stop signal that cannot be sent is for a program that is killed if it has not ended within two seconds.
        if (stop is null || !TrySignal(program!, stop)) grace = TimeSpan.FromSeconds(2);
        try
        {
            await ended.WaitAsync(grace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The signal that cannot be ignored.
            TrySignal(program!, "KILL");
            await ended.ConfigureAwait(false);
        }
        return true;
    }

    private async Task ContainerKill(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        GuestProcess? program;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (c.State != "running") throw EngineException.Conflict($"Container {c.Id} is not running");
            program = c.Program;
        }
        finally
        {
            c.Gate.Release();
        }
        string text = r.Q("signal");
        string name = text == "" ? "KILL" : SignalName(text) ?? throw EngineException.BadRequest($"the signal {text} cannot be sent");
        if (!TrySignal(program!, name)) throw EngineException.Conflict($"Container {c.Id} is not running");
        w.Send(204);
    }

    private async Task ContainerResize(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        var (rows, cols) = TerminalSize(r);
        GuestProcess? program;
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // As docker's: only a running container has a terminal to resize.
            if (c.State != "running") throw EngineException.Conflict($"Container {c.Id} is not running");
            program = c.Program;
        }
        finally
        {
            c.Gate.Release();
        }
        if (c.Request.Tty && rows > 0 && cols > 0)
        {
            try
            {
                program!.Resize(rows, cols);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                throw EngineException.Conflict($"Container {c.Id} is not running");
            }
        }
        w.Send(200);
    }

    private async Task ContainerRemove(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        switch (c.State)
        {
            case "removing":
                // As docker's: the removal after the end of an auto-removed container's run is on its way.
                throw EngineException.Conflict($"removal of container {c.Id} is already in progress");
            case "running" when !r.Flag("force"):
                throw EngineException.Conflict($"cannot remove container \"/{c.Name}\": container is running: stop the container before removing or force remove");
        }
        await RemoveAsync(c, r.Flag("v")).ConfigureAwait(false);
        w.Send(204);
    }

    /// <summary>A container's state in words, as docker ps shows it.</summary>
    private static string Status(Container c) => c.State switch
    {
        "running" => "Up " + Ago(DateTimeOffset.UtcNow - c.Started),
        "exited" => $"Exited ({c.ExitCode}) {Ago(DateTimeOffset.UtcNow - c.Finished)} ago",
        "removing" => "Removal In Progress",
        _ => "Created",
    };

    private static string Ago(TimeSpan t) => t.TotalSeconds < 60 ? $"{(int)t.TotalSeconds} seconds"
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} minutes"
        : t.TotalHours < 48 ? $"{(int)t.TotalHours} hours"
        : $"{(int)t.TotalDays} days";

    private async Task ContainerInspect(HttpRequest r, HttpResponse w)
    {
        var c = Find(r.Values["id"]);
        var networks = NetworksOf(c);
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var args = c.Command();
            string path = args.Length > 0 ? args[0] : "";
            var ports = new JsonObject();
            foreach (var p in c.Ports)
            {
                if (ports[p.Port.Name] is not JsonArray list) ports[p.Port.Name] = list = [];
                list.Add((JsonNode)new JsonObject { ["HostIp"] = p.HostIP, ["HostPort"] = p.HostPort.ToString(CultureInfo.InvariantCulture) });
            }
            var req = c.Request;
            w.Json(200, new JsonObject
            {
                ["Id"] = c.Id, ["Name"] = "/" + c.Name, ["Created"] = Stamp(c.Created), ["Path"] = path, ["Args"] = Strings(args.Skip(1)),
                ["Image"] = "sha256:" + c.ImageId, ["Platform"] = "linux", ["Driver"] = "erofs", ["RestartCount"] = 0,
                ["State"] = new JsonObject
                {
                    ["Status"] = c.State, ["Running"] = c.State == "running", ["Paused"] = false, ["Restarting"] = false,
                    ["OOMKilled"] = false, ["Dead"] = false, ["Pid"] = 0, ["ExitCode"] = c.ExitCode, ["Error"] = "",
                    ["StartedAt"] = Stamp(c.Started), ["FinishedAt"] = Stamp(c.Finished),
                },
                ["Config"] = new JsonObject
                {
                    ["Hostname"] = c.Name, ["User"] = req.User, ["Env"] = Strings(c.Image.Config.Env.Concat(req.Env)),
                    ["Cmd"] = Strings(req.Cmd), ["Entrypoint"] = req.Entrypoint is null ? null : Strings(req.Entrypoint), ["Image"] = req.Image,
                    ["WorkingDir"] = req.WorkingDir, ["Tty"] = req.Tty, ["OpenStdin"] = req.OpenStdin,
                    ["StdinOnce"] = req.StdinOnce, ["AttachStdin"] = req.AttachStdin, ["AttachStdout"] = true, ["AttachStderr"] = true,
                    ["ExposedPorts"] = Members(req.ExposedPorts), ["Labels"] = LabelsJson(req.Labels),
                },
                ["HostConfig"] = new JsonObject
                {
                    ["NetworkMode"] = req.NetworkMode, ["AutoRemove"] = req.AutoRemove,
                    ["PortBindings"] = req.PortBindingsJson?.DeepClone(), ["Binds"] = Strings(req.Binds),
                    ["NanoCpus"] = req.NanoCpus,
                },
                ["NetworkSettings"] = new JsonObject { ["Ports"] = ports, ["Networks"] = networks, ["IPAddress"] = "" },
                ["Mounts"] = MountsJson(req),
            });
        }
        finally
        {
            c.Gate.Release();
        }
    }

    internal static JsonObject LabelsJson(IReadOnlyDictionary<string, string> labels)
    {
        var o = new JsonObject();
        foreach (var (k, v) in labels) o[k] = v;
        return o;
    }

    /// <summary>A request's filters: the API's object of lists by name (or, in an older form, of sets).</summary>
    internal static Dictionary<string, List<string>> Filters(HttpRequest r)
    {
        var filters = new Dictionary<string, List<string>>();
        if (r.Q("filters") is not { Length: > 0 } rawFilters) return filters;
        try
        {
            if (JsonNode.Parse(rawFilters) is JsonObject f)
            {
                foreach (var (name, values) in f)
                {
                    filters[name] = values switch
                    {
                        JsonArray a => [.. a.Select(v => v?.GetValue<string>() ?? "")],
                        JsonObject set => [.. set.Where(kv => kv.Value is JsonValue b && b.TryGetValue(out bool on) && on).Select(kv => kv.Key)],
                        _ => [],
                    };
                }
            }
        }
        catch (System.Text.Json.JsonException e)
        {
            throw EngineException.BadRequest("the filters: " + e.Message);
        }
        return filters;
    }

    /// <summary>Whether <paramref name="labels"/> have every label of a label filter ("key" or "key=value").</summary>
    internal static bool HasLabels(IReadOnlyDictionary<string, string> labels, List<string> wanted)
        => wanted.All(want =>
        {
            int eq = want.IndexOf('=');
            string key = eq < 0 ? want : want[..eq];
            return labels.TryGetValue(key, out var got) && (eq < 0 || got == want[(eq + 1)..]);
        });

    private async Task ContainerList(HttpRequest r, HttpResponse w)
    {
        // The filters taken: for a container's name, ID, state and labels.
        var filters = Filters(r);
        List<string> F(string name) => filters.TryGetValue(name, out var v) ? v : [];
        bool all = r.Flag("all") || F("status").Count > 0;
        List<Container> listed;
        lock (_lock) listed = [.. _containers.Values];
        listed.Sort((a, b) => b.Created.CompareTo(a.Created));
        var output = new JsonArray();
        foreach (var c in listed)
        {
            var networks = NetworksOf(c);
            await c.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool keep = all || c.State == "running";
                keep = keep && Matches(F("name"), v => c.Name.Contains(v.TrimStart('/'), StringComparison.Ordinal));
                keep = keep && Matches(F("id"), v => c.Id.StartsWith(v, StringComparison.Ordinal));
                keep = keep && Matches(F("status"), v => v == c.State);
                foreach (var want in F("label"))
                {
                    int eq = want.IndexOf('=');
                    string key = eq < 0 ? want : want[..eq];
                    keep = keep && c.Request.Labels.TryGetValue(key, out var got) && (eq < 0 || got == want[(eq + 1)..]);
                }
                if (!keep) continue;
                var ports = new JsonArray();
                foreach (var p in c.Ports)
                    ports.Add((JsonNode)new JsonObject { ["IP"] = p.HostIP, ["PrivatePort"] = p.Port.Number, ["PublicPort"] = p.HostPort, ["Type"] = p.Port.Protocol });
                output.Add((JsonNode)new JsonObject
                {
                    ["Id"] = c.Id, ["Names"] = new JsonArray("/" + c.Name), ["Image"] = c.Request.Image, ["ImageID"] = "sha256:" + c.ImageId,
                    ["Command"] = string.Join(' ', c.Command()), ["Created"] = c.Created.ToUnixTimeSeconds(), ["State"] = c.State, ["Status"] = Status(c),
                    ["Ports"] = ports, ["Labels"] = LabelsJson(c.Request.Labels), ["Mounts"] = MountsJson(c.Request),
                    ["NetworkSettings"] = new JsonObject { ["Networks"] = networks },
                });
            }
            finally
            {
                c.Gate.Release();
            }
        }
        w.Json(200, output);
    }

    /// <summary>Whether a filter lets a container through: one without values lets every one, else one of its values has to fit.</summary>
    private static bool Matches(List<string> values, Func<string, bool> fits) => values.Count == 0 || values.Any(fits);
}
