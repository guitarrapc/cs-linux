using System.Buffers.Binary;
using System.Text;

namespace CsLinux;

/// <summary>
/// A program of the host that the guest runs as one of its own: the guest has an executable file
/// at <see cref="Path"/>, and each process that executes it runs <see cref="Run"/> on the host, at
/// .NET's speed instead of the emulated processor's.
/// </summary>
/// <remarks>
/// To the guest the process is an ordinary one, with its pid, user, working directory and open
/// files, and it ends as soon as Run's task completes; a signal that kills it cancels Run's token.
/// Run reaches the guest only through its <see cref="HostProgramProcess"/>, whose operations (on
/// files, child processes and connections) the guest's kernel carries out for that process, under
/// its permissions: a program gives the guest nothing of the host but what Run hands over.
/// A machine with programs has one more file: the guest's end of host programs,
/// <c>/usr/lib/cs-linux/hostprog</c>, go-linux's, which the guest's kernel runs for a program's file
/// (binfmt_misc). A port of go-linux's Program.
/// </remarks>
public sealed class HostProgram
{
    /// <param name="path">The absolute guest path of the program's file; what was there is replaced, and directories above it are made.</param>
    /// <param name="run">The program; its result is the exit code, of which the guest sees the low 8 bits. Called once per process, maybe at once.</param>
    public HostProgram(string path, Func<HostProgramProcess, CancellationToken, Task<int>> run)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(run);
        if (!path.StartsWith('/') || path.Contains('\0') || path.Length >= HostProgramProcess.MaxPath)
            throw new ArgumentException($"program path '{path}': not an absolute guest path");
        var parts = new List<string>();
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".") continue;
            if (name == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(name);
        }
        if (parts.Count == 0) throw new ArgumentException("a program cannot replace the guest's root");
        Path = "/" + string.Join('/', parts);
        Run = run;
    }

    /// <summary>The guest path, cleaned.</summary>
    public string Path { get; }
    public Func<HostProgramProcess, CancellationToken, Task<int>> Run { get; }
}

/// <summary>Linux error numbers: why the guest's kernel refused an operation of a host program.</summary>
public enum LinuxErrno : uint
{
    EPERM = 1, ENOENT = 2, ESRCH = 3, EINTR = 4, EIO = 5, E2BIG = 7, EBADF = 9, ECHILD = 10, EAGAIN = 11,
    ENOMEM = 12, EACCES = 13, EBUSY = 16, EEXIST = 17, EXDEV = 18, ENOTDIR = 20, EISDIR = 21, EINVAL = 22,
    ENFILE = 23, EMFILE = 24, ENOTTY = 25, EFBIG = 27, ENOSPC = 28, ESPIPE = 29, EROFS = 30, EMLINK = 31,
    EPIPE = 32, ENAMETOOLONG = 36, ENOSYS = 38, ENOTEMPTY = 39, ELOOP = 40, ENETUNREACH = 101,
    ETIMEDOUT = 110, ECONNREFUSED = 111, EHOSTUNREACH = 113,
}

/// <summary>
/// The guest's kernel refused an operation of a host program. ENOENT comes as a
/// <see cref="FileNotFoundException"/> and EACCES or EPERM as an
/// <see cref="UnauthorizedAccessException"/>, each around this exception.
/// </summary>
public sealed class GuestErrnoException(LinuxErrno errno, string operation, string? path)
    : IOException($"{operation}{(path is null ? "" : " " + path)}: {Describe(errno)}")
{
    public LinuxErrno Errno { get; } = errno;
    public string Operation { get; } = operation;
    public string? GuestPath { get; } = path;

    /// <summary>The error number of a host program's failed operation, or null when it was not the kernel's.</summary>
    public static LinuxErrno? ErrnoOf(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is GuestErrnoException g) return g.Errno;
        return null;
    }

    internal static Exception Create(LinuxErrno errno, string operation, string? path)
    {
        var e = new GuestErrnoException(errno, operation, path);
        return errno switch
        {
            LinuxErrno.ENOENT => new FileNotFoundException(e.Message, path, e),
            LinuxErrno.EACCES or LinuxErrno.EPERM => new UnauthorizedAccessException(e.Message, e),
            _ => e,
        };
    }

    internal static string Describe(LinuxErrno e) => e switch
    {
        LinuxErrno.EPERM => "operation not permitted", LinuxErrno.ENOENT => "no such file or directory",
        LinuxErrno.ESRCH => "no such process", LinuxErrno.EINTR => "interrupted system call",
        LinuxErrno.EIO => "input/output error", LinuxErrno.E2BIG => "argument list too long",
        LinuxErrno.EBADF => "bad file descriptor", LinuxErrno.ECHILD => "no child processes",
        LinuxErrno.EAGAIN => "resource temporarily unavailable", LinuxErrno.ENOMEM => "cannot allocate memory",
        LinuxErrno.EACCES => "permission denied", LinuxErrno.EBUSY => "device or resource busy",
        LinuxErrno.EEXIST => "file exists", LinuxErrno.EXDEV => "invalid cross-device link",
        LinuxErrno.ENOTDIR => "not a directory", LinuxErrno.EISDIR => "is a directory",
        LinuxErrno.EINVAL => "invalid argument", LinuxErrno.ENFILE => "too many open files in system",
        LinuxErrno.EMFILE => "too many open files", LinuxErrno.ENOTTY => "inappropriate ioctl for device",
        LinuxErrno.EFBIG => "file too large", LinuxErrno.ENOSPC => "no space left on device",
        LinuxErrno.ESPIPE => "illegal seek", LinuxErrno.EROFS => "read-only file system",
        LinuxErrno.EMLINK => "too many links", LinuxErrno.EPIPE => "broken pipe",
        LinuxErrno.ENAMETOOLONG => "file name too long", LinuxErrno.ENOSYS => "function not implemented",
        LinuxErrno.ENOTEMPTY => "directory not empty", LinuxErrno.ELOOP => "too many levels of symbolic links",
        LinuxErrno.ENETUNREACH => "network is unreachable", LinuxErrno.ETIMEDOUT => "connection timed out",
        LinuxErrno.ECONNREFUSED => "connection refused", LinuxErrno.EHOSTUNREACH => "no route to host",
        _ => $"Linux error {(uint)e}",
    };
}

/// <summary>The guest process ended (it was killed, or its machine stopped) while a host program used it.</summary>
public sealed class GuestProcessGoneException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Flags of <see cref="HostProgramProcess.OpenFileAsync"/>: Linux's open flags (arm64).</summary>
[Flags]
public enum GuestOpenFlags
{
    ReadOnly = 0x0, WriteOnly = 0x1, ReadWrite = 0x2, Create = 0x40, Exclusive = 0x80, Truncate = 0x200,
    Append = 0x400, NonBlocking = 0x800, DataSync = 0x1000, Directory = 0x4000, NoFollow = 0x8000, Sync = 0x101000,
}

/// <summary>A program for <see cref="HostProgramProcess.StartAsync"/> to start in the guest.</summary>
public sealed class GuestSpawn
{
    public GuestSpawn(string program, params IEnumerable<string> args) => Args = [program, .. args];

    /// <summary>The program and its arguments: a path, or a name looked up in PATH.</summary>
    public IReadOnlyList<string> Args { get; }
    /// <summary>The whole environment; null is the host program's own.</summary>
    public IReadOnlyList<string>? Env { get; init; }
    /// <summary>The working directory; null is the host program's.</summary>
    public string? Dir { get; init; }
    /// <summary>The child's standard files; null passes on the host program's own.</summary>
    public GuestFile? Stdin { get; init; }
    public GuestFile? Stdout { get; init; }
    public GuestFile? Stderr { get; init; }
}

/// <summary>A process a host program started in the guest.</summary>
public sealed class GuestChild
{
    private readonly HostProgramProcess _process;

    internal GuestChild(HostProgramProcess process, int pid)
    {
        _process = process;
        Pid = pid;
    }

    public int Pid { get; }

    /// <summary>Waits for the child to end.</summary>
    public async Task<GuestExitStatus> WaitAsync()
    {
        var d = await _process.RequestAsync(Wire.Wait, new WireEncoder().U32((uint)Pid), "wait", null).ConfigureAwait(false);
        uint signaled = d.U32(), code = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "wait", null);
        return signaled != 0 ? new GuestExitStatus(-1, (int)code) : new GuestExitStatus((int)code, 0);
    }

    /// <summary>Sends the child a signal.</summary>
    public Task SignalAsync(int signal)
        => _process.RequestAsync(Wire.Kill, new WireEncoder().U32((uint)Pid).U32((uint)signal), "kill", null);
}

/// <summary>
/// The guest process a host program runs as: the program's way into the machine. Its methods are
/// carried out by the guest's kernel for that process: paths are the guest's, relative ones start
/// at the process's working directory, and the process's user decides what is permitted. They may
/// be called at once from several tasks. Once the process has ended they fail with
/// <see cref="GuestProcessGoneException"/>, and Run's token is cancelled.
/// </summary>
public sealed class HostProgramProcess
{
    internal const int MaxPath = 4096;
    private const uint AtSymlinkNofollow = 0x100, AtRemovedir = 0x200;
    private readonly HostProgramSession _session;

    internal HostProgramProcess(HostProgramSession session)
    {
        _session = session;
        Stdin = new GuestFile(this, 0, "/dev/stdin");
        Stdout = new GuestFile(this, 1, "/dev/stdout");
        Stderr = new GuestFile(this, 2, "/dev/stderr");
    }

    /// <summary>The arguments it was run with, starting with the name it was called by.</summary>
    public IReadOnlyList<string> Args => _session.Args;
    /// <summary>Its environment, KEY=VALUE.</summary>
    public IReadOnlyList<string> Env => _session.Env;
    public int Pid => (int)_session.Pid;
    public int ParentPid => (int)_session.ParentPid;
    /// <summary>The effective user id.</summary>
    public int Uid => (int)_session.EffectiveUid;
    /// <summary>The effective group id.</summary>
    public int Gid => (int)_session.EffectiveGid;
    public GuestFile Stdin { get; }
    public GuestFile Stdout { get; }
    public GuestFile Stderr { get; }

    internal async Task<WireDecoder> RequestAsync(uint op, WireEncoder payload, string verb, string? path, ReadOnlyMemory<byte> data = default)
    {
        uint errno;
        byte[] result;
        byte[] request = payload.ToArray();
        // What does not fit a frame is refused as the kernel refuses arguments too large, and the process goes on.
        if (request.Length + data.Length > Wire.MaxFrame) throw GuestErrnoException.Create(LinuxErrno.E2BIG, verb, path);
        try
        {
            (errno, result) = await _session.RequestAsync(op, request, data).ConfigureAwait(false);
        }
        catch (SessionClosedException e)
        {
            throw new GuestProcessGoneException(e.Message, e);
        }
        if (errno != 0) throw GuestErrnoException.Create((LinuxErrno)errno, verb, path);
        return new WireDecoder(result);
    }

    private static void CheckPath(string name, string verb)
    {
        ArgumentNullException.ThrowIfNull(name);
        LinuxErrno? e = name.Length == 0 ? LinuxErrno.ENOENT
            : name.Length >= MaxPath ? LinuxErrno.ENAMETOOLONG
            : name.Contains('\0') ? LinuxErrno.EINVAL : null;
        if (e is { } errno) throw GuestErrnoException.Create(errno, verb, name);
    }

    private Task<WireDecoder> OnPathAsync(string name, uint op, string verb, WireEncoder before)
    {
        CheckPath(name, verb);
        return RequestAsync(op, before.Rest(name), verb, name);
    }

    private static WireEncoder FromDir() => new WireEncoder().U32(Wire.CurrentDir);

    /// <summary>The process's working directory.</summary>
    public async Task<string> GetDirectoryAsync()
        => Encoding.UTF8.GetString((await RequestAsync(Wire.Getcwd, new WireEncoder(), "getcwd", ".").ConfigureAwait(false)).Rest());

    /// <summary>Changes the process's working directory.</summary>
    public Task ChangeDirectoryAsync(string dir) => OnPathAsync(dir, Wire.Chdir, "chdir", new WireEncoder());

    /// <summary>Sets the process's file mode creation mask, returning the one before.</summary>
    public async Task<UnixFileMode> SetUmaskAsync(UnixFileMode mask)
        => (UnixFileMode)((await RequestAsync(Wire.Umask, new WireEncoder().U32((uint)mask & 0x1FF), "umask", null).ConfigureAwait(false)).U32() & 0x1FF);

    /// <summary>Opens a file, as open(2) with the process's credentials; the mode is for a file it makes.</summary>
    public async Task<GuestFile> OpenFileAsync(string name, GuestOpenFlags flags, UnixFileMode mode = (UnixFileMode)0x1B6)
    {
        var d = await OnPathAsync(name, Wire.Openat, "open", FromDir().U32((uint)flags).U32((uint)mode)).ConfigureAwait(false);
        uint fd = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "open", name);
        return new GuestFile(this, fd, name);
    }

    /// <summary>Opens a file for reading.</summary>
    public Task<GuestFile> OpenAsync(string name) => OpenFileAsync(name, GuestOpenFlags.ReadOnly);

    /// <summary>Makes or truncates a file for writing.</summary>
    public Task<GuestFile> CreateAsync(string name) => OpenFileAsync(name, GuestOpenFlags.ReadWrite | GuestOpenFlags.Create | GuestOpenFlags.Truncate);

    /// <summary>Describes a file; with <paramref name="followLinks"/> false a symbolic link is described as itself.</summary>
    public async Task<GuestFileInfo> StatAsync(string name, bool followLinks = true)
        => DecodeStat(name, await OnPathAsync(name, Wire.Statat, "stat", FromDir().U32(followLinks ? 0 : AtSymlinkNofollow)).ConfigureAwait(false));

    public Task CreateDirectoryAsync(string name, UnixFileMode mode = (UnixFileMode)0x1FF)
        => OnPathAsync(name, Wire.Mkdirat, "mkdir", FromDir().U32((uint)mode));

    public Task UnlinkAsync(string name) => OnPathAsync(name, Wire.Unlinkat, "unlink", FromDir().U32(0));

    public Task RemoveDirectoryAsync(string name) => OnPathAsync(name, Wire.Unlinkat, "rmdir", FromDir().U32(AtRemovedir));

    /// <summary>Removes a file or an empty directory.</summary>
    public async Task RemoveAsync(string name)
    {
        try
        {
            await OnPathAsync(name, Wire.Unlinkat, "remove", FromDir().U32(0)).ConfigureAwait(false);
        }
        catch (GuestErrnoException e) when (e.Errno == LinuxErrno.EISDIR)
        {
            await OnPathAsync(name, Wire.Unlinkat, "remove", FromDir().U32(AtRemovedir)).ConfigureAwait(false);
        }
    }

    public Task RenameAsync(string oldName, string newName) => PairAsync(Wire.Renameat, "rename", oldName, newName, false);

    /// <summary>Makes a hard link newName to oldName.</summary>
    public Task LinkAsync(string oldName, string newName) => PairAsync(Wire.Linkat, "link", oldName, newName, true);

    private Task PairAsync(uint op, string verb, string oldName, string newName, bool flags)
    {
        CheckPath(oldName, verb);
        CheckPath(newName, verb);
        var e = FromDir().U32(Wire.CurrentDir);
        if (flags) e.U32(0);
        return RequestAsync(op, e.String(oldName).String(newName), verb, oldName + " " + newName);
    }

    /// <summary>Makes a symbolic link at <paramref name="name"/> holding <paramref name="target"/>.</summary>
    public Task CreateSymbolicLinkAsync(string target, string name)
    {
        CheckPath(name, "symlink");
        ArgumentNullException.ThrowIfNull(target);
        if (target.Contains('\0')) throw GuestErrnoException.Create(LinuxErrno.EINVAL, "symlink", target);
        if (target.Length >= MaxPath) throw GuestErrnoException.Create(LinuxErrno.ENAMETOOLONG, "symlink", target);
        return RequestAsync(Wire.Symlinkat, FromDir().String(target).Rest(name), "symlink", name);
    }

    public async Task<string> ReadLinkAsync(string name)
        => Encoding.UTF8.GetString((await OnPathAsync(name, Wire.Readlinkat, "readlink", FromDir()).ConfigureAwait(false)).Rest());

    public Task SetModeAsync(string name, UnixFileMode mode) => OnPathAsync(name, Wire.Fchmodat, "chmod", FromDir().U32((uint)mode));

    /// <summary>Changes a file's owner and group; -1 keeps either.</summary>
    public Task SetOwnerAsync(string name, int uid, int gid, bool followLinks = true)
        => OnPathAsync(name, Wire.Fchownat, followLinks ? "chown" : "lchown",
            FromDir().U32(followLinks ? 0 : AtSymlinkNofollow).U32(IdOnWire(uid)).U32(IdOnWire(gid)));

    /// <summary>Sets a file's access and modification times; null keeps either.</summary>
    public Task SetTimesAsync(string name, DateTimeOffset? accessTime, DateTimeOffset? modifiedTime, bool followLinks = true)
        => OnPathAsync(name, Wire.Utimensat, "chtimes",
            FromDir().U32(followLinks ? 0 : AtSymlinkNofollow).U64(TimeOnWire(accessTime)).U64(TimeOnWire(modifiedTime)));

    internal static uint IdOnWire(int id) => id < 0 ? Wire.KeepId : (uint)id;

    private static ulong TimeOnWire(DateTimeOffset? t)
        => t is { } v ? (ulong)((v.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100) : Wire.KeepTime;

    /// <summary>Makes a pipe of the guest: a file to read from and one to write to.</summary>
    public async Task<(GuestFile Reader, GuestFile Writer)> CreatePipeAsync()
    {
        var d = await RequestAsync(Wire.Pipe, new WireEncoder(), "pipe", null).ConfigureAwait(false);
        uint r = d.U32(), w = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "pipe", null);
        return (new GuestFile(this, r, "|0"), new GuestFile(this, w, "|1"));
    }

    /// <summary>
    /// Connects from the guest, as the guest process does: through the guest's network and
    /// under the machine's network rules. <paramref name="network"/> is "tcp", "tcp4", "udp" and
    /// so on; <paramref name="address"/> is host:port. The connection is a file of the process.
    /// </summary>
    public async Task<GuestFile> DialAsync(string network, string address, TimeSpan timeout = default)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(address);
        if (network.Contains('\0') || address.Contains('\0')) throw GuestErrnoException.Create(LinuxErrno.EINVAL, "dial", address);
        ulong ns = timeout <= TimeSpan.Zero ? 0 : (ulong)timeout.Ticks * 100;
        var d = await RequestAsync(Wire.Dial, new WireEncoder().String(network).String(address).U64(ns), "dial", address).ConfigureAwait(false);
        uint fd = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "dial", address);
        return new GuestFile(this, fd, address);
    }

    /// <summary>Starts a program in the guest as a child of this process.</summary>
    public async Task<GuestChild> StartAsync(GuestSpawn spawn)
    {
        ArgumentNullException.ThrowIfNull(spawn);
        string name = spawn.Args[0];
        if (name.Length == 0) throw GuestErrnoException.Create(LinuxErrno.ENOENT, "exec", name);
        var e = new WireEncoder();
        GuestFile?[] files = [spawn.Stdin, spawn.Stdout, spawn.Stderr];
        for (int fd = 0; fd < 3; fd++)
        {
            var f = files[fd];
            if (f is null) e.U32((uint)fd);
            else if (f.Process != this || f.IsClosed) throw GuestErrnoException.Create(LinuxErrno.EBADF, "exec", name);
            else e.U32(f.Fd);
        }
        var env = spawn.Env ?? _session.Env;
        string dir = spawn.Dir ?? "";
        if (dir.Contains('\0') || spawn.Args.Any(a => a.Contains('\0')) || env.Any(a => a.Contains('\0')))
            throw GuestErrnoException.Create(LinuxErrno.EINVAL, "exec", name);
        var d = await RequestAsync(Wire.Spawn, e.String(dir).Strings(spawn.Args.ToArray()).Strings(env.ToArray()), "exec", name).ConfigureAwait(false);
        uint pid = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "exec", name);
        return new GuestChild(this, (int)pid);
    }

    /// <summary>Runs a program in the guest to its end, on this process's standard files unless the spawn gives others.</summary>
    public async Task<GuestExitStatus> RunAsync(GuestSpawn spawn)
        => await (await StartAsync(spawn).ConfigureAwait(false)).WaitAsync().ConfigureAwait(false);

    internal static GuestFileInfo DecodeStat(string name, WireDecoder d)
    {
        d.U64(); // dev
        d.U64(); // ino
        ulong nlink = d.U64();
        d.U64(); // rdev
        long size = (long)d.U64();
        d.U64(); // blksize
        d.U64(); // blocks
        var atime = DateTimeOffset.UnixEpoch.AddTicks((long)d.U64() / 100);
        var mtime = DateTimeOffset.UnixEpoch.AddTicks((long)d.U64() / 100);
        d.U64(); // ctime
        uint mode = d.U32(), uid = d.U32(), gid = d.U32();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "stat", name);
        var kind = (mode & 0xF000) switch
        {
            0x8000 => GuestFileKind.File,
            0x4000 => GuestFileKind.Directory,
            0xA000 => GuestFileKind.SymbolicLink,
            0x2000 => GuestFileKind.CharacterDevice,
            0x6000 => GuestFileKind.BlockDevice,
            0x1000 => GuestFileKind.Fifo,
            0xC000 => GuestFileKind.Socket,
            _ => GuestFileKind.Other,
        };
        return new GuestFileInfo(name, kind, (UnixFileMode)(mode & 0xFFF), size, mtime, atime, (int)uid, (int)gid, (int)nlink);
    }
}

/// <summary>
/// A file descriptor of a guest process that runs a host program: a file, a pipe, a terminal or
/// a connection. Reads and writes are the guest's read(2) and write(2) on it; a read of 0 bytes
/// is its end. Dispose closes the descriptor in the guest.
/// </summary>
public sealed class GuestFile : Stream
{
    private int _closed;

    internal GuestFile(HostProgramProcess process, uint fd, string name)
    {
        Process = process;
        Fd = fd;
        Name = name;
    }

    internal HostProgramProcess Process { get; }
    internal uint Fd { get; }
    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>The name it was opened by.</summary>
    public string Name { get; }

    private WireEncoder On() => new WireEncoder().U32(Fd);

    private Task<WireDecoder> RequestAsync(uint op, WireEncoder payload, string verb, ReadOnlyMemory<byte> data = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        return Process.RequestAsync(op, payload, verb, Name, data);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        var d = await RequestAsync(Wire.Read, On().U32((uint)Math.Min(buffer.Length, Wire.IOChunk)), "read").WaitAsync(cancellationToken).ConfigureAwait(false);
        var data = d.Rest();
        data.CopyTo(buffer);
        return data.Length;
    }

    /// <summary>Reads at an offset without moving the file's position; fewer bytes than asked only at the file's end.</summary>
    public async Task<int> ReadAtAsync(Memory<byte> buffer, long offset)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int want = Math.Min(buffer.Length - done, Wire.IOChunk);
            var data = (await RequestAsync(Wire.Pread, On().U32((uint)want).U64((ulong)(offset + done)), "read").ConfigureAwait(false)).Rest();
            if (data.Length == 0) break;
            data.CopyTo(buffer[done..]);
            done += data.Length;
        }
        return done;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            var chunk = buffer.Slice(done, Math.Min(buffer.Length - done, Wire.IOChunk));
            var d = await RequestAsync(Wire.Write, On(), "write", chunk).WaitAsync(cancellationToken).ConfigureAwait(false);
            uint n = d.U32();
            if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "write", Name);
            if (n == 0) throw new IOException($"write {Name}: short write");
            done += (int)n;
        }
    }

    /// <summary>Writes at an offset without moving the file's position.</summary>
    public async Task WriteAtAsync(ReadOnlyMemory<byte> buffer, long offset)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            var chunk = buffer.Slice(done, Math.Min(buffer.Length - done, Wire.IOChunk));
            var d = await RequestAsync(Wire.Pwrite, On().U64((ulong)(offset + done)), "write", chunk).ConfigureAwait(false);
            uint n = d.U32();
            if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "write", Name);
            if (n == 0) throw new IOException($"write {Name}: short write");
            done += (int)n;
        }
    }

    /// <summary>Moves the file's position (lseek); returns the new one.</summary>
    public async Task<long> SeekAsync(long offset, SeekOrigin origin)
    {
        var d = await RequestAsync(Wire.Seek, On().U32((uint)origin).U64((ulong)offset), "seek").ConfigureAwait(false);
        ulong pos = d.U64();
        if (d.Short) throw GuestErrnoException.Create(LinuxErrno.EIO, "seek", Name);
        return (long)pos;
    }

    public async Task<GuestFileInfo> StatAsync()
        => HostProgramProcess.DecodeStat(Name, await RequestAsync(Wire.Fstat, On(), "stat").ConfigureAwait(false));

    public Task SyncAsync() => RequestAsync(Wire.Fsync, On(), "sync");

    public Task TruncateAsync(long size) => RequestAsync(Wire.Ftruncate, On().U64((ulong)size), "truncate");

    public Task SetModeAsync(UnixFileMode mode) => RequestAsync(Wire.Fchmod, On().U32((uint)mode), "chmod");

    public Task SetOwnerAsync(int uid, int gid)
        => RequestAsync(Wire.Fchown, On().U32(HostProgramProcess.IdOnWire(uid)).U32(HostProgramProcess.IdOnWire(gid)), "chown");

    /// <summary>The entries of an open directory (without "." and ".."): their names and kinds.</summary>
    public async Task<IReadOnlyList<(string Name, GuestFileKind Kind)>> ReadDirectoryAsync()
    {
        var list = new List<(string, GuestFileKind)>();
        while (true)
        {
            var entries = (await RequestAsync(Wire.Getdents, On().U32(64 << 10), "readdir").ConfigureAwait(false)).Rest();
            if (entries.Length == 0) return list;
            int at = 0;
            while (at < entries.Length)
            {
                // linux_dirent64: u64 ino, i64 off, u16 reclen, u8 type, name ending in NUL.
                if (entries.Length - at < 19) throw GuestErrnoException.Create(LinuxErrno.EIO, "readdir", Name);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(entries.AsSpan(at + 16));
                if (length < 19 || length > entries.Length - at) throw GuestErrnoException.Create(LinuxErrno.EIO, "readdir", Name);
                var raw = entries.AsSpan(at + 19, length - 19);
                int nul = raw.IndexOf((byte)0);
                string name = Encoding.UTF8.GetString(nul < 0 ? raw : raw[..nul]);
                if (name is not "." and not "..")
                {
                    var kind = entries[at + 18] switch
                    {
                        1 => GuestFileKind.Fifo, 2 => GuestFileKind.CharacterDevice, 4 => GuestFileKind.Directory,
                        6 => GuestFileKind.BlockDevice, 8 => GuestFileKind.File, 10 => GuestFileKind.SymbolicLink,
                        12 => GuestFileKind.Socket, _ => GuestFileKind.Other,
                    };
                    list.Add((name, kind));
                }
                at += length;
            }
        }
    }

    /// <summary>Closes the descriptor in the guest.</summary>
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            await Process.RequestAsync(Wire.Close, On(), "close", Name).ConfigureAwait(false);
        }
        catch (GuestProcessGoneException)
        {
            // The process's descriptors went with it.
        }
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override long Seek(long offset, SeekOrigin origin) => SeekAsync(offset, origin).GetAwaiter().GetResult();
    public override void SetLength(long value) => TruncateAsync(value).GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override bool CanRead => !IsClosed;
    public override bool CanWrite => !IsClosed;
    /// <summary>False: a guest descriptor may or may not seek; <see cref="SeekAsync"/> says.</summary>
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override string ToString() => Name;
}
