using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CsLinux;

/// <summary>
/// A machine saved at one moment (<see cref="Machine.SnapshotAsync"/>): its memory, which holds
/// every process, every file the machine keeps in memory (the changes over its image, /tmp) and
/// the kernel itself. <see cref="Machine.Restore"/> continues it in a new machine, any number of
/// times; each goes its own way.
/// </summary>
/// <remarks>
/// What lies outside the machine is not in it. The image is not copied: a restore needs the same
/// one. Mounts are not copied: a restore mounts what its config names. Connections do not
/// survive: a restored machine's network connections are reset, and so are the programs the
/// host was running in the saved machine (<see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/>,
/// <see cref="Machine.StartProcessAsync"/>), whose output had nowhere to go. Programs the guest
/// runs on its own (in the background) run on. A snapshot is not changed once made and may be
/// used from several threads. This is go-linux's Snapshot.
/// </remarks>
public sealed class MachineSnapshot
{
    /// <summary>A run of consecutive guest pages that are not zero.</summary>
    internal sealed record PageRun(ulong Offset, byte[] Data);

    internal const int GuestPageSize = 4096;
    private const string Magic = "cs-linux snapshot\n";
    private const int Version = 1;
    private const int MaxHeader = 1 << 20;
    /// <summary>How much of an image its identity covers: where a file system keeps its identifier, creation time and checksum.</summary>
    private const int ImageHeadBytes = 64 << 10;

    internal MachineSnapshot(string kernel, ulong memoryBytes, IReadOnlyList<PageRun> pages, ulong monotonicNs, VsockState vsock, bool network,
        ImageIdentity? image, IReadOnlyList<string> mounts, IReadOnlyList<string> programs, bool guestEnd, int cpus = 1, BalloonState? balloon = null)
    {
        Balloon = balloon;
        Kernel = kernel;
        Cpus = cpus;
        MemoryBytes = memoryBytes;
        Pages = pages;
        MonotonicNs = monotonicNs;
        Vsock = vsock;
        Network = network;
        Image = image;
        Mounts = mounts;
        Programs = programs;
        GuestEnd = guestEnd;
    }

    /// <summary>The kernel build the memory belongs to; no other build can resume it.</summary>
    internal string Kernel { get; }
    /// <summary>
    /// The saved machine's CPUs (<see cref="MachineConfig.Cpus"/>), which a restored machine has too:
    /// each CPU's tasks were parked on it and resume there.
    /// </summary>
    public int Cpus { get; }
    /// <summary>The RAM of the saved machine, which a restored machine has too.</summary>
    public ulong MemoryBytes { get; }
    internal IReadOnlyList<PageRun> Pages { get; }
    /// <summary>The guest's monotonic clock at the snapshot; a restored machine's goes on from it.</summary>
    internal ulong MonotonicNs { get; }
    /// <summary>What the kernel's AF_VSOCK driver announced at its start, which a restored kernel does not announce again.</summary>
    internal VsockState Vsock { get; }
    /// <summary>Whether the machine had a network device: the kernel keeps the drivers it booted with.</summary>
    public bool Network { get; }
    internal ImageIdentity? Image { get; }
    /// <summary>The guest paths the machine had host directories mounted at.</summary>
    internal IReadOnlyList<string> Mounts { get; }
    /// <summary>The guest paths of the files of the machine's host programs.</summary>
    internal IReadOnlyList<string> Programs { get; }
    /// <summary>Whether the guest's end of host programs was installed.</summary>
    internal bool GuestEnd { get; }
    /// <summary>The free page reporting balloon's transport state (null: the machine offered none); a restored machine offers it too.</summary>
    internal BalloonState? Balloon { get; }

    internal sealed record BalloonState(Virtio.VirtioDeviceState Transport, uint Actual);

    /// <summary>The bytes of memory the snapshot holds (its pages that are not free or zero).</summary>
    public long StoredBytes => Stored is { } f ? f.Runs.Sum(r => (long)r.Length) : Pages.Sum(p => (long)p.Data.Length);

    /// <summary>
    /// Where the memory of a snapshot read from a boot template is (<see cref="Pages"/> is empty
    /// then): chunks of whole 64 KiB pages at those guest addresses, stored one after the other
    /// from <see cref="StoredMemory.DataStart"/>, so that a machine maps them in place of copying them.
    /// </summary>
    internal StoredMemory? Stored { get; init; }

    private readonly Lock _imageLock = new();
    private int _restores;
    private StoredMemory? _image;
    private bool _imageFailed;

    /// <summary>
    /// The memory of a snapshot restored more than once, as a file of <see cref="Stored"/>'s form
    /// that every later restore maps copy-on-write: the machines share the pages none of them has
    /// written (go-linux's shared restores). The first restore copies the pages, as a snapshot
    /// restored once needs no file. Null: copy (the first restore, a snapshot read from a template,
    /// a host that does not map files, or no room for the file).
    /// </summary>
    internal StoredMemory? SharedImage()
    {
        if (Stored is not null || Pages.Count == 0 || !BootTemplates.MapFiles || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return null;
        lock (_imageLock)
        {
            if (_image is not null || _imageFailed) return _image;
            if (++_restores < 2) return null;
            string path = Path.Combine(Path.GetTempPath(), $"cslinux-snapshot-{Environment.ProcessId}-{Guid.NewGuid():N}.mem");
            FileStream? f = null;
            try
            {
                f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1 << 16);
                // The open file keeps its contents, and the mappings keep them after it closes.
                File.Delete(path);
                var chunks = BootTemplates.Chunks(Pages);
                BootTemplates.WriteChunks(f, 0, Pages, chunks);
                f.Flush();
                _image = new StoredMemory(path, f, 0, chunks);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                f?.Dispose();
                try { File.Delete(path); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
                _imageFailed = true;
            }
            return _image;
        }
    }

    /// <remarks>
    /// <paramref name="File"/> stays open as long as the snapshot: the template's file may be replaced
    /// or removed (the oldest beyond the directory's limit) while this process still starts machines
    /// from it, and the open file keeps its contents.
    /// </remarks>
    internal sealed record StoredMemory(string Path, Stream File, long DataStart, IReadOnlyList<(ulong Offset, ulong Length)> Runs)
    {
        /// <summary>Taken once, here: the stream seeks back over what it read ahead when it is asked, which it cannot do for two machines at once.</summary>
        public Microsoft.Win32.SafeHandles.SafeFileHandle Handle { get; } = ((FileStream)File).SafeFileHandle;
    }

    internal readonly record struct VsockState(bool Ready, ulong GuestCid, int MaxPacket, uint NextPort);

    /// <summary>Tells one image from another without reading all of it: its size and the SHA-256 of its first bytes.</summary>
    internal sealed record ImageIdentity(long Size, string Head)
    {
        public static ImageIdentity? Of(MachineImage? image)
        {
            if (image is PendingImage pending) image = pending.Image;
            if (image is null) return null;
            using var fs = image.OpenFileSystem();
            var head = new byte[(int)Math.Min(fs.Length, ImageHeadBytes)];
            fs.ReadExactly(head);
            return new ImageIdentity(fs.Length, Convert.ToHexStringLower(SHA256.HashData(head)));
        }
    }

    /// <summary>Reports why a snapshot cannot be a memory of this kernel build: a snapshot may come from a file anyone wrote.</summary>
    internal void Validate()
    {
        if (Cpus is < 1 or > Machine.MaxCpus)
            throw new InvalidDataException($"the snapshot's machine had {Cpus} CPUs; a machine has 1 to {Machine.MaxCpus}");
        string digest = KernelDigestFor(Cpus);
        if (Kernel != digest)
            throw new InvalidDataException($"the snapshot was saved by another kernel build ({Kernel[..Math.Min(12, Kernel.Length)]}, this one is {digest[..12]})");
        if (MemoryBytes < Machine.KernelImageBytesFor(Cpus) || MemoryBytes % 65536 != 0 || MemoryBytes > Machine.MaxMemoryPages * 65536)
            throw new InvalidDataException($"the snapshot's memory size {MemoryBytes} is not one of this kernel");
        // The paths a restored machine detaches and removes in the guest: absolute, and not the root.
        foreach (var path in Mounts.Concat(Programs))
            if (path.Length < 2 || path[0] != '/' || path.Contains('\0'))
                throw new InvalidDataException($"the snapshot names a mount or program at \"{path}\", which is no path a machine has one at");
        ulong end = 0;
        foreach (var (offset, size) in Stored?.Runs ?? [.. Pages.Select(p => (p.Offset, (ulong)p.Data.Length))])
        {
            if (offset % GuestPageSize != 0 || size == 0 || size % GuestPageSize != 0)
                throw new InvalidDataException("the snapshot's memory is not made of whole pages");
            if (offset < end || offset > MemoryBytes || size > MemoryBytes - offset)
                throw new InvalidDataException("the snapshot's memory runs are out of order or outside the memory");
            end = offset + size;
        }
    }

    /// <summary>The build of the kernel a machine of that many CPUs runs: the UP kernel for one, the SMP kernel for more.</summary>
    internal static string KernelDigestFor(int cpus) =>
        cpus > 1 ? LinuxWasm2Cs.KernelBundle.SmpKernelDigest : LinuxWasm2Cs.KernelBundle.KernelDigest;

    /// <summary>Writes the snapshot: a header, then the memory the machine used, uncompressed. <see cref="Read"/> reads it back.</summary>
    public void WriteTo(Stream output)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new SnapshotHeader
        {
            Version = Version, Kernel = Kernel, MemoryBytes = MemoryBytes, MonotonicNs = MonotonicNs,
            Vsock = new SnapshotVsock { Ready = Vsock.Ready, GuestCid = Vsock.GuestCid, MaxPacket = Vsock.MaxPacket, NextPort = Vsock.NextPort },
            Network = Network, Image = Image is null ? null : new SnapshotImage { Size = Image.Size, Head = Image.Head },
            Mounts = [.. Mounts], Programs = [.. Programs], GuestEnd = GuestEnd, Runs = Pages.Count,
            // A snapshot of one CPU leaves the count out: it reads as before.
            Cpus = Cpus == 1 ? null : Cpus,
            Balloon = Balloon is not { } b ? null : new SnapshotBalloon
            {
                Device = b.Transport.Device, Status = b.Transport.Status, Features = b.Transport.Features, Actual = b.Actual,
                Queues = [.. b.Transport.Queues.Select(q => new SnapshotQueue { Index = q.Index, Num = q.Num, Desc = q.Desc, Avail = q.Avail, Used = q.Used, LastAvail = q.LastAvail })],
            },
        }, SnapshotJson.Default.SnapshotHeader);
        output.Write(Encoding.ASCII.GetBytes(Magic));
        Span<byte> u = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(u, (uint)header.Length);
        output.Write(u[..4]);
        output.Write(header);
        foreach (var run in Pages)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(u, run.Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(u[8..], (ulong)run.Data.Length);
            output.Write(u);
            output.Write(run.Data);
        }
    }

    /// <summary>A program's path as a snapshot names it; files of earlier versions named the program's file, its mark and its path.</summary>
    private static string ProgramPath(string saved)
        => saved.StartsWith(Wire.Magic, StringComparison.Ordinal) ? saved[Wire.Magic.Length..].TrimEnd('\n') : saved;

    /// <summary>Reads a snapshot <see cref="WriteTo"/> wrote, and checks that this kernel build can resume it.</summary>
    public static MachineSnapshot Read(Stream input)
    {
        var magic = new byte[Magic.Length];
        input.ReadExactly(magic);
        if (Encoding.ASCII.GetString(magic) != Magic) throw new InvalidDataException("not a cs-linux snapshot");
        Span<byte> u = stackalloc byte[16];
        input.ReadExactly(u[..4]);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(u);
        if (length > MaxHeader) throw new InvalidDataException("the snapshot's header is too large");
        var bytes = new byte[length];
        input.ReadExactly(bytes);
        SnapshotHeader h;
        try
        {
            h = JsonSerializer.Deserialize(bytes, SnapshotJson.Default.SnapshotHeader) ?? throw new InvalidDataException("the snapshot has no header");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"the snapshot's header is corrupt: {e.Message}", e);
        }
        if (h.Version != Version) throw new InvalidDataException($"the snapshot is of version {h.Version}; this one reads {Version}");
        if (h.Runs < 0) throw new InvalidDataException("the snapshot's header is corrupt");
        MachineSnapshot Make(IReadOnlyList<PageRun> runs) => new(h.Kernel ?? "", h.MemoryBytes, runs, h.MonotonicNs,
            new VsockState(h.Vsock?.Ready ?? false, h.Vsock?.GuestCid ?? 0, h.Vsock?.MaxPacket ?? 0, h.Vsock?.NextPort ?? 0), h.Network,
            h.Image is { } img ? new ImageIdentity(img.Size, img.Head ?? "") : null, h.Mounts ?? [], [.. (h.Programs ?? []).Select(ProgramPath)], h.GuestEnd, h.Cpus ?? 1,
            h.Balloon is not { } b ? null : new BalloonState(new Virtio.VirtioDeviceState(b.Device, b.Status, b.Features,
                [.. (b.Queues ?? []).Select(q => new Virtio.VirtqState(q.Index, q.Num, q.Desc, q.Avail, q.Used, q.LastAvail))]), b.Actual));
        // The header first: a file of another kernel build, or of a memory no machine has, is
        // refused before its runs are read.
        Make([]).Validate();
        var runs = new List<PageRun>();
        ulong end = 0;
        for (int i = 0; i < h.Runs; i++)
        {
            input.ReadExactly(u);
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(u), size = BinaryPrimitives.ReadUInt64LittleEndian(u[8..]);
            if (size == 0 || size > int.MaxValue || offset < end || offset > h.MemoryBytes || size > h.MemoryBytes - offset)
                throw new InvalidDataException("the snapshot's memory runs are corrupt");
            end = offset + size;
            runs.Add(new PageRun(offset, ReadRun(input, (int)size)));
        }
        var s = Make(runs);
        s.Validate();
        return s;
    }

    /// <summary>
    /// The size bytes of a run: allocated as they arrive, so that a file that claims more than it
    /// holds runs out of data, not of memory.
    /// </summary>
    private static byte[] ReadRun(Stream input, int size)
    {
        if (input.CanSeek && size > input.Length - input.Position) throw new EndOfStreamException("the snapshot is cut short in its memory");
        const int Chunk = 16 << 20;
        if (size <= Chunk || input.CanSeek)
        {
            var data = new byte[size];
            input.ReadExactly(data);
            return data;
        }
        var pieces = new List<byte[]>();
        for (int left = size; left > 0;)
        {
            var piece = new byte[Math.Min(left, Chunk)];
            input.ReadExactly(piece);
            pieces.Add(piece);
            left -= piece.Length;
        }
        var whole = new byte[size];
        int at = 0;
        foreach (var piece in pieces)
        {
            piece.CopyTo(whole, at);
            at += piece.Length;
        }
        return whole;
    }
}

/// <summary>A snapshot the machine gave up because a task of the guest could not be paused (a stopped program, or work in the kernel that waits). The machine runs on; a later try may succeed.</summary>
public sealed class SnapshotBlockedException(string message) : IOException(message);

internal sealed class SnapshotHeader
{
    public int Version { get; set; }
    public string? Kernel { get; set; }
    public ulong MemoryBytes { get; set; }
    public ulong MonotonicNs { get; set; }
    public SnapshotVsock? Vsock { get; set; }
    public bool Network { get; set; }
    public SnapshotImage? Image { get; set; }
    public List<string>? Mounts { get; set; }
    public List<string>? Programs { get; set; }
    public bool GuestEnd { get; set; }
    public int Runs { get; set; }
    public int? Cpus { get; set; }
    public SnapshotBalloon? Balloon { get; set; }
}

internal sealed class SnapshotBalloon
{
    public int Device { get; set; }
    public int Status { get; set; }
    public ulong Features { get; set; }
    public uint Actual { get; set; }
    public List<SnapshotQueue>? Queues { get; set; }
}

internal sealed class SnapshotQueue
{
    public int Index { get; set; }
    public int Num { get; set; }
    public ulong Desc { get; set; }
    public ulong Avail { get; set; }
    public ulong Used { get; set; }
    public ushort LastAvail { get; set; }
}

internal sealed class SnapshotVsock
{
    public bool Ready { get; set; }
    public ulong GuestCid { get; set; }
    public int MaxPacket { get; set; }
    /// <summary>The port the host connects from next; 0 in files of earlier versions.</summary>
    public uint NextPort { get; set; }
}

internal sealed class SnapshotImage
{
    public long Size { get; set; }
    public string? Head { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SnapshotHeader))]
internal sealed partial class SnapshotJson : JsonSerializerContext;
