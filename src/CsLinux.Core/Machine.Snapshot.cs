using System.Runtime.InteropServices;
using KernelModule = LinuxWasm2Cs.Kernel;

namespace CsLinux;

public sealed partial class Machine
{
    /// <summary>The kernel's interrupt lines that ask for a snapshot: bring every task to rest, and write back and drop the file cache first.</summary>
    private const int IrqSnapshot = 8, IrqDropCaches = 11;

    internal const ulong KernelImageBytes = KernelImagePages * PageSize;

    /// <summary>The bytes of the image of the kernel a machine of that many CPUs runs.</summary>
    internal static ulong KernelImageBytesFor(int cpus) => (cpus > 1 ? SmpKernelImagePages : KernelImagePages) * PageSize;

    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private TaskCompletionSource<MachineSnapshot>? _snapshotRequest;
    private readonly MachineSnapshot? _restoredFrom;
    private ulong _clockOffsetNs;

    /// <summary>
    /// Saves the machine and lets it run on. The guest is paused for the copy, a few milliseconds;
    /// a program may see one system call that cannot be restarted (epoll_wait, a socket call with a
    /// timeout) fail with EINTR. The snapshot holds the memory the guest uses, not the machine's
    /// whole size, and not the guest's cache of disk files, which it drops for it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The machine is not running, or the guest has <see cref="GuestShm"/> exports.</exception>
    /// <exception cref="SnapshotBlockedException">A task of the guest could not be paused within two seconds; try again.</exception>
    public async Task<MachineSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("the machine is not running: call RunAsync first");
        // The host's page lists of kwshm exports are not part of a snapshot: a restored kernel would hold exports the host cannot read.
        if (_shm?.HasExports == true) throw new InvalidOperationException("the guest has shared-memory exports (MachineConfig.Shm): close them before a snapshot");
        var image = MachineSnapshot.ImageIdentity.Of(_config.Image);
        // The kernel takes a snapshot request only once it has booted: the session service answering says that it has.
        (await DialVsockAsync(GuestProcess.Port, cancellationToken).ConfigureAwait(false)).Reset();
        await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await _snapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = await LocalSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return new MachineSnapshot(snap.Kernel, snap.MemoryBytes, snap.Pages, snap.MonotonicNs, snap.Vsock, snap.Network, image,
                [.. _mounts.Select(m => m.Mount.GuestPath)], [.. _programs.Values.Select(p => p.Path)], _guestEndInstalled, snap.Cpus, snap.Balloon);
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    /// <summary>The kernel's part of a snapshot, by this process's kernel or by the engine's process.</summary>
    private async Task<MachineSnapshot> LocalSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_engine != null) return await _engine.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var request = new TaskCompletionSource<MachineSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _snapshotRequest, request);
        RaiseIrqs((1 << IrqSnapshot) | (1 << IrqDropCaches));
        try
        {
            var done = await Task.WhenAny(request.Task, _exit.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (done != request.Task) throw Stopped();
            return await request.Task.ConfigureAwait(false);
        }
        finally
        {
            // A request the kernel did not take is withdrawn: its cycle still ends at a snapshot point, which is answered that nothing waits.
            Interlocked.CompareExchange(ref _snapshotRequest, null, request);
        }
    }

    /// <summary>
    /// The kernel's end of a snapshot cycle (wasm_snapshot_point). With result 0 every task is at
    /// rest and nothing of their state is on a stack, so the memory, copied now, is the whole
    /// kernel. Otherwise the cycle failed, and blocker names the task that did not come to rest.
    /// freeMap has one bit per guest page for the first freeBits pages: a set bit is a page the
    /// kernel has free, whose content nothing reads.
    /// </summary>
    internal unsafe int SnapshotPoint(int result, long blocker, long freeMap, long freeBits)
    {
        var request = Interlocked.Exchange(ref _snapshotRequest, null);
        if (request is null)
        {
            var trim = Interlocked.Exchange(ref _trimRequest, null);
            return trim is null ? Host.Ebusy : TrimPoint(trim, result, freeMap, freeBits);
        }
        ulong size = _memory.Size;
        if (result != 0)
        {
            string task = (ulong)blocker < size ? Marshal.PtrToStringUTF8((nint)(_memory.Base + blocker)) ?? "?" : "?";
            if (task.Length > 64) task = task[..64];
            request.TrySetException(new SnapshotBlockedException($"a task of the guest did not come to rest for the snapshot (errno {-result}, task {task})"));
            return 0;
        }
        ulong bits = (ulong)freeBits;
        if (bits > 0 && ((ulong)freeMap >= size || (bits + 7) / 8 > size - (ulong)freeMap))
        {
            request.TrySetException(new InvalidOperationException("the snapshot's map of free pages lies outside the guest's memory"));
            return 0;
        }
        byte* free = _memory.Base + freeMap;
        var runs = new List<MachineSnapshot.PageRun>();
        ulong pages = size / MachineSnapshot.GuestPageSize, first = 0, count = 0;
        void Flush()
        {
            if (count == 0) return;
            var data = new byte[count * MachineSnapshot.GuestPageSize];
            new ReadOnlySpan<byte>(_memory.Base + first * MachineSnapshot.GuestPageSize, data.Length).CopyTo(data);
            runs.Add(new MachineSnapshot.PageRun(first * MachineSnapshot.GuestPageSize, data));
            count = 0;
        }
        for (ulong page = 0; page < pages; page++)
        {
            bool held = !(page < bits && (free[page / 8] & (1 << (int)(page % 8))) != 0)
                && new ReadOnlySpan<byte>(_memory.Base + page * MachineSnapshot.GuestPageSize, MachineSnapshot.GuestPageSize).IndexOfAnyExcept((byte)0) >= 0;
            if (!held)
            {
                Flush();
                continue;
            }
            if (count == 0) first = page;
            count++;
        }
        Flush();
        var (ready, cid, maxPacket, nextPort) = _vsock.Announced();
        request.TrySetResult(new MachineSnapshot(Port is null ? MachineSnapshot.KernelDigestFor(Cpus) : "", size, runs, MonotonicNs,
            new MachineSnapshot.VsockState(ready, cid, maxPacket, nextPort), HasNetwork, null, [], [], false, Cpus, SaveBalloon()));
        return 0;
    }

    /// <summary>
    /// A machine that continues a snapshot. The config is the new machine's own, with these ties to
    /// the saved one: its <see cref="MachineConfig.Image"/> must be the image the saved machine
    /// booted (null for the base system); its memory is the snapshot's (MemoryBytes is not used);
    /// and its network may allow something only if the saved machine had a network (the kernel
    /// cannot gain the device later; one saved with a network keeps its interface, and reaches
    /// nothing when the config allows nothing). Mounts and host programs are free: the saved
    /// machine's are taken away and the config's put in place. Call <see cref="RunAsync"/> to
    /// continue it. Its wall clock is the host's, and its monotonic clock goes on from the snapshot.
    /// It has the saved machine's <see cref="MachineSnapshot.Cpus"/>: a config left at one CPU is
    /// given them (the config is not changed), and one that names another count is refused (each CPU's tasks resume on it).
    /// </summary>
    public static Machine Restore(MachineSnapshot snapshot, MachineConfig? config = null)
    {
        snapshot.Validate();
        config ??= new MachineConfig();
        if (config.Cpus != 1 && config.Cpus != snapshot.Cpus)
            throw new ArgumentException($"the snapshot's machine had {snapshot.Cpus} CPUs, the config has {config.Cpus}");
        var image = MachineSnapshot.ImageIdentity.Of(config.Image);
        if (snapshot.Image is null && image is not null) throw new ArgumentException("the snapshot's machine booted the base system, the config has an image");
        if (snapshot.Image is not null && image is null) throw new ArgumentException("the snapshot's machine booted an image, the config has none");
        if (snapshot.Image is not null && snapshot.Image != image) throw new ArgumentException("the config's image is not the one the snapshot's machine booted");
        if (config.Network.Enabled && !snapshot.Network) throw new ArgumentException("the snapshot's machine had no network, so the restored one cannot be given one");
        return new Machine(config, snapshot);
    }

    /// <summary>
    /// Puts a snapshot's memory and host state in place of the new instance's. The UP kernel's
    /// instance was made without its data segments (<c>InstanceInit.Resume</c>), so its memory is
    /// still the fresh reservation's zeros; the SMP kernel's CPU 0 initialised its image, which is
    /// cleared first. Under direct execution both have a new file's zeros (<c>DirectCpu.TakeMemory</c>).
    /// </summary>
    private unsafe void ApplySnapshot(MachineSnapshot s)
    {
        if (s.Cpus > 1 && _direct == null) new Span<byte>(_memory.Base, checked((int)KernelImageBytesFor(s.Cpus))).Clear();
        if (s.Stored is { } stored) LoadStored(stored);
        else if (s.SharedImage() is { } image) LoadStored(image);
        else foreach (var run in s.Pages) run.Data.CopyTo(new Span<byte>(_memory.Base + run.Offset, run.Data.Length));
        // Interrupts raised for the saved kernel are gone with their host.
        *(int*)(_memory.Base + _irqWord) = 0;
        _vsock.ContinuePorts(s.Vsock.NextPort);
        if (s.Vsock.Ready) _vsock.GuestReady(s.Vsock.GuestCid, s.Vsock.MaxPacket);
        _clockOffsetNs = s.MonotonicNs;
        RestoreBalloon(s);
    }

    /// <summary>
    /// Puts a boot template's memory (or a snapshot's shared image) in place: on Linux and macOS its file is mapped privately over
    /// the memory (pages are read from it as the guest first touches them, and copied as it first
    /// writes them; a page given back to the host reads the template's again, which only free pages
    /// are), elsewhere, and where the memory is a file itself (direct execution), its runs are read into the memory.
    /// </summary>
    private unsafe void LoadStored(MachineSnapshot.StoredMemory stored)
    {
        // The snapshot's own handle: the file may be gone from its directory since it was read.
        var file = stored.Handle;
        bool map = _direct == null && BootTemplates.MapFiles && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());
        long at = stored.DataStart;
        foreach (var (offset, length) in stored.Runs)
        {
            if (offset > _memory.Size || length > _memory.Size - offset) throw new InvalidDataException("the template's memory is larger than the machine's");
            if (map)
            {
                const int PROT_READ = 1, PROT_WRITE = 2, MAP_PRIVATE = 0x02, MAP_FIXED = 0x10;
                byte* want = _memory.Base + offset;
                if (Mmap(want, (nuint)length, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_FIXED, (int)file.DangerousGetHandle(), (nint)at) == want)
                {
                    at += (long)length;
                    continue;
                }
                // A file system that cannot map: read it, as elsewhere.
                map = false;
            }
            if (_direct != null && _direct.Load((int)file.DangerousGetHandle(), at, offset, length))
            {
                at += (long)length;
                continue;
            }
            for (ulong done = 0; done < length;)
            {
                int n = RandomAccess.Read(file, new Span<byte>(_memory.Base + offset + done, (int)Math.Min(length - done, 1 << 30)), at + (long)done);
                if (n <= 0) throw new InvalidDataException("the template is cut short");
                done += (ulong)n;
            }
            at += (long)length;
        }
    }

    [DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
    private static extern unsafe void* Mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);

    /// <summary>On a restored machine: takes away the saved machine's mounts and program files, which the config's replace.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task UndoSavedAsync(MachineSnapshot s)
    {
        // The saved machine's mounts lost their file server with it: they are detached, the last
        // mounted first, before the config's are mounted, maybe at the same paths.
        for (int i = s.Mounts.Count - 1; i >= 0; i--)
        {
            string path = s.Mounts[i];
            try
            {
                await RunFileCommandAsync($"unmount the saved machine's {path}",
                    new GuestCommand("umount", "-l", ImageRootPrefix + path) { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, _done.Token).ConfigureAwait(false);
            }
            catch (IOException e) when (e is GuestCommandException || e.InnerException is GuestCommandException)
            {
                // The guest's own doing: it had unmounted the path, or keeps it busy in a way a
                // detach cannot undo. What is left there is a mount without a server, whose files
                // give errors; the config's mounts go on top of it.
            }
        }
        // A saved machine's program the config does not have is taken away, unless the guest has
        // put something else at its path since.
        foreach (var old in s.Programs.Where(p => !_programs.Values.Any(q => q.Path == p)))
        {
            try
            {
                await RunFileCommandAsync($"remove the saved program {old}",
                    new GuestCommand("sh", "-c", "cmp -s \"$1\" - && rm -f \"$1\"", "sh", ImageRootPrefix + old) { User = "root", Dir = "/", Scope = GuestScope.System },
                    new MemoryStream(Wire.ProgramFile(old)), null, _done.Token).ConfigureAwait(false);
            }
            catch (IOException e) when (e is GuestCommandException || e.InnerException is GuestCommandException)
            {
                // Another file is there now, or none: the guest's own.
            }
        }
    }

    private static void Entry(KernelModule k, bool resume)
    {
        if (resume) k.kw_resume();
        else k._start();
    }
}
