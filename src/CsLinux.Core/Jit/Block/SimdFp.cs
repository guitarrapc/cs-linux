using System.Numerics;
using System.Runtime.CompilerServices;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>The groups of <see cref="SimdFp"/>: each a part of the A64 encoding space.</summary>
internal enum Hop : byte
{
    None,
    /// <summary>AdvSIMD three same (vector and scalar), integer and floating point.</summary>
    ThreeSame,
    /// <summary>AdvSIMD two-register miscellaneous (vector and scalar).</summary>
    TwoMisc,
    /// <summary>AdvSIMD across lanes.</summary>
    Across,
    /// <summary>AdvSIMD scalar pairwise.</summary>
    PairScalar,
    /// <summary>AdvSIMD three different.</summary>
    ThreeDiff,
    /// <summary>AdvSIMD copy: DUP (element), SMOV, INS (element), and DUP (scalar).</summary>
    Copy,
    Permute,
    Ext,
    Table,
    /// <summary>AdvSIMD shift by immediate (vector and scalar).</summary>
    ShiftImm,
    /// <summary>AdvSIMD by element (vector and scalar).</summary>
    Element,
    FpDp1,
    FpDp2,
    FpDp3,
    FpCompare,
    FpCondCompare,
    FpSelect,
    FpImm,
    /// <summary>Conversions between floating point and integer registers (not FMOV).</summary>
    FpInt,
    FpFixed,
    Aes,
    Sha3,
    Sha2,
    Crc,
    /// <summary>SHA512H, SHA512H2, SHA512SU0, SHA512SU1 and RAX1 (FEAT_SHA512, FEAT_SHA3).</summary>
    Sha512,
    /// <summary>SDOT and UDOT (vector; FEAT_DotProd).</summary>
    Dot,
}

/// <summary>
/// The guest's AdvSIMD, floating-point, crypto and CRC32 instructions the block translators call
/// out for, on the guest registers in the state (V registers in struct kw_regs): an A64 decoder and
/// executor of its own, written from the Arm ARM pseudocode. <see cref="Classify"/> takes the
/// encodings it runs exactly (others stay with kwemu); <see cref="Exec"/> returns 1 where the
/// instruction is left to kwemu after all (FPCR other than the default, half precision, ...).
/// FPSR's QC and cumulative exception flags are kept (SimdFp.Flags.cs).
/// </summary>
internal static unsafe partial class SimdFp
{
    /// <summary>Flags of <see cref="Insn.HFlags"/>: reads NZCV, writes NZCV.</summary>
    public const int ReadsFlags = 1, WritesFlags = 2;

    private struct Ctx
    {
        public byte* V;
        public ulong* X;
        public nint S;
    }

    private static uint Bits(uint w, int hi, int lo) => (w >> lo) & (uint)((1UL << (hi - lo + 1)) - 1);

    /// <summary>Takes w if it is in a group this runs: <see cref="Insn.Hop"/> and the general registers and flags it uses.</summary>
    public static bool Classify(uint w, ref Insn i)
    {
        var g = Group(w);
        if (g == Hop.None || Run(g, w, null) != 0) return false;
        i.Op = Op.Simd;
        i.Sop = SimdOp.Helper;
        i.Hop = g;
        i.XWrite = -1;
        int rd = (int)(w & 31), rn = (int)Bits(w, 9, 5), rm = (int)Bits(w, 20, 16);
        switch (g)
        {
            case Hop.Copy when Bits(w, 29, 29) == 0 && Bits(w, 14, 11) == 5:
                i.XWrite = (sbyte)rd; // SMOV
                break;
            case Hop.FpInt:
            case Hop.FpFixed:
                // SCVTF and UCVTF read a general register, the rest write one.
                if (Bits(w, 18, 17) == 1) i.XRead = 1u << rn;
                else i.XWrite = (sbyte)rd;
                if (IsFjcvtzs(w)) i.HFlags = WritesFlags;
                break;
            case Hop.Crc:
                i.XRead = 1u << rn | 1u << rm;
                i.XWrite = (sbyte)rd;
                break;
            case Hop.FpCompare:
                i.HFlags = WritesFlags;
                break;
            case Hop.FpCondCompare:
                i.HFlags = ReadsFlags | WritesFlags;
                break;
            case Hop.FpSelect:
                i.HFlags = ReadsFlags;
                break;
        }
        if (i.XWrite == 31) i.XWrite = -1;
        i.XRead &= 0x7fffffff;
        return true;
    }

    private static Hop Group(uint w)
    {
        if ((w & 0x7fe0e000) == 0x1ac04000) return Hop.Crc;
        if ((w & 0xffe0f000) == 0xce608000 || (w & 0xfffffc00) == 0xcec08000) return Hop.Sha512;
        if ((w & 0x9fe0fc00) == 0x0e809400) return Hop.Dot;
        if ((w & 0x0e000000) != 0x0e000000) return Hop.None;
        if ((w & 0x9f200400) == 0x0e200400 || (w & 0xdf200400) == 0x5e200400) return Hop.ThreeSame;
        if ((w & 0x9f3e0c00) == 0x0e200800 || (w & 0xdf3e0c00) == 0x5e200800) return Hop.TwoMisc;
        if ((w & 0x9f3e0c00) == 0x0e300800) return Hop.Across;
        if ((w & 0xdf3e0c00) == 0x5e300800) return Hop.PairScalar;
        if ((w & 0x9f200c00) == 0x0e200000) return Hop.ThreeDiff;
        if ((w & 0x9fe08400) == 0x0e000400 || (w & 0xffe0fc00) == 0x5e000400) return Hop.Copy;
        if ((w & 0xbf208c00) == 0x0e000800) return Hop.Permute;
        if ((w & 0xbfe08400) == 0x2e000000) return Hop.Ext;
        if ((w & 0xbfe08c00) == 0x0e000000) return Hop.Table;
        if (((w & 0x9f800400) == 0x0f000400 || (w & 0xdf800400) == 0x5f000400) && Bits(w, 22, 19) != 0) return Hop.ShiftImm;
        if ((w & 0x9f000400) == 0x0f000000 || (w & 0xdf000400) == 0x5f000000) return Hop.Element;
        if ((w & 0xff3e0c00) == 0x4e280800) return Hop.Aes;
        if ((w & 0xff208c00) == 0x5e000000) return Hop.Sha3;
        if ((w & 0xff3e0c00) == 0x5e280800) return Hop.Sha2;
        if ((w & 0xff207c00) == 0x1e204000) return Hop.FpDp1;
        if ((w & 0xff20fc07) == 0x1e202000) return Hop.FpCompare;
        if ((w & 0xff201fe0) == 0x1e201000) return Hop.FpImm;
        if ((w & 0xff200c00) == 0x1e200400) return Hop.FpCondCompare;
        if ((w & 0xff200c00) == 0x1e200800) return Hop.FpDp2;
        if ((w & 0xff200c00) == 0x1e200c00) return Hop.FpSelect;
        if ((w & 0xff000000) == 0x1f000000) return Hop.FpDp3;
        if ((w & 0x7f20fc00) == 0x1e200000) return Hop.FpInt;
        if ((w & 0x7f200000) == 0x1e000000) return Hop.FpFixed;
        return Hop.None;
    }

    /// <summary>Runs w (of group g) on the state at s: 0, or 1 where kwemu is to run it.</summary>
    public static int Exec(nint s, uint w, int g)
    {
        var c = new Ctx { S = s, X = (ulong*)(s + L.X), V = *(byte**)(s + L.VRegs) };
        return Run((Hop)g, w, &c);
    }

    /// <summary>With c null, only whether it runs w (0) or not; else runs it.</summary>
    private static int Run(Hop g, uint w, Ctx* c)
    {
        if (c != null && g is not (Hop.Crc or Hop.Sha512 or Hop.Dot or Hop.Aes or Hop.Sha3 or Hop.Sha2 or Hop.Copy or Hop.Permute or Hop.Ext or Hop.Table))
        {
            // Floating point other than round to nearest, no flush to zero, no default NaN: kwemu.
            if ((*(uint*)(c->V - 20) & 0x07c00000) != 0) return 1;
        }
        return g switch
        {
            Hop.ThreeSame => ThreeSame(w, c),
            Hop.TwoMisc => TwoMisc(w, c),
            Hop.Across => Across(w, c),
            Hop.PairScalar => PairScalar(w, c),
            Hop.ThreeDiff => ThreeDiff(w, c),
            Hop.Copy => Copy(w, c),
            Hop.Permute => Permute(w, c),
            Hop.Ext => Ext(w, c),
            Hop.Table => Table(w, c),
            Hop.ShiftImm => ShiftImm(w, c),
            Hop.Element => Element(w, c),
            Hop.FpDp1 => FpDp1(w, c),
            Hop.FpDp2 => FpDp2(w, c),
            Hop.FpDp3 => FpDp3(w, c),
            Hop.FpCompare => FpCompare(w, c),
            Hop.FpCondCompare => FpCondCompare(w, c),
            Hop.FpSelect => FpSelect(w, c),
            Hop.FpImm => FpImm(w, c),
            Hop.FpInt => FpInt(w, c),
            Hop.FpFixed => FpFixed(w, c),
            Hop.Aes => Aes(w, c),
            Hop.Sha3 => Sha3(w, c),
            Hop.Sha512 => Sha512(w, c),
            Hop.Dot => Dot(w, c),
            Hop.Sha2 => Sha2(w, c),
            Hop.Crc => Crc(w, c),
            _ => 1,
        };
    }

    // ---- lanes -------------------------------------------------------------------------------

    private static byte* Reg(Ctx* c, int n) => c->V + 16 * n;

    private static ulong Get(byte* p, int i, int es) => es switch
    {
        1 => p[i],
        2 => ((ushort*)p)[i],
        4 => ((uint*)p)[i],
        _ => ((ulong*)p)[i],
    };

    private static long GetS(byte* p, int i, int es) => es switch
    {
        1 => (sbyte)p[i],
        2 => ((short*)p)[i],
        4 => ((int*)p)[i],
        _ => ((long*)p)[i],
    };

    private static void Set(byte* p, int i, int es, ulong v)
    {
        switch (es)
        {
            case 1: p[i] = (byte)v; break;
            case 2: ((ushort*)p)[i] = (ushort)v; break;
            case 4: ((uint*)p)[i] = (uint)v; break;
            default: ((ulong*)p)[i] = v; break;
        }
    }

    /// <summary>Vd = the result's low bytes (8 or 16), the rest of the register zero.</summary>
    private static void Put(Ctx* c, int d, byte* r, int bytes)
    {
        var p = (ulong*)Reg(c, d);
        p[0] = ((ulong*)r)[0];
        p[1] = bytes == 16 ? ((ulong*)r)[1] : 0;
    }

    private static ulong Mask(int es) => es == 8 ? ulong.MaxValue : (1UL << (8 * es)) - 1;

    private static void Qc(Ctx* c) => *(uint*)(c->V - 16) |= 1u << 27;

    private static long SMax(int es) => es == 8 ? long.MaxValue : (1L << (8 * es - 1)) - 1;

    private static long SMin(int es) => es == 8 ? long.MinValue : -(1L << (8 * es - 1));

    /// <summary>v saturated to a signed es-byte value (QC set if it did not fit).</summary>
    private static ulong SatS(Ctx* c, Int128 v, int es)
    {
        if (v > SMax(es)) { Qc(c); return (ulong)SMax(es) & Mask(es); }
        if (v < SMin(es)) { Qc(c); return (ulong)SMin(es) & Mask(es); }
        return (ulong)(long)v & Mask(es);
    }

    private static ulong SatU(Ctx* c, Int128 v, int es)
    {
        if (v > (Int128)Mask(es)) { Qc(c); return Mask(es); }
        if (v < 0) { Qc(c); return 0; }
        return (ulong)v;
    }

    private static Int128 Val(byte* p, int i, int es, bool unsigned) => unsigned ? (Int128)Get(p, i, es) : (Int128)GetS(p, i, es);

    // ---- three same -------------------------------------------------------------------------

    private static int ThreeSame(uint w, Ctx* c)
    {
        bool scalar = Bits(w, 28, 28) == 1, q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 15, 11);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        if (opc >= 0x18) return FpThreeSame(w, c, scalar, q, u, d, n, m);
        if (opc == 3)
        {
            // Logic: AND BIC ORR ORN / EOR BSL BIT BIF (the translators take most).
            if (scalar) return 1;
            if (c == null) return 0;
            ulong* a = (ulong*)Reg(c, n), b = (ulong*)Reg(c, m), dd = (ulong*)Reg(c, d);
            ulong* r = stackalloc ulong[2];
            for (int k = 0; k < 2; k++)
            {
                ulong x = a[k], y = b[k], z = dd[k];
                r[k] = ((u ? 4u : 0u) | size) switch
                {
                    0 => x & y,
                    1 => x & ~y,
                    2 => x | y,
                    3 => x | ~y,
                    4 => x ^ y,
                    5 => y ^ ((x ^ y) & z),
                    6 => z ^ ((x ^ z) & y),
                    _ => z ^ ((x ^ z) & ~y),
                };
            }
            Put(c, d, (byte*)r, q ? 16 : 8);
            return 0;
        }
        int es = 1 << (int)size;
        // Which sizes each operation has.
        bool vec = q || size != 3;
        bool ok = opc switch
        {
            0 or 2 or 4 or 0x0c or 0x0d or 0x0e or 0x0f or 0x12 or 0x14 or 0x15 => !scalar && size != 3,
            1 or 5 or 9 or 0x0b => scalar || vec,
            6 or 7 or 8 or 0x0a or 0x10 or 0x11 => scalar ? size == 3 : vec,
            0x13 => !scalar && (u ? size == 0 : size != 3),
            0x16 => size is 1 or 2,
            0x17 => !scalar && !u && vec,
            _ => false,
        };
        if (!ok) return 1;
        if (c == null) return 0;
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        byte* a2 = Reg(c, n), b2 = Reg(c, m), d2 = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        if (opc is 0x14 or 0x15 or 0x17)
        {
            // Pairwise: lanes of n then m, adjacent pairs.
            int half = lanes / 2;
            for (int k = 0; k < lanes; k++)
            {
                byte* src = k < half ? a2 : b2;
                int j = 2 * (k % half);
                ulong x = Get(src, j, es), y = Get(src, j + 1, es);
                long sx = GetS(src, j, es), sy = GetS(src, j + 1, es);
                ulong r = opc switch
                {
                    0x17 => x + y,
                    0x14 => u ? Math.Max(x, y) : (ulong)Math.Max(sx, sy),
                    _ => u ? Math.Min(x, y) : (ulong)Math.Min(sx, sy),
                };
                Set(res, k, es, r & Mask(es));
            }
            Put(c, d, res, bytes);
            return 0;
        }
        int bits = 8 * es;
        if (opc == 8 && es == 1)
        {
            // SSHL/USHL .8B/.16B (glibc's string functions): bytes straight, no 128-bit arithmetic.
            for (int k = 0; k < lanes; k++)
            {
                int sh = (sbyte)b2[k];
                int r = sh >= 0 ? (sh >= 8 ? 0 : a2[k] << sh) : u ? (sh <= -8 ? 0 : a2[k] >> -sh) : (sbyte)a2[k] >> Math.Min(-sh, 7);
                res[k] = (byte)r;
            }
            Put(c, d, res, bytes);
            return 0;
        }
        for (int k = 0; k < lanes; k++)
        {
            ulong x = Get(a2, k, es), y = Get(b2, k, es), z = Get(d2, k, es);
            long sx = GetS(a2, k, es), sy = GetS(b2, k, es);
            ulong r;
            switch (opc)
            {
                case 0: r = u ? (x + y) >> 1 : (ulong)((sx + sy) >> 1); break;
                case 1: r = u ? SatU(c, (Int128)x + y, es) : SatS(c, (Int128)sx + sy, es); break;
                case 2: r = u ? (x + y + 1) >> 1 : (ulong)((sx + sy + 1) >> 1); break;
                case 4: r = u ? (ulong)(((long)x - (long)y) >> 1) : (ulong)((sx - sy) >> 1); break;
                case 5: r = u ? SatU(c, (Int128)x - y, es) : SatS(c, (Int128)sx - sy, es); break;
                case 6: r = (u ? x > y : sx > sy) ? ulong.MaxValue : 0; break;
                case 7: r = (u ? x >= y : sx >= sy) ? ulong.MaxValue : 0; break;
                case 8: case 9: case 0x0a: case 0x0b:
                    r = ShiftReg(c, x, sx, (sbyte)y, es, u, round: opc is 0x0a or 0x0b, sat: opc is 9 or 0x0b);
                    break;
                case 0x0c: r = u ? Math.Max(x, y) : (ulong)Math.Max(sx, sy); break;
                case 0x0d: r = u ? Math.Min(x, y) : (ulong)Math.Min(sx, sy); break;
                case 0x0e: r = u ? (x > y ? x - y : y - x) : (ulong)Math.Abs(sx - sy); break;
                case 0x0f: r = z + (u ? (x > y ? x - y : y - x) : (ulong)Math.Abs(sx - sy)); break;
                case 0x10: r = u ? x - y : x + y; break;
                case 0x11: r = (u ? x == y : (x & y) != 0) ? ulong.MaxValue : 0; break;
                case 0x12: r = u ? z - x * y : z + x * y; break;
                case 0x13: r = u ? Pmul(x, y, bits) : x * y; break;
                default:
                {
                    // SQDMULH, SQRDMULH: (2ab (+ rounding)) >> bits, saturated.
                    Int128 p = (Int128)sx * sy * 2 + (u ? (Int128)1 << (bits - 1) : 0);
                    r = SatS(c, p >> bits, es);
                    break;
                }
            }
            Set(res, k, es, r & Mask(es));
        }
        Put(c, d, res, bytes);
        return 0;
    }

    private static ulong Pmul(ulong x, ulong y, int bits)
    {
        ulong r = 0;
        for (int b = 0; b < bits; b++)
            if ((y >> b & 1) != 0) r ^= x << b;
        return r;
    }

    /// <summary>SSHL/USHL and their rounding and saturating forms: x shifted by sh (negative: right).</summary>
    private static ulong ShiftReg(Ctx* c, ulong x, long sx, int sh, int es, bool unsigned, bool round, bool sat)
    {
        int bits = 8 * es;
        Int128 v = unsigned ? (Int128)x : (Int128)sx;
        Int128 r;
        if (sh >= 0)
        {
            r = sh >= bits ? (v == 0 ? 0 : (v > 0 ? (Int128)1 << (bits + 1) : -((Int128)1 << (bits + 1)))) : v << sh;
        }
        else
        {
            int s = -sh;
            if (round)
            {
                r = s > bits + 1 ? 0 : (v + ((Int128)1 << (s - 1))) >> s;
            }
            else
            {
                r = s >= bits + 1 ? (v < 0 ? -1 : 0) : v >> s;
            }
        }
        if (sat) return unsigned ? SatU(c, r, es) : SatS(c, r, es);
        return Lo(r) & Mask(es);
    }

    private static ulong Lo(Int128 v) => unchecked((ulong)v);

    // ---- floating point ----------------------------------------------------------------------

    private const ulong DefaultNaN64 = 0x7ff8000000000000, DefaultNaN32 = 0x7fc00000;

    private static bool IsNaN(ulong v, int es) => es == 8 ? (v & 0x7fffffffffffffff) > 0x7ff0000000000000 : (v & 0x7fffffff) > 0x7f800000;

    private static bool IsSNaN(ulong v, int es) => IsNaN(v, es) && (es == 8 ? (v & 0x0008000000000000) == 0 : (v & 0x00400000) == 0);

    private static ulong Quiet(ulong v, int es) => v | (es == 8 ? 0x0008000000000000UL : 0x00400000UL);

    private static ulong DefNaN(int es) => es == 8 ? DefaultNaN64 : DefaultNaN32;

    private static ulong SignBit(int es) => es == 8 ? 1UL << 63 : 1UL << 31;

    private static bool IsZero(ulong v, int es) => (v & ~SignBit(es) & Mask(es)) == 0;

    private static bool IsInf(ulong v, int es) => es == 8 ? (v & 0x7fffffffffffffff) == 0x7ff0000000000000 : (v & 0x7fffffff) == 0x7f800000;

    private static double Dbl(ulong v, int es) => es == 8 ? BitConverter.UInt64BitsToDouble(v) : BitConverter.UInt32BitsToSingle((uint)v);

    private static ulong Raw(double v, int es) => es == 8 ? BitConverter.DoubleToUInt64Bits(v) : BitConverter.SingleToUInt32Bits((float)v);

    /// <summary>FPProcessNaNs: the NaN result of an operation on a and b (one at least a NaN).</summary>
    private static ulong NaNs(ulong a, ulong b, int es)
    {
        if (IsSNaN(a, es)) return Quiet(a, es);
        if (IsSNaN(b, es)) return Quiet(b, es);
        if (IsNaN(a, es)) return a;
        return b;
    }

    private static ulong NaNs3(ulong a, ulong b, ulong d, int es)
    {
        if (IsSNaN(a, es)) return Quiet(a, es);
        if (IsSNaN(b, es)) return Quiet(b, es);
        if (IsSNaN(d, es)) return Quiet(d, es);
        if (IsNaN(a, es)) return a;
        if (IsNaN(b, es)) return b;
        return d;
    }

    private static ulong Arith(double r, int es) => double.IsNaN(r) ? DefNaN(es) : Raw(r, es);

    private const int FAdd = 0, FSub = 1, FMul = 2, FDiv = 3, FMax = 4, FMin = 5, FMaxNm = 6, FMinNm = 7, FMulX = 8, FAbd = 9, FNMul = 10;

    /// <summary>A two-operand floating-point operation on es-byte values.</summary>
    private static ulong Bin(Ctx* c, int op, ulong a, ulong b, int es)
    {
        if (op is FMaxNm or FMinNm)
        {
            bool qa = IsNaN(a, es) && !IsSNaN(a, es), qb = IsNaN(b, es) && !IsSNaN(b, es);
            if (qa && !IsNaN(b, es)) a = b;
            else if (qb && !IsNaN(a, es)) b = a;
            op = op == FMaxNm ? FMax : FMin;
        }
        if (IsNaN(a, es) || IsNaN(b, es))
        {
            if (IsSNaN(a, es) || IsSNaN(b, es)) Raise(c, Ioc);
            ulong n = NaNs(a, b, es);
            return op switch
            {
                FAbd => n & ~SignBit(es),
                FNMul => n ^ SignBit(es),
                _ => n,
            };
        }
        double x = Dbl(a, es), y = Dbl(b, es);
        switch (op)
        {
            case FAdd:
            case FSub:
            case FAbd:
            {
                if (op != FAdd) y = -y;
                double r = es == 8 ? x + y : (float)x + (float)y;
                AddFlags(c, x, y, r, es);
                ulong v = Arith(r, es);
                return op == FAbd ? v & ~SignBit(es) : v;
            }
            case FMulX when IsInf(a, es) && IsZero(b, es) || IsZero(a, es) && IsInf(b, es):
                return Raw(2.0, es) | ((a ^ b) & SignBit(es));
            case FMul:
            case FMulX:
            case FNMul:
            {
                double r = es == 8 ? x * y : (float)x * (float)y;
                MulFlags(c, x, y, r, es);
                ulong v = Arith(r, es);
                return op == FNMul ? v ^ SignBit(es) : v;
            }
            case FDiv:
            {
                double r = es == 8 ? x / y : (float)x / (float)y;
                DivFlags(c, x, y, r, es);
                return Arith(r, es);
            }
            case FMax:
                if (IsZero(a, es) && IsZero(b, es)) return a & b;
                return x > y ? a : b;
            default:
                if (IsZero(a, es) && IsZero(b, es)) return a | b;
                return x < y ? a : b;
        }
    }

    /// <summary>FPMulAdd: addend + n * m, fused.</summary>
    private static ulong MulAdd(Ctx* c, ulong add, ulong n, ulong m, int es)
    {
        bool invalidProduct = IsInf(n, es) && IsZero(m, es) || IsZero(n, es) && IsInf(m, es);
        if (IsNaN(add, es) || IsNaN(n, es) || IsNaN(m, es))
        {
            if (IsNaN(add, es) && !IsSNaN(add, es) && invalidProduct && !IsSNaN(n, es) && !IsSNaN(m, es))
            {
                Raise(c, Ioc);
                return DefNaN(es);
            }
            if (IsSNaN(add, es) || IsSNaN(n, es) || IsSNaN(m, es)) Raise(c, Ioc);
            return NaNs3(add, n, m, es);
        }
        return Fused(c, Dbl(n, es), Dbl(m, es), Dbl(add, es), es);
    }

    /// <summary>n * m + a, rounded once, with its flags; none is a NaN.</summary>
    private static ulong Fused(Ctx* c, double n, double m, double a, int es)
    {
        double r = es == 8 ? Math.FusedMultiplyAdd(n, m, a) : MathF.FusedMultiplyAdd((float)n, (float)m, (float)a);
        MulAddFlags(c, n, m, a, r, es);
        return Arith(r, es);
    }

    /// <summary>The least magnitudes that halve exactly (2^-1021, 2^-125).</summary>
    private static readonly double s_halvable = Math.ScaleB(1.0, -1021);
    private static readonly float s_halvableF = MathF.ScaleB(1f, -125);

    /// <summary>FRECPS (3 - 1 = 2) and FRSQRTS: (k - n * m) (halved for FRSQRTS), fused.</summary>
    private static ulong Step(Ctx* c, ulong n, ulong m, int es, bool rsqrt)
    {
        n ^= SignBit(es);
        if (IsNaN(n, es) || IsNaN(m, es))
        {
            if (IsSNaN(n, es) || IsSNaN(m, es)) Raise(c, Ioc);
            return NaNs(n, m, es);
        }
        if (IsInf(n, es) && IsZero(m, es) || IsZero(n, es) && IsInf(m, es)) return Raw(rsqrt ? 1.5 : 2.0, es);
        double a = Dbl(n, es), b = Dbl(m, es);
        if (!rsqrt) return Fused(c, a, b, 2.0, es);
        // (3 + a b) / 2 rounded once: halve an operand that halves exactly (a normal one), so
        // that neither a second rounding nor an overflow before the halving changes the result.
        double halvable = es == 8 ? s_halvable : s_halvableF;
        if (Math.Abs(a) >= halvable) return Fused(c, a * 0.5, b, 1.5, es);
        if (Math.Abs(b) >= halvable) return Fused(c, a, b * 0.5, 1.5, es);
        // A product far below 3's last bit, or a zero.
        if (a != 0 && b != 0) Raise(c, Ixc);
        return Raw(1.5, es);
    }

    /// <summary>FCMEQ/FCMGE/FCMGT (0, 1, 2) and FACGE/FACGT (3, 4): all ones or zero.</summary>
    private static ulong FCmp(Ctx* c, int op, ulong a, ulong b, int es)
    {
        if (IsNaN(a, es) || IsNaN(b, es))
        {
            // Equality takes a quiet NaN without a flag, an order does not.
            if (op != 0 || IsSNaN(a, es) || IsSNaN(b, es)) Raise(c, Ioc);
            return 0;
        }
        double x = Dbl(a, es), y = Dbl(b, es);
        if (op >= 3)
        {
            x = Math.Abs(x);
            y = Math.Abs(y);
        }
        bool r = op switch
        {
            0 => x == y,
            1 or 3 => x >= y,
            _ => x > y,
        };
        return r ? Mask(es) : 0;
    }

    private static int FpThreeSame(uint w, Ctx* c, bool scalar, bool q, bool u, int d, int n, int m)
    {
        bool hi = Bits(w, 23, 23) == 1, sz = Bits(w, 22, 22) == 1;
        uint opc = Bits(w, 15, 11) & 7;
        int es = sz ? 8 : 4;
        if (!scalar && sz && !q) return 1;
        // (op, kind): kind 0 arithmetic, 1 compare, 2 multiply-add, 3 step, 4 pairwise.
        int op, kind = 0;
        switch ((u ? 1 : 0, hi ? 1 : 0, opc))
        {
            case (0, 0, 0): op = FMaxNm; break;
            case (0, 0, 1): (op, kind) = (0, 2); break;
            case (0, 0, 2): op = FAdd; break;
            case (0, 0, 3): op = FMulX; break;
            case (0, 0, 4): (op, kind) = (0, 1); break;
            case (0, 0, 6): op = FMax; break;
            case (0, 0, 7): (op, kind) = (0, 3); break;
            case (0, 1, 0): op = FMinNm; break;
            case (0, 1, 1): (op, kind) = (1, 2); break;
            case (0, 1, 2): op = FSub; break;
            case (0, 1, 6): op = FMin; break;
            case (0, 1, 7): (op, kind) = (1, 3); break;
            case (1, 0, 0): (op, kind) = (FMaxNm, 4); break;
            case (1, 0, 2): (op, kind) = (FAdd, 4); break;
            case (1, 0, 3): op = FMul; break;
            case (1, 0, 4): (op, kind) = (1, 1); break;
            case (1, 0, 5): (op, kind) = (3, 1); break;
            case (1, 0, 6): (op, kind) = (FMax, 4); break;
            case (1, 0, 7): op = FDiv; break;
            case (1, 1, 0): (op, kind) = (FMinNm, 4); break;
            case (1, 1, 2): op = FAbd; break;
            case (1, 1, 4): (op, kind) = (2, 1); break;
            case (1, 1, 5): (op, kind) = (4, 1); break;
            case (1, 1, 6): (op, kind) = (FMin, 4); break;
            default: return 1;
        }
        // Scalar forms: FMULX, FRECPS, FRSQRTS, the compares, FABD.
        if (scalar && !(op == FMulX && kind == 0 || kind is 1 or 3 || op == FAbd && kind == 0)) return 1;
        if (c == null) return 0;
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        byte* a2 = Reg(c, n), b2 = Reg(c, m), d2 = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        for (int k = 0; k < lanes; k++)
        {
            ulong r;
            if (kind == 4)
            {
                byte* src = k < lanes / 2 ? a2 : b2;
                int j = 2 * (k % (lanes / 2));
                r = Bin(c, op, Get(src, j, es), Get(src, j + 1, es), es);
            }
            else
            {
                ulong x = Get(a2, k, es), y = Get(b2, k, es);
                r = kind switch
                {
                    0 => Bin(c, op, x, y, es),
                    1 => FCmp(c, op, x, y, es),
                    2 => MulAdd(c, Get(d2, k, es), op == 1 ? x ^ SignBit(es) : x, y, es),
                    _ => Step(c, x, y, es, op == 1),
                };
            }
            Set(res, k, es, r);
        }
        Put(c, d, res, bytes);
        return 0;
    }

    // ---- two-register miscellaneous ---------------------------------------------------------

    private static int TwoMisc(uint w, Ctx* c)
    {
        bool scalar = Bits(w, 28, 28) == 1, q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 16, 12);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        int es = 1 << (int)size;
        if (opc >= 0x0c && opc != 0x12 && opc != 0x13 && opc != 0x14 || opc is 0x16 or 0x17)
            return FpTwoMisc(w, c, scalar, q, u, d, n);
        bool ok = (u ? 1 : 0, opc) switch
        {
            (0, 0) => !scalar && size != 3,
            (1, 0) => !scalar && size <= 1,
            (0, 1) => !scalar && size == 0,
            (_, 2) or (_, 6) => !scalar && size != 3,
            (_, 3) or (_, 7) => scalar || q || size != 3,
            (_, 4) => !scalar && size != 3,
            (0, 5) => !scalar && size == 0,
            (1, 5) => !scalar && size <= 1,
            (_, 8) or (_, 9) or (0, 0x0a) or (_, 0x0b) => scalar ? size == 3 : q || size != 3,
            (_, 0x12) => !scalar ? size != 3 : u && size != 3,
            (1, 0x13) => !scalar && size != 3,
            (_, 0x14) => size != 3,
            _ => false,
        };
        if (opc == 0x12 && !u && scalar) ok = false;
        if (!ok) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n), dd = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        switch (opc)
        {
            case 0:
            case 1:
            {
                // REV64 / REV32 / REV16: element order reversed within each container.
                int container = opc == 1 ? 2 : u ? 4 : 8, per = container / es;
                for (int k = 0; k < lanes; k++)
                    Set(res, k, es, Get(a, (k / per) * per + (per - 1 - k % per), es));
                break;
            }
            case 2:
            case 6:
            {
                // SADDLP/UADDLP (and accumulating SADALP/UADALP): pairs to double width.
                int ew = 2 * es, wl = bytes / ew;
                for (int k = 0; k < wl; k++)
                {
                    ulong v = u ? Get(a, 2 * k, es) + Get(a, 2 * k + 1, es) : (ulong)(GetS(a, 2 * k, es) + GetS(a, 2 * k + 1, es));
                    if (opc == 6) v += Get(dd, k, ew);
                    Set(res, k, ew, v & Mask(ew));
                }
                break;
            }
            case 3:
                // SUQADD (unsigned into signed) / USQADD (signed into unsigned).
                for (int k = 0; k < lanes; k++)
                    Set(res, k, es, u ? SatU(c, (Int128)Get(dd, k, es) + GetS(a, k, es), es) : SatS(c, (Int128)GetS(dd, k, es) + Get(a, k, es), es));
                break;
            case 4:
                for (int k = 0; k < lanes; k++)
                {
                    int bits = 8 * es;
                    ulong x = Get(a, k, es);
                    int r;
                    if (u) r = x == 0 ? bits : BitOperations.LeadingZeroCount(x) - (64 - bits);
                    else
                    {
                        ulong y = (x ^ (x >> 1)) & (Mask(es) >> 1);
                        r = y == 0 ? bits - 1 : BitOperations.LeadingZeroCount(y) - (64 - bits) - 1;
                    }
                    Set(res, k, es, (ulong)r);
                }
                break;
            case 5:
                for (int k = 0; k < bytes; k++)
                {
                    ulong x = Get(a, k, 1);
                    Set(res, k, 1, !u ? (ulong)BitOperations.PopCount(x) : size == 0 ? ~x & 0xff : (ulong)(byte)(ReverseBits((byte)x)));
                }
                break;
            case 7:
                for (int k = 0; k < lanes; k++)
                {
                    Int128 v = GetS(a, k, es);
                    Set(res, k, es, SatS(c, u ? -v : v < 0 ? -v : v, es));
                }
                break;
            case 8: case 9: case 0x0a: case 0x0b:
                for (int k = 0; k < lanes; k++)
                {
                    long x = GetS(a, k, es);
                    ulong r = (u ? 1 : 0, opc) switch
                    {
                        (0, 8) => x > 0 ? ulong.MaxValue : 0,
                        (1, 8) => x >= 0 ? ulong.MaxValue : 0,
                        (0, 9) => x == 0 ? ulong.MaxValue : 0,
                        (1, 9) => x <= 0 ? ulong.MaxValue : 0,
                        (0, 0x0a) => x < 0 ? ulong.MaxValue : 0,
                        (0, 0x0b) => (ulong)(x < 0 ? -x : x),
                        _ => (ulong)-x,
                    };
                    Set(res, k, es, r & Mask(es));
                }
                break;
            case 0x12:
            case 0x14:
            {
                // XTN, SQXTUN, SQXTN, UQXTN: to half width, into the low or (Q, "2") high half.
                int src = 2 * es, nl = 8 / es, at = !scalar && q ? 8 : 0;
                if (scalar) nl = 1;
                if (!scalar && q) *(ulong*)res = *(ulong*)dd;
                for (int k = 0; k < nl; k++)
                {
                    ulong r;
                    if (opc == 0x12 && !u) r = Get(a, k, src) & Mask(es);
                    else if (opc == 0x12) r = SatU(c, GetS(a, k, src), es);
                    else r = u ? SatU(c, Get(a, k, src), es) : SatS(c, GetS(a, k, src), es);
                    Set(res + at, k, es, r);
                }
                Put(c, d, res, scalar ? es : q ? 16 : 8);
                return 0;
            }
            default:
            {
                // SHLL: widen by the element size.
                int nl = 8 / es, from = q ? 8 : 0;
                for (int k = 0; k < nl; k++) Set(res, k, 2 * es, Get(a + from, k, es) << (8 * es));
                Put(c, d, res, 16);
                return 0;
            }
        }
        Put(c, d, res, bytes);
        return 0;
    }

    private static uint ReverseBits(byte b) => (uint)(((b * 0x0202020202UL) & 0x010884422010UL) % 1023);

    /// <summary>Rounds x per mode: 0 to nearest even, 1 toward +inf, 2 toward -inf, 3 toward zero, 4 to nearest away from zero.</summary>
    private static double RoundMode(double x, int mode) => mode switch
    {
        0 => Math.Round(x, MidpointRounding.ToEven),
        1 => Math.Ceiling(x),
        2 => Math.Floor(x),
        3 => Math.Truncate(x),
        _ => Math.Round(x, MidpointRounding.AwayFromZero),
    };

    /// <summary>FRINT*: x rounded to an integral value, the sign of a zero result kept; FRINTX (exact) flags a change.</summary>
    private static ulong RoundInt(Ctx* c, ulong v, int es, int mode, bool exact = false)
    {
        if (IsNaN(v, es))
        {
            if (IsSNaN(v, es)) Raise(c, Ioc);
            return Quiet(v, es);
        }
        if (IsInf(v, es) || IsZero(v, es)) return v;
        double r = RoundMode(Dbl(v, es), mode);
        if (exact && r != Dbl(v, es)) Raise(c, Ixc);
        ulong b = Raw(r, es);
        if (r == 0) b = (b & ~SignBit(es)) | (v & SignBit(es));
        return b;
    }

    /// <summary>FCVT*S / FCVT*U: v to an integer of ibits, rounded per mode, saturated (NaN: 0).</summary>
    private static ulong ToInt(Ctx* c, ulong v, int es, int mode, int ibits, bool unsigned, int fbits = 0)
    {
        if (IsNaN(v, es))
        {
            Raise(c, Ioc);
            return 0;
        }
        double x = Dbl(v, es);
        if (fbits != 0) x = Math.ScaleB(x, fbits);
        double t = RoundMode(x, mode);
        // Out of range is invalid, not inexact.
        double low = unsigned ? 0 : -Math.ScaleB(1.0, ibits - 1), high = Math.ScaleB(1.0, unsigned ? ibits : ibits - 1);
        if (t < low || t >= high)
        {
            Raise(c, Ioc);
            if (unsigned) return t < low ? 0 : ibits == 64 ? ulong.MaxValue : (1UL << ibits) - 1;
            return t < low ? 1UL << (ibits - 1) : (1UL << (ibits - 1)) - 1;
        }
        if (t != x) Raise(c, Ixc);
        ulong r = unsigned ? (ulong)t : (ulong)(long)t;
        return ibits == 64 ? r : r & ((1UL << ibits) - 1);
    }

    /// <summary>SCVTF / UCVTF: an integer (fbits fraction bits) to es bytes, rounded to nearest once.</summary>
    private static ulong FromInt(Ctx* c, ulong v, bool unsigned, int es, int fbits = 0)
    {
        IntegerFlags(c, unsigned || (long)v >= 0 ? v : (ulong)-(long)v, es);
        if (es == 8)
        {
            double r = unsigned && v > long.MaxValue ? (double)(long)((v >> 1) | (v & 1)) * 2.0 : (double)(long)v;
            return Raw(fbits != 0 ? Math.ScaleB(r, -fbits) : r, 8);
        }
        float f;
        if (unsigned && v > long.MaxValue) f = (float)(long)((v >> 1) | (v & 1)) * 2f;
        else f = unsigned ? (float)(long)v : (float)(long)v;
        if (fbits != 0) f = MathF.ScaleB(f, -fbits);
        return BitConverter.SingleToUInt32Bits(f);
    }

    private static ulong Sqrt(Ctx* c, ulong v, int es)
    {
        if (IsNaN(v, es))
        {
            if (IsSNaN(v, es)) Raise(c, Ioc);
            return Quiet(v, es);
        }
        if (IsZero(v, es)) return v;
        if ((v & SignBit(es)) != 0)
        {
            Raise(c, Ioc);
            return DefNaN(es);
        }
        double x = Dbl(v, es), r = es == 8 ? Math.Sqrt(x) : MathF.Sqrt((float)x);
        SqrtFlags(c, x, r);
        return Raw(r, es);
    }

    /// <summary>FCVT between single (4) and double (8) precision.</summary>
    private static ulong Convert(Ctx* c, ulong v, int from, int to)
    {
        if (IsNaN(v, from))
        {
            if (IsSNaN(v, from)) Raise(c, Ioc);
            ulong sign = (v & SignBit(from)) != 0 ? SignBit(to) : 0;
            if (from == 8)
                return sign | 0x7fc00000 | (v >> 29 & 0x3fffff);
            return sign | 0x7ff8000000000000 | ((v & 0x3fffff) << 29);
        }
        double x = Dbl(v, from);
        if (to == 8) return BitConverter.DoubleToUInt64Bits(x);
        float r = (float)x;
        NarrowFlags(c, x, r, 4);
        return BitConverter.SingleToUInt32Bits(r);
    }

    private static int FpTwoMisc(uint w, Ctx* c, bool scalar, bool q, bool u, int d, int n)
    {
        bool hi = Bits(w, 23, 23) == 1, sz = Bits(w, 22, 22) == 1;
        uint opc = Bits(w, 16, 12);
        int es = sz ? 8 : 4;
        if (!scalar && sz && !q && opc is not (0x16 or 0x17)) return 1;
        // kind: 1 compare with zero (op), 2 FABS/FNEG, 3 FRINT (mode), 4 FCVT to int (mode), 5 int to FP, 6 FSQRT, 7 FCVTN/FCVTL.
        int kind, op = 0;
        switch ((u ? 1 : 0, hi ? 1 : 0, opc))
        {
            case (0, 1, 0x0c): (kind, op) = (1, 2); break; // FCMGT #0
            case (1, 1, 0x0c): (kind, op) = (1, 1); break; // FCMGE #0
            case (0, 1, 0x0d): (kind, op) = (1, 0); break; // FCMEQ #0
            case (1, 1, 0x0d): (kind, op) = (1, 5); break; // FCMLE #0
            case (0, 1, 0x0e): (kind, op) = (1, 6); break; // FCMLT #0
            case (0, 1, 0x0f): (kind, op) = (2, 0); break;
            case (1, 1, 0x0f): (kind, op) = (2, 1); break;
            case (0, 0, 0x18): (kind, op) = (3, 0); break;
            case (0, 1, 0x18): (kind, op) = (3, 1); break;
            case (0, 0, 0x19): (kind, op) = (3, 2); break;
            case (0, 1, 0x19): (kind, op) = (3, 3); break;
            case (1, 0, 0x18): (kind, op) = (3, 4); break;
            case (1, 0, 0x19): (kind, op) = (3, 0); break; // FRINTX (FPCR's mode: nearest)
            case (1, 1, 0x19): (kind, op) = (3, 0); break; // FRINTI
            case (_, 0, 0x1a): (kind, op) = (4, 0); break;
            case (_, 1, 0x1a): (kind, op) = (4, 1); break;
            case (_, 0, 0x1b): (kind, op) = (4, 2); break;
            case (_, 1, 0x1b): (kind, op) = (4, 3); break;
            case (_, 0, 0x1c): (kind, op) = (4, 4); break;
            case (_, 0, 0x1d): kind = 5; break;
            case (1, 1, 0x1f): kind = 6; break;
            case (0, 0, 0x16): case (0, 0, 0x17): kind = 7; break;
            default: return 1;
        }
        if (scalar && kind is 2 or 3 or 6 or 7) return 1;
        if (kind == 7 && scalar) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        if (kind == 7)
        {
            // FCVTN (to elements of half the size, into the low or high half) and FCVTL (from either half).
            if (!sz && opc == 0x16)
            {
                if (q) *(ulong*)res = *(ulong*)Reg(c, d);
                for (int k = 0; k < 4; k++) Set(res + (q ? 8 : 0), k, 2, ToHalf(c, Get(a, k, 4), 4));
                Put(c, d, res, q ? 16 : 8);
            }
            else if (!sz)
            {
                for (int k = 0; k < 4; k++) Set(res, k, 4, FromHalf(c, (ushort)Get(a + (q ? 8 : 0), k, 2), 4));
                Put(c, d, res, 16);
            }
            else if (opc == 0x16)
            {
                if (q) *(ulong*)res = *(ulong*)Reg(c, d);
                for (int k = 0; k < 2; k++) Set(res + (q ? 8 : 0), k, 4, Convert(c, Get(a, k, 8), 8, 4));
                Put(c, d, res, q ? 16 : 8);
            }
            else
            {
                for (int k = 0; k < 2; k++) Set(res, k, 8, Convert(c, Get(a + (q ? 8 : 0), k, 4), 4, 8));
                Put(c, d, res, 16);
            }
            return 0;
        }
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        for (int k = 0; k < lanes; k++)
        {
            ulong x = Get(a, k, es), r;
            switch (kind)
            {
                case 1:
                    r = op switch
                    {
                        5 => FCmp(c, 1, 0, x, es), // 0 >= x
                        6 => FCmp(c, 2, 0, x, es), // 0 > x
                        _ => FCmp(c, op, x, 0, es),
                    };
                    break;
                case 2: r = op == 0 ? x & ~SignBit(es) : x ^ SignBit(es); break;
                case 3: r = RoundInt(c, x, es, op, u && !hi && opc == 0x19); break;
                case 4: r = ToInt(c, x, es, op switch { 0 => 0, 1 => 1, 2 => 2, 3 => 3, _ => 4 }, 8 * es, u); break;
                case 5: r = FromInt(c, es == 8 ? x : (u ? x : (ulong)(long)(int)x), u, es); break;
                default: r = Sqrt(c, x, es); break;
            }
            Set(res, k, es, r);
        }
        Put(c, d, res, bytes);
        return 0;
    }

    // ---- across lanes, pairwise ---------------------------------------------------------------

    private static int Across(uint w, Ctx* c)
    {
        bool q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 16, 12);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), es = 1 << (int)size;
        if (opc is 0x0c or 0x0f)
        {
            // FMAXNMV, FMINNMV, FMAXV, FMINV (4S).
            if (!u || !q || (size & 1) != 0) return 1;
            if (c == null) return 0;
            int op = opc == 0x0c ? (size == 0 ? FMaxNm : FMinNm) : (size == 0 ? FMax : FMin);
            byte* v = Reg(c, n);
            ulong r = Bin(c, op, Bin(c, op, Get(v, 0, 4), Get(v, 1, 4), 4), Bin(c, op, Get(v, 2, 4), Get(v, 3, 4), 4), 4);
            byte* rr = stackalloc byte[16];
            new Span<byte>(rr, 16).Clear();
            Set(rr, 0, 4, r);
            Put(c, d, rr, 16);
            return 0;
        }
        bool ok = opc switch
        {
            3 or 0x0a or 0x1a => size != 3 && (q || size != 2),
            0x1b => !u && size != 3 && (q || size != 2),
            _ => false,
        };
        if (!ok) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n);
        int lanes = (q ? 16 : 8) / es;
        Int128 acc = Val(a, 0, es, u);
        for (int k = 1; k < lanes; k++)
        {
            Int128 x = Val(a, k, es, u);
            acc = opc switch
            {
                3 or 0x1b => acc + x,
                0x0a => acc > x ? acc : x,
                _ => acc < x ? acc : x,
            };
        }
        int oes = opc == 3 ? 2 * es : es;
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        Set(res, 0, oes, Lo(acc) & Mask(oes));
        Put(c, d, res, 16);
        return 0;
    }

    private static int PairScalar(uint w, Ctx* c)
    {
        bool u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 16, 12);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        ulong r;
        if (!u)
        {
            if (opc != 0x1b || size != 3) return 1;
            if (c == null) return 0;
            byte* v = Reg(c, n);
            r = Get(v, 0, 8) + Get(v, 1, 8);
            ((ulong*)Reg(c, d))[0] = r;
            ((ulong*)Reg(c, d))[1] = 0;
            return 0;
        }
        int es = (size & 1) != 0 ? 8 : 4;
        int op;
        switch ((size >> 1, opc))
        {
            case (0, 0x0c): op = FMaxNm; break;
            case (0, 0x0d): op = FAdd; break;
            case (0, 0x0f): op = FMax; break;
            case (1, 0x0c): op = FMinNm; break;
            case (1, 0x0f): op = FMin; break;
            default: return 1;
        }
        if (c == null) return 0;
        byte* a = Reg(c, n);
        r = Bin(c, op, Get(a, 0, es), Get(a, 1, es), es);
        ulong* p = (ulong*)Reg(c, d);
        p[0] = r;
        p[1] = 0;
        return 0;
    }

    // ---- three different ----------------------------------------------------------------------

    private static int ThreeDiff(uint w, Ctx* c)
    {
        bool q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 15, 12);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16), es = 1 << (int)size;
        bool ok = opc switch
        {
            0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 0x0a or 0x0c => size != 3,
            9 or 0x0b or 0x0d => !u && size is 1 or 2,
            0x0e => !u && size is 0 or 3,
            _ => false,
        };
        if (!ok) return 1;
        if (opc == 0x0e && size == 3 && !System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported && !System.Runtime.Intrinsics.Arm.Aes.IsSupported) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n), b = Reg(c, m), dd = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        int ew = 2 * es, half = q ? 8 : 0;
        if (opc == 0x0e && size == 3)
        {
            var x = System.Runtime.Intrinsics.Vector128.Create(Get(a, q ? 1 : 0, 8), 0);
            var y = System.Runtime.Intrinsics.Vector128.Create(Get(b, q ? 1 : 0, 8), 0);
            var p = System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported
                ? System.Runtime.Intrinsics.X86.Pclmulqdq.CarrylessMultiply(x, y, 0)
                : System.Runtime.Intrinsics.Arm.Aes.PolynomialMultiplyWideningLower(System.Runtime.Intrinsics.Vector128.GetLower(x), System.Runtime.Intrinsics.Vector128.GetLower(y));
            *(System.Runtime.Intrinsics.Vector128<ulong>*)res = p;
            Put(c, d, res, 16);
            return 0;
        }
        if (opc is 4 or 6)
        {
            // ADDHN, RADDHN, SUBHN, RSUBHN: the high halves of wide sums, into the low or high half.
            if (q) *(ulong*)res = *(ulong*)dd;
            for (int k = 0; k < 8 / es; k++)
            {
                UInt128 s = opc == 4 ? (UInt128)Get(a, k, ew) + Get(b, k, ew) : (UInt128)Get(a, k, ew) - Get(b, k, ew);
                if (u) s += (UInt128)1 << (8 * es - 1);
                Set(res + half, k, es, (ulong)(s >> (8 * es)) & Mask(es));
            }
            Put(c, d, res, q ? 16 : 8);
            return 0;
        }
        for (int k = 0; k < 8 / es; k++)
        {
            Int128 x = Val(a + half, k, es, u), y = Val(b + half, k, es, u);
            if (opc is 1 or 3) x = Val(a, k, ew, u);
            Int128 acc = Val(dd, k, ew, u);
            Int128 r = opc switch
            {
                0 or 1 => x + y,
                2 or 3 => x - y,
                5 => acc + (x > y ? x - y : y - x),
                7 => x > y ? x - y : y - x,
                8 => acc + x * y,
                0x0a => acc - x * y,
                0x0c => x * y,
                9 => SatS2(c, acc + SatS2(c, 2 * x * y, ew), ew),
                0x0b => SatS2(c, acc - SatS2(c, 2 * x * y, ew), ew),
                0x0d => SatS2(c, 2 * x * y, ew),
                _ => (Int128)Pmul(Get(a + half, k, 1), Get(b + half, k, 1), 8),
            };
            Set(res, k, ew, Lo(r) & Mask(ew));
        }
        Put(c, d, res, 16);
        return 0;
    }

    /// <summary>v saturated to signed es bytes, as a signed value.</summary>
    private static Int128 SatS2(Ctx* c, Int128 v, int es)
    {
        if (v > SMax(es)) { Qc(c); return SMax(es); }
        if (v < SMin(es)) { Qc(c); return SMin(es); }
        return v;
    }

    // ---- copy, permute, EXT, TBL ---------------------------------------------------------------

    private static int Copy(uint w, Ctx* c)
    {
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        uint imm5 = Bits(w, 20, 16);
        if ((imm5 & 0xf) == 0) return 1;
        int log = BitOperations.TrailingZeroCount(imm5), es = 1 << log;
        int idx = (int)(imm5 >> (log + 1));
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        if (Bits(w, 28, 28) == 1)
        {
            // DUP (scalar, element) = MOV Vd(scalar), Vn.T[i].
            if (c == null) return 0;
            Set(res, 0, es, Get(Reg(c, n), idx, es));
            Put(c, d, res, 16);
            return 0;
        }
        bool q = Bits(w, 30, 30) == 1, op = Bits(w, 29, 29) == 1;
        uint imm4 = Bits(w, 14, 11);
        if (op)
        {
            // INS (element): Vd.T[i] = Vn.T[j].
            if (!q) return 1;
            if (c == null) return 0;
            int j = (int)(imm4 >> log);
            Set(Reg(c, d), idx, es, Get(Reg(c, n), j, es));
            return 0;
        }
        if (imm4 == 0)
        {
            if (es == 8 && !q) return 1;
            if (c == null) return 0;
            ulong v = Get(Reg(c, n), idx, es);
            for (int k = 0; k < (q ? 16 : 8) / es; k++) Set(res, k, es, v);
            Put(c, d, res, q ? 16 : 8);
            return 0;
        }
        if (imm4 == 5)
        {
            // SMOV Wd/Xd, Vn.T[i].
            if (es == 8 || es == 4 && !q) return 1;
            if (c == null) return 0;
            long v = GetS(Reg(c, n), idx, es);
            if (d != 31) c->X[d] = q ? (ulong)v : (uint)v;
            return 0;
        }
        return 1;
    }

    private static int Permute(uint w, Ctx* c)
    {
        bool q = Bits(w, 30, 30) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 14, 12);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16), es = 1 << (int)size;
        if (opc is 0 or 4 || size == 3 && !q) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n), b = Reg(c, m);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        int lanes = (q ? 16 : 8) / es, half = lanes / 2, part = (int)(opc >> 2 & 1);
        for (int k = 0; k < lanes; k++)
        {
            ulong v;
            switch (opc & 3)
            {
                case 1: // UZP
                {
                    int j = 2 * k + part;
                    v = j < lanes ? Get(a, j, es) : Get(b, j - lanes, es);
                    break;
                }
                case 2: // TRN
                    v = (k & 1) == 0 ? Get(a, (k & ~1) + part, es) : Get(b, (k & ~1) + part, es);
                    break;
                default: // ZIP
                {
                    int j = part * half + k / 2;
                    v = (k & 1) == 0 ? Get(a, j, es) : Get(b, j, es);
                    break;
                }
            }
            Set(res, k, es, v);
        }
        Put(c, d, res, q ? 16 : 8);
        return 0;
    }

    private static int Ext(uint w, Ctx* c)
    {
        bool q = Bits(w, 30, 30) == 1;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16), pos = (int)Bits(w, 14, 11);
        if (!q && pos >= 8) return 1;
        if (c == null) return 0;
        int bytes = q ? 16 : 8;
        byte* cat = stackalloc byte[32];
        Buffer.MemoryCopy(Reg(c, n), cat, 16, bytes);
        Buffer.MemoryCopy(Reg(c, m), cat + bytes, 16, bytes);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        Buffer.MemoryCopy(cat + pos, res, 16, bytes);
        Put(c, d, res, bytes);
        return 0;
    }

    private static int Table(uint w, Ctx* c)
    {
        bool q = Bits(w, 30, 30) == 1, tbx = Bits(w, 12, 12) == 1;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16), regs = (int)Bits(w, 14, 13) + 1;
        if (c == null) return 0;
        byte* table = stackalloc byte[64];
        for (int k = 0; k < regs; k++) Buffer.MemoryCopy(Reg(c, (n + k) & 31), table + 16 * k, 16, 16);
        byte* idx = stackalloc byte[16];
        Buffer.MemoryCopy(Reg(c, m), idx, 16, 16);
        byte* res = stackalloc byte[16];
        Buffer.MemoryCopy(Reg(c, d), res, 16, 16);
        int bytes = q ? 16 : 8;
        for (int k = 0; k < bytes; k++)
        {
            int i = idx[k];
            if (i < 16 * regs) res[k] = table[i];
            else if (!tbx) res[k] = 0;
        }
        Put(c, d, res, bytes);
        return 0;
    }

    // ---- shifts by immediate ----------------------------------------------------------------

    private static int ShiftImm(uint w, Ctx* c)
    {
        bool scalar = Bits(w, 28, 28) == 1, q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint immh = Bits(w, 22, 19), immhb = Bits(w, 22, 16), opc = Bits(w, 15, 11);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        int log = 31 - BitOperations.LeadingZeroCount(immh), es = 1 << log, bits = 8 * es;
        int right = 2 * bits - (int)immhb, left = (int)immhb - bits;
        bool narrow = opc is 0x10 or 0x11 or 0x12 or 0x13, widen = opc == 0x14;
        if (narrow)
        {
            // Source elements of twice es: es here is the destination's.
            if (immh >= 8) return 1;
            right = 2 * bits - (int)immhb;
        }
        bool ok = (u ? 1 : 0, opc) switch
        {
            (_, 0) or (_, 2) or (_, 4) or (_, 6) => scalar ? immh >= 8 : q || immh < 8,
            (1, 8) => scalar ? immh >= 8 : q || immh < 8,
            (_, 0x0a) => scalar ? immh >= 8 : q || immh < 8,
            (1, 0x0c) or (_, 0x0e) => q || scalar || immh < 8,
            (0, 0x10) or (0, 0x11) => !scalar,
            (1, 0x10) or (1, 0x11) or (_, 0x12) or (_, 0x13) => true,
            (_, 0x14) => !scalar && immh < 8,
            (_, 0x1c) or (_, 0x1f) => immh >= 4 && (scalar || q || immh < 8),
            _ => false,
        };
        if (!ok) return 1;
        if (c == null) return 0;
        byte* a = Reg(c, n), dd = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        if (narrow)
        {
            int src = 2 * es, nl = scalar ? 1 : 8 / es, at = !scalar && q ? 8 : 0;
            if (!scalar && q) *(ulong*)res = *(ulong*)dd;
            bool round = (opc & 1) == 1;
            for (int k = 0; k < nl; k++)
            {
                // SHRN/RSHRN: unsigned source; SQSHRUN/SQRSHRUN: signed; the others by U.
                bool srcUnsigned = opc is 0x10 or 0x11 ? !u : u;
                Int128 v = srcUnsigned ? (Int128)Get(a, k, src) : (Int128)GetS(a, k, src);
                if (round) v += (Int128)1 << (right - 1);
                v >>= right;
                ulong r = (u ? 1 : 0, opc) switch
                {
                    (0, 0x10) or (0, 0x11) => Lo(v) & Mask(es),
                    (1, 0x10) or (1, 0x11) => SatU(c, v, es),
                    (0, _) => SatS(c, v, es),
                    _ => SatU(c, v, es),
                };
                Set(res + at, k, es, r);
            }
            Put(c, d, res, scalar ? es : q ? 16 : 8);
            return 0;
        }
        if (widen)
        {
            int from = q ? 8 : 0;
            for (int k = 0; k < 8 / es; k++)
            {
                ulong v = u ? Get(a + from, k, es) : (ulong)GetS(a + from, k, es);
                Set(res, k, 2 * es, (v << left) & Mask(2 * es));
            }
            Put(c, d, res, 16);
            return 0;
        }
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        for (int k = 0; k < lanes; k++)
        {
            ulong x = Get(a, k, es), z = Get(dd, k, es);
            long sx = GetS(a, k, es);
            ulong r;
            switch (opc)
            {
                case 0: case 2: case 4: case 6:
                {
                    Int128 v = u ? (Int128)x : (Int128)sx;
                    if (opc is 4 or 6) v += (Int128)1 << (right - 1);
                    v >>= right;
                    r = Lo(v);
                    if (opc is 2 or 6) r += z;
                    break;
                }
                case 8: // SRI
                {
                    ulong mask = right >= 64 ? 0 : Mask(es) >> right;
                    r = (z & ~mask) | (right >= 64 ? 0 : x >> right);
                    break;
                }
                case 0x0a:
                    if (!u) r = x << left;
                    else
                    {
                        ulong mask = (Mask(es) << left) & Mask(es);
                        r = (z & ~mask) | (x << left); // SLI
                    }
                    break;
                case 0x0c: r = SatU(c, (Int128)sx << left, es); break; // SQSHLU
                case 0x0e: r = u ? SatU(c, (Int128)x << left, es) : SatS(c, (Int128)sx << left, es); break;
                case 0x1c:
                    r = FromInt(c, es == 8 ? x : u ? x : (ulong)(long)(int)x, u, es, right);
                    break;
                default:
                    r = ToInt(c, x, es, 3, bits, u, right);
                    break;
            }
            Set(res, k, es, r & Mask(es));
        }
        Put(c, d, res, bytes);
        return 0;
    }

    // ---- by element -------------------------------------------------------------------------

    private static int Element(uint w, Ctx* c)
    {
        bool scalar = Bits(w, 28, 28) == 1, q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        uint size = Bits(w, 23, 22), opc = Bits(w, 15, 12), lb = Bits(w, 21, 21), mb = Bits(w, 20, 20), hb = Bits(w, 11, 11);
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        bool fp = opc is 1 or 5 or 9;
        int es, index, m;
        if (fp)
        {
            if (size == 0 || size == 1) return 1; // half precision / reserved
            es = size == 3 ? 8 : 4;
            if (es == 8 && (lb == 1 || !q && !scalar)) return 1;
            index = es == 8 ? (int)hb : (int)(hb << 1 | lb);
            m = (int)Bits(w, 20, 16);
            if (opc != 9 && u) return 1; // FMLA/FMLS have U 0
        }
        else
        {
            if (size is 0 or 3) return 1;
            es = 1 << (int)size;
            index = size == 1 ? (int)(hb << 2 | lb << 1 | mb) : (int)(hb << 1 | lb);
            m = size == 1 ? (int)Bits(w, 19, 16) : (int)Bits(w, 20, 16);
            bool ok = (u ? 1 : 0, opc) switch
            {
                (0, 8) or (1, 0) or (1, 4) => !scalar,
                (_, 0x0a) or (_, 2) or (_, 6) => !scalar,
                (0, 0x0c) or (0, 0x0d) => true,
                (_, 0x0e) => !scalar && size == 2,
                _ => false,
            };
            if (!ok) return 1;
        }
        if (c == null) return 0;
        byte* a = Reg(c, n), b = Reg(c, m), dd = Reg(c, d);
        byte* res = stackalloc byte[16];
        new Span<byte>(res, 16).Clear();
        int bytes = scalar ? es : q ? 16 : 8, lanes = bytes / es;
        if (fp)
        {
            ulong y = Get(b, index, es);
            for (int k = 0; k < lanes; k++)
            {
                ulong x = Get(a, k, es);
                ulong r = opc switch
                {
                    1 => MulAdd(c, Get(dd, k, es), x, y, es),
                    5 => MulAdd(c, Get(dd, k, es), x ^ SignBit(es), y, es),
                    _ => Bin(c, u ? FMulX : FMul, x, y, es),
                };
                Set(res, k, es, r);
            }
            Put(c, d, res, bytes);
            return 0;
        }
        if (opc == 0x0e)
        {
            // SDOT / UDOT by element: each 32-bit lane adds four byte products.
            for (int k = 0; k < lanes; k++)
            {
                long s = (int)Get(dd, k, 4);
                for (int j = 0; j < 4; j++)
                    s += u ? (long)Get(a, 4 * k + j, 1) * (long)Get(b, 4 * index + j, 1) : (long)GetS(a, 4 * k + j, 1) * GetS(b, 4 * index + j, 1);
                Set(res, k, 4, (ulong)s & 0xffffffff);
            }
            Put(c, d, res, bytes);
            return 0;
        }
        if (opc is 0x0a or 2 or 6)
        {
            // SMULL/UMULL, SMLAL/UMLAL, SMLSL/UMLSL by element: long results.
            int ew = 2 * es, half = q ? 8 : 0;
            Int128 y2 = Val(b, index, es, u);
            for (int k = 0; k < 8 / es; k++)
            {
                Int128 x = Val(a + half, k, es, u), acc = Val(dd, k, ew, u);
                Int128 r = opc switch { 0x0a => x * y2, 2 => acc + x * y2, _ => acc - x * y2 };
                Set(res, k, ew, Lo(r) & Mask(ew));
            }
            Put(c, d, res, 16);
            return 0;
        }
        long ys = GetS(b, index, es);
        ulong yu = Get(b, index, es);
        for (int k = 0; k < lanes; k++)
        {
            ulong x = Get(a, k, es), z = Get(dd, k, es);
            ulong r = opc switch
            {
                8 => x * yu,
                0 => z + x * yu,
                4 => z - x * yu,
                _ => SatS(c, ((Int128)GetS(a, k, es) * ys * 2 + (opc == 0x0d ? (Int128)1 << (8 * es - 1) : 0)) >> (8 * es), es),
            };
            Set(res, k, es, r & Mask(es));
        }
        Put(c, d, res, bytes);
        return 0;
    }

    // ---- scalar floating point --------------------------------------------------------------

    private static int Ftype(uint w) => Bits(w, 23, 22) switch { 0 => 4, 1 => 8, _ => 0 };

    private static void PutScalar(Ctx* c, int d, ulong v)
    {
        ulong* p = (ulong*)Reg(c, d);
        p[0] = v;
        p[1] = 0;
    }

    /// <summary>A half-precision number as a single (es 4) or a double (8): exact; a NaN made quiet, its payload at the top.</summary>
    private static ulong FromHalf(Ctx* c, ushort v, int es)
    {
        if ((v & 0x7fff) > 0x7c00)
        {
            if ((v & 0x200) == 0) Raise(c, Ioc);
            return es == 8
                ? (ulong)(v & 0x8000) << 48 | 0x7ff8000000000000 | (ulong)(v & 0x3ff) << 42
                : (uint)(v & 0x8000) << 16 | 0x7fc00000u | (uint)(v & 0x3ff) << 13;
        }
        Half h = BitConverter.UInt16BitsToHalf(v);
        return es == 8 ? BitConverter.DoubleToUInt64Bits((double)h) : BitConverter.SingleToUInt32Bits((float)h);
    }

    /// <summary>A single (es 4) or double (8) rounded to half precision, to nearest even; a NaN made quiet, the top of its payload kept.</summary>
    private static ulong ToHalf(Ctx* c, ulong v, int es)
    {
        if (IsNaN(v, es))
        {
            if (IsSNaN(v, es)) Raise(c, Ioc);
            return es == 8 ? v >> 48 & 0x8000 | 0x7e00 | v >> 42 & 0x3ff : v >> 16 & 0x8000 | 0x7e00 | v >> 13 & 0x3ff;
        }
        double x = Dbl(v, es);
        Half r = (Half)x;
        NarrowFlags(c, x, (double)r, 2);
        return BitConverter.HalfToUInt16Bits(r);
    }

    private static int FpDp1(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        uint opc = Bits(w, 20, 15);
        if (Bits(w, 31, 24) == 0x1e && Bits(w, 23, 22) == 3 && opc is 4 or 5)
        {
            // FCVT from half precision.
            if (c != null) PutScalar(c, d, FromHalf(c, (ushort)Get(Reg(c, n), 0, 2), opc == 4 ? 4 : 8));
            return 0;
        }
        if (es == 0 || Bits(w, 31, 24) != 0x1e) return 1;
        bool ok = opc switch
        {
            0 or 1 or 2 or 3 => true,
            4 => es == 8,
            5 => es == 4,
            7 => true, // to half precision
            8 or 9 or 0x0a or 0x0b or 0x0c or 0x0e or 0x0f => true,
            _ => false,
        };
        if (!ok) return 1;
        if (c == null) return 0;
        ulong x = Get(Reg(c, n), 0, es), r;
        int oes = es;
        switch (opc)
        {
            case 0: r = x; break;
            case 1: r = x & ~SignBit(es); break;
            case 2: r = x ^ SignBit(es); break;
            case 3: r = Sqrt(c, x, es); break;
            case 4: r = Convert(c, x, 8, 4); oes = 4; break;
            case 7: r = ToHalf(c, x, es); oes = 2; break;
            case 5: r = Convert(c, x, 4, 8); oes = 8; break;
            case 8: r = RoundInt(c, x, es, 0); break;
            case 9: r = RoundInt(c, x, es, 1); break;
            case 0x0a: r = RoundInt(c, x, es, 2); break;
            case 0x0b: r = RoundInt(c, x, es, 3); break;
            case 0x0c: r = RoundInt(c, x, es, 4); break;
            default: r = RoundInt(c, x, es, 0, opc == 0x0e); break;
        }
        PutScalar(c, d, r & Mask(oes));
        return 0;
    }

    private static int FpDp2(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        uint opc = Bits(w, 15, 12);
        if (es == 0 || Bits(w, 31, 24) != 0x1e || opc > 8) return 1;
        if (c == null) return 0;
        int op = opc switch { 0 => FMul, 1 => FDiv, 2 => FAdd, 3 => FSub, 4 => FMax, 5 => FMin, 6 => FMaxNm, 7 => FMinNm, _ => FNMul };
        PutScalar(c, d, Bin(c, op, Get(Reg(c, n), 0, es), Get(Reg(c, m), 0, es), es));
        return 0;
    }

    private static int FpDp3(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16), a = (int)Bits(w, 14, 10);
        if (es == 0) return 1;
        if (c == null) return 0;
        bool o1 = Bits(w, 21, 21) == 1, o0 = Bits(w, 15, 15) == 1;
        ulong va = Get(Reg(c, a), 0, es), vn = Get(Reg(c, n), 0, es), vm = Get(Reg(c, m), 0, es);
        if (o1) va ^= SignBit(es);
        if (o0 != o1) vn ^= SignBit(es);
        PutScalar(c, d, MulAdd(c, va, vn, vm, es));
        return 0;
    }

    /// <summary>FCMP's NZCV for a and b; FCMPE (signaling) takes no NaN without a flag.</summary>
    private static uint CompareFlags(Ctx* c, ulong a, ulong b, int es, bool signaling)
    {
        if (IsNaN(a, es) || IsNaN(b, es))
        {
            if (signaling || IsSNaN(a, es) || IsSNaN(b, es)) Raise(c, Ioc);
            return 0x30000000;
        }
        double x = Dbl(a, es), y = Dbl(b, es);
        if (x == y) return 0x60000000;
        return x < y ? 0x80000000 : 0x20000000;
    }

    private static void SetNzcv(Ctx* c, uint nzcv)
    {
        *(uint*)(c->S + L.Nzcv) = nzcv;
        *(int*)(c->S + L.FlagKind) = 0;
    }

    private static uint Nzcv(Ctx* c) => *(uint*)(c->S + L.Nzcv);

    private static bool Holds(uint nzcv, uint cond)
    {
        bool n = (nzcv >> 31 & 1) != 0, z = (nzcv >> 30 & 1) != 0, cf = (nzcv >> 29 & 1) != 0, v = (nzcv >> 28 & 1) != 0;
        bool r = (cond >> 1) switch
        {
            0 => z,
            1 => cf,
            2 => n,
            3 => v,
            4 => cf && !z,
            5 => n == v,
            6 => n == v && !z,
            _ => true,
        };
        return (cond & 1) == 1 && cond != 15 ? !r : r;
    }

    private static int FpCompare(uint w, Ctx* c)
    {
        int es = Ftype(w), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        bool zero = Bits(w, 3, 3) == 1;
        if (es == 0 || zero && m != 0) return 1;
        if (c == null) return 0;
        SetNzcv(c, CompareFlags(c, Get(Reg(c, n), 0, es), zero ? 0 : Get(Reg(c, m), 0, es), es, Bits(w, 4, 4) == 1));
        return 0;
    }

    private static int FpCondCompare(uint w, Ctx* c)
    {
        int es = Ftype(w), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        if (es == 0) return 1;
        if (c == null) return 0;
        uint cond = Bits(w, 15, 12);
        SetNzcv(c, Holds(Nzcv(c), cond) ? CompareFlags(c, Get(Reg(c, n), 0, es), Get(Reg(c, m), 0, es), es, Bits(w, 4, 4) == 1) : Bits(w, 3, 0) << 28);
        return 0;
    }

    private static int FpSelect(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        if (es == 0) return 1;
        if (c == null) return 0;
        PutScalar(c, d, Get(Reg(c, Holds(Nzcv(c), Bits(w, 15, 12)) ? n : m), 0, es));
        return 0;
    }

    private static int FpImm(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31);
        if (es == 0 || Bits(w, 9, 5) != 0) return 1;
        if (c == null) return 0;
        PutScalar(c, d, ExpandImm(Bits(w, 20, 13), es));
        return 0;
    }

    /// <summary>VFPExpandImm: FMOV's 8-bit constant as single or double.</summary>
    public static ulong ExpandImm(uint imm8, int es)
    {
        ulong sign = imm8 >> 7, b6 = imm8 >> 6 & 1, mid = imm8 >> 4 & 3, frac = imm8 & 15;
        if (es == 8)
            return sign << 63 | (b6 ^ 1) << 62 | (b6 != 0 ? 0xffUL << 54 : 0) | mid << 52 | frac << 48;
        return sign << 31 | (b6 ^ 1) << 30 | (b6 != 0 ? 0x1fUL << 25 : 0) | mid << 23 | frac << 19;
    }

    /// <summary>FJCVTZS Wd, Dn (FEAT_JSCVT).</summary>
    public static bool IsFjcvtzs(uint w) => (w & 0xfffffc00) == 0x1e7e0000;

    private static int FpInt(uint w, Ctx* c)
    {
        if (IsFjcvtzs(w))
        {
            if (c == null) return 0;
            // JavaScript's ToInt32: toward zero, modulo 2^32; Z when that was exact and in range (not -0).
            double v = BitConverter.UInt64BitsToDouble(Get(Reg(c, (int)Bits(w, 9, 5)), 0, 8));
            uint js = 0;
            bool z = false;
            if (double.IsFinite(v))
            {
                double t = Math.Truncate(v), m = t % 4294967296.0;
                if (m < 0) m += 4294967296.0;
                js = (uint)m;
                if (t < int.MinValue || t > int.MaxValue) Raise(c, Ioc);
                else if (t != v) Raise(c, Ixc);
                z = t == v && t >= int.MinValue && t <= int.MaxValue && !(v == 0 && double.IsNegative(v));
            }
            else Raise(c, Ioc);
            int rd = (int)(w & 31);
            if (rd != 31) c->X[rd] = js;
            SetNzcv(c, z ? 1u << 30 : 0);
            return 0;
        }
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        bool sf = Bits(w, 31, 31) == 1;
        uint rmode = Bits(w, 20, 19), opc = Bits(w, 18, 16);
        if (es == 0 || Bits(w, 29, 29) != 0) return 1;
        bool toInt = opc is 0 or 1 || opc is 4 or 5 && rmode == 0;
        bool fromInt = opc is 2 or 3 && rmode == 0;
        if (!toInt && !fromInt) return 1;
        if (c == null) return 0;
        if (fromInt)
        {
            ulong v = n == 31 ? 0 : c->X[n];
            if (!sf) v = opc == 2 ? (ulong)(long)(int)v : (uint)v;
            PutScalar(c, d, FromInt(c, v, opc == 3, es));
            return 0;
        }
        int mode = opc >= 4 ? 4 : rmode switch { 0 => 0, 1 => 1, 2 => 2, _ => 3 };
        ulong r = ToInt(c, Get(Reg(c, n), 0, es), es, mode, sf ? 64 : 32, (opc & 1) == 1);
        if (d != 31) c->X[d] = r;
        return 0;
    }

    private static int FpFixed(uint w, Ctx* c)
    {
        int es = Ftype(w), d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        bool sf = Bits(w, 31, 31) == 1;
        uint rmode = Bits(w, 20, 19), opc = Bits(w, 18, 16), scale = Bits(w, 15, 10);
        if (es == 0 || Bits(w, 29, 29) != 0 || !sf && scale < 32) return 1;
        int fbits = 64 - (int)scale;
        bool fromInt = rmode == 0 && opc is 2 or 3, toInt = rmode == 3 && opc is 0 or 1;
        if (!fromInt && !toInt) return 1;
        if (c == null) return 0;
        if (fromInt)
        {
            ulong v = n == 31 ? 0 : c->X[n];
            if (!sf) v = opc == 2 ? (ulong)(long)(int)v : (uint)v;
            PutScalar(c, d, FromInt(c, v, opc == 3, es, fbits));
            return 0;
        }
        ulong r = ToInt(c, Get(Reg(c, n), 0, es), es, 3, sf ? 64 : 32, opc == 1, fbits);
        if (d != 31) c->X[d] = r;
        return 0;
    }

    // ---- crypto, CRC32 ----------------------------------------------------------------------

    private static int Aes(uint w, Ctx* c)
    {
        uint opc = Bits(w, 16, 12);
        if (opc is < 4 or > 7 || Bits(w, 23, 22) != 0) return 1;
        // On an arm64 host these run natively (Arm64Emitter.NativeSimd); this is the helper's path.
        bool x86 = System.Runtime.Intrinsics.X86.Aes.IsSupported;
        if (!x86 && !System.Runtime.Intrinsics.Arm.Aes.IsSupported) return 1;
        if (c == null) return 0;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        var pd = (System.Runtime.Intrinsics.Vector128<byte>*)Reg(c, d);
        var vn = *(System.Runtime.Intrinsics.Vector128<byte>*)Reg(c, n);
        var zero = System.Runtime.Intrinsics.Vector128<byte>.Zero;
        if (!x86)
        {
            *pd = opc switch
            {
                4 => System.Runtime.Intrinsics.Arm.Aes.Encrypt(*pd, vn),
                5 => System.Runtime.Intrinsics.Arm.Aes.Decrypt(*pd, vn),
                6 => System.Runtime.Intrinsics.Arm.Aes.MixColumns(vn),
                _ => System.Runtime.Intrinsics.Arm.Aes.InverseMixColumns(vn),
            };
            return 0;
        }
        *pd = opc switch
        {
            4 => System.Runtime.Intrinsics.X86.Aes.EncryptLast(*pd ^ vn, zero),
            5 => System.Runtime.Intrinsics.X86.Aes.DecryptLast(*pd ^ vn, zero),
            6 => System.Runtime.Intrinsics.X86.Aes.Encrypt(System.Runtime.Intrinsics.X86.Aes.DecryptLast(vn, zero), zero),
            _ => System.Runtime.Intrinsics.X86.Aes.InverseMixColumns(vn),
        };
        return 0;
    }

    private static uint Ror(uint x, int n) => BitOperations.RotateRight(x, n);

    private static uint Sha1Choose(uint x, uint y, uint z) => ((y ^ z) & x) ^ z;

    private static uint Sha1Majority(uint x, uint y, uint z) => (x & y) | ((x | y) & z);

    private static uint Sha1Parity(uint x, uint y, uint z) => x ^ y ^ z;

    private static int Sha3(uint w, Ctx* c)
    {
        uint opc = Bits(w, 14, 12);
        if (opc == 7 || Bits(w, 23, 22) != 0) return 1;
        if (c == null) return 0;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        // The words in locals, not arrays: a hash spends most of its time here.
        uint* pd = (uint*)Reg(c, d), pn = (uint*)Reg(c, n), pm = (uint*)Reg(c, m);
        uint x0 = pd[0], x1 = pd[1], x2 = pd[2], x3 = pd[3], y0 = pn[0], y1 = pn[1], y2 = pn[2], y3 = pn[3];
        uint w0 = pm[0], w1 = pm[1], w2 = pm[2], w3 = pm[3];
        switch (opc)
        {
            case 0:
                // SHA1C, SHA1P, SHA1M: four rounds; Sn holds e. Each round's result goes to the
                // register that is e of the next, so that nothing moves but the names.
                y0 += BitOperations.RotateLeft(x0, 5) + Sha1Choose(x1, x2, x3) + w0; x1 = BitOperations.RotateLeft(x1, 30);
                x3 += BitOperations.RotateLeft(y0, 5) + Sha1Choose(x0, x1, x2) + w1; x0 = BitOperations.RotateLeft(x0, 30);
                x2 += BitOperations.RotateLeft(x3, 5) + Sha1Choose(y0, x0, x1) + w2; y0 = BitOperations.RotateLeft(y0, 30);
                x1 += BitOperations.RotateLeft(x2, 5) + Sha1Choose(x3, y0, x0) + w3; x3 = BitOperations.RotateLeft(x3, 30);
                (pd[0], pd[1], pd[2], pd[3]) = (x1, x2, x3, y0);
                break;
            case 1:
                y0 += BitOperations.RotateLeft(x0, 5) + Sha1Parity(x1, x2, x3) + w0; x1 = BitOperations.RotateLeft(x1, 30);
                x3 += BitOperations.RotateLeft(y0, 5) + Sha1Parity(x0, x1, x2) + w1; x0 = BitOperations.RotateLeft(x0, 30);
                x2 += BitOperations.RotateLeft(x3, 5) + Sha1Parity(y0, x0, x1) + w2; y0 = BitOperations.RotateLeft(y0, 30);
                x1 += BitOperations.RotateLeft(x2, 5) + Sha1Parity(x3, y0, x0) + w3; x3 = BitOperations.RotateLeft(x3, 30);
                (pd[0], pd[1], pd[2], pd[3]) = (x1, x2, x3, y0);
                break;
            case 2:
                y0 += BitOperations.RotateLeft(x0, 5) + Sha1Majority(x1, x2, x3) + w0; x1 = BitOperations.RotateLeft(x1, 30);
                x3 += BitOperations.RotateLeft(y0, 5) + Sha1Majority(x0, x1, x2) + w1; x0 = BitOperations.RotateLeft(x0, 30);
                x2 += BitOperations.RotateLeft(x3, 5) + Sha1Majority(y0, x0, x1) + w2; y0 = BitOperations.RotateLeft(y0, 30);
                x1 += BitOperations.RotateLeft(x2, 5) + Sha1Majority(x3, y0, x0) + w3; x3 = BitOperations.RotateLeft(x3, 30);
                (pd[0], pd[1], pd[2], pd[3]) = (x1, x2, x3, y0);
                break;
            case 3:
                // SHA1SU0: Vn[0..1]:Vd[2..3] ^ Vd ^ Vm
                (pd[0], pd[1], pd[2], pd[3]) = (x2 ^ x0 ^ w0, x3 ^ x1 ^ w1, y0 ^ x2 ^ w2, y1 ^ x3 ^ w3);
                break;
            case 4:
                // SHA256H: Qd is {a, b, c, d}, Qn {e, f, g, h}.
                Sha256Rounds(ref x0, ref x1, ref x2, ref x3, ref y0, ref y1, ref y2, ref y3, w0, w1, w2, w3);
                (pd[0], pd[1], pd[2], pd[3]) = (x0, x1, x2, x3);
                break;
            case 5:
                // SHA256H2: the other half, with the two exchanged.
                Sha256Rounds(ref y0, ref y1, ref y2, ref y3, ref x0, ref x1, ref x2, ref x3, w0, w1, w2, w3);
                (pd[0], pd[1], pd[2], pd[3]) = (x0, x1, x2, x3);
                break;
            default:
            {
                // SHA256SU1.
                static uint S1(uint v) => Ror(v, 17) ^ Ror(v, 19) ^ (v >> 10);
                uint r0 = x0 + y1 + S1(w2), r1 = x1 + y2 + S1(w3);
                (pd[0], pd[1], pd[2], pd[3]) = (r0, r1, x2 + y3 + S1(r0), x3 + w0 + S1(r1));
                break;
            }
        }
        return 0;
    }

    /// <summary>Four SHA-256 rounds on a..h: after them d is the new a and h the new e, two rounds back and so on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sha256Rounds(ref uint a, ref uint b, ref uint c, ref uint d, ref uint e, ref uint f, ref uint g, ref uint h, uint w0, uint w1, uint w2, uint w3)
    {
        uint a0 = a, b0 = b, c0 = c, d0 = d, e0 = e, f0 = f, g0 = g, h0 = h;
        Sha256Round(a0, b0, c0, ref d0, e0, f0, g0, ref h0, w0);
        Sha256Round(h0, a0, b0, ref c0, d0, e0, f0, ref g0, w1);
        Sha256Round(g0, h0, a0, ref b0, c0, d0, e0, ref f0, w2);
        Sha256Round(f0, g0, h0, ref a0, b0, c0, d0, ref e0, w3);
        (a, b, c, d, e, f, g, h) = (e0, f0, g0, h0, a0, b0, c0, d0);
    }

    /// <summary>One round: h gets the new a, d the new e.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sha256Round(uint a, uint b, uint c, ref uint d, uint e, uint f, uint g, ref uint h, uint wk)
    {
        uint t = h + (Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25)) + (((f ^ g) & e) ^ g) + wk;
        d += t;
        h = t + (Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22)) + ((a & b) | ((a | b) & c));
    }

    /// <summary>SDOT, UDOT (vector): each 32-bit lane of Vd adds the four products of its bytes in Vn and Vm.</summary>
    private static int Dot(uint w, Ctx* c)
    {
        if (c == null) return 0;
        bool q = Bits(w, 30, 30) == 1, u = Bits(w, 29, 29) == 1;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        byte* vn = Reg(c, n), vm = Reg(c, m);
        uint* vd = (uint*)Reg(c, d);
        uint* r = stackalloc uint[4];
        for (int k = 0; k < 4; k++)
        {
            int sum = 0;
            for (int b = 0; b < 4; b++)
                sum += u ? vn[4 * k + b] * vm[4 * k + b] : (sbyte)vn[4 * k + b] * (sbyte)vm[4 * k + b];
            r[k] = q || k < 2 ? vd[k] + (uint)sum : 0;
        }
        for (int k = 0; k < 4; k++) vd[k] = r[k];
        return 0;
    }

    private static ulong Ror64(ulong v, int n) => BitOperations.RotateRight(v, n);

    /// <summary>The SHA-512 instructions (Arm ARM pseudocode); a 128-bit register as its low and high doublewords.</summary>
    private static int Sha512(uint w, Ctx* c)
    {
        if (c == null) return 0;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        ulong* vd = (ulong*)Reg(c, d), vn = (ulong*)Reg(c, n), vm = (ulong*)Reg(c, m);
        ulong w0 = vd[0], w1 = vd[1], x0 = vn[0], x1 = vn[1], y0 = vm[0], y1 = vm[1], r0, r1;
        if ((w & 0xfffffc00) == 0xcec08000)
        {
            // SHA512SU0
            static ulong s0(ulong v) => Ror64(v, 1) ^ Ror64(v, 8) ^ (v >> 7);
            r0 = w0 + s0(w1);
            r1 = w1 + s0(x0);
        }
        else
        {
            switch (Bits(w, 11, 10))
            {
                case 0:
                {
                    // SHA512H
                    static ulong s1(ulong v) => Ror64(v, 14) ^ Ror64(v, 18) ^ Ror64(v, 41);
                    r1 = ((y1 & x0) ^ (~y1 & x1)) + s1(y1) + w1;
                    ulong t = r1 + y0;
                    r0 = ((t & y1) ^ (~t & x0)) + s1(t) + w0;
                    break;
                }
                case 1:
                {
                    // SHA512H2
                    static ulong s0(ulong v) => Ror64(v, 28) ^ Ror64(v, 34) ^ Ror64(v, 39);
                    r1 = ((x0 & y1) ^ (x0 & y0) ^ (y1 & y0)) + s0(y0) + w1;
                    r0 = ((r1 & y0) ^ (r1 & y1) ^ (y1 & y0)) + s0(r1) + w0;
                    break;
                }
                case 2:
                {
                    // SHA512SU1
                    static ulong s1(ulong v) => Ror64(v, 19) ^ Ror64(v, 61) ^ (v >> 6);
                    r1 = w1 + s1(x1) + y1;
                    r0 = w0 + s1(x0) + y0;
                    break;
                }
                default:
                    // RAX1
                    r0 = x0 ^ BitOperations.RotateLeft(y0, 1);
                    r1 = x1 ^ BitOperations.RotateLeft(y1, 1);
                    break;
            }
        }
        vd[0] = r0;
        vd[1] = r1;
        return 0;
    }

    private static int Sha2(uint w, Ctx* c)
    {
        uint opc = Bits(w, 16, 12);
        if (opc > 2 || Bits(w, 23, 22) != 0) return 1;
        if (c == null) return 0;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5);
        uint* x = stackalloc uint[4], y = stackalloc uint[4], r = stackalloc uint[4];
        Buffer.MemoryCopy(Reg(c, d), x, 16, 16);
        Buffer.MemoryCopy(Reg(c, n), y, 16, 16);
        switch (opc)
        {
            case 0:
                r[0] = BitOperations.RotateLeft(y[0], 30);
                r[1] = r[2] = r[3] = 0;
                break;
            case 1:
            {
                // SHA1SU1.
                uint t0 = x[0] ^ y[1], t1 = x[1] ^ y[2], t2 = x[2] ^ y[3], t3 = x[3];
                r[0] = BitOperations.RotateLeft(t0, 1);
                r[1] = BitOperations.RotateLeft(t1, 1);
                r[2] = BitOperations.RotateLeft(t2, 1);
                r[3] = BitOperations.RotateLeft(t3, 1) ^ BitOperations.RotateLeft(t0, 2);
                break;
            }
            default:
            {
                // SHA256SU0.
                uint s0(uint v) => Ror(v, 7) ^ Ror(v, 18) ^ (v >> 3);
                r[0] = x[0] + s0(x[1]);
                r[1] = x[1] + s0(x[2]);
                r[2] = x[2] + s0(x[3]);
                r[3] = x[3] + s0(y[0]);
                break;
            }
        }
        Buffer.MemoryCopy(r, Reg(c, d), 16, 16);
        return 0;
    }

    private static readonly uint[] s_crc = MakeCrc(0xedb88320), s_crcC = MakeCrc(0x82f63b78);

    private static uint[] MakeCrc(uint poly)
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i;
            for (int k = 0; k < 8; k++) r = (r & 1) != 0 ? (r >> 1) ^ poly : r >> 1;
            t[i] = r;
        }
        return t;
    }

    private static int Crc(uint w, Ctx* c)
    {
        bool sf = Bits(w, 31, 31) == 1;
        int sz = (int)Bits(w, 11, 10);
        if (sf != (sz == 3)) return 1;
        if (c == null) return 0;
        int d = (int)(w & 31), n = (int)Bits(w, 9, 5), m = (int)Bits(w, 20, 16);
        uint acc = n == 31 ? 0 : (uint)c->X[n];
        ulong val = m == 31 ? 0 : c->X[m];
        var t = Bits(w, 12, 12) == 1 ? s_crcC : s_crc;
        for (int k = 0; k < 1 << sz; k++)
        {
            acc = t[(acc ^ (byte)(val >> (8 * k))) & 0xff] ^ (acc >> 8);
        }
        if (d != 31) c->X[d] = acc;
        return 0;
    }
}
