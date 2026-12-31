using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Oci;

// File system images in the EROFS format of the Linux kernel (Documentation/filesystems/erofs.rst,
// fs/erofs/erofs_fs.h): read-only, uncompressed, with 4096-byte blocks. A port of go-linux's
// internal/erofs (MIT, Copyright (c) Masaaki Goshima); its images are byte for byte go-linux's.
//
// An image is the superblock in its first block, then the content of files as it was handed in,
// then the directories and the inodes. A file's content is whole blocks in the data area; what is
// left of it behind the last whole block lies with its inode, so a small file takes no block.

/// <summary>The format cannot hold a tree, a file's name or its extended attributes.</summary>
public sealed class ErofsUnrepresentableException(string message) : IOException("erofs: not representable in the format: " + message);

internal static class Erofs
{
    public const int BlockBits = 12;
    public const int BlockSize = 1 << BlockBits;
    public const int SuperOffset = 1024;
    public const uint SuperMagic = 0xE0F5E1E2;
    public const int LabelBytes = 16;
    public const int SlotBytes = 32;
    public const int InodeBytes = 64;
    public const int MaxInline = BlockSize - InodeBytes;
    public const ushort LayoutPlain = 0, LayoutInline = 2;
    public const int DirentBytes = 12;

    public const uint ModeType = 0xF000, ModeSocket = 0xC000, ModeSymlink = 0xA000, ModeRegular = 0x8000,
        ModeBlock = 0x6000, ModeDirectory = 0x4000, ModeCharacter = 0x2000, ModeFifo = 0x1000;

    /// <summary>How much of size bytes of content lies with an inode that has xattrs bytes of extended attributes.</summary>
    public static long InlineSize(long size, long xattrs)
    {
        long tail = size % BlockSize;
        return tail <= MaxInline - xattrs ? tail : 0;
    }

    private static readonly (string Prefix, byte Index, bool Whole)[] XattrSpaces =
    [
        ("user.", 1, false),
        ("system.posix_acl_access", 2, true),
        ("system.posix_acl_default", 3, true),
        ("trusted.", 4, false),
        ("security.", 6, false),
    ];

    private static bool XattrSpace(string name, out byte index, out string rest)
    {
        foreach (var (prefix, i, whole) in XattrSpaces)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && (name.Length == prefix.Length) == whole)
            {
                index = i;
                rest = name[prefix.Length..];
                return true;
            }
        }
        index = 0;
        rest = "";
        return false;
    }

    /// <summary>Whether an image keeps an extended attribute of the name.</summary>
    public static bool XattrKept(string name) => XattrSpace(name, out _, out _);

    private const int XattrHeaderBytes = 12;

    /// <summary>The extended attributes of a file as they follow its inode; empty for none.</summary>
    public static byte[] XattrArea(Dictionary<string, byte[]>? xattrs)
    {
        if (xattrs is null) return [];
        var names = xattrs.Keys.Where(XattrKept).ToList();
        if (names.Count == 0) return [];
        names.Sort(Utf8Comparer.Instance);
        var area = new List<byte>(new byte[XattrHeaderBytes]);
        foreach (var name in names)
        {
            XattrSpace(name, out byte index, out string rest);
            var restBytes = Encoding.UTF8.GetBytes(rest);
            var value = xattrs[name];
            area.Add((byte)restBytes.Length);
            area.Add(index);
            area.Add((byte)value.Length);
            area.Add((byte)(value.Length >> 8));
            area.AddRange(restBytes);
            area.AddRange(value);
            while (area.Count % 4 != 0) area.Add(0);
        }
        return [.. area];
    }

    public static void ValidXattrs(Dictionary<string, byte[]>? xattrs)
    {
        if (xattrs is null) return;
        foreach (var (name, value) in xattrs)
        {
            if (XattrSpace(name, out _, out string rest) && (Encoding.UTF8.GetByteCount(rest) > 255 || value.Length > 0xffff))
                throw new ErofsUnrepresentableException($"the extended attribute \"{name}\" is too long");
        }
        if (XattrArea(xattrs).Length > MaxInline)
            throw new ErofsUnrepresentableException("a file has more extended attributes than its inode's block holds");
    }

    /// <summary>The size of the image a stream holds from its start, as its superblock says.</summary>
    public static long Size(Stream s)
    {
        var super = new byte[128];
        s.Position = SuperOffset;
        if (s.ReadAtLeast(super, super.Length, throwOnEndOfStream: false) < super.Length) throw new InvalidDataException("erofs: no superblock");
        if (BinaryPrimitives.ReadUInt32LittleEndian(super) != SuperMagic) throw new InvalidDataException("erofs: no superblock");
        if (super[12] != BlockBits) throw new InvalidDataException($"erofs: blocks of 2^{super[12]} bytes, not of {BlockSize}");
        long blocks = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(36));
        if (blocks == 0) throw new InvalidDataException("erofs: an image of no blocks");
        return blocks << BlockBits;
    }
}

/// <summary>Orders strings by their UTF-8 bytes, as the format (and Go) does.</summary>
internal sealed class Utf8Comparer : IComparer<string>
{
    public static readonly Utf8Comparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return Encoding.UTF8.GetBytes(x).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y));
    }
}

/// <summary>The content of a regular file, stored in an image.</summary>
internal readonly record struct ErofsContent(long Size, uint Block, long Tail);

/// <summary>One file of an image. A file with several names is one node in several directories.</summary>
internal sealed class ErofsNode
{
    public uint Mode;
    public uint Uid, Gid;
    // Go's zero time, as go-linux has for a directory no archive names: year 1.
    public DateTimeOffset Mtime = DateTimeOffset.MinValue;
    public ErofsContent Content;
    public string Target = "";
    public uint Major, Minor;
    public Dictionary<string, ErofsNode>? Entries;
    public Dictionary<string, byte[]>? Xattrs;

    public bool IsDirectory => (Mode & Erofs.ModeType) == Erofs.ModeDirectory;
}

/// <summary>Writes one image into a file.</summary>
internal sealed class ErofsBuilder : IDisposable
{
    private readonly SafeFileHandle _out;
    private readonly FileStream _tails;
    private uint _next = 1;
    private long _tailSize;

    public ErofsBuilder(SafeFileHandle output)
    {
        _out = output;
        string path = System.IO.Path.GetTempFileName();
        _tails = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
    }

    public void Dispose() => _tails.Dispose();

    /// <summary>Stores size bytes from r as a regular file's content.</summary>
    public ErofsContent Content(Stream r, long size, Dictionary<string, byte[]>? xattrs)
    {
        if (size < 0) throw new InvalidDataException("erofs: a file of negative size");
        long tail = Erofs.InlineSize(size, Erofs.XattrArea(xattrs).Length);
        long whole = size - tail;
        long blocks = (whole + Erofs.BlockSize - 1) / Erofs.BlockSize;
        if (_next + blocks > uint.MaxValue) throw new IOException("erofs: the image is too large");
        uint block = _next;
        Copy(r, whole, (buf, at) => RandomAccess.Write(_out, buf, ((long)_next << Erofs.BlockBits) + at));
        _next += (uint)blocks;
        long tailAt = _tailSize;
        Copy(r, tail, (buf, at) => RandomAccess.Write(_tails.SafeFileHandle, buf, tailAt + at));
        _tailSize += tail;
        return new ErofsContent(size, block, tailAt);
    }

    /// <summary>One for all files: a buffer of this size is a large object, and one for each file would have the garbage collector run every few files.</summary>
    private readonly byte[] _buffer = new byte[1 << 20];

    private void Copy(Stream r, long n, Action<ReadOnlySpan<byte>, long> write)
    {
        var buf = _buffer;
        long done = 0;
        while (done < n)
        {
            int got = r.Read(buf, 0, (int)Math.Min(buf.Length, n - done));
            if (got == 0) throw new EndOfStreamException("erofs: a file's content is cut short");
            write(buf.AsSpan(0, got), done);
            done += got;
        }
    }

    private static void ValidName(string name)
    {
        if (name is "" or "." or ".." || Encoding.UTF8.GetByteCount(name) > 255 || name.AsSpan().IndexOfAny('/', '\0') >= 0)
            throw new ErofsUnrepresentableException($"\"{name}\" cannot be a file's name");
    }

    private static List<string> DirectoryNames(ErofsNode dir)
    {
        var names = new List<string> { ".", ".." };
        names.AddRange(dir.Entries!.Keys);
        names.Sort(Utf8Comparer.Instance);
        return names;
    }

    private static List<List<string>> DirectoryBlocks(List<string> names)
    {
        var blocks = new List<List<string>>();
        int used = Erofs.BlockSize;
        foreach (var name in names)
        {
            int len = Encoding.UTF8.GetByteCount(name);
            if (used + Erofs.DirentBytes + len > Erofs.BlockSize)
            {
                blocks.Add([]);
                used = 0;
            }
            blocks[^1].Add(name);
            used += Erofs.DirentBytes + len;
        }
        return blocks;
    }

    private static long DirectorySize(ErofsNode dir)
    {
        var blocks = DirectoryBlocks(DirectoryNames(dir));
        long last = blocks[^1].Sum(n => Erofs.DirentBytes + Encoding.UTF8.GetByteCount(n));
        return (long)(blocks.Count - 1) * Erofs.BlockSize + last;
    }

    private static byte FileType(uint mode) => (mode & Erofs.ModeType) switch
    {
        Erofs.ModeRegular => 1,
        Erofs.ModeDirectory => 2,
        Erofs.ModeCharacter => 3,
        Erofs.ModeBlock => 4,
        Erofs.ModeFifo => 5,
        Erofs.ModeSocket => 6,
        Erofs.ModeSymlink => 7,
        _ => 0,
    };

    /// <summary>
    /// What Finish works out for one node: where its inode is, its number, the count of its names,
    /// its content if that is made here (a directory's entries, a link's target), and for a
    /// directory its parent (the root's is the root). Kept apart from the caller's nodes, so that a
    /// Finish that fails leaves nothing behind on them for the next.
    /// </summary>
    private sealed class NodeState(ErofsNode node, ErofsNode parent, uint ino)
    {
        public readonly ErofsNode Node = node;
        public readonly ErofsNode Parent = parent;
        public readonly uint Ino = ino;
        public uint Nid, Links = 1, Blocks;
        public byte[]? Made;
    }

    private static byte[] DirectoryContent(NodeState state, Dictionary<ErofsNode, NodeState> states)
    {
        var dir = state.Node;
        var content = new List<byte>();
        foreach (var block in DirectoryBlocks(DirectoryNames(dir)))
        {
            while (content.Count % Erofs.BlockSize != 0) content.Add(0);
            int start = content.Count;
            int nameAt = Erofs.DirentBytes * block.Count;
            content.AddRange(new byte[nameAt]);
            var records = new byte[nameAt];
            for (int i = 0; i < block.Count; i++)
            {
                string name = block[i];
                var node = name switch { "." => dir, ".." => state.Parent, _ => dir.Entries![name] };
                var rec = records.AsSpan(Erofs.DirentBytes * i);
                BinaryPrimitives.WriteUInt64LittleEndian(rec, states[node].Nid);
                BinaryPrimitives.WriteUInt16LittleEndian(rec[8..], (ushort)nameAt);
                rec[10] = FileType(node.Mode);
                var bytes = Encoding.UTF8.GetBytes(name);
                content.AddRange(bytes);
                nameAt += bytes.Length;
            }
            for (int i = 0; i < records.Length; i++) content[start + i] = records[i];
        }
        return [.. content];
    }

    /// <summary>Writes the directories, the inodes and the superblock; returns the image's size.</summary>
    public long Finish(ErofsNode root, string label, DateTimeOffset built)
    {
        if (!root.IsDirectory) throw new ErofsUnrepresentableException("the root is not a directory");
        var labelBytes = Encoding.UTF8.GetBytes(label);
        if (labelBytes.Length > Erofs.LabelBytes) throw new ErofsUnrepresentableException($"the label \"{label}\" is longer than {Erofs.LabelBytes} bytes");

        // The files in the order of their inodes: a directory, then what is in it, depth first.
        var nodes = new List<NodeState>();
        var states = new Dictionary<ErofsNode, NodeState>(ReferenceEqualityComparer.Instance);
        void Walk(ErofsNode n, ErofsNode parent)
        {
            if (states.TryGetValue(n, out var seen))
            {
                if (n.IsDirectory) throw new ErofsUnrepresentableException("a directory with two names");
                seen.Links++;
                return;
            }
            Erofs.ValidXattrs(n.Xattrs);
            var st = new NodeState(n, parent, (uint)(nodes.Count + 1));
            states[n] = st;
            nodes.Add(st);
            if (!n.IsDirectory) return;
            st.Links++;
            var names = n.Entries!.Keys.ToList();
            names.Sort(Utf8Comparer.Instance);
            foreach (var name in names)
            {
                ValidName(name);
                var child = n.Entries[name];
                if (child.IsDirectory) st.Links++;
                Walk(child, n);
            }
        }
        Walk(root, root);

        long meta = Erofs.SlotBytes;
        void Place(NodeState n, long size)
        {
            long x = Erofs.XattrArea(n.Node.Xattrs).Length;
            long need = Erofs.InodeBytes + x + Erofs.InlineSize(size, x);
            if (meta % Erofs.BlockSize + need > Erofs.BlockSize) meta = (meta + Erofs.BlockSize - 1) & ~(long)(Erofs.BlockSize - 1);
            n.Nid = (uint)(meta / Erofs.SlotBytes);
            meta = (meta + need + Erofs.SlotBytes - 1) & ~(long)(Erofs.SlotBytes - 1);
        }
        foreach (var n in nodes)
        {
            switch (n.Node.Mode & Erofs.ModeType)
            {
                case Erofs.ModeDirectory: Place(n, DirectorySize(n.Node)); break;
                case Erofs.ModeSymlink: Place(n, Encoding.UTF8.GetByteCount(n.Node.Target)); break;
                case Erofs.ModeRegular: Place(n, n.Node.Content.Size); break;
                default: Place(n, 0); break;
            }
        }
        var rootState = nodes[0];
        if (rootState.Nid > 0xffff) throw new IOException("erofs: the root's inode is out of the superblock's reach");

        foreach (var n in nodes)
        {
            switch (n.Node.Mode & Erofs.ModeType)
            {
                case Erofs.ModeDirectory: n.Made = DirectoryContent(n, states); break;
                case Erofs.ModeSymlink: n.Made = Encoding.UTF8.GetBytes(n.Node.Target); break;
                default: continue;
            }
            long wholeLen = n.Made.Length - Erofs.InlineSize(n.Made.Length, Erofs.XattrArea(n.Node.Xattrs).Length);
            n.Blocks = _next;
            if (wholeLen > 0)
            {
                RandomAccess.Write(_out, n.Made.AsSpan(0, (int)wholeLen), (long)_next << Erofs.BlockBits);
                _next += (uint)((wholeLen + Erofs.BlockSize - 1) / Erofs.BlockSize);
            }
        }

        uint metaBlock = _next;
        long metaStart = (long)metaBlock << Erofs.BlockBits;
        long written = 0;
        var inode = new byte[Erofs.InodeBytes];
        foreach (var st in nodes)
        {
            var n = st.Node;
            long at = (long)st.Nid * Erofs.SlotBytes;
            long size = 0;
            uint block = 0;
            byte[] inline = [];
            var xattrs = Erofs.XattrArea(n.Xattrs);
            switch (n.Mode & Erofs.ModeType)
            {
                case Erofs.ModeDirectory:
                case Erofs.ModeSymlink:
                    size = st.Made!.Length;
                    block = st.Blocks;
                    inline = st.Made.AsSpan((int)(size - Erofs.InlineSize(size, xattrs.Length))).ToArray();
                    break;
                case Erofs.ModeRegular:
                    size = n.Content.Size;
                    block = n.Content.Block;
                    inline = new byte[Erofs.InlineSize(size, xattrs.Length)];
                    if (inline.Length > 0) RandomAccess.Read(_tails.SafeFileHandle, inline, n.Content.Tail);
                    break;
                case Erofs.ModeCharacter:
                case Erofs.ModeBlock:
                    block = (n.Minor & 0xff) | (n.Major << 8) | ((n.Minor & ~0xffu) << 12);
                    break;
            }
            ushort layout = inline.Length > 0 ? Erofs.LayoutInline : Erofs.LayoutPlain;
            Array.Clear(inode);
            BinaryPrimitives.WriteUInt16LittleEndian(inode, (ushort)(1 | (layout << 1)));
            if (xattrs.Length > 0) BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(2), (ushort)((xattrs.Length - 12) / 4 + 1));
            BinaryPrimitives.WriteUInt16LittleEndian(inode.AsSpan(4), (ushort)n.Mode);
            BinaryPrimitives.WriteUInt64LittleEndian(inode.AsSpan(8), (ulong)size);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(16), block);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(20), st.Ino);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(24), n.Uid);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(28), n.Gid);
            long seconds = n.Mtime.ToUnixTimeSeconds();
            uint nanos = (uint)((n.Mtime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks - seconds * TimeSpan.TicksPerSecond) * 100);
            BinaryPrimitives.WriteUInt64LittleEndian(inode.AsSpan(32), (ulong)seconds);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(40), nanos);
            BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(44), st.Links);
            var record = new byte[inode.Length + xattrs.Length + inline.Length];
            inode.CopyTo(record, 0);
            xattrs.CopyTo(record, inode.Length);
            inline.CopyTo(record, inode.Length + xattrs.Length);
            RandomAccess.Write(_out, record, metaStart + at);
            written = at + record.Length;
        }
        long metaLen = (written + Erofs.BlockSize - 1) & ~(long)(Erofs.BlockSize - 1);
        // The metadata area ends at a block's end: its padding is zeros, written as one.
        if (metaLen > written) RandomAccess.Write(_out, new byte[metaLen - written], metaStart + written);
        long blocks = metaBlock + (metaLen >> Erofs.BlockBits);
        if (blocks > uint.MaxValue) throw new IOException("erofs: the image is too large");

        var super = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(super, Erofs.SuperMagic);
        super[12] = Erofs.BlockBits;
        BinaryPrimitives.WriteUInt16LittleEndian(super.AsSpan(14), (ushort)rootState.Nid);
        BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(16), (ulong)nodes.Count);
        long builtSeconds = built.ToUnixTimeSeconds();
        BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(24), (ulong)builtSeconds);
        BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(32), (uint)((built.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks - builtSeconds * TimeSpan.TicksPerSecond) * 100));
        BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(36), (uint)blocks);
        BinaryPrimitives.WriteUInt32LittleEndian(super.AsSpan(40), metaBlock);
        labelBytes.CopyTo(super, 64);
        var first = new byte[Erofs.BlockSize];
        super.CopyTo(first, Erofs.SuperOffset);
        RandomAccess.Write(_out, first, 0);
        return blocks << Erofs.BlockBits;
    }
}
