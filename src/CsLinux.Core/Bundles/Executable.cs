using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Bundles;

internal enum ExecutableKind { Unknown, Elf, Pe, MachO }

/// <summary>What a bundle needs to know of the executable files of the systems cslinux runs on.</summary>
internal static class Executable
{
    public static ExecutableKind KindOf(ReadOnlySpan<byte> head)
        => head.StartsWith("\x7f"u8) && head[1..].StartsWith("ELF"u8) ? ExecutableKind.Elf
        : head.StartsWith("MZ"u8) ? ExecutableKind.Pe
        : head.StartsWith(MachO.Magic64) ? ExecutableKind.MachO
        : ExecutableKind.Unknown;

    /// <summary>Where the signature after an executable's contents starts, as its headers say; 0 when there is none.</summary>
    public static long SignatureOffset(SafeFileHandle file, long length)
    {
        Span<byte> head = stackalloc byte[4];
        if (RandomAccess.Read(file, head, 0) != head.Length) return 0;
        try
        {
            switch (KindOf(head))
            {
                case ExecutableKind.Pe:
                    return CertificateTable(file, length) is { Offset: > 0 } t ? t.Offset : 0;
                case ExecutableKind.MachO:
                    return MachO.Read(file, length).Signature is { } s ? s.Offset : 0;
                default:
                    return 0;
            }
        }
        catch (InvalidDataException)
        {
            // Not headers this reads: then not a bundle this made.
            return 0;
        }
    }

    /// <summary>
    /// A PE file's certificate table (Authenticode's signatures), which is at the end of the file:
    /// its place in the headers, its offset (0 for none) and its size.
    /// </summary>
    public static (long Entry, long Offset, long Size) CertificateTable(SafeFileHandle file, long length)
    {
        Span<byte> b = stackalloc byte[8];
        Need(file, b[..4], 0x3c);
        long pe = BinaryPrimitives.ReadUInt32LittleEndian(b);
        Need(file, b[..4], pe);
        if (!b[..4].SequenceEqual("PE\0\0"u8)) throw new InvalidDataException("not a PE executable");
        long optional = pe + 24;
        Need(file, b[..2], optional);
        if (BinaryPrimitives.ReadUInt16LittleEndian(b) != 0x20b) throw new InvalidDataException("not a 64-bit PE executable");
        Need(file, b[..4], optional + 108);
        if (BinaryPrimitives.ReadUInt32LittleEndian(b) < 5) throw new InvalidDataException("a PE executable without a certificate table entry");
        long entry = optional + 112 + 4 * 8;
        Need(file, b, entry);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(b), size = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        if (offset == 0 && size == 0) return (entry, 0, 0);
        if (offset < entry + 8 || offset + size != length) throw new InvalidDataException("a PE executable whose certificate table is not at its end");
        return (entry, offset, size);
    }

    private static void Need(SafeFileHandle file, Span<byte> buffer, long at)
    {
        if (RandomAccess.Read(file, buffer, at) != buffer.Length) throw new InvalidDataException("an executable cut short in its headers");
    }
}
