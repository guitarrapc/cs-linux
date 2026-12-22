using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using L = CsLinux.Jit.Block.StateLayout;
using static CsLinux.Jit.Block.A64;

namespace CsLinux.Jit.Block;

/// <summary>
/// An instruction of the first tier in a decoded form (16 bytes): the word it was made from, what
/// it is (<see cref="BlockCpu.K"/>), up to three registers (0-31 as the state holds them, 31 the
/// stack pointer; <see cref="BlockCpu.Zr"/> the zero register) and an immediate.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct FOp
{
    public uint W;
    public byte K, A, B, C;
    public long Imm;
}

/// <summary>
/// The first tier's decoded forms (Rulidot's interpreter "on a decoded form" in spirit): the
/// instructions it meets most run from a 16-byte form with their fields taken out once, by a
/// table indexed by the code's linear address, and every other one by <see cref="Step"/> from its
/// decoded <see cref="Insn"/>. A form is kept true by its word: the loop reads the instruction's
/// word from the page at every run (as the first tier always did) and makes the form again where
/// it differs, so code that changes needs no invalidation, and a form stands for its word alone,
/// whatever page or address it is met at. CSLINUX_BBJIT_FAST=0 runs every instruction by
/// <see cref="Step"/>, to compare.
/// </summary>
internal sealed unsafe partial class BlockCpu
{
    private static readonly bool s_fast = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_FAST") != "0";

    /// <summary>The zero register in a form (31 is the stack pointer there).</summary>
    internal const byte Zr = 32;

    private const int OpsBits = 18;

    /// <summary>The forms: 256 Ki of them (4 MiB), 256 pages' worth, a page's at a slot by its linear page number.</summary>
    private readonly FOp* _ops = NewOps();

    private static FOp* NewOps()
    {
        var t = (FOp*)NativeMemory.AlignedAlloc((nuint)(sizeof(FOp) << OpsBits), 64);
        var undecoded = new FOp { W = 0, K = K.Slow };
        // Word 0's form: Slow (kwemu raises its undefined instruction), so every entry stands for its word.
        new Span<FOp>(t, 1 << OpsBits).Fill(undecoded);
        return t;
    }

    /// <summary>
    /// What a form is. Slow: <see cref="Step"/> runs it (or refuses it). The numbers go by how often
    /// the decoded-form loop runs each form (in shell, sha256sum, gzip, find/sort and node runs),
    /// the most frequent first: each form's own jump to the next in the threaded loop
    /// (BlockCpu.Loop.g.cs) has a table of those below <see cref="LoopHot"/> alone, small enough
    /// to stay in the cache, and the others go by the loop's full one.
    /// </summary>
    internal static class K
    {
        /// <summary>The forms numbered below it are the loop's frequent ones.</summary>
        public const byte LoopHot = 48;

        public const byte Slow = 0,
            AddI = 2, AddI32 = 33, SubI = 46, SubI32 = 34,
            AddsI = 108, AddsI32 = 69, SubsI = 76, SubsI32 = 51,
            Const = 8, MovK = 74,
            AndI = 52, AndI32 = 31, OrrI = 115, OrrI32 = 94, EorI = 126, EorI32 = 119, AndsI = 97, AndsI32 = 113,
            AddR = 147, AddR32 = 67, SubR = 103, SubR32 = 111, AddsR = 109, AddsR32 = 129, SubsR = 123, SubsR32 = 122,
            AndR = 83, AndR32 = 144, OrrR = 146, OrrR32 = 68, EorR = 99, EorR32 = 143, AndsR = 86, AndsR32 = 90,
            Lsr = 41, Lsr32 = 85, Asr = 98, Asr32 = 104, Ubfx = 148, Sbfx = 40, Lsl = 82, Lsl32 = 75,
            Adr = 91, Adrp = 22,
            B = 9, Bl = 20, BCond = 29, Cbz = 37, Cbz32 = 30, Cbnz = 65, Cbnz32 = 28, Tbz = 32, Tbnz = 45,
            Br = 17, Blr = 106,
            Csel = 70, Csel32 = 64, Csinc = 95, Csinc32 = 72, Csinv = 136, Csinv32 = 117, Csneg = 139, Csneg32 = 130,
            Ld = 149, LdPre = 110, LdPost = 132, St = 150, StPre = 102, StPost = 84,
            LdR = 141, StR = 142,
            Ldp = 54, LdpPre = 131, LdpPost = 151, Stp = 77, StpPre = 152, StpPost = 133,
            Madd = 93, Madd32 = 101, Msub = 127, Msub32 = 116,
            Nop = 100,
            Dp2 = 121, Ccmp = 56, AddX = 36, AddsX = 73,
            VLd = 96, VSt = 128, VLdp = 105, VStp = 114,
            Ubfiz = 39, Sbfiz = 124, Extr = 145, MovK32 = 78, MulL = 71,
            // The end of a page's forms (BlockCpu.Loop.cs): on in the next page.
            End = 107,
            // The loop's own (BlockCpu.Loop.cs, Specialize): a load or store at an offset of one
            // size and extension, Imm the offset.
            LdX = 1, LdW = 12, LdH = 61, LdB = 11, LdSW = 112, LdSH = 140, LdSB = 134, LdSH32 = 137, LdSB32 = 135,
            StX = 13, StW = 21, StH = 88, StB = 63,
            // Pairs of X registers: at an offset, post-indexed loads, pre-indexed stores.
            LdpX = 16, StpX = 15, LdpXPost = 43, StpXPre = 42,
            // Register forms with no shift (MOV: ORR with the zero register).
            MovR = 4, MovR32 = 3, AddR0 = 23, SubR0 = 49, SubsR0 = 60, SubsR320 = 79, AddR320 = 7, SubR320 = 53,
            // Loads at a register's offset, LSL by the size or none: X, W, B.
            LdRX = 38, LdRW = 50, LdRB = 35,
            // UBFX with its mask in Imm; shifts by a register (LSLV, LSRV, ASRV); post-indexed
            // loads of one size, Imm the step.
            UbfxM = 44, LslV = 62, LslV32 = 81, LsrV = 89, LsrV32 = 87, AsrV = 138, AsrV32 = 118,
            LdXPost = 125, LdWPost = 120, LdBPost = 58,
            // A compare (SUBS of an immediate or of a register with no shift) or a test (ANDS of
            // an immediate) that runs the B.cond after it too (BlockCpu.Loop.cs, Fuse).
            SubsIBc = 24, SubsI32Bc = 10, SubsRBc = 25, SubsR32Bc = 14, AndsIBc = 55, AndsI32Bc = 92,
            // Stores of one Q register and of a pair of them (Imm as VSt's, VStp's).
            VStQ = 66, VStpQ = 80,
            // Made by the loop alone (BlockCpu.Loop.cs, LoopOnly) for instructions with no form
            // here: RBIT, REV, CLZ; BFM (BFI, BFXIL), C the rotation and Imm the bits it moves;
            // MRS of FPCR; FMOV to and from Dd, Sd and Vd.D[1] (B or A the V register); MOVI (set,
            // Imm the 64 bits, C whether the upper half too); DUP from a general register (C the
            // element's bytes, plus 16 for a whole Q register).
            Rbit = 153, Rbit32 = 154, Rev = 155, Rev32 = 156, Clz = 157, Clz32 = 158, Bfm = 159, Bfm32 = 160,
            MrsFpcr = 161, FmovFromD = 162, FmovFromS = 163, FmovFromHi = 164, FmovToD = 165, FmovToS = 166,
            FmovToHi = 167, VMovI = 168, VDup = 169,
            // Logical register forms of one shift's type, not inverted (AND, ORR, EOR; LSL, LSR,
            // ASR, ROR), ADD and SUB of a register shifted left, and ROR of an immediate (EXTR of
            // one register): Imm the amount.
            AndRLsl = 170, AndRLsl32 = 18, AndRLsr = 171, AndRLsr32 = 172, AndRAsr = 173, AndRAsr32 = 174, AndRRor = 175, AndRRor32 = 176,
            OrrRLsl = 57, OrrRLsl32 = 177, OrrRLsr = 178, OrrRLsr32 = 179, OrrRAsr = 180, OrrRAsr32 = 181, OrrRRor = 182, OrrRRor32 = 183,
            EorRLsl = 184, EorRLsl32 = 5, EorRLsr = 185, EorRLsr32 = 186, EorRAsr = 187, EorRAsr32 = 188, EorRRor = 189, EorRRor32 = 6,
            AddRLsl = 59, AddRLsl32 = 190, SubRLsl = 191, SubRLsl32 = 192, RorI = 193, RorI32 = 19,
            // Loads and stores at a register's offset of each size and option (U: UXTW, S: SXTW), Imm the shift.
            LdRXU = 194, LdRXS = 195, LdRWU = 196, LdRWS = 197, LdRH = 26, LdRHU = 198, LdRHS = 199,
            LdRBU = 200, LdRBS = 27, StRX = 47, StRXU = 201, StRXS = 202, StRW = 48, StRWU = 203,
            StRWS = 204, StRH = 205, StRHU = 206, StRHS = 207, StRB = 208, StRBU = 209, StRBS = 210,
            // The loop's own (LoopOnly) too: LDAR, STLR, LDXR, STXR and LDR (literal) of X and W
            // (A the register, B the base, C a store's status register; Imm a literal's offset),
            // MRS of TPIDR_EL0; SIMD loads of one or two Q or D registers (as VLd and VLdp).
            LdarX = 211, LdarW = 212, StlrX = 213, StlrW = 214, LdxrX = 215, LdxrW = 216, StxrX = 217, StxrW = 218,
            LdLitX = 219, LdLitW = 220, MrsTpidr = 221,
            VLdQ = 222, VLdpQ = 223, VLdD = 224, VLdpD = 225,
            // ADDS (immediate, or a register not shifted) with the B.cond after it, as SubsIBc.
            AddsIBc = 226, AddsI32Bc = 227, AddsRBc = 228, AddsR32Bc = 229;
    }

    /// <summary>The form of word w, from its decoding (which says what is a valid instruction).</summary>
    private static FOp Prepare(uint w, ref Insn i)
    {
        var f = new FOp { W = w, K = K.Slow };
        bool sf = Bits(w, 31, 31) == 1;
        byte rd = (byte)Bits(w, 4, 0), rn = (byte)Bits(w, 9, 5), rm = (byte)Bits(w, 20, 16);
        byte Z(byte r) => r == 31 ? Zr : r;
        switch (i.Op)
        {
            case Op.Nop:
                if (w == 0xd503201f) f.K = K.Nop;
                break;
            case Op.AddSubImm:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                f.Imm = (long)((ulong)Bits(w, 21, 10) << (Bits(w, 22, 22) == 1 ? 12 : 0));
                // Rn is the stack pointer at 31; Rd too unless the flags are set (then the zero register).
                f.A = s ? Z(rd) : rd;
                f.B = rn;
                f.K = (s, sub, sf) switch
                {
                    (false, false, true) => K.AddI,
                    (false, false, false) => K.AddI32,
                    (false, true, true) => K.SubI,
                    (false, true, false) => K.SubI32,
                    (true, false, true) => K.AddsI,
                    (true, false, false) => K.AddsI32,
                    (true, true, true) => K.SubsI,
                    _ => K.SubsI32,
                };
                break;
            }
            case Op.MovWide:
            {
                uint opc = Bits(w, 30, 29);
                int shift = 16 * (int)Bits(w, 22, 21);
                ulong imm = (ulong)Bits(w, 20, 5) << shift;
                if (rd == 31) break;
                f.A = rd;
                if (opc == 3)
                {
                    f.K = sf ? K.MovK : K.MovK32;
                    f.C = (byte)shift;
                    f.Imm = (long)imm;
                }
                else
                {
                    ulong v = opc == 0 ? ~imm : imm;
                    f.K = K.Const;
                    f.Imm = (long)(sf ? v : (uint)v);
                }
                break;
            }
            case Op.LogicImm:
            {
                uint opc = Bits(w, 30, 29);
                if (!BitMasks(Bits(w, 22, 22), Bits(w, 15, 10), Bits(w, 21, 16), true, sf ? 64 : 32, out ulong mask, out _)) break;
                f.Imm = (long)mask;
                // Rd is the stack pointer at 31 (the zero register for ANDS); Rn the zero register.
                f.A = opc == 3 ? Z(rd) : rd;
                f.B = Z(rn);
                if (opc == 1 && rn == 31)
                {
                    // MOV (bitmask immediate).
                    f.K = K.Const;
                    f.Imm = (long)(sf ? mask : (uint)mask);
                    break;
                }
                f.K = opc switch
                {
                    0 => sf ? K.AndI : K.AndI32,
                    1 => sf ? K.OrrI : K.OrrI32,
                    2 => sf ? K.EorI : K.EorI32,
                    _ => sf ? K.AndsI : K.AndsI32,
                };
                break;
            }
            case Op.AddSubReg:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                uint type = Bits(w, 23, 22);
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = (long)(Bits(w, 15, 10) | type << 8);
                f.K = (s, sub, sf) switch
                {
                    (false, false, true) => K.AddR,
                    (false, false, false) => K.AddR32,
                    (false, true, true) => K.SubR,
                    (false, true, false) => K.SubR32,
                    (true, false, true) => K.AddsR,
                    (true, false, false) => K.AddsR32,
                    (true, true, true) => K.SubsR,
                    _ => K.SubsR32,
                };
                break;
            }
            case Op.LogicReg:
            {
                uint opc = Bits(w, 30, 29);
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                // Bits 0-5 the amount, 8-9 the shift's type, 16 the inversion (BIC, ORN, EON, BICS).
                f.Imm = (long)(Bits(w, 15, 10) | Bits(w, 23, 22) << 8 | Bits(w, 21, 21) << 16);
                f.K = opc switch
                {
                    0 => sf ? K.AndR : K.AndR32,
                    1 => sf ? K.OrrR : K.OrrR32,
                    2 => sf ? K.EorR : K.EorR32,
                    _ => sf ? K.AndsR : K.AndsR32,
                };
                break;
            }
            case Op.Bitfield:
            {
                uint opc = Bits(w, 30, 29);
                int immr = (int)Bits(w, 21, 16), imms = (int)Bits(w, 15, 10), top = sf ? 63 : 31;
                if (rd == 31) break;
                f.A = rd;
                f.B = Z(rn);
                if (opc == 2 && imms == top) { f.K = sf ? K.Lsr : K.Lsr32; f.C = (byte)immr; }
                else if (opc == 0 && imms == top) { f.K = sf ? K.Asr : K.Asr32; f.C = (byte)immr; }
                else if (opc == 2 && imms + 1 == immr) { f.K = sf ? K.Lsl : K.Lsl32; f.C = (byte)(top - imms); }
                else if (opc == 2 && imms >= immr) { f.K = K.Ubfx; f.C = (byte)immr; f.Imm = imms - immr + 1; }
                else if (opc == 0 && imms >= immr) { f.K = K.Sbfx; f.C = (byte)immr; f.Imm = (uint)(imms - immr + 1) | (sf ? 0u : 1u << 8); }
                else if (opc is 0 or 2 && imms < immr)
                {
                    // UBFIZ, SBFIZ: the low imms+1 bits, at bit size-immr.
                    f.K = opc == 2 ? K.Ubfiz : K.Sbfiz;
                    f.C = (byte)(top + 1 - immr);
                    f.Imm = (uint)(imms + 1) | (sf ? 0u : 1u << 8);
                }
                break;
            }
            case Op.Adr:
                if (rd == 31) break;
                f.A = rd;
                f.Imm = i.Off;
                f.K = sf ? K.Adrp : K.Adr;
                break;
            case Op.B:
                f.Imm = i.Off;
                f.K = sf ? K.Bl : K.B;
                break;
            case Op.BCond:
                f.Imm = i.Off;
                f.C = (byte)Bits(w, 3, 0);
                f.K = K.BCond;
                break;
            case Op.CB:
                f.Imm = i.Off;
                f.A = Z((byte)i.Rt);
                f.K = (Bits(w, 24, 24) == 0, sf) switch
                {
                    (true, true) => K.Cbz,
                    (true, false) => K.Cbz32,
                    (false, true) => K.Cbnz,
                    _ => K.Cbnz32,
                };
                break;
            case Op.TB:
                f.Imm = i.Off;
                f.A = Z((byte)i.Rt);
                f.C = (byte)(Bits(w, 31, 31) << 5 | Bits(w, 23, 19));
                f.K = Bits(w, 24, 24) == 0 ? K.Tbz : K.Tbnz;
                break;
            case Op.BR:
            {
                // BR, BLR and RET (Decode takes no other); the target's register is the zero register at 31.
                f.B = Z((byte)i.Rn);
                f.K = Bits(w, 24, 21) == 1 ? K.Blr : K.Br;
                break;
            }
            case Op.CondSelect:
            {
                uint op = Bits(w, 30, 30), o2 = Bits(w, 10, 10);
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = Bits(w, 15, 12);
                f.K = (op, o2, sf) switch
                {
                    (0, 0, true) => K.Csel,
                    (0, 0, false) => K.Csel32,
                    (0, 1, true) => K.Csinc,
                    (0, 1, false) => K.Csinc32,
                    (1, 0, true) => K.Csinv,
                    (1, 0, false) => K.Csinv32,
                    (1, 1, true) => K.Csneg,
                    _ => K.Csneg32,
                };
                break;
            }
            case Op.DataProc2:
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = Bits(w, 15, 10) | (sf ? 1L << 8 : 0);
                f.K = K.Dp2;
                break;
            case Op.CondCompare:
            {
                bool imm = Bits(w, 11, 11) == 1;
                f.B = Z(rn);
                f.C = imm ? (byte)Bits(w, 20, 16) : Z(rm);
                // Bits 0-3 the condition, 4-7 the NZCV given, 8 SUB (CCMP), 9 an immediate, 10 64 bits.
                f.Imm = Bits(w, 15, 12) | Bits(w, 3, 0) << 4 | Bits(w, 30, 30) << 8 | (imm ? 1u << 9 : 0) | (sf ? 1u << 10 : 0);
                f.K = K.Ccmp;
                break;
            }
            case Op.AddSubExt:
            {
                bool s = Bits(w, 29, 29) == 1;
                // Rn is the stack pointer at 31, Rd too unless the flags are set; Rm the zero register.
                f.A = s ? Z(rd) : rd;
                f.B = rn;
                f.C = Z(rm);
                // Bits 0-2 the option, 3-5 the shift, 8 SUB, 9 64 bits.
                f.Imm = Bits(w, 15, 13) | Bits(w, 12, 10) << 3 | Bits(w, 30, 30) << 8 | (sf ? 1u << 9 : 0);
                f.K = s ? K.AddsX : K.AddX;
                break;
            }
            case Op.Extract:
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = Bits(w, 15, 10) | (sf ? 1u << 8 : 0);
                f.K = K.Extr;
                break;
            case Op.DataProc3 when Bits(w, 23, 21) is 1 or 2 or 5 or 6:
                // SMADDL, SMSUBL, UMADDL, UMSUBL, SMULH, UMULH: bits 0-2 op31, 3 SUB, 8-12 Ra.
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = Bits(w, 23, 21) | Bits(w, 15, 15) << 3 | (long)Z((byte)Bits(w, 14, 10)) << 8;
                f.K = K.MulL;
                break;
            case Op.DataProc3:
            {
                uint op31 = Bits(w, 23, 21);
                if (op31 != 0) break;
                bool sub = Bits(w, 15, 15) == 1;
                f.A = Z(rd);
                f.B = Z(rn);
                f.C = Z(rm);
                f.Imm = Z((byte)Bits(w, 14, 10));
                f.K = (sub, sf) switch
                {
                    (false, true) => K.Madd,
                    (false, false) => K.Madd32,
                    (true, true) => K.Msub,
                    _ => K.Msub32,
                };
                break;
            }
            case Op.LoadStore:
            {
                // Plain loads and stores of general registers: one register or a pair, at an
                // offset, pre- or post-indexed, or (one register) at a register's offset.
                if (i.Excl != 0 || i.Count != 0 || i.Selem != 0 || i.PostRm || i.Mode == Mode.Literal) break;
                if (i.Simd)
                {
                    // SIMD&FP registers, one or a pair, at an offset, pre- or post-indexed.
                    if (i.Mode is not (Mode.Offset or Mode.Pre or Mode.Post)) break;
                    f.A = (byte)i.Rt;
                    f.B = (byte)i.Rn;
                    f.C = (byte)(i.Pair ? i.Rt2 : 0);
                    // Bits 0-2 log2 of the size (4: 128 bits), 4-5 the mode (0 offset, 1 pre, 2 post).
                    f.Imm = i.Imm << 8 | (long)i.Size | (long)(i.Mode == Mode.Pre ? 1 : i.Mode == Mode.Post ? 2 : 0) << 4;
                    f.K = (i.Load, i.Pair) switch
                    {
                        (true, false) => K.VLd,
                        (false, false) => K.VSt,
                        (true, true) => K.VLdp,
                        _ => K.VStp,
                    };
                    break;
                }
                if (i.Pair && i.Sext != 0) break;
                if (!i.Pair && i.Sext != 0 && i.Size == 3) break;
                f.A = Z((byte)i.Rt);
                f.B = (byte)i.Rn;
                // Bits 0-1 log2 of the size, 2-3 the sign extension (0, 1: to 32 bits, 2: to 64).
                byte sz = (byte)(i.Size | (i.Sext == 32 ? 1 : i.Sext == 64 ? 2 : 0) << 2);
                if (i.Pair)
                {
                    f.C = Z((byte)i.Rt2);
                    f.Imm = i.Imm << 8 | sz;
                    f.K = (i.Load, i.Mode) switch
                    {
                        (true, Mode.Offset) => K.Ldp,
                        (true, Mode.Pre) => K.LdpPre,
                        (true, Mode.Post) => K.LdpPost,
                        (false, Mode.Offset) => K.Stp,
                        (false, Mode.Pre) => K.StpPre,
                        (false, Mode.Post) => K.StpPost,
                        _ => K.Slow,
                    };
                    break;
                }
                if (i.Mode == Mode.Reg)
                {
                    f.C = Z((byte)i.Rm);
                    // Bits 8-10 the extension's option, 12-17 the shift.
                    f.Imm = sz | (long)i.Option << 8 | (long)i.Amount << 12;
                    f.K = i.Load ? K.LdR : K.StR;
                    break;
                }
                f.Imm = i.Imm << 8 | sz;
                f.K = (i.Load, i.Mode) switch
                {
                    (true, Mode.Offset) => K.Ld,
                    (true, Mode.Pre) => K.LdPre,
                    (true, Mode.Post) => K.LdPost,
                    (false, Mode.Offset) => K.St,
                    (false, Mode.Pre) => K.StPre,
                    (false, Mode.Post) => K.StPost,
                    _ => K.Slow,
                };
                break;
            }
        }
        return f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Refill(FOp* f, uint w)
    {
        ref Insn d = ref _decoded[(int)((w * 0x9E3779B1u) >> (32 - DecodedBits))];
        if (d.W != w) d = Decode(w);
        *f = Prepare(w, ref d);
    }

    /// <summary>An instruction with no form of its own, by <see cref="Step"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int SlowStep(uint w, ulong* x, ulong pc)
    {
        ref Insn d = ref _decoded[(int)((w * 0x9E3779B1u) >> (32 - DecodedBits))];
        if (d.W != w) d = Decode(w);
        return Step(ref d, x, pc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong R(ulong* x, byte r) => r == Zr ? 0 : x[r];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void W(ulong* x, byte r, ulong v)
    {
        if (r != Zr) x[r] = v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetFlags(int kind, ulong a, ulong b)
    {
        *(ulong*)(_s + L.FlagA) = a;
        *(ulong*)(_s + L.FlagB) = b;
        *(int*)(_s + L.FlagKind) = kind;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Shift(ulong v, long imm, bool sf)
    {
        int amount = (int)(imm & 63);
        return ((int)(imm >> 8) & 3) switch
        {
            0 => v << amount,
            1 => sf ? v >> amount : (uint)v >> amount,
            2 => sf ? (ulong)((long)v >> amount) : (uint)((int)v >> amount),
            _ => sf ? System.Numerics.BitOperations.RotateRight(v, amount) : System.Numerics.BitOperations.RotateRight((uint)v, amount),
        };
    }

    /// <summary>NZCV (bits 31-28) at a condition: whether it holds, by the 16 values of NZCV.</summary>
    private static readonly ushort[] s_conds = MakeConds();

    private static ushort[] MakeConds()
    {
        var t = new ushort[16];
        for (int c = 0; c < 16; c++)
        {
            for (int f = 0; f < 16; f++)
            {
                bool n = (f & 8) != 0, z = (f & 4) != 0, cy = (f & 2) != 0, v = (f & 1) != 0;
                bool h = (c >> 1) switch
                {
                    0 => z,
                    1 => cy,
                    2 => n,
                    3 => v,
                    4 => cy && !z,
                    5 => n == v,
                    6 => n == v && !z,
                    _ => true,
                };
                if ((c & 1) != 0 && c != 15) h = !h;
                if (h) t[c] |= (ushort)(1 << f);
            }
        }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Cond(int c) => c >= 14 || (s_conds[c] >> (int)(Nzcv() >> 28) & 1) != 0;

    /// <summary>NZCV from the state's flags as <see cref="BlockOps.LoadFlags"/> makes them, without storing them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Nzcv()
    {
        int kind = *(int*)(_s + L.FlagKind);
        if (kind == 0) return *(uint*)(_s + L.Nzcv);
        if (kind > 6) return (uint)BlockOps.LoadFlags((nint)_s);
        ulong a = *(ulong*)(_s + L.FlagA), b = *(ulong*)(_s + L.FlagB);
        int op = (kind - 1) >> 1;
        bool is64 = (kind & 1) == 1;
        int top = is64 ? 63 : 31;
        if (!is64)
        {
            a = (uint)a;
            b = (uint)b;
        }
        ulong r = op == 0 ? a - b : op == 1 ? a + b : a;
        uint nz = ((uint)(r >> top) & 1) << 31 | ((is64 ? r : (uint)r) == 0 ? 1u << 30 : 0);
        if (op == 0) return nz | (a >= b ? 1u << 29 : 0) | (uint)(((a ^ b) & (a ^ r)) >> top & 1) << 28;
        if (op == 1) return nz | (is64 ? (r < a ? 1u : 0u) : (uint)(r >> 32) & 1) << 29 | (uint)((~(a ^ b) & (a ^ r)) >> top & 1) << 28;
        return nz;
    }

    /// <summary>
    /// The host address of size bytes at va through the TLB (filled where it has no entry); null
    /// where that crosses a page or Fill makes no entry (kwemu then runs the instruction).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* At(ulong va, int size, bool write)
    {
        if ((va & 0xfff) > (ulong)(PageSize - size)) return null;
        ulong vpn = va >> 12;
        ulong* e = (ulong*)(_s + L.Tlb + (int)(vpn & (L.TlbSets - 1)) * L.TlbEntry + (write ? 16 : 0));
        if (e[0] == vpn) return (byte*)(e[1] + (va & 0xfff));
        return (byte*)Fill(va, size, write);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(byte* p, int sz)
    {
        ulong v = (sz & 3) switch
        {
            0 => *p,
            1 => Unsafe.ReadUnaligned<ushort>(p),
            2 => Unsafe.ReadUnaligned<uint>(p),
            _ => Unsafe.ReadUnaligned<ulong>(p),
        };
        int ext = sz >> 2;
        if (ext == 0) return v;
        long s = (sz & 3) switch { 0 => (sbyte)v, 1 => (short)v, _ => (int)v };
        return ext == 2 ? (ulong)s : (uint)s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte* p, int sz, ulong v)
    {
        switch (sz & 3)
        {
            case 0: *p = (byte)v; break;
            case 1: Unsafe.WriteUnaligned(p, (ushort)v); break;
            case 2: Unsafe.WriteUnaligned(p, (uint)v); break;
            default: Unsafe.WriteUnaligned(p, v); break;
        }
    }

    /// <summary>The forms met less often, out of <see cref="Fast"/> so that it stays small enough to be compiled well: 0 refused, 1 done.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Rare(FOp* f, ulong* x)
    {
        switch (f->K)
        {
                case K.Sbfx:
                {
                    int width = (int)(f->Imm & 0xff);
                    long v = (long)(R(x, f->B) >> f->C << (64 - width)) >> (64 - width);
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : (ulong)v;
                    return 1;
                }
                case K.Csinv: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : ~R(x, f->C)); return 1;
                case K.Csinv32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : ~R(x, f->C))); return 1;
                case K.Csneg: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : 0 - R(x, f->C)); return 1;
                case K.Csneg32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : 0 - R(x, f->C))); return 1;
                case K.Madd: W(x, f->A, R(x, (byte)f->Imm) + R(x, f->B) * R(x, f->C)); return 1;
                case K.Madd32: W(x, f->A, (uint)(R(x, (byte)f->Imm) + R(x, f->B) * R(x, f->C))); return 1;
                case K.Msub: W(x, f->A, R(x, (byte)f->Imm) - R(x, f->B) * R(x, f->C)); return 1;
                case K.Msub32: W(x, f->A, (uint)(R(x, (byte)f->Imm) - R(x, f->B) * R(x, f->C))); return 1;
                case K.LdR:
                case K.StR:
                {
                    int sz = (int)(f->Imm & 0xff);
                    ulong va = x[f->B] + ExtendReg(R(x, f->C), (int)(f->Imm >> 8 & 7), (int)(f->Imm >> 12 & 63));
                    byte* p = At(va, 1 << (sz & 3), f->K == K.StR);
                    if (p == null) return 0;
                    if (f->K == K.LdR) W(x, f->A, Load(p, sz));
                    else Store(p, sz, R(x, f->A));
                    return 1;
                }
                case K.MovK32: x[f->A] = (uint)(x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm); return 1;
                case K.Ubfiz:
                case K.Sbfiz:
                {
                    int width = (int)(f->Imm & 0xff);
                    ulong v = R(x, f->B);
                    v = f->K == K.Ubfiz ? (width >= 64 ? v : v & ((1UL << width) - 1)) : (ulong)((long)(v << (64 - width)) >> (64 - width));
                    v <<= f->C;
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : v;
                    return 1;
                }
                case K.Extr:
                {
                    bool sf = (f->Imm >> 8) != 0;
                    int lsb = (int)(f->Imm & 63);
                    ulong lo = R(x, f->C), hi = R(x, f->B);
                    if (!sf) { lo = (uint)lo; hi = (uint)hi; }
                    ulong v = lsb == 0 ? lo : lo >> lsb | hi << ((sf ? 64 : 32) - lsb);
                    W(x, f->A, sf ? v : (uint)v);
                    return 1;
                }
                case K.MulL:
                {
                    long m = f->Imm;
                    ulong nn = R(x, f->B), mm = R(x, f->C), v;
                    switch (m & 7)
                    {
                        case 2: v = BlockOps.Smulh(nn, mm); break;
                        case 6: v = BlockOps.Umulh(nn, mm); break;
                        default:
                        {
                            if ((m & 7) == 1) { nn = (ulong)(int)nn; mm = (ulong)(int)mm; }
                            else { nn = (uint)nn; mm = (uint)mm; }
                            ulong a = R(x, (byte)(m >> 8)), prod = nn * mm;
                            v = (m >> 3 & 1) != 0 ? a - prod : a + prod;
                            break;
                        }
                    }
                    W(x, f->A, v);
                    return 1;
                }
                case K.Dp2:
                {
                    bool sf = (f->Imm >> 8) != 0;
                    ulong a = R(x, f->B), b = R(x, f->C);
                    if (!sf) { a = (uint)a; b = (uint)b; }
                    int sh = (int)b & (sf ? 63 : 31);
                    ulong v = (f->Imm & 0x3f) switch
                    {
                        2 => BlockOps.Udiv(a, b),
                        3 => sf ? BlockOps.Sdiv64(a, b) : BlockOps.Sdiv32(a, b),
                        11 => sf ? BlockOps.Ror64(a, b) : BlockOps.Ror32(a, b),
                        8 => a << sh,
                        9 => a >> sh,
                        _ => sf ? (ulong)((long)a >> sh) : (uint)((int)a >> sh),
                    };
                    W(x, f->A, sf ? v : (uint)v);
                    return 1;
                }
                case K.Ccmp:
                {
                    long m = f->Imm;
                    bool sf = (m >> 10 & 1) != 0;
                    if (Cond((int)(m & 15)))
                    {
                        ulong a = R(x, f->B), b = (m >> 9 & 1) != 0 ? f->C : R(x, f->C);
                        if (!sf) { a = (uint)a; b = (uint)b; }
                        SetFlags(1 + 2 * ((m >> 8 & 1) != 0 ? 0 : 1) + (sf ? 0 : 1), a, b);
                        BlockOps.LoadFlags((nint)_s);
                    }
                    else
                    {
                        *(uint*)(_s + L.Nzcv) = (uint)(m >> 4 & 15) << 28;
                        *(int*)(_s + L.FlagKind) = 0;
                    }
                    return 1;
                }
                case K.AddX:
                case K.AddsX:
                {
                    long m = f->Imm;
                    bool sf = (m >> 9 & 1) != 0, sub = (m >> 8 & 1) != 0;
                    ulong a = x[f->B], b = ExtendReg(R(x, f->C), (int)(m & 7), (int)(m >> 3 & 7));
                    if (!sf) { a = (uint)a; b = (uint)b; }
                    ulong v = sub ? a - b : a + b;
                    if (f->K == K.AddsX)
                    {
                        SetFlags(1 + 2 * (sub ? 0 : 1) + (sf ? 0 : 1), a, b);
                        W(x, f->A, sf ? v : (uint)v);
                    }
                    else x[f->A] = sf ? v : (uint)v;
                    return 1;
                }
                case K.VLd:
                case K.VSt:
                case K.VLdp:
                case K.VStp:
                {
                    long m = f->Imm, imm = m >> 8;
                    int size = (int)(m & 7), mode = (int)(m >> 4 & 3), bytes = 1 << size;
                    bool pair = f->K is K.VLdp or K.VStp, load = f->K is K.VLd or K.VLdp;
                    ulong b = x[f->B], va = mode == 2 ? b : b + (ulong)imm;
                    byte* p = At(va, pair ? 2 * bytes : bytes, !load);
                    if (p == null) return 0;
                    byte* vr = *(byte**)(_s + L.VRegs);
                    for (int r = 0; r < (pair ? 2 : 1); r++)
                    {
                        ulong* q = (ulong*)(vr + 16 * (r == 0 ? f->A : f->C));
                        byte* mm = p + r * bytes;
                        if (load)
                        {
                            q[0] = size switch { 0 => *mm, 1 => Unsafe.ReadUnaligned<ushort>(mm), 2 => Unsafe.ReadUnaligned<uint>(mm), _ => Unsafe.ReadUnaligned<ulong>(mm) };
                            q[1] = size == 4 ? Unsafe.ReadUnaligned<ulong>(mm + 8) : 0;
                        }
                        else
                        {
                            switch (size)
                            {
                                case 0: *mm = (byte)q[0]; break;
                                case 1: Unsafe.WriteUnaligned(mm, (ushort)q[0]); break;
                                case 2: Unsafe.WriteUnaligned(mm, (uint)q[0]); break;
                                case 3: Unsafe.WriteUnaligned(mm, q[0]); break;
                                default: Unsafe.WriteUnaligned(mm, q[0]); Unsafe.WriteUnaligned(mm + 8, q[1]); break;
                            }
                        }
                    }
                    if (mode == 1) x[f->B] = va;
                    else if (mode == 2) x[f->B] = va + (ulong)imm;
                    return 1;
                }
            default:
                return 0;
        }
    }

    /// <summary>
    /// <see cref="Interp"/> on the decoded forms: the same contract (from _pc in the page at lin, at
    /// most n instructions and the budget; true once a branch ran, _pc its target; false before
    /// an instruction neither the forms nor <see cref="Step"/> take, _pc that instruction's).
    /// </summary>
    private bool Fast(ulong lin, int n, ref ulong left, ref int hops)
    {
        ulong* x = (ulong*)(_s + L.X);
        ulong start = _pc;
        uint off0 = (uint)(start & 0xfff);
        byte* page = _base + lin;
        uint* code = (uint*)(page + off0);
        // A page's forms are 1024 entries in a row, at a slot by a hash of its linear page number
        // (code mapped at the same alignment in two libraries would otherwise share slots).
        int slot = (int)((lin >> 12) * 0x9E3779B97F4A7C15UL >> (64 - (OpsBits - 10)));
        FOp* fpage = _ops + (slot << 10);
        FOp* f = fpage + (int)(off0 >> 2);
        uint* first = code, end = code + (int)Math.Min((ulong)n, left);
        ulong t = 0;
        while (true)
        {
            if (code >= end) break;
            uint w = *code;
            if (f->W != w) Refill(f, w);
            ulong pc = start + (ulong)((byte*)code - (byte*)first);
            switch (f->K)
            {
                case K.Nop: break;
                case K.AddI: x[f->A] = x[f->B] + (ulong)f->Imm; break;
                case K.AddI32: x[f->A] = (uint)(x[f->B] + (ulong)f->Imm); break;
                case K.SubI: x[f->A] = x[f->B] - (ulong)f->Imm; break;
                case K.SubI32: x[f->A] = (uint)(x[f->B] - (ulong)f->Imm); break;
                case K.AddsI: { ulong a = x[f->B]; SetFlags(1 + 2 * 1, a, (ulong)f->Imm); W(x, f->A, a + (ulong)f->Imm); break; }
                case K.AddsI32: { ulong a = x[f->B]; SetFlags(1 + 2 * 1 + 1, a, (ulong)f->Imm); W(x, f->A, (uint)(a + (ulong)f->Imm)); break; }
                case K.SubsI: { ulong a = x[f->B]; SetFlags(1, a, (ulong)f->Imm); W(x, f->A, a - (ulong)f->Imm); break; }
                case K.SubsI32: { ulong a = x[f->B]; SetFlags(2, a, (ulong)f->Imm); W(x, f->A, (uint)(a - (ulong)f->Imm)); break; }
                case K.Const: x[f->A] = (ulong)f->Imm; break;
                case K.MovK: x[f->A] = x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm; break;
                case K.AndI: x[f->A] = R(x, f->B) & (ulong)f->Imm; break;
                case K.AndI32: x[f->A] = (uint)(R(x, f->B) & (ulong)f->Imm); break;
                case K.OrrI: x[f->A] = R(x, f->B) | (ulong)f->Imm; break;
                case K.OrrI32: x[f->A] = (uint)(R(x, f->B) | (ulong)f->Imm); break;
                case K.EorI: x[f->A] = R(x, f->B) ^ (ulong)f->Imm; break;
                case K.EorI32: x[f->A] = (uint)(R(x, f->B) ^ (ulong)f->Imm); break;
                case K.AndsI: { ulong v = R(x, f->B) & (ulong)f->Imm; SetFlags(1 + 2 * 2, v, 0); W(x, f->A, v); break; }
                case K.AndsI32: { ulong v = (uint)(R(x, f->B) & (ulong)f->Imm); SetFlags(1 + 2 * 2 + 1, v, 0); W(x, f->A, v); break; }
                case K.AddR: W(x, f->A, R(x, f->B) + Shift(R(x, f->C), f->Imm, true)); break;
                case K.AddR32: W(x, f->A, (uint)(R(x, f->B) + Shift(R(x, f->C), f->Imm, false))); break;
                case K.SubR: W(x, f->A, R(x, f->B) - Shift(R(x, f->C), f->Imm, true)); break;
                case K.SubR32: W(x, f->A, (uint)(R(x, f->B) - Shift(R(x, f->C), f->Imm, false))); break;
                case K.AddsR: { ulong a = R(x, f->B), b = Shift(R(x, f->C), f->Imm, true); SetFlags(1 + 2 * 1, a, b); W(x, f->A, a + b); break; }
                case K.AddsR32: { ulong a = R(x, f->B), b = (uint)Shift(R(x, f->C), f->Imm, false); SetFlags(1 + 2 * 1 + 1, a, b); W(x, f->A, (uint)(a + b)); break; }
                case K.SubsR: { ulong a = R(x, f->B), b = Shift(R(x, f->C), f->Imm, true); SetFlags(1, a, b); W(x, f->A, a - b); break; }
                case K.SubsR32: { ulong a = R(x, f->B), b = (uint)Shift(R(x, f->C), f->Imm, false); SetFlags(2, a, b); W(x, f->A, (uint)(a - b)); break; }
                case K.AndR: W(x, f->A, R(x, f->B) & (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.AndR32: W(x, f->A, (uint)(R(x, f->B) & (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.OrrR: W(x, f->A, R(x, f->B) | (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.OrrR32: W(x, f->A, (uint)(R(x, f->B) | (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.EorR: W(x, f->A, R(x, f->B) ^ (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.EorR32: W(x, f->A, (uint)(R(x, f->B) ^ (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.AndsR: { ulong v = R(x, f->B) & (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); SetFlags(1 + 2 * 2, v, 0); W(x, f->A, v); break; }
                case K.AndsR32: { ulong v = (uint)(R(x, f->B) & (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); SetFlags(1 + 2 * 2 + 1, v, 0); W(x, f->A, v); break; }
                case K.Lsr: x[f->A] = R(x, f->B) >> f->C; break;
                case K.Lsr32: x[f->A] = (uint)R(x, f->B) >> f->C; break;
                case K.Asr: x[f->A] = (ulong)((long)R(x, f->B) >> f->C); break;
                case K.Asr32: x[f->A] = (uint)((int)R(x, f->B) >> f->C); break;
                case K.Lsl: x[f->A] = R(x, f->B) << f->C; break;
                case K.Lsl32: x[f->A] = (uint)(R(x, f->B) << f->C); break;
                case K.Ubfx:
                {
                    int width = (int)f->Imm;
                    ulong v = R(x, f->B) >> f->C;
                    x[f->A] = width >= 64 ? v : v & ((1UL << width) - 1);
                    break;
                }
                case K.Adr: x[f->A] = pc + (ulong)f->Imm; break;
                case K.Adrp: x[f->A] = (pc & ~0xfffUL) + (ulong)f->Imm; break;
                case K.B: t = pc + (ulong)f->Imm; goto Branch;
                case K.Bl: x[30] = pc + 4; t = pc + (ulong)f->Imm; goto Branch;
                case K.BCond: t = Cond(f->C) ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Cbz: t = R(x, f->A) == 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Cbz32: t = (uint)R(x, f->A) == 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Cbnz: t = R(x, f->A) != 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Cbnz32: t = (uint)R(x, f->A) != 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Tbz: t = (R(x, f->A) >> f->C & 1) == 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Tbnz: t = (R(x, f->A) >> f->C & 1) != 0 ? pc + (ulong)f->Imm : pc + 4; goto Branch;
                case K.Br: t = Untag(R(x, f->B)); goto Branch;
                case K.Blr: t = Untag(R(x, f->B)); x[30] = pc + 4; goto Branch;
                case K.Csel: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : R(x, f->C)); break;
                case K.Csel32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : R(x, f->C))); break;
                case K.Csinc: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : R(x, f->C) + 1); break;
                case K.Csinc32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : R(x, f->C) + 1)); break;
                case K.Ld:
                case K.LdPre:
                case K.LdPost:
                {
                    int sz = (int)(f->Imm & 0xff);
                    long imm = f->Imm >> 8;
                    ulong b = x[f->B], va = f->K == K.LdPost ? b : b + (ulong)imm;
                    byte* p = At(va, 1 << (sz & 3), false);
                    if (p == null) goto Refused;
                    W(x, f->A, Load(p, sz));
                    if (f->K != K.Ld) x[f->B] = f->K == K.LdPre ? va : va + (ulong)imm;
                    break;
                }
                case K.St:
                case K.StPre:
                case K.StPost:
                {
                    int sz = (int)(f->Imm & 0xff);
                    long imm = f->Imm >> 8;
                    ulong b = x[f->B], va = f->K == K.StPost ? b : b + (ulong)imm;
                    byte* p = At(va, 1 << (sz & 3), true);
                    if (p == null) goto Refused;
                    Store(p, sz, R(x, f->A));
                    if (f->K != K.St) x[f->B] = f->K == K.StPre ? va : va + (ulong)imm;
                    break;
                }
                case K.Ldp:
                case K.LdpPre:
                case K.LdpPost:
                {
                    int sz = (int)(f->Imm & 0xff), bytes = 1 << (sz & 3);
                    long imm = f->Imm >> 8;
                    ulong b = x[f->B], va = f->K == K.LdpPost ? b : b + (ulong)imm;
                    byte* p = At(va, 2 * bytes, false);
                    if (p == null) goto Refused;
                    ulong v0 = Load(p, sz), v1 = Load(p + bytes, sz);
                    W(x, f->C, v1);
                    W(x, f->A, v0);
                    if (f->K != K.Ldp) x[f->B] = f->K == K.LdpPre ? va : va + (ulong)imm;
                    break;
                }
                case K.Stp:
                case K.StpPre:
                case K.StpPost:
                {
                    int sz = (int)(f->Imm & 0xff), bytes = 1 << (sz & 3);
                    long imm = f->Imm >> 8;
                    ulong b = x[f->B], va = f->K == K.StpPost ? b : b + (ulong)imm;
                    byte* p = At(va, 2 * bytes, true);
                    if (p == null) goto Refused;
                    Store(p, sz, R(x, f->A));
                    Store(p + bytes, sz, R(x, f->C));
                    if (f->K != K.Stp) x[f->B] = f->K == K.StpPre ? va : va + (ulong)imm;
                    break;
                }
                default:
                {
                    int r = f->K == K.Slow ? SlowStep(w, x, pc) : Rare(f, x);
                    if (r == 0) goto Refused;
                    if (r == 2)
                    {
                        t = _pc;
                        goto Branch;
                    }
                    break;
                }
            }
            code++;
            f++;
            continue;
        Branch:
            int ran = (int)(code - first) + 1;
            left -= (ulong)ran;
            _c.FirstTier += ran;
            // Within the page, with nothing translated: on at the target without going back.
            if (hops > 0 && (t >> 12) == (start >> 12) && (t & 3) == 0 && left != 0 && *(int*)*(nint*)(_s + L.Irq) == 0)
            {
                hops--;
                start = t;
                off0 = (uint)(t & 0xfff);
                code = first = (uint*)(page + off0);
                f = fpage + (int)(off0 >> 2);
                end = code + (int)Math.Min((ulong)((PageSize - off0) / 4), left);
                continue;
            }
            _pc = t;
            return true;
        Refused:
            break;
        }
        int k = (int)(code - first);
        _pc = start + 4 * (ulong)k;
        left -= (ulong)k;
        _c.FirstTier += k;
        return false;
    }
}
