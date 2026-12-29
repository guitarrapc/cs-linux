using System.Runtime.CompilerServices;
namespace CsLinux.Jit.Block;

/// <summary>What the block translator does with a guest instruction.</summary>
internal enum Op : byte
{
    /// <summary>kwemu runs it: everything not recognized exactly below (floating point, SIMD, atomics, exclusives, system registers, ...).</summary>
    Fallback,
    Nop,
    AddSubImm,
    LogicImm,
    MovWide,
    Bitfield,
    Extract,
    Adr,
    LogicReg,
    AddSubReg,
    AddSubExt,
    AddSubCarry,
    CondCompare,
    CondSelect,
    DataProc2,
    DataProc1,
    DataProc3,
    B,
    BCond,
    CB,
    TB,
    BR,
    Svc,
    Mrs,
    Msr,
    DcZva,
    LoadStore,
    /// <summary>The SIMD&amp;FP moves and logic of <see cref="SimdOp"/>.</summary>
    Simd,
}

/// <summary>The SIMD&amp;FP instructions translated (helpers on the V registers in struct kw_regs).</summary>
internal enum SimdOp : byte
{
    None,
    /// <summary>DUP Vd.T, Rn.</summary>
    DupGen,
    /// <summary>MOVI, MVNI, ORR and BIC (vector, immediate): <see cref="Insn.Const"/> per 64 bits, <see cref="Insn.Mode2"/> 0 set, 1 OR, 2 AND NOT.</summary>
    MovImm,
    /// <summary>UMOV Rd, Vn.T[i].</summary>
    Umov,
    /// <summary>INS Vd.T[i], Rn.</summary>
    InsGen,
    /// <summary>AND, BIC, ORR, ORN, EOR, BSL, BIT, BIF (vector).</summary>
    Logic,
    /// <summary>CMEQ (register) and CMEQ (zero).</summary>
    CmEq,
    /// <summary>FMOV between a general register and Dd, Sd or Vd.D[1].</summary>
    FmovTo,
    FmovFrom,
    /// <summary>Run by <see cref="SimdFp"/> (<see cref="Insn.Hop"/>), with the general registers and flags it names.</summary>
    Helper,
}

/// <summary>Addressing modes of loads and stores.</summary>
internal enum Mode : byte
{
    Offset,
    Pre,
    Post,
    Reg,
    Literal,
}

/// <summary>A decoded guest instruction: the operation, and the fields of loads, stores and branches.</summary>
// Auto layout: the fields sorted by size take 64 bytes, where their order here took 80 (padding
// after the byte fields). Nothing reads an Insn as bytes.
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal struct Insn
{
    public uint W;
    public Op Op;

    // Loads and stores.
    public bool Load, Pair, Simd;
    /// <summary>log2 of the bytes one register accesses.</summary>
    public int Size { readonly get => _size; set => _size = (byte)value; }
    /// <summary>Loads: 0 zero-extends, 32 or 64 sign-extends to that many bits.</summary>
    public int Sext { readonly get => _sext; set => _sext = (byte)value; }
    public Mode Mode;
    public long Imm;
    public int Rt { readonly get => _rt; set => _rt = (byte)value; }
    public int Rt2 { readonly get => _rt2; set => _rt2 = (byte)value; }
    public int Rn { readonly get => _rn; set => _rn = (byte)value; }
    public int Rm { readonly get => _rm; set => _rm = (byte)value; }
    public int Option { readonly get => _option; set => _option = (byte)value; }
    public int Amount { readonly get => _amount; set => _amount = (byte)value; }

    /// <summary>LD1/ST1 (multiple structures): the V registers Rt, Rt+1, ... (modulo 32) it moves; 0 for any other.</summary>
    public int Count { readonly get => _count; set => _count = (byte)value; }

    /// <summary>
    /// LD2-LD4/ST2-ST4 (multiple structures): the elements per structure; the single-structure forms
    /// (<see cref="Lanes"/>) set it too, 1-4. 0 for any other (LD1/ST1 multiple included).
    /// </summary>
    public int Selem { readonly get => _selem; set => _selem = (byte)value; }

    /// <summary>A single-structure form: one lane (<see cref="Index"/>) of each register, or all of them (<see cref="Rep"/>, LDnR).</summary>
    public bool Lanes, Rep;

    /// <summary>A post-indexed LD1/ST1 that adds register <see cref="Rm"/>, not <see cref="Imm"/>.</summary>
    public bool PostRm;

    /// <summary>The registers a load or store moves: one, two for a pair, or <see cref="Count"/>.</summary>
    public readonly int Regs => Count != 0 ? Count : Pair ? 2 : 1;

    /// <summary>The k-th register of <see cref="Regs"/>.</summary>
    public readonly int Reg(int k) => k == 0 ? Rt : Count != 0 ? (Rt + k) & 31 : Rt2;

    /// <summary>Branches, ADR and literal loads: the target relative to the instruction (ADRP: to its page).</summary>
    public long Off;

    /// <summary>
    /// Loads and stores: 1 exclusive (LDXR, STXR and their acquire/release forms, with status register
    /// <see cref="Rs"/>), 2 load-acquire or store-release, 3 CAS (compare and old value in Rs, new in
    /// Rt), 4 an LSE atomic (LDADD, LDCLR, LDEOR, LDSET or SWP by <see cref="Mode2"/> 0, 1, 2, 3, 8:
    /// operand Rs, old value to Rt).
    /// </summary>
    public int Excl { readonly get => _excl; set => _excl = (byte)value; }
    public int Rs { readonly get => _rs; set => _rs = (byte)value; }

    // SIMD: the operation, element size in bytes, index, Q (128 bits), and a mode.
    public SimdOp Sop;
    public int Esize { readonly get => _esize; set => _esize = (byte)value; }
    public int Index { readonly get => _index; set => _index = (byte)value; }
    public int Mode2 { readonly get => _mode2; set => _mode2 = (byte)value; }
    public bool Q;

    /// <summary>
    /// <see cref="SimdOp.Helper"/>: the group, the general registers it reads (a mask, never sp), the
    /// one it writes (-1: none) and whether it reads or writes NZCV (<see cref="SimdFp.ReadsFlags"/>).
    /// </summary>
    public Hop Hop;
    public uint XRead;
    public sbyte XWrite;
    public byte HFlags;

    /// <summary>MRS/MSR: 1 TPIDR_EL0, 2 NZCV, 3 a constant (<see cref="Const"/>), 4 FPCR, 5 CNTVCT_EL0 (<see cref="StateLayout.Counter"/>); the last two read only.</summary>
    public int Sys { readonly get => _sys; set => _sys = (byte)value; }
    public ulong Const;

    // Small fields as bytes (the properties above): a region's blocks hold many of these, and the
    // guest thread allocates them for every block it decodes.
    private byte _size, _sext, _rt, _rt2, _rn, _rm, _option, _amount, _count, _selem, _excl, _rs, _esize, _index, _mode2, _sys;

    /// <summary>The instruction may write memory: a store, or DC ZVA.</summary>
    public readonly bool Stores => Op == Op.DcZva || Op == Op.LoadStore && !Load;

    /// <summary>The instruction ends a block: a branch or SVC.</summary>
    public readonly bool EndsBlock => Op is Op.B or Op.BCond or Op.CB or Op.TB or Op.BR or Op.Svc;
}

/// <summary>
/// The guest's A64 instructions the block translator runs itself (go-linux's internal/translate,
/// decode.go). The guest is ARMv8.0-A at EL0: only encodings recognized exactly are translated;
/// everything else, including what kwemu raises an illegal instruction for, is left to kwemu.
/// </summary>
internal static class A64
{
    /// <summary>
    /// CSLINUX_BBJIT_GROUP: the most bytes a group of accesses (<see cref="Group"/>) spans (0: no
    /// groups).
    /// </summary>
    public static readonly int MaxGroupSpan = int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_GROUP"), out int g) && g >= 0 ? Math.Min(g, 1024) : 256;

    /// <summary>A plain access of general registers (no exclusive, ordered, SIMD or structure access).</summary>
    public static bool Plain(Insn i) => i.Op == Op.LoadStore && i.Excl == 0 && !i.Simd && i.Selem == 0 && i.Count == 0 && !i.PostRm;

    /// <summary>
    /// Whether the access at k starts a group: loads, or stores, of general registers one after
    /// another in the block, through one base register that none of them writes but the last
    /// (and the first, by write-back), within <see cref="MaxGroupSpan"/> bytes. end: the group's
    /// last instruction; lo and hi: the bytes the group spans, from the first's address. The
    /// emitters look the first's bytes up, test that the group's lie in the page found (else the
    /// first runs alone and the block is left after it), and take the others' offsets in that
    /// page from the base register, with no look-up of their own.
    /// </summary>
    public static bool Group(Insn[] insns, int k, out int end, out int lo, out int hi)
    {
        var i = insns[k];
        end = -1;
        lo = 0;
        hi = i.Regs << i.Size;
        if (MaxGroupSpan == 0 || !Plain(i) || i.Mode is not (Mode.Offset or Mode.Pre or Mode.Post)) return false;
        if (i.Load && i.Rn != 31 && (i.Rt == i.Rn || i.Pair && i.Rt2 == i.Rn)) return false;
        // The others' addresses from the first's: the base register's value after the first, plus their offsets.
        long from = i.Mode switch { Mode.Offset => -i.Imm, Mode.Pre => 0, _ => i.Imm };
        for (int j = k + 1; j < insns.Length; j++)
        {
            var m = insns[j];
            if (!Plain(m) || m.Mode != Mode.Offset || m.Load != i.Load || m.Rn != i.Rn) break;
            long d = from + m.Imm, e = d + (m.Regs << m.Size);
            long nlo = Math.Min(lo, d), nhi = Math.Max(hi, e);
            if (nhi - nlo > MaxGroupSpan) break;
            (lo, hi, end) = ((int)nlo, (int)nhi, j);
            // A load of the base register ends the group (its own address is the old base's).
            if (m.Load && i.Rn != 31 && (m.Rt == i.Rn || m.Pair && m.Rt2 == i.Rn)) break;
        }
        return end > k;
    }

    /// <summary>Values kwemu gives EL0 for CTR_EL0 and DCZID_EL0.</summary>
    public const ulong KwemuCtr = 0x8444c004, KwemuDczid = 4;

    /// <summary>
    /// An address without its top byte (TBI0: bits 56-63 are a tag where bit 55 is clear), as
    /// kwemu takes BR, BLR, RET and the pc it starts at since KW_ABI_VERSION 7 (OCaml 5 tags
    /// return addresses with bit 60), and data addresses since linuxwasm2cs's kernel patches
    /// (Android's allocator tags every heap pointer).
    /// </summary>
    public static ulong Untag(ulong t) => t & (ulong)((long)(t << 8) >> 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Bits(uint w, int hi, int lo) => (w >> lo) & (uint)((1UL << (hi - lo + 1)) - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Sext(ulong v, int n) => (long)(v << (64 - n)) >> (64 - n);

    public static Insn Decode(uint w)
    {
        var i = new Insn { W = w };
        if ((w & 0x1c000000) == 0x10000000) DecodeDPImm(ref i);
        else if ((w & 0x1c000000) == 0x14000000) DecodeBranchSys(ref i);
        else if ((w & 0x0a000000) == 0x08000000) DecodeLoadStore(ref i);
        else if ((w & 0x0e000000) == 0x0a000000) DecodeDPReg(ref i);
        else if ((w & 0x0e000000) == 0x0e000000) DecodeSimd(ref i);
        if (i.Op == Op.Fallback) SimdFp.Classify(w, ref i);
        return i;
    }

    private static void DecodeDPImm(ref Insn i)
    {
        uint w = i.W, sf = Bits(w, 31, 31);
        switch (Bits(w, 25, 23))
        {
            case 0:
            case 1:
            {
                ulong imm = (ulong)Bits(w, 23, 5) << 2 | Bits(w, 30, 29);
                i.Op = Op.Adr;
                i.Off = sf == 1 ? Sext(imm, 21) << 12 : Sext(imm, 21);
                break;
            }
            case 2:
                i.Op = Op.AddSubImm;
                break;
            case 4:
            {
                uint n = Bits(w, 22, 22);
                if (sf == 0 && n == 1) return;
                if (!BitMasks(n, Bits(w, 15, 10), Bits(w, 21, 16), true, sf == 1 ? 64 : 32, out _, out _)) return;
                i.Op = Op.LogicImm;
                break;
            }
            case 5:
            {
                uint opc = Bits(w, 30, 29);
                if (opc == 1 || sf == 0 && Bits(w, 22, 21) >= 2) return;
                i.Op = Op.MovWide;
                break;
            }
            case 6:
            {
                uint opc = Bits(w, 30, 29), n = Bits(w, 22, 22);
                if (opc == 3 || n != sf || sf == 0 && (Bits(w, 21, 21) == 1 || Bits(w, 15, 15) == 1)) return;
                if (!BitMasks(n, Bits(w, 15, 10), Bits(w, 21, 16), false, sf == 1 ? 64 : 32, out _, out _)) return;
                i.Op = Op.Bitfield;
                break;
            }
            case 7:
                if (Bits(w, 30, 29) != 0 || Bits(w, 21, 21) != 0 || Bits(w, 22, 22) != sf || sf == 0 && Bits(w, 15, 15) == 1) return;
                i.Op = Op.Extract;
                break;
        }
    }

    /// <summary>
    /// The architecture's DecodeBitMasks: false where it is UNDEFINED. wmask and tmask are
    /// replicated to datasize bits.
    /// </summary>
    public static bool BitMasks(uint n, uint imms, uint immr, bool immediate, int datasize, out ulong wmask, out ulong tmask)
    {
        wmask = tmask = 0;
        uint v = n << 6 | (~imms & 0x3f);
        if (v == 0) return false;
        int len = 31 - System.Numerics.BitOperations.LeadingZeroCount(v);
        if (len < 1 || datasize == 32 && len > 5) return false;
        uint levels = (1u << len) - 1;
        if (immediate && (imms & levels) == levels) return false;
        uint s = imms & levels, r = immr & levels;
        uint d = (s - r) & levels;
        int esize = 1 << len;
        ulong welem = Ones((int)s + 1), telem = Ones((int)d + 1);
        // ROR(welem, r) within esize bits.
        ulong emask = Ones(esize);
        ulong rot = r == 0 ? welem : ((welem >> (int)r) | (welem << (esize - (int)r))) & emask;
        wmask = Replicate(rot, esize, datasize);
        tmask = Replicate(telem, esize, datasize);
        return true;
    }

    private static ulong Ones(int k) => k >= 64 ? ulong.MaxValue : (1UL << k) - 1;

    private static ulong Replicate(ulong e, int esize, int datasize)
    {
        ulong r = 0;
        for (int p = 0; p < datasize; p += esize) r |= e << p;
        return r;
    }

    private static void DecodeDPReg(ref Insn i)
    {
        uint w = i.W, sf = Bits(w, 31, 31), op1 = Bits(w, 28, 28), op2 = Bits(w, 24, 21);
        if (op1 == 0)
        {
            if ((op2 & 8) == 0)
            {
                if (sf == 0 && Bits(w, 15, 15) == 1) return;
                i.Op = Op.LogicReg;
                return;
            }
            if ((op2 & 1) == 0)
            {
                if (Bits(w, 23, 22) == 3 || sf == 0 && Bits(w, 15, 15) == 1) return;
                i.Op = Op.AddSubReg;
                return;
            }
            if (Bits(w, 23, 22) != 0 || Bits(w, 12, 10) > 4) return;
            i.Op = Op.AddSubExt;
            return;
        }
        if (op2 == 0)
        {
            if (Bits(w, 15, 10) != 0) return;
            i.Op = Op.AddSubCarry;
        }
        else if (op2 == 2)
        {
            if (Bits(w, 29, 29) != 1 || Bits(w, 10, 10) != 0 || Bits(w, 4, 4) != 0) return;
            i.Op = Op.CondCompare;
        }
        else if (op2 == 4)
        {
            if (Bits(w, 29, 29) != 0 || Bits(w, 11, 11) != 0) return;
            i.Op = Op.CondSelect;
        }
        else if (op2 == 6)
        {
            if (Bits(w, 29, 29) != 0) return;
            uint opcode = Bits(w, 15, 10);
            if (Bits(w, 30, 30) == 0)
            {
                if (opcode is 2 or 3 or 8 or 9 or 10 or 11) i.Op = Op.DataProc2;
                return;
            }
            if (Bits(w, 20, 16) != 0) return;
            if (opcode <= 2 || opcode == 4 || opcode == 5 || opcode == 3 && sf == 1) i.Op = Op.DataProc1;
        }
        else if ((op2 & 8) != 0)
        {
            if (Bits(w, 30, 29) != 0) return;
            uint op31 = Bits(w, 23, 21), o0 = Bits(w, 15, 15);
            if (op31 == 0
                || sf == 1 && (op31 == 1 || op31 == 5)
                || sf == 1 && (op31 == 2 || op31 == 6) && o0 == 0 && Bits(w, 14, 10) == 31)
                i.Op = Op.DataProc3;
        }
    }

    private static void DecodeBranchSys(ref Insn i)
    {
        uint w = i.W;
        if ((w & 0x7c000000) == 0x14000000)
        {
            i.Op = Op.B;
            i.Off = Sext((ulong)Bits(w, 25, 0) << 2, 28);
        }
        else if ((w & 0x7e000000) == 0x34000000)
        {
            i.Op = Op.CB;
            i.Rt = (int)Bits(w, 4, 0);
            i.Off = Sext((ulong)Bits(w, 23, 5) << 2, 21);
        }
        else if ((w & 0x7e000000) == 0x36000000)
        {
            i.Op = Op.TB;
            i.Rt = (int)Bits(w, 4, 0);
            i.Off = Sext((ulong)Bits(w, 18, 5) << 2, 16);
        }
        else if ((w & 0xff000010) == 0x54000000)
        {
            i.Op = Op.BCond;
            i.Off = Sext((ulong)Bits(w, 23, 5) << 2, 21);
        }
        else if ((w & 0xff00001f) == 0xd4000001 && Bits(w, 23, 21) == 0)
        {
            i.Op = Op.Svc;
        }
        else if ((w & 0xfe000000) == 0xd6000000)
        {
            if ((w & 0x001ffc1f) != 0x001f0000) return;
            if (Bits(w, 24, 21) > 2) return;
            i.Op = Op.BR;
            i.Rn = (int)Bits(w, 9, 5);
        }
        else if ((w & 0xffc00000) == 0xd5000000)
        {
            DecodeSystem(ref i);
        }
    }

    private static void DecodeSystem(ref Insn i)
    {
        uint w = i.W, l = Bits(w, 21, 21), op0 = Bits(w, 20, 19), op1 = Bits(w, 18, 16), crn = Bits(w, 15, 12), crm = Bits(w, 11, 8), op2 = Bits(w, 7, 5), rt = Bits(w, 4, 0);
        switch (op0)
        {
            case 0:
                if (l == 1 || op1 != 3 || rt != 31) return;
                if (crn == 2 || crn == 3 && op2 is 4 or 5 or 6) i.Op = Op.Nop;
                break;
            case 1:
                if (l == 0 && op1 == 3 && crn == 7 && crm == 4 && op2 == 1)
                {
                    i.Op = Op.DcZva;
                    i.Rt = (int)rt;
                }
                else if (l == 0 && op1 == 3 && crn == 7 && crm is 10 or 11 or 14 && op2 == 1)
                {
                    i.Op = Op.Nop; // DC CVAC, CVAU, CIVAC: memory is coherent (IC IVAU stays with kwemu)
                }
                break;
            case 3:
                if (op1 == 3 && crn == 13 && crm == 0 && op2 == 2) i.Sys = 1;
                else if (op1 == 3 && crn == 4 && crm == 2 && op2 == 0) i.Sys = 2;
                else if (l == 1 && op1 == 3 && crn == 4 && crm == 4 && op2 == 0) i.Sys = 4; // MRS FPCR (MSR stays with kwemu)
                else if (l == 1 && op1 == 3 && crn == 0 && crm == 0 && op2 == 1) (i.Sys, i.Const) = (3, KwemuCtr);
                else if (l == 1 && op1 == 3 && crn == 0 && crm == 0 && op2 == 7) (i.Sys, i.Const) = (3, KwemuDczid);
                else if (l == 1 && op1 == 3 && crn == 14 && crm == 0 && op2 == 2) i.Sys = 5; // MRS CNTVCT_EL0
                else return;
                i.Rt = (int)rt;
                i.Op = l == 1 ? Op.Mrs : Op.Msr;
                break;
        }
    }

    private static void DecodeLoadStore(ref Insn i)
    {
        uint w = i.W;
        if ((w & 0xbf800000) is 0x0c000000 or 0x0c800000)
        {
            DecodeMultiple(ref i);
            return;
        }
        if ((w & 0xbf800000) is 0x0d000000 or 0x0d800000)
        {
            DecodeSingleStructure(ref i);
            return;
        }
        if ((w & 0x3b000000) == 0x18000000)
        {
            i.Rt = (int)Bits(w, 4, 0);
            i.Off = Sext((ulong)Bits(w, 23, 5) << 2, 21);
            i.Mode = Mode.Literal;
            i.Load = true;
            uint opc = Bits(w, 31, 30);
            if (Bits(w, 26, 26) == 1)
            {
                if (opc == 3) return;
                i.Simd = true;
                i.Size = opc == 2 ? 4 : (int)opc + 2;
            }
            else
            {
                if (opc == 3)
                {
                    i.Op = Op.Nop; // PRFM
                    return;
                }
                i.Size = opc == 1 ? 3 : 2;
                if (opc == 2) i.Sext = 64;
            }
            i.Op = Op.LoadStore;
        }
        else if ((w & 0x3f000000) == 0x08000000) DecodeExclusive(ref i);
        else if ((w & 0x3f200c00) == 0x38200000) DecodeAtomic(ref i);
        else if ((w & 0x38000000) == 0x28000000) DecodePair(ref i);
        else if ((w & 0x3b000000) == 0x38000000 || (w & 0x3b000000) == 0x39000000) DecodeSingle(ref i);
    }

    /// <summary>
    /// LD1 and ST1 (multiple structures) of 1-4 registers, without offset or post-indexed by the bytes
    /// moved or a register: the bytes in order, whatever the element size (the guest is little-endian).
    /// The interleaving LD2-LD4 and ST2-ST4 stay with kwemu.
    /// </summary>
    private static void DecodeMultiple(ref Insn i)
    {
        uint w = i.W;
        bool post = Bits(w, 23, 23) == 1;
        int rm = (int)Bits(w, 20, 16);
        if (Bits(w, 21, 21) != 0 || !post && rm != 0) return;
        uint opcode = Bits(w, 15, 12);
        int count = opcode switch { 7 => 1, 10 => 2, 6 => 3, 2 => 4, 0 => 4, 4 => 3, 8 => 2, _ => 0 };
        if (count == 0) return;
        if (opcode is 0 or 4 or 8)
        {
            // LD2-LD4, ST2-ST4: interleaved; 64-bit vectors of doublewords are reserved.
            if (Bits(w, 30, 30) == 0 && Bits(w, 11, 10) == 3) return;
            i.Selem = count;
            i.Esize = 1 << (int)Bits(w, 11, 10);
        }
        i.Simd = true;
        i.Load = Bits(w, 22, 22) == 1;
        i.Size = Bits(w, 30, 30) == 1 ? 4 : 3;
        i.Count = count;
        i.Rt = (int)Bits(w, 4, 0);
        i.Rn = (int)Bits(w, 9, 5);
        i.Mode = post ? Mode.Post : Mode.Offset;
        if (post && rm != 31)
        {
            i.PostRm = true;
            i.Rm = rm;
        }
        else if (post)
        {
            i.Imm = count << i.Size;
        }
        i.Op = Op.LoadStore;
    }

    /// <summary>
    /// LD1-LD4 and ST1-ST4 (single structure: one lane of each register) and LD1R-LD4R (to all lanes),
    /// without offset or post-indexed by the bytes moved or a register.
    /// </summary>
    private static void DecodeSingleStructure(ref Insn i)
    {
        uint w = i.W;
        bool post = Bits(w, 23, 23) == 1, load = Bits(w, 22, 22) == 1;
        int rm = (int)Bits(w, 20, 16);
        if (!post && rm != 0) return;
        uint opcode = Bits(w, 15, 13), s = Bits(w, 12, 12), size = Bits(w, 11, 10), q = Bits(w, 30, 30);
        int selem = (int)((opcode & 1) << 1 | Bits(w, 21, 21)) + 1;
        int es, index = 0;
        bool rep = false;
        switch (opcode >> 1)
        {
            case 0:
                es = 1;
                index = (int)(q << 3 | s << 2 | size);
                break;
            case 1:
                if ((size & 1) != 0) return;
                es = 2;
                index = (int)(q << 2 | s << 1 | size >> 1);
                break;
            case 2:
                if (size == 0)
                {
                    es = 4;
                    index = (int)(q << 1 | s);
                }
                else if (size == 1 && s == 0)
                {
                    es = 8;
                    index = (int)q;
                }
                else return;
                break;
            default:
                if (!load || s != 0) return;
                es = 1 << (int)size;
                rep = true;
                break;
        }
        i.Simd = true;
        i.Load = load;
        i.Lanes = true;
        i.Rep = rep;
        i.Selem = selem;
        i.Count = selem;
        i.Esize = es;
        i.Index = index;
        i.Q = q == 1;
        i.Size = System.Numerics.BitOperations.Log2((uint)es);
        i.Rt = (int)Bits(w, 4, 0);
        i.Rn = (int)Bits(w, 9, 5);
        i.Mode = post ? Mode.Post : Mode.Offset;
        if (post && rm != 31)
        {
            i.PostRm = true;
            i.Rm = rm;
        }
        else if (post)
        {
            i.Imm = selem * es;
        }
        i.Op = Op.LoadStore;
    }

    /// <summary>
    /// The element moves of an interleaving or single-structure load or store (<see cref="Insn.Selem"/>):
    /// the register, the byte offset in the V register file and the one in memory, each of
    /// <see cref="Insn.Esize"/> bytes. Loads of whole 64-bit vectors also zero the upper halves (<see cref="ZeroUpper"/>).
    /// </summary>
    public static List<(int Reg, int VOff, int MOff)> StructMoves(in Insn i)
    {
        var m = new List<(int, int, int)>();
        int es = i.Esize;
        if (i.Lanes)
        {
            int lanes = i.Rep ? (i.Q ? 16 : 8) / es : 1;
            for (int s = 0; s < i.Selem; s++)
            {
                int reg = (i.Rt + s) & 31;
                for (int e = 0; e < lanes; e++) m.Add((reg, 16 * reg + (i.Rep ? e : i.Index) * es, s * es));
            }
            return m;
        }
        int elements = (1 << i.Size) / es;
        for (int e = 0; e < elements; e++)
            for (int s = 0; s < i.Selem; s++)
            {
                int reg = (i.Rt + s) & 31;
                m.Add((reg, 16 * reg + e * es, (e * i.Selem + s) * es));
            }
        return m;
    }

    /// <summary>Whether a structure load zeroes the upper 64 bits of its registers (64-bit vectors, whole).</summary>
    public static bool ZeroUpper(in Insn i) => i.Load && (!i.Lanes || i.Rep) && !(i.Lanes ? i.Q : i.Size == 4);

    /// <summary>LDXR, LDAXR, STXR, STLXR, LDAR, STLR (single register); pairs and ARMv8.1 forms stay with kwemu.</summary>
    private static void DecodeExclusive(ref Insn i)
    {
        uint w = i.W, o2 = Bits(w, 23, 23), l = Bits(w, 22, 22), o1 = Bits(w, 21, 21), o0 = Bits(w, 15, 15);
        int rs = (int)Bits(w, 20, 16), rt2 = (int)Bits(w, 14, 10);
        if (o2 == 1 && o1 == 1 && rt2 == 31)
        {
            // CAS, CASA, CASL, CASAL (ARMv8.1 LSE), any size.
            i.Rt = (int)Bits(w, 4, 0);
            i.Rn = (int)Bits(w, 9, 5);
            i.Rs = rs;
            i.Size = (int)Bits(w, 31, 30);
            i.Excl = 3;
            i.Op = Op.LoadStore;
            return;
        }
        if (o1 != 0 || rt2 != 31) return;
        i.Rt = (int)Bits(w, 4, 0);
        i.Rn = (int)Bits(w, 9, 5);
        i.Size = (int)Bits(w, 31, 30);
        i.Load = l == 1;
        i.Mode = Mode.Offset;
        if (o2 == 1)
        {
            if (o0 != 1 || rs != 31) return; // LDLAR/STLLR (ARMv8.1)
            i.Excl = 2;
        }
        else
        {
            if (i.Load)
            {
                if (rs != 31) return;
            }
            else if (rs == i.Rt || rs == i.Rn && i.Rn != 31)
            {
                return; // CONSTRAINED UNPREDICTABLE
            }
            i.Excl = 1;
            i.Rs = rs;
        }
        i.Op = Op.LoadStore;
    }

    /// <summary>LDADD, LDCLR, LDEOR, LDSET, LDSMAX, LDSMIN, LDUMAX, LDUMIN and SWP (ARMv8.1 LSE, any size and ordering). LDAPR is taken as LDAR.</summary>
    private static void DecodeAtomic(ref Insn i)
    {
        uint w = i.W, o3 = Bits(w, 15, 15), opc = Bits(w, 14, 12);
        if ((w & 0x3ffffc00) == 0x38bfc000)
        {
            // LDAPR (FEAT_LRCPC): as LDAR, whose ordering is the stronger.
            i.Rt = (int)Bits(w, 4, 0);
            i.Rn = (int)Bits(w, 9, 5);
            i.Size = (int)Bits(w, 31, 30);
            i.Load = true;
            i.Mode = Mode.Offset;
            i.Excl = 2;
            i.Op = Op.LoadStore;
            return;
        }
        if (o3 == 0) i.Mode2 = (int)opc;
        else if (o3 == 1 && opc == 0) i.Mode2 = 8;
        else return;
        i.Rt = (int)Bits(w, 4, 0);
        i.Rn = (int)Bits(w, 9, 5);
        i.Rs = (int)Bits(w, 20, 16);
        i.Size = (int)Bits(w, 31, 30);
        i.Excl = 4;
        i.Op = Op.LoadStore;
    }

    /// <summary>The AdvSIMD and FP instructions of <see cref="SimdOp"/>.</summary>
    private static void DecodeSimd(ref Insn i)
    {
        uint w = i.W;
        i.Q = Bits(w, 30, 30) == 1;
        if ((w & 0xbfe0fc00) == 0x0e000c00 || (w & 0xbfe0fc00) == 0x0e003c00 || (w & 0xffe0fc00) == 0x4e001c00)
        {
            uint imm5 = Bits(w, 20, 16);
            if ((imm5 & 0xf) == 0) return;
            int log = System.Numerics.BitOperations.TrailingZeroCount(imm5);
            i.Esize = 1 << log;
            i.Index = (int)(imm5 >> (log + 1));
            if ((w & 0xbfe0fc00) == 0x0e000c00)
            {
                if (i.Esize == 8 && !i.Q) return;
                i.Sop = SimdOp.DupGen;
            }
            else if ((w & 0xbfe0fc00) == 0x0e003c00)
            {
                if (i.Q != (i.Esize == 8)) return;
                i.Sop = SimdOp.Umov;
            }
            else
            {
                i.Sop = SimdOp.InsGen;
            }
        }
        else if ((w & 0x9ff80400) == 0x0f000400)
        {
            uint op = Bits(w, 29, 29), cmode = Bits(w, 15, 12);
            if (Bits(w, 11, 11) == 1) return; // FMOV (half precision)
            if (cmode == 15)
            {
                // FMOV (vector, immediate): single or (op 1, 2D) double constants.
                uint imm8f = Bits(w, 18, 16) << 5 | Bits(w, 9, 5);
                if (op == 1 && !i.Q) return;
                ulong f = SimdFp.ExpandImm(imm8f, op == 1 ? 8 : 4);
                i.Const = op == 1 ? f : f | f << 32;
                i.Sop = SimdOp.MovImm;
                i.Op = Op.Simd;
                return;
            }
            ulong imm8 = Bits(w, 18, 16) << 5 | Bits(w, 9, 5);
            ulong imm;
            switch (cmode >> 1)
            {
                case 0: imm = Rep32(imm8); break;
                case 1: imm = Rep32(imm8 << 8); break;
                case 2: imm = Rep32(imm8 << 16); break;
                case 3: imm = Rep32(imm8 << 24); break;
                case 4: imm = Rep16(imm8); break;
                case 5: imm = Rep16(imm8 << 8); break;
                case 6:
                    imm = (cmode & 1) == 0 ? Rep32(imm8 << 8 | 0xff) : Rep32(imm8 << 16 | 0xffff);
                    break;
                default:
                    if (op == 0)
                    {
                        imm = imm8 * 0x0101010101010101UL;
                    }
                    else
                    {
                        imm = 0;
                        for (int b = 0; b < 8; b++)
                            if ((imm8 >> b & 1) == 1) imm |= 0xffUL << (8 * b);
                    }
                    break;
            }
            bool orrBic = (cmode & 1) == 1 && cmode < 12;
            if (orrBic)
            {
                i.Mode2 = op == 0 ? 1 : 2;
            }
            else if (op == 1 && cmode != 14)
            {
                imm = ~imm; // MVNI
            }
            i.Const = imm;
            i.Sop = SimdOp.MovImm;
        }
        else if ((w & 0x9f20fc00) == 0x0e201c00)
        {
            i.Mode2 = (int)(Bits(w, 29, 29) << 2 | Bits(w, 23, 22));
            i.Sop = SimdOp.Logic;
        }
        else if ((w & 0xbf20fc00) == 0x2e208c00 || (w & 0xbf3ffc00) == 0x0e209800)
        {
            uint size = Bits(w, 23, 22);
            if (size == 3 && !i.Q) return;
            i.Esize = 1 << (int)size;
            i.Mode2 = (w & 0xbf3ffc00) == 0x0e209800 ? 1 : 0; // 1: against zero
            i.Sop = SimdOp.CmEq;
        }
        else
        {
            switch (w & 0xfffffc00)
            {
                case 0x9e670000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovTo, 8, 0); break;
                case 0x1e270000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovTo, 4, 0); break;
                case 0x9eaf0000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovTo, 8, 1); break;
                case 0x9e660000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovFrom, 8, 0); break;
                case 0x1e260000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovFrom, 4, 0); break;
                case 0x9eae0000: (i.Sop, i.Esize, i.Index) = (SimdOp.FmovFrom, 8, 1); break;
                default: return;
            }
        }
        i.Op = Op.Simd;
    }

    private static ulong Rep32(ulong v) => v | v << 32;

    private static ulong Rep16(ulong v) => v * 0x0001000100010001UL;

    private static void DecodePair(ref Insn i)
    {
        uint w = i.W, idx = Bits(w, 25, 23), opc = Bits(w, 31, 30);
        if (idx > 3 || opc == 3) return;
        bool load = Bits(w, 22, 22) == 1;
        i.Simd = Bits(w, 26, 26) == 1;
        if (i.Simd)
        {
            i.Size = 2 + (int)opc;
        }
        else
        {
            if (opc == 1 && (!load || idx == 0)) return; // STGP, LDNPSW
            i.Size = opc == 2 ? 3 : 2;
            if (opc == 1) i.Sext = 64; // LDPSW
        }
        i.Load = load;
        i.Pair = true;
        i.Rt = (int)Bits(w, 4, 0);
        i.Rt2 = (int)Bits(w, 14, 10);
        i.Rn = (int)Bits(w, 9, 5);
        i.Imm = Sext(Bits(w, 21, 15), 7) << i.Size;
        i.Mode = idx switch { 1 => Mode.Post, 3 => Mode.Pre, _ => Mode.Offset };
        // CONSTRAINED UNPREDICTABLE cases stay with kwemu, which gives them its own order.
        if (load && i.Rt == i.Rt2) return;
        if (load && !i.Simd && i.Mode != Mode.Offset && i.Rn != 31 && (i.Rn == i.Rt || i.Rn == i.Rt2)) return;
        i.Op = Op.LoadStore;
    }

    private static void DecodeSingle(ref Insn i)
    {
        uint w = i.W, size = Bits(w, 31, 30), opc = Bits(w, 23, 22);
        bool uimm = Bits(w, 24, 24) == 1;
        i.Simd = Bits(w, 26, 26) == 1;
        int scale = (int)size;
        if (i.Simd && opc >= 2)
        {
            if (size != 0) return;
            scale = 4;
        }
        if (!uimm)
        {
            if (Bits(w, 21, 21) == 1)
            {
                // Register offset; the rest of this space is the atomics.
                if (Bits(w, 11, 10) != 2 || (Bits(w, 15, 13) & 2) == 0) return;
                i.Mode = Mode.Reg;
                i.Rm = (int)Bits(w, 20, 16);
                i.Option = (int)Bits(w, 15, 13);
                if (Bits(w, 12, 12) == 1) i.Amount = scale;
            }
            else
            {
                switch (Bits(w, 11, 10))
                {
                    case 0:
                    case 2:
                        if (i.Simd && Bits(w, 11, 10) == 2) return;
                        i.Mode = Mode.Offset;
                        break;
                    case 1:
                        i.Mode = Mode.Post;
                        break;
                    default:
                        i.Mode = Mode.Pre;
                        break;
                }
                i.Imm = Sext(Bits(w, 20, 12), 9);
            }
        }
        else
        {
            i.Mode = Mode.Offset;
            i.Imm = (long)Bits(w, 21, 10) << scale;
        }
        i.Rt = (int)Bits(w, 4, 0);
        i.Rn = (int)Bits(w, 9, 5);
        if (i.Simd)
        {
            i.Load = (opc & 1) == 1;
            i.Size = scale;
            i.Op = Op.LoadStore;
            return;
        }
        switch (opc)
        {
            case 0:
                i.Load = false;
                break;
            case 1:
                i.Load = true;
                break;
            case 2:
                if (size == 3)
                {
                    // PRFM/PRFUM; their pre, post and unprivileged forms are unallocated.
                    if (i.Mode is Mode.Pre or Mode.Post || !uimm && i.Mode == Mode.Offset && Bits(w, 11, 10) == 2) return;
                    i.Op = Op.Nop;
                    return;
                }
                i.Load = true;
                i.Sext = 64;
                break;
            default:
                if (size > 1) return;
                i.Load = true;
                i.Sext = 32;
                break;
        }
        i.Size = (int)size;
        if (i.Load && i.Mode is Mode.Pre or Mode.Post && i.Rn != 31 && i.Rn == i.Rt) return;
        i.Op = Op.LoadStore;
    }

    /// <summary>A branch or SVC: an instruction that ends a block (as kwemu runs cold code too).</summary>
    public static bool BranchOrSvc(uint w) =>
        (w & 0x7c000000) == 0x14000000
        || (w & 0x7e000000) == 0x34000000
        || (w & 0x7e000000) == 0x36000000
        || (w & 0xff000000) == 0x54000000
        || (w & 0xfe000000) == 0xd6000000
        || (w & 0xff000000) == 0xd4000000;

    /// <summary>IC IVAU, Xt: a program has changed code at Xt.</summary>
    public static bool IsIcIvau(uint w) => (w & 0xffffffe0) == 0xd50b7520;

    /// <summary>ISB (any option).</summary>
    public static bool IsIsb(uint w) => (w & 0xfffff0ff) == 0xd50330df;

    /// <summary>
    /// CAS and the LSE atomics with both acquire and release (CASAL, LDADDAL, SWPAL, ...): these
    /// order every earlier access before every later one, as a full barrier does, which an exclusive
    /// loop (LDAXR/STLXR) does not: a later load may still pass an earlier store.
    /// </summary>
    public static bool FullyOrdered(uint w) =>
        (w & 0x3fa07c00) == 0x08a07c00 ? (w >> 22 & 1) != 0 && (w >> 15 & 1) != 0
        : (w & 0x3f200c00) == 0x38200000 && (w >> 22 & 3) == 3;

    /// <summary>
    /// For DMB and DSB, the accesses they order (their CRm's low bits: 1 loads, 2 stores, 3 all);
    /// 0 for any other instruction (and the CRm forms with no access type).
    /// </summary>
    public static int Barrier(uint w) => (w & 0xfffff0df) == 0xd503309f ? (int)(w >> 8 & 3) : 0;

    public static ulong ExtendReg(ulong v, int option, int shift)
    {
        v = option switch
        {
            0 => (byte)v,
            1 => (ushort)v,
            2 => (uint)v,
            4 => (ulong)(long)(sbyte)v,
            5 => (ulong)(long)(short)v,
            6 => (ulong)(long)(int)v,
            _ => v,
        };
        return v << shift;
    }
}
