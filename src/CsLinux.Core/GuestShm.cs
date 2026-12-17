using System.Buffers.Binary;
using System.Text;

namespace CsLinux;

/// <summary>An export of a guest shmem file, as the kernel last described it.</summary>
/// <param name="Id">The export's id (reused once the export is gone).</param>
/// <param name="Size">Bytes exported.</param>
/// <param name="Writable">The host may write (a writable guest fd not sealed against writes, or a file the host opened).</param>
/// <param name="Guest">Made by a guest program (<c>KWSHM_IOC_EXPORT</c> on <c>/dev/kwshm</c>) rather than by the host.</param>
/// <param name="Generation">Counts the page lists the kernel announced for the export (1 at first).</param>
public readonly record struct ShmInfo(int Id, long Size, bool Writable, bool Guest, int Generation);

/// <summary>A shm request failed in the guest; <see cref="Errno"/> is the Linux errno.</summary>
public sealed class ShmException(int errno, string message) : IOException(message)
{
    /// <summary>The Linux errno (2: ENOENT, 5: EIO, 22: EINVAL, ...).</summary>
    public int Errno { get; } = errno;
}

/// <summary>
/// Zero-copy access to the guest's shmem files (memfds, files in <c>/dev/shm</c>): the host side of
/// unkernel's kwshm (<c>drivers/misc/kwshm.c</c>; upstream js/core/shm.ts). The machine has it when
/// <see cref="MachineConfig.Shm"/> is set; see <see cref="Machine.Shm"/>.
/// </summary>
/// <remarks>
/// The kernel runs in the direct map, so a shmem file's pages already lie in the guest's memory;
/// kwshm pins them and tells the host which they are. An export comes from the host by name
/// (<see cref="OpenAsync"/>, <see cref="CreateAsync"/>: requests the kernel answers) or from a guest
/// program, which exports an fd through <c>/dev/kwshm</c> and sends the id to the host however it
/// likes (Wayland's relay sends it over vsock). <see cref="Read"/> and <see cref="Write"/> copy
/// straight from and to the pages. The kernel withdraws an export only after the host let go of it,
/// so a read never touches pages the guest reused; it may see a file's stale pages after a
/// truncation, which <see cref="IsStaleAsync"/> tells and <see cref="RefreshAsync"/> fixes.
/// Snapshots do not keep exports: <see cref="Machine.SnapshotAsync"/> refuses while one is live.
/// </remarks>
public sealed class GuestShm
{
    /// <summary>kwshm's page size.</summary>
    public const int PageSize = 4096;

    internal const int Irq = 7;

    /// <summary>sizeof(struct kwshm_req): op, tag, id, flags (u32), size (u64), name[NAME_MAX + 1].</summary>
    private const int ReqSize = 280, NameMax = 255;
    private const int OpOpen = 1, OpCreate = 2, OpRefresh = 3, OpCheck = 4, OpClose = 5;
    private const int RefreshForce = 1;
    private const uint FlagWritable = 1, FlagGuest = 2;
    private const int Eio = 5, Einval = 22;

    private sealed class Export(ShmInfo info, long[] runOffset, ulong[] runAddress, long[] runLength)
    {
        public readonly ShmInfo Info = info;
        public readonly long[] RunOffset = runOffset;
        public readonly ulong[] RunAddress = runAddress;
        public readonly long[] RunLength = runLength;
    }

    private readonly record struct Request(int Op, uint Tag, int Id, uint Flags, ulong Size, byte[]? Name);

    private readonly Machine _machine;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, Export> _exports = [];
    private readonly Queue<Request> _requests = new();
    private readonly Dictionary<uint, TaskCompletionSource<int>> _pending = [];
    private uint _nextTag;
    private bool _ready, _stopped;

    internal GuestShm(Machine machine) => _machine = machine;

    /// <summary>The kernel registered the device (<c>/dev/kwshm</c>); requests made before then wait for it.</summary>
    public bool Ready => Volatile.Read(ref _ready);

    /// <summary>The exports the host knows of now.</summary>
    public IReadOnlyList<ShmInfo> Exports
    {
        get
        {
            lock (_lock) return [.. _exports.Values.Select(e => e.Info)];
        }
    }

    /// <summary>The export <paramref name="id"/> (a guest program's, or one the host opened), or null when there is none.</summary>
    public ShmInfo? Info(int id)
    {
        lock (_lock) return _exports.TryGetValue(id, out var e) ? e.Info : null;
    }

    /// <summary>An export's page list arrived (a new export, or a refresh), on the kernel's thread: return at once.</summary>
    public event Action<ShmInfo>? Attached;

    /// <summary>An export is gone, on the kernel's thread: return at once.</summary>
    public event Action<int>? Detached;

    // ------------------------------------------------------------------ the host's API

    /// <summary>Opens the file <c>/dev/shm/</c><paramref name="name"/> that a guest program made, read-write.</summary>
    public async Task<ShmInfo> OpenAsync(string name, CancellationToken cancellationToken = default)
    {
        int id = await Call(OpOpen, 0, 0, 0, EncodeName(name), $"open {name}", cancellationToken).ConfigureAwait(false);
        return Info(id) ?? throw new ShmException(Eio, $"open {name}: the export vanished");
    }

    /// <summary>Creates (or truncates) <c>/dev/shm/</c><paramref name="name"/> with <paramref name="size"/> bytes and opens it.</summary>
    public async Task<ShmInfo> CreateAsync(string name, long size, int mode = 0x180 /* 0600 */, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        int id = await Call(OpCreate, 0, (uint)mode, (ulong)size, EncodeName(name), $"create {name}", cancellationToken).ConfigureAwait(false);
        return Info(id) ?? throw new ShmException(Eio, $"create {name}: the export vanished");
    }

    /// <summary>Takes the file's current pages; true when the page list changed (always with <paramref name="force"/>).</summary>
    public async Task<bool> RefreshAsync(int id, bool force = false, CancellationToken cancellationToken = default) =>
        await Call(OpRefresh, id, force ? RefreshForce : 0u, 0, null, $"refresh {id}", cancellationToken).ConfigureAwait(false) != 0;

    /// <summary>Whether the export's pages are no longer the file's (it was truncated or grew since its page list).</summary>
    public async Task<bool> IsStaleAsync(int id, CancellationToken cancellationToken = default) =>
        await Call(OpCheck, id, 0, 0, null, $"check {id}", cancellationToken).ConfigureAwait(false) != 0;

    /// <summary>Closes an export the host opened or created (a guest program's export ends in the guest).</summary>
    public async Task CloseAsync(int id, CancellationToken cancellationToken = default) =>
        await Call(OpClose, id, 0, 0, null, $"close {id}", cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Copies the export's bytes from <paramref name="offset"/> into <paramref name="destination"/>,
    /// straight from the guest's pages; returns how many there were (fewer at the export's end).
    /// </summary>
    /// <exception cref="ShmException">The export is gone (ENOENT).</exception>
    public int Read(int id, long offset, Span<byte> destination)
    {
        lock (_lock)
        {
            var e = Find(id);
            int n = Clamp(e, offset, destination.Length);
            Copy(e, offset, destination[..n], toGuest: false);
            return n;
        }
    }

    /// <summary>Copies <paramref name="source"/> into the export at <paramref name="offset"/>; returns how many bytes fitted.</summary>
    /// <exception cref="ShmException">The export is gone (ENOENT) or the host may not write it (EACCES).</exception>
    public unsafe int Write(int id, long offset, ReadOnlySpan<byte> source)
    {
        lock (_lock)
        {
            var e = Find(id);
            if (!e.Info.Writable) throw new ShmException(13, $"shm {id}: not writable");
            int n = Clamp(e, offset, source.Length);
            fixed (byte* p = source) Copy(e, offset, new Span<byte>(p, n), toGuest: true);
            return n;
        }
    }

    private Export Find(int id) =>
        _exports.TryGetValue(id, out var e) ? e : throw new ShmException(2, $"shm {id}: no such export");

    private static int Clamp(Export e, long offset, int length)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        return offset >= e.Info.Size ? 0 : (int)Math.Min(length, e.Info.Size - offset);
    }

    private unsafe void Copy(Export e, long offset, Span<byte> buffer, bool toGuest)
    {
        // Runs are sorted by offset: find the first that holds the offset, then walk.
        int i = Array.BinarySearch(e.RunOffset, offset);
        if (i < 0) i = ~i - 1;
        byte* mem = _machine.Memory.Base;
        int done = 0;
        while (done < buffer.Length)
        {
            long into = offset + done - e.RunOffset[i];
            int n = (int)Math.Min(buffer.Length - done, e.RunLength[i] - into);
            var guest = new Span<byte>(mem + e.RunAddress[i] + (ulong)into, n);
            if (toGuest) buffer.Slice(done, n).CopyTo(guest);
            else guest.CopyTo(buffer.Slice(done, n));
            done += n;
            i++;
        }
    }

    private static byte[] EncodeName(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length is 0 or > NameMax || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new ArgumentException($"not a single path component: {name}", nameof(name));
        return bytes;
    }

    private async Task<int> Call(int op, int id, uint flags, ulong size, byte[]? name, string what, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint tag;
        lock (_lock)
        {
            if (_stopped) throw new InvalidOperationException("the machine has stopped");
            tag = ++_nextTag;
            _pending[tag] = done;
            _requests.Enqueue(new Request(op, tag, id, flags, size, name));
        }
        if (Ready) _machine.RaiseIrqs(1 << Irq);
        using (cancellationToken.Register(() =>
        {
            lock (_lock) _pending.Remove(tag);
            done.TrySetCanceled(cancellationToken);
        }))
        {
            int result = await done.Task.ConfigureAwait(false);
            if (result < 0) throw new ShmException(-result, $"{what}: errno {-result}");
            return result;
        }
    }

    internal void Stop()
    {
        List<TaskCompletionSource<int>> waiting;
        lock (_lock)
        {
            _stopped = true;
            waiting = [.. _pending.Values];
            _pending.Clear();
            _requests.Clear();
            _exports.Clear();
        }
        foreach (var t in waiting) t.TrySetException(new InvalidOperationException("the machine has stopped"));
    }

    internal bool HasExports
    {
        get
        {
            lock (_lock) return _exports.Count > 0;
        }
    }

    // ------------------------------------------------------------------ the kernel's side (on its thread)

    internal int Init(uint reqSize)
    {
        if (reqSize != ReqSize) return -Einval;
        bool queued;
        lock (_lock)
        {
            _ready = true;
            queued = _requests.Count > 0;
        }
        if (queued) _machine.RaiseIrqs(1 << Irq);
        return 0;
    }

    internal unsafe uint TakeRequest(ulong buf, uint max)
    {
        Request r;
        lock (_lock)
        {
            if (max < ReqSize || !_requests.TryDequeue(out r)) return 0;
        }
        if (!InGuest(buf, ReqSize))
        {
            Answer(r.Tag, -Eio);
            return 0;
        }
        var o = new Span<byte>(_machine.Memory.Base + buf, ReqSize);
        o.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(o, (uint)r.Op);
        BinaryPrimitives.WriteUInt32LittleEndian(o[4..], r.Tag);
        BinaryPrimitives.WriteUInt32LittleEndian(o[8..], (uint)r.Id);
        BinaryPrimitives.WriteUInt32LittleEndian(o[12..], r.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(o[16..], r.Size);
        r.Name?.CopyTo(o[24..]);
        return ReqSize;
    }

    internal void Answer(uint tag, int result)
    {
        TaskCompletionSource<int>? t;
        lock (_lock)
        {
            if (!_pending.Remove(tag, out t)) return;
        }
        t.TrySetResult(result);
    }

    internal unsafe void Attach(uint id, uint flags, uint gen, ulong size, ulong pages, uint npages)
    {
        // The page list is copied now: the kernel frees it when the import returns. A list that
        // does not describe the size in whole pages of the guest's memory is dropped (reads of the
        // export then fail): the host never trusts an address it did not check.
        Export? e = null;
        ulong need = (size + PageSize - 1) / PageSize;
        if (npages == need && size <= int.MaxValue * (ulong)PageSize && InGuest(pages, (ulong)npages * 4))
        {
            var list = new ReadOnlySpan<uint>(_machine.Memory.Base + pages, (int)npages);
            var offs = new List<long>();
            var addrs = new List<ulong>();
            var lens = new List<long>();
            bool ok = true;
            for (int i = 0; i < list.Length && ok; i++)
            {
                ulong a = list[i];
                long off = (long)i * PageSize;
                long len = (long)Math.Min(PageSize, size - (ulong)off);
                ok = a % PageSize == 0 && InGuest(a, PageSize);
                if (!ok) break;
                int last = addrs.Count - 1;
                if (last >= 0 && addrs[last] + (ulong)lens[last] == a && lens[last] % PageSize == 0) lens[last] += len;
                else
                {
                    offs.Add(off);
                    addrs.Add(a);
                    lens.Add(len);
                }
            }
            if (ok)
            {
                var info = new ShmInfo((int)id, (long)size, (flags & FlagWritable) != 0, (flags & FlagGuest) != 0, (int)gen);
                e = new Export(info, [.. offs], [.. addrs], [.. lens]);
            }
        }
        lock (_lock)
        {
            if (e == null) _exports.Remove((int)id);
            else _exports[(int)id] = e;
        }
        if (e != null) Attached?.Invoke(e.Info);
        else Detached?.Invoke((int)id);
    }

    internal void Detach(uint id)
    {
        // Taking the lock waits for a read or write in progress: the kernel unpins after this returns.
        bool had;
        lock (_lock) had = _exports.Remove((int)id);
        if (had) Detached?.Invoke((int)id);
    }

    private bool InGuest(ulong addr, ulong n)
    {
        ulong size = _machine.Memory.Size;
        return addr <= size && n <= size - addr;
    }

}
