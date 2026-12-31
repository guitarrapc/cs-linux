namespace CsLinux;

/// <summary>
/// Which guest user owns the files of the host directories: who made a file, or whom chown gave it
/// to. It is kept for the machine's run and never written to the host, whose ids mean other users.
/// </summary>
/// <remarks>
/// A file is known by its <see cref="P9FileId"/>, which a rename keeps and which every name and
/// every mount of it shares. The time of its creation is part of that, so a file the host makes
/// later does not take over the owner of a removed one whose inode number it got.
/// </remarks>
internal sealed class P9Owners(int capacity = P9Owners.DefaultCapacity)
{
    /// <summary>The most files with an owner other than the default. Files beyond it keep the default owner.</summary>
    internal const int DefaultCapacity = 1 << 18;

    /// <summary>How many removed files stay known, for a program that still has one open.</summary>
    internal const int RemovedKept = 1024;

    private readonly object _lock = new();
    private readonly Dictionary<P9FileId, (uint Uid, uint Gid)> _owners = [];
    private readonly Queue<P9FileId> _removed = new();

    internal int Count
    {
        get { lock (_lock) return _owners.Count; }
    }

    public (uint Uid, uint Gid) Of(in P9FileId id)
    {
        if (id.IsKnown)
        {
            lock (_lock)
            {
                if (_owners.TryGetValue(id, out var owner)) return owner;
            }
        }
        return (P9Server.DefaultOwner, P9Server.DefaultOwner);
    }

    /// <summary>Gives a file to a user, a group or both; null leaves the one it has.</summary>
    public void Set(in P9FileId id, uint? uid, uint? gid)
    {
        if (!id.IsKnown) return;
        lock (_lock)
        {
            bool known = _owners.TryGetValue(id, out var owner);
            if (!known) owner = (P9Server.DefaultOwner, P9Server.DefaultOwner);
            owner = (uid ?? owner.Uid, gid ?? owner.Gid);
            if (owner == (P9Server.DefaultOwner, P9Server.DefaultOwner)) _owners.Remove(id);
            else if (known || _owners.Count < capacity) _owners[id] = owner;
        }
    }

    /// <summary>Told of a file whose last name is gone.</summary>
    public void Removed(in P9FileId id)
    {
        lock (_lock)
        {
            if (!_owners.ContainsKey(id)) return;
            _removed.Enqueue(id);
            if (_removed.Count > RemovedKept) _owners.Remove(_removed.Dequeue());
        }
    }
}
