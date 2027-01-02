using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace CsLinux;

/// <summary>What the host said of a name in a shared directory. Only a hint: what is there now is looked up.</summary>
[Flags]
internal enum HostChange
{
    None = 0,
    /// <summary>The name is new here, made or moved in.</summary>
    Appeared = 1,
    /// <summary>The name is gone, removed or moved away.</summary>
    Vanished = 2,
    /// <summary>The content changed.</summary>
    Content = 4,
    /// <summary>The mode or a time changed.</summary>
    Attributes = 8,
    /// <summary>It is (or was) a directory.</summary>
    Directory = 16,
}

/// <summary>Watches directories of a share for changes, whoever makes them. Paths are the share's ("/", "/a/b").</summary>
internal abstract class HostWatcher : IDisposable
{
    /// <summary>Tells of a change of a name in a directory; called on a thread of the watcher's.</summary>
    public required Action<string, string, HostChange> Changed { get; init; }

    /// <summary>Tells that the host dropped changes: there were too many at once.</summary>
    public required Action Dropped { get; init; }

    /// <summary>
    /// Whether changes are told in the order they came, each for itself. macOS gives one set of flags for all that
    /// happened to a file of late: a file made a while ago is told as made with each change, and as changed first.
    /// </summary>
    public virtual bool InOrder => true;

    /// <summary>Has the changes of a directory told from now on. Cheap for a directory that is watched already.</summary>
    public abstract void Watch(string directory);

    /// <summary>Forgets a directory that is gone, and what was below it.</summary>
    public abstract void Forget(string directory);

    public abstract void Dispose();
}

/// <summary>
/// Linux: one inotify instance per share, with one watch per directory. Linux has no watch of a
/// whole tree, and a tree can be large, so only directories the guest came by are watched.
/// </summary>
internal sealed unsafe class InotifyWatcher(HostDirFs fs) : HostWatcher
{
    /// <summary>The most directories watched at once; the one the guest came by longest ago makes room. A user of the host has a limit too, which all programs share.</summary>
    internal const int DefaultCapacity = 32768;
    internal int Capacity { get; init; } = DefaultCapacity;

    private const uint IN_MODIFY = 0x2, IN_ATTRIB = 0x4, IN_MOVED_FROM = 0x40, IN_MOVED_TO = 0x80, IN_CREATE = 0x100, IN_DELETE = 0x200,
        IN_Q_OVERFLOW = 0x4000, IN_IGNORED = 0x8000, IN_ONLYDIR = 0x1000000, IN_EXCL_UNLINK = 0x4000000, IN_ISDIR = 0x40000000;
    private const int IN_CLOEXEC = 0x80000, EFD_CLOEXEC = 0x80000, ENOSPC = 28, EINTR = 4;
    private const short POLLIN = 1;

    private sealed class Watched(int wd, string path)
    {
        public readonly int Wd = wd;
        public string Path = path;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Watched>> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<int, LinkedListNode<Watched>> _byWd = [];
    /// <summary>The watched directories, the one the guest came by last at the end.</summary>
    private readonly LinkedList<Watched> _order = new();
    /// <summary>The inotify instance, and an eventfd that ends the reader's wait. The reader closes them, once it runs.</summary>
    private int _fd = -1, _end = -1;
    private bool _reading, _stopped;
    /// <summary>In place of inotify_add_watch's result, for the tests.</summary>
    internal Func<int, int>? Added { get; init; }
    /// <summary>Whether the descriptors are closed and no thread reads them.</summary>
    internal bool IsIdle
    {
        get { lock (_lock) return !_reading && _fd < 0; }
    }

    internal int Count
    {
        get { lock (_lock) return _order.Count; }
    }

    public override void Watch(string directory)
    {
        lock (_lock)
        {
            if (_stopped) return;
            if (_byPath.TryGetValue(directory, out var known))
            {
                if (known.Next is not null)
                {
                    _order.Remove(known);
                    _order.AddLast(known);
                }
                return;
            }
            if (_fd < 0)
            {
                _fd = inotify_init1(IN_CLOEXEC);
                _end = _fd < 0 ? -1 : eventfd(0, EFD_CLOEXEC);
                if (_end < 0)
                {
                    Close();
                    _stopped = true; // the host's user has no instance left: the guest is told nothing
                    return;
                }
            }
            while (_order.Count >= Capacity) Drop(_order.First!);
            int wd = Add(directory);
            if (wd == -ENOSPC && _order.Count > 16)
            {
                // The host's limit for the user: other programs may want some too.
                for (int i = _order.Count / 8; i > 0; i--) Drop(_order.First!);
                wd = Add(directory);
            }
            if (wd < 0)
            {
                if (!_reading) Close(); // nothing to read, and the next directory tries again
                return;
            }
            if (!_reading)
            {
                _reading = true;
                new Thread(Read) { IsBackground = true, Name = "host edits" }.Start();
            }
            // The directory can be known by another path, which a move changed.
            if (_byWd.TryGetValue(wd, out var other)) Remove(other);
            var node = _order.AddLast(new Watched(wd, directory));
            _byWd[wd] = node;
            _byPath[directory] = node;
        }
    }

    /// <summary>Closes the descriptors, which no thread reads (any more).</summary>
    private void Close()
    {
        if (_fd >= 0) close(_fd);
        if (_end >= 0) close(_end);
        _fd = _end = -1;
    }

    /// <summary>Adds the watch by a descriptor walked from the share's root, so that no link leads elsewhere.</summary>
    private int Add(string directory)
    {
        int dir;
        try { dir = fs.OpenDirectoryFd(directory); }
        catch (IOException) { return -1; }
        try
        {
            fixed (byte* p = Encoding.ASCII.GetBytes($"/proc/self/fd/{dir}\0"))
            {
                int wd = inotify_add_watch(_fd, p, IN_MODIFY | IN_ATTRIB | IN_MOVED_FROM | IN_MOVED_TO | IN_CREATE | IN_DELETE | IN_ONLYDIR | IN_EXCL_UNLINK);
                if (wd < 0) wd = -Marshal.GetLastPInvokeError();
                return Added?.Invoke(wd) ?? wd;
            }
        }
        finally { close(dir); }
    }

    private void Remove(LinkedListNode<Watched> node)
    {
        _order.Remove(node);
        _byWd.Remove(node.Value.Wd);
        if (_byPath.TryGetValue(node.Value.Path, out var n) && n == node) _byPath.Remove(node.Value.Path);
    }

    private void Drop(LinkedListNode<Watched> node)
    {
        Remove(node);
        inotify_rm_watch(_fd, node.Value.Wd);
    }

    private List<LinkedListNode<Watched>> Below(string directory)
    {
        var list = new List<LinkedListNode<Watched>>();
        for (var n = _order.First; n is not null; n = n.Next)
        {
            if (P9Server.Under(n.Value.Path, directory)) list.Add(n);
        }
        return list;
    }

    public override void Forget(string directory)
    {
        lock (_lock)
        {
            if (_stopped || _fd < 0) return;
            foreach (var n in Below(directory)) Drop(n);
        }
    }

    private void Moved(string from, string to)
    {
        lock (_lock)
        {
            foreach (var n in Below(to)) Remove(n); // what the move replaced
            foreach (var n in Below(from))
            {
                _byPath.Remove(n.Value.Path);
                n.Value.Path = to + n.Value.Path[from.Length..];
                _byPath[n.Value.Path] = n;
            }
        }
    }

    private void Read()
    {
        try
        {
            ReadAll(_fd, _end);
        }
        finally
        {
            lock (_lock)
            {
                _stopped = true;
                _reading = false;
                Close();
            }
        }
    }

    private void ReadAll(int fd, int end)
    {
        var buf = new byte[65536];
        (uint Cookie, string Path) moving = default;
        var wait = stackalloc PollFd[2];
        while (true)
        {
            wait[0] = new() { Fd = fd, Events = POLLIN };
            wait[1] = new() { Fd = end, Events = POLLIN };
            if (poll(wait, 2, -1) < 0)
            {
                if (Marshal.GetLastPInvokeError() == EINTR) continue;
                return;
            }
            if (wait[1].Revents != 0) return;
            nint n;
            fixed (byte* p = buf) n = read(fd, p, (nuint)buf.Length);
            if (n < 0 && Marshal.GetLastPInvokeError() == EINTR) continue;
            if (n <= 0) return;
            for (int at = 0; at < n;)
            {
                int wd = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(at));
                uint mask = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(at + 4)), cookie = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(at + 8));
                int len = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(at + 12));
                var raw = buf.AsSpan(at + 16, len);
                at += 16 + len;
                if ((mask & IN_Q_OVERFLOW) != 0)
                {
                    Dropped();
                    continue;
                }
                string dir;
                lock (_lock)
                {
                    if (!_byWd.TryGetValue(wd, out var node)) continue;
                    if ((mask & IN_IGNORED) != 0)
                    {
                        Remove(node);
                        continue;
                    }
                    dir = node.Value.Path;
                }
                int zero = raw.IndexOf((byte)0);
                string name = Encoding.UTF8.GetString(zero < 0 ? raw : raw[..zero]);
                if (name.Length == 0) continue; // of the directory itself: its parent's watch tells it
                bool isDir = (mask & IN_ISDIR) != 0;
                if (isDir && (mask & IN_MOVED_FROM) != 0) moving = (cookie, P9Server.Join(dir, name));
                if (isDir && (mask & IN_MOVED_TO) != 0 && moving.Path is not null && moving.Cookie == cookie) Moved(moving.Path, P9Server.Join(dir, name));
                var change = isDir ? HostChange.Directory : HostChange.None;
                if ((mask & (IN_CREATE | IN_MOVED_TO)) != 0) change |= HostChange.Appeared;
                if ((mask & (IN_DELETE | IN_MOVED_FROM)) != 0) change |= HostChange.Vanished;
                if ((mask & IN_MODIFY) != 0) change |= HostChange.Content;
                if ((mask & IN_ATTRIB) != 0) change |= HostChange.Attributes;
                Changed(dir, name, change);
            }
        }
    }

    public override void Dispose()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            if (!_reading)
            {
                Close();
                return;
            }
            ulong one = 1;
            write(_end, &one, sizeof(ulong)); // the reader ends, and closes the descriptors
        }
    }

    private struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    [DllImport("libc", SetLastError = true)] private static extern int inotify_init1(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int inotify_add_watch(int fd, byte* path, uint mask);
    [DllImport("libc", SetLastError = true)] private static extern int inotify_rm_watch(int fd, int wd);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, void* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint initial, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll(PollFd* fds, nuint count, int timeout);
}

/// <summary>macOS and Windows: the host watches the whole tree, and what is told of directories the guest has not come by is dropped.</summary>
internal sealed class TreeWatcher : HostWatcher
{
    private readonly HostDirFs _fs;
    /// <summary>The directories the guest came by, and which they are on the host.</summary>
    private readonly Dictionary<string, P9FileId> _known = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private bool _stopped;

    public TreeWatcher(HostDirFs fs) => _fs = fs;

    public override bool InOrder => !OperatingSystem.IsMacOS();

    public override void Watch(string directory)
    {
        lock (_known)
        {
            if (_stopped || _known.ContainsKey(directory)) return;
        }
        var id = IdOf(directory);
        lock (_known)
        {
            if (_stopped || !_known.TryAdd(directory, id) || _watcher is not null) return;
            try
            {
                _watcher = new FileSystemWatcher(_fs.Root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                };
                _watcher.Created += (_, e) =>
                {
                    FindMoved(PathOf(e.Name));
                    Tell(e.Name, HostChange.Appeared);
                };
                _watcher.Deleted += (_, e) => Tell(e.Name, HostChange.Vanished);
                _watcher.Changed += (_, e) => Tell(e.Name, HostChange.Content | HostChange.Attributes);
                _watcher.Renamed += (_, e) =>
                {
                    if (PathOf(e.OldName) is { } from && PathOf(e.Name) is { } to) Moved(from, to);
                    else FindMoved(PathOf(e.Name));
                    Tell(e.OldName, HostChange.Vanished);
                    Tell(e.Name, HostChange.Appeared);
                };
                _watcher.Error += (_, _) => Dropped();
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _watcher?.Dispose();
                _stopped = true; // a file system without watches: the guest is told nothing
            }
        }
    }

    private static string? PathOf(string? relative)
        => string.IsNullOrEmpty(relative) ? null : "/" + (OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative);

    private P9FileId IdOf(string directory)
    {
        try { return _fs.Stat(directory) is { Type: P9FileType.Dir } a ? a.Id : default; }
        catch (IOException) { return default; }
    }

    /// <summary>
    /// The host tells a move from one directory to another as a removal and a new name (Windows always does, macOS
    /// mostly): a new name can be a directory that is known by another.
    /// </summary>
    private void FindMoved(string? path)
    {
        if (path is null) return;
        var id = IdOf(path);
        if (!id.IsKnown) return;
        string? from = null;
        lock (_known)
        {
            foreach (var (p, known) in _known)
            {
                if (known == id && p != path) from = p;
            }
        }
        // By two names it is one that the host's links or a second mount give it: it did not move.
        if (from is not null && IdOf(from) != id) Moved(from, path);
    }

    /// <summary>A directory moved, and what the guest came by below it: that goes on being watched.</summary>
    private void Moved(string from, string to)
    {
        lock (_known)
        {
            var moved = _known.Where(k => P9Server.Under(k.Key, from)).ToList();
            if (moved.Count == 0) return;
            foreach (var p in _known.Keys.Where(p => P9Server.Under(p, to) && !P9Server.Under(p, from)).ToList()) _known.Remove(p); // what the move replaced
            foreach (var (p, _) in moved) _known.Remove(p);
            foreach (var (p, id) in moved) _known[to + p[from.Length..]] = id;
        }
    }

    private void Tell(string? relative, HostChange change)
    {
        if (PathOf(relative) is not { } path) return;
        string dir = P9Server.Parent(path);
        lock (_known)
        {
            if (_stopped || !_known.ContainsKey(dir)) return;
        }
        Changed(dir, path[(path.LastIndexOf('/') + 1)..], change);
    }

    public override void Forget(string directory)
    {
        lock (_known)
        {
            foreach (var p in _known.Keys.Where(p => P9Server.Under(p, directory)).ToList()) _known.Remove(p);
        }
    }

    public override void Dispose()
    {
        FileSystemWatcher? w;
        lock (_known)
        {
            _stopped = true;
            w = _watcher;
        }
        w?.Dispose();
    }
}
