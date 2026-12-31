using System.Runtime.Intrinsics;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace CsLinux.Jit.Block;

/// <summary>
/// The memory translated blocks run on (<see cref="BlockCpu"/>'s state): the guest's general
/// registers, flags and TPIDR_EL0, the instruction budget, why a block returned, and the TLB.
/// </summary>
internal static class StateLayout
{
    // The fields x64 code reads most come first, then the guest registers, so that the most of
    // them are in a byte's displacement from the state register: x64 code's r15 points Bias bytes
    // past the state's start, so that a disp8 reaches offsets 0-255 (4 bytes of code an access
    // instead of 7).

    /// <summary>x64: how far past the state's start r15 points (the assembler takes it off every r15 displacement).</summary>
    public const int Bias = 128;

    /// <summary>Instructions left: a block charges its own on entry and returns if they do not fit.</summary>
    public const int Budget = 0;
    /// <summary>
    /// What set the flags, when <see cref="Nzcv"/> does not hold them yet (a 32-bit word): 0 for
    /// NZCV, else <see cref="BlockOps.FlagKind"/>: a subtraction or addition of FlagA and FlagB,
    /// or a logical result in FlagA, of 64 or 32 bits.
    /// </summary>
    public const int FlagKind = 8;
    public const int FlagA = 16;
    public const int FlagB = 24;
    /// <summary>
    /// The native code's stack page: the guest address of a page its write TLB entry held (~0: none)
    /// and that entry's page, for sp-based accesses (dropped with every TLB entry).
    /// </summary>
    public const int StackVa = 32;
    public const int StackPage = 40;
    /// <summary>x0-x30, then sp: the layout of struct kw_regs's first 32 words.</summary>
    public const int X = 48;
    /// <summary>NZCV in bits 31-28 (a 32-bit word).</summary>
    public const int Nzcv = X + 256;
    public const int Tpidr = Nzcv + 8;
    /// <summary>The flush generation: a jump cache entry runs while its page's cell holds it.</summary>
    public const int Gen = Tpidr + 8;
    /// <summary>Why the block returned (<see cref="Exit"/>; 0 for a branch), a 32-bit word.</summary>
    public const int Reason = Gen + 8;
    /// <summary>The host address of the interrupt word.</summary>
    public const int Irq = Reason + 8;
    /// <summary>The host address of struct kw_regs's V registers.</summary>
    public const int VRegs = Irq + 8;
    /// <summary>A GC handle of the <see cref="BlockCpu"/>, for <see cref="BlockCpu.Miss"/>.</summary>
    public const int Self = VRegs + 8;
    /// <summary>A zero word: the interrupt word when the CPU has none.</summary>
    public const int Zero = Self + 8;
    /// <summary>The host address of the jump cache: {tag, entry point} pairs, the tag the guest pc XOR <see cref="Epoch"/>.</summary>
    public const int Jump = Zero + 8;
    /// <summary>The jump cache's epoch, in bits 48-63: a new one empties it.</summary>
    public const int Epoch = Jump + 8;
    public const int JumpBits = 18;

    /// <summary>The jump cache's hash multiplier (Fibonacci hashing: nearby and page-aliased pcs spread).</summary>
    public const ulong JumpHash = 0x9E3779B97F4A7C15;

    /// <summary>The jump cache entry of pc: the top bits of (pc / 4) * <see cref="JumpHash"/>.</summary>
    public static int JumpIndex(ulong pc) => (int)((pc >> 2) * JumpHash >> (64 - JumpBits));
    /// <summary>The exclusive monitor of translated code: the address its last load-exclusive read (~0: none), and the value.</summary>
    public const int ExAddr = Epoch + 8;
    public const int ExVal = ExAddr + 8;
    /// <summary>Counters for traces: methods entered, loops inside one.</summary>
    public const int Entries = ExVal + 8;
    /// <summary>
    /// The link generation: a native exit's link (<see cref="NativeCode.NewSlot"/>) holds while it
    /// equals the one the link was made in; anything that may end a jump cache entry moves it on.
    /// </summary>
    public const int LinkGen = Entries + 64;
    /// <summary>
    /// The arm64 code's stubs, called through these (a branch reaches 128 MiB, the arena is larger):
    /// the exit, the TLB miss of a read and of a write, and the <see cref="SimdFp"/> call.
    /// </summary>
    public const int A64Exit = LinkGen + 8;
    public const int A64Miss = A64Exit + 8;
    public const int A64MissW = A64Miss + 8;
    public const int A64Helper = A64MissW + 8;
    /// <summary>
    /// x64: set by an exit that is not linked yet to its link site's number plus one (a 32-bit word),
    /// for the dispatcher to link it to the code it runs next (<see cref="NativeCode.Link"/>).
    /// </summary>
    public const int LinkSite = A64Helper + 8;
    /// <summary>arm64: the stub a guarded region's entry leads to (<see cref="NativeCode.StaleStub"/>).</summary>
    public const int A64Stale = LinkSite + 8;
    /// <summary>x64: the host rsp of the native entry's bottom frame, and how far below it calls may push.</summary>
    public const int HostSp = A64Stale + 8;
    public const int HostLimit = HostSp + 8;
    /// <summary>The interpreter's zero register (zero; nothing writes it) and the word its forms write the zero register's results to (<see cref="BlockCpu.ZeroReg"/>).</summary>
    public const int LoopZero = HostLimit + 8;
    public const int LoopSink = LoopZero + 8;
    /// <summary>The interpreter's form its run of instructions not counted yet starts at.</summary>
    public const int LoopSeg = LoopSink + 8;
    /// <summary>
    /// The instructions this CPU has retired (kwemu's count, which CNTVCT_EL0 reads) plus the
    /// <see cref="Budget"/> translated code was entered with: less the budget left, and less what the
    /// block charged and has not run yet, it is the count at an instruction. On x64, where a region
    /// may charge the longest way through it at once, the count is an upper bound as the retired
    /// instructions are (<see cref="GuestJitStats.NativeInstructions"/>); it always grows.
    /// </summary>
    public const int Counter = LoopSeg + 8;
    /// <summary>
    /// The host's floating point status words as the native code's stubs keep them: the one of
    /// the entry and the exit (x64: MXCSR), and the one kept over a call into C#.
    /// </summary>
    public const int HostFp = Counter + 8;
    public const int HostFpKept = HostFp + 4;

    /// <summary>
    /// The TLB: <see cref="TlbSets"/> sets of {read tag, read page, write tag, write page}, indexed
    /// by the virtual page number of an access's first byte and tagged with that of its last (an
    /// access across two pages misses); page is the host address of the guest page, so that the
    /// host address of an access is it plus the guest address's offset in the page. Never the guest
    /// address plus something: a look-up mispredicted (Spectre variant 1) reaches no further than a
    /// page past a guest page's host address. A second way
    /// follows, which the translated code looks at when the first misses.
    /// </summary>
    public const int Tlb = 1024;
    public const int TlbBits = 12;
    public const int TlbSets = 1 << TlbBits;
    public const int TlbEntry = 32;
    public const int Tlb2 = Tlb + TlbSets * TlbEntry;
    /// <summary>
    /// The native code's page of each base register, as <see cref="StackVa"/> for sp: {guest
    /// address of the page (~0: none), its TLB page}, the read ones (x0-x30) then the write ones.
    /// </summary>
    public const int Pages = Tlb2 + TlbSets * TlbEntry;
    public const int PageLines = 64;
    public const int Size = Pages + PageLines * 16;

    /// <summary>
    /// x64 code in a shared arena's form (<see cref="NativeCode.Shared"/>): this CPU's x64 jump
    /// cache follows the state, at this offset from it, then its link slots
    /// (<see cref="NativeCode.CpuSlots"/>), so that code reaches both as [r15 + offset].
    /// </summary>
    public const int XJump = (Size + 63) & ~63;
    public const int Slots = XJump + (32 << JumpBits);
    public const int SlotBytes = NativeCode.SlotCount * 16;
    /// <summary>The state with those (the memory past the jump cache is only touched as slots are used).</summary>
    public const int SizeWithTables = Slots + SlotBytes;
}

/// <summary>Why a block returned.</summary>
internal static class Exit
{
    /// <summary>A branch: the block returns the guest pc to continue at.</summary>
    public const int Next = 0;
    /// <summary>The block's instructions do not fit the budget: it ran none, and returns its own pc.</summary>
    public const int Budget = 1;
    /// <summary>A load or store the TLB could not serve: kwemu runs the instruction at the pc returned.</summary>
    public const int Kwemu = 2;
    /// <summary>An SVC retired: the pc past it.</summary>
    public const int Syscall = 3;
}

/// <summary>Operations translated blocks call, where IL has no instruction for them.</summary>
internal static unsafe class BlockOps
{
    /// <summary>
    /// CAS (kind 9: compare s, new t) and the LSE atomics (kind 0 add, 1 clear, 2 eor, 3 set, 4 and 5
    /// signed maximum and minimum, 6 and 7 the unsigned ones, 8 swap:
    /// operand s) on size bytes at p, atomically: the old value, zero-extended.
    /// </summary>
    public static ulong Atomic(nint p, ulong s, ulong t, int size, int kind)
    {
        // For the maximum and minimum, both as size bytes extended to 64 bits.
        int up = 64 - (8 << size);
        if (kind is 4 or 5) s = (ulong)((long)(s << up) >> up);
        else if (kind is 6 or 7) s = s << up >> up;
        ulong New(ulong old, ulong s, int kind) => kind switch
        {
            0 => old + s,
            1 => old & ~s,
            2 => old ^ s,
            3 => old | s,
            4 => (ulong)Math.Max((long)(old << up) >> up, (long)s),
            5 => (ulong)Math.Min((long)(old << up) >> up, (long)s),
            6 => Math.Max(old, s),
            7 => Math.Min(old, s),
            _ => s,
        };
        switch (size)
        {
            case 0:
            {
                ref byte r = ref *(byte*)p;
                if (kind == 9) return Interlocked.CompareExchange(ref r, (byte)t, (byte)s);
                for (byte old = r; ;)
                {
                    byte seen = Interlocked.CompareExchange(ref r, (byte)New(old, s, kind), old);
                    if (seen == old) return old;
                    old = seen;
                }
            }
            case 1:
            {
                ref ushort r = ref *(ushort*)p;
                if (kind == 9) return Interlocked.CompareExchange(ref r, (ushort)t, (ushort)s);
                for (ushort old = r; ;)
                {
                    ushort seen = Interlocked.CompareExchange(ref r, (ushort)New(old, s, kind), old);
                    if (seen == old) return old;
                    old = seen;
                }
            }
            case 2:
            {
                ref uint r = ref *(uint*)p;
                if (kind == 9) return Interlocked.CompareExchange(ref r, (uint)t, (uint)s);
                for (uint old = r; ;)
                {
                    uint seen = Interlocked.CompareExchange(ref r, (uint)New(old, s, kind), old);
                    if (seen == old) return old;
                    old = seen;
                }
            }
            default:
            {
                ref ulong r = ref *(ulong*)p;
                if (kind == 9) return Interlocked.CompareExchange(ref r, t, s);
                for (ulong old = r; ;)
                {
                    ulong seen = Interlocked.CompareExchange(ref r, New(old, s, kind), old);
                    if (seen == old) return old;
                    old = seen;
                }
            }
        }
    }

    /// <summary>The code of what set the flags: sub, add or logic (0, 1, 2), 64 or 32 bits.</summary>
    public static int FlagKind(int op, bool is64) => 1 + 2 * op + (is64 ? 0 : 1);

    /// <summary>Makes the state's flags NZCV, and returns them.</summary>
    public static int LoadFlags(nint state)
    {
        byte* s = (byte*)state;
        int kind = *(int*)(s + StateLayout.FlagKind);
        if (kind != 0)
        {
            *(uint*)(s + StateLayout.Nzcv) = Nzcv(kind, *(ulong*)(s + StateLayout.FlagA), *(ulong*)(s + StateLayout.FlagB));
            *(int*)(s + StateLayout.FlagKind) = 0;
        }
        return *(int*)(s + StateLayout.Nzcv);
    }

    private static uint Nzcv(int kind, ulong a, ulong b)
    {
        int op = (kind - 1) >> 1;
        bool is64 = (kind & 1) == 1;
        int top = is64 ? 63 : 31;
        // 32-bit kinds: the operands' low halves (x64 code stores the whole registers).
        if (!is64)
        {
            a = (uint)a;
            b = (uint)b;
        }
        ulong r = op switch { 0 => a - b, 1 => a + b, _ => a };
        uint n = (uint)(r >> top) & 1;
        uint z = (is64 ? r : (uint)r) == 0 ? 1u : 0u;
        uint c = 0, v = 0;
        if (op == 0)
        {
            c = a >= b ? 1u : 0u;
            v = (uint)(((a ^ b) & (a ^ r)) >> top) & 1;
        }
        else if (op == 1)
        {
            c = is64 ? (r < a ? 1u : 0u) : (uint)(r >> 32) & 1;
            v = (uint)((~(a ^ b) & (a ^ r)) >> top) & 1;
        }
        return n << 31 | z << 30 | c << 29 | v << 28;
    }

    // ---- SIMD: the V registers in struct kw_regs, 16 bytes each -------------------

    private static ulong* V(nint v, int r) => (ulong*)(v + 16 * r);

    public static void DupGen(nint v, int d, ulong x, int esize, bool q)
    {
        ulong r = esize switch
        {
            1 => (byte)x * 0x0101010101010101UL,
            2 => (ushort)x * 0x0001000100010001UL,
            4 => (uint)x * 0x0000000100000001UL,
            _ => x,
        };
        var p = V(v, d);
        p[0] = r;
        p[1] = q ? r : 0;
    }

    public static void MovImm(nint v, int d, ulong imm, bool q, int mode)
    {
        var p = V(v, d);
        switch (mode)
        {
            case 0:
                p[0] = imm;
                p[1] = q ? imm : 0;
                break;
            case 1:
                p[0] |= imm;
                p[1] = q ? p[1] | imm : 0;
                break;
            default:
                p[0] &= ~imm;
                p[1] = q ? p[1] & ~imm : 0;
                break;
        }
    }

    public static ulong Umov(nint v, int n, int index, int esize)
    {
        byte* p = (byte*)(v + 16 * n + index * esize);
        return esize switch { 1 => *p, 2 => *(ushort*)p, 4 => *(uint*)p, _ => *(ulong*)p };
    }

    public static void InsGen(nint v, int d, int index, int esize, ulong x)
    {
        byte* p = (byte*)(v + 16 * d + index * esize);
        switch (esize)
        {
            case 1: *p = (byte)x; break;
            case 2: *(ushort*)p = (ushort)x; break;
            case 4: *(uint*)p = (uint)x; break;
            default: *(ulong*)p = x; break;
        }
    }

    public static void Logic(nint v, int d, int n, int m, int op, bool q)
    {
        ulong* pd = V(v, d), pn = V(v, n), pm = V(v, m);
        for (int k = 0; k < 2; k++)
        {
            ulong a = pn[k], b = pm[k], c = pd[k];
            pd[k] = op switch
            {
                0 => a & b,
                1 => a & ~b,
                2 => a | b,
                3 => a | ~b,
                4 => a ^ b,
                5 => (c & a) | (~c & b),
                6 => (c & ~b) | (a & b),
                _ => (c & b) | (a & ~b),
            };
        }
        if (!q) pd[1] = 0;
    }

    public static void CmEq(nint v, int d, int n, int m, int esize, bool q, bool zero)
    {
        var a = *(System.Runtime.Intrinsics.Vector128<byte>*)V(v, n);
        var b = zero ? default : *(System.Runtime.Intrinsics.Vector128<byte>*)V(v, m);
        var r = esize switch
        {
            1 => System.Runtime.Intrinsics.Vector128.Equals(a, b),
            2 => System.Runtime.Intrinsics.Vector128.Equals(a.AsUInt16(), b.AsUInt16()).AsByte(),
            4 => System.Runtime.Intrinsics.Vector128.Equals(a.AsUInt32(), b.AsUInt32()).AsByte(),
            _ => System.Runtime.Intrinsics.Vector128.Equals(a.AsUInt64(), b.AsUInt64()).AsByte(),
        };
        *(System.Runtime.Intrinsics.Vector128<byte>*)V(v, d) = r;
        if (!q) V(v, d)[1] = 0;
    }

    /// <summary>FMOV Dd/Sd/Vd.D[1], Rn: Dd and Sd clear the rest of the register.</summary>
    public static void FmovTo(nint v, int d, ulong x, int esize, int index)
    {
        var p = V(v, d);
        if (index == 1)
        {
            p[1] = x;
            return;
        }
        p[0] = esize == 4 ? (uint)x : x;
        p[1] = 0;
    }

    public static ulong FmovFrom(nint v, int n, int esize, int index)
    {
        var p = V(v, n);
        return index == 1 ? p[1] : esize == 4 ? (uint)p[0] : p[0];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Udiv(ulong a, ulong b) => b == 0 ? 0 : a / b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Sdiv64(ulong a, ulong b) => b == 0 ? 0 : (long)b == -1 ? 0 - a : (ulong)((long)a / (long)b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Sdiv32(ulong a, ulong b) => (uint)b == 0 ? 0 : (int)b == -1 ? (uint)(0 - (uint)a) : (uint)((int)a / (int)b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Ror64(ulong a, ulong b) => BitOperations.RotateRight(a, (int)(b & 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Ror32(ulong a, ulong b) => BitOperations.RotateRight((uint)a, (int)(b & 31));

    public static ulong Rbit64(ulong v)
    {
        v = (v >> 1 & 0x5555555555555555) | (v & 0x5555555555555555) << 1;
        v = (v >> 2 & 0x3333333333333333) | (v & 0x3333333333333333) << 2;
        v = (v >> 4 & 0x0f0f0f0f0f0f0f0f) | (v & 0x0f0f0f0f0f0f0f0f) << 4;
        return BinaryPrimitives.ReverseEndianness(v);
    }

    public static ulong Rbit32(ulong v) => Rbit64(v) >> 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Rev16(ulong v) => (v >> 8 & 0x00ff00ff00ff00ff) | (v & 0x00ff00ff00ff00ff) << 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Rev32x(ulong v) => BitOperations.RotateRight(BinaryPrimitives.ReverseEndianness(v), 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Rev32(ulong v) => BinaryPrimitives.ReverseEndianness((uint)v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Rev64(ulong v) => BinaryPrimitives.ReverseEndianness(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Clz64(ulong v) => (ulong)BitOperations.LeadingZeroCount(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Clz32(ulong v) => (ulong)BitOperations.LeadingZeroCount((uint)v);

    /// <summary>CLS: the bits after the sign bit that equal it (the leading zeros of x&lt;63:1&gt; ^ x&lt;62:0&gt;).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Cls64(ulong v) => (ulong)BitOperations.LeadingZeroCount(v ^ v << 1 | 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Cls32(ulong v)
    {
        uint x = (uint)v;
        return (ulong)BitOperations.LeadingZeroCount(x ^ x << 1 | 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Smulh(ulong a, ulong b) => (ulong)Math.BigMul((long)a, (long)b, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Umulh(ulong a, ulong b) => Math.BigMul(a, b, out _);

    /// <summary>The architecture's AddWithCarry, for ADCS and SBCS (b already inverted for SBCS): the result, and NZCV.</summary>
    public static ulong AddWithCarry(ulong a, ulong b, int nzcvIn, bool is64, ref int nzcv)
    {
        ulong c = (ulong)((uint)nzcvIn >> 29 & 1);
        ulong r;
        uint n, z, cf, v;
        if (is64)
        {
            r = a + b + c;
            cf = r < a || c == 1 && r == a ? 1u : 0u;
            v = (uint)((~(a ^ b) & (a ^ r)) >> 63);
            n = (uint)(r >> 63);
            z = r == 0 ? 1u : 0u;
        }
        else
        {
            a = (uint)a;
            b = (uint)b;
            ulong s = a + b + c;
            r = (uint)s;
            cf = (uint)(s >> 32) & 1;
            v = (uint)((~(a ^ b) & (a ^ r)) >> 31) & 1;
            n = (uint)(r >> 31);
            z = r == 0 ? 1u : 0u;
        }
        nzcv = (int)(n << 31 | z << 30 | cf << 29 | v << 28);
        return r;
    }
}
