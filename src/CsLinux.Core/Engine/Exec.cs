using System.Text;
using System.Text.Json.Nodes;

namespace CsLinux.Engine;

/// <summary>One program run in a container beside its own (docker exec).</summary>
internal sealed class Execution(string id, Container container, string[] cmd, List<string> env, string user, string workingDir, bool tty, bool attachStdin)
{
    public string Id { get; } = id;
    public Container Container { get; } = container;
    public string[] Cmd { get; } = cmd;
    public List<string> Env { get; } = env;
    public string User { get; } = user;
    public string WorkingDir { get; } = workingDir;
    public bool Tty { get; } = tty;
    public bool AttachStdin { get; } = attachStdin;

    public readonly object Lock = new();
    public GuestProcess? Program;
    public bool Running, Done;
    public int ExitCode;
}

/// <summary>A network of containers: a <see cref="MachineNetwork"/>, on which the containers that name it find each other by their names.</summary>
internal sealed record EngineNetwork(string Id, string Name, DateTimeOffset Created)
{
    public MachineNetwork Network { get; } = new();
    public Dictionary<string, string> Labels { get; init; } = [];
}

public sealed partial class DockerEngine
{
    private async Task ExecCreate(HttpRequest r, HttpResponse w)
    {
        // As docker's: the request is read before the container is looked for.
        var o = ReadJson(r);
        var cmd = CreateRequest.List(o, "Cmd") ?? [];
        if (cmd.Count == 0) throw EngineException.BadRequest("No exec command specified");
        var c = Find(r.Values["id"]);
        var e = new Execution(NewId(), c, [.. cmd], CreateRequest.List(o, "Env") ?? [], CreateRequest.Str(o, "User"),
            CreateRequest.Str(o, "WorkingDir"), CreateRequest.Bool(o, "Tty"), CreateRequest.Bool(o, "AttachStdin"));
        if (!c.Running) throw EngineException.Conflict($"container {c.Id} is not running");
        lock (_lock) _execs[e.Id] = e;
        w.Json(201, new JsonObject { ["Id"] = e.Id });
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private Execution FindExecution(string id)
    {
        Execution? e;
        lock (_lock) _execs.TryGetValue(id, out e);
        // As docker's: the execs of a container that was removed are gone with it.
        if (e is null || e.Container.IsRemoved) throw EngineException.NotFound("No such exec instance: " + id);
        return e;
    }

    private async Task ExecStart(HttpRequest r, HttpResponse w)
    {
        var e = FindExecution(r.Values["id"]);
        // A client may send no body: an exec that is not detached.
        bool detach = CreateRequest.Bool(ReadJson(r, 1 << 20), "Detach");
        var (output, stdin) = await StartExecAsync(e, detach).ConfigureAwait(false);
        if (detach)
        {
            w.Send(200);
            return;
        }
        w.Hijack(r, Output.StreamType(e.Tty));
        var conn = w.Connection;
        if (stdin != null)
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
                }
                stdin.Complete();
            });
        }
        await output.CopyToAsync(conn, 0, true, e.Tty, true, true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Starts an exec's program, and gives its output and, for a client that attaches its input, the input.</summary>
    private async Task<(Output, InputPipe?)> StartExecAsync(Execution e, bool detach)
    {
        var c = e.Container;
        // The program starts under the container's gate, as the end of a run ends the container's
        // programs: it starts before that end, and is ended with the others, or after it, and finds
        // the container not running.
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // As docker's: a program is run beside the container's own only.
            if (c.State != "running") throw EngineException.Conflict($"Container {c.Id} is not running");
            lock (e.Lock)
            {
                // As docker's: an exec runs once.
                if (e.Running) throw EngineException.Conflict($"Exec command {e.Id} is already running");
                if (e.Done) throw EngineException.Conflict($"Exec command {e.Id} has already run");
                e.Running = true;
            }
            var output = new Output();
            output.Resume();
            var request = c.Request;
            var command = new GuestCommand(e.Cmd[0], e.Cmd[1..])
            {
                // The container's own environment, user and directory, which the exec's replace.
                Env = [.. request.Env, .. e.Env],
                User = e.User != "" ? e.User : request.User != "" ? request.User : null,
                Dir = e.WorkingDir != "" ? e.WorkingDir : request.WorkingDir != "" ? request.WorkingDir : null,
                Terminal = e.Tty ? new GuestTerminal() : null,
            };
            InputPipe? stdin = e.AttachStdin && !detach ? new InputPipe() : null;
            GuestProcess program;
            try
            {
                program = await c.Vm!.StartProcessAsync(command).ConfigureAwait(false);
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                // A program that cannot be started is an exec that ended, with the reason as its output and the exit code of a shell.
                output.Write(Output.Stderr, Encoding.UTF8.GetBytes(x.Message + "\n"));
                lock (e.Lock)
                {
                    e.Running = false;
                    e.Done = true;
                    e.ExitCode = 126;
                }
                output.End();
                return (output, stdin);
            }
            lock (e.Lock) e.Program = program;
            var pumps = Task.WhenAll(output.PumpAsync(program.Stdout, Output.Stdout), output.PumpAsync(program.Stderr, Output.Stderr));
            if (stdin != null) _ = stdin.PumpAsync(program);
            else program.CloseStdin();
            _ = Task.Run(async () =>
            {
                int code = await ExitCodeOf(program).ConfigureAwait(false);
                await pumps.ConfigureAwait(false);
                lock (e.Lock)
                {
                    e.Running = false;
                    e.Done = true;
                    e.ExitCode = code;
                }
                output.End();
                stdin?.Complete();
                await program.DisposeAsync().ConfigureAwait(false);
            });
            return (output, stdin);
        }
        finally
        {
            c.Gate.Release();
        }
    }

    private void ExecInspect(HttpRequest r, HttpResponse w)
    {
        var e = FindExecution(r.Values["id"]);
        lock (e.Lock)
        {
            w.Json(200, new JsonObject
            {
                ["ID"] = e.Id, ["ContainerID"] = e.Container.Id, ["Running"] = e.Running, ["ExitCode"] = e.ExitCode, ["Pid"] = 0,
                ["ProcessConfig"] = new JsonObject
                {
                    ["entrypoint"] = e.Cmd[0], ["arguments"] = Strings(e.Cmd.Skip(1)), ["tty"] = e.Tty, ["user"] = e.User,
                },
            });
        }
    }

    private Task ExecResize(HttpRequest r, HttpResponse w)
    {
        var e = FindExecution(r.Values["id"]);
        var (rows, cols) = TerminalSize(r);
        GuestProcess? program;
        lock (e.Lock) program = e.Running ? e.Program : null;
        // Only a running exec has a terminal to resize.
        if (program is null) throw EngineException.Conflict($"Exec {e.Id} is not running");
        if (e.Tty && rows > 0 && cols > 0)
        {
            try
            {
                program.Resize(rows, cols);
            }
            catch (Exception x) when (x is IOException or ObjectDisposedException)
            {
                throw EngineException.Conflict($"Exec {e.Id} is not running");
            }
        }
        w.Send(200);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A container's machine, which a container has from its first start. Files are copied to a
    /// container before its start as well, as clients do (testcontainers copies them between
    /// create and start): its machine boots for them, and its start runs its program there.
    /// </summary>
    private async Task<Machine> MachineOf(string id)
    {
        var c = Find(id);
        await c.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (c.IsRemoved) throw EngineException.NotFound("No such container: " + c.Id);
            if (c.Vm is null) Boot(c);
            return c.Vm!;
        }
        finally
        {
            c.Gate.Release();
        }
    }

    /// <summary>Unpacks the request's tar archive into a directory of the container (docker cp to a container).</summary>
    private async Task ArchivePut(HttpRequest r, HttpResponse w)
    {
        var vm = await MachineOf(r.Values["id"]).ConfigureAwait(false);
        // As docker's: a request without a path is the client's mistake, as is a path that is no
        // directory; a path that is not there is not found (it is not made).
        string name = r.Q("path");
        if (name == "") throw EngineException.BadRequest("path is required");
        GuestFileInfo info;
        try
        {
            info = await vm.StatAsync(name).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            throw EngineException.NotFound($"Could not find the file {name} in container {r.Values["id"]}");
        }
        catch (DirectoryNotFoundException)
        {
            // ENOTDIR: a path through a file, as docker's ends it.
            throw new EngineException(500, $"extract {name}: not a directory");
        }
        if (!info.IsDirectory)
        {
            // A "/" asks for a directory on the way, as a path through a file does.
            if (name.EndsWith('/')) throw new EngineException(500, $"extract {name}: not a directory");
            throw EngineException.BadRequest("extraction point is not a directory");
        }
        await vm.CopyToAsync(name, r.Body).ConfigureAwait(false);
        w.Send(200);
    }

    /// <summary>
    /// Writes a file or a tree of the container as a tar archive (docker cp from a container). The
    /// API tells the file's name in a header before the archive, which a client reads first.
    /// </summary>
    private async Task ArchiveGet(HttpRequest r, HttpResponse w)
    {
        var vm = await MachineOf(r.Values["id"]).ConfigureAwait(false);
        string name = r.Q("path");
        // As docker's: the path's own description, which a client reads to tell a directory from a
        // file (docker cp into a directory), and "not found" for a path that is not there.
        byte[] stat;
        try
        {
            stat = await DescribeAsync(vm, name).ConfigureAwait(false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw EngineException.NotFound($"Could not find the file {name} in container {r.Values["id"]}");
        }
        w.Header("X-Docker-Container-Path-Stat", Convert.ToBase64String(stat));
        w.Header("Content-Type", "application/x-tar");
        if (r.Method == "HEAD")
        {
            w.Send(200);
            return;
        }
        // The archive is sent as it is made, not kept in the host's memory. The answer begins with
        // its first bytes: a path that is not there fails before any, and is the API's "not found".
        var archive = new ArchiveResponse(w);
        try
        {
            await vm.CopyFromAsync(name, archive).ConfigureAwait(false);
        }
        catch (Exception e) when (!archive.Started && e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw EngineException.NotFound($"Could not find the file {name} in container {r.Values["id"]}");
        }
        // A failure once the archive is in flight leaves it without its last chunk, and the
        // connection is closed: the client does not take it for a whole transfer.
        archive.End();
    }

    /// <summary>The archive of an answer, whose status (200) is sent with its first bytes.</summary>
    internal sealed class ArchiveResponse(HttpResponse w) : Stream
    {
        private ChunkedStream? _body;

        public bool Started => _body is not null;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0) return;
            _body ??= w.Stream(200, "application/x-tar");
            _body.Write(buffer);
            // Sent at once: a buffered connection would otherwise hold the tail of what the guest
            // has written until more comes, for as long as the guest takes to read the next file,
            // and for good when that read waits on the client.
            _body.Flush();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() => _body?.Flush();

        /// <summary>Ends the archive: its last chunk, or an empty answer when it had no bytes.</summary>
        public void End()
        {
            if (_body is null) w.Send(200);
            else _body.Dispose();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// The description of a path of a container as the API's X-Docker-Container-Path-Stat has it:
    /// its name, size, mode (Go's os.FileMode bits), modification time and a link's target.
    /// </summary>
    private static async Task<byte[]> DescribeAsync(Machine vm, string name)
    {
        string asked = "/" + name;
        string clean = CleanPath(asked);
        // As docker's (and as the archive is): a path that ends in "/" or "/." is the directory it
        // leads to, a link at its end followed, and one that ends in "/." is named ".".
        string baseName = clean == "/" ? "/" : clean[(clean.LastIndexOf('/') + 1)..];
        if (asked.EndsWith("/.", StringComparison.Ordinal)) baseName = ".";
        bool directory = asked.EndsWith('/') || asked.EndsWith("/.", StringComparison.Ordinal);
        var info = await vm.StatAsync(clean, followLinks: directory).ConfigureAwait(false);
        if (directory && !info.IsDirectory) throw new EngineException(500, $"stat {name}: not a directory");
        // As docker's: a link's target is the path it resolves to, every link on the way followed.
        string target = info.Kind == GuestFileKind.SymbolicLink ? await ResolvedPathAsync(vm, clean).ConfigureAwait(false) : "";
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["name"] = baseName, ["size"] = info.Size, ["mode"] = GoFileMode(info),
            ["mtime"] = info.ModifiedTime.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["linkTarget"] = target,
        }.ToJsonString());
    }

    /// <summary>A file's mode as Go's os.FileMode has it: the type in the top bits, then setuid, setgid, sticky, and the permissions.</summary>
    private static uint GoFileMode(GuestFileInfo info)
    {
        uint mode = (uint)info.Mode & 0x1ff;
        mode |= info.Kind switch
        {
            GuestFileKind.Directory => 1u << 31,
            GuestFileKind.SymbolicLink => 1u << 27,
            GuestFileKind.BlockDevice => 1u << 26,
            GuestFileKind.CharacterDevice => (1u << 26) | (1u << 21),
            GuestFileKind.Fifo => 1u << 25,
            GuestFileKind.Socket => 1u << 24,
            _ => 0,
        };
        if (info.Mode.HasFlag(UnixFileMode.SetUser)) mode |= 1u << 23;
        if (info.Mode.HasFlag(UnixFileMode.SetGroup)) mode |= 1u << 22;
        if (info.Mode.HasFlag(UnixFileMode.StickyBit)) mode |= 1u << 20;
        return mode;
    }

    private static string CleanPath(string path)
    {
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p is "" or ".") continue;
            if (p == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>The absolute path a path leads to, each link on the way followed, as Linux does (40 at most). What is not there is taken as it is said.</summary>
    private static async Task<string> ResolvedPathAsync(Machine vm, string name)
    {
        string resolved = "/";
        var rest = new List<string>(name.Split('/'));
        int links = 0;
        while (rest.Count > 0)
        {
            string part = rest[0];
            rest.RemoveAt(0);
            if (part is "" or ".") continue;
            if (part == "..")
            {
                resolved = CleanPath(resolved + "/..");
                continue;
            }
            string next = CleanPath(resolved + "/" + part);
            GuestFileInfo info;
            try
            {
                info = await vm.StatAsync(next, followLinks: false).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                resolved = next;
                continue;
            }
            if (info.Kind != GuestFileKind.SymbolicLink)
            {
                resolved = next;
                continue;
            }
            if (++links > 40) throw new EngineException(500, $"resolve {name}: too many levels of symbolic links");
            string target = await vm.ReadLinkAsync(next).ConfigureAwait(false);
            if (target.StartsWith('/')) resolved = "/";
            rest.InsertRange(0, target.Split('/'));
        }
        return resolved;
    }

    // Networks.

    /// <summary>docker's own networks and their drivers, which it lists and inspects and never removes.</summary>
    private static readonly Dictionary<string, string> Predefined = new() { ["bridge"] = "bridge", ["host"] = "host", ["none"] = "null" };

    private static JsonObject Describe(EngineNetwork n) => new()
    {
        ["Id"] = n.Id, ["Name"] = n.Name, ["Created"] = Stamp(n.Created), ["Scope"] = "local",
        ["Driver"] = Predefined.TryGetValue(n.Name, out var d) ? d : "bridge",
        ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Config"] = new JsonArray() }, ["Containers"] = new JsonObject(),
        ["Options"] = new JsonObject(), ["Labels"] = LabelsJson(n.Labels),
    };

    /// <summary>The network of this engine the container is to be on, or null for docker's own.</summary>
    private EngineNetwork? NetworkOf(CreateRequest request)
    {
        lock (_lock)
        {
            foreach (var name in request.Endpoints.Keys.Prepend(request.NetworkMode))
            {
                if (name is "" or "default" or "bridge" or "host" or "none") continue;
                var n = _networks.Values.FirstOrDefault(n => n.Name == name || n.Id == name) ?? throw EngineException.NotFound($"network {name} not found");
                // docker's own networks, named by their IDs, are the default one here.
                return Predefined.ContainsKey(n.Name) ? null : n;
            }
        }
        return null;
    }

    /// <summary>The networks a container is on, as the API lists them.</summary>
    private JsonObject NetworksOf(Container c)
    {
        var on = c.Vm != null ? c.Network : NetworkOrNull(c.Request);
        string name = Predefined.ContainsKey(c.Request.NetworkMode) ? c.Request.NetworkMode : "bridge", id = "";
        var aliases = new List<string>();
        if (on is null)
        {
            lock (_lock) id = _networks.Values.FirstOrDefault(n => n.Name == name)?.Id ?? "";
        }
        else
        {
            (name, id) = (on.Name, on.Id);
            foreach (var (endpoint, list) in c.Request.Endpoints)
                if (endpoint == on.Name || endpoint == on.Id) aliases.AddRange(list);
        }
        // As docker's: Aliases are the container's own, DNSNames every name it resolves by there, once each.
        var dnsNames = new List<string> { c.Name };
        foreach (var a in aliases)
            if (!dnsNames.Contains(a)) dnsNames.Add(a);
        return new JsonObject
        {
            [name] = new JsonObject
            {
                ["NetworkID"] = id, ["Aliases"] = Strings(aliases), ["DNSNames"] = Strings(dnsNames), ["IPAddress"] = "", ["Gateway"] = "",
            },
        };
    }

    private EngineNetwork? NetworkOrNull(CreateRequest request)
    {
        try
        {
            return NetworkOf(request);
        }
        catch (EngineException)
        {
            // The network it names is not there: the container is shown on the default one.
            return null;
        }
    }

    private void NetworkCreate(HttpRequest r, HttpResponse w)
    {
        var o = ReadJson(r, 1 << 20);
        string name = CreateRequest.Str(o, "Name");
        var labels = new Dictionary<string, string>();
        if (o["Labels"] is JsonObject l)
            foreach (var (k, v) in l) labels[k] = v?.GetValue<string>() ?? "";
        if (name == "") throw EngineException.BadRequest("a network needs a name");
        EngineNetwork n;
        lock (_lock)
        {
            if (_networks.Values.Any(x => x.Name == name)) throw EngineException.Conflict($"network with name {name} already exists");
            n = new EngineNetwork(NewId(), name, DateTimeOffset.UtcNow) { Labels = labels };
            _networks[n.Id] = n;
        }
        w.Json(201, new JsonObject { ["Id"] = n.Id, ["Warning"] = "" });
    }

    private EngineNetwork NetworkNamed(string name)
    {
        lock (_lock)
            return _networks.Values.FirstOrDefault(n => n.Id == name || n.Name == name) ?? throw EngineException.NotFound($"network {name} not found");
    }

    private void NetworkList(HttpRequest r, HttpResponse w)
    {
        // As docker's filters: a name or an ID (in part), a driver, a type (builtin or custom) and labels.
        // docker compose lists its project's networks by label and removes what it is given.
        var filters = Filters(r);
        List<string> F(string key) => filters.TryGetValue(key, out var v) ? v : [];
        bool Fits(EngineNetwork n)
        {
            string driver = Predefined.TryGetValue(n.Name, out var d) ? d : "bridge";
            return (F("name") is not { Count: > 0 } names || names.Any(x => n.Name.Contains(x, StringComparison.Ordinal)))
                && (F("id") is not { Count: > 0 } ids || ids.Any(x => n.Id.StartsWith(x, StringComparison.Ordinal)))
                && (F("driver") is not { Count: > 0 } drivers || drivers.Contains(driver))
                && (F("type") is not { Count: > 0 } types || types.Contains(Predefined.ContainsKey(n.Name) ? "builtin" : "custom"))
                && HasLabels(n.Labels, F("label"));
        }
        lock (_lock) w.Json(200, new JsonArray([.. _networks.Values.Where(Fits).Select(n => (JsonNode)Describe(n))]));
    }

    private void NetworkInspect(HttpRequest r, HttpResponse w) => w.Json(200, Describe(NetworkNamed(r.Values["id"])));

    private Task NetworkRemove(HttpRequest r, HttpResponse w)
    {
        var n = NetworkNamed(r.Values["id"]);
        if (Predefined.ContainsKey(n.Name)) throw new EngineException(403, $"{n.Name} is a pre-defined network and cannot be removed");
        lock (_lock)
        {
            // As docker does, a network keeps while a container runs on it.
            if (_containers.Values.Any(c => (c.Network == n && c.Running) || c.StartingOn == n))
                throw new EngineException(403, $"error while removing network: network {n.Name} id {n.Id} has active endpoints");
            _networks.Remove(n.Id);
        }
        w.Send(204);
        return Task.CompletedTask;
    }
}
