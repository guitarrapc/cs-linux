using System.Globalization;
using CsLinux.Jit.Direct;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// The guest's code run in host processes (CSLINUX_DIRECT=1): what such a process can reach. These run
/// on arm64 Linux with the variable set (ci.yml, linux-arm64); elsewhere there is nothing to check.
/// </summary>
public class DirectCpuTests
{
    /// <summary>
    /// The CPUs of an engine's process take their zygotes at the same time: each gets one of its own,
    /// and none is left. (Two CPUs with one zygote shared its mailboxes: the guest's programs died at random.)
    /// </summary>
    [Fact]
    public void PreparedThingsAreTakenOnceEach()
    {
        const int Takers = 3;
        for (int round = 0; round < 10_000; round++)
        {
            var prepared = new Prepared<object>();
            for (int i = 0; i < Takers; i++) prepared.Add(new object());
            var taken = new object?[Takers];
            using var go = new Barrier(Takers);
            var threads = new Thread[Takers];
            for (int i = 0; i < Takers; i++)
            {
                int n = i;
                threads[i] = new Thread(() =>
                {
                    go.SignalAndWait();
                    taken[n] = prepared.Take();
                });
                threads[i].Start();
            }
            foreach (var t in threads) t.Join();
            Assert.DoesNotContain(null, taken);
            Assert.Equal(Takers, taken.Distinct().Count());
            Assert.Null(prepared.Take());
            Assert.Empty(prepared.All());
        }
    }

    // The stub's own addresses (stub.c).
    private const ulong Base = 0x5a5a_0000_0000, End = Base + 0x20_0000;

    private static Machine? Start(int cpus, GuestJit jit = GuestJit.None)
    {
        if (!new MachineConfig().DirectExecution || !OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64) return null;
        var config = new MachineConfig { Cpus = cpus, Jit = jit };
        config.Mounts.Add(new Mount(Path.Combine(AppContext.BaseDirectory, "Guest"), "/g", readOnly: true));
        var m = new Machine(config);
        Assert.NotNull(m.Direct);
        _ = m.RunAsync();
        return m;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AGuestProcessHasOnlyTheGuestsMemory(int cpus)
    {
        using var m = Start(cpus);
        if (m == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Assert.Equal("ok\n", (await m.ExecAsync(new GuestCommand("sh", "-c", "for n in 1 2; do (while :; do :; done) >/dev/null 2>&1 & done; sleep 0.5; echo ok"), cts.Token)).Stdout);

        int[] processes = [.. m.Directs.SelectMany(d => d.Processes)];
        Assert.True(processes.Length > 1, $"{processes.Length} processes");
        foreach (int pid in processes)
        {
            var files = Directory.GetFiles($"/proc/{pid}/fd").Select(f => $"{Path.GetFileName(f)} {new FileInfo(f).LinkTarget}").Order(StringComparer.Ordinal);
            Assert.Equal(["100 /memfd:cslinux-ram (deleted)", "101 /memfd:cslinux-attest (deleted)"], files);

            foreach (string line in File.ReadLines($"/proc/{pid}/maps"))
            {
                string[] f = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries), range = f[0].Split('-');
                ulong start = ulong.Parse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture), end = ulong.Parse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                string name = f.Length > 5 ? f[5].Trim() : "";
                if (start >= Base && end <= End) Assert.DoesNotContain("cslinux-ram", name);
                else Assert.True(name == "/memfd:cslinux-ram (deleted)", $"not the guest's memory: {line}");
            }

            // seccomp's filter is on (2), and there is no way to more rights.
            string[] status = File.ReadAllLines($"/proc/{pid}/status");
            Assert.Contains("Seccomp:\t2", status);
            Assert.Contains("NoNewPrivs:\t1", status);
        }
    }

    /// <summary>A small program ends on the block JIT, one that runs on goes to a process.</summary>
    [Fact]
    public async Task ANewProgramStartsOnTheJit()
    {
        using var m = Start(1, GuestJit.BasicBlock);
        if (m == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Assert.Equal("100\n", (await m.ExecAsync(new GuestCommand("sh", "-c", "i=0; while [ $i -lt 100 ]; do /bin/true; i=$((i+1)); done; echo $i"), cts.Token)).Stdout);
        var (runs, moved) = m.Direct!.JitUse;
        Assert.True(runs > 1000, $"{runs} runs on the JIT");
        Assert.True(moved < 50, $"{moved} address spaces moved");
        // Nor does a shell that mostly starts programs, however long it runs. The first ones may: their time is
        // that of cslinux's own code being compiled and theirs translated.
        int stayed = 0;
        for (int i = 0; i < 60 && stayed < 5; i++)
        {
            moved = m.Direct.JitUse.Moved;
            await m.ExecAsync(new GuestCommand("sh", "-c", "i=0; while [ $i -lt 100 ]; do /bin/true; i=$((i+1)); done"), cts.Token);
            stayed = m.Direct.JitUse.Moved == moved ? stayed + 1 : 0;
        }
        Assert.Equal(5, stayed);
        // Rewrites its own code, on the JIT and then in a process.
        Assert.Equal(string.Concat(Enumerable.Repeat("3e25cf3b340a2260\n", 3)), (await m.ExecAsync(new GuestCommand("sh", "-c", "/g/smc; /g/smc; /g/smc"), cts.Token)).Stdout);
        await m.ExecAsync(new GuestCommand("sh", "-c", "i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done"), cts.Token);
        Assert.True(m.Direct.JitUse.Moved > 0);
    }

    /// <summary>
    /// What is undefined is the processor's to say, on the JIT too: an instruction the emulators do not
    /// have and the processor has (Guest/undef.c) runs from the start, and one no processor has is a
    /// SIGILL each time.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheProcessorSaysWhatIsUndefined(int cpus)
    {
        using var m = Start(cpus, GuestJit.BasicBlock);
        if (m == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        string want = System.Runtime.Intrinsics.Arm.Rdm.IsSupported ? "undef 1 1 1\n" : "undef 1 2 3\n";
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", "for i in 1 2 3 4 5 6 7 8; do /g/undef; done"), cts.Token);
        Assert.Equal(string.Concat(Enumerable.Repeat(want, 8)), r.Stdout);
    }

    /// <summary>
    /// Several CPUs, new programs on the JIT and older ones in processes: Guest/smp.c rewrites code that
    /// another CPU runs, Guest/smc.c its own, among programs that start and end.
    /// </summary>
    [Fact]
    public async Task CodeChangedInAProcessIsSeenByTheJits()
    {
        using var m = Start(4, GuestJit.BasicBlock);
        if (m == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", """
            (while :; do /bin/true; done) & a=$!
            (while :; do echo x | cat >/dev/null; done) & b=$!
            for i in 1 2 3 4 5 6 7 8; do /g/smp; /g/smc & /g/smc; wait $!; done | sort | uniq -c | sed 's/^ *//'
            kill $a $b
            """), cts.Token);
        Assert.Equal("8 200000 200000 0 0\n16 3e25cf3b340a2260\n", r.Stdout);
        Assert.True(m.Directs.Sum(d => d.JitUse.Runs) > 1000);
        Assert.True(m.Directs.Sum(d => d.JitUse.Moved) > 8);
    }

    /// <summary>An address space that goes back and forth, on four CPUs: never on the JIT and in a process at once.</summary>
    [Fact]
    public void AnAddressSpaceRunsInOneWayAtATime()
    {
        var time = new JitTime(1);
        int onJit = 0, inProcess = 0, wrong = 0, moves = 0;
        var cpus = Enumerable.Range(0, 4).Select(n => new Thread(() =>
        {
            var random = new Random(n);
            for (int i = 0; i < 100_000; i++)
            {
                if (time.EnterJit())
                {
                    Interlocked.Increment(ref onJit);
                    if (Volatile.Read(ref inProcess) != 0) Interlocked.Increment(ref wrong);
                    if (random.Next(4) == 0) Volatile.Write(ref time.Left, 0);
                    Interlocked.Decrement(ref onJit);
                    time.LeaveJit();
                }
                else if (time.EnterProcess(() => false))
                {
                    Interlocked.Increment(ref inProcess);
                    if (Volatile.Read(ref onJit) != 0) Interlocked.Increment(ref wrong);
                    Interlocked.Decrement(ref inProcess);
                    if (random.Next(4) == 0 && time.ToJit(1)) Interlocked.Increment(ref moves);
                    time.LeaveProcess();
                }
            }
        })).ToArray();
        foreach (var t in cpus) t.Start();
        foreach (var t in cpus) t.Join();
        Assert.Equal(0, wrong);
        Assert.True(moves > 100, $"{moves} times back to the JIT");
    }

    /// <summary>Guest/directattack.c: jumps to each of the stub's system calls with registers of its choice.</summary>
    [Theory]
    [InlineData(1, GuestJit.None)]
    [InlineData(1, GuestJit.BasicBlock)]
    [InlineData(2, GuestJit.None)]
    [InlineData(2, GuestJit.BasicBlock)]
    public async Task AGuestCannotUseTheStubsSystemCalls(int cpus, GuestJit jit)
    {
        using var m = Start(cpus, jit);
        if (m == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        // It reads the stub's own pages to find the calls, so it must be in a process by then and not on the
        // block JIT, where a new program starts and, with every core of the host busy (other tests' machines),
        // may stay: it runs an undefined instruction first, which moves it for good. The guest's page tables
        // do not have the stub's pages, so a read that kwemu runs (it runs the last instructions of a slice)
        // is a SIGSEGV, as it should be. The program then ends before its first try; once it has begun, it only jumps.
        var r = await m.ExecAsync(new GuestCommand("/g/directattack"), cts.Token);
        for (int again = 0; again < 10 && r.ExitCode != 0 && !r.Stdout.Contains("tries", StringComparison.Ordinal) && !r.Stdout.Contains("lived", StringComparison.Ordinal); again++)
            r = await m.ExecAsync(new GuestCommand("/g/directattack"), cts.Token);
        Assert.True(r.ExitCode == 0 && r.Stdout.Contains(" lived 0\n", StringComparison.Ordinal), $"{r.ExitCode}: {r.Stdout}{r.Stderr}");
        // It did find the calls and tried them, and the machine goes on.
        Assert.Matches(@"^calls [1-9][0-9]*\ntries [1-9][0-9]{2,} lived 0\n$", r.Stdout);
        Assert.Equal("Linux\n", (await m.ExecAsync(new GuestCommand("uname"), cts.Token)).Stdout);
    }

    /// <summary>With the engine in a process of its own too (docs/sandbox.md): its processes are behind the same wall, and end with it.</summary>
    [Theory]
    [InlineData(1, GuestJit.None)]
    [InlineData(4, GuestJit.BasicBlock)]
    public async Task AnEnginesProcessRunsTheGuestInProcesses(int cpus, GuestJit jit)
    {
        if (!new MachineConfig().DirectExecution || DirectCpu.WhyNot() != null || Sandbox.EngineProcess.WhyNot() != null || Sandbox.SeccompFilter.LandlockVersion() < 6) return;
        var config = new MachineConfig { Cpus = cpus, Jit = jit, Sandbox = MachineSandbox.Process };
        config.Mounts.Add(new Mount(Path.Combine(AppContext.BaseDirectory, "Guest"), "/g", readOnly: true));
        int[] zygotes, guests;
        using (var m = new Machine(config))
        {
            _ = m.RunAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            Assert.Equal("ok\n", (await m.ExecAsync(new GuestCommand("sh", "-c", "for n in 1 2; do (while :; do :; done) >/dev/null 2>&1 & done; sleep 2; echo ok"), cts.Token)).Stdout);
            zygotes = Children(m.EngineProcessId!.Value);
            Assert.Equal(cpus, zygotes.Length);
            guests = [.. zygotes.SelectMany(Children)];
            Assert.NotEmpty(guests);
            foreach (int pid in guests)
            {
                string[] status = File.ReadAllLines($"/proc/{pid}/status");
                Assert.Contains("Seccomp:\t2", status);
                Assert.Contains("NoNewPrivs:\t1", status);
            }
            // The user's other processes cannot look into the guest's memory (root can).
            if (!Environment.IsPrivilegedProcess)
                foreach (int pid in zygotes.Concat(guests)) Assert.ThrowsAny<UnauthorizedAccessException>(() => File.ReadAllText($"/proc/{pid}/maps"));

            var r = await m.ExecAsync(new GuestCommand("sh", "-c", "for i in 1 2 3; do /g/smp; /g/smc; done | sort | uniq -c | sed 's/^ *//'"), cts.Token);
            if (cpus > 1) Assert.Equal("3 200000 200000 0 0\n3 3e25cf3b340a2260\n", r.Stdout);
            Assert.True((await m.TrimMemoryAsync(cts.Token)).FreeBytes > 0);
            Assert.Equal("Linux\n", (await m.ExecAsync(new GuestCommand("uname"), cts.Token)).Stdout);
        }
        for (int i = 0; i < 100 && zygotes.Concat(guests).Any(p => Directory.Exists($"/proc/{p}")); i++) await Task.Delay(100);
        Assert.DoesNotContain(zygotes.Concat(guests), p => Directory.Exists($"/proc/{p}"));
    }

    /// <summary>
    /// An engine that a guest has taken over, against a process as it starts: whoever stops it at a signal has
    /// its registers, which are in memory the engine writes. It must have its system call rules by then.
    /// </summary>
    [Fact]
    public unsafe void AProcessIsStoppedOnlyUnderItsRules()
    {
        if (!new MachineConfig().DirectExecution || DirectCpu.WhyNot() != null) return;
        var zygote = Zygote.Take(-1);
        byte* mail = (byte*)mmap(null, DirectCpu.MailSize, 3, 1, zygote.Mail, 0), attests = (byte*)mmap(null, DirectCpu.AttestSize, 1, 1, zygote.Attest, 0);
        Assert.True(mail != (byte*)-1 && attests != (byte*)-1);
        // The stub's rt_sigreturn: mov x8, #139; svc #0; udf #0.
        using var elf = new MemoryStream();
        typeof(DirectCpu).Assembly.GetManifestResourceStream("CsLinux.direct-stub")!.CopyTo(elf);
        int at = elf.ToArray().AsSpan().IndexOf(stackalloc byte[] { 0x68, 0x11, 0x80, 0xd2, 0x01, 0, 0, 0xd4, 0, 0, 0, 0 });
        Assert.True(at > 0);

        static void Until(Func<bool> done)
        {
            var end = System.Diagnostics.Stopwatch.StartNew();
            while (!done()) Assert.True(end.Elapsed < TimeSpan.FromSeconds(20), "the process does not answer");
        }
        var stops = new Dictionary<string, int>();
        try
        {
            Until(() => Volatile.Read(ref *(int*)(mail + DirectCpu.MailTurn)) == 1);
            for (int slot = 1; slot < DirectCpu.Slots; slot++)
            {
                byte* m = mail + slot * DirectCpu.SlotSize;
                int* attest = (int*)(attests + slot * DirectCpu.AttestStride), number = (int*)(m + DirectCpu.ListNumber);
                *number = 1;
                *(int*)(m + DirectCpu.ListAttest) = slot * DirectCpu.AttestStride;
                *(int*)(mail + DirectCpu.MailSig) = slot;
                Volatile.Write(ref *(int*)(mail + DirectCpu.MailTurn), 0);
                syscall(98 /* futex */, (nint)(mail + DirectCpu.MailTurn), 1, 1, 0);
                Until(() => Volatile.Read(ref *(int*)(mail + DirectCpu.MailTurn)) == 1);
                int process = (int)syscall(434 /* pidfd_open */, *(int*)(mail + DirectCpu.MailPid), 0, 0, 0);
                Assert.True(process >= 0);
                Until(() =>
                {
                    syscall(424 /* pidfd_send_signal */, process, 23 /* SIGURG */, 0, 0);
                    return Volatile.Read(ref *attest) == 1;
                });

                // It goes on at its own SVC, with another call: getppid.
                int first = *(int*)(m + DirectCpu.MailSig);
                byte* frame = m + (*(ulong*)(m + DirectCpu.MailFrame) - DirectCpu.StubMail);
                *(ulong*)(frame + DirectCpu.UcX + 8 * 8) = 173;
                *(ulong*)(frame + DirectCpu.UcPc) = DirectCpu.StubBase + (ulong)at + 4;
                int then;
                do
                {
                    int next = ++*number;
                    syscall(98, (nint)number, 1, 1, 0);
                    Until(() => Volatile.Read(ref *attest) == next);
                    then = *(int*)(m + DirectCpu.MailSig);
                }
                while (then == 23); // a signal sent before the first stop
                string stop = $"{first}, then {then}";
                stops[stop] = stops.GetValueOrDefault(stop) + 1;
                syscall(424, process, 9, 0, 0);
                close(process);
            }
        }
        finally
        {
            zygote.Kill();
        }
        // SIGSYS: refused. SIGILL would be the instruction after the call.
        Assert.True(stops.Keys.All(s => s.EndsWith("then 31", StringComparison.Ordinal)), string.Join("; ", stops));
    }

    [System.Runtime.InteropServices.DllImport("libc")] private static extern unsafe void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern int close(int fd);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern nint syscall(nint n, nint a, nint b, nint c, nint d);

    private static int[] Children(int pid) => [.. Directory.GetDirectories($"/proc/{pid}/task").SelectMany(t =>
    {
        try { return File.ReadAllText(t + "/children").Split(' ', StringSplitOptions.RemoveEmptyEntries); }
        catch (IOException) { return []; } // a thread that has ended
    }).Select(int.Parse)];
}
