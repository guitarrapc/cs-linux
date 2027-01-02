using System.Runtime.Intrinsics.X86;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// AdvSIMD integer instructions as SSE (SSSE3 and SSE4.1) on the V register file, instead of a
/// call to <see cref="SimdFp"/>: in the SDK's <c>dotnet new</c> the helper ran 25 million times,
/// nearly all of them integer vector operations (ADDV, TBL, UMAXP, DUP, CMHI, ZIP, CNT, ...).
/// </summary>
/// <remarks>
/// Only xmm0-xmm5 are used (volatile in both host ABIs). Each instruction loads its operands from
/// the file, works in registers and stores its result; a 64-bit form's upper half is zeroed.
/// Constants come from general registers (movq), never from memory. Whatever is not here, or
/// needs what the host lacks, still goes to the helper.
/// </remarks>
internal sealed partial class NativeEmitter
{
    /// <summary>SSSE3, SSE4.1 and SSE4.2 (CPUID 1 ECX bits 9, 19, 20); CSLINUX_BBJIT_SSE=0 turns this off.</summary>
    private static readonly bool s_sse = HostHasSse4() && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SSE") != "0";

    private static bool HostHasSse4()
    {
        if (Sse42.IsSupported && Ssse3.IsSupported) return true;
        if (!X86Base.IsSupported) return false;
        int ecx = X86Base.CpuId(1, 0).Ecx;
        const int need = 1 << 9 | 1 << 19 | 1 << 20;
        return (ecx & need) == need;
    }

    private const int X0 = 0, X1 = 1, X2 = 2, X3 = 3, X4 = 4, X5 = 5;

    private static Mem Vr(int v, int offset = 0) => new(R.Rcx, 16 * v + offset);

    private void LoadV(int x, int v) => _a.Sse(0xf3, x, Vr(v), 0x6f);

    /// <summary>
    /// movq: a scalar operand's low 8 bytes (the rest zero). Scalar results are stored as two 8-byte
    /// halves, which a 16-byte load could not take from the store buffer.
    /// </summary>
    private void LoadS(int x, int v) => _a.Sse(0xf3, x, Vr(v), 0x7e);
    private void StoreV(int v, int x) => _a.Sse(0xf3, x, Vr(v), 0x7f);
    private void P(int x, int y, params ReadOnlySpan<byte> op) => _a.Sse(0x66, x, y, op);
    private void PImm(int x, int y, int imm, params ReadOnlySpan<byte> op)
    {
        _a.Sse(0x66, x, y, op);
        _a.Byte(imm);
    }

    /// <summary>movq x, x: the upper 64 bits zeroed.</summary>
    private void Low64(int x) => _a.Sse(0xf3, x, x, 0x7e);

    /// <summary>
    /// FPSR.QC (SimdFp keeps it) set if the saturated result in sat differs from the exact one in
    /// exact (both of element size es; q: all 16 bytes, else the low 8). exact is clobbered.
    /// </summary>
    private void Qc(int sat, int exact, bool q)
    {
        var a = _a;
        P(exact, sat, 0x74); // pcmpeqb: equal bytes
        a.Sse(0x66, (int)R.Rax, exact, 0xd7); // pmovmskb eax
        a.AluImm(X64.Xor, R.Rax, q ? 0xffff : 0xff, false); // the bytes that differ (and the high ones off)
        if (!q) a.AluImm(X64.And, R.Rax, 0xff, false);
        a.Neg(R.Rax, false); // any: bits 16-31 set
        a.AluImm(X64.And, R.Rax, 1 << 27, false);
        a.Alu(X64.Or, new Mem(R.Rcx, -16), R.Rax, false);
    }

    /// <summary>x = {lo, hi} through rax (and xmm5 when hi differs).</summary>
    private void Const(int x, ulong lo, ulong hi)
    {
        var a = _a;
        a.MovImm(R.Rax, lo);
        a.MovqToXmm(x, R.Rax);
        if (hi == lo)
        {
            P(x, x, 0x6c); // punpcklqdq
            return;
        }
        a.MovImm(R.Rax, hi);
        a.MovqToXmm(X5, R.Rax);
        P(x, X5, 0x6c);
    }

    private void Bytes(int x, byte b) => Const(x, 0x0101010101010101UL * b, 0x0101010101010101UL * b);

    /// <summary>The pshufb mask that puts the even elements of size es in the low 8 bytes and the odd ones in the high 8.</summary>
    private void EvenOddMask(int x, int es)
    {
        Span<byte> m = stackalloc byte[16];
        int k = 0;
        for (int odd = 0; odd < 2; odd++)
            for (int e = odd; e < 16 / es; e += 2)
                for (int b = 0; b < es; b++)
                    m[k++] = (byte)(e * es + b);
        Const(x, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..]));
    }

    /// <summary>The instruction as SSE, if this covers it (rcx then holds the V file's address).</summary>
    private bool SimdNative(Insn i)
    {
        if (!s_sse) return false;
        uint w = i.W;
        bool q = (w >> 30 & 1) != 0, u = (w >> 29 & 1) != 0;
        int size = (int)(w >> 22 & 3), es = 1 << size;
        int rd = (int)(w & 31), rn = (int)(w >> 5 & 31), rm = (int)(w >> 16 & 31);
        if ((w & 0xffa0fc00) == 0x7ea0d400) return ScalarFp(w, rd, rn, rm);
        if ((w & 0xffff0c00) == 0x4e280800) return Aes(w >> 12 & 15, rd, rn);
        if (i.Hop == Hop.Crc) return Crc(w, rd, rn, rm);
        if (i.Hop is Hop.Sha3 or Hop.Sha2) return Sha1(w, rd, rn, rm) || Sha256(w, rd, rn, rm);
        if (i.Hop == Hop.Sha512) return Sha512(w, rd, rn, rm);
        if ((w & 0x7f800000) == 0x1e000000)
            return FpCompareConvert(w, rd, rn, rm) || (w & 0x80000000) == 0 && (ScalarFp(w, rd, rn, rm) || ScalarFpMore(w, rd, rn, rm));
        if ((w & 0x7f000000) == 0x1f000000) return MulAddFp(w, rd, rn, rm);
        if ((w & 0x9f800400) == 0x0f800000 || (w & 0xdf800400) == 0x5f800000 && !u) { if (FpByElement(w, u, q, rd, rn)) return true; }
        if ((w & 0x9f200c00) == 0x0e200000) return ThreeDiff(w >> 12 & 15, u, q, size, rd, rn, rm);
        if ((w & 0x9f200400) == 0x0e200400)
        {
            uint op = w >> 11 & 0x1f;
            if (op >= 0x18) return VectorFp(w, op, u, q, size, rd, rn, rm);
            if (op == 0x08) return ShiftByRegister(u, q, size, rd, rn, rm);
            return ThreeSame(op, u, q, size, rd, rn, rm);
        }
        if ((w & 0x9fe0fc00) == 0x0e809400) return Dot(u, q, rd, rn, rm, -1); // UDOT, SDOT (vector)
        if ((w & 0x9fc0f400) == 0x0f80e000) return Dot(u, q, rd, rn, rm, (int)(w >> 10 & 2 | w >> 21 & 1)); // (by element)
        if ((w & 0x9f3e0c00) == 0x0e300800) return Across(w >> 12 & 0x1f, u, q, size, rd, rn);
        if ((w & 0xbf208c00) == 0x0e000000) return Table((int)(w >> 13 & 3) + 1, (w >> 12 & 1) != 0, q, rd, rn, rm);
        if ((w & 0xbf208c00) == 0x0e000800) return Permute(w >> 12 & 7, q, size, rd, rn, rm);
        if ((w & 0xbfe08400) == 0x2e000000) return Ext((int)(w >> 11 & 15), q, rd, rn, rm);
        if ((w & 0x9fe08400) == 0x0e000400) return Copy(w, u, q, rd, rn);
        if ((w & 0xdfbffc00) == 0x5e21d800) return ScalarIntToFp(w, u, (w & 0x400000) != 0, rd, rn); // SCVTF, UCVTF (scalar, integer in a V register)
        if ((w & 0x9f3e0c00) == 0x0e200800) return TwoMisc(w, w >> 12 & 0x1f, u, q, size, rd, rn);
        if ((w & 0x9f800400) == 0x0f000400 && (w >> 19 & 15) != 0) return ShiftImm(w, u, q, rd, rn);
        return false;
    }

    private void Begin() => _a.Load(R.Rcx, S(L.VRegs));

    private void End(int x, int rd, bool q)
    {
        if (!q) Low64(x);
        StoreV(rd, x);
    }

    private bool ThreeSame(uint op, bool u, bool q, int size, int rd, int rn, int rm)
    {
        if (size == 3 && !q) return false; // reserved or scalar forms
        switch (op)
        {
            case 0x10: // ADD, SUB
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                P(X0, X1, (byte)((u ? 0xf8 : 0xfc) + (size == 3 ? (u ? 3 : -0x28) : size)));
                End(X0, rd, q);
                return true;
            case 0x11 when u: // CMEQ
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                CmpEq(X0, X1, size);
                End(X0, rd, q);
                return true;
            case 0x11 when !u: // CMTST
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                P(X0, X1, 0xdb); // pand
                P(X1, X1, 0xef); // pxor: zero
                CmpEq(X0, X1, size);
                Not(X0);
                End(X0, rd, q);
                return true;
            case 0x06 or 0x07: // CMGT, CMHI, CMGE, CMHS
            {
                bool ge = op == 0x07;
                if (size == 3) return CompareQuads(u, ge, rd, rn, rm);
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                if (u)
                {
                    // max(n, m) == m: n <= m (CMHI is its inverse); max(n, m) == n: n >= m (CMHS).
                    P(X2, X0, 0x6f);
                    MaxMin(X2, X1, size, unsigned: true, max: true);
                    CmpEq(X2, ge ? X0 : X1, size);
                    if (!ge) Not(X2);
                    End(X2, rd, q);
                }
                else if (!ge)
                {
                    P(X0, X1, (byte)(0x64 + size)); // pcmpgt
                    End(X0, rd, q);
                }
                else
                {
                    // n >= m: not m > n.
                    P(X1, X0, (byte)(0x64 + size));
                    Not(X1);
                    End(X1, rd, q);
                }
                return true;
            }
            case 0x0c or 0x0d: // SMAX, UMAX, SMIN, UMIN
                if (size == 3) return false;
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                MaxMin(X0, X1, size, u, op == 0x0c);
                End(X0, rd, q);
                return true;
            case 0x14 or 0x15: // SMAXP, UMAXP, SMINP, UMINP
            case 0x17 when !u: // ADDP
            {
                if (op != 0x17 && size == 3) return false;
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                if (size == 3)
                {
                    // ADDP .2D: {n0 + n1, m0 + m1}.
                    P(X2, X0, 0x6f);
                    P(X2, X1, 0x6c); // {n0, m0}
                    P(X0, X1, 0x6d); // {n1, m1}
                    P(X0, X2, 0xd4);
                    StoreV(rd, X0);
                    return true;
                }
                EvenOddMask(X3, 1 << size);
                if (q)
                {
                    P(X0, X3, 0x38, 0x00); // {n evens | n odds}
                    P(X1, X3, 0x38, 0x00); // {m evens | m odds}
                    P(X2, X0, 0x6f);
                    P(X2, X1, 0x6c); // evens of n, m
                    P(X0, X1, 0x6d); // odds
                }
                else
                {
                    P(X0, X1, 0x6c); // {n low, m low}
                    P(X0, X3, 0x38, 0x00);
                    P(X2, X0, 0x6f);
                    PImm(3, X0, 8, 0x73); // psrldq x0, 8: the odds
                }
                if (op == 0x17) P(X2, X0, (byte)(0xfc + size));
                else MaxMin(X2, X0, size, u, op == 0x14);
                End(X2, rd, q);
                return true;
            }
            case 0x13 when !u && size is 1 or 2: // MUL
            case 0x12 when size is 1 or 2: // MLA, MLS
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                if (size == 1) P(X0, X1, 0xd5); // pmullw
                else P(X0, X1, 0x38, 0x40); // pmulld
                if (op == 0x12)
                {
                    LoadV(X1, rd);
                    P(X1, X0, (byte)((u ? 0xf8 : 0xfc) + size));
                    End(X1, rd, q);
                }
                else
                {
                    End(X0, rd, q);
                }
                return true;
            case 0x01 or 0x05 when size <= 1: // SQADD, UQADD, SQSUB, UQSUB (bytes and halfwords)
            {
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                byte o = op == 0x01 ? (byte)(u ? 0xdc : 0xec) : (byte)(u ? 0xd8 : 0xe8);
                P(X2, X0, 0x6f);
                P(X0, X1, (byte)(o + size));
                // The wrapping result: equal to the saturated one unless it saturated.
                P(X2, X1, (byte)((op == 0x01 ? 0xfc : 0xf8) + size));
                Qc(X0, X2, q);
                End(X0, rd, q);
                return true;
            }
        }
        return false;
    }

    private void Not(int x)
    {
        P(X5, X5, 0x76); // all ones
        P(x, X5, 0xef);
    }

    /// <summary>x = x > y, signed, per element (pcmpgtq for doublewords: SSE4.2).</summary>
    private void CmpGt(int x, int y, int size)
    {
        if (size == 3) P(x, y, 0x38, 0x37);
        else P(x, y, (byte)(0x64 + size));
    }

    private void CmpEq(int x, int y, int size)
    {
        if (size == 3) P(x, y, 0x38, 0x29);
        else P(x, y, (byte)(0x74 + size));
    }

    /// <summary>x = max or min of x and y (sizes 0-2).</summary>
    private void MaxMin(int x, int y, int size, bool unsigned, bool max)
    {
        switch (size, unsigned)
        {
            case (0, true): P(x, y, max ? (byte)0xde : (byte)0xda); break;
            case (1, false): P(x, y, max ? (byte)0xee : (byte)0xea); break;
            case (0, false): P(x, y, 0x38, max ? (byte)0x3c : (byte)0x38); break;
            case (1, true): P(x, y, 0x38, max ? (byte)0x3e : (byte)0x3a); break;
            case (2, false): P(x, y, 0x38, max ? (byte)0x3d : (byte)0x39); break;
            default: P(x, y, 0x38, max ? (byte)0x3f : (byte)0x3b); break;
        }
    }

    private bool Across(uint op, bool u, bool q, int size, int rd, int rn)
    {
        if (op is 0x0a or 0x1a) return MaxMinV(op == 0x0a, u, q, size, rd, rn);
        // ADDV: the sum of the elements, to element 0 of Vd (the rest zero).
        if (op != 0x1b || u || size == 3 || size == 2 && !q) return false;
        Begin();
        LoadV(X0, rn);
        if (!q) Low64(X0);
        if (size == 0)
        {
            P(X1, X1, 0xef);
            P(X0, X1, 0xf6); // psadbw: the two halves' sums
        }
        else
        {
            if (q)
            {
                P(X1, X0, 0x6f);
                PImm(3, X1, 8, 0x73);
                P(X0, X1, (byte)(0xfc + size));
            }
            P(X1, X0, 0x6f);
            PImm(3, X1, 4, 0x73);
            P(X0, X1, (byte)(0xfc + size));
            if (size == 1)
            {
                P(X1, X0, 0x6f);
                PImm(3, X1, 2, 0x73);
                P(X0, X1, 0xfd);
            }
        }
        var a = _a;
        a.MovqFromXmm(R.Rax, X0);
        if (size == 0)
        {
            // The high half's sum too.
            PImm(3, X0, 8, 0x73);
            a.MovqFromXmm(R.Rdx, X0);
            a.Alu(X64.Add, R.Rax, R.Rdx);
            a.Movzx8(R.Rax, R.Rax);
        }
        else if (size == 1) a.Movzx16(R.Rax, R.Rax);
        else a.Mov(R.Rax, R.Rax, false);
        a.Store(Vr(rd), R.Rax);
        a.StoreImm(Vr(rd, 8), 0);
        return true;
    }

    /// <summary>SMAXV, UMAXV, SMINV, UMINV: halves folded.</summary>
    private bool MaxMinV(bool max, bool u, bool q, int size, int rd, int rn)
    {
        if (size == 3 || size == 2 && !q) return false;
        Begin();
        LoadV(X0, rn);
        for (int by = q ? 8 : 4; by >= 1 << size; by >>= 1)
        {
            P(X1, X0, 0x6f);
            PImm(3, X1, by, 0x73); // psrldq
            MaxMin(X0, X1, size, u, max);
        }
        ScalarOut(X0, 1 << size, rd);
        return true;
    }

    /// <summary>Element 0 of x (es bytes) to Vd, the rest zeroed.</summary>
    private void ScalarOut(int x, int es, int rd)
    {
        var a = _a;
        a.MovqFromXmm(R.Rax, x);
        if (es == 1) a.Movzx8(R.Rax, R.Rax);
        else if (es == 2) a.Movzx16(R.Rax, R.Rax);
        else if (es == 4) a.Mov(R.Rax, R.Rax, false);
        a.Store(Vr(rd), R.Rax);
        a.StoreImm(Vr(rd, 8), 0);
    }

    /// <summary>x = the elements of size es (1, 2 or 4) of its low half widened (pmovzx or pmovsx).</summary>
    private void Widen(int x, int es, bool signed) =>
        P(x, x, 0x38, (byte)((signed ? 0x20 : 0x30) + (es == 1 ? 0 : es == 2 ? 3 : 5)));

    /// <summary>The three-different forms: UADDL/SADDL, UADDW/SADDW, USUBL/SSUBL, USUBW/SSUBW (and their "2").</summary>
    private bool ThreeDiff(uint op, bool u, bool q, int size, int rd, int rn, int rm)
    {
        if (op == 0x0e && size == 0 && !u) return PolyMulBytes(q, rd, rn, rm);
        if (op == 0x0e && size == 3 && !u) return PolyMulQuad(q, rd, rn, rm);
        if (op is 0x08 or 0x0a or 0x0c && size <= 1) return MulLong(op, u, q, size, rd, rn, rm);
        if (op > 3 || size == 3) return false;
        int es = 1 << size;
        bool wide = (op & 1) != 0, sub = (op & 2) != 0;
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (q)
        {
            PImm(3, X1, 8, 0x73);
            if (!wide) PImm(3, X0, 8, 0x73);
        }
        Widen(X1, es, !u);
        if (!wide) Widen(X0, es, !u);
        P(X0, X1, (byte)(size == 2 ? (sub ? 0xfb : 0xd4) : (sub ? 0xf8 : 0xfc) + size + 1));
        StoreV(rd, X0);
        return true;
    }

    private bool Table(int len, bool tbx, bool q, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X1, rm); // indices
        P(X2, X2, 0xef); // the result
        Bytes(X4, 0x70);
        for (int k = 0; k < len; k++)
        {
            // Indices 16k..16k+15 to 0..15; others (wrapping below) to 0x80 and up: pshufb zeroes those.
            P(X3, X1, 0x6f);
            if (k > 0)
            {
                Bytes(X0, (byte)(16 * k));
                P(X3, X0, 0xf8); // psubb
            }
            P(X3, X4, 0xdc); // paddusb 0x70
            LoadV(X0, (rn + k) & 31);
            P(X0, X3, 0x38, 0x00);
            P(X2, X0, 0xeb); // por
        }
        if (tbx)
        {
            // Out of range (>= 16 len): the destination's byte stays. in = (min(idx, 16len-1) == idx).
            Bytes(X0, (byte)(16 * len - 1));
            P(X0, X1, 0xda); // pminub
            P(X0, X1, 0x74); // in range
            LoadV(X3, rd);
            P(X0, X3, 0xdf); // pandn: Vd where out of range
            P(X2, X0, 0xeb);
        }
        End(X2, rd, q);
        return true;
    }

    private bool Permute(uint op, bool q, int size, int rd, int rn, int rm)
    {
        if (size == 3 && !q) return false;
        switch (op)
        {
            case 3 or 7: // ZIP1, ZIP2
            {
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                byte lo = size == 3 ? (byte)0x6c : (byte)(0x60 + size);
                byte hi = size == 3 ? (byte)0x6d : (byte)(0x68 + size);
                if (op == 3 || !q)
                {
                    P(X0, X1, lo);
                    // ZIP2 of 64-bit vectors: the upper half of the low interleave.
                    if (op == 7) PImm(3, X0, 8, 0x73);
                }
                else
                {
                    P(X0, X1, hi);
                }
                End(X0, rd, q);
                return true;
            }
            case 2 or 6: // TRN1, TRN2
            {
                int es = 1 << size;
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                // TRN1: n's even elements, m's even ones moved up one; TRN2: n's odd ones moved down, m's odd ones.
                if (op == 2) PImm(7, X1, es, 0x73); // pslldq
                else PImm(3, X0, es, 0x73); // psrldq
                Span<byte> m = stackalloc byte[16];
                for (int k = 0; k < 16; k++) m[k] = (k / es & 1) != 0 ? (byte)0xff : (byte)0;
                Const(X2, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..])); // the odd elements
                P(X1, X2, 0xdb); // pand
                P(X2, X0, 0xdf); // pandn: n where even
                P(X2, X1, 0xeb);
                End(X2, rd, q);
                return true;
            }
            case 1 or 5: // UZP1, UZP2
            {
                Begin();
                LoadV(X0, rn);
                LoadV(X1, rm);
                if (size == 3)
                {
                    P(X2, X0, 0x6f);
                    P(X2, X1, op == 1 ? (byte)0x6c : (byte)0x6d);
                    StoreV(rd, X2);
                    return true;
                }
                EvenOddMask(X3, 1 << size);
                if (q)
                {
                    P(X0, X3, 0x38, 0x00);
                    P(X1, X3, 0x38, 0x00);
                    P(X0, X1, op == 1 ? (byte)0x6c : (byte)0x6d);
                }
                else
                {
                    P(X0, X1, 0x6c);
                    P(X0, X3, 0x38, 0x00);
                    if (op == 5) PImm(3, X0, 8, 0x73);
                }
                End(X0, rd, q);
                return true;
            }
        }
        return false;
    }

    private bool Ext(int imm, bool q, int rd, int rn, int rm)
    {
        if (!q && imm >= 8) return false;
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (q)
        {
            // palignr m, n, imm: (m:n) >> 8 imm.
            if (imm != 0) PImm(X1, X0, imm, 0x3a, 0x0f);
            else P(X1, X0, 0x6f);
            StoreV(rd, X1);
            return true;
        }
        P(X0, X1, 0x6c); // {n low, m low}
        if (imm != 0) PImm(3, X0, imm, 0x73);
        End(X0, rd, false);
        return true;
    }

    private bool Copy(uint w, bool u, bool q, int rd, int rn)
    {
        uint imm5 = w >> 16 & 31, imm4 = w >> 11 & 15;
        if ((imm5 & 15) == 0) return false;
        int log = System.Numerics.BitOperations.TrailingZeroCount(imm5);
        int es = 1 << log, index = (int)(imm5 >> (log + 1));
        var a = _a;
        if (!u && imm4 == 0)
        {
            // DUP Vd.T, Vn.T[index]
            if (es == 8 && !q) return false;
            Begin();
            a.Load(R.Rax, Vr(rn, index * es), es);
            switch (es)
            {
                case 1:
                    a.MovImm(R.R11, 0x0101010101010101);
                    a.Imul(R.Rax, R.R11);
                    break;
                case 2:
                    a.MovImm(R.R11, 0x0001000100010001);
                    a.Imul(R.Rax, R.R11);
                    break;
                case 4:
                    a.Mov(R.R11, R.Rax);
                    a.Shift(X64.Shl, R.R11, 32);
                    a.Alu(X64.Or, R.Rax, R.R11);
                    break;
            }
            a.Store(Vr(rd), R.Rax);
            if (q) a.Store(Vr(rd, 8), R.Rax);
            else a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        if (u && q)
        {
            // INS Vd.T[index], Vn.T[index2]
            int index2 = (int)(imm4 >> log);
            Begin();
            a.Load(R.Rax, Vr(rn, index2 * es), es);
            a.Store(Vr(rd, index * es), R.Rax, es);
            return true;
        }
        return false;
    }

    private bool TwoMisc(uint w, uint op, bool u, bool q, int size, int rd, int rn)
    {
        switch (op)
        {
            case 0x05 when !u && size == 0: // CNT
                Begin();
                LoadV(X0, rn);
                Bytes(X3, 0x0f);
                Const(X4, 0x0302020102010100, 0x0403030203020201); // popcount of 0..15
                P(X1, X0, 0x6f);
                PImm(2, X1, 4, 0x71); // psrlw 4
                P(X0, X3, 0xdb);
                P(X1, X3, 0xdb);
                P(X2, X4, 0x6f);
                P(X2, X0, 0x38, 0x00);
                P(X4, X1, 0x38, 0x00);
                P(X2, X4, 0xfc);
                End(X2, rd, q);
                return true;
            case 0x00 when !u && size < 3: // REV64
            {
                Begin();
                LoadV(X0, rn);
                Span<byte> m = stackalloc byte[16];
                int es = 1 << size;
                for (int k = 0; k < 16; k++)
                {
                    int half = k / 8 * 8, e = (k % 8) / es, b = k % es;
                    m[k] = (byte)(half + (8 / es - 1 - e) * es + b);
                }
                Const(X1, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..]));
                P(X0, X1, 0x38, 0x00);
                End(X0, rd, q);
                return true;
            }
            case 0x08 or 0x09 or 0x0a when !(op == 0x0a && u): // CMGT, CMGE, CMEQ, CMLE, CMLT (#0)
            {
                if (size == 3 && !q) return false;
                Begin();
                LoadV(X0, rn);
                P(X1, X1, 0xef); // zero
                int r = X0;
                switch (op, u)
                {
                    case (0x08, false): CmpGt(X0, X1, size); break; // n > 0
                    case (0x08, true): CmpGt(X1, X0, size); Not(X1); r = X1; break; // !(0 > n)
                    case (0x09, false): CmpEq(X0, X1, size); break; // n == 0
                    case (0x09, true): CmpGt(X0, X1, size); Not(X0); break; // !(n > 0)
                    default: CmpGt(X1, X0, size); r = X1; break; // 0 > n
                }
                End(r, rd, q);
                return true;
            }
            case 0x0b when u: // NEG
                if (size == 3 && !q) return false;
                Begin();
                LoadV(X1, rn);
                P(X0, X0, 0xef);
                P(X0, X1, (byte)(size == 3 ? 0xfb : 0xf8 + size));
                End(X0, rd, q);
                return true;
            case 0x00 when u: // REV32
                return Rev(4, q, size, rd, rn);
            case 0x01 when !u: // REV16
                return Rev(2, q, size, rd, rn);
            case 0x02 or 0x06: // SADDLP, UADDLP, SADALP, UADALP
                return AddPairs(u, op == 0x06, q, size, rd, rn);
            case 0x0b when !u: // ABS
                return Abs(q, size, rd, rn);
            case >= 0x18:
                return VectorFpMisc(w, op, u, q, size, rd, rn);
            case 0x05 when u && size == 0: // NOT (MVN)
                Begin();
                LoadV(X0, rn);
                Not(X0);
                End(X0, rd, q);
                return true;
            case 0x12 when u && size <= 1: // SQXTUN, SQXTUN2
            case 0x14 when size <= 1: // SQXTN, UQXTN (and 2)
            {
                // Words to bytes or doublewords to words, saturated by the pack; QC if a value changed.
                bool unsignedIn = op == 0x14 && u, unsignedOut = op == 0x12 || u;
                int es = 1 << size; // of the result
                Begin();
                LoadV(X0, rn);
                P(X3, X0, 0x6f);
                if (unsignedIn)
                {
                    // UQXTN: the unsigned minimum first (the packs read signed values).
                    if (size == 0) Const(X1, 0x00ff00ff00ff00ff, 0x00ff00ff00ff00ff);
                    else Const(X1, 0x0000ffff0000ffff, 0x0000ffff0000ffff);
                    MaxMin(X0, X1, size + 1, unsigned: true, max: false);
                }
                if (size == 0) P(X0, X0, unsignedOut ? (byte)0x67 : (byte)0x63); // packuswb, packsswb
                else if (unsignedOut) P(X0, X0, 0x38, 0x2b); // packusdw
                else P(X0, X0, 0x6b); // packssdw
                // Widened back: equal to the source unless saturated.
                P(X1, X0, 0x6f);
                Widen(X1, es, signed: !unsignedOut);
                Qc(X1, X3, true);
                if (q)
                {
                    LoadV(X1, rd);
                    P(X1, X0, 0x6c);
                    StoreV(rd, X1);
                }
                else
                {
                    Low64(X0);
                    StoreV(rd, X0);
                }
                return true;
            }
            case 0x12 when !u && size < 3: // XTN, XTN2
            {
                Begin();
                LoadV(X0, rn);
                int es = 1 << size; // of the result
                Span<byte> m = stackalloc byte[16];
                for (int k = 0; k < 16; k++) m[k] = k < 8 ? (byte)(k / es * 2 * es + k % es) : (byte)0x80;
                Const(X1, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..]));
                P(X0, X1, 0x38, 0x00);
                if (q)
                {
                    // XTN2: into the upper half, the lower one kept.
                    LoadV(X1, rd);
                    P(X1, X0, 0x6c);
                    StoreV(rd, X1);
                }
                else
                {
                    StoreV(rd, X0);
                }
                return true;
            }
        }
        return false;
    }

    private bool ShiftImm(uint w, bool u, bool q, int rd, int rn)
    {
        int immh = (int)(w >> 19 & 15), immb = (int)(w >> 16 & 7);
        int log = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)immh);
        int esize = 8 << log, imm7 = immh << 3 | immb;
        uint op = w >> 11 & 0x1f;
        if (op is 0x00 or 0x02 && log == 0 || op == 0x0a && !u && log == 0) return ShiftBytes(op, u, q, imm7, rd, rn);
        switch (op)
        {
            case 0x10 when !u && log < 3: // SHRN, SHRN2
            {
                int shift = 2 * esize - imm7, es = 1 << log;
                Begin();
                LoadV(X0, rn);
                PImm(2, X0, shift, (byte)(0x71 + log)); // psrlw/d/q of the source elements
                Span<byte> m = stackalloc byte[16];
                for (int k = 0; k < 16; k++) m[k] = k < 8 ? (byte)(k / es * 2 * es + k % es) : (byte)0x80;
                Const(X1, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..]));
                P(X0, X1, 0x38, 0x00);
                if (q)
                {
                    LoadV(X1, rd);
                    P(X1, X0, 0x6c);
                    StoreV(rd, X1);
                }
                else
                {
                    StoreV(rd, X0);
                }
                return true;
            }
            case 0x02 when log >= 1 && (u || log < 3): // SSRA, USRA
            {
                if (log == 3 && !q) return false;
                int shift = 2 * esize - imm7;
                Begin();
                LoadV(X0, rn);
                if (shift == esize)
                {
                    if (u) P(X0, X0, 0xef);
                    else PImm(4, X0, esize - 1, (byte)(0x70 + log));
                }
                else
                {
                    PImm(u ? 2 : 4, X0, shift, (byte)(0x70 + log));
                }
                LoadV(X1, rd);
                P(X0, X1, (byte)(log == 3 ? 0xd4 : 0xfc + log));
                End(X0, rd, q);
                return true;
            }
            case 0x14 when log < 3: // SSHLL, USHLL (2: the upper half)
            {
                int shift = imm7 - esize;
                Begin();
                LoadV(X0, rn);
                if (q) PImm(3, X0, 8, 0x73);
                P(X0, X0, 0x38, (byte)((u ? 0x30 : 0x20) + (log == 0 ? 0 : log == 1 ? 3 : 5)));
                if (shift != 0) PImm(6, X0, shift, (byte)(0x71 + log)); // psllw/d/q (wider elements)
                StoreV(rd, X0);
                return true;
            }
            case 0x00 when log >= 1 && (u || log < 3): // SSHR, USHR (halfwords and up; no psraq)
            {
                if (log == 3 && !q) return false;
                int shift = 2 * esize - imm7;
                Begin();
                LoadV(X0, rn);
                if (shift == esize)
                {
                    // USHR by the width: zero; SSHR: the sign (an arithmetic shift by width - 1).
                    if (u) P(X0, X0, 0xef);
                    else PImm(4, X0, esize - 1, (byte)(0x70 + log));
                }
                else
                {
                    PImm(u ? 2 : 4, X0, shift, (byte)(0x70 + log));
                }
                End(X0, rd, q);
                return true;
            }
            case 0x0a when !u && log >= 1: // SHL (halfwords and up)
            {
                if (log == 3 && !q) return false;
                int shift = imm7 - esize;
                Begin();
                LoadV(X0, rn);
                if (shift != 0) PImm(6, X0, shift, (byte)(0x70 + log));
                End(X0, rd, q);
                return true;
            }
        }
        return false;
    }

    /// <summary>USHR, SSHR, USRA, SSRA and SHL of bytes: word shifts masked, or (signed) through words.</summary>
    private bool ShiftBytes(uint op, bool u, bool q, int imm7, int rd, int rn)
    {
        Begin();
        LoadV(X0, rn);
        if (op == 0x0a)
        {
            int shift = imm7 - 8;
            if (shift != 0)
            {
                PImm(6, X0, shift, 0x71); // psllw
                Bytes(X1, (byte)(0xff << shift));
                P(X0, X1, 0xdb);
            }
            End(X0, rd, q);
            return true;
        }
        int right = 16 - imm7; // 1..8
        if (u)
        {
            if (right == 8)
            {
                P(X0, X0, 0xef);
            }
            else
            {
                PImm(2, X0, right, 0x71); // psrlw
                Bytes(X1, (byte)(0xff >> right));
                P(X0, X1, 0xdb);
            }
        }
        else
        {
            // Each byte to the high byte of a word, shifted arithmetically by 8 more, packed back.
            int by = Math.Min(right, 7) + 8;
            P(X1, X0, 0x6f);
            P(X0, X0, 0x60); // punpcklbw
            P(X1, X1, 0x68); // punpckhbw
            PImm(4, X0, by, 0x71); // psraw
            PImm(4, X1, by, 0x71);
            P(X0, X1, 0x63); // packsswb
        }
        if (op == 0x02)
        {
            LoadV(X1, rd);
            P(X0, X1, 0xfc);
        }
        End(X0, rd, q);
        return true;
    }

    /// <summary>
    /// Scalar single and double FMOV (register, immediate) and FADD, FSUB, FMUL, FDIV as SSE. The
    /// arithmetic runs only with FPCR's default modes (round to nearest, no flush to zero, no default
    /// NaN, as SimdFp) and keeps only a result that is not a NaN: the host's NaN rules differ from
    /// the guest's (which NaN operand, the default NaN's sign), so SimdFp makes those.
    /// </summary>
    private bool ScalarFp(uint w, int rd, int rn, int rm)
    {
        // FABD (scalar): FSUB with the sign cleared.
        bool abd = (w & 0xffa0fc00) == 0x7ea0d400;
        uint type = abd ? w >> 22 & 1 : w >> 22 & 3;
        if (type > 1) return false;
        int es = type == 0 ? 4 : 8;
        var a = _a;
        if ((w & 0xff201fe0) == 0x1e201000)
        {
            // FMOV (immediate)
            Begin();
            a.MovImm(R.Rax, SimdFp.ExpandImm(w >> 13 & 0xff, es));
            a.Store(Vr(rd), R.Rax);
            a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        if ((w & 0xff3ffc00) == 0x1e204000)
        {
            // FMOV (register)
            Begin();
            a.Load(R.Rax, Vr(rn), es);
            a.Store(Vr(rd), R.Rax);
            a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        if (!abd && (w & 0xff200c00) != 0x1e200800) return false;
        uint op = abd ? 3 : w >> 12 & 15;
        if (op > 3) return false;
        byte opcode = op switch { 0 => 0x59, 1 => 0x5e, 2 => 0x58, _ => 0x5c }; // mul, div, add, sub
        int slow = a.NewLabel(), done = a.NewLabel(), exit = ExitHere();
        Begin();
        a.Load(R.Rax, new Mem(R.Rcx, -20), 4);
        a.TestImm(R.Rax, 0x07c00000, false);
        a.J(CC.NE, slow);
        LoadS(X0, rn);
        LoadS(X1, rm);
        a.Sse(es == 8 ? 0xf2 : 0xf3, X0, X1, opcode);
        a.MovqFromXmm(R.Rax, X0);
        if (abd && es == 8)
        {
            a.Shift(X64.Shl, R.Rax, 1);
            a.Shift(X64.Shr, R.Rax, 1);
        }
        else if (abd)
        {
            a.AluImm(X64.And, R.Rax, int.MaxValue, false);
        }
        // A NaN: its magnitude (shifted past the sign) above infinity's.
        if (es == 8)
        {
            a.Lea(R.R11, new Mem(R.Rax, 0, R.Rax, 1));
            a.MovImm(R.Rdx, 0xffe0000000000000);
            a.Alu(X64.Cmp, R.R11, R.Rdx);
        }
        else
        {
            a.Mov(R.Rax, R.Rax, false);
            a.Lea(R.R11, new Mem(R.Rax, 0, R.Rax, 1));
            a.AluImm(X64.Cmp, R.R11, unchecked((int)0xff000000), false);
        }
        a.J(CC.A, slow);
        a.Store(Vr(rd), R.Rax);
        a.StoreImm(Vr(rd, 8), 0);
        a.Bind(done);
        var i = A64.Decode(w);
        ColdAct(() =>
        {
            a.Bind(slow);
            a.MovImm(R.R11, (ulong)i.Hop << 32 | w);
            a.CallTo(_code.HelperStub);
            a.Test(R.Rax, R.Rax, false);
            a.J(CC.NE, exit);
            a.Jmp(done);
        });
        return true;
    }

    /// <summary>
    /// FCMP and FCMPE, SCVTF (and UCVTF from a W register), FCVTZS, FJCVTZS, FABS and FNEG on
    /// scalar singles and doubles as SSE. What the host gives no exact answer for goes to SimdFp
    /// from a cold path: a NaN compared, a conversion out of range (the host's "integer
    /// indefinite"), FJCVTZS of anything but an int32 exactly (or -0), conversions that round
    /// unless FPCR's rounding mode is the default, and every operand under FPCR.FZ, which makes a
    /// denormal one zero.
    /// </summary>
    private bool FpCompareConvert(uint w, int rd, int rn, int rm)
    {
        uint type = w >> 22 & 3;
        if (type > 1) return false;
        bool dbl = type == 1, sf = (w & 0x80000000) != 0;
        var a = _a;
        int pre = dbl ? 0xf2 : 0xf3;
        if ((w & 0xff20fc07) == 0x1e202000)
        {
            // FCMP, FCMPE (register or #0.0): NZCV less 1000, equal 0110, greater 0010; a NaN (unordered) to SimdFp.
            var (slow, done) = Cold(w);
            Begin();
            NoFlushToZero(slow);
            LoadS(X0, rn);
            if ((w & 8) != 0) P(X1, X1, 0xef);
            else LoadS(X1, rm);
            // ucomisd / ucomiss
            a.SseWide(dbl ? 0x66 : 0, X0, X1, false, 0x2e);
            a.J(CC.P, slow);
            a.Set(CC.B, R.Rax);
            a.Set(CC.E, R.Rdx);
            a.Movzx8(R.Rax, R.Rax);
            a.Movzx8(R.Rdx, R.Rdx);
            // 2 * (3 * less + 2 * equal + 1), into bits 31-28.
            a.Lea(R.Rax, new Mem(R.Rax, 0, R.Rax, 2), false);
            a.Lea(R.Rax, new Mem(R.Rax, 1, R.Rdx, 2), false);
            a.Shift(X64.Shl, R.Rax, 29, false);
            a.Store(S(L.Nzcv), R.Rax, 4);
            a.StoreImm(S(L.FlagKind), 0, 4);
            a.Bind(done);
            _fl = Flags.Mat;
            _host = false;
            return true;
        }
        if ((w & 0x7f3efc00) == 0x1e220000)
        {
            // SCVTF, UCVTF (general register to floating point). UCVTF from an X register: SimdFp.
            bool u = (w & 0x10000) != 0;
            if (u && sf) return false;
            var (slow, done) = Cold(w);
            Begin();
            // Exact unless it rounds: a W register to a double never does.
            if (sf || !dbl)
            {
                a.Load(R.Rax, new Mem(R.Rcx, -20), 4);
                a.TestImm(R.Rax, 0x00c00000, false);
                a.J(CC.NE, slow);
            }
            Ld(R.Rax, rn, false, sf);
            if (!sf) a.Mov(R.Rax, R.Rax, false);
            P(X0, X0, 0xef);
            // UCVTF from W: the zero-extended value as 64 bits.
            a.SseWide(pre, X0, (int)R.Rax, sf || u, 0x2a);
            StoreV(rd, X0);
            a.Bind(done);
            return true;
        }
        if ((w & 0x7f3ffc00) == 0x1e380000)
        {
            // FCVTZS (to a general register, toward zero): out of range or a NaN (the host's
            // 0x80..0) to SimdFp, which saturates.
            var (slow, done) = Cold(w);
            Begin();
            NoFlushToZero(slow);
            LoadS(X0, rn);
            a.SseWide(pre, (int)R.Rax, X0, sf, 0x2c);
            if (sf)
            {
                a.MovImm(R.R11, 0x8000000000000000);
                a.Alu(X64.Cmp, R.Rax, R.R11);
            }
            else
            {
                a.AluImm(X64.Cmp, R.Rax, int.MinValue, false);
            }
            a.J(CC.E, slow);
            St(rd, R.Rax);
            a.Bind(done);
            return true;
        }
        if (SimdFp.IsFjcvtzs(w))
        {
            // FJCVTZS: the double truncated, modulo 2^32, Z when that is exact (an int32 exactly).
            // A NaN, an infinity, -0 or a magnitude past 2^63 to SimdFp.
            var (slow, done) = Cold(w);
            Begin();
            NoFlushToZero(slow);
            LoadS(X0, rn);
            a.MovqFromXmm(R.R11, X0);
            a.MovImm(R.Rdx, 0x8000000000000000);
            a.Alu(X64.Cmp, R.R11, R.Rdx);
            a.J(CC.E, slow);
            // The truncated value converted, and the operand to 32 bits for its flags alone: invalid
            // past an int32, else inexact if it is not an integer, as here.
            P(X2, X2, 0xef);
            a.Sse(0x66, X2, X0, 0x3a, 0x0b); // roundsd, toward zero
            a.Byte(11);
            a.SseWide(0xf2, (int)R.R11, X0, false, 0x2c);
            a.SseWide(0xf2, (int)R.Rax, X2, true, 0x2c);
            a.Alu(X64.Cmp, R.Rax, R.Rdx);
            a.J(CC.E, slow);
            // Exact: truncated, the same double (no NaN gets here); and within int32.
            a.SseWide(0x66, X2, X0, false, 0x2e);
            a.Set(CC.E, R.Rdx);
            a.Movsxd(R.R11, R.Rax);
            a.Alu(X64.Cmp, R.R11, R.Rax);
            a.Set(CC.E, R.R11);
            a.Movzx8(R.Rdx, R.Rdx);
            a.Movzx8(R.R11, R.R11);
            a.Alu(X64.And, R.Rdx, R.R11, false);
            a.Shift(X64.Shl, R.Rdx, 30, false);
            a.Mov(R.Rax, R.Rax, false);
            St(rd, R.Rax);
            a.Store(S(L.Nzcv), R.Rdx, 4);
            a.StoreImm(S(L.FlagKind), 0, 4);
            a.Bind(done);
            _fl = Flags.Mat;
            _host = false;
            return true;
        }
        if (!sf && (w & 0xff200c00) == 0x1e200c00)
        {
            // FCSEL: the condition first (it may use rax, rcx and rdx); moves keep the host flags.
            Prepare();
            var cc = Cond(w >> 12 & 15);
            Begin();
            a.Load(R.Rax, Vr(rm), dbl ? 8 : 4);
            a.Load(R.Rdx, Vr(rn), dbl ? 8 : 4);
            a.Cmov(cc, R.Rax, R.Rdx);
            a.Store(Vr(rd), R.Rax);
            a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        if (!sf && (w & 0xff3e7c00) == 0x1e204000 && ((w >> 15) & 3) is 1 or 2)
        {
            // FABS, FNEG: the sign bit (no FPCR or NaN rules apply).
            bool neg = (w & 0x10000) != 0;
            Begin();
            a.Load(R.Rax, Vr(rn), dbl ? 8 : 4);
            if (dbl)
            {
                a.MovImm(R.R11, neg ? 0x8000000000000000 : 0x7fffffffffffffff);
                a.Alu(neg ? X64.Xor : X64.And, R.Rax, R.R11);
            }
            else
            {
                a.AluImm(neg ? X64.Xor : X64.And, R.Rax, neg ? int.MinValue : int.MaxValue, false);
            }
            a.Store(Vr(rd), R.Rax);
            a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The labels of an instruction's cold path to SimdFp (as <see cref="NativeEmitter.Helper"/>:
    /// guest registers it reads stored, the one it writes loaded back) and of the code after it.
    /// </summary>
    private (int Slow, int Done) Cold(uint w)
    {
        var a = _a;
        int slow = a.NewLabel(), done = a.NewLabel(), exit = ExitHere();
        var i = A64.Decode(w);
        ColdAct(() =>
        {
            a.Bind(slow);
            for (int r = 0; r < 31; r++)
                if ((i.XRead >> r & 1) != 0 && Mapped(r)) a.Store(XMem(r), _map[r]);
            a.MovImm(R.R11, (ulong)i.Hop << 32 | w);
            a.CallTo(_code.HelperStub);
            a.Test(R.Rax, R.Rax, false);
            a.J(CC.NE, exit);
            if (i.XWrite >= 0 && Mapped(i.XWrite)) a.Load(_map[i.XWrite], XMem(i.XWrite));
            a.Jmp(done);
        });
        return (slow, done);
    }
}
