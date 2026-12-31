using System.Buffers.Binary;

namespace CsLinux.Tests;

/// <summary>Static guest programs from instruction words, for tests whose code is made (no compiler is needed).</summary>
internal static class GuestElf
{
    private const ulong Base = 0x400000;

    /// <summary>Writes the 8 bytes of x0 to stdout and ends with 0.</summary>
    public static readonly uint[] WriteX0AndExit =
    [
        0xd10043ff, // sub sp, sp, #16
        0xf90003e0, // str x0, [sp]
        0xd2800020, // mov x0, #1
        0x910003e1, // mov x1, sp
        0xd2800102, // mov x2, #8
        0xd2800808, // mov x8, #64 (write)
        0xd4000001, // svc #0
        0xd2800000, // mov x0, #0
        0xd2800ba8, // mov x8, #93 (exit)
        0xd4000001, // svc #0
    ];

    /// <summary>An ELF file of one read-execute segment that starts at its first word.</summary>
    public static byte[] Of(IReadOnlyList<uint> code)
    {
        const int Header = 64 + 56;
        var elf = new byte[Header + 4 * code.Count];
        ReadOnlySpan<byte> ident = [0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1];
        ident.CopyTo(elf);
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(at), (ushort)v);
        void U32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(at), v);
        void U64(int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(at), v);
        // e_type EXEC, e_machine AARCH64, e_version, e_entry, e_phoff, e_ehsize, e_phentsize, e_phnum.
        U16(16, 2); U16(18, 183); U32(20, 1); U64(24, Base + Header); U64(32, 64); U16(52, 64); U16(54, 56); U16(56, 1);
        // p_type LOAD, p_flags R+X, p_offset, p_vaddr, p_paddr, p_filesz, p_memsz, p_align.
        U32(64, 1); U32(68, 5); U64(72, 0); U64(80, Base); U64(88, Base); U64(96, (ulong)elf.Length); U64(104, (ulong)elf.Length); U64(112, 4096);
        for (int i = 0; i < code.Count; i++) U32(Header + 4 * i, code[i]);
        return elf;
    }
}
