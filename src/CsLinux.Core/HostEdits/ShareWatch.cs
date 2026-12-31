namespace CsLinux;

/// <summary>What <see cref="HostEdits"/> has the guest repeat, by repeat.c's letters.</summary>
internal enum RepeatKind : byte
{
    MakeFile = (byte)'c',
    MakeDirectory = (byte)'d',
    MakeLink = (byte)'s',
    Write = (byte)'w',
    Attributes = (byte)'a',
    Remove = (byte)'u',
    RemoveDirectory = (byte)'r',
    Move = (byte)'v',
}

/// <summary>
/// A change the host made, which a program in the guest makes again for the guest's kernel to see.
/// Its requests reach the file server like any other. Here is what it is answered: the tree as it
/// was, until the request that is the change, and as it is after.
/// </summary>
internal sealed class Repeat(ShareWatch share, RepeatKind kind, string path)
{
    public ShareWatch Share => share;
    public RepeatKind Kind => kind;
    /// <summary>What changed; of a move, where it went.</summary>
    public string Path => path;
    /// <summary>Of a move, where it was.</summary>
    public string? From { get; init; }
    /// <summary>Whether <see cref="From"/> is a name nobody has seen.</summary>
    public bool MadeUp { get; init; }
    /// <summary>What is at <see cref="Path"/> on the host.</summary>
    public P9Attr Now;
    /// <summary>What was there before, or null if nothing.</summary>
    public P9Attr? Before { get; init; }
    public string LinkTarget { get; init; } = "";

    /// <summary>Set by the file server once the request that is the change came: the guest's kernel tells it from then on.</summary>
    public bool Done;

    public P9Attr Stat(string at, IP9FileSystem fs)
    {
        switch (kind)
        {
            case RepeatKind.MakeFile or RepeatKind.MakeDirectory or RepeatKind.MakeLink when at == path && !Done:
                throw P9Errno.ENOENT.Ex();
            case RepeatKind.Remove or RepeatKind.RemoveDirectory:
                if (at == path) return Done ? throw P9Errno.ENOENT.Ex() : Before!.Value;
                try
                {
                    return fs.Stat(at);
                }
                catch (IOException) when (at != path && P9Server.Under(path, at))
                {
                    // The directory is gone with it, and is told after it.
                    return share.LastSeen(at) ?? new P9Attr { Type = P9FileType.Dir, Mode = 0x1ED };
                }
            case RepeatKind.Move:
                if (at == From) return Done ? throw P9Errno.ENOENT.Ex() : Now;
                if (at == path && !Done) return Before ?? throw P9Errno.ENOENT.Ex();
                break;
        }
        return fs.Stat(at);
    }
}

/// <summary>
/// Finds what the host changes in one mounted directory: it watches the directories the guest came
/// by, tells the host's changes from the guest's own, and hands them to <see cref="HostEdits"/>.
/// </summary>
internal sealed class ShareWatch : IDisposable
{
    /// <summary>How long after a first change more are waited for, so that a file written in pieces is one change.</summary>
    private static readonly TimeSpan s_gather = TimeSpan.FromMilliseconds(30);

    /// <summary>
    /// How long the guest's own changes are remembered to know them again when the host tells them:
    /// that is a matter of milliseconds. Swept when there are more than <see cref="KnownKept"/>.
    /// </summary>
    private static readonly TimeSpan s_known = TimeSpan.FromSeconds(10);
    private const int KnownKept = 4096, SeenKept = 1 << 16;

    private readonly IP9FileSystem _fs;
    private readonly HostWatcher _watcher;
    private readonly bool _inOrder;
    private readonly Func<IReadOnlyList<Repeat>, Task> _tell;

    private readonly object _lock = new();
    /// <summary>
    /// Held by the file server while it does what the guest asks and says so here, so that no change of the
    /// guest's is looked at before it is known for one.
    /// </summary>
    public object Gate => _lock;
    /// <summary>What a name held after its last change by the guest, or by the host if that was told. Null: nothing.</summary>
    private readonly Dictionary<string, (P9Attr? Attr, long At)> _known = new(StringComparer.Ordinal);
    private int _sweepAt = KnownKept;
    /// <summary>What the guest was last told of a name: it knows the file by that, also once it is gone.</summary>
    private readonly Dictionary<string, P9Attr> _seen = new(StringComparer.Ordinal);
    /// <summary>The files the guest has open and wrote to: their changes are its own until it closes them.</summary>
    private readonly HashSet<P9Server.Fid> _writing = [];
    private readonly Dictionary<string, (HostChange First, HostChange All)> _pending = new(StringComparer.Ordinal);
    private bool _pumping, _dropped, _stopped;

    /// <param name="inOrder"><see cref="HostWatcher.InOrder"/>, or what a test has instead.</param>
    public ShareWatch(HostDirFs fs, Func<IReadOnlyList<Repeat>, Task> tell, bool? inOrder = null)
    {
        _fs = fs;
        _tell = tell;
        _watcher = OperatingSystem.IsLinux() ? new InotifyWatcher(fs) { Changed = OnChanged, Dropped = OnDropped } : new TreeWatcher(fs.Root) { Changed = OnChanged, Dropped = OnDropped };
        _inOrder = inOrder ?? _watcher.InOrder;
    }

    // --- The guest's side, called by the file server -----------------------------------

    /// <summary>The guest came by a directory.</summary>
    public void Visit(string directory) => _watcher.Watch(directory);

    /// <summary>The guest was told what is at a path.</summary>
    public void Seen(string path, in P9Attr attr)
    {
        lock (_lock)
        {
            if (_seen.Count >= SeenKept && !_seen.ContainsKey(path)) _seen.Clear();
            _seen[path] = attr;
        }
    }

    /// <summary>The guest was told the names in a directory.</summary>
    public void Listed(string directory, List<P9DirEntry> entries)
    {
        lock (_lock)
        {
            foreach (var e in entries)
            {
                if (_seen.Count >= SeenKept) return;
                _seen.TryAdd(P9Server.Join(directory, e.Name), new P9Attr { Type = e.Type, Ino = e.Ino, Dev = e.Dev, Nlink = 1 });
            }
        }
    }

    public P9Attr? LastSeen(string path)
    {
        lock (_lock) return _seen.TryGetValue(path, out var a) ? a : null;
    }

    /// <summary>The guest changed what is at a path: attr is what it is now, null if nothing is left.</summary>
    public void Own(string path, P9Attr? attr)
    {
        lock (_lock) Know(path, attr);
    }

    /// <summary>The guest changed what is at a path, which the host may have changed again since.</summary>
    public void OwnNow(string path)
    {
        lock (_lock) Know(path, StatOrNull(path));
    }

    /// <summary>The guest moved a path.</summary>
    public void OwnMove(string from, string to)
    {
        P9Attr? now = StatOrNull(to);
        lock (_lock)
        {
            if (now is { Type: P9FileType.Dir })
            {
                foreach (var (p, k) in _known.Where(k => k.Value.Attr is not null && k.Key != from && P9Server.Under(k.Key, from)).ToList())
                {
                    Know(p, null);
                    Know(to + p[from.Length..], k.Attr);
                }
            }
            Know(from, null);
            Know(to, now);
        }
    }

    public void OwnWrite(P9Server.Fid file)
    {
        lock (_lock) _writing.Add(file);
    }

    /// <summary>The guest closed a file it wrote to: only now has every host the times it leaves.</summary>
    public void OwnWritten(P9Server.Fid file)
    {
        lock (_lock)
        {
            if (_writing.Remove(file)) Know(file.Path, StatOrNull(file.Path));
        }
    }

    private void Know(string path, P9Attr? attr)
    {
        long now = Environment.TickCount64;
        if (_known.Count >= _sweepAt)
        {
            foreach (var (p, k) in _known)
            {
                if (now - k.At <= s_known.TotalMilliseconds) continue;
                _known.Remove(p);
                // What the guest was told of it before is out of date.
                if (k.Attr is not { } last) _seen.Remove(p);
                else if (_seen.ContainsKey(p)) _seen[p] = last;
            }
            _sweepAt = Math.Max(KnownKept, _known.Count * 2);
        }
        _known[path] = (attr, now);
    }

    private P9Attr? StatOrNull(string path)
    {
        try { return _fs.Stat(path); }
        catch (Exception) { return null; }
    }

    // --- The host's side ---------------------------------------------------------------

    private void OnChanged(string directory, string name, HostChange change)
    {
        if (P9Server.NameErrno(name) != P9Errno.None || name.Contains('\uFFFD')) return; // the guest cannot name it
        string path = P9Server.Join(directory, name);
        lock (_lock)
        {
            if (_stopped) return;
            _pending[path] = _pending.TryGetValue(path, out var p) ? (p.First, p.All | change) : (change, change);
            if (_pumping) return;
            _pumping = true;
        }
        _ = Task.Run(PumpAsync);
    }

    private void OnDropped()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _dropped = true;
            if (_pumping) return;
            _pumping = true;
        }
        _ = Task.Run(PumpAsync);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task PumpAsync()
    {
        while (true)
        {
            await Task.Delay(s_gather).ConfigureAwait(false);
            KeyValuePair<string, (HostChange First, HostChange All)>[] batch;
            bool dropped;
            lock (_lock)
            {
                if (_stopped || (_pending.Count == 0 && !_dropped))
                {
                    _pumping = false;
                    return;
                }
                batch = [.. _pending];
                _pending.Clear();
                dropped = _dropped;
                _dropped = false;
            }
            try
            {
                var changes = Find([.. batch, .. Untold(batch, dropped)]);
                if (changes.Count > 0) await _tell(changes).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // The machine stops, or its guest's end of this is gone: these changes are not told.
            }
        }
    }

    /// <summary>
    /// What changed of the files the guest knows without the host telling it: anywhere if it dropped changes, else
    /// beside a name that came or went on macOS, which now and then tells only one of the names of a move.
    /// <see cref="Find"/> looks again, so a change of the guest's own that comes between does no harm.
    /// </summary>
    internal List<KeyValuePair<string, (HostChange First, HostChange All)>> Untold(IReadOnlyCollection<KeyValuePair<string, (HostChange First, HostChange All)>> batch, bool dropped)
    {
        var untold = new List<KeyValuePair<string, (HostChange First, HostChange All)>>();
        if (_inOrder && !dropped) return untold;
        var directories = batch.Where(b => (b.Value.All & (HostChange.Appeared | HostChange.Vanished)) != 0).Select(b => P9Server.Parent(b.Key)).ToHashSet(StringComparer.Ordinal);
        if (directories.Count == 0 && !dropped) return untold;
        var told = batch.Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        var names = new List<(string Path, P9Attr? Before)>();
        lock (_lock)
        {
            bool IsAsked(string path) => path != "/" && (dropped || directories.Contains(P9Server.Parent(path))) && !told.Contains(path);
            foreach (var (path, k) in _known)
            {
                if (IsAsked(path)) names.Add((path, k.Attr));
            }
            foreach (var (path, seen) in _seen)
            {
                if (IsAsked(path) && !_known.ContainsKey(path)) names.Add((path, seen));
            }
        }
        foreach (var (path, before) in names)
        {
            var change = HostChange.None;
            P9Attr? now = StatOrNull(path);
            if (before is not { } b)
            {
                if (now is not null) change = HostChange.Appeared;
            }
            else if (now is not { } n) change = HostChange.Vanished;
            else if (SameFile(b, n) == false) change = HostChange.Appeared;
            else if (b.MTime != default) // a name of a listing says no more than which file it is
            {
                if (b.Type == P9FileType.File && (b.Size != n.Size || b.MTime != n.MTime)) change |= HostChange.Content;
                if (b.Mode != n.Mode) change |= HostChange.Attributes;
            }
            if (change != HostChange.None) untold.Add(new(path, (change, change)));
        }
        return untold;
    }

    /// <summary>What the host changed, of what it told: in the order to repeat it.</summary>
    internal List<Repeat> Find(IEnumerable<KeyValuePair<string, (HostChange First, HostChange All)>> batch)
    {
        var made = new List<(string Path, P9Attr Now, P9Attr? Before, bool Replaced)>();
        var removed = new List<(string Path, P9Attr Before)>();
        var result = new List<Repeat>();
        foreach (var (path, (first, all)) in batch)
        {
            lock (_lock)
            {
                P9Attr? now = StatOrNull(path);
                bool isKnown = _known.TryGetValue(path, out var k);
                P9Attr? before = isKnown ? k.Attr : _seen.TryGetValue(path, out var seen) ? seen : null;
                if (now is { } w && _writing.Any(f => f.Path == path && Same(w, f.File))) continue;
                // Unknown to the guest: what the host said first tells whether something was there.
                // Where that says nothing, a file the guest was told of was there, and any other that was made of late is new to it.
                bool existed = isKnown ? k.Attr is not null
                    : !_inOrder ? before is not null || (all & HostChange.Appeared) == 0
                    : (first & HostChange.Appeared) == 0 || (before is { } b && now is { } n && SameFile(b, n) == false);
                Know(path, now);
                if (now is not { } a)
                {
                    if (!existed) continue; // came and went
                    removed.Add((path, before ?? new P9Attr { Type = (all & HostChange.Directory) != 0 ? P9FileType.Dir : P9FileType.File, Mode = 0x1A4, Nlink = 1 }));
                    continue;
                }
                if (!existed)
                {
                    made.Add((path, a, null, false));
                    continue;
                }
                bool again = (all & HostChange.Appeared) != 0; // something was put there
                if (!(before is { } old ? SameFile(old, a) ?? (!again || !_inOrder) : !again))
                {
                    if (before is { } o && (o.Type == P9FileType.Dir || a.Type == P9FileType.Dir))
                    {
                        // Nothing takes a directory's place by a move.
                        removed.Add((path, o));
                        made.Add((path, a, null, false));
                    }
                    else made.Add((path, a, before, true));
                    continue;
                }
                bool content = !isKnown || before is not { } c || c.Size != a.Size || c.MTime != a.MTime;
                bool attributes = !isKnown || before is not { } d || d.Mode != a.Mode || (content && a.Type != P9FileType.Dir); // a directory's time is of what is in it
                if (a.Type == P9FileType.File && (all & HostChange.Content) != 0 && content)
                    result.Add(new Repeat(this, RepeatKind.Write, path) { Now = a });
                else if (a.Type != P9FileType.Symlink && (all & HostChange.Attributes) != 0 && attributes
                    && (a.Type != P9FileType.Dir || (all & HostChange.Content) == 0))
                    result.Add(new Repeat(this, RepeatKind.Attributes, path) { Now = a });
            }
        }

        // New directories first, the outer ones before what is in them, then what moved, then new files;
        // what is removed last, the inner before the outer.
        var ordered = new List<Repeat>();
        var moves = new List<Repeat>();
        var files = new List<Repeat>();
        foreach (var (path, now, before, replaced) in made.OrderBy(m => Depth(m.Path)))
        {
            int from = now.Id.IsKnown ? removed.FindIndex(r => r.Path != path && r.Before.Id == now.Id) : -1;
            if (from >= 0)
            {
                moves.Add(new Repeat(this, RepeatKind.Move, path) { From = removed[from].Path, Now = now, Before = before });
                removed.RemoveAt(from);
            }
            else if (replaced)
                // An editor that saves a file writes another and moves it there. What it was called for that moment is not known any more.
                moves.Add(new Repeat(this, RepeatKind.Move, path) { From = P9Server.Join(P9Server.Parent(path), $".host-{Interlocked.Increment(ref s_moves):x}"), MadeUp = true, Now = now, Before = before });
            else (now.Type == P9FileType.Dir ? ordered : files).Add(Make(path, now));
        }
        var gone = removed.OrderByDescending(r => Depth(r.Path)).ToList();
        foreach (var (path, before) in gone)
        {
            bool dir = before.Type == P9FileType.Dir;
            if (dir) _watcher.Forget(path);
            var r = new Repeat(this, dir ? RepeatKind.RemoveDirectory : RepeatKind.Remove, path) { Before = before };
            // Something else is there already: it is made after this is gone.
            if (made.Any(m => m.Path == path)) ordered.Insert(0, r);
            else result.Add(r);
        }
        return [.. ordered, .. moves, .. files, .. result];
    }

    private static int s_moves;

    internal Repeat Make(string path, in P9Attr now)
    {
        string target = "";
        if (now.Type == P9FileType.Symlink)
        {
            try { target = _fs.Readlink(path); }
            catch (IOException) { target = "?"; } // gone again, which is told next
        }
        return new Repeat(this, now.Type switch { P9FileType.Dir => RepeatKind.MakeDirectory, P9FileType.Symlink => RepeatKind.MakeLink, _ => RepeatKind.MakeFile }, path) { Now = now, LinkTarget = target };
    }

    /// <summary>The last byte of a file of a size, or null if it cannot be read.</summary>
    internal byte? LastByte(string path, ulong size)
    {
        if (size is 0 or > long.MaxValue) return null;
        try
        {
            using var f = _fs.Open(path, new P9OpenFlags(Read: true, Write: false, Truncate: false, Append: false));
            Span<byte> b = stackalloc byte[1];
            return f.ReadAt(b, (long)size - 1) == 1 ? b[0] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What is at the path of a removal that the guest did not take: null if it is still gone.</summary>
    internal bool IsGone(string path) => StatOrNull(path) is null;

    private static int Depth(string path) => path.AsSpan().Count('/');

    /// <summary>Whether an open file is the one looked up. One that is being closed is taken for it: what it is then is known next.</summary>
    private static bool Same(in P9Attr a, IP9File? file)
    {
        try { return file is null || SameFile(a, file.Stat()) != false; }
        catch (IOException) { return false; }
    }

    /// <summary>Whether two looks at a name found the same file; null if the host does not tell files apart.</summary>
    private static bool? SameFile(in P9Attr a, in P9Attr b)
    {
        if (a.Type != b.Type) return false;
        if (a.Id.IsKnown && b.Id.IsKnown) return a.Id == b.Id;
        return a.Ino == 0 || b.Ino == 0 ? null : a.Ino == b.Ino && a.Dev == b.Dev;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _stopped = true;
            _pending.Clear();
        }
        _watcher.Dispose();
    }
}
