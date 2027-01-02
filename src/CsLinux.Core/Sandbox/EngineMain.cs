using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>.NET's startup hook (DOTNET_STARTUP_HOOKS names this assembly): how an app under the JIT becomes an engine before its Main.</summary>
internal static class StartupHook
{
    public static void Initialize() => CsLinux.Sandbox.EngineMain.RunIfEngine();
}

namespace CsLinux.Sandbox
{
    /// <summary>
    /// The engine process: a machine with no devices of its own. It puts itself under the system
    /// call filter before it reads anything, then runs the kernel, and hands every packet, frame,
    /// console byte and disk request to the process that started it.
    /// </summary>
    internal static unsafe partial class EngineMain
    {
        /// <summary>
        /// Whether .NET's host started this process, so that a startup hook works and assemblies are
        /// files. Not RuntimeFeature.IsDynamicCodeSupported: a project with PublishAot turns that off
        /// for its JIT builds too.
        /// </summary>
        internal static bool UnderJit => AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not null;

        /// <summary>Under Native AOT module initializers run before Main. Under the JIT <see cref="StartupHook"/> is the way in.</summary>
        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255", Justification = "The library's own executable is run again as the engine, whatever its Main is.")]
        internal static void Initialize()
        {
            if (!UnderJit) RunIfEngine();
        }

        /// <summary>Whether this process was started to be an engine.</summary>
        internal static bool IsEngine => Environment.GetEnvironmentVariable(EngineWire.Variable) is { Length: > 0 };

        internal static void RunIfEngine()
        {
            if (!IsEngine) return;
            string fds = Environment.GetEnvironmentVariable(EngineWire.Variable)!;
            int code = 1;
            try
            {
                var p = fds.Split(',');
                Run(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3]));
                code = 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("cslinux: engine: " + e);
            }
            // At once: no finalizers, no handlers of the app's.
            _exit(code);
        }

        private static void Run(int control, int disks, int memory, int direct)
        {
            var port = new EnginePort(control, disks) { Pump = new MessagePump(control) };
            Machine machine;
            var reader = port.Pump.Reader;
            try
            {
                Preload();
                SafeFileHandle? file = memory < 0 ? null : new SafeFileHandle(memory, ownsHandle: true);
                FileStream? stored = file is null ? null : new FileStream(file, FileAccess.Read, 1);
                // The last programs it starts: those that run the guest's code for it.
                if (direct > 0) Jit.Direct.Zygote.Prepare(direct);
                SeccompFilter.Install(signals: direct > 0 && Jit.Direct.Zygote.PreparedError == null);
                // Nothing that came from outside has been read before this line.
                if (!reader.Next(out uint op, out var body, EngineWire.MaxStart)) return;
                if (op != EngineWire.Start) throw new InvalidDataException("no start");
                machine = Make(port, reader, body, stored);
            }
            catch (Exception e)
            {
                var kind = e switch { ArgumentException => StartFailure.Argument, OutOfMemoryException => StartFailure.Memory, InvalidDataException => StartFailure.Data, _ => StartFailure.Sandbox };
                port.Send(EngineWire.Message(EngineWire.Failed, w => { w.Write((int)kind); w.Write(e is SandboxException or ArgumentException or OutOfMemoryException or InvalidDataException ? e.Message : e.ToString()); }));
                return;
            }
            port.Send(EngineWire.Message(EngineWire.Ready, w => { w.Write(machine.RunsDirectly); w.Write(machine.DirectLack ?? ""); }));
            port.Pump.Run((op, body) =>
            {
                if (!machine.EngineTake(op, body)) Take(machine, port, op, body);
                return machine.IdleBlocked;
            });
        }

        private static Machine Make(EnginePort port, MessageReader reader, ReadOnlySpan<byte> start, FileStream? stored)
        {
            using var r = EngineWire.Reader(start);
            if (new Guid(r.ReadBytes(16)) != typeof(EngineMain).Assembly.ManifestModule.ModuleVersionId)
                throw new SandboxException("the engine process is of another build of CsLinux");
            ulong bytes = r.ReadUInt64();
            var config = new MachineConfig { MemoryBytes = bytes, Cpus = r.ReadInt32(), BootTemplate = false, Sandbox = MachineSandbox.None, EnginePort = port, DirectExecution = Jit.Direct.Zygote.Prepared };
            config.CpuLimit = r.ReadDouble() is var limit && limit != 0 ? limit : null;
            bool hasCmdline = r.ReadBoolean();
            string cmdline = r.ReadString();
            if (hasCmdline) config.Cmdline = cmdline;
            config.RandomizeAddresses = r.ReadBoolean();
            config.FreePageReporting = r.ReadBoolean();
            config.Jit = (GuestJit)r.ReadInt32();
            config.JitWarmup = r.ReadInt64();
            config.JitCodeBytes = r.ReadInt64();
            port.HasNetwork = r.ReadBoolean();
            if (r.ReadBoolean()) config.Console = new ConsoleRelay(port);
            int initrd = r.ReadInt32();
            if (initrd >= 0) config.Initrd = r.ReadBytes(initrd);
            int disks = r.ReadInt32();
            for (int i = 0; i < disks; i++)
            {
                long size = r.ReadInt64();
                bool readOnly = r.ReadBoolean();
                config.Disks.Add(new Disk(new DiskRelay(port, i, size, !readOnly), readOnly));
            }
            if (!r.ReadBoolean()) return new Machine(config);

            ulong monotonic = r.ReadUInt64();
            var vsock = new MachineSnapshot.VsockState(r.ReadBoolean(), r.ReadUInt64(), r.ReadInt32(), 0);
            var balloon = EngineWire.ReadBalloon(r);
            MachineSnapshot Snapshot(IReadOnlyList<MachineSnapshot.PageRun> pages, MachineSnapshot.StoredMemory? file) =>
                new("", bytes, pages, monotonic, vsock, port.HasNetwork, null, [], [], false, config.Cpus, balloon) { Stored = file };
            if (r.ReadBoolean())
            {
                long at = r.ReadInt64();
                var runs = new (ulong, ulong)[r.ReadInt32()];
                for (int i = 0; i < runs.Length; i++) runs[i] = (r.ReadUInt64(), r.ReadUInt64());
                return Machine.Resume(Snapshot([], new MachineSnapshot.StoredMemory("", stored ?? throw new InvalidDataException("no memory file"), at, runs)), config);
            }
            var pieces = new List<MachineSnapshot.PageRun>();
            while (true)
            {
                if (!reader.Next(out uint op, out var body)) throw new EndOfStreamException("the machine's process is gone");
                if (op == EngineWire.MemoryEnd) break;
                if (op != EngineWire.Memory) throw new InvalidDataException("no memory");
                pieces.Add(new MachineSnapshot.PageRun(BinaryPrimitives.ReadUInt64LittleEndian(body), body[8..].ToArray()));
            }
            return Machine.Resume(Snapshot(pieces, null), config);
        }

        private static void Take(Machine machine, EnginePort port, uint op, ReadOnlySpan<byte> body)
        {
            switch (op)
            {
                case EngineWire.Run:
                    machine.RunAsync().ContinueWith(t => Ended(machine, port, t), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    break;
                case EngineWire.Snapshot: machine.EngineSnapshot(BinaryPrimitives.ReadUInt64LittleEndian(body)); break;
                case EngineWire.Trim: machine.EngineTrim(BinaryPrimitives.ReadUInt64LittleEndian(body)); break;
                case EngineWire.Stats: port.Send(EngineWire.Message(EngineWire.StatsReply, w => WriteStats(w, machine))); break;
                default: throw new InvalidDataException($"operation {op}");
            }
        }

        private static void Ended(Machine machine, EnginePort port, Task<MachineExit> run)
        {
            if (run.IsCompletedSuccessfully)
            {
                var exit = run.Result;
                port.Send(EngineWire.Message(EngineWire.Exit, w =>
                {
                    w.Write((int)exit.Kind);
                    w.Write(exit.Code);
                    w.Write(exit.Message is not null);
                    if (exit.Message is not null) w.Write(exit.Message);
                    WriteStats(w, machine);
                }));
            }
            else
            {
                var e = run.Exception?.InnerException;
                port.Send(EngineWire.Message(EngineWire.Fault, w => w.Write((e?.InnerException ?? e)?.Message ?? "stopped")));
            }
        }

        private static void WriteStats(BinaryWriter w, Machine machine)
        {
            EngineWire.Write(w, machine.JitStats);
            var f = machine.FreePageReporting ?? default;
            w.Write(f.Reports);
            w.Write(f.ReportedBytes);
            w.Write(f.DiscardedBytes);
        }

        /// <summary>
        /// Loads what the runtime would open files for later, when it no longer can: under the JIT the
        /// assemblies the engine's code names; in both the native libraries behind randomness and stderr.
        /// </summary>
        internal static void Preload()
        {
            Span<byte> one = stackalloc byte[1];
            System.Security.Cryptography.RandomNumberGenerator.Fill(one);
            Console.SetError(new StreamWriter(new ErrorStream()) { AutoFlush = true });
            _ = Affinity.Enabled;
            if (!UnderJit) return;
            LoadReferences();
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Only names are read; an assembly that trimming removed is not needed.")]
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "An import that trimming removed is not needed.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "An import that trimming removed is not needed.")]
        private static void LoadReferences()
        {
            // Theirs too: a reference may be a facade that forwards to the assembly with the type.
            var seen = new HashSet<string>();
            var next = new Stack<System.Reflection.Assembly>([typeof(Machine).Assembly, typeof(LinuxWasm2Cs.Kernel).Assembly, typeof(Wasm2Cs.Runtime.LinearMemory).Assembly]);
            while (next.TryPop(out var from))
                foreach (var name in from.GetReferencedAssemblies())
                {
                    if (!seen.Add(name.Name!)) continue;
                    try
                    {
                        next.Push(System.Reflection.Assembly.Load(name));
                    }
                    catch (Exception e) when (e is IOException or BadImageFormatException)
                    {
                    }
                }

            // The native libraries, by one import of each from each assembly: the runtime keeps what it found.
            using (var inflate = new System.IO.Compression.DeflateStream(new MemoryStream([3, 0]), System.IO.Compression.CompressionMode.Decompress)) inflate.ReadByte();
            foreach (var types in new[] { [typeof(Fd)], typeof(Wasm2Cs.Runtime.LinearMemory).Assembly.GetTypes() })
            {
                var found = new HashSet<string>();
                foreach (var m in types.SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)))
                {
                    if ((m.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) == 0) continue;
                    if (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<DllImportAttribute>(m) is not { Value: "libc" or "wasm2cs_guard" } import || !found.Add(import.Value)) continue;
                    try
                    {
                        Marshal.Prelink(m);
                    }
                    catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
                    {
                    }
                }
            }
        }

        [LibraryImport("libc")]
        private static partial void _exit(int code);
    }

    /// <summary>The engine's way out: whole messages to the machine's process, from any of the kernel's threads.</summary>
    internal sealed class EnginePort(int control, int disks)
    {
        private readonly object _lock = new(), _diskLock = new();
        private byte[] _message = new byte[EngineWire.HeaderBytes + EngineWire.MaxPacket];

        /// <summary>What the machine's process sends; null in a test that has none.</summary>
        public MessagePump? Pump { get; init; }

        /// <summary>Whether the guest has a network device.</summary>
        public bool HasNetwork { get; set; }

        public void Send(ReadOnlySpan<byte> message)
        {
            lock (_lock) Fd.Write(control, message);
        }

        public void Send(uint op, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b = default)
        {
            lock (_lock)
            {
                int length = EngineWire.HeaderBytes + a.Length + b.Length;
                if (_message.Length < length) _message = new byte[length];
                EngineWire.Header(_message, op, a.Length + b.Length);
                a.CopyTo(_message.AsSpan(EngineWire.HeaderBytes));
                b.CopyTo(_message.AsSpan(EngineWire.HeaderBytes + a.Length));
                Fd.Write(control, _message.AsSpan(0, length));
            }
        }

        /// <summary>One request to a disk, and its answer.</summary>
        public void Disk(uint op, int dev, long offset, Span<byte> read, ReadOnlySpan<byte> write)
        {
            Span<byte> head = stackalloc byte[EngineWire.DiskRequestBytes];
            head.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(head, op);
            BinaryPrimitives.WriteInt32LittleEndian(head[4..], dev);
            BinaryPrimitives.WriteInt64LittleEndian(head[8..], offset);
            BinaryPrimitives.WriteInt32LittleEndian(head[16..], op == EngineWire.DiskRead ? read.Length : write.Length);
            Span<byte> reply = stackalloc byte[EngineWire.DiskReplyBytes];
            lock (_diskLock)
            {
                if (!Fd.Write(disks, head) || !Fd.Write(disks, write) || !Fd.ReadExactly(disks, reply)) throw new IOException("the machine's process is gone");
                int errno = BinaryPrimitives.ReadInt32LittleEndian(reply), length = BinaryPrimitives.ReadInt32LittleEndian(reply[4..]);
                if (errno != 0) throw new IOException($"the disk's file: errno {errno}");
                if (length != read.Length || !Fd.ReadExactly(disks, read)) throw new IOException("a short read");
            }
        }
    }

    /// <summary>A disk whose file the machine's process has.</summary>
    internal sealed class DiskRelay(EnginePort port, int dev, long size, bool writable) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => writable;
        public override long Length => size;
        public override long Position { get; set; }

        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(Math.Min(buffer.Length, EngineWire.MaxDiskTransfer), Math.Max(0, size - Position));
            if (n > 0) port.Disk(EngineWire.DiskRead, dev, Position, buffer[..n], default);
            Position += n;
            return n;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                int n = Math.Min(buffer.Length, EngineWire.MaxDiskTransfer);
                port.Disk(EngineWire.DiskWrite, dev, Position, default, buffer[..n]);
                Position += n;
                buffer = buffer[n..];
            }
        }

        public override void Flush() => port.Disk(EngineWire.DiskFlush, dev, 0, default, default);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => size + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The engine's stderr. .NET's own console asks the system about a terminal when it first writes.</summary>
    internal sealed class ErrorStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(ReadOnlySpan<byte> buffer) => Fd.Write(2, buffer);
        public override void Write(byte[] buffer, int offset, int count) => Fd.Write(2, buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The guest's console, which the machine's process shows.</summary>
    internal sealed class ConsoleRelay(EnginePort port) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            for (; !buffer.IsEmpty; buffer = buffer[Math.Min(buffer.Length, EngineWire.MemoryPiece)..])
                port.Send(EngineWire.Console, buffer[..Math.Min(buffer.Length, EngineWire.MemoryPiece)]);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
