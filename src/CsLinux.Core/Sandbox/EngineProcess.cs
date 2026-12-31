using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Sandbox;

/// <summary>
/// The machine's side of its engine process (<see cref="MachineSandbox.Process"/>): starts it, and
/// carries packets, frames, console bytes and disk sectors between it and the machine's devices.
/// Everything that arrives from the engine is treated as an attacker's.
/// </summary>
internal sealed unsafe partial class EngineProcess : IDisposable
{
    /// <summary>What waits for an engine that does not read: beyond it frames are lost, as on a link, and at the second the engine is stopped.</summary>
    private const int MaxFrameBacklog = 8 << 20, MaxBacklog = 64 << 20;
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);

    private readonly Machine _machine;
    private readonly IReadOnlyList<Disk> _disks;
    private readonly SafeFileHandle _control;
    private readonly MessagePump? _pump;
    private readonly SafeFileHandle? _diskSocket;
    private readonly SafeProcessHandle _process;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _reader;
    private readonly Thread? _diskThread;

    private readonly object _sendLock = new();
    private readonly Queue<byte[]> _backlog = new();
    private long _backlogBytes;
    private Thread? _writer;
    private bool _closed;
    private int _disposed;

    private readonly object _statsLock = new();
    private TaskCompletionSource? _statsAsked;
    private GuestJitStats _jitStats;
    private FreePageReportingStatistics _reporting;

    /// <summary>The engine's process id.</summary>
    public int ProcessId => _process.ProcessId;

    /// <summary>Whether this system can have engine processes at all; the engine finds the rest out as it starts.</summary>
    public static void CheckPlatform()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new SandboxException("MachineSandbox.Process needs Linux on x64 or arm64");
        // An app that was run again and came to its own Main: it must not start another.
        if (EngineMain.IsEngine) throw new SandboxException("an engine process cannot have one of its own");
    }

    /// <summary>Why this program cannot have an engine process here, or null (its start may still fail): what the start needs, asked without one.</summary>
    public static HostFeatureLack? WhyNot()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return HostFeatureLack.NotImplemented("cs-linux has it on Linux only");
        if (SeccompFilter.Missing() is { } missing)
            return HostFeatureLack.NeedsSetup(missing, "turn Landlock on (Linux 5.13 or later, lsm= on its command line); in a container, a seccomp profile that allows both");
        string? settings = null;
        try
        {
            CheckPlatform();
            EngineCommand(out settings);
            return null;
        }
        catch (Exception e) when (e is SandboxException or IOException or UnauthorizedAccessException)
        {
            return HostFeatureLack.NeedsSetup(e.Message, null);
        }
        finally
        {
            if (settings is not null) File.Delete(settings);
        }
    }

    public EngineProcess(Machine machine, MachineConfig config, MachineSnapshot? snapshot, IReadOnlyList<Disk> disks, ulong memoryBytes, int cpus, bool network)
    {
        CheckPlatform();
        _machine = machine;
        _disks = disks;
        SafeFileHandle? control = null, diskSocket = null, engineControl = null, engineDisks = null, memory = null, launcher = null, errors = null, errorsEnd = null;
        SafeProcessHandle? process = null;
        string? settings = null;
        try
        {
            (control, engineControl) = SocketPair();
            if (disks.Count > 0) (diskSocket, engineDisks) = SocketPair();
            var stored = snapshot?.Stored ?? snapshot?.SharedImage();
            // A descriptor of its own that can only read: the engine cannot change a template other machines start from.
            if (stored is not null) memory = OpenReadOnly(stored.Handle);
            launcher = LauncherFile();
            SafeFileHandle.CreateAnonymousPipe(out errors, out errorsEnd, false, false);
            process = StartEngine(launcher, engineControl, engineDisks, memory, errorsEnd, out settings, direct: config.DirectExecution && Jit.Direct.DirectCpu.WhyNot() is null ? cpus : 0);
            _process = process;
            _control = control;
            _diskSocket = diskSocket;
            errorsEnd.Dispose();
            engineControl.Dispose();
            engineDisks?.Dispose();
            StartThread("engine-stderr", () => ForwardErrors(errors));
            _pump = new MessagePump(Descriptor(control));
            machine.Vsock.Pump = _pump;
            _reader = StartThread("engine-reader", ReadMessages);
            if (diskSocket is not null) _diskThread = StartThread("engine-disks", ServeDisks);

            bool ok = Fd.SendAll(Descriptor(control), StartMessage(config, snapshot, stored, disks, memoryBytes, cpus, network));
            if (snapshot is not null && stored is null) ok = ok && SendMemory(snapshot);
            if (!_ready.Task.Wait(StartLimit)) throw new SandboxException("the engine process did not start in time");
        }
        catch (Exception e)
        {
            if (_process is not null) Dispose();
            else
            {
                process?.Dispose();
                control?.Dispose();
                diskSocket?.Dispose();
                errors?.Dispose();
            }
            if (e is AggregateException { InnerException: { } inner }) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
        finally
        {
            engineControl?.Dispose();
            engineDisks?.Dispose();
            errorsEnd?.Dispose();
            memory?.Dispose();
            launcher?.Dispose();
            if (settings is not null) File.Delete(settings);
        }
    }

    // ------------------------------------------------------------------ starting

    internal static SafeProcessHandle StartEngine(SafeFileHandle launcher, SafeFileHandle control, SafeFileHandle? disks, SafeFileHandle? memory, SafeFileHandle errors, out string? settings, string? hook = null, int direct = 0)
    {
        var (program, args) = EngineCommand(out settings);
        using var nothingIn = File.OpenNullHandle();
        using var nothingOut = File.OpenNullHandle();
        var psi = new ProcessStartInfo($"/proc/self/fd/{Descriptor(launcher)}")
        {
            StandardInputHandle = nothingIn,
            StandardOutputHandle = nothingOut,
            StandardErrorHandle = errors,
            // A session of its own: a Ctrl-C at the terminal is the machine's to handle, and the engine has no terminal to reach.
            StartDetached = true,
            InheritedHandles = [launcher, control],
            WorkingDirectory = "/",
        };
        if (OperatingSystem.IsLinux()) psi.KillOnParentExit = true;
        if (disks is not null) psi.InheritedHandles.Add(disks);
        if (memory is not null) psi.InheritedHandles.Add(memory);
        psi.ArgumentList.Add(Descriptor(launcher).ToString());
        if (settings is not null) psi.ArgumentList.Add(settings);
        foreach (var path in ReadablePaths(program)) psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(program);
        foreach (var a in args) psi.ArgumentList.Add(a);

        // The caller's environment may hold its secrets: only what configures the runtime and the engine goes on.
        var env = new Dictionary<string, string?>();
        foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables())
        {
            string name = (string)v.Key;
            if (name.StartsWith("DOTNET_", StringComparison.Ordinal) || name.StartsWith("CSLINUX_", StringComparison.Ordinal) || name is "LD_LIBRARY_PATH")
                env[name] = (string?)v.Value;
        }
        env.Remove("CSLINUX_REGISTRY_USER");
        env.Remove("CSLINUX_REGISTRY_PASSWORD");
        env["DOTNET_EnableDiagnostics"] = "0";
        env[EngineWire.Variable] = $"{Descriptor(control)},{(disks is null ? -1 : Descriptor(disks))},{(memory is null ? -1 : Descriptor(memory))},{direct}";
        if (EngineMain.UnderJit) env["DOTNET_STARTUP_HOOKS"] = hook ?? HookAssembly();
        else env.Remove("DOTNET_STARTUP_HOOKS");
        psi.Environment.Clear();
        foreach (var (name, value) in env) psi.Environment[name] = value;
        try
        {
            return SafeProcessHandle.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new SandboxException($"the engine process could not be started: {e.Message}", e);
        }
    }

    /// <summary>
    /// The program that becomes the engine: this process's own, run again. Under Native AOT its
    /// module initializer (<see cref="EngineMain"/>) takes over before its Main; under the JIT a
    /// startup hook does, so it needs nothing of the app that embeds the library.
    /// <paramref name="settings"/> is a file of ours the program reads, to be deleted once it has.
    /// </summary>
    private static (string Program, string[] Args) EngineCommand(out string? settings)
    {
        settings = null;
        string self = Environment.ProcessPath ?? throw new SandboxException("this process's executable is not known");
        if (!EngineMain.UnderJit) return (self, []);
        // Without the hook the app's Main would run a second time instead. A project with PublishAot
        // turns hooks off in its JIT builds too.
        bool hooks = !AppContext.TryGetSwitch("System.StartupHookProvider.IsSupported", out bool on) || on;
        bool muxer = Path.GetFileNameWithoutExtension(self) == "dotnet";
        if (hooks && !muxer) return (self, []);

        string entry = Assembly.GetEntryAssembly() is { } app && LocationOf(app) is { Length: > 0 } location ? location
            : throw new SandboxException("the app's assembly is not a file, so it cannot be run again as an engine");
        // As the host was started: a test host is run with the test project's files, not its own.
        string? deps = (AppContext.GetData("APP_CONTEXT_DEPS_FILES") as string)?.Split(';')[0];
        if (!File.Exists(deps)) deps = null;
        string config = deps is not null && deps.EndsWith(".deps.json", StringComparison.Ordinal) ? deps[..^".deps.json".Length] + ".runtimeconfig.json" : Path.ChangeExtension(entry, ".runtimeconfig.json");
        if (!muxer)
        {
            self = Path.Combine(DotnetRoot() ?? "", "dotnet");
            if (!File.Exists(self) || !File.Exists(config))
                throw new SandboxException("the app is built without startup hooks, which its engine process needs: set StartupHookSupport to true in its project");
        }
        var args = new List<string> { "exec" };
        if (File.Exists(config)) args.AddRange(["--runtimeconfig", hooks ? config : settings = WithHooks(config)]);
        if (deps is not null) args.AddRange(["--depsfile", deps]);
        args.Add(entry);
        return (self, [.. args]);
    }

    /// <summary>A copy of the app's runtime configuration with startup hooks on. A file with a name: the host takes no other.</summary>
    private static string WithHooks(string config)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        var options = root["runtimeOptions"]!.AsObject();
        if (options["configProperties"] is not System.Text.Json.Nodes.JsonObject properties) options["configProperties"] = properties = [];
        properties["System.StartupHookProvider.IsSupported"] = System.Text.Json.Nodes.JsonNode.Parse("true");
        string path = Path.Combine(Path.GetTempPath(), $"cslinux-{Guid.NewGuid():N}.runtimeconfig.json");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(Encoding.UTF8.GetBytes(root.ToJsonString()));
        return path;
    }

    /// <summary>The directory of the .NET installation this process runs on, or null (an app that carries its own runtime).</summary>
    private static string? DotnetRoot()
        // The runtime's directory is <root>/shared/<framework>/<version>/.
        => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..")) is { Length: > 1 } root && Directory.Exists(Path.Combine(root, "shared")) ? root : null;

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location is handled.")]
    private static string HookAssembly()
    {
        var assembly = typeof(EngineProcess).Assembly;
        return assembly.Location is { Length: > 0 } path ? path : assembly.GetName().Name!;
    }

    /// <summary>What Landlock lets the engine read while its runtime loads: the system's libraries, and the directories of the app and of .NET. After that it can open nothing.</summary>
    private static IEnumerable<string> ReadablePaths(string program)
    {
        var paths = new HashSet<string> { "/usr", "/lib", "/lib64", "/nix/store", "/gnu/store", "/proc", "/sys", "/dev/null", "/dev/urandom", "/etc/ld.so.cache", program };
        // A symbolic link's target is what is opened.
        if (File.ResolveLinkTarget(program, returnFinalTarget: true) is { } target) paths.Add(target.FullName);
        foreach (var dir in (Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "").Split(':'))
            if (dir.StartsWith('/')) paths.Add(dir);
        if (EngineMain.UnderJit)
        {
            paths.Add(AppContext.BaseDirectory);
            if (Path.GetDirectoryName(program) is { } root) paths.Add(root);
            if (DotnetRoot() is { } dotnet) paths.Add(dotnet);
            foreach (var file in ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "").Split(Path.PathSeparator))
                if (Path.GetDirectoryName(file) is { Length: > 1 } dir) paths.Add(dir);
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (!a.IsDynamic && Path.GetDirectoryName(LocationOf(a)) is { Length: > 1 } dir) paths.Add(dir);
        }
        return paths;
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty location is handled.")]
    private static string LocationOf(Assembly a) => a.Location;

    /// <summary>The launcher (launcher.c) as a file of this process's own that needs no place on a disk.</summary>
    internal static SafeFileHandle LauncherFile()
    {
        var program = Assets.Read("launcher." + (RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "x64" : "arm64"));
        const uint MFD_CLOEXEC = 1, MFD_EXEC = 0x10;
        // MFD_EXEC says what the file is for; a kernel before 6.3 does not know it.
        int fd = memfd_create("cslinux-engine", MFD_CLOEXEC | MFD_EXEC);
        if (fd < 0) fd = memfd_create("cslinux-engine", MFD_CLOEXEC);
        if (fd < 0) throw new SandboxException($"memfd_create failed (errno {Marshal.GetLastPInvokeError()})");
        using var file = new SafeFileHandle(fd, ownsHandle: true);
        if (!Fd.Write(fd, program)) throw new SandboxException("the engine's launcher could not be written");
        // The kernel executes no file that is open for writing.
        return OpenReadOnly(file);
    }

    private static SafeFileHandle OpenReadOnly(SafeFileHandle of)
    {
        const int O_RDONLY = 0, O_CLOEXEC = 0x80000;
        int fd = open($"/proc/self/fd/{Descriptor(of)}", O_RDONLY | O_CLOEXEC, 0);
        if (fd < 0) throw new SandboxException($"cannot open a file for the engine again (errno {Marshal.GetLastPInvokeError()})");
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    internal static (SafeFileHandle, SafeFileHandle) SocketPair()
    {
        const int AF_UNIX = 1, SOCK_STREAM = 1, SOCK_CLOEXEC = 0x80000, SOL_SOCKET = 1, SO_SNDBUF = 7;
        int* s = stackalloc int[2];
        if (socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, s) != 0) throw new SandboxException($"socketpair failed (errno {Marshal.GetLastPInvokeError()})");
        int size = 4 << 20; // as much of it as the system allows
        setsockopt(s[0], SOL_SOCKET, SO_SNDBUF, &size, sizeof(int));
        setsockopt(s[1], SOL_SOCKET, SO_SNDBUF, &size, sizeof(int));
        return (new SafeFileHandle(s[0], true), new SafeFileHandle(s[1], true));
    }

    private static int Descriptor(SafeFileHandle h) => (int)h.DangerousGetHandle();

    private static byte[] StartMessage(MachineConfig c, MachineSnapshot? snapshot, MachineSnapshot.StoredMemory? stored, IReadOnlyList<Disk> disks, ulong memoryBytes, int cpus, bool network)
        => EngineWire.Message(EngineWire.Start, w =>
        {
            // The two sides are one build, or the start fails here.
            w.Write(typeof(EngineProcess).Assembly.ManifestModule.ModuleVersionId.ToByteArray());
            w.Write(memoryBytes);
            w.Write(cpus);
            w.Write(c.CpuLimit ?? 0);
            w.Write(c.Cmdline is not null);
            w.Write(c.Cmdline ?? "");
            w.Write(c.RandomizeAddresses);
            w.Write(c.FreePageReporting);
            w.Write((int)c.Jit);
            w.Write(c.JitWarmup);
            w.Write(c.JitCodeBytes);
            w.Write(network);
            w.Write(c.Console is not null);
            w.Write(c.Initrd?.Length ?? -1);
            if (c.Initrd is not null) w.Write(c.Initrd);
            w.Write(disks.Count);
            foreach (var d in disks)
            {
                w.Write(d.Size);
                w.Write(d.ReadOnly);
            }
            w.Write(snapshot is not null);
            if (snapshot is not { } s) return;
            w.Write(s.MonotonicNs);
            w.Write(s.Vsock.Ready);
            w.Write(s.Vsock.GuestCid);
            w.Write(s.Vsock.MaxPacket);
            EngineWire.Write(w, s.Balloon);
            w.Write(stored is not null);
            if (stored is null) return;
            w.Write(stored.DataStart);
            w.Write(stored.Runs.Count);
            foreach (var (offset, length) in stored.Runs)
            {
                w.Write(offset);
                w.Write(length);
            }
        });

    /// <summary>A snapshot's memory that is in no file, in pieces.</summary>
    private bool SendMemory(MachineSnapshot s)
    {
        var at = new byte[8];
        foreach (var run in s.Pages)
            for (int done = 0; done < run.Data.Length; done += EngineWire.MemoryPiece)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(at, run.Offset + (ulong)done);
                if (!Fd.SendAll(Descriptor(_control), EngineWire.Message(EngineWire.Memory, at, run.Data.AsSpan(done, Math.Min(EngineWire.MemoryPiece, run.Data.Length - done))))) return false;
            }
        return Fd.SendAll(Descriptor(_control), EngineWire.Message(EngineWire.MemoryEnd, []));
    }

    private static Thread StartThread(string name, Action body)
    {
        var t = new Thread(() => body(), 1 << 20) { IsBackground = true, Name = name };
        t.Start();
        return t;
    }

    // ------------------------------------------------------------------ to the engine

    public void Run() => Send(EngineWire.Message(EngineWire.Run, []));
    public void SendPacket(byte[] packet) => Send(EngineWire.Message(EngineWire.Packet, packet));
    public void SendInput(ReadOnlySpan<byte> data) 
    {
        for (; !data.IsEmpty; data = data[Math.Min(data.Length, EngineWire.MemoryPiece)..])
            Send(EngineWire.Message(EngineWire.Input, data[..Math.Min(data.Length, EngineWire.MemoryPiece)]));
    }

    public void SendFrames(List<byte[]> frames)
    {
        // A link that is full loses frames; TCP sends them again.
        if (Volatile.Read(ref _backlogBytes) > MaxFrameBacklog) return;
        var all = new byte[frames.Sum(f => f.Length + EngineWire.HeaderBytes)];
        int at = 0;
        foreach (var f in frames)
        {
            EngineWire.Header(all.AsSpan(at), EngineWire.Frame, f.Length);
            f.CopyTo(all, at + EngineWire.HeaderBytes);
            at += EngineWire.HeaderBytes + f.Length;
        }
        Send(all);
    }

    /// <summary>
    /// Sends without ever waiting for the engine: callers hold locks of the machine's devices. What
    /// the socket does not take now a thread of its own sends.
    /// </summary>
    private void Send(byte[] message)
    {
        lock (_sendLock)
        {
            if (_closed) return;
            if (_backlog.Count == 0)
            {
                int n = Fd.Send(Descriptor(_control), message, wait: false);
                if (n < 0 || n == message.Length) return; // gone: the reader sees the end too
                message = message[n..];
            }
            _backlog.Enqueue(message);
            _backlogBytes += message.Length;
            if (_backlogBytes > MaxBacklog)
            {
                _closed = true;
                ThreadPool.QueueUserWorkItem(_ => Break("the engine process does not take what it is sent"));
                return;
            }
            if (_writer is null) _writer = StartThread("engine-writer", WriteBacklog);
            else Monitor.Pulse(_sendLock);
        }
    }

    private void WriteBacklog()
    {
        while (true)
        {
            byte[] next;
            lock (_sendLock)
            {
                while (_backlog.Count == 0 && !_closed) Monitor.Wait(_sendLock);
                if (_closed) return;
                next = _backlog.Peek();
            }
            bool sent = Fd.SendAll(Descriptor(_control), next);
            lock (_sendLock)
            {
                if (!sent) _closed = true;
                if (_closed) return;
                // Only now off the queue: a sender that finds it empty sends itself.
                _backlog.Dequeue();
                _backlogBytes -= next.Length;
            }
        }
    }

    /// <summary>The engine's counters: asked for now while it runs, else the last it sent.</summary>
    public (GuestJitStats Jit, FreePageReportingStatistics Reporting) Stats()
    {
        Task? asked = null;
        if (!_machine.Exited)
            lock (_statsLock)
            {
                if (_statsAsked is null)
                {
                    _statsAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Send(EngineWire.Message(EngineWire.Stats, []));
                }
                asked = _statsAsked.Task;
            }
        asked?.Wait(TimeSpan.FromSeconds(2));
        lock (_statsLock) return (_jitStats, _reporting);
    }

    // ------------------------------------------------------------------ from the engine

    private void ReadMessages()
    {
        string why = "the engine process ended";
        try
        {
            _pump!.Run((op, body) =>
            {
                Take(op, body);
                return _machine.Vsock.TakeWokeBlocked();
            });
        }
        catch (Exception e)
        {
            // Whatever a message leads to ends the machine, never the process it is in.
            why = "the engine process sent what no engine sends: " + e.Message;
        }
        Break(why);
    }

    /// <summary>One message of the engine's. Runs on the reader's thread, so nothing here may wait.</summary>
    internal void Take(uint op, ReadOnlySpan<byte> body)
    {
        switch (op)
        {
            case EngineWire.GuestPacket:
                if (body.Length > EngineWire.MaxPacket) throw new InvalidDataException("a packet that is too long");
                _machine.Vsock.HandlePacket(body);
                break;
            case EngineWire.GuestFrame:
                if (body.Length > EngineWire.MaxFrame) throw new InvalidDataException("a frame that is too long");
                _machine.Net?.Input(body);
                break;
            case EngineWire.Console:
                _machine.Config.Console?.Write(body);
                _machine.Config.Console?.Flush();
                break;
            case EngineWire.GuestReady:
            {
                using var r = EngineWire.Reader(body);
                _machine.Vsock.GuestReady(r.ReadUInt64(), r.ReadInt32());
                break;
            }
            case EngineWire.Ready:
            {
                using var r = EngineWire.Reader(body);
                bool direct = r.ReadBoolean();
                string lack = Clean(EngineWire.ReadText(r));
                _machine.EngineSaidDirect(direct, lack.Length == 0 ? null : lack);
                _ready.TrySetResult();
                break;
            }
            case EngineWire.Failed:
            {
                using var r = EngineWire.Reader(body);
                var kind = (StartFailure)r.ReadInt32();
                string text = Clean(EngineWire.ReadText(r));
                _ready.TrySetException(kind switch
                {
                    StartFailure.Argument => new ArgumentException(text),
                    StartFailure.Memory => new OutOfMemoryException(text),
                    StartFailure.Data => new InvalidDataException(text),
                    _ => new SandboxException(text),
                });
                break;
            }
            case EngineWire.Exit:
            {
                using var r = EngineWire.Reader(body);
                var kind = (ExitKind)r.ReadInt32();
                if (!Enum.IsDefined(kind)) throw new InvalidDataException("an exit of no kind");
                int code = r.ReadInt32();
                string? message = r.ReadBoolean() ? EngineWire.ReadText(r) : null;
                TakeStats(r);
                _machine.Exit(new MachineExit(kind, code, message));
                break;
            }
            case EngineWire.Fault:
            {
                using var r = EngineWire.Reader(body);
                _machine.Fail(new InvalidOperationException(Clean(EngineWire.ReadText(r))));
                break;
            }
            case EngineWire.SnapshotMemory:
            {
                // Only for the snapshot asked for, and never more than the machine has.
                if (Replied<MachineSnapshot>(ref body) is not { } request) break;
                // Whole pages: pieces of a byte each would take many times the memory they hold.
                const int page = (int)MachineSnapshot.GuestPageSize;
                if (body.Length < 8 + page || (body.Length - 8) % page != 0 || BinaryPrimitives.ReadUInt64LittleEndian(body) % page != 0) throw new InvalidDataException("a snapshot's piece that is no pages");
                var runs = request.Runs;
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(body);
                var data = body[8..].ToArray();
                ulong end = runs.Count == 0 ? 0 : runs[^1].Offset + (ulong)runs[^1].Data.Length;
                ulong size = _machine.SandboxMemoryBytes;
                if (offset < end || offset > size || (ulong)data.Length > size - offset) throw new InvalidDataException("a snapshot's memory is out of order");
                runs.Add(new MachineSnapshot.PageRun(offset, data));
                break;
            }
            case EngineWire.SnapshotDone:
            {
                if (Replied<MachineSnapshot>(ref body) is not { } request) break;
                using var r = EngineWire.Reader(body);
                ulong monotonic = r.ReadUInt64();
                var balloon = EngineWire.ReadBalloon(r);
                var (ready, cid, maxPacket, nextPort) = _machine.Vsock.Announced();
                var s = new MachineSnapshot(MachineSnapshot.KernelDigestFor(_machine.Cpus), _machine.SandboxMemoryBytes, request.Runs, monotonic,
                    new MachineSnapshot.VsockState(ready, cid, maxPacket, nextPort), _machine.Net is not null, null, [], [], false, _machine.Cpus, balloon);
                s.Validate();
                // Nothing more is taken for it: the memory is the caller's now.
                Interlocked.CompareExchange(ref _request, null, request);
                request.Done.TrySetResult(s);
                break;
            }
            case EngineWire.SnapshotFailed:
            {
                if (Replied(ref body) is not { } request) break;
                using var r = EngineWire.Reader(body);
                bool blocked = r.ReadBoolean();
                string text = Clean(EngineWire.ReadText(r));
                Interlocked.CompareExchange(ref _request, null, request);
                request.Fail(blocked ? new SnapshotBlockedException(text) : new InvalidOperationException(text));
                break;
            }
            case EngineWire.TrimDone:
            {
                if (Replied<MemoryTrim>(ref body) is not { } request) break;
                using var r = EngineWire.Reader(body);
                var trim = new MemoryTrim(r.ReadInt64(), r.ReadInt64());
                Interlocked.CompareExchange(ref _request, null, request);
                request.Done.TrySetResult(trim);
                break;
            }
            case EngineWire.StatsReply:
            {
                using var r = EngineWire.Reader(body);
                TakeStats(r);
                break;
            }
            default:
                throw new InvalidDataException($"operation {op}");
        }
    }

    private void TakeStats(BinaryReader r)
    {
        lock (_statsLock)
        {
            _jitStats = EngineWire.ReadJitStats(r);
            _reporting = new FreePageReportingStatistics(r.ReadInt64(), r.ReadInt64(), r.ReadInt64());
            _statsAsked?.TrySetResult();
            _statsAsked = null;
        }
    }

    /// <summary>The engine is gone, or is to be: the machine fails, unless it had ended.</summary>
    private void Break(string why)
    {
        Kill();
        // What it said last says more than that it ended.
        _errorsRead.Wait(TimeSpan.FromSeconds(1));
        string said;
        lock (_lastErrors) said = _lastErrors.ToString().Trim();
        var e = new SandboxException(said.Length > 0 ? $"{why}: {said}" : why);
        if (!_ready.TrySetException(e)) _machine.Fail(e);
        Interlocked.Exchange(ref _request, null)?.Fail(e);
        lock (_statsLock) _statsAsked?.TrySetResult();
    }

    // ------------------------------------------------------------------ disks

    /// <summary>Answers the engine's disk requests, one at a time, on a thread of its own: a slow disk does not hold up the rest.</summary>
    private void ServeDisks()
    {
        int fd = Descriptor(_diskSocket!);
        var request = new byte[EngineWire.DiskRequestBytes];
        var buffer = new byte[EngineWire.DiskReplyBytes + (64 << 10)];
        while (Fd.ReadExactly(fd, request))
        {
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(request), dev = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(4));
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(request.AsSpan(8));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(16));
            if (length > EngineWire.MaxDiskTransfer || op is < EngineWire.DiskRead or > EngineWire.DiskFlush || (op == EngineWire.DiskFlush && length != 0))
            {
                Break("the engine process sent what no engine sends: a disk request");
                return;
            }
            if (buffer.Length < EngineWire.DiskReplyBytes + (int)length) buffer = new byte[EngineWire.DiskReplyBytes + (int)length];
            var data = buffer.AsSpan(EngineWire.DiskReplyBytes, (int)length);
            if (op == EngineWire.DiskWrite && !Fd.ReadExactly(fd, data)) return;
            int errno = DiskRequest(op, dev, offset, data);
            int answered = errno == 0 && op == EngineWire.DiskRead ? data.Length : 0;
            BinaryPrimitives.WriteInt32LittleEndian(buffer, errno);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), answered);
            if (!Fd.SendAll(fd, buffer.AsSpan(0, EngineWire.DiskReplyBytes + answered))) return;
        }
    }

    internal int DiskRequest(uint op, uint dev, ulong offset, Span<byte> data)
    {
        if (dev >= (uint)_disks.Count) return -Host.Enodev;
        var disk = _disks[(int)dev];
        if (op != EngineWire.DiskRead && disk.ReadOnly) return op == EngineWire.DiskFlush ? 0 : -Host.Erofs;
        ulong size = (ulong)disk.Size;
        if (offset > size || (ulong)data.Length > size - offset) return -Host.Eio;
        try
        {
            lock (disk)
            {
                if (op == EngineWire.DiskFlush)
                {
                    disk.Stream.Flush();
                    return 0;
                }
                disk.Stream.Position = (long)offset;
                if (op == EngineWire.DiskRead) disk.Stream.ReadExactly(data);
                else disk.Stream.Write(data);
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
        {
            return -Host.Eio;
        }
    }

    // ------------------------------------------------------------------ what the engine writes on its stderr

    private const int MaxForwarded = 16 << 20;
    private readonly StringBuilder _lastErrors = new();
    private readonly ManualResetEventSlim _errorsRead = new();

    /// <summary>
    /// The engine's own messages (its traces, a crash of the runtime) go to this process's stderr,
    /// as those of a machine in this process do, without the control characters a terminal obeys.
    /// </summary>
    private void ForwardErrors(SafeFileHandle errors)
    {
        using var _ = errors;
        var buffer = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[4097];
        int total = 0, n;
        while ((n = Fd.Read(Descriptor(errors), buffer)) > 0)
        {
            string text = Clean(new string(chars, 0, decoder.GetChars(buffer, 0, n, chars, 0)));
            lock (_lastErrors)
            {
                _lastErrors.Append(text);
                if (_lastErrors.Length > 4096) _lastErrors.Remove(0, _lastErrors.Length - 4096);
            }
            if ((total += n) > MaxForwarded) continue;
            Console.Error.Write(text);
        }
        _errorsRead.Set();
    }

    /// <summary>Text of the engine's, with nothing in it but text and line ends.</summary>
    internal static string Clean(string s) => string.Create(s.Length, s, static (to, from) =>
    {
        for (int i = 0; i < to.Length; i++) to[i] = char.IsControl(from[i]) && from[i] is not ('\n' or '\t') ? '?' : from[i];
    });

    // ------------------------------------------------------------------ the end

    private void Kill()
    {
        lock (_sendLock)
        {
            _closed = true;
            Monitor.PulseAll(_sendLock);
        }
        try
        {
            _process.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
        }
        // Whoever waits on a socket of the engine's comes back.
        const int SHUT_RDWR = 2;
        shutdown(_control, SHUT_RDWR);
        if (_diskSocket is not null) shutdown(_diskSocket, SHUT_RDWR);
    }

    /// <summary>Stops the engine. It may be called on one of its own threads (the exit it reported).</summary>
    public void Stop()
    {
        if (!_control.IsClosed) Kill();
    }

    /// <summary>Stops the engine, and returns once nothing of it uses the machine's devices any more.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Kill();
        bool ended = true;
        foreach (var t in new[] { _reader, _diskThread, _writer })
            if (t is not null && t != Thread.CurrentThread) ended &= t.Join(TimeSpan.FromSeconds(5));
        // Reaped: no zombie is left.
        try
        {
            _process.TryWaitForExit(TimeSpan.FromSeconds(5), out _);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        _process.Dispose();
        // A thread still in a call keeps its descriptor's number from being anyone else's.
        if (!ended) return;
        _control.Dispose();
        _pump?.Dispose();
        _diskSocket?.Dispose();
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socketpair(int domain, int type, int protocol, int* sockets);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(int fd, int level, int name, void* value, uint length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shutdown(SafeFileHandle fd, int how);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int memfd_create(string name, uint flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags, int mode);
}

/// <summary>Why an engine did not make its machine, in the exception it would have been in this process.</summary>
internal enum StartFailure { Sandbox, Argument, Memory, Data }
