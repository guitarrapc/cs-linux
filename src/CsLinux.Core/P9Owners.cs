using System.Runtime.InteropServices;

namespace CsLinux;

/// <summary>
/// Which guest user owns the files of the host directories: who made a file, or whom chown gave it
/// to. It is kept for the machine's run and never written to the host, whose ids mean other users.
/// </summary>
/// <remarks>
/// A file is known by its <see cref="P9FileId"/>, which a rename keeps and which every name and
/// every mount of it shares. An id is of one file only, so a file the host makes later does not take
/// over the owner of a removed one whose inode number it got.
///
/// An owner is kept as long as its file can be asked for: while it has a name, or is open. Of the
/// files that have neither, the last <see cref="RemovedKept"/> stay, since the host may have moved
/// another file to the name the guest removed: one of them that is met again was not gone. A file
/// the host removes is not noticed, and its owner stays.
/// </remarks>
internal sealed class P9Owners(int capacity = P9Owners.DefaultCapacity)
{
    /// <summary>The most files with an owner other than the default (about 64 bytes each).</summary>
    internal const int DefaultCapacity = 1 << 20;

    /// <summary>How many removed files stay known.</summary>
    internal const int RemovedKept = 1024;

    private static readonly (uint, uint) s_default = (P9Server.DefaultOwner, P9Server.DefaultOwner);

    /// <summary>The owner of a file, and whether the file is gone: without a name and not open.</summary>
    private readonly record struct Entry(uint Uid, uint Gid, bool Gone);

    private sealed class OpenFile
    {
        public int Count;
        /// <summary>Whether the last name of the file is gone.</summary>
        public bool Nameless;
    }

    private readonly object _lock = new();
    private readonly Dictionary<P9FileId, Entry> _owners = [];
    private readonly Dictionary<P9FileId, OpenFile> _open = [];
    /// <summary>The gone files, the oldest first; a file met again since is still in it, and its entry says so.</summary>
    private readonly Queue<P9FileId> _gone = new();

    internal int Count
    {
        get { lock (_lock) return _owners.Count; }
    }

    /// <summary>Whether a removal has anything to forget now or later.</summary>
    public bool MindsRemovals
    {
        get { lock (_lock) return _owners.Count > 0 || _open.Count > 0; }
    }

    /// <summary>The owner of a file, reached by a name of it or by an open handle.</summary>
    public (uint Uid, uint Gid) Of(in P9FileId id, bool byName)
    {
        if (!id.IsKnown) return s_default;
        lock (_lock)
        {
            if (byName) HasName(id);
            return _owners.TryGetValue(id, out var owner) ? (owner.Uid, owner.Gid) : s_default;
        }
    }

    /// <summary>
    /// Gives a file to a user, a group or both; null leaves the one it has. False if there is no room
    /// to remember it. A file the host cannot tell from others keeps the default owner.
    /// </summary>
    public bool Set(in P9FileId id, uint? uid, uint? gid)
    {
        if (!id.IsKnown) return true;
        lock (_lock)
        {
            var next = After(id, uid, gid);
            if (!Room(id, next)) return false;
            if ((next.Uid, next.Gid) == s_default) _owners.Remove(id);
            else _owners[id] = next;
            return true;
        }
    }

    /// <summary>Whether <see cref="Set"/> would remember this owner.</summary>
    public bool HasRoom(in P9FileId id, uint? uid, uint? gid)
    {
        if (!id.IsKnown) return true;
        lock (_lock) return Room(id, After(id, uid, gid));
    }

    /// <summary>Told of a file opened by a name of it: its owner is kept until <see cref="Closed"/>.</summary>
    public void Opened(in P9FileId id)
    {
        if (!id.IsKnown) return;
        lock (_lock)
        {
            ref var open = ref CollectionsMarshal.GetValueRefOrAddDefault(_open, id, out _);
            open ??= new OpenFile();
            open.Count++;
            HasName(id);
        }
    }

    /// <summary>Told of the end of one <see cref="Opened"/>.</summary>
    public void Closed(in P9FileId id)
    {
        lock (_lock)
        {
            if (!_open.TryGetValue(id, out var open) || --open.Count > 0) return;
            _open.Remove(id);
            if (open.Nameless) Gone(id);
        }
    }

    /// <summary>Told of a file whose last name is gone.</summary>
    public void Removed(in P9FileId id)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(id, out var open)) open.Nameless = true;
            else Gone(id);
        }
    }

    private Entry After(in P9FileId id, uint? uid, uint? gid)
    {
        if (!_owners.TryGetValue(id, out var owner)) owner = new(P9Server.DefaultOwner, P9Server.DefaultOwner, false);
        return new(uid ?? owner.Uid, gid ?? owner.Gid, false);
    }

    private bool Room(in P9FileId id, Entry next)
    {
        if ((next.Uid, next.Gid) == s_default || _owners.ContainsKey(id)) return true;
        while (_owners.Count >= capacity && _gone.Count > 0) ForgetOldest();
        return _owners.Count < capacity;
    }

    private void HasName(in P9FileId id)
    {
        if (_owners.TryGetValue(id, out var owner) && owner.Gone) _owners[id] = owner with { Gone = false };
        if (_open.TryGetValue(id, out var open)) open.Nameless = false;
    }

    private void Gone(in P9FileId id)
    {
        if (!_owners.TryGetValue(id, out var owner) || owner.Gone) return;
        _owners[id] = owner with { Gone = true };
        _gone.Enqueue(id);
        if (_gone.Count > RemovedKept) ForgetOldest();
    }

    private void ForgetOldest()
    {
        var id = _gone.Dequeue();
        if (_owners.TryGetValue(id, out var owner) && owner.Gone) _owners.Remove(id);
    }
}
