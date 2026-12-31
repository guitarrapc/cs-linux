using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LinuxWasm2Cs;
using KernelModule = LinuxWasm2Cs.Kernel;

namespace CsLinux;

/// <summary>
/// Everything the kernel module imports: the subset of WASI preview 1 it uses (console, clocks,
/// the initramfs as a file, idle waits) and unkernel's own interface (task switches and devices).
/// </summary>
internal sealed unsafe partial class Host(Machine machine, MachineConfig config) : KernelModule.IUnkernel, KernelModule.IWasiSnapshotPreview1
{
    private const int ErrnoSuccess = 0, ErrnoAgain = 6, ErrnoBadf = 8, ErrnoInval = 28, ErrnoNoent = 44, ErrnoNotdir = 54, ErrnoRofs = 69;
    private const int ClockRealtime = 0, ClockThreadCpuTime = 3;
    private const int EventClock = 0, EventFdRead = 1, EventFdWrite = 2;
    private const int FdStdin = 0, FdStdout = 1, FdStderr = 2, FdPreopen = 3;
    private const int ExitPanic = 253;
    private const int PanicTextLimit = 4096;
    internal const int Enodev = -19, Eio = -5, Erofs = -30, Eopnotsupp = -95, Ebusy = -16;

    /// <summary>
    /// Free page reporting as nwtgck/kakuji tunes it: blocks of 64 pages (256 KiB) reported half a
    /// second after they come free (Linux's defaults: pageblocks of 4 MiB here, 2 s). First, so that
    /// the config's own command line can set them otherwise.
    /// </summary>
    internal const string FreePageReportingArgs = "page_reporting.page_reporting_order=6 page_reporting.page_reporting_delay_ms=500 ";

    private readonly byte[][] _args =
    [
        "vmlinux\0"u8.ToArray(),
        Encoding.UTF8.GetBytes((config.FreePageReporting ? FreePageReportingArgs : "") + (config.Cmdline ?? KernelBundle.Cmdline) + (config.RandomizeAddresses ? " kw.aslr=1" : "") + (config.Wayland ? " kw.wayland=1" : "") + "\0"),
    ];
    // Read when the kernel opens it at boot: a machine resumed from a snapshot never does, and the bundle's is decompressed on first use (6 ms).
    private byte[] Initrd => config.Initrd ?? KernelBundle.Initrd;
    private readonly Dictionary<int, OpenFile> _files = [];
    private readonly List<byte> _panicText = [];

    private sealed class OpenFile(byte[] data)
    {
        public readonly byte[] Data = data;
        public int Pos;
    }

    private byte* Mem => machine.Memory.Base;

    private Span<byte> Bytes(uint addr, int n)
    {
        machine.Memory.Check(addr, (ulong)n);
        return new Span<byte>(Mem + addr, n);
    }

    private Span<byte> Bytes(ulong addr, ulong n)
    {
        machine.Memory.Check(addr, n);
        return new Span<byte>(Mem + addr, checked((int)n));
    }

    private void CheckExited()
    {
        if (machine.Exited) throw StackDropped.Instance;
    }

    private ulong ClockNs(int id) =>
        id != ClockRealtime ? machine.MonotonicNs
        : machine.Det is { } det ? det.Realtime(machine.MonotonicNs)
        : (ulong)(DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100;

    // ------------------------------------------------------------------ WASI

    public int args_sizes_get(KernelModule m, int argc, int size)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)argc, 4), (uint)_args.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)size, 4), (uint)_args.Sum(a => a.Length));
        return ErrnoSuccess;
    }

    public int args_get(KernelModule m, int argv, int buf)
    {
        uint p = (uint)buf;
        for (int i = 0; i < _args.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)argv + 4 * (uint)i, 4), p);
            _args[i].CopyTo(Bytes(p, _args[i].Length));
            p += (uint)_args[i].Length;
        }
        return ErrnoSuccess;
    }

    public int clock_time_get(KernelModule m, int id, long precision, int result)
    {
        machine.Tasks.Use?.LimitKernelCode();
        return ClockTimeGet(id, result);
    }

    internal int ClockTimeGet(int id, int result)
    {
        CheckExited();
        if ((uint)id > ClockThreadCpuTime) return ErrnoInval;
        // A deterministic guest's time moves only when it reads it, and host interrupts wait for its idle.
        var det = machine.Det;
        det?.Read();
        BinaryPrimitives.WriteUInt64LittleEndian(Bytes((uint)result, 8), ClockNs(id));
        if (id != ClockRealtime && det == null) machine.DeliverIrqs();
        return ErrnoSuccess;
    }

    public int random_get(KernelModule m, int buf, int len)
    {
        if (machine.Det is { } det) det.Fill(Bytes((uint)buf, len));
        else RandomNumberGenerator.Fill(Bytes((uint)buf, len));
        return ErrnoSuccess;
    }

    private Span<byte> Iovec(int iovs, int i)
    {
        var b = Bytes((uint)iovs + 8 * (uint)i, 8);
        uint p = BinaryPrimitives.ReadUInt32LittleEndian(b);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        return Bytes(p, (int)n);
    }

    public int fd_write(KernelModule m, int fd, int iovs, int n, int nwritten)
    {
        if (fd != FdStdout && fd != FdStderr) return ErrnoBadf;
        // Every CPU of the SMP kernel writes its console output here.
        lock (_writeLock) return Write(fd, iovs, n, nwritten);
    }

    private readonly object _writeLock = new();

    private int Write(int fd, int iovs, int n, int nwritten)
    {
        int total = 0;
        for (int i = 0; i < n; i++)
        {
            var buf = Iovec(iovs, i);
            if (buf.Length == 0) continue;
            if (fd == FdStdout)
            {
                config.Console?.Write(buf);
            }
            else
            {
                // stderr carries the text of a kernel panic, kept for the exit's message.
                lock (_panicText)
                {
                    _panicText.AddRange(buf);
                    if (_panicText.Count > PanicTextLimit) _panicText.RemoveRange(0, _panicText.Count - PanicTextLimit);
                }
            }
            total += buf.Length;
        }
        if (fd == FdStdout) config.Console?.Flush();
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)nwritten, 4), (uint)total);
        return ErrnoSuccess;
    }

    public int fd_read(KernelModule m, int fd, int iovs, int n, int nread)
    {
        int total = 0;
        if (fd == FdStdin)
        {
            for (int i = 0; i < n; i++)
            {
                var buf = Iovec(iovs, i);
                int got = machine.ReadInput(buf);
                total += got;
                if (got < buf.Length) break;
            }
            if (total == 0 && n != 0) return ErrnoAgain;
        }
        else
        {
            if (!_files.TryGetValue(fd, out var f)) return ErrnoBadf;
            for (int i = 0; i < n; i++)
            {
                var buf = Iovec(iovs, i);
                int got = Math.Min(buf.Length, f.Data.Length - f.Pos);
                f.Data.AsSpan(f.Pos, got).CopyTo(buf);
                f.Pos += got;
                total += got;
                if (got < buf.Length) break;
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)nread, 4), (uint)total);
        return ErrnoSuccess;
    }

    public int fd_close(KernelModule m, int fd) => _files.Remove(fd) ? ErrnoSuccess : ErrnoBadf;

    public int fd_filestat_get(KernelModule m, int fd, int buf)
    {
        byte filetype;
        ulong size = 0;
        switch (fd)
        {
            case FdStdin or FdStdout or FdStderr: filetype = 2; break;
            case FdPreopen: filetype = 3; break;
            default:
                if (!_files.TryGetValue(fd, out var f)) return ErrnoBadf;
                filetype = 4;
                size = (ulong)f.Data.Length;
                break;
        }
        var stat = Bytes((uint)buf, 64);
        stat.Clear();
        stat[16] = filetype;
        BinaryPrimitives.WriteUInt64LittleEndian(stat[24..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(stat[32..], size);
        return ErrnoSuccess;
    }

    public int fd_prestat_get(KernelModule m, int fd, int buf)
    {
        if (fd != FdPreopen) return ErrnoBadf;
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)buf, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)buf + 4, 4), 1);
        return ErrnoSuccess;
    }

    /// <summary>The preopened directory holds one file, "initrd": the initramfs.</summary>
    public int path_open(KernelModule m, int dirfd, int dirflags, int path, int pathLen, int oflags, long rightsBase, long rightsInheriting, int fdflags, int opened)
    {
        if (dirfd != FdPreopen)
            return dirfd is FdStdin or FdStdout or FdStderr || _files.ContainsKey(dirfd) ? ErrnoNotdir : ErrnoBadf;
        if ((oflags & (1 | 8)) != 0) return ErrnoRofs;
        var name = Bytes((uint)path, pathLen);
        while (name.Length > 0)
        {
            if (name[0] == '/') name = name[1..];
            else if (name.Length >= 2 && name[0] == '.' && name[1] == '/') name = name[2..];
            else break;
        }
        if (!name.SequenceEqual("initrd"u8)) return ErrnoNoent;
        if ((oflags & 2) != 0) return ErrnoNotdir;
        int fd = FdPreopen + 1;
        while (_files.ContainsKey(fd)) fd++;
        _files[fd] = new OpenFile(Initrd);
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)opened, 4), (uint)fd);
        return ErrnoSuccess;
    }

    private readonly record struct Subscription(ulong Userdata, byte Tag, ulong Deadline, int Clock, int Fd);

    public int poll_oneoff(KernelModule m, int input, int output, int nsubs, int nevents)
    {
        CheckExited();
        if (nsubs == 0) return ErrnoInval;
        int token = machine.IdleToken();
        var subs = new Subscription[nsubs];
        for (int i = 0; i < nsubs; i++)
        {
            var b = Bytes((uint)input + 48 * (uint)i, 48);
            ulong userdata = BinaryPrimitives.ReadUInt64LittleEndian(b);
            byte tag = b[8];
            if (tag == EventClock)
            {
                int clock = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
                ulong timeout = BinaryPrimitives.ReadUInt64LittleEndian(b[24..]);
                bool abs = (BinaryPrimitives.ReadUInt16LittleEndian(b[40..]) & 1) != 0;
                subs[i] = new Subscription(userdata, tag, abs ? timeout : ClockNs(clock) + timeout, clock, 0);
            }
            else
            {
                subs[i] = new Subscription(userdata, tag, 0, 0, (int)BinaryPrimitives.ReadUInt32LittleEndian(b[16..]));
            }
        }
        if (WriteReady(subs, output, nevents) > 0) return ErrnoSuccess;

        // Nothing is ready: the kernel is idle until the earliest clock or a wake (input, a stop).
        long waitNs = -1;
        foreach (var s in subs)
        {
            if (s.Tag != EventClock) continue;
            ulong now = ClockNs(s.Clock);
            long left = s.Deadline > now ? (long)Math.Min(s.Deadline - now, (ulong)long.MaxValue) : 0;
            if (waitNs < 0 || left < waitNs) waitNs = left;
        }
        if (machine.Det != null)
        {
            // Virtual time: this idle takes the host's events, or reaches the earliest timer at once.
            try
            {
                machine.DeterministicIdle(token, waitNs);
            }
            catch (OperationCanceledException)
            {
                throw StackDropped.Instance;
            }
            CheckExited();
            WriteReady(subs, output, nevents);
            return ErrnoSuccess;
        }
        try
        {
            machine.IdleWait(token, waitNs);
        }
        catch (OperationCanceledException)
        {
            throw StackDropped.Instance;
        }
        CheckExited();
        machine.DeliverIrqs();
        WriteReady(subs, output, nevents);
        return ErrnoSuccess;
    }

    private int WriteReady(Subscription[] subs, int output, int nevents)
    {
        int count = 0;
        foreach (var s in subs)
        {
            ushort errno = 0;
            ulong nbytes = 0;
            if (s.Tag == EventClock)
            {
                if (ClockNs(s.Clock) < s.Deadline) continue;
            }
            else if (s.Tag == EventFdRead && s.Fd == FdStdin)
            {
                int queued = machine.InputQueued;
                if (queued == 0) continue;
                nbytes = (ulong)queued;
            }
            else if (s.Tag == EventFdRead && _files.TryGetValue(s.Fd, out var f))
            {
                nbytes = (ulong)(f.Data.Length - f.Pos);
            }
            else if (s.Tag == EventFdWrite && (s.Fd is FdStdout or FdStderr || _files.ContainsKey(s.Fd)))
            {
            }
            else
            {
                errno = ErrnoBadf;
            }
            var b = Bytes((uint)output + 32 * (uint)count, 32);
            b.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(b, s.Userdata);
            BinaryPrimitives.WriteUInt16LittleEndian(b[8..], errno);
            b[10] = s.Tag;
            BinaryPrimitives.WriteUInt64LittleEndian(b[16..], nbytes);
            count++;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(Bytes((uint)nevents, 4), (uint)count);
        return count;
    }

    public int sched_yield(KernelModule m)
    {
        CheckExited();
        if (machine.DetSmp is { } smp) smp.Slice();
        else Thread.Yield();
        if (machine.Det == null) machine.DeliverIrqs();
        return ErrnoSuccess;
    }

    public void proc_exit(KernelModule m, int code)
    {
        if (code == ExitPanic)
        {
            string text;
            lock (_panicText) text = Encoding.UTF8.GetString([.. _panicText]);
            machine.Exit(new MachineExit(ExitKind.Panic, code, text));
        }
        else
        {
            machine.Exit(new MachineExit(ExitKind.Halt, code));
        }
        throw StackDropped.Instance;
    }

    // ------------------------------------------------------------------ unkernel: CPU and tasks

    public long wasm_switch_to(KernelModule m, long prev, long next, int isNew, int prevDead) =>
        machine.Tasks.SwitchTo(machine.RetFromFork, prev, next, isNew != 0, prevDead != 0);

    /// <summary>No snapshot is ever requested.</summary>
    public int wasm_snapshot_point(KernelModule m, int result, long blocker, long freeMap, long freeBits) => machine.SnapshotPoint(result, blocker, freeMap, freeBits);

    public void wasm_dump_stacktrace(KernelModule m, long buf, long max)
    {
        if (max > 0) Bytes((ulong)buf, 1)[0] = 0;
    }

    /// <summary>The guest CPU's JIT: see <see cref="Jit.JitHost"/>.</summary>
    public int kw_host_jit_caps(KernelModule m) => machine.Jit.Caps();

    public void kw_host_jit_free(KernelModule m, int slot) => machine.Jit.Free(slot);

    public int kw_host_jit_compile(KernelModule m, long ptr, long n, int slot, int flags) => machine.Jit.Compile(ptr, n, slot);

    public int wasm_driver_console_size(KernelModule m) => 0;

    private static T Absent<T>(string name) =>
        throw new InvalidOperationException($"the kernel called {name} of a device the host does not provide");
}
