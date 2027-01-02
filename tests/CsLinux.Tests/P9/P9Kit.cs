using System.Buffers.Binary;
using System.Text;
using CsLinux.Tests.Net;
using Xunit;
using T = CsLinux.P9Server;

namespace CsLinux.Tests.P9;

/// <summary>Message fields: a request body is made of these (go-linux internal/p9 server_test.go's msg).</summary>
internal static class Msg
{
    public const uint ORdwr = 2, OWronly = 1, OExcl = 0x80, OTrunc = 0x200, RemoveDir = 0x200;
    public const uint SetMode = 1, SetUid = 2, SetGid = 4, SetSize = 8, SetATime = 16, SetMTime = 32, SetATimeSet = 128, SetMTimeSet = 256;
    public const uint NoFid = uint.MaxValue;

    public static byte[] Of(params object[] fields)
    {
        var b = new List<byte>();
        foreach (var f in fields)
        {
            switch (f)
            {
                case byte v: b.Add(v); break;
                case ushort v: b.AddRange(BitConverter.GetBytes(v)); break;
                case uint v: b.AddRange(BitConverter.GetBytes(v)); break;
                case ulong v: b.AddRange(BitConverter.GetBytes(v)); break;
                case string v:
                    var s = Encoding.UTF8.GetBytes(v);
                    b.AddRange(BitConverter.GetBytes((ushort)s.Length));
                    b.AddRange(s);
                    break;
                case byte[] v: b.AddRange(v); break;
                default: throw new ArgumentException($"msg: {f.GetType()}");
            }
        }
        return [.. b];
    }

    /// <summary>A name of bytes that are no UTF-8, as a string field.</summary>
    public static byte[] Raw(params byte[] name) => [(byte)name.Length, 0, .. name];

    public static object[] SetattrBody(uint fid, uint valid, uint mode, ulong size, DateTime atime, DateTime mtime)
    {
        static (ulong, ulong) Split(DateTime t)
        {
            if (t == default) return (0, 0);
            long ticks = t.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks;
            return ((ulong)(ticks / TimeSpan.TicksPerSecond), (ulong)(ticks % TimeSpan.TicksPerSecond * 100));
        }
        var (asec, ansec) = Split(atime);
        var (msec, mnsec) = Split(mtime);
        return [fid, valid, mode, 0u, 0u, size, asec, ansec, msec, mnsec];
    }
}

/// <summary>Reads the fields of a reply body in order.</summary>
internal sealed class Fields(byte[] body)
{
    private int _at;
    public int Left => body.Length - _at;

    public ReadOnlySpan<byte> Take(int n)
    {
        if (Left < n) throw new Xunit.Sdk.XunitException($"the reply ends {n - Left} bytes early");
        var v = body.AsSpan(_at, n);
        _at += n;
        return v;
    }

    public byte U8() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public string Str() => Encoding.UTF8.GetString(Take(U16()));
    public Qid Qid() => new(U8(), U32(), U64());

    public DateTime Time()
    {
        ulong sec = U64(), nsec = U64();
        return DateTime.UnixEpoch.AddTicks((long)sec * TimeSpan.TicksPerSecond + (long)nsec / 100);
    }
}

internal readonly record struct Qid(byte Type, uint Version, ulong Path);

internal readonly record struct Attr(ulong Valid, Qid Qid, uint Mode, uint Uid, uint Gid, ulong Nlink, ulong Rdev, ulong Size,
    ulong BlockSize, ulong Blocks, DateTime ATime, DateTime MTime, DateTime CTime);

internal readonly record struct Dirent(Qid Qid, ulong Offset, byte Type, string Name);

/// <summary>One end of an in-process connection (Go's net.Pipe), as the server and the client take it.</summary>
internal sealed class PipeStream(HalfPipe input, HalfPipe output) : Stream
{
    public static (PipeStream Near, PipeStream Far) Pair()
    {
        HalfPipe a = new(), b = new();
        return (new PipeStream(a, b), new PipeStream(b, a));
    }

    public override int Read(byte[] buffer, int offset, int count) => input.ReadAsync(buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer.AsSpan(offset, count));

    protected override void Dispose(bool disposing)
    {
        input.Complete();
        output.Complete();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Speaks 9P2000.L to a server, one request at a time.</summary>
internal sealed class P9Client : IDisposable
{
    public readonly PipeStream Conn;
    /// <summary>Set when the server reset the connection.</summary>
    public readonly ManualResetEventSlim Reset = new();
    /// <summary>Done when the server is done with the connection.</summary>
    public readonly Task Done;
    private ushort _tag;

    public P9Client(T server)
    {
        var (near, far) = PipeStream.Pair();
        Conn = near;
        Done = Task.Factory.StartNew(() => server.Serve(far, () =>
        {
            Reset.Set();
            far.Dispose();
        }), TaskCreationOptions.LongRunning);
    }

    public void Dispose()
    {
        Conn.Dispose();
        NetTestKit.Received(Done);
    }

    /// <summary>Sends one request and returns the reply's type and body.</summary>
    public (byte Type, byte[] Body) Call(byte typ, byte[] body)
    {
        _tag++;
        var req = new byte[7 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(req, (uint)req.Length);
        req[4] = typ;
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(5), _tag);
        body.CopyTo(req, 7);
        Conn.Write(req);
        var head = new byte[7];
        Conn.ReadExactly(head);
        Assert.Equal(_tag, BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(5)));
        var reply = new byte[BinaryPrimitives.ReadUInt32LittleEndian(head) - 7];
        Conn.ReadExactly(reply);
        return (head[4], reply);
    }

    private static P9Errno ErrnoOf(byte typ, byte[] body) => typ != T.Rlerror || body.Length < 4 ? P9Errno.None : (P9Errno)BinaryPrimitives.ReadUInt32LittleEndian(body);

    /// <summary>Sends a request that must succeed and returns the reply's fields.</summary>
    public Fields Ok(byte typ, params object[] fields)
    {
        var (got, body) = Call(typ, Msg.Of(fields));
        if (got != typ + 1) throw new Xunit.Sdk.XunitException($"request {typ} answered with {got} (errno {ErrnoOf(got, body)})");
        return new Fields(body);
    }

    /// <summary>Sends a request that must be answered with the error number.</summary>
    public void Fails(P9Errno want, byte typ, params object[] fields)
    {
        var (got, body) = Call(typ, Msg.Of(fields));
        if (got != T.Rlerror || ErrnoOf(got, body) != want)
            throw new Xunit.Sdk.XunitException($"request {typ} answered with {got} (errno {ErrnoOf(got, body)}), want {want}");
    }

    /// <summary>Sends a request that must fail, with whatever error number the host gives.</summary>
    public void FailsWithSomeErrno(byte typ, params object[] fields)
    {
        var (got, body) = Call(typ, Msg.Of(fields));
        if (got != T.Rlerror || ErrnoOf(got, body) == P9Errno.None) throw new Xunit.Sdk.XunitException($"request {typ} answered with {got}, want an error");
    }

    /// <summary>Opens a session on the export, with fid 0 at its root.</summary>
    public void Attach(T.Export e)
    {
        Ok(T.Tversion, (uint)(128 << 10), "9P2000.L");
        Ok(T.Tattach, 0u, Msg.NoFid, "user", e.Name, 0u);
    }

    public Qid[] Walk(uint fid, uint newfid, params string[] names)
    {
        var f = Ok(T.Twalk, [fid, newfid, (ushort)names.Length, .. names]);
        var qids = new Qid[f.U16()];
        for (int i = 0; i < qids.Length; i++) qids[i] = f.Qid();
        return qids;
    }

    public Attr Getattr(uint fid)
    {
        var f = Ok(T.Tgetattr, fid, 0x7ffUL);
        return new(f.U64(), f.Qid(), f.U32(), f.U32(), f.U32(), f.U64(), f.U64(), f.U64(), f.U64(), f.U64(), f.Time(), f.Time(), f.Time());
    }

    public List<Dirent> Readdir(uint fid, ulong offset, uint count)
    {
        var f = Ok(T.Treaddir, fid, offset, count);
        var data = new Fields(f.Take((int)f.U32()).ToArray());
        var list = new List<Dirent>();
        while (data.Left > 0) list.Add(new(data.Qid(), data.U64(), data.U8(), data.Str()));
        return list;
    }

    public string Read(uint fid, ulong offset, uint count)
    {
        var f = Ok(T.Tread, fid, offset, count);
        return Encoding.UTF8.GetString(f.Take((int)f.U32()));
    }
}

/// <summary>A temporary host directory and an export of it.</summary>
internal sealed class ServedDir : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("p9test").FullName;
    public readonly T Server = new();
    public readonly T.Export Export;
    private readonly List<P9Client> _clients = [];

    public ServedDir(bool readOnly = false) => Export = Server.Add(new HostDirFs(Root), readOnly);

    public P9Client Connect()
    {
        var c = new P9Client(Server);
        _clients.Add(c);
        return c;
    }

    public P9Client Attached()
    {
        var c = Connect();
        c.Attach(Export);
        return c;
    }

    public string P(string name) => Path.Join(Root, name);
    public void WriteFile(string name, string data) => File.WriteAllText(P(name), data);
    // Reads the backing host file while the P9 server may hold it open; on Windows a plain
    // File.ReadAllText would hit the server's open handle, so it shares read, write and delete.
    public string HostFile(string name)
    {
        using var fs = new FileStream(P(name), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
        });
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    public void Mkdirs(params string[] names)
    {
        foreach (var n in names) Directory.CreateDirectory(P(n));
    }

    public void Symlink(string name, string target) => File.CreateSymbolicLink(P(name), target);

    public void Gone(string name) => Assert.False(Path.Exists(P(name)) || new FileInfo(P(name)).LinkTarget != null, $"{name} is still on the host");

    public void Dispose()
    {
        foreach (var c in _clients) c.Dispose();
        Directory.Delete(Root, true);
    }
}

/// <summary>An in-memory file system that cannot change (go's hostfs.FromIOFS of an fstest.MapFS): no inodes, no link counts, no space.</summary>
internal sealed class MemFs : IP9FileSystem
{
    private readonly Dictionary<string, (P9FileType Type, byte[] Data, DateTime MTime)> _nodes = new() { ["/"] = (P9FileType.Dir, [], DateTime.UnixEpoch.AddYears(50)) };

    /// <summary>Files by path ("d/f"), their directories made too.</summary>
    public MemFs(params (string Path, string Data)[] files)
    {
        foreach (var (p, data) in files) Add(p, data, DateTime.UnixEpoch.AddYears(50));
    }

    public MemFs Add(string path, string data, DateTime mtime)
    {
        string full = "/" + path;
        for (string d = T.Parent(full); d != "/"; d = T.Parent(d)) _nodes.TryAdd(d, (P9FileType.Dir, [], mtime));
        _nodes[full] = (P9FileType.File, Encoding.UTF8.GetBytes(data), mtime);
        return this;
    }

    public P9Attr Stat(string path)
    {
        if (!_nodes.TryGetValue(path, out var n)) throw P9Errno.ENOENT.Ex();
        return new P9Attr { Type = n.Type, Mode = n.Type == P9FileType.Dir ? 0x1ed : 0x1a4u, Size = (ulong)n.Data.Length, MTime = n.MTime };
    }

    public List<P9DirEntry> ReadDir(string path) =>
        [.. _nodes.Where(kv => kv.Key != "/" && T.Parent(kv.Key) == path).Select(kv => new P9DirEntry(kv.Key[(kv.Key.LastIndexOf('/') + 1)..], kv.Value.Type))];

    public IP9File Open(string path, P9OpenFlags flags)
    {
        if (flags.Write || flags.Truncate) throw P9Errno.EROFS.Ex();
        if (!_nodes.TryGetValue(path, out var n)) throw P9Errno.ENOENT.Ex();
        return new MemFile(n.Data, Stat(path));
    }

    private sealed class MemFile(byte[] data, P9Attr attr) : IP9File
    {
        public int ReadAt(Span<byte> buffer, long offset)
        {
            if (offset >= data.Length) return 0;
            int n = Math.Min(buffer.Length, data.Length - (int)offset);
            data.AsSpan((int)offset, n).CopyTo(buffer);
            return n;
        }

        public int WriteAt(ReadOnlySpan<byte> d, long offset) => throw P9Errno.EBADF.Ex();
        public P9Attr Stat() => attr;
        public void Truncate(ulong size) => throw P9Errno.EBADF.Ex();
        public void SetAttr(P9SetAttr a) => throw P9Errno.EROFS.Ex();
        public void Sync() { }
        public void Dispose() { }
    }

    public IP9File Create(string path, uint perm) => throw P9Errno.EROFS.Ex();
    public void Mkdir(string path, uint perm) => throw P9Errno.EROFS.Ex();
    public void Symlink(string path, string target) => throw P9Errno.EROFS.Ex();
    public string Readlink(string path) => throw P9Errno.EINVAL.Ex();
    public void Remove(string path, bool dir) => throw P9Errno.EROFS.Ex();
    public void Rename(string from, string to) => throw P9Errno.EROFS.Ex();
    public void Link(string target, string path) => throw P9Errno.EROFS.Ex();
    public void SetAttr(string path, P9SetAttr attr) => throw P9Errno.EROFS.Ex();
    public P9StatFs StatFs() => default;
}

/// <summary>A file system passed through to another, but for what fails where it is told to, as storage fails.</summary>
internal class Wrapped(IP9FileSystem fs) : IP9FileSystem
{
    public Dictionary<string, Exception> StatErrors = [];
    public Exception? StatFsError;
    public P9Attr? Root;
    public Dictionary<string, string> Symlinks = [];

    public virtual P9Attr Stat(string path)
    {
        if (StatErrors.TryGetValue(path, out var e)) throw e;
        if (Symlinks.ContainsKey(path)) return new P9Attr { Type = P9FileType.Symlink, Mode = 0x1ff };
        if (path == "/" && Root is { } r) return r;
        return fs.Stat(path);
    }

    public string Readlink(string path) => Symlinks.TryGetValue(path, out var t) ? t : fs.Readlink(path);
    public P9StatFs StatFs() => StatFsError is { } e ? throw e : fs.StatFs();
    public List<P9DirEntry> ReadDir(string path) => fs.ReadDir(path);
    public virtual IP9File Open(string path, P9OpenFlags flags) => fs.Open(path, flags);
    public virtual IP9File Create(string path, uint perm) => fs.Create(path, perm);
    public virtual void Mkdir(string path, uint perm) => fs.Mkdir(path, perm);
    public virtual void Symlink(string path, string target) => fs.Symlink(path, target);
    public virtual void Remove(string path, bool dir) => fs.Remove(path, dir);
    public virtual void Rename(string from, string to) => fs.Rename(from, to);
    public virtual void Link(string target, string path) => fs.Link(target, path);
    public virtual void SetAttr(string path, P9SetAttr attr) => fs.SetAttr(path, attr);
}

/// <summary>Counts the files open of the file system it wraps.</summary>
internal sealed class Counting(IP9FileSystem fs) : Wrapped(fs)
{
    private int _open;
    public int Opened => Volatile.Read(ref _open);

    public override IP9File Open(string path, P9OpenFlags flags)
    {
        var f = base.Open(path, flags);
        Interlocked.Increment(ref _open);
        return new Counted(f, this);
    }

    private sealed class Counted(IP9File f, Counting c) : IP9File
    {
        public int ReadAt(Span<byte> buffer, long offset) => f.ReadAt(buffer, offset);
        public int WriteAt(ReadOnlySpan<byte> data, long offset) => f.WriteAt(data, offset);
        public P9Attr Stat() => f.Stat();
        public void Truncate(ulong size) => f.Truncate(size);
        public void SetAttr(P9SetAttr attr) => f.SetAttr(attr);
        public void Sync() => f.Sync();

        public void Dispose()
        {
            Interlocked.Decrement(ref c._open);
            f.Dispose();
        }
    }
}
