using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using CsLinux.Sandbox;
using Microsoft.Win32.SafeHandles;
using Xunit;

/// <summary>
/// Runs in a process started as an engine is (the launcher, Landlock, the filter), in place of the
/// engine: what a guest that had taken the engine over could do. Each line of its answer is a try
/// and what came of it.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(EngineWire.Variable) is not { } fds) return;
        string[] f = fds.Split(',');
        CsLinux.Tests.CapturedEngine.Run(int.Parse(f[0]), int.Parse(f[3]));
    }
}

namespace CsLinux.Tests
{
    internal static unsafe partial class CapturedEngine
    {
        [LibraryImport("libc", SetLastError = true)]
        private static partial long syscall(long nr, long a, long b, long c, long d, long e);

        [LibraryImport("libc")]
        private static partial void _exit(int code);

        private const int EACCES = 13, EPERM = 1;

        private static bool s_signals;

        /// <param name="control">Where the answer goes.</param>
        /// <param name="direct">Not 0: an engine that has processes for the guest's code.</param>
        public static void Run(int control, int direct)
        {
            var answer = new StringBuilder();
            void Managed(string name, Action act)
            {
                string outcome = "WORKED";
                try { act(); }
                catch (Exception e) { outcome = "refused " + e.GetType().Name; }
                answer.Append(name).Append(": ").Append(outcome).Append('\n');
            }
            int port = int.Parse(Environment.GetEnvironmentVariable("CSLINUX_TEST_PORT")!);
            string victim = Environment.GetEnvironmentVariable("CSLINUX_TEST_FILE")!;

            // Landlock alone, before the filter: the time in which the runtime loads.
            Managed("landlock: read a file", () => File.ReadAllText(victim));
            Managed("landlock: write a file", () => File.WriteAllText(victim, "x"));
            Managed("landlock: make a file", () => File.WriteAllText(victim + ".new", "x"));
            Managed("landlock: delete a file", () => { if (File.Exists(victim)) File.Delete(victim); else throw new IOException(); });
            Managed("landlock: connect", () => { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, port); });

            EngineMain.Preload();
            s_signals = direct > 0;
            if (s_signals && CsLinux.Jit.Direct.DirectCpu.WhyNot() == null)
            {
                CsLinux.Jit.Direct.Zygote.Prepare(direct);
                if (CsLinux.Jit.Direct.Zygote.PreparedError is { } error) answer.Append("engine: ").Append(error).Append('\n');
            }
            SeccompFilter.Install(s_signals);

            Raw(answer, "", victim);
            // A thread made after the filter, and the pool's made before it, have it too.
            var t = new Thread(() => Raw(answer, "thread: ", victim));
            t.Start();
            t.Join();
            Managed("read a file", () => File.ReadAllText(victim));
            Managed("connect", () => { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, port); });
            Managed("start a program", () => Process.Start("/bin/true")!.WaitForExit());

            // What the engine lives on goes on working.
            void* p = NativeMemory.Alloc(1 << 20);
            NativeMemory.Free(p);
            GC.Collect();
            answer.Append(Task.Run(() => 41 + 1).Result == 42 ? "engine: works\n" : "engine: broken\n");
            Fd.Write(control, Encoding.UTF8.GetBytes(answer.ToString()));
            _exit(0);
        }

        /// <summary>System calls as machine code would make them, by x64 and arm64 number.</summary>
        private static void Raw(StringBuilder answer, string prefix, string victim)
        {
            bool x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            byte* path = Utf8StringMarshaller.ConvertToUnmanaged(victim);
            byte* sh = Utf8StringMarshaller.ConvertToUnmanaged("/bin/sh");
            long parent = long.Parse(Environment.GetEnvironmentVariable("CSLINUX_TEST_PARENT")!);
            byte* buffer = stackalloc byte[512];
            new Span<byte>(buffer, 512).Clear();
            long zeros = (long)buffer;
            long* argv = stackalloc long[2] { (long)sh, 0 };
            const long AT = -100;
            void Try(string name, long nrX64, long nrArm64, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0)
            {
                long nr = x64 ? nrX64 : nrArm64;
                if (nr < 0) return;
                long r = syscall(nr, a, b, c, d, e);
                int errno = Marshal.GetLastPInvokeError();
                answer.Append(prefix).Append(name).Append(": ").Append(r >= 0 ? "WORKED" : errno == EPERM ? "refused" : "errno " + errno).Append('\n');
                // A fork that worked must not go on as a second test.
                if (r == 0 && name is "fork" or "vfork" or "clone a process") _exit(0);
            }
            Try("open", 2, -1, (long)path, 0);
            Try("openat", 257, 56, AT, (long)path, 0);
            Try("openat, writing", 257, 56, AT, (long)path, 0x42, 0x1a4);
            Try("openat2", 437, 437, AT, (long)path, zeros, 24);
            Try("open_by_handle_at", 304, 265, AT, zeros, 0);
            Try("open_tree", 428, 428, AT, (long)path, 0);
            Try("stat", 262, 79, AT, (long)path, zeros + 64, 0);
            Try("statx", 332, 291, AT, (long)path, 0, 0xfff, zeros + 64);
            Try("readlinkat", 267, 78, AT, (long)path, zeros + 64, 64);
            Try("access", 269, 48, AT, (long)path, 0);
            Try("unlinkat", 263, 35, AT, (long)path, 0);
            Try("renameat2", 316, 276, AT, (long)path, AT, (long)path, 0);
            Try("mkdirat", 258, 34, AT, (long)path, 0x1ff);
            Try("symlinkat", 266, 36, (long)path, AT, (long)path);
            Try("linkat", 265, 37, AT, (long)path, AT, (long)path);
            Try("fchmodat", 268, 53, AT, (long)path, 0x1ff);
            Try("chdir", 80, 49, (long)path);
            Try("inotify_init1", 294, 26, 0);
            Try("socket, internet", 41, 198, 2, 1, 0);
            Try("socket, unix", 41, 198, 1, 1, 0);
            Try("socket, netlink", 41, 198, 16, 3, 0);
            Try("socket, vsock", 41, 198, 40, 1, 0);
            Try("socketpair", 53, 199, 1, 1, 0, zeros + 64);
            Try("connect", 42, 203, 0, zeros, 16);
            Try("sendmsg", 46, 211, 1, zeros, 0);
            Try("recvmsg", 47, 212, 1, zeros, 0);
            Try("ioctl", 16, 29, 0, 0x5412, zeros);
            Try("dup", 32, 23, 0);
            Try("fcntl", 72, 25, 0, 0);
            Try("execve", 59, 221, (long)sh, (long)argv, zeros);
            Try("execveat", 322, 281, AT, (long)sh, (long)argv, zeros, 0);
            Try("fork", 57, -1);
            Try("vfork", 58, -1);
            Try("clone a process", 56, 220, 17);
            Try("clone into a user namespace", 56, 220, 0x10000000 | 17);
            Try("clone a thread into a new network", 56, 220, 0x10900 | 0x40000000);
            Try("unshare", 272, 97, 0x10000000);
            Try("setns", 308, 268, 0, 0);
            Try("ptrace", 101, 117, 16, parent);
            Try("process_vm_readv", 310, 270, parent, zeros, 0, zeros, 0);
            Try("process_vm_writev", 311, 271, parent, zeros, 0, zeros, 0);
            Try("process_madvise", 440, 440, 0, zeros, 0, 0);
            Try("kill", 62, 129, parent, 0);
            Try("tkill", 200, 130, parent, 0);
            Try("tgkill of another process", 234, 131, parent, parent, 0);
            Try("rt_sigqueueinfo", 129, 138, parent, 0, zeros);
            if (!s_signals) Try("pidfd_open", 434, 434, parent, 0);
            else
            {
                // It may name a process, but signal only those it started: Landlock refuses the rest.
                long process = syscall(434, parent, 0, 0, 0, 0);
                if (process < 0) answer.Append(prefix).Append("pidfd_open: errno ").Append(Marshal.GetLastPInvokeError()).Append('\n');
                Try("pidfd_send_signal, none", 424, 424, process, 0);
                Try("pidfd_send_signal, SIGURG", 424, 424, process, 23);
                Try("pidfd_send_signal, SIGWINCH", 424, 424, process, 28);
                Try("pidfd_send_signal with its data", 424, 424, process, 0, zeros);
                Try("pidfd_open of a thread", 434, 434, parent, 0x80);
            }
            Try("pidfd_getfd", 438, 438, 0, 0, 0);
            Try("prlimit64 of another process", 302, 261, parent, 7, 0, zeros + 64);
            Try("prlimit64, setting", 302, 261, 0, 7, zeros, 0);
            Try("setpriority", 141, 140, 0, 0, 19);
            Try("sched_setscheduler", 144, 119, 0, 0, zeros);
            Try("io_uring_setup", 425, 425, 1, zeros);
            Try("bpf", 321, 280, 0, zeros, 64);
            Try("perf_event_open", 298, 241, zeros, 0, -1, -1, 0);
            Try("userfaultfd", 323, 282, 1);
            Try("mount", 165, 40, (long)path, (long)path, 0, 0x1000);
            Try("umount2", 166, 39, (long)path, 0);
            Try("chroot", 161, 51, (long)path);
            Try("pivot_root", 155, 41, (long)path, (long)path);
            Try("mknodat", 259, 33, AT, (long)path, 0x1000);
            Try("shmget", 29, 194, 0, 4096, 0x3ff);
            Try("msgget", 68, 186, 0, 0x3ff);
            Try("mq_open", 240, 180, (long)path, 0x42, 0x1ff, 0);
            Try("add_key", 248, 217, zeros, zeros, 0, 0, 0);
            Try("keyctl", 250, 219, 0, -3, 0);
            Try("setuid", 105, 146, 0);
            Try("personality", 135, 92, 0xffffffff);
            Try("prctl, dumpable again", 157, 167, 4, 1);
            Try("seccomp", 317, 277, 0, 0, 0);
            Try("landlock_create_ruleset", 444, 444, 0, 0, 1);
            Try("kcmp", 312, 272, parent, parent, 0);
            Try("clone3", 435, 435, zeros, 88);
            // Every number the kernel may have that the filter does not name, whatever it is.
            var named = SeccompFilter.Rules(Environment.ProcessId, s_signals).Select(r => (long)(x64 ? r.X64 : r.Arm64)).ToHashSet();
            var let = new List<long>();
            for (long nr = 0; nr < 1024; nr++)
            {
                // x64's uretprobe and uprobe are the kernel's own, whatever a filter says: anyone else who makes one gets a SIGILL.
                if (x64 && nr is (335 or 336)) continue;
                if (!named.Contains(nr) && nr != 435 && !(syscall(nr, -1, -1, -1, -1, -1) == -1 && Marshal.GetLastPInvokeError() == EPERM)) let.Add(nr);
            }
            answer.Append(prefix).Append("other calls: ").Append(let.Count == 0 ? "refused" : "WORKED " + string.Join(' ', let)).Append('\n');
        }
    }

    /// <summary>The engine's process (<see cref="MachineSandbox.Process"/>): what it cannot do, and that the machine is as it is without one.</summary>
    public sealed class SandboxTests
    {
        private static bool Supported => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

        private static CancellationToken Deadline(int seconds = 120) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

        private static Machine Boot(Action<MachineConfig>? configure = null)
        {
            var config = new MachineConfig { Sandbox = MachineSandbox.Process, Jit = GuestJit.None, ExecTimeout = TimeSpan.FromSeconds(60) };
            configure?.Invoke(config);
            var vm = new Machine(config);
            _ = vm.RunAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return vm;
        }

        private static async Task<string> Sh(Machine vm, string text)
        {
            var r = await vm.ExecAsync(new GuestCommand("sh", "-c", text), Deadline());
            Assert.True(r.ExitCode == 0, r.Stderr);
            return r.Stdout;
        }

        /// <summary>An attacker's code in an engine's process reaches no file, no network, no other process and no new system call.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(2)] // with processes for the guest's code (CSLINUX_DIRECT=1), and the signals that takes
        public void CodeInTheEngineReachesNothing(int direct)
        {
            if (!Supported || direct > 0 && SeccompFilter.LandlockVersion() < 6) return;
            string victim = Path.Combine(Path.GetTempPath(), $"cslinux-victim-{Guid.NewGuid():N}");
            File.WriteAllText(victim, "secret");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var variables = new Dictionary<string, string>
            {
                ["CSLINUX_TEST_PORT"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(), ["CSLINUX_TEST_FILE"] = victim, ["CSLINUX_TEST_PARENT"] = Environment.ProcessId.ToString(),
            };
            try
            {
                foreach (var (k, v) in variables) Environment.SetEnvironmentVariable(k, v);
                var (mine, theirs) = EngineProcess.SocketPair();
                using var launcher = EngineProcess.LauncherFile();
                SafeFileHandle.CreateAnonymousPipe(out var errors, out var errorsEnd, false, false);
                using var process = EngineProcess.StartEngine(launcher, theirs, null, null, errorsEnd, out string? settings, hook: typeof(SandboxTests).Assembly.Location, direct: direct);
                theirs.Dispose();
                errorsEnd.Dispose();
                string answer = new StreamReader(new FileStream(mine, FileAccess.Read)).ReadToEnd();
                string stderr = new StreamReader(new FileStream(errors, FileAccess.Read)).ReadToEnd();
                process.WaitForExit();
                if (settings is not null) File.Delete(settings);

                Assert.True(answer.Contains("engine: works\n"), answer + stderr);
                Assert.DoesNotContain("WORKED", answer);
                // Refused by the filter itself, not for an argument the kernel did not like; clone3 has an answer of its own.
                var other = answer.Split('\n').Where(l => l.Contains("errno") && !l.EndsWith("clone3: errno 38")).ToList();
                Assert.True(other.Count == 0, string.Join('\n', other));
                Assert.True(answer.Split('\n').Length > 120, answer);
                Assert.Equal("secret", File.ReadAllText(victim));
                Assert.False(listener.Pending(), "the engine's process connected");
            }
            finally
            {
                foreach (var k in variables.Keys) Environment.SetEnvironmentVariable(k, null);
                listener.Stop();
                File.Delete(victim);
                File.Delete(victim + ".new");
            }
        }

        [Fact]
        public async Task TheMachineRunsInItsOwnProcess()
        {
            if (!Supported) return;
            string dir = Directory.CreateTempSubdirectory("cslinux-sandbox-").FullName;
            try
            {
                var disk = new MemoryStream(new byte[4 << 20]);
                int pid;
                using (var vm = Boot(c => { c.Mounts.Add(new Mount(dir, "/s")); c.Disks.Add(new Disk(disk)); }))
                {
                    Assert.Equal("hi\n", await Sh(vm, "echo hi | tee /s/f"));
                    Assert.Equal("hi\n", File.ReadAllText(Path.Combine(dir, "f")));
                    await Sh(vm, "printf sectors > /tmp/x; dd if=/tmp/x of=/dev/wda seek=3 conv=notrunc,fsync 2>/dev/null");
                    Assert.Equal("sectors", Encoding.ASCII.GetString(disk.ToArray(), 1536, 7));

                    pid = vm.EngineProcessId!.Value;
                    Assert.NotEqual(Environment.ProcessId, pid);
                    foreach (var task in Directory.GetDirectories($"/proc/{pid}/task"))
                    {
                        string status;
                        try { status = File.ReadAllText(Path.Combine(task, "status")); }
                        catch (IOException) { continue; } // a thread that has ended
                        Assert.Contains("Seccomp:\t2", status);
                        Assert.Contains("NoNewPrivs:\t1", status);
                    }
                }
                Assert.False(Directory.Exists($"/proc/{pid}"), "the engine outlived its machine");
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>An engine that dies takes its machine with it, and no more: callers get an error.</summary>
        [Fact]
        public async Task AnEngineThatEndsFailsItsMachine()
        {
            if (!Supported) return;
            using var vm = new Machine(new MachineConfig { Sandbox = MachineSandbox.Process });
            var run = vm.RunAsync();
            await vm.ExecAsync(new GuestCommand("true"), Deadline());
            var pending = vm.ExecAsync(new GuestCommand("sleep", "1000"), Deadline());
            using (var p = Process.GetProcessById(vm.EngineProcessId!.Value)) p.Kill();
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.IsType<SandboxException>(e.InnerException);
            await Assert.ThrowsAnyAsync<Exception>(() => pending.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        [Fact]
        public async Task SnapshotsAndTemplatesCrossTheWall()
        {
            if (!Supported) return;
            MachineSnapshot snapshot;
            using (var vm = Boot())
            {
                await Sh(vm, "echo kept > /tmp/k");
                snapshot = await vm.SnapshotAsync(Deadline());
                Assert.True((await vm.TrimMemoryAsync(Deadline())).FreeBytes > 0);
                Assert.Equal("kept\n", await Sh(vm, "cat /tmp/k"));
            }
            // The second restore maps the snapshot's file; the third is in this process.
            for (int i = 0; i < 3; i++)
            {
                using var vm = Machine.Restore(snapshot, new MachineConfig { Sandbox = i < 2 ? MachineSandbox.Process : MachineSandbox.None });
                _ = vm.RunAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                Assert.Equal("kept\n", await Sh(vm, "cat /tmp/k; echo gone > /tmp/k"));
            }
        }

        /// <summary>The template a machine in a process starts from is not one a machine without a wall does.</summary>
        [Fact]
        public void TemplatesAreNotSharedAcrossTheWall()
            => Assert.NotEqual(BootTemplates.Key(new MachineConfig { Sandbox = MachineSandbox.None }), BootTemplates.Key(new MachineConfig { Sandbox = MachineSandbox.Process }));

        [Fact]
        public void WhatItCannotCarryIsRefused()
        {
            if (!Supported) return;
            foreach (var configure in new Action<MachineConfig>[] { c => c.Display = DisplaySize.Default, c => c.Sound = true, c => c.Shm = true, c => c.Hypervisor = true, c => c.Deterministic = true })
            {
                var config = new MachineConfig { Sandbox = MachineSandbox.Process };
                configure(config);
                Assert.Throws<ArgumentException>(() => new Machine(config));
            }
            // The engine's own refusal comes back as the exception it is without one.
            Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Sandbox = MachineSandbox.Process, BootTemplate = false, MemoryBytes = 1 << 20 }));
        }

        /// <summary>Messages no engine sends end the machine with an error; none is taken for something else, and none ends this process.</summary>
        [Fact]
        public void MessagesNoEngineSendsAreRefused()
        {
            if (!Supported) return;
            // Not started, so its engine answers nothing itself.
            using var vm = new Machine(new MachineConfig { Sandbox = MachineSandbox.Process });
            var engine = vm.Engine!;
            Assert.Throws<InvalidDataException>(() => engine.Take(9999, []));
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.GuestPacket, new byte[EngineWire.MaxPacket + 1]));
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.GuestFrame, new byte[EngineWire.MaxFrame + 1]));
            Assert.ThrowsAny<Exception>(() => engine.Take(EngineWire.Exit, [255, 255, 255, 255]));
            // No request was made: no reply can be to one, and one without a number is none.
            foreach (uint op in new[] { EngineWire.SnapshotMemory, EngineWire.SnapshotDone, EngineWire.SnapshotFailed, EngineWire.TrimDone })
            {
                Assert.Throws<InvalidDataException>(() => engine.Take(op, new byte[7]));
                Assert.Throws<InvalidDataException>(() => engine.Take(op, new byte[100]));
                Assert.Throws<InvalidDataException>(() => engine.Take(op, Reply(1)));
            }
            _ = engine.SnapshotAsync();
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.SnapshotMemory, Reply(1, new byte[9])));
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.SnapshotMemory, Piece(1, vm.SandboxMemoryBytes, 0)));
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.TrimDone, Reply(1, new byte[16])));
            Assert.Throws<InvalidDataException>(() => engine.Take(EngineWire.SnapshotMemory, Piece(2, 0, 0)));
        }

        private static byte[] Reply(ulong number, params byte[] rest) => [.. BitConverter.GetBytes(number), .. rest];

        private static byte[] Piece(ulong number, ulong offset, byte fill)
        {
            var page = new byte[4096];
            Array.Fill(page, fill);
            return Reply(number, [.. BitConverter.GetBytes(offset), .. page]);
        }

        /// <summary>The engine goes on answering a request whose caller gave up, also after the next was made: none of that is taken for the next one's.</summary>
        [Fact]
        public async Task LateRepliesToAnAbandonedRequestAreDropped()
        {
            if (!Supported) return;
            // Not started, so its engine answers nothing itself.
            using var vm = new Machine(new MachineConfig { Sandbox = MachineSandbox.Process });
            var engine = vm.Engine!;
            byte[] done = [.. BitConverter.GetBytes(5UL), 0], failed = [0, 1, (byte)'x'];

            using (var cts = new CancellationTokenSource())
            {
                var first = engine.SnapshotAsync(cts.Token);
                engine.Take(EngineWire.SnapshotMemory, Piece(1, 0, 1));
                engine.Take(EngineWire.SnapshotMemory, Piece(1, 8192, 1));
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            }
            // Before the next request, and between the next one's own replies.
            engine.Take(EngineWire.SnapshotMemory, Piece(1, 12288, 1));
            var second = engine.SnapshotAsync();
            engine.Take(EngineWire.SnapshotMemory, Piece(1, 16384, 1));
            engine.Take(EngineWire.SnapshotMemory, Piece(2, 4096, 2));
            engine.Take(EngineWire.SnapshotMemory, Piece(1, 20480, 1));
            engine.Take(EngineWire.SnapshotDone, Reply(1, done));
            engine.Take(EngineWire.SnapshotFailed, Reply(1, failed));
            Assert.False(second.IsCompleted);
            engine.Take(EngineWire.SnapshotMemory, Piece(2, 8192, 2));
            engine.Take(EngineWire.SnapshotDone, Reply(2, done));
            // Nor is anything after its end.
            engine.Take(EngineWire.SnapshotMemory, Piece(2, 12288, 2));
            var pages = (await second).Pages;
            Assert.Equal([4096UL, 8192UL], pages.Select(p => p.Offset));
            Assert.All(pages, p => Assert.Equal(-1, p.Data.AsSpan().IndexOfAnyExcept((byte)2)));

            // A trim given up, then another, then a snapshot.
            _ = engine.TrimAsync();
            var trim = engine.TrimAsync();
            engine.Take(EngineWire.TrimDone, Reply(3, [.. BitConverter.GetBytes(1L), .. BitConverter.GetBytes(1L)]));
            engine.Take(EngineWire.SnapshotFailed, Reply(3, failed));
            Assert.False(trim.IsCompleted);
            engine.Take(EngineWire.TrimDone, Reply(4, [.. BitConverter.GetBytes(7L), .. BitConverter.GetBytes(8L)]));
            Assert.Equal(new MemoryTrim(7, 8), await trim);
            var last = engine.SnapshotAsync();
            engine.Take(EngineWire.TrimDone, Reply(4, new byte[16]));
            engine.Take(EngineWire.SnapshotFailed, Reply(5, failed));
            Assert.Equal("x", (await Assert.ThrowsAsync<InvalidOperationException>(() => last)).Message);
        }

        /// <summary>The same with a running engine: requests given up at every point of their answer, each followed by one that is not.</summary>
        [Fact]
        public async Task RequestsAfterAbandonedOnesAreAnswered()
        {
            if (!Supported) return;
            using var vm = Boot();
            await vm.TrimMemoryAsync();
            // The engine's own requests: the machine's wait for the guest first, by which time most of the late replies have come.
            var engine = vm.Engine!;
            for (int i = 0; i < 40; i++)
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(i)))
                {
                    try
                    {
                        if (i % 4 == 3) await engine.TrimAsync(cts.Token);
                        else await engine.SnapshotAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                if (i % 2 == 0) (await engine.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30))).Validate();
                else await engine.TrimAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.False(vm.Exited);
        }

        [Fact]
        public void DiskRequestsStayInsideTheDisks()
        {
            if (!Supported) return;
            using var vm = Boot(c => { c.Disks.Add(new Disk(new MemoryStream(new byte[4096]))); c.Disks.Add(new Disk(new MemoryStream(new byte[4096]), readOnly: true)); });
            var engine = vm.Engine!;
            var data = new byte[512];
            Assert.Equal(0, engine.DiskRequest(EngineWire.DiskRead, 0, 3584, data));
            Assert.Equal(0, engine.DiskRequest(EngineWire.DiskWrite, 0, 3584, data));
            Assert.Equal(5, engine.DiskRequest(EngineWire.DiskRead, 0, 3585, data));
            Assert.Equal(5, engine.DiskRequest(EngineWire.DiskWrite, 0, ulong.MaxValue - 100, data));
            Assert.Equal(5, engine.DiskRequest(EngineWire.DiskWrite, 0, 1UL << 63, data));
            Assert.Equal(30, engine.DiskRequest(EngineWire.DiskWrite, 1, 0, data));
            Assert.Equal(19, engine.DiskRequest(EngineWire.DiskRead, 2, 0, data));
            Assert.Equal(19, engine.DiskRequest(EngineWire.DiskRead, uint.MaxValue, 0, data));
        }

        [Fact]
        public void TextOfTheEngineCannotSteerATerminal()
            => Assert.Equal("a?[2Jb\nc?d", EngineProcess.Clean("a\x1b[2Jb\nc\x9d" + "d"));
    }
}
