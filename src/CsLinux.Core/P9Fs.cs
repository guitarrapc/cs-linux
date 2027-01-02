// A port of go-linux's internal/p9/fs.go and errno.go (MIT, Copyright (c) goccy): the file
// system interface the 9P2000.L server answers from, and the Linux error numbers it answers
// with.
using System.Runtime.InteropServices;

namespace CsLinux;

/// <summary>What a path names. Devices, sockets and pipes of a host file system are not served.</summary>
internal enum P9FileType : byte
{
    File,
    Dir,
    Symlink,
}

#pragma warning disable CS0649 // the host file system of .NET knows no inode numbers, link counts or change times
/// <summary>Describes a file.</summary>
internal struct P9Attr
{
    public P9FileType Type;
    /// <summary>The permission bits.</summary>
    public uint Mode;
    public ulong Size;
    public ulong Nlink;
    /// <summary>
    /// MTime is the time of the last change of the content. ATime and CTime default to it when
    /// they are default(DateTime). All are UTC.
    /// </summary>
    public DateTime ATime, MTime, CTime;
    /// <summary>Ino and Dev identify the file. A zero Ino has the server derive one from the path.</summary>
    public ulong Ino, Dev;
    /// <summary>What tells the file from every other one, later ones included; default where the host cannot tell.</summary>
    public P9FileId Id;
}

#pragma warning restore CS0649

/// <summary>
/// A file of the host: its volume, its number there (128 bits on Windows) and the time it was made,
/// as the host counts it. A host may give a removed file's number to a new file, but not with the
/// same time. On a volume not known to give a number out again the number is taken to be enough, and
/// the time is <see cref="NumberIsEnough"/>: on Windows and macOS a program may change it. That is how
/// these volumes work, not what their makers promise; were a number given out again, the new file
/// would be taken for the removed one until that is forgotten.
/// </summary>
internal readonly record struct P9FileId(ulong Dev, ulong Ino, ulong InoHigh, long Born)
{
    /// <summary>Whether this names a file: not where the host's file system keeps no creation times.</summary>
    public bool IsKnown => Born != 0;

    /// <summary>In place of the time a file was made, where its number alone is taken to tell it from every other one.</summary>
    public const long NumberIsEnough = 1;
}

/// <summary>One name in a directory.</summary>
internal readonly record struct P9DirEntry(string Name, P9FileType Type, ulong Ino = 0, ulong Dev = 0);

/// <summary>A change of a file's attributes: only the fields that are not null change.</summary>
internal record struct P9SetAttr(uint? Mode, ulong? Size, DateTime? ATime, DateTime? MTime)
{
    public readonly bool IsEmpty => Mode is null && Size is null && ATime is null && MTime is null;
}

/// <summary>How the guest opens a regular file.</summary>
internal readonly record struct P9OpenFlags(bool Read, bool Write, bool Truncate, bool Append);

/// <summary>A file system's space. Zero fields are unknown.</summary>
internal record struct P9StatFs(uint BlockSize, ulong Blocks, ulong BlocksFree, ulong BlocksAvailable, ulong Files, ulong FilesFree);

/// <summary>
/// A file system the server offers. Every path is absolute and clean: "/" is the root, no "."
/// or ".." parts. A method never follows a symbolic link at the end of its path: the guest
/// resolves links itself, inside its own tree.
/// </summary>
/// <remarks>
/// Errors are exceptions, answered to the guest as the Linux error number they map to
/// (<see cref="P9Errno.Of"/>): a <see cref="P9Exception"/> as it is, the host's I/O errors by
/// their meaning, anything else as EIO.
/// </remarks>
internal interface IP9FileSystem
{
    P9Attr Stat(string path);
    List<P9DirEntry> ReadDir(string path);
    /// <summary>Opens a regular file.</summary>
    IP9File Open(string path, P9OpenFlags flags);
    /// <summary>Makes a regular file, EEXIST if the name exists, and returns it open for reading and writing.</summary>
    IP9File Create(string path, uint perm);
    void Mkdir(string path, uint perm);
    void Symlink(string path, string target);
    string Readlink(string path);
    /// <summary>Removes a directory (dir, ENOTEMPTY unless empty) or anything else.</summary>
    void Remove(string path, bool dir);
    /// <summary>Renames, replacing <paramref name="to"/> if it exists.</summary>
    void Rename(string from, string to);
    /// <summary>Makes path another name of the regular file at target.</summary>
    void Link(string target, string path);
    /// <summary>Changes the attributes of a path. A file the guest has open is changed through its <see cref="IP9File"/> instead: its name may be another file's by now.</summary>
    void SetAttr(string path, P9SetAttr attr);
    P9StatFs StatFs();
}

/// <summary>An open regular file. It keeps working after its path was renamed or removed.</summary>
internal interface IP9File : IDisposable
{
    /// <summary>Reads up to buffer.Length bytes at offset; fewer (0 included) mean the end of the file.</summary>
    int ReadAt(Span<byte> buffer, long offset);
    int WriteAt(ReadOnlySpan<byte> data, long offset);
    P9Attr Stat();
    void Truncate(ulong size);
    /// <summary>Changes the mode and the times, whatever the file was opened for. The size is for <see cref="Truncate"/>.</summary>
    void SetAttr(P9SetAttr attr);
    void Sync();
}

/// <summary>A Linux error number, as the guest sees it.</summary>
internal enum P9Errno : uint
{
    None = 0,
    EPERM = 1,
    ENOENT = 2,
    EIO = 5,
    EBADF = 9,
    EAGAIN = 11,
    EACCES = 13,
    EBUSY = 16,
    EEXIST = 17,
    EXDEV = 18,
    ENOTDIR = 20,
    EISDIR = 21,
    EINVAL = 22,
    ENFILE = 23,
    EMFILE = 24,
    EFBIG = 27,
    ENOSPC = 28,
    EROFS = 30,
    EMLINK = 31,
    ENAMETOOLONG = 36,
    ENOTEMPTY = 39,
    ELOOP = 40,
    EPROTO = 71,
    EOVERFLOW = 75,
    EILSEQ = 84,
    EOPNOTSUPP = 95,
    ESTALE = 116,
    EDQUOT = 122,
}

/// <summary>A file system's failure with a Linux error number.</summary>
internal sealed class P9Exception(P9Errno errno) : IOException(errno.ToString())
{
    public P9Errno Errno { get; } = errno;
}

internal static class P9ErrnoExtensions
{
    public static P9Exception Ex(this P9Errno e) => new(e);
}

internal static class P9Errors
{
    /// <summary>The Linux error number an error of a file system is answered with.</summary>
    public static P9Errno Of(Exception e)
    {
        switch (e)
        {
            case P9Exception p: return p.Errno;
            case FileNotFoundException or DirectoryNotFoundException: return P9Errno.ENOENT;
            case PathTooLongException: return P9Errno.ENAMETOOLONG;
            case UnauthorizedAccessException: return P9Errno.EACCES;
            case NotSupportedException or PlatformNotSupportedException: return P9Errno.EOPNOTSUPP;
            case ArgumentException: return P9Errno.EINVAL;
            case IOException io when FromHost(io.HResult) is var errno and not P9Errno.None: return errno;
        }
        return P9Errno.EIO;
    }

    /// <summary>
    /// The guest's error number for an IOException's HResult: on Unix .NET puts the host's errno
    /// there, on Windows an HRESULT of a Win32 error.
    /// </summary>
    private static P9Errno FromHost(int hresult)
    {
        if (OperatingSystem.IsWindows())
        {
            if ((hresult & 0xFFFF0000) != 0x80070000) return P9Errno.None;
            return (hresult & 0xFFFF) switch
            {
                2 => P9Errno.ENOENT,             // ERROR_FILE_NOT_FOUND
                3 => P9Errno.ENOENT,             // ERROR_PATH_NOT_FOUND
                5 => P9Errno.EACCES,             // ERROR_ACCESS_DENIED
                17 => P9Errno.EXDEV,             // ERROR_NOT_SAME_DEVICE
                32 or 33 => P9Errno.EBUSY,       // sharing or lock violation
                80 or 183 => P9Errno.EEXIST,     // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
                112 => P9Errno.ENOSPC,           // ERROR_DISK_FULL
                123 => P9Errno.EINVAL,           // ERROR_INVALID_NAME
                145 => P9Errno.ENOTEMPTY,        // ERROR_DIR_NOT_EMPTY
                206 => P9Errno.ENAMETOOLONG,     // ERROR_FILENAME_EXCED_RANGE
                267 => P9Errno.ENOTDIR,          // ERROR_DIRECTORY
                _ => P9Errno.None,
            };
        }
        return FromHostErrno(hresult);
    }

    /// <summary>
    /// Maps a host errno to Linux's by meaning. On Linux they are the same numbers; BSD-derived
    /// systems share 1–34 and differ above.
    /// </summary>
    public static P9Errno FromHostErrno(int errno)
    {
        if (errno <= 0) return P9Errno.None;
        if (OperatingSystem.IsLinux()) return errno < 4096 ? (P9Errno)(uint)errno : P9Errno.None;
        if (errno <= 34) return (P9Errno)(uint)errno;
        return errno switch
        {
            35 => P9Errno.EAGAIN,
            45 or 102 => P9Errno.EOPNOTSUPP,
            62 => P9Errno.ELOOP,
            63 => P9Errno.ENAMETOOLONG,
            66 => P9Errno.ENOTEMPTY,
            69 => P9Errno.EDQUOT,
            70 => P9Errno.ESTALE,
            _ => P9Errno.None,
        };
    }

    /// <summary>The errno of the last failed P/Invoke, as the guest's.</summary>
    public static P9Exception LastPInvoke()
    {
        var e = FromHostErrno(Marshal.GetLastPInvokeError());
        return new P9Exception(e == P9Errno.None ? P9Errno.EIO : e);
    }
}
