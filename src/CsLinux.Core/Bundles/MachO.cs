using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Bundles;

/// <summary>
/// Puts a payload in a macOS executable and signs it again, on any system. A Mach-O file may have
/// nothing after its last segment, <c>__LINKEDIT</c>, and a signature must be the end of that
/// segment: so the segment (and the string table, its last content) is made to hold the payload,
/// and an ad hoc signature with the old one's identifier and entitlements is written after it.
/// codesign can sign the result again with a certificate.
/// </summary>
/// <remarks>The formats: Apple's mach-o/loader.h, and cs_blobs.h of its xnu sources.</remarks>
internal sealed class MachO
{
    public static ReadOnlySpan<byte> Magic64 => [0xcf, 0xfa, 0xed, 0xfe];

    private const uint LcSegment64 = 0x19, LcSymtab = 0x2, LcCodeSignature = 0x1d;
    private const int HeaderSize = 32;
    private const int MaxCommands = 1 << 20;
    /// <summary>The size a segment's memory is a multiple of (Apple silicon's pages; x64's divide it).</summary>
    private const long SegmentAlign = 0x4000;

    // cs_blobs.h; signatures are big-endian.
    private const uint SuperBlobMagic = 0xfade0cc0, CodeDirectoryMagic = 0xfade0c02, CmsMagic = 0xfade0b01;
    private const uint SlotCodeDirectory = 0, SlotRequirements = 2, SlotEntitlements = 5, SlotEntitlementsDer = 7, SlotAlternate = 0x1000, SlotCms = 0x10000;
    private const uint FlagAdhoc = 0x2, FlagLinkerSigned = 0x20000;
    private const byte HashSha256 = 2;
    private const int DirectoryHeader = 88;

    private byte[] _commands = [];
    private int _linkedit = -1, _symtab = -1, _signature = -1, _text = -1;

    /// <summary>The signature's place in the file, or null for an unsigned executable.</summary>
    public (long Offset, long Size)? Signature { get; private set; }
    /// <summary>Where the executable's contents end: its signature, else the end of the file.</summary>
    public long ContentEnd { get; private set; }

    /// <summary>Reads a 64-bit executable's header and load commands, and checks what <see cref="Sign"/> relies on.</summary>
    public static MachO Read(SafeFileHandle file, long length)
    {
        var header = new byte[HeaderSize];
        if (RandomAccess.Read(file, header, 0) != HeaderSize || !header.AsSpan().StartsWith(Magic64)) throw new InvalidDataException("not a 64-bit Mach-O executable");
        uint count = U32(header, 16), size = U32(header, 20);
        if (size > MaxCommands || HeaderSize + (long)size > length) throw new InvalidDataException("a Mach-O executable with too many load commands");
        var m = new MachO { _commands = new byte[HeaderSize + (int)size] };
        if (RandomAccess.Read(file, m._commands, 0) != m._commands.Length) throw new InvalidDataException("a Mach-O executable cut short");
        var c = m._commands;
        int at = HeaderSize;
        ulong lastAddress = 0;
        int last = -1;
        for (uint i = 0; i < count; i++)
        {
            if (at > c.Length - 8) throw new InvalidDataException("a Mach-O executable whose load commands are corrupt");
            uint cmd = U32(c, at), cmdSize = U32(c, at + 4);
            if (cmdSize < 8 || cmdSize > c.Length - at) throw new InvalidDataException("a Mach-O executable whose load commands are corrupt");
            int need = cmd switch { LcSegment64 => 72, LcSymtab => 24, LcCodeSignature => 16, _ => 8 };
            if (cmdSize < need) throw new InvalidDataException("a Mach-O executable whose load commands are corrupt");
            switch (cmd)
            {
                case LcSegment64:
                    var name = c.AsSpan(at + 8, 16);
                    if (name.SequenceEqual("__LINKEDIT\0\0\0\0\0\0"u8)) m._linkedit = at;
                    if (name.SequenceEqual("__TEXT\0\0\0\0\0\0\0\0\0\0"u8)) m._text = at;
                    if (last < 0 || U64(c, at + 24) >= lastAddress) (last, lastAddress) = (at, U64(c, at + 24));
                    break;
                case LcSymtab: m._symtab = at; break;
                case LcCodeSignature: m._signature = at; break;
            }
            at += (int)cmdSize;
        }
        if (m._linkedit < 0 || m._linkedit != last) throw new InvalidDataException("a Mach-O executable without a __LINKEDIT segment at its end");
        ulong start = U64(c, m._linkedit + 40), held = U64(c, m._linkedit + 48);
        if (start > (ulong)length || held != (ulong)length - start) throw new InvalidDataException("a Mach-O executable with something after its __LINKEDIT segment");
        m.ContentEnd = length;
        if (m._signature >= 0)
        {
            long offset = U32(c, m._signature + 8), bytes = U32(c, m._signature + 12);
            if (offset < (long)start || offset + bytes != length) throw new InvalidDataException("a Mach-O executable whose signature is not at its end");
            m.Signature = (offset, bytes);
            m.ContentEnd = offset;
        }
        return m;
    }

    /// <summary>What a new signature keeps of an old one.</summary>
    private sealed record OldSignature(string Identifier, byte[] SpecialHashes, int SpecialSlots, uint Flags, byte PageBits,
        ulong TextBase, ulong TextLimit, ulong TextFlags, List<(uint Slot, byte[] Blob)> Blobs);

    private OldSignature? _old;

    /// <summary>
    /// Takes the signature off the executable that is <paramref name="file"/>'s only content, so that
    /// a payload can be written from <see cref="ContentEnd"/> on.
    /// </summary>
    public void RemoveSignature(FileStream file)
    {
        if (_symtab < 0) throw new InvalidDataException("a Mach-O executable without a symbol table");
        long strings = U32(_commands, _symtab + 16), stringsEnd = strings + U32(_commands, _symtab + 20);
        if (strings == 0 || stringsEnd > ContentEnd || ContentEnd - stringsEnd >= 16)
            throw new InvalidDataException("a Mach-O executable whose string table is not its last content");
        if (Signature is not { } s) return;
        if (s.Size > 64 << 20) throw new InvalidDataException("a Mach-O executable with too large a signature");
        var raw = new byte[s.Size];
        if (RandomAccess.Read(file.SafeFileHandle, raw, s.Offset) != raw.Length) throw new InvalidDataException("a Mach-O executable cut short in its signature");
        _old = ReadSignature(raw);
        file.SetLength(s.Offset);
    }

    /// <summary>
    /// Makes the executable hold everything up to the end of <paramref name="file"/> (a multiple of
    /// 16), and signs it if it was signed.
    /// </summary>
    public void Sign(FileStream file)
    {
        long end = file.Length;
        if (end % 16 != 0) throw new InvalidOperationException("the payload's end is not aligned");
        int pageBits = _old?.PageBits ?? 12;
        long page = 1L << pageBits, slots = (end + page - 1) / page;
        byte[]? identifier = _old is null ? null : Encoding.UTF8.GetBytes(_old.Identifier + "\0");
        long directory = _old is null ? 0 : DirectoryHeader + identifier!.Length + (_old.SpecialSlots + slots) * 32;
        long signature = _old is null ? 0 : 12 + 8 * (_old.Blobs.Count + 2) + directory + _old.Blobs.Sum(b => (long)b.Blob.Length) + 8;
        long signatureSize = (signature + 15) / 16 * 16, total = end + signatureSize;
        // The string table's length, and the signature's offset, are 32 bits.
        if (total > uint.MaxValue) throw new InvalidDataException("a macOS executable cannot be larger than 4 GiB");

        var c = _commands;
        long linkedit = (long)U64(c, _linkedit + 40);
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(_symtab + 20), (uint)(end - U32(c, _symtab + 16)));
        BinaryPrimitives.WriteUInt64LittleEndian(c.AsSpan(_linkedit + 48), (ulong)(total - linkedit));
        BinaryPrimitives.WriteUInt64LittleEndian(c.AsSpan(_linkedit + 32), (ulong)((total - linkedit + SegmentAlign - 1) / SegmentAlign * SegmentAlign));
        if (_old is not null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(_signature + 8), (uint)end);
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(_signature + 12), (uint)signatureSize);
        }
        RandomAccess.Write(file.SafeFileHandle, c, 0);
        if (_old is null) return;

        var b = new byte[signatureSize];
        // The blobs, by slot: the code directory, what the old signature had, and an empty CMS
        // message, as codesign writes for an ad hoc signature.
        int count = _old.Blobs.Count + 2, at = 12 + 8 * count;
        B32(b, 0, SuperBlobMagic);
        B32(b, 4, (uint)signature);
        B32(b, 8, (uint)count);
        B32(b, 12, SlotCodeDirectory);
        B32(b, 16, (uint)at);
        var d = b.AsSpan(at, (int)directory);
        at += (int)directory;
        for (int i = 0; i < _old.Blobs.Count; i++)
        {
            var (slot, blob) = _old.Blobs[i];
            B32(b, 20 + 8 * i, slot);
            B32(b, 24 + 8 * i, (uint)at);
            blob.CopyTo(b, at);
            at += blob.Length;
        }
        B32(b, 12 + 8 * (count - 1), SlotCms);
        B32(b, 16 + 8 * (count - 1), (uint)at);
        B32(b, at, CmsMagic);
        B32(b, at + 4, 8);

        int hashes = DirectoryHeader + identifier!.Length + _old.SpecialSlots * 32;
        B32(d, 0, CodeDirectoryMagic);
        B32(d, 4, (uint)directory);
        B32(d, 8, 0x20400);
        B32(d, 12, (_old.Flags & ~FlagLinkerSigned) | FlagAdhoc);
        B32(d, 16, (uint)hashes);
        B32(d, 20, DirectoryHeader);
        B32(d, 24, (uint)_old.SpecialSlots);
        B32(d, 28, (uint)slots);
        B32(d, 32, (uint)end);
        d[36] = 32;
        d[37] = HashSha256;
        d[39] = (byte)pageBits;
        BinaryPrimitives.WriteUInt64BigEndian(d[64..], _old.TextBase);
        BinaryPrimitives.WriteUInt64BigEndian(d[72..], _old.TextLimit);
        BinaryPrimitives.WriteUInt64BigEndian(d[80..], _old.TextFlags);
        identifier.CopyTo(d[DirectoryHeader..]);
        _old.SpecialHashes.CopyTo(d[(DirectoryHeader + identifier.Length)..]);
        var data = new byte[page];
        for (long i = 0; i < slots; i++)
        {
            int n = (int)Math.Min(page, end - i * page);
            for (int got = 0; got < n;)
            {
                int r = RandomAccess.Read(file.SafeFileHandle, data.AsSpan(got, n - got), i * page + got);
                if (r <= 0) throw new EndOfStreamException("the bundle was cut short while it was signed");
                got += r;
            }
            SHA256.HashData(data.AsSpan(0, n), d[(int)(hashes + i * 32)..]);
        }
        RandomAccess.Write(file.SafeFileHandle, b, end);
    }

    private OldSignature ReadSignature(byte[] raw)
    {
        static InvalidDataException Corrupt() => new("a Mach-O executable whose signature is corrupt");
        if (raw.Length < 12 || Be(raw, 0) != SuperBlobMagic) throw Corrupt();
        uint count = Be(raw, 8);
        if (count > 64 || raw.Length < 12 + 8 * count) throw Corrupt();
        var blobs = new List<(uint Slot, byte[] Blob)>();
        byte[]? directory = null;
        for (int i = 0; i < count; i++)
        {
            uint slot = Be(raw, 12 + 8 * i), offset = Be(raw, 16 + 8 * i);
            if (offset > raw.Length - 8) throw Corrupt();
            uint size = Be(raw, (int)offset + 4);
            if (size < 8 || size > raw.Length - offset) throw Corrupt();
            var blob = raw.AsSpan((int)offset, (int)size).ToArray();
            if (slot is SlotCodeDirectory or (>= SlotAlternate and < SlotAlternate + 5))
            {
                if (blob.Length >= 44 && Be(blob, 0) == CodeDirectoryMagic && blob[36] == 32 && blob[37] == HashSha256) directory ??= blob;
            }
            else if (slot is SlotRequirements or SlotEntitlements or SlotEntitlementsDer) blobs.Add((slot, blob));
        }
        if (directory is null) throw new InvalidDataException("a Mach-O executable whose signature has no SHA-256 code directory");
        blobs.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        uint hashes = Be(directory, 16), ident = Be(directory, 20), special = Be(directory, 24);
        if (special > 32 || hashes > directory.Length || hashes < special * 32 || ident >= directory.Length || directory[39] is < 12 or > 16) throw Corrupt();
        int end = Array.IndexOf(directory, (byte)0, (int)ident);
        if (end < 0) throw Corrupt();
        bool segments = Be(directory, 8) >= 0x20400 && directory.Length >= DirectoryHeader;
        if (!segments && _text < 0) throw Corrupt();
        return new OldSignature(Encoding.UTF8.GetString(directory, (int)ident, end - (int)ident),
            directory.AsSpan((int)(hashes - special * 32), (int)special * 32).ToArray(), (int)special, Be(directory, 12), directory[39],
            segments ? BinaryPrimitives.ReadUInt64BigEndian(directory.AsSpan(64)) : U64(_commands, _text + 40),
            segments ? BinaryPrimitives.ReadUInt64BigEndian(directory.AsSpan(72)) : U64(_commands, _text + 48),
            segments ? BinaryPrimitives.ReadUInt64BigEndian(directory.AsSpan(80)) : 1 /* the main executable's */, blobs);
    }

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));
    private static uint Be(byte[] b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
    private static void B32(Span<byte> b, int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(b[at..], value);
}
