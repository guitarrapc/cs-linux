using System.Formats.Tar;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Oci;

/// <summary>
/// The root file system of an image, made from its layers (tar archives) in order into an EROFS
/// image: a later layer's file replaces an earlier one's, and whiteouts (".wh.NAME", and
/// ".wh..wh..opq" for a whole directory) hide what the layers below have. A port of go-linux's
/// internal/rootfs (MIT, Copyright (c) Masaaki Goshima).
/// </summary>
internal sealed class RootFsTree : IDisposable
{
    private const string Whiteout = ".wh.";
    private const string Opaque = ".wh..wh..opq";
    private const int MaxLinks = 40;

    private readonly ErofsBuilder _builder;
    private readonly ErofsNode _root;
    private readonly Dictionary<ErofsNode, int> _from = new(ReferenceEqualityComparer.Instance);
    private int _layer;

    public RootFsTree(SafeFileHandle output)
    {
        _builder = new ErofsBuilder(output);
        _root = Directory();
    }

    public void Dispose() => _builder.Dispose();

    /// <summary>The tree's root directory, for tests.</summary>
    internal ErofsNode Root => _root;

    private ErofsNode Directory()
    {
        var n = new ErofsNode { Mode = Erofs.ModeDirectory | 0x1ED, Entries = new(StringComparer.Ordinal) };
        _from[n] = _layer;
        return n;
    }

    private static List<string> Components(string name)
    {
        var parts = new List<string>();
        foreach (var part in name.Split('/'))
        {
            switch (part)
            {
                case "" or ".": break;
                case "..": throw new InvalidDataException($"rootfs: a path leaves the root: \"{name}\"");
                default: parts.Add(part); break;
            }
        }
        return parts;
    }

    /// <summary>The directory at names, made where missing, following symbolic links within the tree.</summary>
    private ErofsNode Lookup(List<string> names, int links)
    {
        var path = new List<ErofsNode> { _root };
        var queue = new LinkedList<string>(names);
        while (queue.Count > 0)
        {
            string name = queue.First!.Value;
            queue.RemoveFirst();
            var dir = path[^1];
            if (name == "..")
            {
                if (path.Count > 1) path.RemoveAt(path.Count - 1);
                continue;
            }
            dir.Entries!.TryGetValue(name, out var next);
            if (next is null)
            {
                next = Directory();
                dir.Entries[name] = next;
            }
            else if ((next.Mode & Erofs.ModeType) == Erofs.ModeSymlink)
            {
                if (++links > MaxLinks) throw new InvalidDataException("rootfs: too many symbolic links in a path");
                var target = next.Target.Split('/').Where(p => p is not "" and not ".").ToList();
                if (next.Target.StartsWith('/')) path.RemoveRange(1, path.Count - 1);
                for (int i = target.Count - 1; i >= 0; i--) queue.AddFirst(target[i]);
                continue;
            }
            else if (!next.IsDirectory)
            {
                next = Directory();
                dir.Entries[name] = next;
            }
            path.Add(next);
        }
        return path[^1];
    }

    /// <summary>Lays one layer, a tar archive, over the tree.</summary>
    public void Apply(Stream layer)
    {
        _layer++;
        using var archive = new TarReader(layer, leaveOpen: true);
        while (archive.GetNextEntry() is { } entry) ApplyEntry(entry);
    }

    private void ApplyEntry(TarEntry header)
    {
        var names = Components(header.Name);
        var xattrs = XattrsOf(header);
        ErofsNode Meta(ErofsNode n, uint kind)
        {
            n.Mode = kind | ((uint)header.Mode & 0xFFF);
            n.Uid = (uint)header.Uid;
            n.Gid = (uint)header.Gid;
            n.Mtime = header.ModificationTime;
            n.Xattrs = xattrs;
            return n;
        }
        if (names.Count == 0)
        {
            if (header.EntryType == TarEntryType.Directory) Meta(_root, Erofs.ModeDirectory);
            return;
        }
        var dir = Lookup(names[..^1], 0);
        string name = names[^1];
        if (name == Opaque)
        {
            HideBelow(dir);
            return;
        }
        if (name.StartsWith(Whiteout, StringComparison.Ordinal))
        {
            string gone = name[Whiteout.Length..];
            if (dir.Entries!.TryGetValue(gone, out var hidden) && _from[hidden] < _layer) dir.Entries.Remove(gone);
            return;
        }
        ErofsNode n;
        switch (header.EntryType)
        {
            case TarEntryType.Directory:
                if (!dir.Entries!.TryGetValue(name, out var existing) || !existing.IsDirectory) existing = Directory();
                n = Meta(existing, Erofs.ModeDirectory);
                break;
            case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                var content = header.DataStream is { } data ? _builder.Content(data, header.Length, xattrs) : _builder.Content(Stream.Null, 0, xattrs);
                n = Meta(new ErofsNode { Content = content }, Erofs.ModeRegular);
                break;
            case TarEntryType.SymbolicLink:
                n = Meta(new ErofsNode { Target = header.LinkName }, Erofs.ModeSymlink);
                break;
            case TarEntryType.HardLink:
                var target = Components(header.LinkName);
                if (target.Count == 0) throw new InvalidDataException($"rootfs: {header.Name}: a second name of the root");
                var inDir = Lookup(target[..^1], 0);
                if (!inDir.Entries!.TryGetValue(target[^1], out var linked) || linked.IsDirectory)
                    throw new InvalidDataException($"rootfs: {header.Name}: no file {header.LinkName} to be a second name of");
                n = linked;
                break;
            case TarEntryType.CharacterDevice or TarEntryType.BlockDevice:
                uint kind = header.EntryType == TarEntryType.BlockDevice ? Erofs.ModeBlock : Erofs.ModeCharacter;
                // A V7 header has no device numbers (an archive can say a V7 entry is a device): 0, 0.
                var (major, minor) = header is PosixTarEntry dev ? (dev.DeviceMajor, dev.DeviceMinor) : (0, 0);
                n = Meta(new ErofsNode { Major = (uint)major, Minor = (uint)minor }, kind);
                break;
            case TarEntryType.Fifo:
                n = Meta(new ErofsNode(), Erofs.ModeFifo);
                break;
            case TarEntryType.GlobalExtendedAttributes:
                return;
            default:
                throw new InvalidDataException($"rootfs: an archive entry of a type a tree does not take: {header.Name}: type {header.EntryType}");
        }
        if (!_from.ContainsKey(n) || header.EntryType == TarEntryType.Directory) _from[n] = _layer;
        dir.Entries![name] = n;
    }

    private const string XattrRecord = "SCHILY.xattr.";

    private static Dictionary<string, byte[]>? XattrsOf(TarEntry header)
    {
        if (header is not PaxTarEntry pax) return null;
        Dictionary<string, byte[]>? xattrs = null;
        foreach (var (record, value) in pax.ExtendedAttributes)
        {
            if (!record.StartsWith(XattrRecord, StringComparison.Ordinal)) continue;
            string name = record[XattrRecord.Length..];
            if (!Erofs.XattrKept(name)) continue;
            xattrs ??= new(StringComparer.Ordinal);
            // PAX records are UTF-8 text, and so is the value kept.
            xattrs[name] = System.Text.Encoding.UTF8.GetBytes(value);
        }
        return xattrs;
    }

    private void HideBelow(ErofsNode dir)
    {
        foreach (var (name, n) in dir.Entries!.ToList())
        {
            if (_from[n] < _layer) dir.Entries!.Remove(name);
            else if (n.IsDirectory) HideBelow(n);
        }
    }

    public long Finish(string label, DateTimeOffset built) => _builder.Finish(_root, label, built);
}
