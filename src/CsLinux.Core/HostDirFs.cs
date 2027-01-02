// A port of go-linux's internal/hostfs (dir.go, attr.go, identity_unix.go, statfs_unix.go; MIT,
// Copyright (c) goccy): a host directory as a file system for the 9P server.
//
// go-linux confines every access with Go's os.Root. .NET has no such API, so this port walks
// each path one name at a time from the directory and refuses to go through a symbolic link
// (ELOOP), whoever made it; on Linux it also checks, after every open, that the descriptor is
// the file the name names inside the directory (/proc/self/fd), so a link swapped in between
// the check and the open is refused too.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CsLinux;

/// <summary>
/// A host directory as a file system for the guest. No path leads outside the directory: not
/// through "..", and not through a symbolic link.
/// </summary>
/// <remarks>
/// Symbolic links are listed and read as links and never followed here: the guest resolves them
/// itself, inside its own tree. Permission bits, sizes and times are the host's. On Unix a file's
/// identity is the host's device and inode; .NET exposes no link counts, so a file shows one link.
/// On Windows only the read-only attribute stands for the permission bits.
/// </remarks>
internal sealed partial class HostDirFs : IP9FileSystem
{
    private static readonly char Sep = Path.DirectorySeparatorChar;
    private readonly string _root;

    /// <summary>Opens the host directory at path: its real path, symbolic links of the path resolved.</summary>
    public HostDirFs(string path)
    {
        string full = Path.GetFullPath(path);
        var info = new DirectoryInfo(full);
        if (!info.Exists) throw new DirectoryNotFoundException($"{path}: no such directory");
        _root = RealPath(full);
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException($"{path}: no such directory");
        // On Linux and macOS every access walks from this descriptor with openat/O_NOFOLLOW
        // (HostDirFs.UnixAt.cs), so a component swapped to a symbolic link while the guest runs can
        // never lead out of the share.
        // Windows has no openat; it walks from a handle to the root with NtCreateFile instead
        // (HostDirFs.WindowsAt.cs), equally race-free.
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) _rootFd = OpenRootFd(_root);
        else if (OperatingSystem.IsWindows()) _rootHandle = OpenRootHandleWin(_root);
        if (OperatingSystem.IsMacOS()) NoteVolumeMac(_rootFd);
        else if (OperatingSystem.IsWindows()) NoteVolumeWin(_rootHandle);
    }

    /// <summary>
    /// Whether each volume met so far is of a kind not known to give the number of a removed file to a new one
    /// (<see cref="P9FileId.NumberIsEnough"/>). One met inside the share of another volume is not
    /// asked, and stays that way when it is shared itself: its files keep their ids.
    /// </summary>
    private static readonly ConcurrentDictionary<ulong, bool> s_numbersOnce = new();

    private static P9FileId FileId(ulong dev, ulong ino, ulong inoHigh, long born) =>
        new(dev, ino, inoHigh, s_numbersOnce.GetOrAdd(dev, false) ? P9FileId.NumberIsEnough : born);

    private static void NoteVolume(ulong dev, bool numbersOnce)
    {
        if (numbersOnce) s_numbersOnce.TryAdd(dev, true);
        else s_numbersOnce[dev] = false;
    }

    ~HostDirFs()
    {
        if (_rootFd >= 0) close(_rootFd);
        if (_rootHandle != -1) NtClose(_rootHandle);
    }

    public string Root => _root;

    /// <summary>
    /// Why a guest cannot make symbolic links in a share of this host, or null: on Windows, which gives
    /// the right to only some users, asked by making one in the directory for temporary files.
    /// </summary>
    internal static HostFeatureLack? WhyNoSymlinks()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var share = new HostDirFs(Path.GetTempPath());
            string link = $"cslinux-{Guid.NewGuid():N}";
            share.Symlink(link, "target");
            share.Remove(link, dir: false);
            return null;
        }
        catch (P9Exception e)
        {
            return HostFeatureLack.NeedsSetup($"Windows lets this user make no symbolic links ({e.Message})", "turn on Developer Mode, or run as an administrator");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return HostFeatureLack.NeedsSetup($"no symbolic link could be made to try it ({e.Message})", null);
        }
    }

    /// <summary>A path with every symbolic link in it resolved.</summary>
    private static string RealPath(string full)
    {
        string? rootPart = Path.GetPathRoot(full);
        string current = rootPart ?? "";
        var parts = full[current.Length..].Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        var pending = new Stack<string>(parts.Reverse());
        int links = 0;
        while (pending.Count > 0)
        {
            string name = pending.Pop();
            if (name == ".") continue;
            if (name == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            string next = Path.Join(current, name);
            var target = new FileInfo(next).LinkTarget;
            if (target is null)
            {
                current = next;
                continue;
            }
            if (++links > 40) throw new IOException($"{full}: too many levels of symbolic links");
            string resolved = Path.IsPathRooted(target) ? target : Path.Join(current, target);
            string? r = Path.GetPathRoot(resolved);
            current = r ?? "";
            foreach (var p in resolved[current.Length..].Split(Sep, StringSplitOptions.RemoveEmptyEntries).Reverse()) pending.Push(p);
        }
        return current;
    }

    /// <summary>
    /// The host path of a server path ("/" or "/a/b"), with every directory on the way checked:
    /// it exists, is a directory, and is not a symbolic link. The last name is not checked.
    /// </summary>
    private string Local(string path)
    {
        if (path == "/") return _root;
        var names = path.AsSpan(1);
        string current = _root;
        while (true)
        {
            int slash = names.IndexOf('/');
            var name = slash < 0 ? names : names[..slash];
            if (name.IsEmpty || name is "." or ".." || !KeptAsNamed(name)) throw P9Errno.EINVAL.Ex();
            string next = Path.Join(current, name);
            if (slash < 0) return next;
            var info = new FileInfo(next);
            var attrs = info.Attributes;
            if ((int)attrs == -1) throw P9Errno.ENOENT.Ex();
            if (info.LinkTarget is not null) throw P9Errno.ELOOP.Ex();
            if ((attrs & FileAttributes.Directory) == 0) throw P9Errno.ENOTDIR.Ex();
            current = next;
            names = names[(slash + 1)..];
        }
    }

    /// <summary>
    /// Whether the host keeps a name as it is. Windows cannot store a backslash or a colon in a
    /// name, and drops a trailing dot or space.
    /// </summary>
    private static bool KeptAsNamed(ReadOnlySpan<char> name)
    {
        if (!OperatingSystem.IsWindows()) return true;
        return name.IndexOfAny('\\', ':') < 0 && name[^1] is not ('.' or ' ');
    }

    /// <summary>What is at a host path, a link as the link, or null if nothing is there.</summary>
    private static FileSystemInfo? Lstat(string local)
    {
        var info = new FileInfo(local);
        var attrs = info.Attributes;
        if ((int)attrs == -1) return null;
        if (info.LinkTarget is null && (attrs & FileAttributes.Directory) != 0) return new DirectoryInfo(local);
        return info;
    }

    private static FileSystemInfo LstatOrThrow(string local) => Lstat(local) ?? throw P9Errno.ENOENT.Ex();

    private static P9FileType TypeOf(FileSystemInfo fi)
    {
        if (fi.LinkTarget is not null) return P9FileType.Symlink;
        return (fi.Attributes & FileAttributes.Directory) != 0 ? P9FileType.Dir : P9FileType.File;
    }

    /// <summary>
    /// A file's attributes as the guest sees them. The set-id and sticky bits of a host file are
    /// not passed on.
    /// </summary>
    private static P9Attr AttrOf(FileSystemInfo fi)
    {
        var type = TypeOf(fi);
        var a = new P9Attr
        {
            Type = type,
            MTime = fi.LastWriteTimeUtc,
            ATime = fi.LastAccessTimeUtc,
        };
        switch (type)
        {
            case P9FileType.Symlink:
                a.Mode = 0x1FF; // 0o777: a link has no mode of its own on Linux
                a.Size = (ulong)Encoding.UTF8.GetByteCount(fi.LinkTarget!);
                break;
            case P9FileType.File:
                a.Mode = ModeOf(fi);
                a.Size = (ulong)Math.Max(((FileInfo)fi).Length, 0);
                break;
            default:
                a.Mode = ModeOf(fi);
                break;
        }
        return a;
    }

    private static uint ModeOf(FileSystemInfo fi)
    {
        if (OperatingSystem.IsWindows()) return WindowsMode((fi.Attributes & FileAttributes.ReadOnly) != 0);
        return (uint)fi.UnixFileMode & 0x1FF;
    }

    /// <summary>
    /// Windows keeps only whether a file can be written: every file is readable and executable by
    /// all, and writable by all unless it is read-only.
    /// </summary>
    private static uint WindowsMode(bool readOnly) => readOnly ? 0x16Du /* 0o555 */ : 0x1FFu /* 0o777 */;

    public P9Attr Stat(string path)
    {
        if (_rootFd >= 0) return AtStat(path);
        if (UseWin) return WinStat(path);
        string local = Local(path);
        var a = AttrOf(LstatOrThrow(local));
        (a.Ino, a.Dev) = Identity(local);
        return a;
    }

    /// <summary>The host's inode and device of what is at a host path (0 where .NET tells none: Windows).</summary>
    private static (ulong Ino, ulong Dev) Identity(string local)
    {
        if (OperatingSystem.IsWindows() || Posix.LStat(local, out var st) != 0) return (0, 0);
        return ((ulong)st.Ino, (ulong)st.Dev);
    }

    public List<P9DirEntry> ReadDir(string path)
    {
        if (_rootFd >= 0) return AtReadDir(path);
        if (UseWin) return WinReadDir(path);
        string local = Local(path);
        var fi = LstatOrThrow(local);
        if (TypeOf(fi) != P9FileType.Dir) throw P9Errno.ENOTDIR.Ex();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };
        var list = new List<P9DirEntry>();
        foreach (var e in ((DirectoryInfo)fi).EnumerateFileSystemInfos("*", options))
        {
            // A name that is not UTF-8 (read back with replacement characters), or that the host
            // would read as another, is left out: the guest could not name it.
            string name = e.Name;
            if (name.Contains('�') || !KeptAsNamed(name) || P9Server.NameErrno(name) != P9Errno.None) continue;
            P9FileType type;
            try
            {
                type = TypeOf(e);
            }
            catch (IOException)
            {
                continue; // it went away while the directory was read
            }
            var (ino, dev) = Identity(e.FullName);
            list.Add(new P9DirEntry(name, type, ino, dev));
        }
        return list;
    }

    /// <summary>Opens a regular file; anything else refuses.</summary>
    private HostFile OpenFile(string path, FileMode mode, FileAccess access, bool truncate, uint perm = 0)
    {
        string local = Local(path);
        if (mode != FileMode.CreateNew)
        {
            var fi = LstatOrThrow(local);
            switch (TypeOf(fi))
            {
                case P9FileType.Dir: throw P9Errno.EISDIR.Ex();
                case P9FileType.Symlink: throw P9Errno.ELOOP.Ex();
            }
            // A FIFO, socket or device is no file to serve, and the open of a FIFO would wait for
            // its other end, holding up the mount.
            if (!OperatingSystem.IsWindows() && Posix.LStat(local, out var st) == 0 && (st.Mode & Posix.TypeMask) != Posix.TypeRegular)
                throw P9Errno.EPERM.Ex();
        }
        else if (Lstat(local) is not null)
        {
            // O_EXCL: a dangling link at the name counts as the name existing.
            throw P9Errno.EEXIST.Ex();
        }
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (mode == FileMode.CreateNew && !OperatingSystem.IsWindows()) options.UnixCreateMode = (UnixFileMode)(perm & 0x1FF);
        var stream = new FileStream(local, options);
        try
        {
            // The open may have gone through a link put at the name, or into a directory on the
            // way, since the check: the descriptor must be the name's own file.
            if (OperatingSystem.IsLinux())
            {
                string? opened = new FileInfo($"/proc/self/fd/{stream.SafeFileHandle.DangerousGetHandle()}").LinkTarget;
                if (opened is not null && opened != local) throw P9Errno.ELOOP.Ex();
            }
            if (mode == FileMode.CreateNew && OperatingSystem.IsWindows() && (perm & 0x80) == 0)
                File.SetAttributes(stream.SafeFileHandle, File.GetAttributes(stream.SafeFileHandle) | FileAttributes.ReadOnly);
            if (truncate) RandomAccess.SetLength(stream.SafeFileHandle, 0);
            return new HostFile(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Opens a regular file. Append is the guest's business: its kernel places each write at the end.</summary>
    public IP9File Open(string path, P9OpenFlags flags)
    {
        if (_rootFd >= 0) return AtOpen(path, flags);
        if (UseWin) return WinOpen(path, flags);
        var access = flags.Write ? (flags.Read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
        return OpenFile(path, FileMode.Open, access, flags.Truncate);
    }

    public IP9File Create(string path, uint perm) => _rootFd >= 0 ? AtCreate(path, perm) : UseWin ? WinCreate(path, perm) : OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite, false, perm);

    public void Mkdir(string path, uint perm)
    {
        if (_rootFd >= 0) { AtMkdir(path, perm); return; }
        if (UseWin) { WinMkdir(path, perm); return; }
        string local = Local(path);
        // Directory.CreateDirectory makes parents and accepts an existing directory: mkdir does neither.
        if (Lstat(local) is not null) throw P9Errno.EEXIST.Ex();
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(local);
        else Directory.CreateDirectory(local, (UnixFileMode)(perm & 0x1FF));
    }

    /// <summary>
    /// Stores the target with the host's separator, so that the host can follow the link too. A
    /// target the host would read as another is refused: on Windows one with a backslash in it,
    /// or one that starts as a drive does.
    /// </summary>
    public void Symlink(string path, string target)
    {
        if (_rootFd >= 0) { AtSymlink(path, target); return; }
        if (UseWin) { WinSymlink(path, target); return; }
        string local = Local(path);
        if (OperatingSystem.IsWindows() && (target.Contains('\\') || (target.Length >= 2 && target[1] == ':')))
            throw P9Errno.EINVAL.Ex();
        if (Lstat(local) is not null) throw P9Errno.EEXIST.Ex();
        File.CreateSymbolicLink(local, target.Replace('/', Sep));
    }

    /// <summary>The target of the link as the guest reads it: with slashes, whatever separator the host stores.</summary>
    public string Readlink(string path)
    {
        if (_rootFd >= 0) return AtReadlink(path);
        if (UseWin) return WinReadlink(path);
        var fi = LstatOrThrow(Local(path));
        string? target = fi.LinkTarget;
        if (target is null) throw P9Errno.EINVAL.Ex();
        if (target.Contains('�')) throw P9Errno.EILSEQ.Ex();
        return Sep == '/' ? target : target.Replace(Sep, '/');
    }

    public void Remove(string path, bool dir)
    {
        if (_rootFd >= 0) { AtRemove(path, dir); return; }
        if (UseWin) { WinRemove(path, dir); return; }
        string local = Local(path);
        var type = TypeOf(LstatOrThrow(local));
        bool isDir = type == P9FileType.Dir;
        if (dir && !isDir) throw P9Errno.ENOTDIR.Ex();
        if (!dir && isDir) throw P9Errno.EISDIR.Ex();
        if (isDir) Directory.Delete(local, recursive: false);
        else if (type == P9FileType.Symlink && OperatingSystem.IsWindows() && (File.GetAttributes(local) & FileAttributes.Directory) != 0)
            Directory.Delete(local); // a directory link of Windows
        else
        {
            // On Linux unlink in a writable directory succeeds whatever the file's own mode; on
            // Windows a read-only file refuses deletion, so its read-only bit is cleared first.
            if (OperatingSystem.IsWindows())
            {
                var a = File.GetAttributes(local);
                if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(local, a & ~FileAttributes.ReadOnly);
            }
            File.Delete(local);
        }
    }

    public void Rename(string from, string to)
    {
        if (_rootFd >= 0) { AtRename(from, to); return; }
        if (UseWin) { WinRename(from, to); return; }
        string oldLocal = Local(from), newLocal = Local(to);
        if (!OperatingSystem.IsWindows())
        {
            // POSIX rename: atomic, replaces a file or an empty directory, never follows a link.
            if (Posix.Rename(oldLocal, newLocal) != 0) throw P9Errors.LastPInvoke();
            return;
        }
        var source = TypeOf(LstatOrThrow(oldLocal));
        var dest = Lstat(newLocal);
        if (source == P9FileType.Dir)
        {
            if (dest is not null)
            {
                if (TypeOf(dest) != P9FileType.Dir) throw P9Errno.ENOTDIR.Ex();
                Directory.Delete(newLocal, recursive: false); // ENOTEMPTY unless empty
            }
            Directory.Move(oldLocal, newLocal);
            return;
        }
        if (dest is not null && TypeOf(dest) == P9FileType.Dir) throw P9Errno.EISDIR.Ex();
        File.Move(oldLocal, newLocal, overwrite: true);
    }

    public void Link(string target, string path)
    {
        if (_rootFd >= 0) { AtLink(target, path); return; }
        if (UseWin) { WinLink(target, path); return; }
        string oldLocal = Local(target), newLocal = Local(path);
        if (TypeOf(LstatOrThrow(oldLocal)) != P9FileType.File) throw P9Errno.EPERM.Ex();
        if (OperatingSystem.IsWindows())
        {
            // File.CreateHardLink (.NET 11+) takes no errno, so the name's prior existence, which
            // linkat reports as EEXIST, is checked here first.
            if (Lstat(newLocal) is not null) throw P9Errno.EEXIST.Ex();
            File.CreateHardLink(newLocal, oldLocal);
            return;
        }
        // link(2) does not follow a link at oldpath, which is what the guest's linkat expects.
        if (Posix.Link(oldLocal, newLocal) != 0) throw P9Errors.LastPInvoke();
    }

    public void SetAttr(string path, P9SetAttr attr)
    {
        if (_rootFd >= 0) { AtSetAttr(path, attr); return; }
        if (UseWin) { WinSetAttr(path, attr); return; }
        string local = Local(path);
        var fi = LstatOrThrow(local);
        if (TypeOf(fi) == P9FileType.Symlink)
        {
            // A link has no mode of its own on Linux, and its target is not this request's to change.
            if (attr.Size is not null) throw P9Errno.EINVAL.Ex();
            return;
        }
        // A mode that grants the owner write is set before the size, so that making a read-only file
        // writable and resizing it in one request works; one that takes write away is set after, so
        // that the open for writing still can.
        bool modeFirst = attr.Mode is uint m && (m & 0x80) != 0 && (attr.Size is null || TypeOf(fi) != P9FileType.Dir);
        if (modeFirst) SetMode(local, attr.Mode!.Value);
        if (attr.Size is ulong size)
        {
            using var f = OpenFile(path, FileMode.Open, FileAccess.Write, false);
            f.Truncate(size);
        }
        if (attr.Mode is uint mode && !modeFirst) SetMode(local, mode);
        bool isDir = TypeOf(fi) == P9FileType.Dir;
        if (attr.ATime is DateTime atime)
        {
            if (isDir) Directory.SetLastAccessTimeUtc(local, atime);
            else File.SetLastAccessTimeUtc(local, atime);
        }
        if (attr.MTime is DateTime mtime)
        {
            if (isDir) Directory.SetLastWriteTimeUtc(local, mtime);
            else File.SetLastWriteTimeUtc(local, mtime);
        }
    }

    private static void SetMode(string local, uint mode)
    {
        if (OperatingSystem.IsWindows())
        {
            // The owner's write bit sets or clears read-only; the rest is dropped.
            var attrs = File.GetAttributes(local);
            File.SetAttributes(local, (mode & 0x80) != 0 ? attrs & ~FileAttributes.ReadOnly : attrs | FileAttributes.ReadOnly);
        }
        else
        {
            File.SetUnixFileMode(local, (UnixFileMode)(mode & 0xFFF));
        }
    }

    public P9StatFs StatFs()
    {
        if (!Directory.Exists(_root)) throw P9Errno.ENOENT.Ex();
        try
        {
            var d = new DriveInfo(_root);
            const uint block = 4096;
            return new P9StatFs(block, (ulong)d.TotalSize / block, (ulong)d.TotalFreeSpace / block, (ulong)d.AvailableFreeSpace / block, 0, 0);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>An open host file: positional reads and writes on one descriptor, which survives a rename or removal of the name.</summary>
    private sealed class HostFile(FileStream stream) : IP9File
    {
        private SafeFileHandle Handle => stream.SafeFileHandle;

        public int ReadAt(Span<byte> buffer, long offset)
        {
            try
            {
                int total = 0;
                while (total < buffer.Length)
                {
                    int n = RandomAccess.Read(Handle, buffer[total..], offset + total);
                    if (n == 0) break;
                    total += n;
                }
                return total;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or NotSupportedException)
            {
                // A file not opened for reading: EBADF, as on Linux.
                throw P9Errno.EBADF.Ex();
            }
        }

        public int WriteAt(ReadOnlySpan<byte> data, long offset)
        {
            try
            {
                RandomAccess.Write(Handle, data, offset);
                return data.Length;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or NotSupportedException)
            {
                // A file not opened for writing: EBADF, as on Linux.
                throw P9Errno.EBADF.Ex();
            }
        }

        public P9Attr Stat()
        {
            var a = new P9Attr
            {
                Type = P9FileType.File,
                Size = (ulong)Math.Max(RandomAccess.GetLength(Handle), 0),
                MTime = File.GetLastWriteTimeUtc(Handle),
                ATime = File.GetLastAccessTimeUtc(Handle),
            };
            a.Mode = OperatingSystem.IsWindows()
                ? WindowsMode((File.GetAttributes(Handle) & FileAttributes.ReadOnly) != 0)
                : (uint)File.GetUnixFileMode(Handle) & 0x1FF;
            if (!OperatingSystem.IsWindows() && Posix.FStat(Handle.DangerousGetHandle(), out var st) == 0)
            {
                a.Ino = (ulong)st.Ino;
                a.Dev = (ulong)st.Dev;
            }
            if (OperatingSystem.IsWindows())
            {
                nint h = Handle.DangerousGetHandle();
                a.Id = WinId(h, File.GetCreationTimeUtc(Handle).ToFileTimeUtc());
                (a.Ino, a.Dev) = WinInode(a.Id);
                a.Nlink = WinLinks(h);
            }
            return a;
        }

        public void Truncate(ulong size)
        {
            if (size > long.MaxValue) throw P9Errno.EFBIG.Ex();
            try
            {
                RandomAccess.SetLength(Handle, (long)size);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or NotSupportedException)
            {
                throw P9Errno.EBADF.Ex();
            }
        }

        public void SetAttr(P9SetAttr attr)
        {
            if (OperatingSystem.IsWindows())
            {
                nint h = Handle.DangerousGetHandle();
                if (attr.Mode is uint m) WinSetMode(h, m);
                if (attr.ATime is not null || attr.MTime is not null) WinSetTimes(h, attr.ATime, attr.MTime, staysOpen: true);
                return;
            }
            if (attr.Mode is uint mode) File.SetUnixFileMode(Handle, (UnixFileMode)(mode & 0xFFF));
            if (attr.ATime is DateTime atime) File.SetLastAccessTimeUtc(Handle, atime);
            if (attr.MTime is DateTime mtime) File.SetLastWriteTimeUtc(Handle, mtime);
        }

        /// <summary>Succeeds for a file that is not open for writing, which has nothing to write out.</summary>
        public void Sync()
        {
            if (!stream.CanWrite) return;
            RandomAccess.FlushToDisk(Handle);
        }

        public void Dispose() => stream.Dispose();
    }

    private static partial class Posix
    {
        /// <summary>
        /// .NET's own stat result (src/native/libs/System.Native/pal_io.h), which System.IO keeps to
        /// itself: the type bits of the mode, the device and the inode. libSystem.Native is part of
        /// every .NET runtime, linked into NativeAOT binaries.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct FileStatus
        {
            public int Flags, Mode;
            public uint Uid, Gid;
            public long Size, ATime, ATimeNsec, MTime, MTimeNsec, CTime, CTimeNsec, BirthTime, BirthTimeNsec, Dev, RDev, Ino;
            public uint UserFlags;
        }

        public const int TypeMask = 0xF000, TypeRegular = 0x8000;

        [LibraryImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        [UnsupportedOSPlatform("windows")]
        public static partial int LStat(string path, out FileStatus status);

        [LibraryImport("libSystem.Native", EntryPoint = "SystemNative_FStat", SetLastError = true)]
        [UnsupportedOSPlatform("windows")]
        public static partial int FStat(nint fd, out FileStatus status);

        [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        [UnsupportedOSPlatform("windows")]
        public static partial int Rename(string from, string to);

        [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        [UnsupportedOSPlatform("windows")]
        public static partial int Link(string from, string to);
    }
}
