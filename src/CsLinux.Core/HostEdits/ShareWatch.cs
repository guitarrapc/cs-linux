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
    /// <summary>
    /// What a name held after its last change by the guest, or by the host if that was told. Null: nothing. Host: what the
    /// host changed before the guest's last change and was not told yet.
    /// </summary>
    private readonly Dictionary<string, (P9Attr? Attr, long At, HostChange Host)> _known = new(StringComparer.Ordinal);
    private int _sweepAt = KnownKept;
    /// <summary>What the guest was last told of a name: it knows the file by that, also once it is gone.</summary>
    private readonly Dictionary<string, P9Attr> _seen = new(StringComparer.Ordinal);
    /// <summary>The files the guest has open and wrote to, by what they are, or by their path where the host does not tell files apart.</summary>
    private readonly Dictionary<(P9FileId, string), Writing> _writing = [];
    private readonly Dictionary<string, (HostChange First, HostChange All)> _pending = new(StringComparer.Ordinal);
    /// <summary>Names told as changed that wait once for the word that they are new, where changes are not told in order.</summary>
    private readonly HashSet<string> _waited = new(StringComparer.Ordinal);
    private bool _pumping, _dropped, _stopped;

    /// <summary>
    /// A file the guest has open and wrote to. The host may write to it as well, so it is looked at before and after
    /// each write of the guest's: what differs from how the guest left it is the host's doing. Only a change the host makes
    /// while a write of the guest's is being done, and that leaves the size the write would, is taken for the guest's.
    /// </summary>
    internal sealed class Writing
    {
        /// <summary>The file as the guest left it, or as it was when the host's last change was told.</summary>
        public P9Attr Left;
        /// <summary>What the host changed since, and was not told yet.</summary>
        public HostChange Host;
        /// <summary>A write of the guest's is being done: whose a change is shows after it.</summary>
        public bool Busy;
        public readonly List<P9Server.Fid> Fids = [];
        public required (P9FileId, string) Key { get; init; }

        /// <summary>Takes note of how the file is now, before the guest changes it.</summary>
        public void Look(P9Attr? now)
        {
            if (now is not { } n) return;
            Host |= Changed(Left, n);
            Left = n;
        }
    }

    /// <param name="inOrder"><see cref="HostWatcher.InOrder"/>, or what a test has instead.</param>
    public ShareWatch(HostDirFs fs, Func<IReadOnlyList<Repeat>, Task> tell, bool? inOrder = null)
    {
        _fs = fs;
        _tell = tell;
        _watcher = OperatingSystem.IsLinux() ? new InotifyWatcher(fs) { Changed = OnChanged, Dropped = OnDropped } : new TreeWatcher(fs) { Changed = OnChanged, Dropped = OnDropped };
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

    /// <summary>
    /// The guest is about to change what is at a path, or to move it: what the host changed there before is kept,
    /// to be told all the same.
    /// </summary>
    public void Before(string path)
    {
        P9Attr? now = StatOrNull(path);
        if (now is not { } n) return;
        lock (_lock)
        {
            if (_writing.TryGetValue(Key(path, n.Id), out var w)) w.Look(now);
            else if (Untold(path, n) is var host and not HostChange.None) Know(path, now, host);
        }
    }

    /// <summary>The guest changed what is at a path, which the host may have changed again since.</summary>
    /// <param name="id">The file it changed, if that was by an open file: what else has the name by now is the host's doing, and still to be told.</param>
    public void OwnNow(string path, in P9FileId id = default)
    {
        var now = StatOrNull(path);
        if (id.IsKnown && now?.Id != id) return;
        lock (_lock)
        {
            if (now is { } n && _writing.TryGetValue(Key(path, n.Id), out var w)) w.Left = n;
            Know(path, now, HostOf(path, now));
        }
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
                    Know(to + p[from.Length..], k.Attr, k.Host);
                }
            }
            var host = HostOf(from, now);
            Know(from, null);
            Know(to, now, host);
        }
    }

    /// <summary>The guest is about to write to an open file, or to truncate it. <see cref="Wrote"/> follows.</summary>
    public void Writes(P9Server.Fid f)
    {
        lock (_lock)
        {
            P9Attr? now = StatOrNull(f.File);
            if (f.Writing is null)
            {
                var w = WritingOf(f, out bool made);
                if (made && now is { } n)
                {
                    w.Left = n;
                    w.Host = Untold(f.Path, n);
                }
            }
            f.Writing!.Look(now);
            f.Writing.Busy = true;
        }
    }

    /// <summary>The guest wrote to an open file.</summary>
    /// <param name="end">Where the write ended, which is the file's size then, unless it was larger. Null if the write failed.</param>
    /// <param name="size">The size a truncation gave it.</param>
    public void Wrote(P9Server.Fid f, ulong? end, ulong? size = null)
    {
        lock (_lock)
        {
            var w = f.Writing!;
            w.Busy = false;
            if (StatOrNull(f.File) is not { } now) return;
            if (end is { } e) size = Math.Max(w.Left.Size, e);
            if (size is { } s && s != now.Size) w.Host |= HostChange.Content;
            w.Left = now;
            if (_known.TryGetValue(f.Path, out var k) && k.Attr is { } a && SameFile(a, now) != false) Know(f.Path, now, k.Host);
        }
    }

    /// <summary>The guest opened a file and truncated it by that: what the host wrote before is gone.</summary>
    public void Truncated(P9Server.Fid f, in P9Attr now)
    {
        lock (_lock)
        {
            var w = WritingOf(f, out _);
            w.Left = now;
            w.Host &= ~HostChange.Content;
        }
    }

    /// <summary>The guest closes a file it wrote to, which changes its times on some hosts. <see cref="Closed"/> follows.</summary>
    public void Closing(P9Server.Fid f, IP9File file)
    {
        lock (_lock)
        {
            f.Writing!.Look(StatOrNull(file));
            f.Writing.Busy = true;
        }
    }

    public void Closed(P9Server.Fid f)
    {
        lock (_lock)
        {
            var w = f.Writing!;
            f.Writing = null;
            w.Busy = false;
            w.Fids.Remove(f);
            if (w.Fids.Count == 0) _writing.Remove(w.Key);
            if (StatOrNull(f.Path) is not { } now || (f.FileId.IsKnown && now.Id != f.FileId)) return;
            if (!OperatingSystem.IsWindows() || now.Size != w.Left.Size) w.Host |= Changed(w.Left, now);
            w.Left = now;
            // If it is still open by another fid, both know of what the host did, and the first to be asked tells it.
            Know(f.Path, now, w.Fids.Count == 0 ? w.Host : HostChange.None);
        }
    }

    private static (P9FileId, string) Key(string path, in P9FileId id) => id.IsKnown ? (id, "") : (default, path);

    private Writing WritingOf(P9Server.Fid f, out bool made)
    {
        made = false;
        if (f.Writing is { } known) return known;
        var key = Key(f.Path, f.FileId);
        if (!_writing.TryGetValue(key, out var w))
        {
            made = true;
            _writing[key] = w = new Writing { Key = key };
        }
        w.Fids.Add(f);
        return f.Writing = w;
    }

    /// <summary>What differs between two looks at one file. A directory's time and size are of what is in it.</summary>
    private static HostChange Changed(in P9Attr a, in P9Attr b)
        => (b.Type == P9FileType.File && (a.Size != b.Size || a.MTime != b.MTime) ? HostChange.Content : HostChange.None)
            | (a.Mode != b.Mode ? HostChange.Attributes : HostChange.None);

    /// <summary>What the host changed of a file, and was not told yet, by what the guest knows of it.</summary>
    private HostChange Untold(string path, in P9Attr now)
    {
        bool isKnown = _known.TryGetValue(path, out var k);
        P9Attr? last = isKnown ? k.Attr : _seen.TryGetValue(path, out var seen) ? seen : null;
        if (last is { } l && l.MTime != default) // a name of a listing says no more than which file it is
            return SameFile(l, now) == false ? HostChange.None : k.Host | Changed(l, now);
        return !isKnown && _pending.TryGetValue(path, out var p) ? p.All & (HostChange.Content | HostChange.Attributes) : HostChange.None;
    }

    /// <summary>What is kept of a name as the host's change, if it is still the same file.</summary>
    private HostChange HostOf(string path, P9Attr? now)
        => _known.TryGetValue(path, out var k) && k.Attr is { } a && now is { } n && SameFile(a, n) != false ? k.Host : HostChange.None;

    private void Know(string path, P9Attr? attr, HostChange host = HostChange.None)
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
        _known[path] = (attr, now, host);
    }

    private static P9Attr? StatOrNull(IP9File? file)
    {
        try { return file?.Stat(); }
        catch (Exception) { return null; }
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
                var changes = Find(dropped ? [.. batch, .. Untold(batch)] : batch);
                if (changes.Count > 0) await _tell(changes).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // The machine stops, or its guest's end of this is gone: these changes are not told.
            }
        }
    }

    /// <summary>
    /// What changed of the files the guest knows and is not in the batch, for when the host dropped changes.
    /// <see cref="Find"/> looks again, so a change of the guest's own that comes between does no harm.
    /// </summary>
    internal List<KeyValuePair<string, (HostChange First, HostChange All)>> Untold(IReadOnlyCollection<KeyValuePair<string, (HostChange First, HostChange All)>> batch)
    {
        var untold = new List<KeyValuePair<string, (HostChange First, HostChange All)>>();
        var told = batch.Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        var names = new List<(string Path, P9Attr? Before, HostChange Host)>();
        lock (_lock)
        {
            bool IsAsked(string path) => path != "/" && !told.Contains(path);
            foreach (var w in _writing.Values)
            {
                foreach (var f in w.Fids)
                {
                    // One whose name is gone, or another file's, is asked for by what the name was.
                    if (!IsAsked(f.Path) || StatOrNull(f.Path) is not { } now || (f.FileId.IsKnown && now.Id != f.FileId)) continue;
                    untold.Add(new(f.Path, (HostChange.Content | HostChange.Attributes, HostChange.Content | HostChange.Attributes)));
                    told.Add(f.Path);
                }
            }
            foreach (var (path, k) in _known)
            {
                if (IsAsked(path)) names.Add((path, k.Attr, k.Host));
            }
            foreach (var (path, seen) in _seen)
            {
                if (IsAsked(path) && !_known.ContainsKey(path)) names.Add((path, seen, HostChange.None));
            }
        }
        foreach (var (path, before, host) in names)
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
                change = host | Changed(b, n);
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
        foreach (var (path, (first, told)) in batch)
        {
            var all = told;
            lock (_lock)
            {
                P9Attr? now = StatOrNull(path);
                bool isKnown = _known.TryGetValue(path, out var k);
                P9Attr? before = isKnown ? k.Attr : _seen.TryGetValue(path, out var seen) ? seen : null;
                var host = k.Host;
                Writing? w = now is { } open && _writing.TryGetValue(Key(path, open.Id), out var writing) ? writing : null;
                if (w is not null)
                {
                    if (w.Busy && w.Host == HostChange.None)
                    {
                        _pending[path] = _pending.TryGetValue(path, out var p) ? (first, p.All | all) : (first, all);
                        continue;
                    }
                    host |= w.Host;
                    w.Host = HostChange.None;
                    if (w.Fids.Any(f => f.Path == path)) (isKnown, before) = (true, w.Left);
                }
                if (!_inOrder && !isKnown && before is null && now is not null && (all & HostChange.Appeared) == 0 && _waited.Add(path))
                {
                    // macOS tells a new file's content first: this may be it, with the rest in the next batch.
                    _pending[path] = _pending.TryGetValue(path, out var p) ? (first, p.All | all) : (first, all);
                    continue;
                }
                _waited.Remove(path);
                // Unknown to the guest: what the host said first tells whether something was there.
                // Where that says nothing, a file the guest was told of was there, and any other that was made of late is new to it.
                bool existed = isKnown ? before is not null
                    : !_inOrder ? before is not null || (all & HostChange.Appeared) == 0
                    : (first & HostChange.Appeared) == 0 || (before is { } b && now is { } n && SameFile(b, n) == false);
                Know(path, now);
                bool isLeft = w is not null && now is { } l && (Changed(w.Left, l) & HostChange.Content) == 0;
                if (w is { Busy: false }) w.Left = now!.Value;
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
                var differs = !isKnown || before is not { } b0 ? HostChange.Content | HostChange.Attributes : Changed(b0, a);
                // By another name than the guest has it open by, it is still as the guest left it.
                if (isLeft) differs &= ~HostChange.Content;
                all |= host;
                differs |= host;
                bool content = (differs & HostChange.Content) != 0;
                bool attributes = (differs & HostChange.Attributes) != 0 || (content && a.Type != P9FileType.Dir);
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
                moves.Add(Replace(path, now, before));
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

    /// <summary>
    /// Another file took the place of one, as an editor saves: it writes a new file and moves it there. What that was
    /// called for the moment is not known any more.
    /// </summary>
    internal Repeat Replace(string path, in P9Attr now, P9Attr? before) => new(this, RepeatKind.Move, path)
    {
        From = P9Server.Join(P9Server.Parent(path), $".host-{Interlocked.Increment(ref s_moves):x}"), MadeUp = true, Now = now, Before = before,
    };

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
