// The Unix part of HostDirFs. .NET has no os.Root, so the path-based walk in HostDirFs.cs
// re-resolves a path by string on every call: a component checked as a directory can be a
// symbolic link to somewhere else by the time the operation acts on it, so a second mount of the
// same writable directory could lead an operation out of the share. On Linux and macOS every access
// instead walks from a descriptor of the root, opening each component with openat and O_NOFOLLOW so
// a link is never followed, and acts on the last component with the matching *at call relative to
// its parent's descriptor. Nothing outside the root can be reached, even when what is under it
// changes while the guest runs, as go-linux's os.Root guarantees. (Windows still uses the
// path-based walk in HostDirFs.cs.)
//
// openat and the *at calls, read and write, and the directory open are the same libc entry points on
// both systems. Three things differ: the open and *at flag numbers; the file-status call (statx with
// its own record layout on Linux, fstatat with struct stat on macOS); and reading a directory
// (getdents64 on Linux, fdopendir/readdir on macOS). On x86-64 macOS the status and directory calls
// are the "$INODE64" variants, resolved at load.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace CsLinux;

internal sealed unsafe partial class HostDirFs
{
    /// <summary>A descriptor of the share's root (O_PATH on Linux, read-only on macOS), or -1 off Unix. Every access walks from it.</summary>
    private readonly int _rootFd = -1;

    private static readonly bool s_mac = OperatingSystem.IsMacOS();
    private static readonly bool s_arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;

    // Open flags. The common ones (O_RDONLY/WRONLY/RDWR) share their numbers; the rest differ by system,
    // and O_DIRECTORY/O_NOFOLLOW differ by architecture in the Linux asm-generic ABI as well.
    private const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2;
    private static readonly int O_CREAT = s_mac ? 0x200 : 0x40;
    private static readonly int O_EXCL = s_mac ? 0x800 : 0x80;
    private static readonly int O_TRUNC = s_mac ? 0x400 : 0x200;
    private static readonly int O_NOCTTY = s_mac ? 0x20000 : 0x100;
    private static readonly int O_NONBLOCK = s_mac ? 0x4 : 0x800;
    private static readonly int O_CLOEXEC = s_mac ? 0x1000000 : 0x80000;
    private static readonly int O_DIRECTORY = s_mac ? 0x100000 : s_arm ? 0x4000 : 0x10000;
    private static readonly int O_NOFOLLOW = s_mac ? 0x100 : s_arm ? 0x8000 : 0x20000;
    // Linux only: open a descriptor that names a file without a mode of access to it. macOS has none, so
    // it opens directories read-only, which a share allows.
    private static readonly int O_PATH = s_mac ? O_RDONLY : 0x200000;
    private static readonly int O_DIR = O_DIRECTORY | O_CLOEXEC | (s_mac ? O_RDONLY : O_PATH);

    private static readonly int AT_FDCWD = s_mac ? -2 : -100;
    private static readonly int AT_SYMLINK_NOFOLLOW = s_mac ? 0x20 : 0x100;
    private static readonly int AT_REMOVEDIR = s_mac ? 0x80 : 0x200;
    private const int AT_EMPTY_PATH = 0x1000; // Linux only
    private const uint STATX_BASIC_STATS = 0x7FF, STATX_BTIME = 0x800;

    [DllImport("libc", SetLastError = true)] private static extern int openat(int dirfd, byte* path, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(int dirfd, byte* path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int dirfd, byte* path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(int olddirfd, byte* oldpath, int newdirfd, byte* newpath);
    [DllImport("libc", SetLastError = true)] private static extern int symlinkat(byte* target, int newdirfd, byte* linkpath);
    [DllImport("libc", SetLastError = true)] private static extern int linkat(int olddirfd, byte* oldpath, int newdirfd, byte* newpath, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint readlinkat(int dirfd, byte* path, byte* buf, nuint size);
    [DllImport("libc", SetLastError = true)] private static extern int fchmodat(int dirfd, byte* path, uint mode, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int utimensat(int dirfd, byte* path, long* times, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int ftruncate(int fd, long length);
    [DllImport("libc", SetLastError = true)] private static extern nint pread(int fd, byte* buf, nuint count, long offset);
    [DllImport("libc", SetLastError = true)] private static extern nint pwrite(int fd, byte* buf, nuint count, long offset);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int fchmod(int fd, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int futimens(int fd, long* times);

    // Linux file status.
    [DllImport("libc", SetLastError = true)] private static extern int statx(int dirfd, byte* path, int flags, uint mask, byte* buf);
    [DllImport("libc", SetLastError = true)] private static extern nint getdents64(int fd, byte* buf, nuint count);

    // macOS file status and directory reading, as last-error P/Invokes so that errno is captured: a raw
    // function-pointer call does not set the P/Invoke last error, which left Fail() reading a stale value
    // (e.g. a stat of a missing name reported EIO instead of ENOENT). On x86-64 these symbols carry the
    // "$INODE64" suffix (the 64-bit-inode ABI); on arm64 (Apple silicon, 64-bit inode only) they are the
    // plain names. Both are declared and the right one is called by architecture; the unused declaration
    // is never bound, because P/Invoke binds lazily. On Linux none of these is called (guarded by s_mac).
    private static readonly bool s_macx64 = s_mac && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)] private static extern int mac_fstatat(int dirfd, byte* path, byte* buf, int flags);
    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)] private static extern int mac_fstatat64(int dirfd, byte* path, byte* buf, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] private static extern int mac_fstat(int fd, byte* buf);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] private static extern int mac_fstat64(int fd, byte* buf);
    [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)] private static extern nint mac_fdopendir(int fd);
    [DllImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)] private static extern nint mac_fdopendir64(int fd);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)] private static extern nint mac_readdir(nint dir);
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)] private static extern nint mac_readdir64(nint dir);
    [DllImport("libc", EntryPoint = "closedir")] private static extern int mac_closedir(nint dir);

    private static int MacFstatat(int dirfd, byte* path, byte* buf, int flags) => s_macx64 ? mac_fstatat64(dirfd, path, buf, flags) : mac_fstatat(dirfd, path, buf, flags);
    private static int MacFstat(int fd, byte* buf) => s_macx64 ? mac_fstat64(fd, buf) : mac_fstat(fd, buf);
    private static nint MacFdopendir(int fd) => s_macx64 ? mac_fdopendir64(fd) : mac_fdopendir(fd);
    private static nint MacReaddir(nint dir) => s_macx64 ? mac_readdir64(dir) : mac_readdir(dir);

    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)] private static extern int mac_fstatfs(int fd, byte* buf);
    [DllImport("libc", EntryPoint = "fstatfs$INODE64", SetLastError = true)] private static extern int mac_fstatfs64(int fd, byte* buf);

    /// <summary>APFS counts its file numbers up, so none is expected twice. (An earlier modification time moves a file's creation time there.)</summary>
    private static void NoteVolumeMac(int fd)
    {
        const int size = 2168, typeName = 72; // struct statfs: f_fstypename, 16 bytes
        var buf = stackalloc byte[size];
        bool apfs = (s_macx64 ? mac_fstatfs64(fd, buf) : mac_fstatfs(fd, buf)) == 0
            && new ReadOnlySpan<byte>(buf + typeName, 16).StartsWith("apfs\0"u8);
        NoteVolume(StatFd(fd).Dev, apfs);
    }

    private static byte[] Z(ReadOnlySpan<char> s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    private static int UnixErrno() => Marshal.GetLastPInvokeError();

    /// <summary>The P9 error of an errno. ENOTDIR, EISDIR etc. (low numbers) agree between Linux and macOS; a handful differ on macOS and are mapped first.</summary>
    private static P9Errno P9Of(int e)
    {
        if (s_mac)
            switch (e)
            {
                case 35: return P9Errno.EAGAIN;        // Linux 11
                case 62: return P9Errno.ELOOP;         // Linux 40
                case 63: return P9Errno.ENAMETOOLONG;  // Linux 36
                case 66: return P9Errno.ENOTEMPTY;     // Linux 39
                case 84: return P9Errno.EOVERFLOW;     // Linux 75
                case 92: return P9Errno.EILSEQ;        // Linux 84
            }
        return e switch
        {
            1 => P9Errno.EPERM, 2 => P9Errno.ENOENT, 5 => P9Errno.EIO, 9 => P9Errno.EBADF, 11 => P9Errno.EAGAIN,
            13 => P9Errno.EACCES, 16 => P9Errno.EBUSY, 17 => P9Errno.EEXIST, 18 => P9Errno.EXDEV, 20 => P9Errno.ENOTDIR,
            21 => P9Errno.EISDIR, 22 => P9Errno.EINVAL, 23 => P9Errno.ENFILE, 24 => P9Errno.EMFILE, 27 => P9Errno.EFBIG,
            28 => P9Errno.ENOSPC, 30 => P9Errno.EROFS, 31 => P9Errno.EMLINK, 36 => P9Errno.ENAMETOOLONG,
            39 => P9Errno.ENOTEMPTY, 40 => P9Errno.ELOOP, 75 => P9Errno.EOVERFLOW, 84 => P9Errno.EILSEQ,
            _ => P9Errno.EIO,
        };
    }

    // The errno numbers this code tests for directly. ENOTDIR is 20 on both systems; ELOOP is 40 on
    // Linux and 62 on macOS.
    private const int ErrnoNotDir = 20;
    private static readonly int ErrnoLoop = s_mac ? 62 : 40;

    private static P9Exception Fail() => P9Of(UnixErrno()).Ex();

    /// <summary>A file's status, read the same way whatever the system's status record looks like.</summary>
    private struct RawStat
    {
        public P9FileType Type;
        /// <summary>A regular file (S_IFREG); false for a FIFO, socket, or device, which <see cref="Type"/> also reports as File.</summary>
        public bool Regular;
        public uint Mode, Nlink;
        public ulong Size, Ino, Dev;
        public DateTime ATime, MTime, CTime;
        /// <summary>When the file was made, in nanoseconds since the Unix epoch, or 0 if its file system does not say.</summary>
        public long Born;
    }

    /// <summary>The status of a name under a directory descriptor, never following a link at the name.</summary>
    private static bool StatName(int dirfd, string name, out RawStat r)
    {
        var buf = stackalloc byte[256];
        int rc;
        fixed (byte* p = Z(name))
            rc = s_mac ? MacFstatat(dirfd, p, buf, AT_SYMLINK_NOFOLLOW) : statx(dirfd, p, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS | STATX_BTIME, buf);
        if (rc < 0) { r = default; return false; }
        r = s_mac ? FromStat(buf) : FromStatx(buf);
        return true;
    }

    /// <summary>The status of an open descriptor.</summary>
    private static RawStat StatFd(int fd)
    {
        var buf = stackalloc byte[256];
        int rc;
        if (s_mac) rc = MacFstat(fd, buf);
        else fixed (byte* n = Z("")) rc = statx(fd, n, AT_EMPTY_PATH, STATX_BASIC_STATS | STATX_BTIME, buf);
        if (rc < 0) throw Fail();
        return s_mac ? FromStat(buf) : FromStatx(buf);
    }

    // Linux statx record (the fields used, by offset).
    private static RawStat FromStatx(byte* p)
    {
        var b = new ReadOnlySpan<byte>(p, 256);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(b[28..]);
        ulong devMajor = BinaryPrimitives.ReadUInt32LittleEndian(b[136..]);
        ulong devMinor = BinaryPrimitives.ReadUInt32LittleEndian(b[140..]);
        return new RawStat
        {
            Type = TypeOf(mode),
            Regular = (mode & 0xF000) == 0x8000,
            Mode = (uint)(mode & 0x1FF),
            Nlink = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]),
            Ino = BinaryPrimitives.ReadUInt64LittleEndian(b[32..]),
            Size = BinaryPrimitives.ReadUInt64LittleEndian(b[40..]),
            Dev = ((devMajor & 0xFFFFF000UL) << 32) | ((devMajor & 0xFFFUL) << 8) | ((devMinor & 0xFFFFFF00UL) << 12) | (devMinor & 0xFFUL),
            ATime = StatxTime(b[64..]),
            CTime = StatxTime(b[96..]),
            MTime = StatxTime(b[112..]),
            Born = (BinaryPrimitives.ReadUInt32LittleEndian(b) & STATX_BTIME) != 0
                ? Nanoseconds(BinaryPrimitives.ReadInt64LittleEndian(b[80..]), BinaryPrimitives.ReadUInt32LittleEndian(b[88..])) : 0,
        };
    }

    // macOS struct stat (64-bit inode), by offset: st_dev@0 (i32), st_mode@4 (u16), st_nlink@6 (u16),
    // st_ino@8 (u64), st_atimespec@32, st_mtimespec@48, st_ctimespec@64, st_birthtimespec@80, st_size@96
    // (i64).
    private static RawStat FromStat(byte* p)
    {
        var b = new ReadOnlySpan<byte>(p, 160);
        uint dev = BinaryPrimitives.ReadUInt32LittleEndian(b);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(b[4..]);
        return new RawStat
        {
            Type = TypeOf(mode),
            Regular = (mode & 0xF000) == 0x8000,
            Mode = (uint)(mode & 0x1FF),
            Nlink = BinaryPrimitives.ReadUInt16LittleEndian(b[6..]),
            Ino = BinaryPrimitives.ReadUInt64LittleEndian(b[8..]),
            Size = BinaryPrimitives.ReadUInt64LittleEndian(b[96..]),
            Dev = dev,
            ATime = TimespecTime(b[32..]),
            MTime = TimespecTime(b[48..]),
            CTime = TimespecTime(b[64..]),
            Born = Nanoseconds(BinaryPrimitives.ReadInt64LittleEndian(b[80..]), BinaryPrimitives.ReadInt64LittleEndian(b[88..])),
        };
    }

    private static P9FileType TypeOf(ushort mode) => (mode & 0xF000) switch { 0x4000 => P9FileType.Dir, 0xA000 => P9FileType.Symlink, _ => P9FileType.File };

    private static P9Attr AttrFrom(in RawStat r) => new()
    {
        Type = r.Type,
        Mode = r.Type == P9FileType.Symlink ? 0x1FFu : r.Mode,
        Size = r.Size,
        Nlink = r.Nlink,
        MTime = r.MTime,
        ATime = r.ATime,
        CTime = r.CTime,
        Ino = r.Ino,
        Dev = r.Dev,
        Id = FileId(r.Dev, r.Ino, 0, r.Born),
    };

    private static long Nanoseconds(long sec, long nsec) => unchecked(sec * 1_000_000_000 + nsec);

    private static DateTime StatxTime(ReadOnlySpan<byte> ts)
    {
        long sec = BinaryPrimitives.ReadInt64LittleEndian(ts);
        uint nsec = BinaryPrimitives.ReadUInt32LittleEndian(ts[8..]);
        return DateTime.UnixEpoch.AddTicks(sec * TimeSpan.TicksPerSecond + nsec / 100);
    }

    private static DateTime TimespecTime(ReadOnlySpan<byte> ts)
    {
        long sec = BinaryPrimitives.ReadInt64LittleEndian(ts);
        long nsec = BinaryPrimitives.ReadInt64LittleEndian(ts[8..]);
        return DateTime.UnixEpoch.AddTicks(sec * TimeSpan.TicksPerSecond + nsec / 100);
    }

    /// <summary>Opens the descriptor of the share's root; the real path's links are already resolved.</summary>
    private int OpenRootFd(string real)
    {
        fixed (byte* p = Z(real))
        {
            int fd = openat(AT_FDCWD, p, O_DIR, 0);
            if (fd < 0) throw new DirectoryNotFoundException($"{real}: no such directory");
            return fd;
        }
    }

    /// <summary>
    /// A descriptor of the directory that holds <paramref name="path"/>, opened component by
    /// component from the root and never through a link, and the last component. The caller closes
    /// the descriptor unless it is the root. The root itself ("/") has no parent: EBUSY.
    /// </summary>
    private int Parent(string path, out string name)
    {
        name = "";
        int dirfd = _rootFd;
        if (path == "/") throw P9Errno.EBUSY.Ex();
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            if (p is "." or "..") throw P9Errno.EINVAL.Ex();
            if (P9Server.NameErrno(p) is var ne and not P9Errno.None) throw ne.Ex();
        }
        for (int i = 0; i < parts.Length - 1; i++)
        {
            int next;
            fixed (byte* p = Z(parts[i])) next = openat(dirfd, p, O_DIR | O_NOFOLLOW, 0);
            int err = next < 0 ? UnixErrno() : 0;
            // A directory open refused because the component is a symbolic link is ENOTDIR on Linux and
            // ELOOP on macOS. Tell such a link (changed under the guest, or pointing out of the share)
            // apart from a plain not-a-directory before closing dirfd, which the check needs, and report
            // it as ELOOP either way.
            bool link = next < 0 && (err == ErrnoLoop || (err == ErrnoNotDir && StatName(dirfd, parts[i], out var st) && st.Type == P9FileType.Symlink));
            if (dirfd != _rootFd) close(dirfd);
            if (next < 0) throw (link ? P9Errno.ELOOP : P9Of(err)).Ex();
            dirfd = next;
        }
        name = parts.Length == 0 ? "" : parts[^1];
        return dirfd;
    }

    private void Release(int dirfd)
    {
        if (dirfd < 0 || dirfd == _rootFd) return;
        // close() would overwrite the last error that a caller reads with Fail() after this returns.
        int saved = Marshal.GetLastPInvokeError();
        close(dirfd);
        Marshal.SetLastPInvokeError(saved);
    }

    /// <summary>A descriptor of a directory of the share, walked to as every access is; the caller closes it.</summary>
    internal int OpenDirectoryFd(string path)
    {
        int dirfd = _rootFd, fd;
        string name = ".";
        if (path != "/") dirfd = Parent(path, out name);
        try
        {
            fixed (byte* n = Z(name)) fd = openat(dirfd, n, O_DIR | O_NOFOLLOW, 0);
            if (fd < 0) throw Fail();
        }
        finally { Release(dirfd); }
        return fd;
    }

    // ------------------------------------------------------------------ IP9FileSystem on Unix

    private P9Attr AtStat(string path)
    {
        if (path == "/")
        {
            RawStat root = StatFd(_rootFd);
            return AttrFrom(root);
        }
        int dirfd = Parent(path, out var name);
        try
        {
            if (!StatName(dirfd, name, out var r)) throw Fail();
            return AttrFrom(r);
        }
        finally { Release(dirfd); }
    }

    private List<P9DirEntry> AtReadDir(string path)
    {
        int fd, err = 0;
        if (path == "/")
        {
            fixed (byte* d = Z(".")) fd = openat(_rootFd, d, O_RDONLY | O_DIRECTORY | O_CLOEXEC, 0);
            if (fd < 0) err = UnixErrno();
        }
        else
        {
            int dirfd = Parent(path, out var name);
            try
            {
                fixed (byte* n = Z(name)) fd = openat(dirfd, n, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
                if (fd < 0) err = UnixErrno(); // before Release's close() resets errno
            }
            finally { Release(dirfd); }
        }
        if (fd < 0)
            throw (err == ErrnoNotDir || err == ErrnoLoop ? P9Errno.ENOTDIR : P9Of(err)).Ex(); // a link where a directory should be
        return s_mac ? ReadDirMac(fd) : ReadDirLinux(fd);
    }

    private List<P9DirEntry> ReadDirLinux(int fd)
    {
        try
        {
            var list = new List<P9DirEntry>();
            var buf = new byte[32768];
            while (true)
            {
                nint n;
                fixed (byte* b = buf) n = getdents64(fd, b, (nuint)buf.Length);
                if (n < 0) throw Fail();
                if (n == 0) break;
                int off = 0;
                while (off < n)
                {
                    ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off));
                    ushort reclen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 16));
                    byte dtype = buf[off + 18];
                    var nameSpan = buf.AsSpan(off + 19, reclen - 19);
                    AddEntry(list, fd, nameSpan, dtype, ino);
                    off += reclen;
                }
            }
            return list;
        }
        finally { close(fd); }
    }

    private List<P9DirEntry> ReadDirMac(int fd)
    {
        nint dir = MacFdopendir(fd);
        if (dir == 0) { int e = UnixErrno(); close(fd); throw P9Of(e).Ex(); }
        try
        {
            var list = new List<P9DirEntry>();
            while (true)
            {
                // A null return ends the directory; a mid-stream read error on a freshly opened descriptor
                // is pathological, and errno cannot be cleared before the call from managed code to tell
                // the two apart, so the end is taken to mean the end.
                nint ent = MacReaddir(dir);
                if (ent == 0) break;
                byte* p = (byte*)ent;
                // struct dirent (64-bit inode): d_ino@0 (u64), d_reclen@16 (u16), d_namlen@18 (u16),
                // d_type@20 (u8), d_name@21.
                ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(p, 8));
                ushort namlen = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(p + 18, 2));
                byte dtype = p[20];
                AddEntry(list, fd, new ReadOnlySpan<byte>(p + 21, namlen), dtype, ino);
            }
            return list;
        }
        finally { mac_closedir(dir); } // closes fd too
    }

    private void AddEntry(List<P9DirEntry> list, int dirfd, ReadOnlySpan<byte> nameBytes, byte dtype, ulong ino)
    {
        int z = nameBytes.IndexOf((byte)0);
        string entry = Encoding.UTF8.GetString(z < 0 ? nameBytes : nameBytes[..z]);
        if (entry is "." or "..") return;
        // A name that is not UTF-8 (read back with replacement characters), or that the guest could not
        // name, is left out, as the path-based reader does.
        if (entry.Contains('\uFFFD') || P9Server.NameErrno(entry) != P9Errno.None) return;
        var ptype = dtype switch { 4 => P9FileType.Dir, 10 => P9FileType.Symlink, _ => P9FileType.File };
        // The host's identity of each entry (inode and device), from the directory's descriptor so
        // nothing is reached through a link; an entry that went away meanwhile keeps the directory
        // read's inode and no device.
        ulong dev = 0;
        if (StatName(dirfd, entry, out var r)) { ino = r.Ino; dev = r.Dev; }
        list.Add(new P9DirEntry(entry, ptype, ino, dev));
    }

    private IP9File AtOpen(string path, P9OpenFlags flags)
    {
        int f = flags.Write ? (flags.Read ? O_RDWR : O_WRONLY) : O_RDONLY;
        if (flags.Truncate) f |= O_TRUNC;
        return AtOpenFile(path, f, 0);
    }

    private IP9File AtCreate(string path, uint perm) => AtOpenFile(path, O_CREAT | O_EXCL | O_RDWR, perm & 0x1FF);

    private IP9File AtOpenFile(string path, int flags, uint mode)
    {
        if (path == "/") throw P9Errno.EISDIR.Ex();
        int dirfd = Parent(path, out var name);
        int fd, err = 0;
        // O_NONBLOCK so the open of a FIFO (refused below) does not wait for its other end; a
        // regular file ignores it.
        try
        {
            fixed (byte* n = Z(name)) fd = openat(dirfd, n, flags | O_NOFOLLOW | O_NOCTTY | O_NONBLOCK | O_CLOEXEC, mode);
            if (fd < 0) err = UnixErrno(); // before Release's close() resets errno
        }
        finally { Release(dirfd); }
        if (fd < 0)
            // A symbolic link at the name, refused by O_NOFOLLOW, is ELOOP (Linux 40, macOS 62).
            throw (err == ErrnoLoop ? P9Errno.ELOOP : P9Of(err)).Ex();
        // openat's mode is a C variadic argument, which Apple's arm64 ABI passes on the stack rather than
        // in the register the runtime uses, so the created file's mode is unreliable there. The file was
        // just made exclusively and only this descriptor holds it, so set the mode on the descriptor.
        if (s_mac && (flags & O_CREAT) != 0) fchmod(fd, mode & 0x1FF);
        RawStat r;
        try { r = StatFd(fd); }
        catch { close(fd); throw; }
        if (!r.Regular)
        {
            close(fd);
            // Only regular files are served; a directory is EISDIR, anything else (FIFO, socket,
            // device) EPERM, as the path-based open answers.
            throw (r.Type == P9FileType.Dir ? P9Errno.EISDIR : P9Errno.EPERM).Ex();
        }
        return new AtFile(fd);
    }

    private void AtMkdir(string path, uint perm)
    {
        int dirfd = Parent(path, out var name);
        int r;
        try { fixed (byte* n = Z(name)) r = mkdirat(dirfd, n, perm & 0x1FF); }
        finally { Release(dirfd); }
        if (r < 0) throw Fail();
    }

    private void AtSymlink(string path, string target)
    {
        int dirfd = Parent(path, out var name);
        int r;
        try
        {
            fixed (byte* t = Z(target))
            fixed (byte* n = Z(name))
                r = symlinkat(t, dirfd, n);
        }
        finally { Release(dirfd); }
        if (r < 0) throw Fail();
    }

    private string AtReadlink(string path)
    {
        int dirfd = Parent(path, out var name);
        var buf = new byte[4096];
        nint n;
        try
        {
            fixed (byte* p = Z(name))
            fixed (byte* b = buf)
                n = readlinkat(dirfd, p, b, (nuint)buf.Length);
        }
        finally { Release(dirfd); }
        if (n < 0) throw Fail();
        string target = Encoding.UTF8.GetString(buf, 0, (int)n);
        if (target.Contains('\uFFFD')) throw P9Errno.EILSEQ.Ex();
        return target;
    }

    private void AtRemove(string path, bool dir)
    {
        int dirfd = Parent(path, out var name);
        int r, err = 0;
        try
        {
            fixed (byte* n = Z(name)) r = unlinkat(dirfd, n, dir ? AT_REMOVEDIR : 0);
            if (r < 0)
            {
                err = UnixErrno(); // before StatName below, or Release's close, overwrites it
                // Removing a directory without AT_REMOVEDIR is EISDIR on Linux and the P9 contract, but
                // EPERM on macOS. Translate by the target's type while the descriptor is still open.
                if (s_mac && !dir && err == 1 && StatName(dirfd, name, out var st) && st.Type == P9FileType.Dir)
                    err = 21; // EISDIR
            }
        }
        finally { Release(dirfd); }
        if (r < 0) throw P9Of(err).Ex();
    }

    private void AtRename(string from, string to)
    {
        int fromDir = Parent(from, out var fromName);
        try
        {
            int toDir = Parent(to, out var toName);
            try
            {
                int r;
                fixed (byte* a = Z(fromName))
                fixed (byte* b = Z(toName))
                    r = renameat(fromDir, a, toDir, b);
                if (r < 0) throw Fail();
            }
            finally { Release(toDir); }
        }
        finally { Release(fromDir); }
    }

    private void AtLink(string target, string path)
    {
        int tDir = Parent(target, out var tName);
        try
        {
            int pDir = Parent(path, out var pName);
            try
            {
                int r;
                fixed (byte* a = Z(tName))
                fixed (byte* b = Z(pName))
                    r = linkat(tDir, a, pDir, b, 0); // flags 0: does not follow a link at target
                if (r < 0) throw Fail();
            }
            finally { Release(pDir); }
        }
        finally { Release(tDir); }
    }

    private void AtSetAttr(string path, P9SetAttr attr)
    {
        int dirfd = Parent(path, out var name);
        try
        {
            if (!StatName(dirfd, name, out var r)) throw Fail();
            if (r.Type == P9FileType.Symlink)
            {
                // A link has no mode of its own, and its target is not this request's to change.
                if (attr.Size is not null) throw P9Errno.EINVAL.Ex();
            }
            else
            {
                bool modeFirst = attr.Mode is uint m0 && (m0 & 0x80) != 0 && (attr.Size is null || r.Type != P9FileType.Dir);
                if (modeFirst) AtChmod(dirfd, name, attr.Mode!.Value);
                if (attr.Size is ulong size)
                {
                    int fd;
                    fixed (byte* n = Z(name)) fd = openat(dirfd, n, O_WRONLY | O_NOFOLLOW | O_CLOEXEC, 0);
                    if (fd < 0) throw Fail();
                    try { if (ftruncate(fd, (long)size) < 0) throw Fail(); }
                    finally { close(fd); }
                }
                if (attr.Mode is uint m && !modeFirst) AtChmod(dirfd, name, m);
            }
            if (attr.ATime is not null || attr.MTime is not null)
            {
                long* times = stackalloc long[4];
                Times(attr, times);
                int rc;
                fixed (byte* n = Z(name)) rc = utimensat(dirfd, n, times, AT_SYMLINK_NOFOLLOW);
                if (rc < 0) throw Fail();
            }
        }
        finally { Release(dirfd); }
    }

    private void AtChmod(int dirfd, string name, uint mode)
    {
        int r;
        fixed (byte* n = Z(name)) r = fchmodat(dirfd, n, mode & 0xFFF, 0);
        if (r < 0) throw Fail();
    }

    /// <summary>The two times of utimensat and futimens; one the request does not change is left as it is.</summary>
    private static void Times(in P9SetAttr attr, long* times)
    {
        // UTIME_OMIT differs: macOS -2, Linux (1<<30)-2. The Linux value fed to macOS was taken as
        // a literal nanosecond count, so the "unchanged" time was overwritten with ~1.07 s.
        long UTIME_OMIT = s_mac ? -2L : (1L << 30) - 2;
        (times[0], times[1]) = attr.ATime is DateTime at ? ToTimespec(at) : (0, UTIME_OMIT);
        (times[2], times[3]) = attr.MTime is DateTime mt ? ToTimespec(mt) : (0, UTIME_OMIT);
    }

    private static (long Sec, long Nsec) ToTimespec(DateTime t)
    {
        long ticks = t.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks;
        long sec = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0) { sec--; rem += TimeSpan.TicksPerSecond; }
        return (sec, rem * 100);
    }

    /// <summary>An open regular file held by its descriptor: positional reads and writes that survive a rename or removal of the name.</summary>
    private sealed class AtFile(int fd) : IP9File
    {
        private int _fd = fd;

        /// <summary>The descriptor, or EBADF once disposed (so a use after dispose never hits a reused number).</summary>
        private int Fd() => _fd >= 0 ? _fd : throw P9Errno.EBADF.Ex();

        public int ReadAt(Span<byte> buffer, long offset)
        {
            int d = Fd(), total = 0;
            while (total < buffer.Length)
            {
                nint n;
                fixed (byte* b = buffer[total..]) n = pread(d, b, (nuint)(buffer.Length - total), offset + total);
                if (n < 0) throw Fail();
                if (n == 0) break;
                total += (int)n;
            }
            return total;
        }

        public int WriteAt(ReadOnlySpan<byte> data, long offset)
        {
            int d = Fd(), total = 0;
            while (total < data.Length)
            {
                nint n;
                fixed (byte* b = data[total..]) n = pwrite(d, b, (nuint)(data.Length - total), offset + total);
                if (n < 0) throw Fail();
                if (n == 0) break;
                total += (int)n;
            }
            return total;
        }

        public P9Attr Stat() => AttrFrom(StatFd(Fd()));

        public void Truncate(ulong size)
        {
            int d = Fd();
            if (size > long.MaxValue) throw P9Errno.EFBIG.Ex();
            if (ftruncate(d, (long)size) < 0) throw Fail();
        }

        public void SetAttr(P9SetAttr attr)
        {
            int d = Fd();
            if (attr.Mode is uint mode && fchmod(d, mode & 0xFFF) < 0) throw Fail();
            if (attr.ATime is null && attr.MTime is null) return;
            long* times = stackalloc long[4];
            Times(attr, times);
            if (futimens(d, times) < 0) throw Fail();
        }

        public void Sync()
        {
            if (fsync(Fd()) < 0) throw Fail();
        }

        public void Dispose()
        {
            int d = Interlocked.Exchange(ref _fd, -1);
            if (d >= 0) close(d);
        }
    }
}
