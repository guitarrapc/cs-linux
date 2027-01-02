// The Windows backend of HostDirFs. Like the Unix backend (HostDirFs.UnixAt.cs), it opens the
// share's root once and walks every path one component at a time from that handle, never following a
// reparse point (symbolic link or junction), and performs the final operation relative to the parent
// directory's handle. Windows has no openat, so the walk uses NtCreateFile with
// OBJECT_ATTRIBUTES.RootDirectory set to the parent handle and FILE_OPEN_REPARSE_POINT per component,
// and the by-handle operations use NtSetInformationFile and the reparse FSCTLs. This is the Windows
// equivalent of Go's os.Root, so a component swapped to a symbolic link while the guest runs can never
// lead out of the share. The root handle is opened with CreateFileW (which takes the DOS path); every
// name under it is a bare component opened relative to a handle.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CsLinux;

internal sealed unsafe partial class HostDirFs
{
    private readonly nint _rootHandle = -1; // INVALID_HANDLE_VALUE until opened on Windows
    private bool UseWin => _rootHandle != -1;

    // Access rights.
    private const uint FILE_READ_ATTRIBUTES = 0x80, FILE_WRITE_ATTRIBUTES = 0x100;
    private const uint FILE_LIST_DIRECTORY = 0x1, FILE_TRAVERSE = 0x20;
    private const uint SYNCHRONIZE = 0x100000, DELETE = 0x10000;
    private const uint FILE_GENERIC_READ = 0x120089, FILE_GENERIC_WRITE = 0x120116;

    // Share mode, dispositions, create options, file attributes.
    private const uint FILE_SHARE_ALL = 0x7; // READ | WRITE | DELETE
    private const uint FILE_OPEN = 1, FILE_CREATE = 2;
    private const uint FILE_DIRECTORY_FILE = 0x1, FILE_NON_DIRECTORY_FILE = 0x40;
    private const uint FILE_SYNCHRONOUS_IO_NONALERT = 0x20, FILE_OPEN_REPARSE_POINT = 0x200000;
    private const uint FILE_OPEN_FOR_BACKUP_INTENT = 0x4000;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80, FILE_ATTRIBUTE_READONLY = 0x1, FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    private const uint OBJ_CASE_INSENSITIVE = 0x40;

    // CreateFileW flags for the root handle.
    private const uint OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    // Information classes.
    private const uint FileBasicInformation = 4, FileRenameInformation = 10, FileLinkInformation = 11,
        FileDispositionInformation = 13, FileEndOfFileInformation = 20, FileAttributeTagInformation = 35,
        FileNetworkOpenInformation = 34, FileStandardInformation = 5, FileIdInformation = 59, FileFullDirectoryInformation = 2, FileIdExtdDirectoryInformation = 60, FileDispositionInformationEx = 64,
        FileRenameInformationEx = 65;

    // NtQueryDirectoryFileEx query flags.
    private const uint SL_RESTART_SCAN = 0x00000001;

    // FSCTLs and reparse tags.
    private const uint FSCTL_SET_REPARSE_POINT = 0x900A4, FSCTL_GET_REPARSE_POINT = 0x900A8;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C, IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint SYMLINK_FLAG_RELATIVE = 1;

    // NTSTATUS values this code tests for or maps.
    private const int STATUS_SUCCESS = 0;
    private const int STATUS_BUFFER_OVERFLOW = unchecked((int)0x80000005);
    private const int STATUS_NO_MORE_FILES = unchecked((int)0x80000006);
    private const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034);
    private const int STATUS_OBJECT_PATH_NOT_FOUND = unchecked((int)0xC000003A);
    private const int STATUS_OBJECT_NAME_COLLISION = unchecked((int)0xC0000035);
    private const int STATUS_OBJECT_NAME_INVALID = unchecked((int)0xC0000033);
    private const int STATUS_NOT_A_DIRECTORY = unchecked((int)0xC0000103);
    private const int STATUS_FILE_IS_A_DIRECTORY = unchecked((int)0xC00000BA);
    private const int STATUS_ACCESS_DENIED = unchecked((int)0xC0000022);
    private const int STATUS_SHARING_VIOLATION = unchecked((int)0xC0000043);
    private const int STATUS_DIRECTORY_NOT_EMPTY = unchecked((int)0xC0000101);
    private const int STATUS_CANNOT_DELETE = unchecked((int)0xC0000121);
    private const int STATUS_NOT_SUPPORTED = unchecked((int)0xC00000BB);
    private const int STATUS_DISK_FULL = unchecked((int)0xC000007F);

    private const nint INVALID_HANDLE_VALUE = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING { public ushort Length, MaximumLength; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct OBJECT_ATTRIBUTES
    {
        public int Length; public nint RootDirectory, ObjectName; public uint Attributes; public nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK { public nint Status, Information; }

    [DllImport("ntdll")] private static extern int NtCreateFile(out nint handle, uint access, in OBJECT_ATTRIBUTES oa, out IO_STATUS_BLOCK iosb, nint alloc, uint fileAttributes, uint share, uint disposition, uint options, nint eaBuffer, uint eaLength);
    [DllImport("ntdll")] private static extern int NtClose(nint handle);
    [DllImport("ntdll")] private static extern int NtQueryInformationFile(nint handle, out IO_STATUS_BLOCK iosb, void* info, uint len, uint infoClass);
    [DllImport("ntdll")] private static extern int NtSetInformationFile(nint handle, out IO_STATUS_BLOCK iosb, void* info, uint len, uint infoClass);
    [DllImport("ntdll")] private static extern int NtQueryDirectoryFileEx(nint handle, nint evt, nint apc, nint apcCtx, out IO_STATUS_BLOCK iosb, void* info, uint len, uint infoClass, uint flags, nint pattern);
    [DllImport("ntdll")] private static extern int NtFsControlFile(nint handle, nint evt, nint apc, nint apcCtx, out IO_STATUS_BLOCK iosb, uint fsctl, void* inBuf, uint inLen, void* outBuf, uint outLen);
    [DllImport("kernel32", SetLastError = true)] private static extern int GetVolumeInformationByHandleW(nint file, char* volumeName, uint volumeNameSize, uint* serial, uint* maxComponent, uint* flags, char* fsName, uint fsNameSize);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateFileW(string name, uint access, uint share, nint sa, uint disposition, uint flagsAndAttributes, nint template);

    private nint OpenRootHandleWin(string real)
    {
        nint h = CreateFileW(real, FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_ALL, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h == INVALID_HANDLE_VALUE) throw new DirectoryNotFoundException($"{real}: no such directory");
        return h;
    }

    private static P9Errno WinErrno(int status) => (uint)status switch
    {
        0xC0000034 or 0xC000003A or 0xC0000225 => P9Errno.ENOENT, // name/path not found, not found
        0xC0000035 => P9Errno.EEXIST,
        0xC0000033 => P9Errno.EINVAL,
        0xC0000103 => P9Errno.ENOTDIR,
        0xC00000BA => P9Errno.EISDIR,
        0xC0000022 or 0xC0000061 => P9Errno.EACCES,  // access denied, privilege not held
        0xC0000043 => P9Errno.EBUSY,
        0xC0000101 or 0xC0000113 => P9Errno.ENOTEMPTY,
        0xC0000121 => P9Errno.EACCES,  // cannot delete (read-only)
        0xC000007F => P9Errno.ENOSPC,
        0xC00000BB or 0xC0000003 => P9Errno.EINVAL,  // not supported, invalid info
        0xC0000106 => P9Errno.ENAMETOOLONG,
        _ => P9Errno.EIO,
    };

    private static P9Exception WinErr(int status) => WinErrno(status).Ex();

    // Opens a child of a directory handle by its single name, never following a reparse point.
    private static int NtOpenAt(nint root, string name, uint access, uint disposition, uint options, uint fileAttributes, out nint handle)
    {
        handle = INVALID_HANDLE_VALUE;
        fixed (char* p = name)
        {
            var us = new UNICODE_STRING { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = (nint)p };
            OBJECT_ATTRIBUTES oa = default;
            oa.Length = sizeof(OBJECT_ATTRIBUTES);
            oa.RootDirectory = root;
            oa.ObjectName = (nint)(&us);
            oa.Attributes = OBJ_CASE_INSENSITIVE;
            int st = NtCreateFile(out handle, access, in oa, out _, 0, fileAttributes, FILE_SHARE_ALL, disposition, options | FILE_OPEN_REPARSE_POINT, 0, 0);
            if (st != STATUS_SUCCESS) handle = INVALID_HANDLE_VALUE;
            return st;
        }
    }

    // The attributes and reparse tag of an open handle.
    private static (uint Attr, uint Tag) TagOf(nint h)
    {
        uint* buf = stackalloc uint[2]; // FILE_ATTRIBUTE_TAG_INFORMATION { uint FileAttributes; uint ReparseTag; }
        int st = NtQueryInformationFile(h, out _, buf, 8, FileAttributeTagInformation);
        if (st != STATUS_SUCCESS) throw WinErr(st);
        return (buf[0], buf[1]);
    }

    private static bool IsReparse(uint attr) => (attr & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    private static bool IsDir(uint attr) => (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;

    /// <summary>
    /// A handle on the directory that holds <paramref name="path"/>, opened component by component from
    /// the root and never through a reparse point, and the last component. The caller closes the handle
    /// unless it is the root. "/" has no parent: EBUSY.
    /// </summary>
    private nint WinParent(string path, out string name)
    {
        name = "";
        if (path == "/") throw P9Errno.EBUSY.Ex();
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            if (p is "." or "..") throw P9Errno.EINVAL.Ex();
            if (P9Server.NameErrno(p) is var ne and not P9Errno.None) throw ne.Ex();
            if (!KeptAsNamed(p)) throw P9Errno.EINVAL.Ex();
        }
        nint dir = _rootHandle;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            // Open the component without requiring a directory, so a file or a reparse point opens too
            // and is then classified: a reparse point is a symbolic link (ELOOP), anything that is not a
            // directory is ENOTDIR. Backup intent lets a plain directory open for traversal.
            int st = NtOpenAt(dir, parts[i], FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out nint next);
            P9Errno err = P9Errno.None;
            if (st == STATUS_SUCCESS)
            {
                var (attr, _) = TagOf(next);
                if (IsReparse(attr)) err = P9Errno.ELOOP;
                else if (!IsDir(attr)) err = P9Errno.ENOTDIR;
            }
            else err = WinErrno(st);
            if (dir != _rootHandle) NtClose(dir);
            if (err != P9Errno.None) { if (next != INVALID_HANDLE_VALUE) NtClose(next); throw err.Ex(); }
            dir = next;
        }
        name = parts.Length == 0 ? "" : parts[^1];
        return dir;
    }

    private void WinRelease(nint dir)
    {
        if (dir != _rootHandle && dir != INVALID_HANDLE_VALUE) NtClose(dir);
    }

    // ------------------------------------------------------------------ IP9FileSystem on Windows

    private P9Attr WinStat(string path)
    {
        if (path == "/") return WinStatHandle(_rootHandle, P9FileType.Dir);
        nint dir = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        try
        {
            int st = NtOpenAt(dir, name, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            var (attr, tag) = TagOf(h);
            P9FileType type = IsReparse(attr) && (tag == IO_REPARSE_TAG_SYMLINK || tag == IO_REPARSE_TAG_MOUNT_POINT)
                ? P9FileType.Symlink : IsDir(attr) ? P9FileType.Dir : P9FileType.File;
            return WinStatHandle(h, type);
        }
        finally { if (h != INVALID_HANDLE_VALUE) NtClose(h); WinRelease(dir); }
    }

    // Builds the attributes from an open handle whose type is already known.
    private P9Attr WinStatHandle(nint h, P9FileType type)
    {
        long* n = stackalloc long[7]; // FILE_NETWORK_OPEN_INFORMATION: creation, access, write, change, alloc, eof, then attrs (uint)
        int st = NtQueryInformationFile(h, out _, n, 56, FileNetworkOpenInformation);
        if (st != STATUS_SUCCESS) throw WinErr(st);
        uint attr = *(uint*)(n + 6);
        var a = new P9Attr
        {
            Type = type,
            ATime = FromFileTime(n[1]),
            MTime = FromFileTime(n[2]),
            CTime = FromFileTime(n[3]),
            Id = WinId(h, n[0]),
        };
        (a.Ino, a.Dev) = WinInode(a.Id);
        if (type == P9FileType.File) a.Nlink = WinLinks(h);
        switch (type)
        {
            case P9FileType.Symlink:
                a.Mode = 0x1FF;
                a.Size = (ulong)System.Text.Encoding.UTF8.GetByteCount(WinReadlinkHandle(h));
                break;
            case P9FileType.File:
                a.Mode = WindowsMode((attr & FILE_ATTRIBUTE_READONLY) != 0);
                a.Size = (ulong)Math.Max(n[5], 0);
                break;
            default:
                a.Mode = WindowsMode((attr & FILE_ATTRIBUTE_READONLY) != 0);
                break;
        }
        return a;
    }

    /// <summary>What tells the file of a handle, made at born, from every other one; default on a volume that numbers no files.</summary>
    private static P9FileId WinId(nint h, long born)
    {
        ulong* id = stackalloc ulong[3]; // FILE_ID_INFORMATION: the volume's serial number, then the file's number of 128 bits
        return NtQueryInformationFile(h, out _, id, 24, FileIdInformation) == STATUS_SUCCESS ? FileId(id[0], id[1], id[2], born) : default;
    }

    /// <summary>The volumes whose listings have the files' numbers.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool> s_listsNumbers = new();

    /// <summary>
    /// The inode of a file in the guest: its number on the host, so that the guest's kernel knows the file (and keeps the
    /// watches of a directory) under another name. None, which has the server make one of the path, where a listing would not have it.
    /// </summary>
    private static (ulong Ino, ulong Dev) WinInode(in P9FileId id)
        => id.IsKnown && s_listsNumbers.ContainsKey(id.Dev) ? (WinNumber(id.Ino, id.InoHigh), id.Dev) : default;

    private static ulong WinNumber(ulong low, ulong high) => low ^ high * 0x9e3779b97f4a7c15;

    /// <summary>
    /// NTFS counts the uses of a file number in 16 bits of the number, and ReFS has 128 bits of them: none is
    /// expected twice in a machine's run, though Windows does not promise it.
    /// </summary>
    private static void NoteVolumeWin(nint h)
    {
        ulong* id = stackalloc ulong[3];
        if (NtQueryInformationFile(h, out _, id, 24, FileIdInformation) != STATUS_SUCCESS) return;
        var name = stackalloc char[32];
        bool once = GetVolumeInformationByHandleW(h, null, 0, null, null, null, name, 32) != 0
            && new string(name) is ("NTFS" or "ReFS");
        NoteVolume(id[0], once);
        // Whether a listing has the same numbers: a program compares them with those of a stat.
        byte* buf = stackalloc byte[1024];
        int st = NtQueryDirectoryFileEx(h, 0, 0, 0, out _, buf, 1024, FileIdExtdDirectoryInformation, SL_RESTART_SCAN, 0);
        if (st is STATUS_SUCCESS or STATUS_BUFFER_OVERFLOW) s_listsNumbers.TryAdd(id[0], true);
    }

    /// <summary>How many names the file of a handle has, or 0 if the volume does not say.</summary>
    private static uint WinLinks(nint h)
    {
        ulong* n = stackalloc ulong[3]; // FILE_STANDARD_INFORMATION: allocation, end of file, then the links (uint)
        return NtQueryInformationFile(h, out _, n, 24, FileStandardInformation) == STATUS_SUCCESS ? (uint)n[2] : 0;
    }

    private static DateTime FromFileTime(long ft) => ft <= 0 ? DateTime.UnixEpoch : DateTime.FromFileTimeUtc(ft);
    private static long ToFileTime(DateTime t) => t.ToUniversalTime().ToFileTimeUtc();

    private List<P9DirEntry> WinReadDir(string path)
    {
        nint dir;
        bool ownDir;
        if (path == "/") { dir = _rootHandle; ownDir = false; }
        else
        {
            nint parent = WinParent(path, out var name);
            int st = NtOpenAt(parent, name, FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, FILE_ATTRIBUTE_NORMAL, out dir);
            WinRelease(parent);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            ownDir = true;
        }
        try
        {
            var list = new List<P9DirEntry>();
            byte* buf = stackalloc byte[65536];
            // Restart the scan on the first query: the root uses the one long-lived _rootHandle, so its
            // enumeration cursor is left at the end by the previous readdir and must be reset each call.
            bool restart = true;
            // The volume of the whole share: what leads to another one is a reparse point, which shows as a link.
            bool numbers = WinId(dir, P9FileId.NumberIsEnough) is var own && s_listsNumbers.ContainsKey(own.Dev);
            int nameAt = numbers ? 88 : 68;
            while (true)
            {
                int st = NtQueryDirectoryFileEx(dir, 0, 0, 0, out _, buf, 65536, numbers ? FileIdExtdDirectoryInformation : FileFullDirectoryInformation, restart ? SL_RESTART_SCAN : 0u, 0);
                restart = false;
                if (st == STATUS_NO_MORE_FILES) break;
                if (st != STATUS_SUCCESS) throw WinErr(st);
                int off = 0;
                while (true)
                {
                    byte* e = buf + off;
                    uint nextOff = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(e, 4));
                    uint fileAttrs = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(e + 56, 4));
                    uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(e + 60, 4));
                    string entry = new string((char*)(e + nameAt), 0, (int)(nameLen / 2));
                    WinAddEntry(list, entry, fileAttrs, numbers ? WinNumber(*(ulong*)(e + 72), *(ulong*)(e + 80)) : 0, own.Dev);
                    if (nextOff == 0) break;
                    off += (int)nextOff;
                }
            }
            return list;
        }
        finally { if (ownDir) NtClose(dir); }
    }

    private static void WinAddEntry(List<P9DirEntry> list, string entry, uint attrs, ulong ino, ulong dev)
    {
        if (entry is "." or "..") return;
        if (entry.Contains('\uFFFD') || !KeptAsNamed(entry) || P9Server.NameErrno(entry) != P9Errno.None) return;
        P9FileType type = IsReparse(attrs) ? P9FileType.Symlink : IsDir(attrs) ? P9FileType.Dir : P9FileType.File;
        list.Add(new P9DirEntry(entry, type, ino, ino == 0 ? 0 : dev));
    }

    private IP9File WinOpen(string path, P9OpenFlags flags)
    {
        uint access = flags.Write ? (flags.Read ? FILE_GENERIC_READ | FILE_GENERIC_WRITE : FILE_GENERIC_WRITE | SYNCHRONIZE | FILE_READ_ATTRIBUTES) : FILE_GENERIC_READ;
        var fileAccess = flags.Write ? (flags.Read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read;
        return WinOpenFile(path, FILE_OPEN, access, fileAccess, flags.Truncate, 0, false);
    }

    private IP9File WinCreate(string path, uint perm) =>
        WinOpenFile(path, FILE_CREATE, FILE_GENERIC_READ | FILE_GENERIC_WRITE | DELETE, FileAccess.ReadWrite, false, perm, true);

    private IP9File WinOpenFile(string path, uint disposition, uint access, FileAccess fileAccess, bool truncate, uint perm, bool create)
    {
        if (path == "/") throw P9Errno.EISDIR.Ex();
        nint dir = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        bool ok = false;
        try
        {
            uint options = FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, attributes = create && (perm & 0x80) == 0 ? FILE_ATTRIBUTE_READONLY : FILE_ATTRIBUTE_NORMAL;
            // A file open for reading has its mode and times changed through its handle too, where the host lets this user.
            int st = NtOpenAt(dir, name, access | FILE_WRITE_ATTRIBUTES, disposition, options, attributes, out h);
            if (st != STATUS_SUCCESS && st != STATUS_OBJECT_NAME_NOT_FOUND && (access & FILE_WRITE_ATTRIBUTES) == 0)
                st = NtOpenAt(dir, name, access, disposition, options, attributes, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            // Refuse a reparse point at the name: the open took the reparse point itself, not its target.
            if (!create && IsReparse(TagOf(h).Attr)) throw P9Errno.ELOOP.Ex();
            var sfh = new SafeFileHandle(h, ownsHandle: true);
            var stream = new FileStream(sfh, fileAccess);
            if (truncate) RandomAccess.SetLength(sfh, 0);
            ok = true;
            return new HostFile(stream);
        }
        finally
        {
            if (!ok && h != INVALID_HANDLE_VALUE) NtClose(h);
            WinRelease(dir);
        }
    }

    private void WinMkdir(string path, uint perm)
    {
        nint dir = WinParent(path, out var name);
        try
        {
            int st = NtOpenAt(dir, name, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_CREATE, FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, FILE_ATTRIBUTE_NORMAL, out nint h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            NtClose(h);
        }
        finally { WinRelease(dir); }
    }

    private void WinSymlink(string path, string target)
    {
        if (target.Contains('\\') || (target.Length >= 2 && target[1] == ':')) throw P9Errno.EINVAL.Ex();
        string stored = target.Replace('/', '\\');
        nint dir = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        bool linked = false;
        try
        {
            int st = NtOpenAt(dir, name, FILE_GENERIC_WRITE | DELETE | SYNCHRONIZE, FILE_CREATE, FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, FILE_ATTRIBUTE_NORMAL, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            SetSymlinkReparse(h, stored);
            linked = true;
        }
        finally
        {
            if (h != INVALID_HANDLE_VALUE)
            {
                if (!linked) WinDeleteHandle(h); // remove the empty placeholder on failure
                NtClose(h);
            }
            WinRelease(dir);
        }
    }

    private static void SetSymlinkReparse(nint h, string stored)
    {
        int sub = stored.Length * 2, print = stored.Length * 2;
        int pathBytes = sub + print;
        int dataLen = 12 + pathBytes; // 4 ushorts + Flags + path buffer
        int total = 8 + dataLen;      // tag + reparseDataLength + reserved + data
        byte* b = stackalloc byte[total];
        var span = new Span<byte>(b, total);
        BinaryPrimitives.WriteUInt32LittleEndian(span, IO_REPARSE_TAG_SYMLINK);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)dataLen);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], 0); // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], 0);            // SubstituteNameOffset
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)sub); // SubstituteNameLength
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], (ushort)sub); // PrintNameOffset
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], (ushort)print); // PrintNameLength
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], SYMLINK_FLAG_RELATIVE);
        var chars = stored.AsSpan();
        System.Text.Encoding.Unicode.GetBytes(chars, span[20..]);            // substitute name
        System.Text.Encoding.Unicode.GetBytes(chars, span[(20 + sub)..]);    // print name
        int st = NtFsControlFile(h, 0, 0, 0, out _, FSCTL_SET_REPARSE_POINT, b, (uint)total, null, 0);
        if (st != STATUS_SUCCESS) throw WinErr(st);
    }

    private string WinReadlink(string path)
    {
        nint dir = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        try
        {
            int st = NtOpenAt(dir, name, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            if (!IsReparse(TagOf(h).Attr)) throw P9Errno.EINVAL.Ex();
            string target = WinReadlinkHandle(h);
            if (target.Contains('\uFFFD')) throw P9Errno.EILSEQ.Ex();
            return target.Replace('\\', '/');
        }
        finally { if (h != INVALID_HANDLE_VALUE) NtClose(h); WinRelease(dir); }
    }

    // Reads a reparse point's target (its print name, or the substitute name without the \??\ prefix),
    // with the host's backslashes, from an open handle.
    private static string WinReadlinkHandle(nint h)
    {
        const int MAX = 16384;
        byte* buf = stackalloc byte[MAX];
        int st = NtFsControlFile(h, 0, 0, 0, out var iosb, FSCTL_GET_REPARSE_POINT, null, 0, buf, MAX);
        if (st != STATUS_SUCCESS) throw WinErr(st);
        var span = new ReadOnlySpan<byte>(buf, (int)iosb.Information);
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(span);
        int hdr; // offset of the four name offset/length fields
        if (tag == IO_REPARSE_TAG_SYMLINK) hdr = 8;
        else if (tag == IO_REPARSE_TAG_MOUNT_POINT) hdr = 8;
        else throw P9Errno.EINVAL.Ex();
        ushort subOff = BinaryPrimitives.ReadUInt16LittleEndian(span[hdr..]);
        ushort subLen = BinaryPrimitives.ReadUInt16LittleEndian(span[(hdr + 2)..]);
        ushort printOff = BinaryPrimitives.ReadUInt16LittleEndian(span[(hdr + 4)..]);
        ushort printLen = BinaryPrimitives.ReadUInt16LittleEndian(span[(hdr + 6)..]);
        int pathStart = hdr + 8 + (tag == IO_REPARSE_TAG_SYMLINK ? 4 : 0); // symlink has the Flags field
        string Read(int o, int len) => System.Text.Encoding.Unicode.GetString(buf + pathStart + o, len);
        string target = printLen > 0 ? Read(printOff, printLen) : Read(subOff, subLen);
        if (printLen == 0 && target.StartsWith(@"\??\", StringComparison.Ordinal)) target = target[4..];
        return target;
    }

    private void WinRemove(string path, bool dir)
    {
        nint parent = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        try
        {
            // Open the target itself (never following a reparse point) with DELETE and attribute access.
            int st = NtOpenAt(parent, name, DELETE | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            var (attr, _) = TagOf(h);
            bool isDir = IsDir(attr) && !IsReparse(attr);
            if (dir && !isDir) throw P9Errno.ENOTDIR.Ex();
            if (!dir && isDir) throw P9Errno.EISDIR.Ex();
            // A read-only file refuses deletion on Windows; clear the attribute first, as unlink in a
            // writable directory does on Linux whatever the file's own mode.
            if ((attr & FILE_ATTRIBUTE_READONLY) != 0) WinSetAttributes(h, attr & ~FILE_ATTRIBUTE_READONLY);
            WinDeleteHandle(h);
        }
        finally { if (h != INVALID_HANDLE_VALUE) NtClose(h); WinRelease(parent); }
    }

    // Marks an open handle for deletion, preferring POSIX semantics (removes the name at once) and
    // falling back to the older disposition where the volume does not support it.
    private static void WinDeleteHandle(nint h)
    {
        uint flags = 0x1 | 0x2; // DELETE | POSIX_SEMANTICS
        int st = NtSetInformationFile(h, out _, &flags, 4, FileDispositionInformationEx);
        if (st == STATUS_SUCCESS) return;
        if ((uint)st is 0xC00000BB or 0xC0000003 or 0xC0000008) // not supported / invalid info / invalid handle-class
        {
            byte one = 1;
            st = NtSetInformationFile(h, out _, &one, 1, FileDispositionInformation);
        }
        if (st != STATUS_SUCCESS) throw WinErr(st);
    }

    private void WinRename(string from, string to)
    {
        nint fromDir = WinParent(from, out var fromName);
        try
        {
            nint toDir = WinParent(to, out var toName);
            try
            {
                nint h = INVALID_HANDLE_VALUE;
                try
                {
                    int st = NtOpenAt(fromDir, fromName, DELETE | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out h);
                    if (st != STATUS_SUCCESS) throw WinErr(st);
                    // The destination leaf is resolved relative to its parent directory handle, so the
                    // rename never leaves the share even if an intermediate component is swapped.
                    WinRenameOrLink(h, toDir, toName, FileRenameInformation);
                }
                finally { if (h != INVALID_HANDLE_VALUE) NtClose(h); }
            }
            finally { WinRelease(toDir); }
        }
        finally { WinRelease(fromDir); }
    }

    private void WinLink(string target, string path)
    {
        nint fromDir = WinParent(target, out var fromName);
        try
        {
            nint src = INVALID_HANDLE_VALUE;
            try
            {
                int st = NtOpenAt(fromDir, fromName, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out src);
                if (st != STATUS_SUCCESS) throw WinErr(st);
                var (attr, _) = TagOf(src);
                if (IsReparse(attr) || IsDir(attr)) throw P9Errno.EPERM.Ex(); // only a regular file may be linked
                nint toDir = WinParent(path, out var toName);
                try { WinRenameOrLink(src, toDir, toName, FileLinkInformation); }
                finally { WinRelease(toDir); }
            }
            finally { if (src != INVALID_HANDLE_VALUE) NtClose(src); }
        }
        finally { WinRelease(fromDir); }
    }

    // Shared body of rename and hard link: both take { byte ReplaceIfExists; byte[3] pad; nint
    // RootDirectory; uint FileNameLength; WCHAR FileName[] }. Rename replaces; link never does.
    private void WinRenameOrLink(nint h, nint toDir, string toName, uint infoClass)
    {
        bool rename = infoClass == FileRenameInformation;
        int nameBytes = toName.Length * 2;
        // Both FILE_RENAME_INFORMATION and FILE_RENAME_INFORMATION_EX (and FILE_LINK_INFORMATION) share
        // the same layout past offset 0: RootDirectory@8, FileNameLength@16, FileName@20. The first
        // field is a BOOLEAN ReplaceIfExists for the legacy classes and a ULONG Flags for the Ex class.
        // FILE_RENAME_INFORMATION_EX requires its full fixed size (24 bytes incl trailing padding on
        // x64), not just FIELD_OFFSET(FileName)=20, or NtSetInformationFile rejects it with
        // STATUS_INFO_LENGTH_MISMATCH. The extra trailing bytes are harmless for every class here.
        int size = Math.Max(20 + nameBytes, 24);
        byte* b = stackalloc byte[size];
        var span = new Span<byte>(b, size);
        span.Clear();
        *(nint*)(b + 8) = toDir;
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)nameBytes);
        System.Text.Encoding.Unicode.GetBytes(toName, span[20..]);
        int st;
        if (rename)
        {
            // Prefer the POSIX-semantics rename, which renames a directory in place (the legacy
            // FileRenameInformation rejects a directory source with an unmapped status); fall back to the
            // legacy class where the volume does not support the Ex form, mirroring WinDeleteHandle.
            const uint FILE_RENAME_REPLACE_IF_EXISTS = 0x1, FILE_RENAME_POSIX_SEMANTICS = 0x2;
            BinaryPrimitives.WriteUInt32LittleEndian(span, FILE_RENAME_REPLACE_IF_EXISTS | FILE_RENAME_POSIX_SEMANTICS);
            st = NtSetInformationFile(h, out _, b, (uint)size, FileRenameInformationEx);
            if ((uint)st is 0xC00000BB or 0xC0000003 or 0xC0000008 or 0xC000000D) // not supported / invalid info / invalid handle-class / invalid parameter (e.g. non-NTFS)
            {
                span[..4].Clear();
                b[0] = 1; // ReplaceIfExists
                st = NtSetInformationFile(h, out _, b, (uint)size, FileRenameInformation);
            }
        }
        else
        {
            b[0] = 0; // a link never replaces an existing name
            st = NtSetInformationFile(h, out _, b, (uint)size, FileLinkInformation);
        }
        if (st != STATUS_SUCCESS)
        {
            // Link onto an existing name is EEXIST, as on Linux.
            if (!rename && (uint)st == 0xC0000035) throw P9Errno.EEXIST.Ex();
            throw WinErr(st);
        }
    }

    private void WinSetAttr(string path, P9SetAttr attr)
    {
        nint dir = WinParent(path, out var name);
        nint h = INVALID_HANDLE_VALUE;
        try
        {
            // Open for attributes only; a directory opens too. A resize uses a separate data-write
            // handle below, since a directory cannot be opened for data write.
            int st = NtOpenAt(dir, name, FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_FOR_BACKUP_INTENT, FILE_ATTRIBUTE_NORMAL, out h);
            if (st != STATUS_SUCCESS) throw WinErr(st);
            var (attrs, tag) = TagOf(h);
            if (IsReparse(attrs) && (tag == IO_REPARSE_TAG_SYMLINK || tag == IO_REPARSE_TAG_MOUNT_POINT))
            {
                // A link has no mode of its own, and its target is not this request's to change.
                if (attr.Size is not null) throw P9Errno.EINVAL.Ex();
                return;
            }
            bool isDir = IsDir(attrs);
            if (attr.Size is not null && isDir) throw P9Errno.EISDIR.Ex(); // no size to set on a directory
            bool modeFirst = attr.Mode is uint m && (m & 0x80) != 0 && (attr.Size is null || !isDir);
            if (modeFirst) WinSetMode(h, attr.Mode!.Value); // clears read-only before the write-open below
            if (attr.Size is ulong size)
            {
                if (size > long.MaxValue) throw P9Errno.EFBIG.Ex();
                int wst = NtOpenAt(dir, name, FILE_GENERIC_WRITE | SYNCHRONIZE, FILE_OPEN, FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT, FILE_ATTRIBUTE_NORMAL, out nint wh);
                if (wst != STATUS_SUCCESS) throw WinErr(wst);
                try
                {
                    long eof = (long)size;
                    int s2 = NtSetInformationFile(wh, out _, &eof, 8, FileEndOfFileInformation);
                    if (s2 != STATUS_SUCCESS) throw WinErr(s2);
                }
                finally { NtClose(wh); }
            }
            if (attr.Mode is uint mode && !modeFirst) WinSetMode(h, mode);
            if (attr.ATime is DateTime || attr.MTime is DateTime) WinSetTimes(h, attr.ATime, attr.MTime);
        }
        finally { if (h != INVALID_HANDLE_VALUE) NtClose(h); WinRelease(dir); }
    }

    // FILE_BASIC_INFORMATION { long Creation, LastAccess, LastWrite, Change; uint FileAttributes; } (40).
    private static void WinSetMode(nint h, uint mode)
    {
        uint attr = TagOf(h).Attr & ~(uint)FILE_ATTRIBUTE_REPARSE_POINT;
        attr = (mode & 0x80) != 0 ? attr & ~FILE_ATTRIBUTE_READONLY : attr | FILE_ATTRIBUTE_READONLY;
        WinSetAttributes(h, attr == 0 ? FILE_ATTRIBUTE_NORMAL : attr);
    }

    private static void WinSetAttributes(nint h, uint attributes)
    {
        byte* b = stackalloc byte[40];
        new Span<byte>(b, 40).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(b + 32, 4), attributes);
        int st = NtSetInformationFile(h, out _, b, 40, FileBasicInformation);
        if (st != STATUS_SUCCESS) throw WinErr(st);
    }

    /// <param name="staysOpen">The handle is one the file is read and written by, which goes on to change its times.</param>
    private static void WinSetTimes(nint h, DateTime? atime, DateTime? mtime, bool staysOpen = false)
    {
        long* b = stackalloc long[5]; // creation, access, write, change, then attrs=0 (uint in the 5th slot)
        b[0] = 0; // unchanged
        b[1] = atime is DateTime a ? ToFileTime(a) : 0;
        b[2] = mtime is DateTime m ? ToFileTime(m) : 0;
        b[3] = 0;
        b[4] = 0; // FileAttributes 0 = leave attributes unchanged
        int st = NtSetInformationFile(h, out _, b, 40, FileBasicInformation);
        if (st != STATUS_SUCCESS) throw WinErr(st);
        if (!staysOpen) return;
        // What is read and written through a handle a time was set by changes that time no more, until
        // it is set to -2. A volume that does not know this does not stop either.
        if (b[1] != 0) b[1] = -2;
        if (b[2] != 0) b[2] = -2;
        NtSetInformationFile(h, out _, b, 40, FileBasicInformation);
    }
}
