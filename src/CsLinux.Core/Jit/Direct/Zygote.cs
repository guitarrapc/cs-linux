using System.Runtime.InteropServices;

namespace CsLinux.Jit.Direct;

/// <summary>
/// Things made ahead, each of which is taken once, the first made first. The CPUs after the first
/// take their zygotes on threads of their own, maybe at the same time: two that took the same one
/// would share its mailboxes.
/// </summary>
internal sealed class Prepared<T> where T : class
{
    private readonly Queue<T> _queue = new();

    public void Add(T item)
    {
        lock (_queue) _queue.Enqueue(item);
    }

    /// <summary>The next one, which no other caller gets; null when all are taken.</summary>
    public T? Take()
    {
        lock (_queue) return _queue.TryDequeue(out var item) ? item : null;
    }

    /// <summary>Those not taken yet.</summary>
    public T[] All()
    {
        lock (_queue) return [.. _queue];
    }

    public void Clear()
    {
        lock (_queue) _queue.Clear();
    }
}

/// <summary>
/// The process (stub.c) that forks those that run the guest's code for one <see cref="DirectCpu"/>, and the
/// files it shares with it: the guest's memory, the mailboxes and the attest words.
/// </summary>
/// <remarks>
/// An engine's process (<see cref="MachineSandbox.Process"/>) may start no program once it is locked. Its
/// zygotes are started before that, one for each CPU (<see cref="Prepare"/>), under the same Landlock
/// rules as itself. After it, the engine only writes to mailboxes and sends signals, which Landlock keeps
/// among these processes.
/// </remarks>
internal sealed unsafe class Zygote
{
    public readonly int Ram, Mail, Attest;

    private readonly bool _locked;
    private readonly ManualResetEventSlim _started = new();
    private readonly Lock _lock = new();
    private Exception? _error;
    /// <summary>Its pidfd, until it has ended; or -1.</summary>
    private int _process = -1;

    private static readonly Prepared<Zygote> s_prepared = new();

    /// <summary>Whether this is an engine's process, whose zygotes were started before it was locked (or could not be: <see cref="PreparedError"/>).</summary>
    public static bool Prepared { get; private set; }
    public static string? PreparedError { get; private set; }

    /// <summary>In an engine's process, before the system call filter: starts the zygotes of a machine with <paramref name="cpus"/> CPUs.</summary>
    public static void Prepare(int cpus)
    {
        Prepared = true;
        PreparedError = DirectCpu.WhyNot()?.ToString();
        // Without these rules (Linux 6.12, as WhyNot asks for) the signals could reach the user's other processes.
        if (PreparedError == null && Sandbox.SeccompFilter.LandlockVersion() < 6) PreparedError = "with the engine in a process of its own it needs Landlock's rules for signals";
        if (PreparedError != null) return;
        try
        {
            int ram = -1;
            for (int i = 0; i < cpus; i++)
            {
                var z = new Zygote(ram, locked: true);
                ram = z.Ram;
                s_prepared.Add(z);
            }
            foreach (var z in s_prepared.All()) z.Started();
        }
        catch (InvalidOperationException e)
        {
            PreparedError = e.Message;
            // None may still be starting when the filter comes.
            foreach (var z in s_prepared.All())
            {
                z._started.Wait();
                z.Kill();
            }
            s_prepared.Clear();
        }
    }

    /// <summary>One that has started. <paramref name="ram"/>: the file of the guest's memory, or -1 for the machine's first CPU, which makes it.</summary>
    public static Zygote Take(int ram)
    {
        if (Prepared) return s_prepared.Take() ?? throw new InvalidOperationException("no stub was started for this CPU");
        var z = new Zygote(ram, locked: false);
        z.Started();
        return z;
    }

    private Zygote(int ram, bool locked)
    {
        _locked = locked;
        // Not close-on-exec: the zygote takes them.
        Ram = ram >= 0 ? ram : memfd_create("cslinux-ram", 0);
        Mail = memfd_create("cslinux-mail", 0);
        Attest = memfd_create("cslinux-attest", 0);
        if (Ram < 0 || Mail < 0 || Attest < 0 || ftruncate(Mail, DirectCpu.MailSize) != 0 || ftruncate(Attest, DirectCpu.AttestSize) != 0) throw new InvalidOperationException(Failed("memfd"));
        // It is killed when the thread that started it ends (PR_SET_PDEATHSIG): this one waits for it.
        new Thread(Run, 1 << 20) { IsBackground = true, Name = "direct-zygote" }.Start();
    }

    private void Started()
    {
        _started.Wait();
        if (_error is { } error) throw new InvalidOperationException($"cannot start the stub ({error.Message})", error);
    }

    public void Kill()
    {
        lock (_lock)
            if (_process >= 0) syscall(424 /* pidfd_send_signal */, _process, 9, 0, 0);
    }

    private static string Failed(string what) => $"{what}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}";

    /// <summary>Starts it and waits for its end, on a thread that does not hold the machine.</summary>
    private void Run()
    {
        int exe = -1, pid = 0;
        try
        {
            using var elf = typeof(Zygote).Assembly.GetManifestResourceStream("CsLinux.direct-stub") ?? throw new InvalidOperationException("no stub in this build");
            byte[] bytes = new byte[elf.Length];
            elf.ReadExactly(bytes);
            exe = memfd_create("cslinux-guest", 0);
            fixed (byte* p = bytes)
                if (exe < 0 || write(exe, p, (nuint)bytes.Length) != bytes.Length || fchmod(exe, 0x1ed) != 0) throw new InvalidOperationException(Failed("memfd"));
            // Not System.Diagnostics.Process: it asks for the state of every child as one ends, which a
            // locked process may not, and takes the answer for a fault of its own.
            string path = $"/proc/self/fd/{exe}";
            nint[] args = [.. new[] { path, $"{Ram}", $"{Mail}", $"{Attest}", _locked ? "1" : "0", $"{Environment.ProcessId}" }.Select(Marshal.StringToCoTaskMemUTF8), 0];
            nint none = 0;
            int error;
            fixed (nint* a = args) error = posix_spawn(&pid, (byte*)a[0], null, null, a, &none);
            foreach (nint a in args) Marshal.FreeCoTaskMem(a);
            if (error != 0) throw new InvalidOperationException(Marshal.GetPInvokeErrorMessage(error));
            _process = (int)syscall(434 /* pidfd_open */, pid, 0, 0, 0);
            if (_process < 0) throw new InvalidOperationException(Failed("pidfd_open"));
        }
        catch (Exception e)
        {
            _error = e;
        }
        finally
        {
            if (exe >= 0) close(exe);
            _started.Set();
        }
        if (_process < 0) return; // it ends with this thread
        var end = new PollFd { Fd = _process, Events = 1 };
        while (poll(&end, 1, -1) < 0 && Marshal.GetLastPInvokeError() == 4 /* EINTR */) { }
        lock (_lock)
        {
            close(_process);
            _process = -1;
        }
        // (Refused in a locked process, which has no other children and ends soon.)
        while (waitpid(pid, null, 0) < 0 && Marshal.GetLastPInvokeError() == 4) { }
    }

    private struct PollFd
    {
        public int Fd;
        public short Events, Happened;
    }

    [DllImport("libc", SetLastError = true)] private static extern int memfd_create([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int ftruncate(int fd, nint length);
    [DllImport("libc", SetLastError = true)] private static extern int fchmod(int fd, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte* p, nuint length);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* fds, nuint n, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, int* status, int options);
    [DllImport("libc")] private static extern int posix_spawn(int* pid, byte* path, void* actions, void* attributes, nint* args, nint* environment);
    [DllImport("libc", SetLastError = true)] private static extern nint syscall(nint n, nint a, nint b, nint c, nint d);
}
