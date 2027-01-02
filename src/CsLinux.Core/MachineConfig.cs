namespace CsLinux;

/// <summary>A block device of the guest (<c>/dev/wda</c> onwards).</summary>
public sealed class Disk
{
    public Disk(Stream stream, bool readOnly = false)
    {
        if (!stream.CanSeek || !stream.CanRead) throw new ArgumentException("a disk needs a readable, seekable stream", nameof(stream));
        if (stream.Length <= 0 || stream.Length % 512 != 0) throw new ArgumentException("a disk's size must be a positive multiple of 512 bytes", nameof(stream));
        Stream = stream;
        ReadOnly = readOnly || !stream.CanWrite;
    }

    public Stream Stream { get; }
    public bool ReadOnly { get; }
    public long Size => Stream.Length;

    /// <summary>
    /// A persistent data disk (unkernel's <c>--data</c>): an ext4 file system labelled
    /// <c>kwdata</c>, which the base system mounts at <c>/data</c>. A distribution booted with it
    /// keeps its changes there (<c>/data/distros/&lt;name&gt;/</c>) instead of in memory, so what
    /// apt or apk installed is there at the next boot. When <paramref name="path"/> does not
    /// exist, it is made from the kernel's template (<c>KernelBundle.DataDisk</c>: 4 GiB, sparse,
    /// so it takes only what the guest writes where the host's file system has sparse files).
    /// </summary>
    public static Disk Data(string path)
    {
        if (!File.Exists(path)) CreateData(path);
        return new Disk(File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
    }

    internal static void CreateData(string path) => CreateData(path, null);

    /// <summary>Makes a data disk from the kernel's template, its file system labelled <paramref name="label"/> (null keeps kwdata).</summary>
    internal static void CreateData(string path, string? label)
    {
        // kwsparse, gzip-compressed: "KWSPARS1", u64 size, u32 block size, u32 count, the block
        // indices (u64, ascending), then the blocks; every other block is zeros.
        using var gz = new System.IO.Compression.GZipStream(new MemoryStream(LinuxWasm2Cs.KernelBundle.DataDisk), System.IO.Compression.CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gz.CopyTo(raw);
        var b = raw.GetBuffer().AsSpan(0, (int)raw.Length);
        if (b.Length < 24 || !b[..8].SequenceEqual("KWSPARS1"u8)) throw new InvalidDataException("the kernel's data disk template is not a kwsparse image");
        long size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b[8..]);
        int block = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        int count = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        if (block <= 0 || count < 0 || b.Length != 24 + (long)count * (8 + block)) throw new InvalidDataException("the kernel's data disk template is truncated");
        string tmp = path + $".{Environment.ProcessId}.new";
        try
        {
            using (var file = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                RandomAccess.SetLength(file, size);
                int data = 24 + count * 8;
                for (int i = 0; i < count; i++)
                {
                    long index = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b[(24 + i * 8)..]);
                    RandomAccess.Write(file, b.Slice(data + i * block, block), index * block);
                }
                if (label is not null) Relabel(file, label);
            }
            File.Move(tmp, path);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>
    /// Sets the label of the ext4 file system in <paramref name="file"/> (its primary superblock,
    /// at byte 1024), with the superblock's checksum (metadata_csum: CRC32C of what precedes it).
    /// </summary>
    private static void Relabel(Microsoft.Win32.SafeHandles.SafeFileHandle file, string label)
    {
        var sb = new byte[1024];
        if (RandomAccess.Read(file, sb, 1024) != sb.Length || sb[0x38] != 0x53 || sb[0x39] != 0xEF)
            throw new InvalidDataException("the kernel's data disk template is not ext4");
        var name = System.Text.Encoding.ASCII.GetBytes(label);
        if (name.Length > 16) throw new ArgumentException("an ext4 label has at most 16 bytes", nameof(label));
        sb.AsSpan(0x78, 16).Clear();
        name.CopyTo(sb.AsSpan(0x78));
        const uint MetadataCsum = 0x400;
        if ((System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(0x64)) & MetadataCsum) != 0)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte x in sb.AsSpan(0, 0x3FC)) crc = System.Numerics.BitOperations.Crc32C(crc, x);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(0x3FC), crc);
        }
        RandomAccess.Write(file, sb, 1024);
    }
}

/// <summary>
/// A volume, as <c>docker run -v NAME:PATH</c> gives one: a persistent disk of its own, kept in a
/// file of the host, with an ext4 file system that the machine has mounted at
/// <see cref="GuestPath"/> of its root (in an OCI image's root when it has one) before its
/// programs start. An empty volume takes what the image has at that path, as docker's (unless
/// <see cref="NoCopy"/>). The file is made on first use from the kernel's data
/// disk template (4 GiB, sparse), labelled <c>kwvolume</c> so that the base system does not take
/// it for its data disk (<see cref="Disk.Data"/>).
/// </summary>
/// <remarks>
/// The guest's file system is the guest's: ownership and modes are kept as the guest sets them,
/// which a host directory (<see cref="Mount"/>) cannot do, so a server that insists on owning its
/// data directory (PostgreSQL) can have it here. Stop the machine's programs and run
/// <c>sync</c> before the machine stops, so that what they wrote is in the file.
/// </remarks>
public sealed class Volume
{
    /// <summary>The label of a volume's file system.</summary>
    public const string Label = "kwvolume";

    /// <param name="path">The host file; made when it does not exist.</param>
    /// <param name="guestPath">The absolute guest path to mount it at, made if it does not exist. Not "/".</param>
    /// <param name="readOnly">Mounts it read-only.</param>
    public Volume(string path, string guestPath, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(guestPath);
        Path = System.IO.Path.GetFullPath(path);
        GuestPath = Mount.CleanGuestPath(guestPath);
        ReadOnly = readOnly;
    }

    /// <summary>
    /// A named volume: the file <c>NAME.img</c> in <see cref="Directory"/>, so that machines
    /// given the same name share one disk over time (one machine at a time).
    /// </summary>
    /// <param name="name">Letters, digits, '.', '_' and '-', starting with a letter or digit.</param>
    public static Volume Named(string name, string guestPath, bool readOnly = false)
    {
        if (!IsName(name)) throw new ArgumentException($"volume name '{name}': letters, digits, '.', '_' and '-', starting with a letter or digit", nameof(name));
        return new Volume(System.IO.Path.Combine(Directory, name + ".img"), guestPath, readOnly);
    }

    /// <summary>Whether <paramref name="name"/> is a volume's name (else a path).</summary>
    public static bool IsName(string name)
        => name.Length > 0 && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// Where named volumes are kept: <c>volumes</c> in CSLINUX_CACHE, or in the user's cache
    /// directory (as the distribution images).
    /// </summary>
    public static string Directory
        => System.IO.Path.Combine(Environment.GetEnvironmentVariable("CSLINUX_CACHE") is { Length: > 0 } c
            ? c
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "cslinux"), "volumes");

    public string Path { get; }
    /// <summary>The guest path, cleaned ("/a/./b/" is "/a/b").</summary>
    public string GuestPath { get; }
    public bool ReadOnly { get; }

    /// <summary>
    /// Whether an empty volume stays empty: by default, as docker's, a volume that is empty when
    /// it is mounted takes what the image has at <see cref="GuestPath"/> (its files, owner and mode).
    /// </summary>
    public bool NoCopy { get; init; }

    /// <summary>Makes the file if it is not there.</summary>
    internal void EnsureFile() => EnsureFile(Path);

    /// <summary>Makes a volume's file at <paramref name="path"/> if it is not there.</summary>
    internal static void EnsureFile(string path)
    {
        if (File.Exists(path)) return;
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        try
        {
            Disk.CreateData(path, Label);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Made by another machine (or engine) at the same time.
        }
    }

    /// <summary>Opens the file, made first if it is not there, for one machine.</summary>
    internal Disk Open()
    {
        EnsureFile();
        try
        {
            return new Disk(File.Open(Path, FileMode.Open, ReadOnly ? FileAccess.Read : FileAccess.ReadWrite, ReadOnly ? FileShare.Read : FileShare.None), ReadOnly);
        }
        catch (IOException e) when (e is not FileNotFoundException)
        {
            throw new IOException($"the volume {Path} is in use: a volume is the disk of one machine at a time", e);
        }
    }
}

/// <summary>
/// A host directory the guest sees at <see cref="GuestPath"/>. Whatever the guest does in the
/// mount stays inside the directory: no path leads out of it, not through ".." and not through
/// a symbolic link, whoever made the link (a link the guest reads is resolved by the guest,
/// inside its own tree).
/// </summary>
/// <remarks>
/// The guest sees a file of the host as owned by uid and gid 1000: host and guest ids mean
/// different users. A file the guest makes shows the guest user who made it, and a chown is kept,
/// for as long as the machine runs; the host's owner never changes, and another machine (one
/// restored from a snapshot too) sees uid 1000 again. A machine remembers the owners of up to
/// 1,048,576 files, those of uid and gid 1000 not counted. Beyond that a chown fails with ENOSPC,
/// and so does the making of a file unless both its uid and its gid are 1000. A removed file makes room,
/// unless the host removes it from a directory the guest never looked at. Where the host's file system keeps no creation
/// times, every file shows uid 1000 and a chown does nothing; on one other than NTFS, ReFS and APFS, a file whose creation
/// time is changed shows uid 1000 again. A change made on the host shows in the guest
/// within about a second, and at once to a program that watches the file or its directory with
/// inotify; each write of the guest reaches the host before it returns.
/// </remarks>
public sealed class Mount
{
    /// <param name="hostPath">A directory of the host.</param>
    /// <param name="guestPath">The absolute guest path of the mount point, made if it does not exist. Not "/", and no ',' or NUL.</param>
    /// <param name="readOnly">Refuses every change.</param>
    public Mount(string hostPath, string guestPath, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostPath);
        ArgumentNullException.ThrowIfNull(guestPath);
        HostPath = hostPath;
        GuestPath = CleanGuestPath(guestPath);
        ReadOnly = readOnly;
    }

    public string HostPath { get; }
    /// <summary>The guest path, cleaned ("/a/./b/" is "/a/b").</summary>
    public string GuestPath { get; }
    public bool ReadOnly { get; }

    /// <summary>The clean form of a mount's guest path, or why it cannot be one.</summary>
    internal static string CleanGuestPath(string p)
    {
        // The guest's mount helper takes the path as an argument and passes names on in a
        // comma-separated option string.
        if (!p.StartsWith('/') || p.AsSpan().IndexOfAny(',', '\0') >= 0)
            throw new ArgumentException($"mount path '{p}': not an absolute guest path");
        var parts = new List<string>();
        foreach (var name in p.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".") continue;
            if (name == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(name);
        }
        if (parts.Count == 0) throw new ArgumentException("a mount cannot replace the guest's root");
        return "/" + string.Join('/', parts);
    }

    public override string ToString() => $"{HostPath}:{GuestPath}{(ReadOnly ? ":ro" : "")}";
}

/// <summary>How the guest's code is compiled to code of the host while it runs (<see cref="MachineConfig.Jit"/>).</summary>
public enum GuestJit
{
    /// <summary>The guest CPU interprets the guest's code.</summary>
    None,

    /// <summary>
    /// The guest CPU (kwemu) translates hot regions of the guest's code (a block that has run 2^17
    /// instructions, with the hot blocks it branches to) to WebAssembly, and the host compiles that
    /// to IL, which .NET compiles to native code. Memory accesses stay inside the guest's memory and
    /// its guard region, and each loop yields to the host now and then; what the host refuses
    /// (floating point, and regions too big for .NET to optimize) is interpreted. .NET compiles
    /// the code off the guest's thread, and the region is interpreted until the code is ready. Once
    /// warmed up, CPU-bound programs run about 2 to 7 times as fast on x64; process spawning runs at
    /// about 0.8 times the interpreter's speed. Needs a runtime that can generate code: under
    /// Native AOT the guest CPU interprets.
    /// </summary>
    Region,

    /// <summary>
    /// The host translates the guest's code in place of kwemu's interpreter (go-linux's
    /// BasicBlockJIT): a basic block that has started 4 times (16 for IL), with the hot blocks on its page
    /// that it branches or returns to (up to 32 blocks, 512 instructions). On Linux and Windows x64
    /// and on Linux, Windows and macOS arm64 it writes machine code itself, off the guest's
    /// thread, and checks it before it runs (on macOS only under Native AOT, and only where
    /// threads can switch MAP_JIT memory between writable and executable); elsewhere it emits IL,
    /// which needs a runtime that can generate code (under Native AOT there the guest CPU
    /// interprets). Its loads and stores go through a TLB of its own, filled from the guest's page
    /// tables with the guest CPU's permission checks; what it does not translate (system
    /// instructions, faults and system calls, SIMD loads and stores of structures) the guest CPU interprets.
    /// </summary>
    BasicBlock,
}

/// <summary>What the guest JIT has done; see <see cref="Machine.JitStats"/>.</summary>
/// <param name="Enabled">The machine offers the JIT: <see cref="MachineConfig.Jit"/> asks for it and this runtime can compile code.</param>
/// <param name="Compiled">Modules compiled.</param>
/// <param name="Live">Slots holding a module now, compiled or being compiled.</param>
/// <param name="Freed">Compiled functions replaced or dropped by the guest's CPU.</param>
/// <param name="Refused">Modules refused (the guest's CPU interprets those regions), and refused frees.</param>
/// <param name="WasmBytes">Size of the compiled modules.</param>
/// <param name="CompileTime">Time spent compiling them: to IL on the guest's thread, then to native code off it.</param>
/// <remarks>
/// With <see cref="GuestJit.BasicBlock"/>, Compiled counts translated blocks, Live the blocks known
/// now, Freed the code pages whose translations were dropped, and Refused translations that failed;
/// the instruction counts say who ran the guest's instructions.
/// </remarks>
public readonly record struct GuestJitStats(bool Enabled, int Compiled, int Live, int Freed, int Refused, long WasmBytes, TimeSpan CompileTime)
{
    /// <summary><see cref="GuestJit.BasicBlock"/>: guest instructions in the translated blocks.</summary>
    public long GuestInstructions { get; init; }

    /// <summary>
    /// <see cref="GuestJit.BasicBlock"/>: instructions translated code retired. On x64 hosts an
    /// upper bound: a region charges the longest way through it at the blocks a loop comes back to
    /// (CSLINUX_BBJIT_BUDGET=all and deterministic runs count each block's own).
    /// </summary>
    public long NativeInstructions { get; init; }

    /// <summary><see cref="GuestJit.BasicBlock"/>: instructions the guest CPU's interpreter (kwemu) retired.</summary>
    public long InterpretedInstructions { get; init; }

    /// <summary><see cref="GuestJit.BasicBlock"/>: instructions the block JIT's first tier retired (blocks before their native code is ready).</summary>
    public long FirstTierInstructions { get; init; }

    /// <summary><see cref="GuestJit.BasicBlock"/>: the host code of the translations made so far, in bytes; <see cref="MachineConfig.JitCodeBytes"/> bounds it.</summary>
    public long CodeBytes { get; init; }

    /// <summary><see cref="GuestJit.BasicBlock"/>: how often a guest CPU dropped every translation, as when <see cref="MachineConfig.JitCodeBytes"/> were full.</summary>
    public long Resets { get; init; }
}

/// <summary>Describes one machine: its memory, command line, initramfs, disks and console.</summary>
public sealed class MachineConfig
{
    /// <summary>Guest RAM in bytes (rounded up to 64 KiB). The kernel image lives in it too.</summary>
    public ulong MemoryBytes { get; set; } = 256UL << 20;

    /// <summary>The kernel command line; null for the one the kernel was built with.</summary>
    public string? Cmdline { get; set; }

    /// <summary>
    /// Lays out each process's address space anew (Linux's address space layout randomization).
    /// It is off by default: a program then maps where it did in earlier processes, and the
    /// emulated processor reuses the code it decoded for them, which starts processes faster, at
    /// the cost of a hardening of the guest's programs against attacks from their input (not of
    /// the sandbox: the guest reaches nothing of the host either way). A machine restored from a
    /// snapshot keeps the setting of the one the snapshot was taken of.
    /// </summary>
    public bool RandomizeAddresses { get; set; }

    /// <summary>The initramfs (a cpio archive); null for the kernel's base initramfs (busybox).</summary>
    public byte[]? Initrd { get; set; }

    public IList<Disk> Disks { get; } = [];

    /// <summary>
    /// Persistent disks mounted at paths of the machine's root, as docker's volumes; they follow
    /// <see cref="Disks"/> (an image's included) as devices.
    /// </summary>
    public IList<Volume> Volumes { get; } = [];

    /// <summary>
    /// The machine's root file system (its first disk, /dev/wda), read-only, under an overlay whose
    /// changes stay in memory. Null boots the base system.
    /// </summary>
    /// <remarks>
    /// A <see cref="DistroImage"/> is a distribution the machine boots: every program runs in it.
    /// An OCI image (<see cref="Oci.OciImage"/>) is the root the machine's programs run in: the machine
    /// boots its base system, mounts the image (its first disk, /dev/wda) under an overlay whose
    /// changes stay in memory, and runs every program the host starts in the image's root, as the
    /// image's user, with its environment and in its working directory, unless the
    /// <see cref="GuestCommand"/> says otherwise. The image's programs have a PID namespace of their
    /// own, with an init, as with <c>docker run --init</c>. File operations, copies, mounts and host
    /// programs work in the image's root too.
    /// </remarks>
    public MachineImage? Image { get; set; }

    /// <summary>
    /// Host directories the guest sees, served over 9P2000.L on vsock port 564. They are mounted
    /// after boot, before the first program the host starts proceeds; a mount that fails fails
    /// that first <see cref="Machine.StartProcessAsync"/> or <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/>.
    /// </summary>
    public IList<Mount> Mounts { get; } = [];

    /// <summary>
    /// Programs of the host the guest runs as its own (go-linux's Program): each has an executable
    /// file in the guest, installed after boot with the guest's end of host programs, and each
    /// process that executes it runs the program's delegate on the host. Like the mounts, they are
    /// in place before the first program the host starts proceeds.
    /// </summary>
    public IList<HostProgram> Programs { get; } = [];

    /// <summary>
    /// How many processes may run a host program at once; one more ends at once with exit code
    /// 126. 0 is <see cref="Machine.DefaultMaxHostPrograms"/>.
    /// </summary>
    public int MaxHostPrograms { get; set; }

    /// <summary>
    /// What the guest may reach on the network. The default allows nothing, and the guest has no
    /// network interface; see <see cref="NetworkConfig"/>.
    /// </summary>
    public NetworkConfig Network { get; set; } = new();

    /// <summary>
    /// The guest's CPUs, 1 to <see cref="Machine.MaxCpus"/>. More than one runs unkernel's SMP
    /// kernel, one instance of it per CPU on threads of its own, so the guest's programs run at the
    /// same time. With <see cref="GuestJit.BasicBlock"/> each CPU translates the guest's code itself
    /// (<see cref="GuestJit.Region"/> applies to one CPU only). A snapshot of such a machine
    /// restores into a machine of the same count (<see cref="MachineSnapshot.Cpus"/>).
    /// </summary>
    public int Cpus { get; set; } = 1;

    /// <summary>
    /// The processor time the machine may use, in processors: 0.5 is half of one, 1.5 one and a half,
    /// however many <see cref="Cpus"/> use it together. <see cref="Machine.MinCpuLimit"/> to
    /// <see cref="Machine.MaxCpus"/>; null (the default), or as many as the machine has CPUs, is no limit.
    /// The guest's CPUs and the threads that translate its code count, over a tenth of a second. A guest
    /// that has used more is stopped until that is made up for: it slows down, and its clocks go on. Not
    /// with <see cref="Deterministic"/>. A restored machine has the limit of its own configuration.
    /// </summary>
    public double? CpuLimit { get; set; }

    /// <summary>
    /// How often the machine gives the host memory behind the guest's free pages back to the
    /// operating system (<see cref="Machine.TrimMemoryAsync"/>); null (the default): only when asked.
    /// Each trim pauses the guest for a few milliseconds.
    /// </summary>
    public TimeSpan? TrimInterval { get; set; }

    /// <summary>
    /// Offers the guest a virtio balloon for free page reporting (on by default): the kernel tells
    /// the host which blocks of memory it holds free, and the host gives the memory behind them back
    /// to the operating system while the guest runs, with no pause (nwtgck/kakuji's and
    /// mayuki/Rulidot's way). The kernel reports blocks of 256 KiB (64 pages) half a second after
    /// they come free, as kakuji tunes it; <see cref="Cmdline"/> can set
    /// <c>page_reporting.page_reporting_order</c> and <c>page_reporting.page_reporting_delay_ms</c>
    /// otherwise. Needs a kernel built with the <c>virtio_balloon</c> driver; one without it ignores
    /// the device (<see cref="Machine.FreePageReporting"/> then stays at no reports).
    /// </summary>
    public bool FreePageReporting { get; set; } = true;

    /// <summary>
    /// How the guest's code is compiled to code of the host while it runs, if at all (go-linux's
    /// CPUConfig.JIT). The default interprets it.
    /// </summary>
    public GuestJit Jit { get; set; }

    /// <summary>
    /// Runs the guest's code unchanged in a virtual machine of the host's hypervisor, in place of
    /// <see cref="Jit"/>: Hypervisor.framework on macOS on Apple silicon or KVM on Linux on arm64, up to 15 of <see cref="Cpus"/>
    /// (a CPU past that runs by <see cref="Jit"/>), not with <see cref="Deterministic"/>. On macOS the executable must be signed with the
    /// com.apple.security.hypervisor entitlement; on Linux the process needs read and write access to /dev/kvm. Where there is no virtual machine, the machine
    /// says why on stderr and runs the guest's code by <see cref="Jit"/>. The budgets of the guest
    /// CPU count nanoseconds there, not instructions.
    /// </summary>
    public bool Hypervisor { get; set; }

    /// <summary>
    /// With <see cref="GuestJit.BasicBlock"/>: guest instructions each CPU leaves to the interpreter
    /// before it translates anything (default 0). A short command is over before translating its
    /// code would pay for itself; the cslinux CLI uses 5 million. CSLINUX_BBJIT_WARMUP overrides it.
    /// </summary>
    public long JitWarmup { get; set; }

    /// <summary>
    /// With <see cref="GuestJit.BasicBlock"/>: the memory the translated code takes at most, 64 MiB to
    /// 1 GiB (the default), for all of the machine's CPUs together. It is taken from the host as code
    /// fills it. When it is full every translation is dropped, and what still runs is translated anew:
    /// smaller costs time only where a machine runs more code than fits (building a .NET project makes
    /// about 500 MiB, most programs a few tens). With several CPUs the full memory goes once each CPU
    /// has left it, so for a moment there are two.
    /// </summary>
    public long JitCodeBytes { get; set; } = CsLinux.Jit.Block.NativeCode.DefaultSize;

    /// <summary>
    /// Runs the guest on virtual time so that a run can be repeated: its clocks advance by
    /// <see cref="DeterministicClockStepNs"/> at each read instead of following the host's, an idle
    /// with a timer skips to the timer at once, <c>random_get</c> is a PRNG seeded with
    /// <see cref="DeterministicSeed"/>, host interrupts (vsock, network, console and display input) reach the guest only
    /// while it is idle, and the block JIT translates synchronously. With the same command and files,
    /// the guest then executes the same instructions in the same order on every run, which makes a
    /// failure that depends on timing repeatable. With more than one CPU, the CPUs run one at a time
    /// and pass the baton at points that depend only on the guest: kernel step slices, yields and waits.
    /// CSLINUX_DETERMINISTIC=1 turns it on as well.
    /// </summary>
    public bool Deterministic { get; set; }

    /// <summary>With <see cref="Deterministic"/>: the seed of the guest's random numbers (CSLINUX_DETERMINISTIC_SEED).</summary>
    public ulong DeterministicSeed { get; set; }

    /// <summary>With <see cref="Deterministic"/>: nanoseconds each clock read advances the guest's time (default 1000).</summary>
    public ulong DeterministicClockStepNs { get; set; } = 1000;

    /// <summary>
    /// With <see cref="Deterministic"/>: the guest's wall clock when it boots (default 2026-01-01T00:00:00Z).
    /// </summary>
    public DateTimeOffset DeterministicEpoch { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// With <see cref="Deterministic"/>: a file to write which of the guest's idles took which host
    /// events (CSLINUX_DETERMINISTIC_RECORD), for <see cref="DeterministicReplay"/>.
    /// </summary>
    public string? DeterministicRecord { get; set; }

    /// <summary>
    /// With <see cref="Deterministic"/>: a file that <see cref="DeterministicRecord"/> wrote
    /// (CSLINUX_DETERMINISTIC_REPLAY). Each host event waits for the idle that took it in the
    /// recorded run, so the same command, files and cslinux build run the same instructions again.
    /// At the end the run says on stderr whether it matched the recording.
    /// </summary>
    public string? DeterministicReplay { get; set; }

    /// <summary>
    /// Gives the guest a display (<c>/dev/fb0</c>) of this size and evdev input devices (a
    /// keyboard, a mouse and a tablet), as unkernel's <c>--display</c> does; the host shows and
    /// drives them through <see cref="Machine.Display"/>. Null (the default): no display.
    /// </summary>
    public DisplaySize? Display { get; set; }

    /// <summary>
    /// The TCP port of a VNC server that runs in the guest (5900, say; no password): while the
    /// host is connected to it, <see cref="Machine.Display"/> is that server's picture, of its own
    /// size, and gets the keys and the pointer. For guests that draw for such a server and not on
    /// <c>/dev/fb0</c>. The host connects as soon as something listens there, inside the guest:
    /// no network is needed. Null (the default): none. Needs a <see cref="Display"/>.
    /// </summary>
    public int? DisplayVncPort { get; set; }

    /// <summary>
    /// Gives the guest a sound card (ALSA <c>hw:0,0</c>, playback), as unkernel's <c>--sound</c>
    /// does; the host gets what it plays from <see cref="Machine.Sound"/>.
    /// </summary>
    public bool Sound { get; set; }

    /// <summary>
    /// Gives the guest <c>/dev/kwshm</c>, as unkernel's <c>shm</c> option does: the host reads and
    /// writes the guest's shmem files (memfds, <c>/dev/shm</c>) in place through
    /// <see cref="Machine.Shm"/>. Wayland's relay exports its apps' buffers through it.
    /// </summary>
    public bool Shm { get; set; }

    /// <summary>
    /// Shows the guest's Wayland apps as windows of their own in the page that shows
    /// <see cref="Display"/>, as unkernel's page does: the kernel command line gets
    /// <c>kw.wayland=1</c>, so the guest starts wland's relay (<c>wlandr</c>, in unkernel's Debian
    /// image) for its user, which links to wland's compositor in the page over vsock port 1023
    /// and shares its apps' buffers through <see cref="Shm"/> (implied). With <see cref="Gpu"/> and
    /// <see cref="Gl"/>, GL apps' buffers are drawn from the page's virtio-gpu renderer. Needs a
    /// Display and a distribution with the relay (unkernel's Debian).
    /// </summary>
    public bool Wayland { get; set; }

    /// <summary>
    /// Gives the guest a virtio-gpu (<c>/dev/dri/card0</c>, KMS) on <see cref="Display"/>: a KMS
    /// client (a Wayland compositor, X's modesetting driver, kmscube) shows on the display while
    /// it has a scanout. 2D for now: Mesa renders in software on dumb buffers. Needs a Display.
    /// </summary>
    public bool Gpu { get; set; }

    /// <summary>
    /// Offloads the guest's GL to the browser that shows <see cref="Display"/>, as unkernel's
    /// <c>--gl</c> does: the guest's Mesa (<c>GALLIUM_DRIVER=virpipe</c>) sends its commands through
    /// the distribution's vtest forwarder (<c>kwbox vtest bridge</c>, started at boot) to the page,
    /// where virglrenderer (unkernel's build, downloaded once) runs them on WebGL2. Needs a
    /// Display and a distribution that has the forwarder (unkernel's Debian).
    /// </summary>
    public bool Gl { get; set; }

    /// <summary>
    /// Decodes the guest's video in the browser that shows <see cref="Display"/>, as unkernel's
    /// <c>va</c> option does: the base's VA-API driver (kw_drv_video.so, which libva loads for the
    /// virtio-gpu device) sends each picture over vsock to the page, where unkernel's VA host
    /// (js/core/va.ts) feeds a WebCodecs VideoDecoder and sends the pictures back. Needs
    /// <see cref="Gpu"/> (the driver opens its render node).
    /// </summary>
    public bool Va { get; set; }

    /// <summary>
    /// Runs the machine's engine (the kernel, the CPUs and the guest's memory) in a process of its
    /// own that the system keeps from files, the network and other processes, so that a guest that
    /// broke out of the engine would still reach nothing (docs/sandbox.md). The default runs it in
    /// this process. A machine that cannot have the process fails with
    /// <see cref="SandboxException"/>; it never runs without it. Not with a display, sound, shared
    /// memory, GPU, <see cref="Hypervisor"/> or <see cref="Deterministic"/>. CSLINUX_SANDBOX=process
    /// makes it the default of this process's machines.
    /// </summary>
    public MachineSandbox Sandbox { get; set; } = s_sandbox;

    /// <summary>
    /// Runs the guest's user code on the host's own processor, unchanged, in processes that have
    /// the guest's pages and little else (docs/speed.md), where the host can: Linux 6.12 or later on
    /// arm64 with 4 KiB pages (<see cref="HostFeatures"/> answers for <see cref="HostFeatureKind.DirectExecution"/>).
    /// Elsewhere, and with <see cref="Hypervisor"/> or <see cref="Deterministic"/>, the machine runs as
    /// without it and says why on the standard error stream; <see cref="Machine.RunsDirectly"/> tells which. Long work in the guest's own code is several times faster than with
    /// <see cref="Jit"/>; the instructions the guest can run are then the host processor's, and
    /// machines restored from one snapshot have copies of its memory instead of sharing it. The
    /// default is off; CSLINUX_DIRECT=1 makes it the default of this process's machines.
    /// </summary>
    public bool DirectExecution { get; set; } = s_direct;

    private static readonly bool s_direct = Environment.GetEnvironmentVariable("CSLINUX_DIRECT") == "1";

    private static readonly MachineSandbox s_sandbox = Environment.GetEnvironmentVariable("CSLINUX_SANDBOX") switch
    {
        null or "" or "none" => MachineSandbox.None,
        "process" => MachineSandbox.Process,
        // A mistyped wall must not be no wall.
        var other => throw new ArgumentException($"CSLINUX_SANDBOX is \"{other}\": process or none"),
    };

    /// <summary>In an engine's process: the way to the machine's process.</summary>
    internal CsLinux.Sandbox.EnginePort? EnginePort { get; set; }

    /// <summary>Receives everything the guest writes to its console (hvc0).</summary>
    public Stream? Console { get; set; }

    /// <summary>
    /// Starts the machine from a template, a snapshot of a machine of the same kind taken once its
    /// base system was up, instead of booting it (default true; CSLINUX_TEMPLATE=0 turns it off).
    /// The first machine of a kind boots, is saved and is put in <see cref="BootTemplateDirectory"/>;
    /// each later one, in this process or another, continues the saved one, and skips the kernel's
    /// boot and the base system's start. Its mounts, host programs and network rules are the
    /// config's own, put in place after it resumes, as <see cref="Machine.Restore"/> does. A template
    /// serves only the same kernel build, cs-linux build, number of CPUs, memory size, command line,
    /// initramfs, image and whether there is a network. Machines with disks or volumes, a display,
    /// sound, shared memory, GPU, a console stream, a named or joined network, a hypervisor, or
    /// <see cref="Deterministic"/> boot each time. What a machine started from a template sees of
    /// it: the kernel's log and <c>/proc/sys/kernel/random/boot_id</c> are the template's, and its
    /// uptime starts where the template's stopped.
    /// </summary>
    public bool BootTemplate { get; set; } = true;

    /// <summary>
    /// Where <see cref="BootTemplate"/> keeps its templates (about 17 MB each, the 8 used last);
    /// null for <c>templates</c> in CSLINUX_CACHE, or in the user's cache directory.
    /// </summary>
    public string? BootTemplateDirectory { get; set; }

    /// <summary>
    /// How long <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/> lets a program
    /// run before it kills it; null for no limit.
    /// </summary>
    public TimeSpan? ExecTimeout { get; set; }

    /// <summary>
    /// The most output (stdout and stderr together) <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/>
    /// keeps; a program that writes more is killed and the call fails with
    /// <see cref="ExecOutputLimitException"/>. 0 for no limit.
    /// </summary>
    public long MaxExecOutputBytes { get; set; }
}

/// <summary>A program run by ExecAsync wrote more than <see cref="MachineConfig.MaxExecOutputBytes"/>.</summary>
public sealed class ExecOutputLimitException(long limit)
    : IOException($"the program's output exceeds MaxExecOutputBytes ({limit} bytes)");

/// <summary>A guest program the host ran on the caller's behalf (a copy, a file read) failed.</summary>
public sealed class GuestCommandException(string operation, int exitCode, string stderr)
    : IOException($"{operation} failed (exit code {exitCode}){(stderr.Length > 0 ? ": " + stderr : "")}")
{
    public int ExitCode { get; } = exitCode;
    public string Stderr { get; } = stderr;
}

public enum ExitKind
{
    /// <summary>Power off, halt or restart.</summary>
    Halt,

    /// <summary>A kernel panic; <see cref="MachineExit.Message"/> holds its text.</summary>
    Panic,

    /// <summary>Stopped by the host.</summary>
    Stopped,
}

/// <summary>How a machine's run ended.</summary>
public sealed record MachineExit(ExitKind Kind, int Code = 0, string? Message = null);
