// The Linux part of HostDirFs. .NET has no os.Root, so the path-based walk in HostDirFs.cs
// re-resolves a path by string on every call: a component checked as a directory can be a
// symbolic link to somewhere else by the time the operation acts on it, so a second mount of the
// same writable directory could lead an operation out of the share. On Linux every access instead
// walks from a descriptor of the root, opening each component with openat and O_NOFOLLOW so a
// link is never followed, and acts on the last component with the matching *at call relative to
// its parent's descriptor. Nothing outside the root can be reached, even when what is under it
// changes while the guest runs, as go-linux's os.Root guarantees. (macOS and Windows still use the
// path-based walk in HostDirFs.cs.)
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace CsLinux;

internal sealed unsafe partial class HostDirFs
{
    /// <summary>A descriptor of the share's root (O_PATH), or -1 off Linux. Every access walks from it.</summary>
    private readonly int _rootFd = -1;

    // O_DIRECTORY and O_NOFOLLOW differ between arm/arm64 and the generic (x86/x64) asm-generic ABI.
    private static readonly bool s_arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
    private const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_CREAT = 0x40, O_EXCL = 0x80, O_TRUNC = 0x200;
    private const int O_NOCTTY = 0x100, O_CLOEXEC = 0x80000, O_PATH = 0x200000, O_NONBLOCK = 0x800;
    private static readonly int O_DIRECTORY = s_arm ? 0x4000 : 0x10000;
    private static readonly int O_NOFOLLOW = s_arm ? 0x8000 : 0x20000;
    private const int AT_SYMLINK_NOFOLLOW = 0x100, AT_REMOVEDIR = 0x200, AT_EMPTY_PATH = 0x1000;
    private const uint STATX_BASIC_STATS = 0x7FF;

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
    [DllImport("libc", SetLastError = true)] private static extern int statx(int dirfd, byte* path, int flags, uint mask, byte* buf);
    [DllImport("libc", SetLastError = true)] private static extern nint getdents64(int fd, byte* buf, nuint count);

    private static byte[] Z(ReadOnlySpan<char> s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    private static int LinuxErrno() => Marshal.GetLastPInvokeError();

    /// <summary>The P9 error of a Linux errno (the same numbers on x64 and arm64).</summary>
    private static P9Errno P9Of(int e) => e switch
    {
        1 => P9Errno.EPERM, 2 => P9Errno.ENOENT, 5 => P9Errno.EIO, 9 => P9Errno.EBADF, 11 => P9Errno.EAGAIN,
        13 => P9Errno.EACCES, 16 => P9Errno.EBUSY, 17 => P9Errno.EEXIST, 18 => P9Errno.EXDEV, 20 => P9Errno.ENOTDIR,
        21 => P9Errno.EISDIR, 22 => P9Errno.EINVAL, 23 => P9Errno.ENFILE, 24 => P9Errno.EMFILE, 27 => P9Errno.EFBIG,
        28 => P9Errno.ENOSPC, 30 => P9Errno.EROFS, 31 => P9Errno.EMLINK, 36 => P9Errno.ENAMETOOLONG,
        39 => P9Errno.ENOTEMPTY, 40 => P9Errno.ELOOP, 75 => P9Errno.EOVERFLOW, 84 => P9Errno.EILSEQ,
        _ => P9Errno.EIO,
    };

    private static P9Exception Fail() => P9Of(LinuxErrno()).Ex();

    /// <summary>Opens the O_PATH descriptor of the share's root; the real path's links are already resolved.</summary>
    private int OpenRootFd(string real)
    {
        fixed (byte* p = Z(real))
        {
            int fd = openat(-100 /* AT_FDCWD */, p, O_PATH | O_DIRECTORY | O_CLOEXEC, 0);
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
            fixed (byte* p = Z(parts[i])) next = openat(dirfd, p, O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
            int err = next < 0 ? LinuxErrno() : 0;
            if (dirfd != _rootFd) close(dirfd);
            if (next < 0)
            {
                // Linux answers a link opened with O_DIRECTORY | O_NOFOLLOW with ENOTDIR; tell a link
                // on the way (changed under the guest, or pointing out of the share) as ELOOP.
                if (err == 20 && StatAt(dirfd == _rootFd ? _rootFd : -1, parts[i], out var st, dirfd) is { } t && t && st == P9FileType.Symlink)
                    throw P9Errno.ELOOP.Ex();
                throw P9Of(err).Ex();
            }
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

    private bool? StatAt(int _, string name, out P9FileType type, int dirfd)
    {
        type = P9FileType.File;
        var buf = stackalloc byte[256];
        int r;
        fixed (byte* p = Z(name)) r = statx(dirfd, p, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, buf);
        if (r < 0) return false;
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(buf + 28, 2));
        type = (mode & 0xF000) switch { 0x4000 => P9FileType.Dir, 0xA000 => P9FileType.Symlink, _ => P9FileType.File };
        return true;
    }

    // ------------------------------------------------------------------ IP9FileSystem on Linux

    private P9Attr AtStat(string path)
    {
        var buf = stackalloc byte[256];
        int r;
        if (path == "/")
        {
            fixed (byte* n = Z("")) r = statx(_rootFd, n, AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH, STATX_BASIC_STATS, buf);
            if (r < 0) throw Fail();
        }
        else
        {
            int dirfd = Parent(path, out var name);
            try
            {
                fixed (byte* n = Z(name)) r = statx(dirfd, n, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, buf);
            }
            finally { Release(dirfd); }
            if (r < 0) throw Fail();
        }
        return AttrFromStatx(new ReadOnlySpan<byte>(buf, 256));
    }

    private static P9Attr AttrFromStatx(ReadOnlySpan<byte> b)
    {
        uint nlink = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(b[28..]);
        ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(b[32..]);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(b[40..]);
        ulong devMajor = BinaryPrimitives.ReadUInt32LittleEndian(b[136..]);
        ulong devMinor = BinaryPrimitives.ReadUInt32LittleEndian(b[140..]);
        ulong dev = ((devMajor & 0xFFFFF000UL) << 32) | ((devMajor & 0xFFFUL) << 8) | ((devMinor & 0xFFFFFF00UL) << 12) | (devMinor & 0xFFUL);
        var type = (mode & 0xF000) switch { 0x4000 => P9FileType.Dir, 0xA000 => P9FileType.Symlink, _ => P9FileType.File };
        var a = new P9Attr
        {
            Type = type,
            Mode = type == P9FileType.Symlink ? 0x1FFu : (uint)(mode & 0x1FF),
            Size = size,
            Nlink = nlink,
            MTime = StatxTime(b[112..]),
            ATime = StatxTime(b[64..]),
            CTime = StatxTime(b[96..]),
            Ino = ino,
            Dev = dev,
        };
        return a;
    }

    private static DateTime StatxTime(ReadOnlySpan<byte> ts)
    {
        long sec = BinaryPrimitives.ReadInt64LittleEndian(ts);
        uint nsec = BinaryPrimitives.ReadUInt32LittleEndian(ts[8..]);
        return DateTime.UnixEpoch.AddTicks(sec * TimeSpan.TicksPerSecond + nsec / 100);
    }

    private List<P9DirEntry> AtReadDir(string path)
    {
        int fd, err = 0;
        if (path == "/")
        {
            fixed (byte* d = Z(".")) fd = openat(_rootFd, d, O_RDONLY | O_DIRECTORY | O_CLOEXEC, 0);
            if (fd < 0) err = LinuxErrno();
        }
        else
        {
            int dirfd = Parent(path, out var name);
            try
            {
                fixed (byte* n = Z(name)) fd = openat(dirfd, n, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
                if (fd < 0) err = LinuxErrno(); // before Release's close() resets errno
            }
            finally { Release(dirfd); }
        }
        if (fd < 0)
            throw (err == 20 ? P9Errno.ENOTDIR : P9Of(err)).Ex(); // a link where a directory should be
        try
        {
            var list = new List<P9DirEntry>();
            var buf = new byte[32768];
            byte* sb = stackalloc byte[256];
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
                    int z = nameSpan.IndexOf((byte)0);
                    string entry = Encoding.UTF8.GetString(z < 0 ? nameSpan : nameSpan[..z]);
                    off += reclen;
                    if (entry is "." or "..") continue;
                    // A name that is not UTF-8 (read back with replacement characters), or that the
                    // guest could not name, is left out, as the path-based reader does.
                    if (entry.Contains('\uFFFD') || P9Server.NameErrno(entry) != P9Errno.None) continue;
                    var ptype = dtype switch { 4 => P9FileType.Dir, 10 => P9FileType.Symlink, _ => P9FileType.File };
                    // The host's identity of each entry (inode and device), from the directory's
                    // descriptor so nothing is reached through a link; an entry that went away
                    // meanwhile keeps getdents' inode and no device.
                    ulong dev = 0;
                    int sr;
                    fixed (byte* en = Z(entry)) sr = statx(fd, en, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, sb);
                    if (sr == 0)
                    {
                        ino = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(sb + 32, 8));
                        ulong major = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(sb + 136, 4));
                        ulong minor = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(sb + 140, 4));
                        dev = ((major & 0xFFFFF000UL) << 32) | ((major & 0xFFFUL) << 8) | ((minor & 0xFFFFFF00UL) << 12) | (minor & 0xFFUL);
                    }
                    list.Add(new P9DirEntry(entry, ptype, ino, dev));
                }
            }
            return list;
        }
        finally { close(fd); }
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
            if (fd < 0) err = LinuxErrno(); // before Release's close() resets errno
        }
        finally { Release(dirfd); }
        if (fd < 0)
            // A symbolic link at the name, refused by O_NOFOLLOW, is ELOOP.
            throw (err == 40 ? P9Errno.ELOOP : P9Of(err)).Ex();
        var buf = stackalloc byte[256];
        int r;
        fixed (byte* n = Z("")) r = statx(fd, n, AT_EMPTY_PATH, STATX_BASIC_STATS, buf);
        if (r < 0) { int e = LinuxErrno(); close(fd); throw P9Of(e).Ex(); }
        ushort m = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(buf + 28, 2));
        if ((m & 0xF000) != 0x8000)
        {
            close(fd);
            // Only regular files are served; a directory is EISDIR, anything else (FIFO, socket,
            // device) EPERM, as the path-based open answers.
            throw ((m & 0xF000) == 0x4000 ? P9Errno.EISDIR : P9Errno.EPERM).Ex();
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
        int r;
        try { fixed (byte* n = Z(name)) r = unlinkat(dirfd, n, dir ? AT_REMOVEDIR : 0); }
        finally { Release(dirfd); }
        if (r < 0) throw Fail();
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
            if (StatAt(0, name, out var type, dirfd) is not true) throw Fail();
            if (type == P9FileType.Symlink)
            {
                // A link has no mode of its own on Linux, and its target is not this request's to change.
                if (attr.Size is not null) throw P9Errno.EINVAL.Ex();
            }
            else
            {
                bool modeFirst = attr.Mode is uint m0 && (m0 & 0x80) != 0 && (attr.Size is null || type != P9FileType.Dir);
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
                const long UTIME_OMIT = (1L << 30) - 2;
                long* times = stackalloc long[4];
                (times[0], times[1]) = attr.ATime is DateTime at ? ToTimespec(at) : (0, UTIME_OMIT);
                (times[2], times[3]) = attr.MTime is DateTime mt ? ToTimespec(mt) : (0, UTIME_OMIT);
                int r;
                fixed (byte* n = Z(name)) r = utimensat(dirfd, n, times, AT_SYMLINK_NOFOLLOW);
                if (r < 0) throw Fail();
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

        public P9Attr Stat()
        {
            int d = Fd();
            var buf = stackalloc byte[256];
            int r;
            fixed (byte* n = Z("")) r = statx(d, n, AT_EMPTY_PATH, STATX_BASIC_STATS, buf);
            if (r < 0) throw Fail();
            return AttrFromStatx(new ReadOnlySpan<byte>(buf, 256));
        }

        public void Truncate(ulong size)
        {
            int d = Fd();
            if (size > long.MaxValue) throw P9Errno.EFBIG.Ex();
            if (ftruncate(d, (long)size) < 0) throw Fail();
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
