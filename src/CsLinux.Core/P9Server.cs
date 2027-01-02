// A port of go-linux's internal/p9/server.go (MIT, Copyright (c) goccy): a 9P2000.L file
// server that answers the guest kernel's 9p client from file systems the host defines. A mount
// in the guest is one connection to the server, attached to one export.
//
// The message layout and the guest's mount options follow the unkernel project's host (MIT,
// Copyright (C) 2026 Pooya Parsa): the guest's mount helper connects to vsock port 564 and
// mounts with trans=fd, cache=readahead, access=client and an msize of 128 KiB.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace CsLinux;

/// <summary>Offers file systems to the guest, each under an attach name the server makes up.</summary>
internal sealed class P9Server
{
    /// <summary>The server's vsock port: the one the guest's mount helper connects to.</summary>
    public const uint Port = 564;

    /// <summary>The msize the server offers: the largest message, header included. The guest's mount helper asks for the same.</summary>
    internal const int MaxMessage = 128 << 10;
    internal const int MinMessage = 4096;
    private const string VersionName = "9P2000.L";
    internal const int HeaderSize = 7;

    /// <summary>
    /// MaxFids bounds the paths a guest holds on one mount, and MaxOpenFiles the files it has
    /// open there: each open file may be a descriptor of the host. One more is answered ENFILE.
    /// </summary>
    internal const int MaxFids = 1 << 16, MaxOpenFiles = 1024;
    /// <summary>The names made by hard links that a session remembers.</summary>
    internal int LinksKept { get; init; } = 16384;

    /// <summary>
    /// The uid and gid a file of the host shows: the distribution images' user, so that the guest's
    /// default user may write where the permission bits let the owner. Host and guest ids mean
    /// different users, so the host's are not shown and never changed: whom the guest made the
    /// owner is in <see cref="P9Owners"/>.
    /// </summary>
    public const uint DefaultOwner = 1000;

    /// <summary>
    /// The guest user that repeats the host's changes (<see cref="HostEdits"/>). It is told what it
    /// wants to hear, and changes nothing, whoever in the guest acts as it.
    /// </summary>
    public const uint RepeatUid = 0xfffffffd;

    // Message types of 9P2000.L. A reply is the request's type plus one.
    internal const byte Rlerror = 7, Tstatfs = 8, Tlopen = 12, Tlcreate = 14, Tsymlink = 16, Tmknod = 18,
        Trename = 20, Treadlink = 22, Tgetattr = 24, Tsetattr = 26, Txattrwalk = 30, Txattrcreate = 32,
        Treaddir = 40, Tfsync = 50, Tlock = 52, Tgetlock = 54, Tlink = 70, Tmkdir = 72, Trenameat = 74,
        Tunlinkat = 76, Tversion = 100, Tauth = 102, Tattach = 104, Tflush = 108, Twalk = 110, Tread = 116,
        Twrite = 118, Tclunk = 120, Tremove = 122;

    internal const byte QidDir = 0x80, QidSymlink = 0x02, QidFile = 0;
    private const uint ModeDir = 0x4000, ModeRegular = 0x8000, ModeSymlink = 0xA000; // 0o040000, 0o100000, 0o120000
    private const byte DirentDir = 4, DirentRegular = 8, DirentSymlink = 10;
    private const uint UnlinkRemoveDir = 0x200;
    internal const uint OpenAccessMask = 3, OpenWriteOnly = 1, OpenExclusive = 0x80, OpenTruncate = 0x200, OpenAppend = 0x400; // 0o200, 0o1000, 0o2000
    private const ulong GetattrBasic = 0x7ff, GetattrSize = 0x200;
    private const uint FsMagic = 0x01021997;
    private const uint SetattrMode = 1, SetattrUid = 2, SetattrGid = 4, SetattrSize = 8, SetattrATime = 16, SetattrMTime = 32, SetattrATimeSet = 128, SetattrMTimeSet = 256;
    private const byte LockUnlocked = 2;

    private readonly object _lock = new();
    private readonly Dictionary<string, Export> _exports = [];
    private int _next = 1;
    private readonly P9Owners _owners;
    /// <summary>The volumes met on the host, by their numbers.</summary>
    private readonly ConcurrentDictionary<ulong, P9Volume> _volumes = new();

    public P9Server() : this(new P9Owners()) { }

    internal P9Server(P9Owners owners) => _owners = owners;

    /// <summary>
    /// One file system the server offers. The first connection that attaches to it owns it; any
    /// other is refused, so an export is one mount.
    /// </summary>
    internal sealed class Export(P9Server server, string name, IP9FileSystem fs, bool readOnly)
    {
        public string Name => name;
        public IP9FileSystem Fs => fs;
        public bool ReadOnly => readOnly;
        /// <summary>Set before the export is mounted: who finds the host's changes in it, and who repeats them. Null: they are not told.</summary>
        public ShareWatch? Watch;
        public HostEdits? Edits;
        private readonly P9Volume _own = new();

        /// <summary>The volume of a directory's names.</summary>
        internal P9Volume Inside(in P9Attr dir) => dir.Id.Dev == 0 ? _own : server._volumes.GetOrAdd(dir.Id.Dev, static _ => new());

        /// <summary>
        /// Resets the connection that attached; it stays set after the connection ended, so the
        /// export is never attached again.
        /// </summary>
        internal Action? Conn;

        /// <summary>Stops offering the export and resets its connection.</summary>
        public void Remove()
        {
            Action? conn;
            lock (server._lock)
            {
                server._exports.Remove(name);
                conn = Conn;
            }
            conn?.Invoke();
        }
    }

    /// <summary>Offers fs. A read-only export answers every change with EROFS.</summary>
    public Export Add(IP9FileSystem fs, bool readOnly)
    {
        lock (_lock)
        {
            var e = new Export(this, "fs" + _next, fs, readOnly);
            _next++;
            _exports[e.Name] = e;
            return e;
        }
    }

    /// <summary>Binds the export named name to the connection reset by conn.</summary>
    private Export Attach(string name, Action conn)
    {
        lock (_lock)
        {
            if (!_exports.TryGetValue(name, out var e)) throw P9Errno.ENOENT.Ex();
            if (e.Conn is not null) throw P9Errno.EBUSY.Ex();
            e.Conn = conn;
            return e;
        }
    }

    /// <summary>Told of an exception a request ended with that no file system error explains (a bug the guest only sees as EIO), for the fuzzer.</summary>
    internal static Action<Exception>? Unexpected;

    /// <summary>
    /// Answers one guest connection until it ends. Requests are answered one at a time, in the
    /// order they arrive. reset ends the connection at once.
    /// </summary>
    public void Serve(Stream conn, Action reset)
    {
        var c = new Session(this, reset);
        var request = new byte[MaxMessage];
        var reply = new Writer();
        try
        {
            while (true)
            {
                try
                {
                    conn.ReadExactly(request, 0, 4);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    return;
                }
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(request);
                if (size < HeaderSize || size > MaxMessage)
                {
                    reset();
                    return;
                }
                try
                {
                    conn.ReadExactly(request, 4, (int)size - 4);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    return;
                }
                byte typ = request[4];
                ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(5));
                var r = new Reader(request, (int)size);
                reply.Reset();
                P9Errno err;
                try
                {
                    c.Handle(typ, r, reply);
                    err = r.Err;
                    // No answer is larger than the session's msize (Tgetlock's client id could be).
                    if (err == P9Errno.None && reply.Length > c.MSize) err = P9Errno.EOVERFLOW;
                }
                catch (Exception e)
                {
                    err = P9Errors.Of(e);
                    if (err == P9Errno.EIO && e is not IOException) Unexpected?.Invoke(e);
                }
                if (err != P9Errno.None)
                {
                    reply.Reset();
                    reply.U32((uint)err);
                    typ = Rlerror - 1;
                }
                try
                {
                    conn.Write(reply.Finish((byte)(typ + 1), tag));
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    return;
                }
            }
        }
        finally
        {
            c.CloseFiles();
        }
    }

    // --- Encoding ---------------------------------------------------------------

    internal readonly record struct Qid(byte Type, uint Version, ulong Path);

    internal sealed class Writer
    {
        private byte[] _buf = new byte[MinMessage];
        public int Length;

        public void Reset() => Length = HeaderSize;

        private Span<byte> Take(int n)
        {
            if (_buf.Length - Length < n) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + n));
            var s = _buf.AsSpan(Length, n);
            Length += n;
            return s;
        }

        public void U8(byte v) => Take(1)[0] = v;
        public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);
        public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);
        public void U64(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v);

        public void Str(string s)
        {
            int n = Encoding.UTF8.GetByteCount(s);
            U16((ushort)n);
            Encoding.UTF8.GetBytes(s, Take(n));
        }

        public void Str(byte[] s)
        {
            U16((ushort)s.Length);
            s.CopyTo(Take(s.Length));
        }

        public void Qid(Qid q)
        {
            U8(q.Type);
            U32(q.Version);
            U64(q.Path);
        }

        public void Time(DateTime t)
        {
            var (sec, nsec) = UnixTime(t);
            U64((ulong)sec);
            U64((ulong)nsec);
        }

        /// <summary>Adds n bytes and returns them for the caller to fill.</summary>
        public Span<byte> Grow(int n) => Take(n);

        /// <summary>Cuts the message back to n bytes.</summary>
        public void Truncate(int n) => Length = n;

        public void PutU32At(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v);

        public ReadOnlySpan<byte> Finish(byte typ, ushort tag)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buf, (uint)Length);
            _buf[4] = typ;
            BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(5), tag);
            return _buf.AsSpan(0, Length);
        }
    }

    /// <summary>Seconds and nanoseconds since the Unix epoch, as Go's Unix() and Nanosecond().</summary>
    internal static (long Sec, long Nsec) UnixTime(DateTime t)
    {
        long ticks = t.Ticks - DateTime.UnixEpoch.Ticks;
        long sec = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0)
        {
            sec--;
            rem += TimeSpan.TicksPerSecond;
        }
        return (sec, rem * 100);
    }

    /// <summary>
    /// Decodes a request. A field beyond the message sets Err, and every later field reads as
    /// zero.
    /// </summary>
    internal sealed class Reader(byte[] buf, int length)
    {
        private int _at = HeaderSize;
        public P9Errno Err;
        public byte[] Buf => buf;
        public int Length => length;

        public ReadOnlySpan<byte> Bytes(int n)
        {
            if (Err != P9Errno.None || n < 0 || _at + n > length)
            {
                if (Err == P9Errno.None) Err = P9Errno.EPROTO;
                return default;
            }
            var b = buf.AsSpan(_at, n);
            _at += n;
            return b;
        }

        public byte U8() => Bytes(1) is { Length: 1 } b ? b[0] : (byte)0;
        public ushort U16() => Bytes(2) is { Length: 2 } b ? BinaryPrimitives.ReadUInt16LittleEndian(b) : (ushort)0;
        public uint U32() => Bytes(4) is { Length: 4 } b ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0;
        public ulong U64() => Bytes(8) is { Length: 8 } b ? BinaryPrimitives.ReadUInt64LittleEndian(b) : 0;

        /// <summary>A string where bytes that are not UTF-8 do no harm (user and attach names).</summary>
        public byte[] Str() => Bytes(U16()).ToArray();

        private static readonly UTF8Encoding s_strict = new(false, true);

        /// <summary>A link target: it must be UTF-8.</summary>
        public string Text()
        {
            var b = Str();
            if (Err != P9Errno.None) return "";
            try
            {
                return s_strict.GetString(b);
            }
            catch (DecoderFallbackException)
            {
                Err = P9Errno.EILSEQ;
                return "";
            }
        }

        /// <summary>One file name: UTF-8, so that two names cannot alias, and a single path element.</summary>
        public string Name()
        {
            var s = Text();
            if (Err == P9Errno.None && NameErrno(s) is var errno and not P9Errno.None) Err = errno;
            return s;
        }

        /// <summary>Throws the decoding error, if any.</summary>
        public void Check()
        {
            if (Err != P9Errno.None) throw Err.Ex();
        }
    }

    /// <summary>Why s cannot name an entry of a directory, or None.</summary>
    internal static P9Errno NameErrno(string s)
    {
        if (s is "" or "." or ".." || s.AsSpan().IndexOfAny('/', '\0') >= 0) return P9Errno.EINVAL;
        if (Encoding.UTF8.GetByteCount(s) > 255) return P9Errno.ENAMETOOLONG;
        return P9Errno.None;
    }

    // --- Paths and identities ------------------------------------------------------

    internal static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

    internal static string Parent(string path)
    {
        int i = path.LastIndexOf('/');
        return i <= 0 ? "/" : path[..i];
    }

    /// <summary>Whether path is prefix or inside it.</summary>
    internal static bool Under(string path, string prefix)
        => prefix == "/" || path == prefix || (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length && path[prefix.Length] == '/');

    /// <summary>A file's qid path: the file system's (dev, ino), else a hash of the path with the top bit set (FNV-1a).</summary>
    internal static ulong Inode(string path, ulong ino, ulong dev)
    {
        if (ino != 0) return dev << 40 ^ ino;
        ulong h = 0xcbf29ce484222325;
        Span<byte> buf = path.Length <= 256 ? stackalloc byte[Encoding.UTF8.GetMaxByteCount(path.Length)] : new byte[Encoding.UTF8.GetMaxByteCount(path.Length)];
        int n = Encoding.UTF8.GetBytes(path, buf);
        foreach (byte b in buf[..n]) h = (h ^ b) * 0x100000001b3;
        return h | 1UL << 63;
    }

    internal static byte QidType(P9FileType t) => t switch
    {
        P9FileType.Dir => QidDir,
        P9FileType.Symlink => QidSymlink,
        _ => QidFile,
    };

    /// <summary>
    /// A file's qid. Its version changes when the content does (the guest drops its cached pages
    /// then): it is made of the modification time and the size, and never 0, which would mean the
    /// guest must not cache the file at all. The guest caches no content of a directory, and a new version
    /// would be a new directory to it after it dropped the name from its cache: a watch it has on it would be lost.
    /// </summary>
    internal static Qid QidOf(string path, in P9Attr a)
    {
        if (a.Type == P9FileType.Dir) return new Qid(QidDir, 1, Inode(path, a.Ino, a.Dev));
        long micro = (a.MTime.Ticks - DateTime.UnixEpoch.Ticks) / 10;
        uint version = (uint)micro ^ unchecked((uint)a.Size * 0x9e3779b1);
        if (version == 0) version = 1;
        return new Qid(QidType(a.Type), version, Inode(path, a.Ino, a.Dev));
    }

    private static P9OpenFlags OpenFlags(uint flags) => new(
        Read: (flags & OpenAccessMask) != OpenWriteOnly,
        Write: (flags & OpenAccessMask) != 0,
        Truncate: (flags & OpenTruncate) != 0,
        Append: (flags & OpenAppend) != 0);

    /// <summary>Whether a request of this type changes the file system. An open is decided by its flags, and Tremove apart.</summary>
    private static bool Changes(byte typ) => typ is Tlcreate or Tsymlink or Tmknod or Trename or Tsetattr or Txattrcreate
        or Tlink or Tmkdir or Trenameat or Tunlinkat or Twrite;

    // --- A session ----------------------------------------------------------------

    /// <summary>
    /// Which file something is: by its id, or where the host tells none by its inode number, which no other file gets
    /// while this one is open. Default if there is neither.
    /// </summary>
    internal readonly record struct FileKey(P9FileId Id, ulong Dev, ulong Ino)
    {
        public bool IsKnown => Id.IsKnown || Ino != 0;
        public static FileKey Of(in P9Attr a) => a.Id.IsKnown ? new(a.Id, 0, 0) : new(default, a.Dev, a.Ino);
    }

    /// <summary>The guest's handle on a path.</summary>
    internal sealed class Fid(string path, P9FileType type, uint uid, in FileKey key, P9Volume at, P9Volume inside)
    {
        /// <summary>The guest user the fid acts for (access=client: each has its own attach, and walks from there).</summary>
        public readonly uint Uid = uid;
        public string Path = path;
        public P9FileType Type = type;
        /// <summary>The volume of the directory the name is in, and that of the names in it if it is one.</summary>
        public P9Volume At = at, Inside = inside;
        /// <summary>The open file of a fid opened as a regular file.</summary>
        public IP9File? File;
        /// <summary>The file the fid was walked to, or opened as: that one's owner is kept until <see cref="File"/> is closed.</summary>
        public FileKey Key = key;
        public P9FileId FileId => Key.Id;
        /// <summary>
        /// Whether this stands for its file, by whatever name that has now, and not for what is at <see cref="Path"/>: it is a
        /// copy of a fid the file is open by, which the guest's kernel takes for any name of the file, or the name was replaced.
        /// </summary>
        public bool OfFile;
        /// <summary>The listing taken when the directory was read from its start, "." and ".." included.</summary>
        public List<P9DirEntry>? Dir;
        /// <summary>What <see cref="ShareWatch"/> knows of the open file, once the guest wrote to it.</summary>
        public ShareWatch.Writing? Writing;
        /// <summary>Of an open file: whether the guest's kernel still has it by <see cref="Path"/>, and has not removed or replaced that name.</summary>
        public bool Named = true;
    }

    /// <summary>The state of one connection.</summary>
    private sealed class Session(P9Server server, Action conn)
    {
        private uint _msize = MaxMessage;
        /// <summary>The largest message of this session, as Tversion agreed it.</summary>
        public uint MSize => _msize;
        private Export? _export;
        private readonly Dictionary<uint, Fid> _fids = [];
        /// <summary>The fids with an open file.</summary>
        private int _open;
        /// <summary>The files open in this session whose size the guest's kernel can know.</summary>
        private readonly Dictionary<P9FileId, Sized> _sizes = [];
        /// <summary>The sizes the kernel has of files that are not open, by name: where <see cref="Sized"/> starts. Forgotten when there are many.</summary>
        private readonly Dictionary<string, (P9FileId Id, ulong Size)> _closedSizes = new(StringComparer.Ordinal);
        private const int ClosedSizesKept = 4096;

        /// <summary>
        /// A file the guest has open, and the size its kernel has for it: as last told, or as its own writes made it
        /// since. Null if that is not known.
        /// </summary>
        private sealed class Sized
        {
            public ulong? Size;
            /// <summary>It was open by several names, each of which may be an inode of its own to the kernel.</summary>
            public bool Mixed;
            public readonly List<Fid> Fids = [];
        }

        /// <summary>Closes the session's open files as it ends: no client is left to tell a file's failure to close.</summary>
        public void CloseFiles()
        {
            foreach (var f in _fids.Values)
            {
                try { CloseFile(f); } catch (Exception) { }
            }
            _fids.Clear();
        }

        /// <summary>Closes the open file of f, if it has one; a failure to close is thrown.</summary>
        private void CloseFile(Fid f)
        {
            if (f.File is null) return;
            var file = f.File;
            f.File = null;
            _open--;
            server._owners.Closed(f.FileId);
            if (_sizes.TryGetValue(f.FileId, out var sized) && sized.Fids.Remove(f) && sized.Fids.Count == 0)
            {
                _sizes.Remove(f.FileId);
                if (f.Named && !sized.Mixed && sized.Size is { } size) KeepClosedSize(f.Path, f.FileId, size);
            }
            var written = f.Writing is null ? null : _export?.Watch;
            written?.Closing(f, file);
            try
            {
                file.Dispose();
            }
            finally
            {
                written?.Closed(f);
            }
        }

        private void CloseFileQuietly(Fid f)
        {
            try { CloseFile(f); } catch (Exception) { }
        }

        /// <summary>Makes file the open file of f, in place of the one it has.</summary>
        private void SetFile(Fid f, IP9File file, in P9Attr a)
        {
            CloseFileQuietly(f);
            f.File = file;
            var id = a.Id;
            f.Key = FileKey.Of(a);
            f.Named = true;
            server._owners.Opened(id);
            _open++;
            if (!id.IsKnown) return;
            if (!_sizes.TryGetValue(id, out var sized)) _sizes[id] = sized = new Sized { Size = _closedSizes.Remove(f.Path, out var known) && known.Id == id ? known.Size : null };
            sized.Mixed |= sized.Fids.Count > 0 && sized.Fids[0].Path != f.Path;
            sized.Fids.Add(f);
        }

        /// <summary>
        /// Whether the guest's kernel has the right size of a file already, and is not to be told it. Its programs can write
        /// to the file while another asks for its attributes: an answer from before a write, which the kernel takes
        /// after it, would make the file shorter to it, and the next append would go over the last one.
        /// (One from before the file was opened still can: to a file that is not open the size is always told.)
        /// </summary>
        private bool KnowsSize(Fid f, in P9Attr a)
        {
            if (!a.Id.IsKnown || a.Type != P9FileType.File) return false;
            if (!_sizes.TryGetValue(a.Id, out var s))
            {
                KeepClosedSize(f.Path, a.Id, a.Size);
                return false;
            }
            // A name it came by anew, or another name of the file, may be another inode to it, which has no size yet.
            if (s.Mixed) return false;
            foreach (var o in s.Fids) if (!o.Named || o.Path != f.Path) return false;
            if (s.Size == a.Size) return true;
            s.Size = a.Size;
            return false;
        }

        /// <summary>The guest's kernel wrote to a file up to end.</summary>
        private void SizeWritten(in P9FileId id, ulong end)
        {
            if (id.IsKnown && _sizes.TryGetValue(id, out var s) && s.Size < end) s.Size = end;
        }

        /// <summary>The guest's kernel gave a file another size, or is to be told its size again (null).</summary>
        private void SizeSet(in P9FileId id, ulong? size)
        {
            if (_sizes.TryGetValue(id, out var s)) s.Size = size;
        }

        private void KeepClosedSize(string path, in P9FileId id, ulong size)
        {
            if (_closedSizes.Count >= ClosedSizesKept) _closedSizes.Clear();
            _closedSizes[path] = (id, size);
        }

        /// <summary>The guest's kernel dropped a name, and those below it.</summary>
        private void Unnamed(string path)
        {
            _closedSizes.Clear();
            foreach (var s in _sizes.Values)
            {
                foreach (var f in s.Fids) if (Under(f.Path, path)) f.Named = false;
            }
        }


        /// <summary>Binds n to a path, in place of the fid it names now (whose open file is closed).</summary>
        private void NewFid(uint n, string path, P9FileType type, uint uid, in FileKey key, P9Volume at, P9Volume inside, bool ofFile = false)
        {
            if (_fids.TryGetValue(n, out var old)) CloseFileQuietly(old);
            else if (_fids.Count >= MaxFids) throw P9Errno.ENFILE.Ex();
            _fids[n] = new Fid(path, type, uid, key, at, inside) { OfFile = ofFile };
        }

        private Fid? GetFid(uint n, out P9Errno err)
        {
            if (_fids.TryGetValue(n, out var f))
            {
                err = P9Errno.None;
                return f;
            }
            err = P9Errno.EBADF;
            return null;
        }

        /// <summary>A fid that must be a directory: names are made below it.</summary>
        private Fid? DirFid(uint n, out P9Errno err)
        {
            var f = GetFid(n, out err);
            if (f is not null && f.Type != P9FileType.Dir)
            {
                err = P9Errno.ENOTDIR;
                return null;
            }
            return f;
        }

        private static void Fail(P9Errno err)
        {
            if (err != P9Errno.None) throw err.Ex();
        }

        public void Handle(byte typ, Reader r, Writer w)
        {
            // Not for the content of files: a file that is being written to is known for that before.
            if (_export?.Watch is { } watch && (typ is Tclunk or Tremove or Tlopen || (Changes(typ) && typ != Twrite)))
            {
                lock (watch.Gate) HandleOne(typ, r, w);
            }
            else HandleOne(typ, r, w);
        }

        private void HandleOne(byte typ, Reader r, Writer w)
        {
            if (typ == Tflush)
            {
                // Every request before this one was answered already.
                return;
            }
            if (typ == Tversion)
            {
                // A (new) session on this connection.
                uint msize = r.U32();
                var version = r.Str();
                r.Check();
                // The answer's msize is no larger than the client's, as 9P has it; a client's
                // below the server's least it cannot work with.
                if (msize < MinMessage) throw P9Errno.EINVAL.Ex();
                _msize = Math.Min(msize, MaxMessage);
                CloseFiles();
                w.U32(_msize);
                w.Str(version.AsSpan().StartsWith(Encoding.ASCII.GetBytes(VersionName)) ? VersionName : "unknown");
                return;
            }
            if (typ == Tauth) throw P9Errno.EOPNOTSUPP.Ex();
            if (typ == Tattach)
            {
                // The guest attaches once per user it acts as (access=client), each time to the
                // same file system.
                uint n = r.U32();
                r.U32();
                r.Str();
                string name = Encoding.UTF8.GetString(r.Str());
                uint uid = r.U32();
                r.Check();
                if (_export is null) _export = server.Attach(name, conn);
                else if (name != _export.Name) throw P9Errno.ENOENT.Ex();
                var a = _export.Fs.Stat("/");
                if (a.Type != P9FileType.Dir) throw P9Errno.ENOTDIR.Ex();
                NewFid(n, "/", P9FileType.Dir, uid, FileKey.Of(a), _export.Inside(a), _export.Inside(a));
                w.Qid(QidOf("/", a));
                if (uid != RepeatUid) _export.Watch?.Visit("/");
                return;
            }
            if (_export is null) throw P9Errno.EBADF.Ex();
            var fs = _export.Fs;
            var watch = _export.Watch;

            if (r.Length >= HeaderSize + 4 && _fids.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(r.Buf.AsSpan(HeaderSize)), out var by) && by.Uid == RepeatUid
                && typ is not (Twalk or Tclunk or Tstatfs or Tgetattr))
            {
                HandleRepeat(typ, r, w);
                return;
            }

            if (_export.ReadOnly)
            {
                if (Changes(typ)) throw P9Errno.EROFS.Ex();
                if (typ == Tlopen)
                {
                    if (r.Length >= HeaderSize + 8)
                    {
                        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(r.Buf.AsSpan(HeaderSize + 4));
                        if ((flags & OpenAccessMask) != 0 || (flags & OpenTruncate) != 0) throw P9Errno.EROFS.Ex();
                    }
                }
                else if (typ == Tremove)
                {
                    // The fid goes away as Tremove's does, and nothing is removed.
                    uint n = r.U32();
                    // A request cut short is EPROTO, and takes no fid away.
                    r.Check();
                    if (_fids.Remove(n, out var f)) CloseFileQuietly(f);
                    throw P9Errno.EROFS.Ex();
                }
            }

            switch (typ)
            {
                case Twalk:
                {
                    uint n = r.U32();
                    uint newfid = r.U32();
                    int count = r.U16();
                    // A request cut short is EPROTO: no fid is bound or replaced by it.
                    r.Check();
                    var f = GetFid(n, out var err);
                    Fail(err);
                    string path = f!.Path;
                    var ftype = f.Type;
                    var key = f.Key;
                    P9Volume at = f.At, inside = f.Inside;
                    var qids = new List<Qid>(count);
                    for (int i = 0; i < count; i++)
                    {
                        P9Attr a;
                        string next;
                        try
                        {
                            (a, next, at) = Step(path, ftype, inside, r, f.Uid);
                        }
                        catch (Exception) when (i > 0)
                        {
                            break;
                        }
                        path = next;
                        ftype = a.Type;
                        key = FileKey.Of(a);
                        inside = _export.Inside(a);
                        qids.Add(QidOf(path, a));
                        if (f.Uid != RepeatUid) watch?.Seen(path, a);
                    }
                    if (qids.Count == count)
                    {
                        // A fid replaced here (newfid in use, or walked in place) closes its open file.
                        NewFid(newfid, path, ftype, f.Uid, key, at, inside, ofFile: count == 0 && (f.OfFile || f.File is not null));
                        if (ftype == P9FileType.Dir && f.Uid != RepeatUid) watch?.Visit(path);
                    }
                    w.U16((ushort)qids.Count);
                    foreach (var q in qids) w.Qid(q);
                    return;
                }

                case Tclunk or Tremove:
                {
                    uint n = r.U32();
                    r.Check();
                    var f = GetFid(n, out var err);
                    Fail(err);
                    _fids.Remove(n);
                    Exception? closeErr = null;
                    try { CloseFile(f!); } catch (Exception e) { closeErr = e; }
                    if (typ == Tremove)
                    {
                        if (f!.Path == "/") throw P9Errno.EBUSY.Ex();
                        // Tremove's answer is the removal's: a file that is gone is not reported
                        // as a failure for its close.
                        RemoveFile(fs, f.At, f.Path, f.Type == P9FileType.Dir);
                        return;
                    }
                    if (closeErr is not null) throw closeErr;
                    return;
                }

                case Tstatfs:
                {
                    GetFid(r.U32(), out var err);
                    Fail(err);
                    var s = fs.StatFs();
                    if (s.BlockSize == 0) s.BlockSize = 4096;
                    w.U32(FsMagic);
                    w.U32(s.BlockSize);
                    w.U64(s.Blocks);
                    w.U64(s.BlocksFree);
                    w.U64(s.BlocksAvailable);
                    w.U64(s.Files);
                    w.U64(s.FilesFree);
                    w.U64(0);   // fsid
                    w.U32(255); // longest name
                    return;
                }

                case Tlopen:
                {
                    var f = GetFid(r.U32(), out var err);
                    uint flags = r.U32();
                    Fail(err);
                    r.Check();
                    // Until the owner is known to be that of an open file.
                    using var names = f!.At.Keep();
                    // A fid that is open already is opened again by its name, as it was.
                    bool ofFile = f.OfFile;
                    var a = Find(f, ofFile);
                    // A fid is a directory from its walk on, or never: a name that changed
                    // between the two was changed on the host.
                    if ((a.Type == P9FileType.Dir) != (f.Type == P9FileType.Dir)) throw P9Errno.ESTALE.Ex();
                    f.Type = a.Type;
                    if (a.Type == P9FileType.File)
                    {
                        if (_open >= MaxOpenFiles && f.File is null) throw P9Errno.ENFILE.Ex();
                        var how = OpenFlags(flags);
                        // Of a file that has to be a certain one nothing is cut off before it is known to be that.
                        bool cut = ofFile && how.Truncate;
                        var file = fs.Open(f.Path, cut ? how with { Truncate = false, Write = true } : how);
                        P9Attr opened;
                        try
                        {
                            // The file itself: the host may have changed what the name is.
                            opened = file.Stat();
                            if (ofFile && FileKey.Of(opened) != f.Key) throw P9Errno.ESTALE.Ex();
                            if (cut)
                            {
                                file.Truncate(0);
                                opened = file.Stat();
                            }
                        }
                        catch (Exception)
                        {
                            try { file.Dispose(); } catch (Exception) { }
                            throw;
                        }
                        SetFile(f, file, opened);
                        if ((flags & OpenTruncate) != 0)
                        {
                            SizeSet(opened.Id, null);
                            watch?.Truncated(f, opened);
                            a = opened;
                        }
                    }
                    f.Dir = null;
                    w.Qid(QidOf(f.Path, a));
                    w.U32(0); // iounit: the message size bounds a read or write
                    return;
                }

                case Tlcreate:
                {
                    var f = DirFid(r.U32(), out var err);
                    string name = r.Name();
                    uint flags = r.U32(), mode = r.U32(), gid = r.U32();
                    Fail(err);
                    r.Check();
                    if (_open >= MaxOpenFiles) throw P9Errno.ENFILE.Ex();
                    string path = Join(f!.Path, name);
                    // Nobody finds what is made here before its owner is known.
                    using var names = f.Inside.Take();
                    using var owner = NewOwner(fs, f, gid);
                    IP9File file;
                    bool made = true;
                    try
                    {
                        if (owner is null) throw NoRoom(fs, path);
                        file = fs.Create(path, mode & 0xFFF);
                    }
                    catch (Exception e) when ((flags & OpenExclusive) == 0 && P9Errors.Of(e) == P9Errno.EEXIST)
                    {
                        // The guest sends Tlcreate for a name it believes missing; if it exists
                        // now (the host made it meanwhile), an open that is not exclusive opens
                        // it, as on a local file system.
                        var existing = fs.Stat(path);
                        if (existing.Type == P9FileType.Dir) throw P9Errno.EISDIR.Ex();
                        if (existing.Type == P9FileType.Symlink) throw P9Errno.EEXIST.Ex();
                        file = fs.Open(path, OpenFlags(flags) with { Write = true });
                        made = false;
                    }
                    P9Attr a;
                    try
                    {
                        a = file.Stat();
                    }
                    catch (Exception)
                    {
                        try { file.Dispose(); } catch (Exception) { }
                        throw;
                    }
                    if (made)
                    {
                        owner!.Is(a.Id);
                        watch?.Own(path, a);
                    }
                    f.Path = path;
                    f.Type = P9FileType.File;
                    f.At = f.Inside;
                    f.Dir = null;
                    SetFile(f, file, a);
                    if (!made && (flags & OpenTruncate) != 0) watch?.Truncated(f, a);
                    w.Qid(QidOf(path, a));
                    w.U32(0);
                    return;
                }

                case Tmkdir or Tsymlink:
                {
                    var f = DirFid(r.U32(), out var err);
                    string name = r.Name();
                    Fail(err);
                    string path = Join(f!.Path, name);
                    // Nobody finds what is made here, or puts another thing there, before its owner is known.
                    using var names = f.Inside.Take();
                    uint mode = typ == Tmkdir ? r.U32() : 0;
                    string target = typ == Tsymlink ? r.Text() : "";
                    uint gid = r.U32();
                    r.Check();
                    using var owner = NewOwner(fs, f, gid) ?? throw NoRoom(fs, path);
                    if (typ == Tmkdir) fs.Mkdir(path, mode & 0xFFF);
                    else fs.Symlink(path, target);
                    var a = fs.Stat(path);
                    owner.Is(a.Id);
                    watch?.Own(path, a);
                    w.Qid(QidOf(path, a));
                    return;
                }

                case Tlink:
                {
                    // Tlink dfid fid name: a new name in the directory dfid for the file fid.
                    // Regular files only: a hard link to a symbolic link is one that some hosts
                    // follow.
                    var d = DirFid(r.U32(), out var err);
                    Fail(err);
                    var f = GetFid(r.U32(), out err);
                    string name = r.Name();
                    Fail(err);
                    r.Check();
                    if (f!.Type != P9FileType.File) throw P9Errno.EPERM.Ex();
                    using var names = d!.Inside.Keep();
                    var key = FileKey.Of(Find(f, f.OfFile || f.File is not null));
                    watch?.Before(f.Path);
                    fs.Link(f.Path, Join(d.Path, name));
                    Linked(key, f.Path);
                    Linked(key, Join(d.Path, name));
                    watch?.OwnNow(f.Path);
                    watch?.OwnNow(Join(d.Path, name));
                    return;
                }

                case Tunlinkat:
                {
                    var f = DirFid(r.U32(), out var err);
                    string name = r.Name();
                    uint flags = r.U32();
                    Fail(err);
                    r.Check();
                    RemoveFile(fs, f!.Inside, Join(f.Path, name), (flags & UnlinkRemoveDir) != 0);
                    return;
                }

                case Trenameat or Trename:
                {
                    string from, to;
                    P9Volume volume;
                    if (typ == Trenameat)
                    {
                        var od = DirFid(r.U32(), out var err);
                        string oldName = r.Name();
                        Fail(err);
                        var nd = DirFid(r.U32(), out err);
                        string newName = r.Name();
                        Fail(err);
                        from = Join(od!.Path, oldName);
                        to = Join(nd!.Path, newName);
                        volume = nd.Inside;
                    }
                    else
                    {
                        var f = GetFid(r.U32(), out var err);
                        Fail(err);
                        var d = DirFid(r.U32(), out err);
                        string name = r.Name();
                        Fail(err);
                        from = f!.Path;
                        to = Join(d!.Path, name);
                        volume = d.Inside;
                    }
                    r.Check();
                    if (from == "/") throw P9Errno.EBUSY.Ex();
                    // Renaming a path to itself changes nothing, but the path has to be there (ENOENT).
                    if (from == to)
                    {
                        fs.Stat(from);
                        return;
                    }
                    if (Under(to, from)) throw P9Errno.EINVAL.Ex();
                    // A rename stays on its volume.
                    using var names = volume.Take();
                    // Asked before the rename, which once done is not to fail, whatever the host does next.
                    var replaced = LastName(fs, to);
                    // A new spelling of the same name, where the host ignores case, replaces nothing.
                    if (replaced.IsKnown && LastName(fs, from) == replaced) replaced = default;
                    watch?.Before(from);
                    fs.Rename(from, to);
                    server._owners.Removed(replaced);
                    Unnamed(to);
                    Replaced(to);
                    MoveFids(from, to);
                    watch?.OwnMove(from, to);
                    return;
                }

                case Treadlink:
                {
                    var f = GetFid(r.U32(), out var err);
                    Fail(err);
                    string target = fs.Readlink(f!.Path);
                    // A target that does not fit a string of 9P, or the session's msize, is not cut.
                    int length = Encoding.UTF8.GetByteCount(target);
                    if (length > 0xffff || HeaderSize + 2 + length > _msize) throw P9Errno.ENAMETOOLONG.Ex();
                    w.Str(target);
                    return;
                }

                case Tgetattr:
                {
                    var f = GetFid(r.U32(), out var err);
                    Fail(err);
                    using var names = f!.At.Keep();
                    var a = Look(f, out var open);
                    uint format = ModeRegular;
                    ulong nlink = 1;
                    switch (a.Type)
                    {
                        case P9FileType.Dir: format = ModeDir; nlink = 2; break;
                        case P9FileType.Symlink: format = ModeSymlink; break;
                    }
                    if (a.Nlink != 0) nlink = a.Nlink;
                    var atime = a.ATime == default ? a.MTime : a.ATime;
                    var ctime = a.CTime == default ? a.MTime : a.CTime;
                    w.U64(KnowsSize(f, a) ? GetattrBasic & ~GetattrSize : GetattrBasic);
                    w.Qid(QidOf(f.Path, a));
                    w.U32(format | a.Mode & 0xFFF);
                    var (uid, gid) = server._owners.Of(a.Id, byName: open is null);
                    w.U32(uid);
                    w.U32(gid);
                    w.U64(nlink);
                    w.U64(0); // rdev
                    w.U64(a.Size);
                    w.U64(4096); // block size
                    w.U64((a.Size + 511) / 512);
                    w.Time(atime);
                    w.Time(a.MTime);
                    w.Time(ctime);
                    w.U64(0); // creation time
                    w.U64(0);
                    w.U64(0); // generation
                    w.U64(0); // data version
                    return;
                }

                case Tsetattr:
                {
                    var f = GetFid(r.U32(), out var err);
                    uint valid = r.U32(), mode = r.U32();
                    uint uid = r.U32(), gid = r.U32();
                    ulong size = r.U64();
                    ulong atimeSec = r.U64(), atimeNsec = r.U64(), mtimeSec = r.U64(), mtimeNsec = r.U64();
                    Fail(err);
                    r.Check();
                    var attr = new P9SetAttr();
                    if ((valid & SetattrMode) != 0) attr.Mode = mode & 0xFFF;
                    if ((valid & SetattrSize) != 0) attr.Size = size;
                    var now = DateTime.UtcNow;
                    if ((valid & SetattrATime) != 0) attr.ATime = (valid & SetattrATimeSet) != 0 ? FromUnix(atimeSec, atimeNsec) : now;
                    if ((valid & SetattrMTime) != 0) attr.MTime = (valid & SetattrMTimeSet) != 0 ? FromUnix(mtimeSec, mtimeNsec) : now;

                    // The owner is changed after the rest, and both are one step to the others.
                    bool owner = (valid & (SetattrUid | SetattrGid)) != 0;
                    using var names = owner ? f!.At.Take() : f!.At.Keep();
                    var id = Look(f, out var open).Id;

                    void Change()
                    {
                        if (attr.IsEmpty) return;
                        if (open is null)
                        {
                            _closedSizes.Remove(f.Path);
                            watch?.Before(f.Path);
                            fs.SetAttr(f.Path, attr);
                            watch?.OwnNow(f.Path);
                            return;
                        }
                        // All of it through the open file: its name may be gone, or another file's by now.
                        if (attr.Size is ulong sz)
                        {
                            watch?.Writes(open);
                            bool done = false;
                            try
                            {
                                open.File!.Truncate(sz);
                                done = true;
                            }
                            finally
                            {
                                SizeSet(open.FileId, done ? sz : null);
                                watch?.Wrote(open, null, done ? sz : null);
                            }
                        }
                        attr.Size = null;
                        if (attr.IsEmpty) return;
                        if (open.Writing is null) watch?.Before(open.Path);
                        else watch!.Writes(open);
                        try { open.File!.SetAttr(attr); }
                        finally
                        {
                            if (open.Writing is null) watch?.OwnNow(open.Path, open.FileId);
                            else watch!.Wrote(open, null);
                        }
                    }

                    // The host's owner stays: whom the guest gave the file to is the machine's to know.
                    // It changes last, once nothing else can fail, and nothing changes if it cannot be remembered.
                    uint? newUid = (valid & SetattrUid) != 0 ? uid : null, newGid = (valid & SetattrGid) != 0 ? gid : null;
                    if (newUid is null && newGid is null)
                    {
                        Change();
                        return;
                    }
                    if (!server._owners.Set(id, newUid, newGid, Change)) throw P9Errno.ENOSPC.Ex();
                    return;
                }

                case Treaddir:
                {
                    var f = GetFid(r.U32(), out var err);
                    ulong offset = r.U64();
                    uint count = r.U32();
                    Fail(err);
                    r.Check();
                    if (f!.Type != P9FileType.Dir) throw P9Errno.ENOTDIR.Ex();
                    if (offset == 0 || f.Dir is null)
                    {
                        var list = fs.ReadDir(f.Path);
                        // "." and ".." have the inodes Tgetattr gives their directories.
                        var dot = fs.Stat(f.Path);
                        var dotdot = fs.Stat(Parent(f.Path));
                        var dir = new List<P9DirEntry>(list.Count + 2)
                        {
                            new(".", P9FileType.Dir, dot.Ino, dot.Dev),
                            new("..", P9FileType.Dir, dotdot.Ino, dotdot.Dev),
                        };
                        dir.AddRange(list);
                        f.Dir = dir;
                        watch?.Listed(f.Path, list);
                    }
                    int limit = (int)Math.Min(count, _msize - HeaderSize - 4);
                    w.U32(0);
                    int start = w.Length;
                    for (ulong i = offset; i < (ulong)f.Dir.Count; i++)
                    {
                        var e = f.Dir[(int)i];
                        int nameLen = Encoding.UTF8.GetByteCount(e.Name);
                        if (w.Length - start + 24 + nameLen > limit) break;
                        string path = e.Name switch
                        {
                            "." => f.Path,
                            ".." => Parent(f.Path),
                            _ => Join(f.Path, e.Name),
                        };
                        byte kind = e.Type switch
                        {
                            P9FileType.Dir => DirentDir,
                            P9FileType.Symlink => DirentSymlink,
                            _ => DirentRegular,
                        };
                        w.Qid(new Qid(QidType(e.Type), 0, Inode(path, e.Ino, e.Dev)));
                        w.U64(i + 1);
                        w.U8(kind);
                        w.Str(e.Name);
                    }
                    w.PutU32At(HeaderSize, (uint)(w.Length - start));
                    return;
                }

                case Tread:
                {
                    var f = GetFid(r.U32(), out var err);
                    ulong offset = r.U64();
                    uint count = r.U32();
                    Fail(err);
                    r.Check();
                    if (f!.File is null) throw (f.Type == P9FileType.Dir ? P9Errno.EISDIR : P9Errno.EBADF).Ex();
                    if (offset > long.MaxValue) throw P9Errno.EINVAL.Ex();
                    count = Math.Min(count, _msize - HeaderSize - 4);
                    w.U32(0);
                    int at = w.Length;
                    int n = f.File.ReadAt(w.Grow((int)count), (long)offset);
                    w.Truncate(at + n);
                    w.PutU32At(HeaderSize, (uint)n);
                    return;
                }

                case Twrite:
                {
                    var f = GetFid(r.U32(), out var err);
                    ulong offset = r.U64();
                    uint count = r.U32();
                    var data = r.Bytes((int)Math.Min(count, int.MaxValue));
                    Fail(err);
                    r.Check();
                    if (f!.File is null) throw (f.Type == P9FileType.Dir ? P9Errno.EISDIR : P9Errno.EBADF).Ex();
                    if (offset > long.MaxValue) throw P9Errno.EINVAL.Ex();
                    watch?.Writes(f);
                    int n = -1;
                    try { n = f.File.WriteAt(data, (long)offset); }
                    finally
                    {
                        // The kernel has the size a write would give from before it sends it.
                        if (n == data.Length) SizeWritten(f.FileId, offset + (ulong)n);
                        else SizeSet(f.FileId, null);
                        watch?.Wrote(f, n < 0 ? null : n == 0 ? 0 : offset + (ulong)n);
                    }
                    w.U32((uint)n);
                    return;
                }

                case Tfsync:
                {
                    var f = GetFid(r.U32(), out var err);
                    Fail(err);
                    f!.File?.Sync();
                    return;
                }

                case Tlock:
                {
                    // Locks are the guest's own: its kernel finds conflicts before it asks.
                    GetFid(r.U32(), out var err);
                    Fail(err);
                    w.U8(0);
                    return;
                }

                case Tgetlock:
                {
                    GetFid(r.U32(), out var err);
                    r.U8();
                    ulong start = r.U64(), length = r.U64();
                    uint proc = r.U32();
                    var client = r.Str();
                    Fail(err);
                    r.Check();
                    w.U8(LockUnlocked);
                    w.U64(start);
                    w.U64(length);
                    w.U32(proc);
                    w.Str(client);
                    return;
                }
            }
            // Device nodes, extended attributes (the guest mounts with noxattr) and anything unknown.
            throw P9Errno.EOPNOTSUPP.Ex();
        }

        /// <summary>
        /// The attributes of the file of f, and the fid it is open by, if it is. A fid that is not open
        /// itself may have a name that is gone, or another file's, by now: the guest's kernel uses any fid
        /// of a file it has, also for a program that has the file open still.
        /// </summary>
        private P9Attr Look(Fid f, out Fid? open)
        {
            open = f.File is null ? null : f;
            if (open is not null) return open.File!.Stat();
            // It is of a certain file, and the host tells no file from another: nothing is said of, or done to, what has its name.
            if (f.OfFile && !f.Key.IsKnown && f.Uid != RepeatUid) throw P9Errno.ESTALE.Ex();
            P9Attr a;
            try
            {
                a = Look(f.Path, f.Uid);
                if (f.Type == P9FileType.Dir && a.Id != f.FileId) Unnamed(f.Path); // the kernel drops a name that is another's now
            }
            catch (Exception) when (f.Type == P9FileType.Dir)
            {
                Unnamed(f.Path);
                throw;
            }
            // A directory on the way to a name that is gone can be something else now.
            catch (Exception e) when (P9Errors.Of(e) is P9Errno.ENOENT or P9Errno.ENOTDIR && f.Uid != RepeatUid && OpenFid(f) is { } file)
            {
                open = file;
                return file.File!.Stat();
            }
            if (FileKey.Of(a) == f.Key || f.Uid == RepeatUid) return a;
            open = OpenFid(f);
            if (open is not null) return open.File!.Stat();
            return f.OfFile ? Find(f, true) : a;
        }

        /// <summary>
        /// The names of files the guest made hard links of, as long as it did not remove them: its kernel has a name it
        /// made by a link without asking for a fid of it. Both ways.
        /// </summary>
        private readonly Dictionary<FileKey, HashSet<string>> _links = [];
        private readonly Dictionary<string, FileKey> _linked = new(StringComparer.Ordinal);

        private void Linked(in FileKey key, string name)
        {
            if (!key.IsKnown || (_linked.TryGetValue(name, out var was) && was == key)) return;
            Unlinked(name);
            if (_linked.Count >= server.LinksKept)
            {
                // Those of files that are open are needed. If these alone are too many, the new name is not known:
                // an open of it by a fid of one that is gone fails then.
                var open = new HashSet<FileKey>();
                foreach (var f in _fids.Values) if (f.File is not null || f.OfFile) open.Add(f.Key);
                foreach (var (n, of) in _linked) if (!open.Contains(of)) Unlinked(n);
                if (_linked.Count >= server.LinksKept) return;
            }
            _linked[name] = key;
            if (!_links.TryGetValue(key, out var names)) _links[key] = names = new(StringComparer.Ordinal);
            names.Add(name);
        }

        /// <summary>A name is gone, or another file's.</summary>
        private void Unlinked(string name)
        {
            if (!_linked.Remove(name, out var key)) return;
            var names = _links[key];
            names.Remove(name);
            if (names.Count == 0) _links.Remove(key);
        }

        /// <summary>A name was given to another file: the fids the guest's kernel has by it are for a program that has the old one open.</summary>
        private void Replaced(string name)
        {
            Unlinked(name);
            foreach (var f in _fids.Values) if (f.Type == P9FileType.File && f.Path == name) f.OfFile = true;
        }

        /// <summary>
        /// The attributes of the file f is to be opened or linked by, at its path. A fid that stands for its file
        /// (<see cref="Fid.OfFile"/>) is given another name of that if its own is gone or another file's, and if none is
        /// known, the request fails: it is never done to another file. Nor to one that cannot be told from others.
        /// </summary>
        /// <param name="ofFile">Whether the request is for the file of f, and not for what is at its path.</param>
        private P9Attr Find(Fid f, bool ofFile)
        {
            var fs = _export!.Fs;
            if (!ofFile) return fs.Stat(f.Path);
            // Where the host tells no file from another, what is at the path cannot be known to be the file.
            if (!f.Key.IsKnown) throw P9Errno.ESTALE.Ex();
            P9Attr a;
            try
            {
                a = fs.Stat(f.Path);
                if (FileKey.Of(a) == f.Key) return a;
            }
            catch (Exception)
            {
                if (ByAnotherName(f) is { } other) return other;
                throw;
            }
            return ByAnotherName(f) ?? throw P9Errno.ESTALE.Ex();
        }

        private P9Attr? ByAnotherName(Fid f)
        {
            if (_links.TryGetValue(f.Key, out var names))
            {
                foreach (var name in names) if (At(name) is { } a) return a;
            }
            // Names the guest looked up have fids of their own, maybe of another of its users.
            foreach (var o in _fids.Values)
            {
                if (o.Key == f.Key && o.Path != f.Path && At(o.Path) is { } a) return a;
            }
            return null;

            P9Attr? At(string name)
            {
                try
                {
                    var a = _export!.Fs.Stat(name);
                    if (FileKey.Of(a) != f.Key) return null;
                    f.Path = name;
                    f.Named = false;
                    return a;
                }
                catch (Exception)
                {
                    return null; // the name is not there any more, whatever the reason: it is not for the guest to know
                }
            }
        }

        /// <summary>A fid of this session that the file of f is open by, or null if there is none.</summary>
        private Fid? OpenFid(Fid f)
        {
            // An inode number alone is that of a later file, maybe, unless f is of an open one.
            if (_open == 0 || !f.Key.IsKnown || !(f.FileId.IsKnown || f.OfFile)) return null;
            foreach (var o in _fids.Values)
            {
                if (o.File is not null && o.Key == f.Key) return o;
            }
            return null;
        }

        /// <summary>
        /// The owner of what f's user makes in the directory f, or null if there is no room to remember it:
        /// it would show another owner than it was made with.
        /// </summary>
        private P9Owners.NewFile? NewOwner(IP9FileSystem fs, Fid f, uint gid)
        {
            var owner = server._owners.Expect(f.Uid, gid);
            // Where no owner is remembered anyway, the default one is as good as it gets.
            if (owner is null && !fs.Stat(f.Path).Id.IsKnown) return server._owners.Expect(DefaultOwner, DefaultOwner);
            return owner;
        }

        /// <summary>Why nothing is made at path without room for its owner: a name that exists comes first, as it does on a full disk.</summary>
        private static P9Exception NoRoom(IP9FileSystem fs, string path)
        {
            try
            {
                fs.Stat(path);
                return P9Errno.EEXIST.Ex();
            }
            catch (Exception e) when (P9Errors.Of(e) == P9Errno.ENOENT)
            {
                return P9Errno.ENOSPC.Ex();
            }
        }

        /// <summary>Removes a name, and forgets the owner of the file if that was its last one.</summary>
        private void RemoveFile(IP9FileSystem fs, P9Volume volume, string path, bool dir)
        {
            using var names = volume.Take();
            var id = LastName(fs, path);
            fs.Remove(path, dir);
            Unnamed(path);
            Unlinked(path);
            server._owners.Removed(id);
            _export!.Watch?.Own(path, null);
        }

        /// <summary>The file at path, if this is its only name and its owner may be known; else default. The caller takes the names of its volume.</summary>
        private P9FileId LastName(IP9FileSystem fs, string path)
        {
            if (!server._owners.MindsRemovals) return default;
            try
            {
                var a = fs.Stat(path);
                return a.Type == P9FileType.Dir || a.Nlink <= 1 ? a.Id : default;
            }
            catch (Exception)
            {
                return default; // nothing there; what the request itself says of it is its answer
            }
        }

        /// <summary>Walks one name from path, which is of type type and has the names of a volume in it, and returns what is there and the volume the name is on.</summary>
        private (P9Attr, string, P9Volume) Step(string path, P9FileType type, P9Volume inside, Reader r, uint uid)
        {
            // ".." is the one name that is not a plain path element.
            string raw = r.Text();
            r.Check();
            if (type != P9FileType.Dir) throw P9Errno.ENOTDIR.Ex();
            var fs = _export!.Fs;
            if (raw == "..")
            {
                string up = Parent(path);
                return (Look(up, uid), up, _export.Inside(fs.Stat(Parent(up))));
            }
            if (NameErrno(raw) is var errno and not P9Errno.None) throw errno.Ex();
            string next = Join(path, raw);
            return (Look(next, uid), next, inside);
        }

        /// <summary>The fids of a path and below it follow a move, as the guest's names do.</summary>
        private void MoveFids(string from, string to)
        {
            foreach (var f in _fids.Values)
            {
                if (Under(f.Path, from)) f.Path = to + f.Path[from.Length..];
            }
            if (_linked.TryGetValue(from, out var key))
            {
                Unlinked(from);
                Linked(key, to);
                return;
            }
            List<(string, FileKey)>? below = null;
            foreach (var (name, of) in _linked) if (Under(name, from)) (below ??= []).Add((name, of));
            foreach (var (name, of) in below ?? [])
            {
                Unlinked(name);
                Linked(of, to + name[from.Length..]);
            }
        }

        // --- The host's changes, repeated by a program of the guest (HostEdits) ---------------

        /// <summary>The change being repeated on this export, if any.</summary>
        private Repeat? Repeated => _export!.Edits?.Current is { } c && c.Share == _export.Watch ? c : null;

        /// <summary>What a guest user is told is at a path.</summary>
        private P9Attr Look(string path, uint uid)
            => uid == RepeatUid && Repeated is { } c ? c.Stat(path, _export!.Fs) : _export!.Fs.Stat(path);

        /// <summary>
        /// A request of <see cref="RepeatUid"/> that would change something: it is the change being repeated, which the
        /// host made already, or refused. No request that comes here acts on the host.
        /// </summary>
        private void HandleRepeat(byte typ, Reader r, Writer w)
        {
            var c = Repeated;
            var f = _fids[r.U32()];
            switch (typ)
            {
                case Tlopen:
                {
                    var a = Look(f.Path, RepeatUid);
                    w.Qid(QidOf(f.Path, a));
                    w.U32(0);
                    return;
                }
                case Tlcreate or Tmkdir or Tsymlink:
                {
                    string path = Join(f.Path, r.Name());
                    r.Check();
                    var kind = typ switch { Tlcreate => RepeatKind.MakeFile, Tmkdir => RepeatKind.MakeDirectory, _ => RepeatKind.MakeLink };
                    if (c is null || c.Kind != kind || c.Path != path || c.Done) break;
                    c.Done = true;
                    w.Qid(QidOf(path, c.Now));
                    if (typ != Tlcreate) return;
                    f.Path = path;
                    f.Type = P9FileType.File;
                    f.At = f.Inside;
                    w.U32(0);
                    return;
                }
                case Tunlinkat:
                {
                    string path = Join(f.Path, r.Name());
                    r.Check();
                    if (c is not { Kind: RepeatKind.Remove or RepeatKind.RemoveDirectory } || c.Path != path) break;
                    c.Done = true;
                    Unnamed(path);
                    Unlinked(path);
                    TakenByHost(f.Inside, c.Before);
                    return;
                }
                case Trenameat:
                {
                    string from = Join(f.Path, r.Name());
                    var d = DirFid(r.U32(), out var err);
                    string name = r.Name();
                    Fail(err);
                    r.Check();
                    if (c is not { Kind: RepeatKind.Move, From: { } was } || was != from || c.Path != Join(d!.Path, name)) break;
                    c.Done = true;
                    Unnamed(c.Path);
                    Replaced(c.Path);
                    TakenByHost(d.Inside, c.Before);
                    MoveFids(from, c.Path);
                    return;
                }
                case Tsetattr:
                    if (c is not { Kind: RepeatKind.Write or RepeatKind.Attributes or RepeatKind.MakeFile } || c.Path != f.Path) break;
                {
                    uint valid = r.U32();
                    if ((valid & (c.Kind == RepeatKind.Attributes ? SetattrMode : SetattrSize)) != 0) c.Done = true;
                    if ((valid & SetattrSize) != 0) SizeSet(f.FileId, null);
                    return;
                }
                case Twrite:
                {
                    ulong offset = r.U64();
                    uint count = r.U32();
                    r.Check();
                    SizeWritten(f.FileId, offset + count);
                    if (c is not { Kind: RepeatKind.Write } || c.Path != f.Path) break;
                    c.Done = true;
                    w.U32(count);
                    return;
                }
                case Treadlink:
                    w.Str(c is { Kind: RepeatKind.MakeLink } && c.Path == f.Path ? c.LinkTarget : _export!.Fs.Readlink(f.Path));
                    return;
                case Tfsync:
                    return;
            }
            throw P9Errno.EPERM.Ex();
        }

        /// <summary>The host removed what a name was, or put something else there.</summary>
        private void TakenByHost(P9Volume volume, P9Attr? before)
        {
            if (before is not { } b || (b.Type != P9FileType.Dir && b.Nlink > 1)) return;
            // Whoever still found it there is done with it then.
            using var names = volume.Take();
            server._owners.Removed(b.Id, byHost: true);
        }

        private static DateTime FromUnix(ulong sec, ulong nsec)
        {
            try
            {
                return DateTime.UnixEpoch.AddTicks(checked((long)sec * TimeSpan.TicksPerSecond + (long)(nsec / 100)));
            }
            catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException)
            {
                throw P9Errno.EINVAL.Ex();
            }
        }
    }
}
