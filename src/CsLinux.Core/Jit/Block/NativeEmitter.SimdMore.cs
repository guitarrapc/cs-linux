namespace CsLinux.Jit.Block;

/// <summary>
/// More AdvSIMD as SSE: the dot products, pairwise widening adds, ABS, REV16/REV32, USHL/SSHL by
/// a register, and the vector floating point a .NET program's Vector128 and AdvSimd code paths
/// use (FeatherQR's QR encoder and decoder ran 19 million of these through SimdFp).
/// </summary>
/// <remarks>
/// Floating point keeps the rules of <see cref="ScalarFp"/>: only with FPCR's default modes (FZ
/// changes even a rounding or a minimum, by flushing a subnormal operand), and
/// any NaN (an operand or a result) goes to SimdFp from a cold path, before Vd is written. As
/// there, the cumulative exception bits of FPSR are not kept by the SSE forms.
/// </remarks>
internal sealed partial class NativeEmitter
{
    /// <summary>An SSE instruction without a prefix (the packed single forms): 0F op.</summary>
    private void Ps(int x, int y, byte op) => _a.SseWide(0, x, y, false, op);

    /// <summary>The packed single (no prefix) or double (66) form of a floating point op.</summary>
    private void Pf(bool dbl, int x, int y, byte op) => _a.SseWide(dbl ? 0x66 : 0, x, y, false, op);

    /// <summary>eax = the sign bits of x's single (movmskps) or double (movmskpd) elements.</summary>
    private void MoveMask(bool dbl, int x) => Pf(dbl, (int)R.Rax, x, 0x50);

    /// <summary>
    /// To slow if FPCR is not in its default modes (rounding to nearest, no flush to zero, no
    /// default NaN; as <see cref="ScalarFp"/>). rcx holds the V file's address.
    /// </summary>
    private void FpcrDefault(int slow)
    {
        _a.Load(R.Rax, new Mem(R.Rcx, -20), 4);
        _a.TestImm(R.Rax, 0x07c00000, false);
        _a.J(CC.NE, slow);
    }

    /// <summary>To slow if any element (of the low 8 bytes unless q) of x is a NaN; x is kept, X5 used.</summary>
    private void IfNaN(bool dbl, bool q, int x, int slow)
    {
        var a = _a;
        P(X5, x, 0x6f);
        Pf(dbl, X5, x, 0xc2); // cmpunordps/pd x5, x
        a.Byte(3);
        MoveMask(dbl, X5);
        a.TestImm(R.Rax, q ? 0xf : dbl ? 1 : 3, false);
        a.J(CC.NE, slow);
    }

    /// <summary>To slow if any element pair of x and y is unordered (either a NaN); X5 used.</summary>
    private void IfEitherNaN(bool dbl, bool q, int x, int y, int slow)
    {
        var a = _a;
        P(X5, x, 0x6f);
        Pf(dbl, X5, y, 0xc2);
        a.Byte(3);
        MoveMask(dbl, X5);
        a.TestImm(R.Rax, q ? 0xf : dbl ? 1 : 3, false);
        a.J(CC.NE, slow);
    }

    /// <summary>
    /// UDOT and SDOT (vector, and by element when index is 0-3): each 32-bit element of Vd plus
    /// the dot product of the four bytes of Vn and Vm at its place. Bytes are widened to words,
    /// multiplied and added in pairs (pmaddwd) and the pairs added (phaddd).
    /// </summary>
    private bool Dot(bool u, bool q, int rd, int rn, int rm, int index)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (index >= 0) PImm(X1, X1, 0x55 * index, 0x70); // pshufd: the element to all four
        P(X2, X0, 0x6f);
        P(X3, X1, 0x6f);
        Widen(X0, 1, !u);
        Widen(X1, 1, !u);
        P(X0, X1, 0xf5); // pmaddwd: words 0-7's pairs
        if (q)
        {
            PImm(3, X2, 8, 0x73);
            PImm(3, X3, 8, 0x73);
            Widen(X2, 1, !u);
            Widen(X3, 1, !u);
            P(X2, X3, 0xf5);
        }
        else
        {
            P(X2, X0, 0x6f);
        }
        P(X0, X2, 0x38, 0x02); // phaddd: the four sums
        LoadV(X1, rd);
        P(X1, X0, 0xfe); // paddd
        End(X1, rd, q);
        return true;
    }

    /// <summary>UADDLP, SADDLP, UADALP, SADALP: adjacent pairs added into elements twice as wide (and to Vd).</summary>
    private bool AddPairs(bool u, bool acc, bool q, int size, int rd, int rn)
    {
        if (size == 3) return false;
        Begin();
        LoadV(X0, rn);
        if (!q) Low64(X0);
        switch (size)
        {
            case 0:
                // pmaddubsw: unsigned bytes of the first operand times signed ones of the second.
                Bytes(X1, 1);
                if (u)
                {
                    P(X0, X1, 0x38, 0x04);
                }
                else
                {
                    P(X1, X0, 0x38, 0x04);
                    P(X0, X1, 0x6f);
                }
                break;
            case 1:
                // pmaddwd by ones (signed); unsigned: biased by 0x8000 each, 0x10000 added back.
                Const(X1, 0x0001000100010001, 0x0001000100010001);
                if (u)
                {
                    Const(X2, 0x8000800080008000, 0x8000800080008000);
                    P(X0, X2, 0xef);
                }
                P(X0, X1, 0xf5);
                if (u)
                {
                    Const(X1, 0x0001000000010000, 0x0001000000010000);
                    P(X0, X1, 0xfe);
                }
                break;
            default:
                // The even and the odd words, widened (pmovzxdq or pmovsxdq) and added.
                PImm(X1, X0, 0b11_01_11_01, 0x70); // pshufd
                PImm(X0, X0, 0b10_00_10_00, 0x70);
                Widen(X0, 4, !u);
                Widen(X1, 4, !u);
                P(X0, X1, 0xd4); // paddq
                break;
        }
        if (acc)
        {
            LoadV(X1, rd);
            P(X0, X1, size == 2 ? (byte)0xd4 : (byte)(0xfd + size)); // paddw, paddd, paddq
        }
        End(X0, rd, q);
        return true;
    }

    /// <summary>ABS (vector): pabsb/w/d; doublewords as (x xor s) - s with s the sign (pcmpgtq).</summary>
    private bool Abs(bool q, int size, int rd, int rn)
    {
        if (size == 3 && !q) return false;
        Begin();
        LoadV(X1, rn);
        if (size < 3)
        {
            P(X0, X1, 0x38, (byte)(0x1c + size));
        }
        else
        {
            P(X2, X2, 0xef);
            P(X2, X1, 0x38, 0x37); // pcmpgtq: 0 > x
            P(X0, X1, 0x6f);
            P(X0, X2, 0xef);
            P(X0, X2, 0xfb); // psubq
        }
        End(X0, rd, q);
        return true;
    }

    /// <summary>REV16 and REV32: the elements reversed within each 2- or 4-byte container.</summary>
    private bool Rev(int container, bool q, int size, int rd, int rn)
    {
        int es = 1 << size;
        if (es >= container) return false;
        Begin();
        LoadV(X0, rn);
        Span<byte> m = stackalloc byte[16];
        for (int k = 0; k < 16; k++)
        {
            int c = k / container * container, e = (k % container) / es, b = k % es;
            m[k] = (byte)(c + (container / es - 1 - e) * es + b);
        }
        Const(X1, BitConverter.ToUInt64(m), BitConverter.ToUInt64(m[8..]));
        P(X0, X1, 0x38, 0x00);
        End(X0, rd, q);
        return true;
    }

    /// <summary>USHL and SSHL (register) of bytes, and USHL of doublewords.</summary>
    private bool ShiftByRegister(bool u, bool q, int size, int rd, int rn, int rm)
    {
        if (size == 0) return ShiftBytesByRegister(u, q, rd, rn, rm);
        if (size == 3 && u && q) return ShiftQuadsByRegister(rd, rn, rm);
        if (size == 1 && u) return ShiftWordsByRegister(q, rd, rn, rm);
        return false;
    }

    /// <summary>
    /// USHL .8H/.4H: with t = s + 16 (s the signed low byte of Vm's halfword), a factor 2^(t mod 16)
    /// (0 unless t is in 0..31) from two pshufb tables; t of 16 and up shifts left (pmullw), below
    /// 16 right by 16 - t (pmulhuw: the high half of the product).
    /// </summary>
    private bool ShiftWordsByRegister(bool q, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        PImm(6, X1, 8, 0x71); // psllw 8
        PImm(4, X1, 8, 0x71); // psraw 8: s
        Const(X2, 0x0010001000100010, 0x0010001000100010);
        P(X1, X2, 0xfd); // paddw: t
        P(X2, X1, 0x6f);
        PImm(2, X2, 5, 0x71); // psrlw 5: zero when t is in 0..31
        P(X3, X3, 0xef);
        P(X2, X3, 0x75); // pcmpeqw: valid
        P(X3, X1, 0x6f);
        PImm(6, X3, 11, 0x71);
        PImm(4, X3, 15, 0x71); // t & 16: left
        Const(X4, 0x000f000f000f000f, 0x000f000f000f000f);
        P(X1, X4, 0xdb); // pand: t mod 16
        P(X4, X1, 0x6f);
        PImm(6, X4, 8, 0x71);
        P(X1, X4, 0xeb); // in both bytes of the halfword
        P(X4, X4, 0x76); // all ones
        P(X2, X4, 0xef); // not valid
        P(X1, X2, 0xeb); // por: those 0xffff (pshufb gives 0)
        Const(X2, 0x8040201008040201, 0);
        P(X2, X1, 0x38, 0x00); // the factors' low bytes
        Const(X4, 0, 0x8040201008040201);
        P(X4, X1, 0x38, 0x00); // their high bytes
        Const(X5, 0x00ff00ff00ff00ff, 0x00ff00ff00ff00ff);
        P(X2, X5, 0xdb);
        P(X5, X4, 0xdf); // pandn
        P(X2, X5, 0xeb); // the factors
        P(X4, X0, 0x6f);
        P(X4, X2, 0xd5); // pmullw: left
        P(X0, X2, 0xe4); // pmulhuw: right
        P(X4, X3, 0xdb);
        P(X3, X0, 0xdf);
        P(X4, X3, 0xeb);
        End(X4, rd, q);
        return true;
    }

    /// <summary>CMGT, CMGE, CMHI, CMHS .2D: pcmpgtq (unsigned: both with the sign bit flipped).</summary>
    private bool CompareQuads(bool u, bool ge, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (u)
        {
            Const(X2, 1UL << 63, 1UL << 63);
            P(X0, X2, 0xef);
            P(X1, X2, 0xef);
        }
        if (ge)
        {
            // n >= m: not m > n.
            CmpGt(X1, X0, 3);
            Not(X1);
            StoreV(rd, X1);
        }
        else
        {
            CmpGt(X0, X1, 3);
            StoreV(rd, X0);
        }
        return true;
    }

    /// <summary>PMULL .8H (and PMULL2): carry-less byte products, a shift and exclusive or per bit of n.</summary>
    private bool PolyMulBytes(bool q, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (q)
        {
            PImm(3, X0, 8, 0x73);
            PImm(3, X1, 8, 0x73);
        }
        Widen(X0, 1, false);
        Widen(X1, 1, false);
        P(X2, X2, 0xef);
        for (int i = 0; i < 8; i++)
        {
            // All ones in the halfwords whose n has bit i: m << i into the result there.
            P(X3, X0, 0x6f);
            PImm(6, X3, 15 - i, 0x71);
            PImm(4, X3, 15, 0x71);
            P(X3, X1, 0xdb);
            P(X2, X3, 0xef);
            if (i < 7) P(X1, X1, 0xfd); // paddw: m << 1
        }
        StoreV(rd, X2);
        return true;
    }

    /// <summary>UMULL, SMULL, UMLAL, SMLAL, UMLSL, SMLSL (and their "2") of bytes and halfwords.</summary>
    private bool MulLong(uint op, bool u, bool q, int size, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (q)
        {
            PImm(3, X0, 8, 0x73);
            PImm(3, X1, 8, 0x73);
        }
        Widen(X0, 1 << size, !u);
        Widen(X1, 1 << size, !u);
        if (size == 0) P(X0, X1, 0xd5); // pmullw: the whole product
        else P(X0, X1, 0x38, 0x40); // pmulld
        if (op == 0x0c)
        {
            StoreV(rd, X0);
            return true;
        }
        LoadV(X1, rd);
        P(X1, X0, (byte)((op == 0x08 ? 0xfd : 0xf9) + size)); // paddw/d, psubw/d
        StoreV(rd, X1);
        return true;
    }

    /// <summary>
    /// SCVTF, UCVTF (scalar, from the integer in Vn): cvtsi2ss/sd of the value as 64 bits; an
    /// unsigned doubleword's to SimdFp. Exact or rounded to nearest: other rounding modes to SimdFp.
    /// </summary>
    private bool ScalarIntToFp(uint w, bool u, bool dbl, int rd, int rn)
    {
        if (u && dbl) return false;
        var a = _a;
        var (slow, done) = Cold(w);
        Begin();
        a.Load(R.Rax, new Mem(R.Rcx, -20), 4);
        a.TestImm(R.Rax, 0x00c00000, false);
        a.J(CC.NE, slow);
        if (dbl) a.Load(R.Rax, Vr(rn), 8);
        else a.Load(R.Rax, Vr(rn), 4, signed: !u);
        P(X0, X0, 0xef);
        a.SseWide(dbl ? 0xf2 : 0xf3, X0, (int)R.Rax, true, 0x2a);
        StoreV(rd, X0);
        a.Bind(done);
        return true;
    }

    /// <summary>
    /// Bytes shifted by the signed byte of Vm at their place: for s in -8..7 the result is bits
    /// 8-15 of the widened byte (zero- or sign-extended) times 2^(s+8) (pmullw); outside that
    /// zero, or for SSHL right by more than 8 the same as by 8 (the sign). The factors' two bytes
    /// come from two pshufb tables, indexed by s + 8 (an index past 15 made 0xff, which gives 0).
    /// </summary>
    private bool ShiftBytesByRegister(bool u, bool q, int rd, int rn, int rm)
    {
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        if (!u)
        {
            Bytes(X2, 0xf8);
            P(X1, X2, 0x38, 0x3c); // pmaxsb: -8 at least
        }
        Bytes(X2, 8);
        P(X1, X2, 0xfc); // paddb: the index s + 8
        Bytes(X2, 15);
        P(X3, X1, 0x6f);
        P(X3, X2, 0xda); // pminub
        P(X3, X1, 0x74); // pcmpeqb: in 0..15
        Not(X3);
        P(X1, X3, 0xeb); // por: the others 0xff
        Const(X2, 0x8040201008040201, 0);
        P(X2, X1, 0x38, 0x00); // the factors' low bytes
        Const(X3, 0, 0x8040201008040201);
        P(X3, X1, 0x38, 0x00); // their high bytes
        P(X4, X2, 0x6f);
        P(X2, X3, 0x60); // punpcklbw: the factors of bytes 0-7, as words
        P(X4, X3, 0x68); // punpckhbw: of bytes 8-15
        P(X1, X0, 0x6f);
        Widen(X1, 1, !u);
        PImm(3, X0, 8, 0x73);
        Widen(X0, 1, !u);
        P(X1, X2, 0xd5); // pmullw
        P(X0, X4, 0xd5);
        PImm(2, X1, 8, 0x71); // psrlw 8
        PImm(2, X0, 8, 0x71);
        P(X1, X0, 0x67); // packuswb (each word is below 256)
        End(X1, rd, q);
        return true;
    }

    /// <summary>
    /// USHL .2D: each doubleword shifted by the signed low byte of Vm's at its place: psllq and
    /// psrlq by a count in a register (64 or more gives 0), one element at a time.
    /// </summary>
    private bool ShiftQuadsByRegister(int rd, int rn, int rm)
    {
        var a = _a;
        Begin();
        LoadV(X0, rn);
        for (int k = 0; k < 2; k++)
        {
            int x = k == 0 ? X1 : X2;
            // rax: the left count (s, or 255 if s < 0); rdx: the right one (-s, or 255 if s <= 0).
            a.Load(R.Rax, Vr(rm, 8 * k), 1, signed: true);
            a.Mov(R.Rdx, R.Rax);
            a.Neg(R.Rdx);
            a.MovImm(R.R11, 255);
            a.Test(R.Rax, R.Rax);
            a.Cmov(CC.S, R.Rax, R.R11);
            a.Test(R.Rdx, R.Rdx);
            a.Cmov(CC.LE, R.Rdx, R.R11);
            a.MovqToXmm(X3, R.Rax);
            a.MovqToXmm(X4, R.Rdx);
            P(x, X0, 0x6f);
            P(X5, X0, 0x6f);
            P(x, X3, 0xf3); // psllq
            P(X5, X4, 0xd3); // psrlq
            P(x, X5, 0xeb);
        }
        PImm(3, X2, 8, 0x73); // element 1's result to the low half
        P(X1, X2, 0x6c); // punpcklqdq
        StoreV(rd, X1);
        return true;
    }

    /// <summary>
    /// The three-same floating point forms: FADD, FSUB, FMUL, FDIV, FADDP (a NaN result to
    /// SimdFp), FMAX, FMIN, FMAXNM, FMINNM (a NaN operand to SimdFp) and FCMEQ, FCMGE, FCMGT
    /// (likewise). size is bits 23-22 (bit 23 part of the opcode, bit 22 the element size).
    /// </summary>
    private bool VectorFp(uint w, uint op, bool u, bool q, int size, int rd, int rn, int rm)
    {
        bool dbl = (size & 1) != 0, hi = (size & 2) != 0;
        if (dbl && !q) return false;
        var a = _a;
        int kind; // 0: arithmetic, 1: min/max, 2: compare, 3: pairwise add
        byte opcode;
        bool swap = false, max = false;
        switch (op, u, hi)
        {
            case (0x1a, false, false): kind = 0; opcode = 0x58; break; // FADD
            case (0x1a, false, true): kind = 0; opcode = 0x5c; break; // FSUB
            case (0x1b, true, false): kind = 0; opcode = 0x59; break; // FMUL
            case (0x1f, true, false): kind = 0; opcode = 0x5e; break; // FDIV
            case (0x1a, true, false): kind = 3; opcode = 0x58; break; // FADDP
            case (0x1e, false, _) or (0x18, false, _): kind = 1; opcode = hi ? (byte)0x5d : (byte)0x5f; max = !hi; break; // FMAX(NM), FMIN(NM)
            case (0x1c, false, false): kind = 2; opcode = 0; break; // FCMEQ: cmpeq
            case (0x1c, true, false): kind = 2; opcode = 2; swap = true; break; // FCMGE: m <= n
            case (0x1c, true, true): kind = 2; opcode = 1; swap = true; break; // FCMGT: m < n
            default: return false;
        }
        var (slow, done) = Cold(w);
        Begin();
        FpcrDefault(slow);
        LoadV(X0, rn);
        LoadV(X1, rm);
        switch (kind)
        {
            case 0:
                Pf(dbl, X0, X1, opcode);
                IfNaN(dbl, q, X0, slow);
                End(X0, rd, q);
                break;
            case 3:
            {
                // {n0+n1, n2+n3, m0+m1, m2+m3} (64-bit: {n0+n1, m0+m1}).
                if (!q)
                {
                    P(X0, X1, 0x6c); // {n low, m low}
                    P(X1, X0, 0x6f);
                }
                P(X2, X0, 0x6f);
                if (dbl)
                {
                    P(X2, X1, 0x6c); // {n0, m0}
                    P(X0, X1, 0x6d); // {n1, m1}
                }
                else
                {
                    Ps(X2, X1, 0xc6); // shufps: the evens
                    a.Byte(0b10_00_10_00);
                    Ps(X0, X1, 0xc6); // the odds
                    a.Byte(0b11_01_11_01);
                }
                Pf(dbl, X0, X2, 0x58);
                IfNaN(dbl, q, X0, slow);
                End(X0, rd, q);
                break;
            }
            case 1:
                // Equal operands (+0 and -0 among them): both orders, or'ed for the minimum (-0
                // wins), and'ed for the maximum (+0 wins).
                IfEitherNaN(dbl, q, X0, X1, slow);
                P(X2, X1, 0x6f);
                Pf(dbl, X2, X0, opcode);
                Pf(dbl, X0, X1, opcode);
                P(X0, X2, max ? (byte)0xdb : (byte)0xeb);
                End(X0, rd, q);
                break;
            default:
                IfEitherNaN(dbl, q, X0, X1, slow);
                if (swap)
                {
                    Pf(dbl, X1, X0, 0xc2);
                    a.Byte(opcode);
                    End(X1, rd, q);
                }
                else
                {
                    Pf(dbl, X0, X1, 0xc2);
                    a.Byte(opcode);
                    End(X0, rd, q);
                }
                break;
        }
        a.Bind(done);
        return true;
    }

    /// <summary>
    /// The two-register-misc floating point forms: FRINTN, FRINTM, FRINTP, FRINTZ, FRINTI
    /// (roundps/pd), FCVTZS and FCVTZU of singles (cvttps2dq: anything it cannot convert exactly
    /// to SimdFp, which saturates), SCVTF of words (cvtdq2ps). size is bits 23-22.
    /// </summary>
    private bool VectorFpMisc(uint w, uint op, bool u, bool q, int size, int rd, int rn)
    {
        bool dbl = (size & 1) != 0, hi = (size & 2) != 0;
        if (dbl && !q) return false;
        var a = _a;
        int round = (op, u, hi) switch
        {
            (0x18, false, false) => 0, // FRINTN
            (0x19, false, false) => 1, // FRINTM
            (0x18, false, true) => 2, // FRINTP
            (0x19, false, true) => 3, // FRINTZ
            (0x19, true, true) => 4, // FRINTI (FPCR's mode: the default, nearest)
            _ => -1,
        };
        if (round >= 0)
        {
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow); // FZ flushes a subnormal operand first
            LoadV(X1, rn);
            a.Sse(0x66, X0, X1, 0x3a, dbl ? (byte)0x09 : (byte)0x08); // roundps/pd
            a.Byte(round == 4 ? 0 : round | 8);
            IfNaN(dbl, q, X0, slow);
            End(X0, rd, q);
            a.Bind(done);
            return true;
        }
        if (op == 0x1b && hi && !dbl)
        {
            // FCVTZS, FCVTZU (to integer, toward zero) of singles.
            var (slow, done) = Cold(w);
            Begin();
            LoadV(X1, rn);
            a.Sse(0xf3, X0, X1, 0x5b); // cvttps2dq
            if (u)
            {
                // A negative result (-1 or less, a NaN, 2^31 and up): SimdFp.
                MoveMask(false, X0);
            }
            else
            {
                // 0x80000000: out of range or a NaN (or exactly -2^31; SimdFp gives the same).
                Const(X2, 0x8000000080000000, 0x8000000080000000);
                P(X2, X0, 0x76); // pcmpeqd
                MoveMask(false, X2);
            }
            a.TestImm(R.Rax, q ? 0xf : 3, false);
            a.J(CC.NE, slow);
            End(X0, rd, q);
            a.Bind(done);
            return true;
        }
        if (op == 0x1d && !u && !hi && !dbl)
        {
            // SCVTF of words: rounds unless FPCR's mode is the default.
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadV(X1, rn);
            Ps(X0, X1, 0x5b); // cvtdq2ps
            End(X0, rd, q);
            a.Bind(done);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Scalar FRINTN, FRINTM, FRINTP, FRINTZ, FRINTI (roundss/sd), FCVT between single and double
    /// (cvtss2sd, cvtsd2ss), FMAX, FMIN, FMAXNM, FMINNM. A NaN (result, or operand of the min/max)
    /// to SimdFp.
    /// </summary>
    private bool ScalarFpMore(uint w, int rd, int rn, int rm)
    {
        uint type = w >> 22 & 3;
        if (type > 1) return false;
        bool dbl = type == 1;
        var a = _a;
        if ((w & 0xff3c7c00) == 0x1e244000)
        {
            int mode = (int)(w >> 15 & 7);
            if (mode is 4 or 6) return false; // FRINTA (ties away), FRINTX (inexact)
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadS(X1, rn);
            P(X0, X0, 0xef);
            a.Sse(0x66, X0, X1, 0x3a, dbl ? (byte)0x0b : (byte)0x0a); // roundsd/ss
            a.Byte(mode switch { 0 => 8, 1 => 10, 2 => 9, 3 => 11, _ => 0 });
            IfNaN(dbl, false, X0, slow);
            StoreScalar(X0, rd, dbl);
            a.Bind(done);
            return true;
        }
        if ((w & 0xff3e7c00) == 0x1e224000 && (w >> 15 & 3) is 0 or 1 && (w >> 15 & 3) != type)
        {
            // FCVT Sd, Dn (to single: rounds) or Dd, Sn.
            bool toDouble = (w >> 15 & 3) == 1;
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadS(X1, rn);
            P(X0, X0, 0xef);
            a.Sse(toDouble ? 0xf3 : 0xf2, X0, X1, 0x5a); // cvtss2sd, cvtsd2ss
            IfNaN(toDouble, false, X0, slow);
            StoreScalar(X0, rd, toDouble);
            a.Bind(done);
            return true;
        }
        if ((w & 0xff200c00) == 0x1e200800 && (w >> 12 & 15) is >= 4 and <= 7)
        {
            // FMAX, FMIN, FMAXNM, FMINNM: both orders, and'ed (max) or or'ed (min) for +0 and -0.
            bool max = (w >> 12 & 1) == 0;
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadS(X0, rn);
            LoadS(X1, rm);
            IfEitherNaN(dbl, false, X0, X1, slow);
            P(X2, X1, 0x6f);
            a.Sse(dbl ? 0xf2 : 0xf3, X2, X0, max ? (byte)0x5f : (byte)0x5d);
            a.Sse(dbl ? 0xf2 : 0xf3, X0, X1, max ? (byte)0x5f : (byte)0x5d);
            P(X0, X2, max ? (byte)0xdb : (byte)0xeb);
            StoreScalar(X0, rd, dbl);
            a.Bind(done);
            return true;
        }
        return false;
    }

    /// <summary>A scalar result to Vd: its 4 or 8 bytes, the rest zero.</summary>
    private void StoreScalar(int x, int rd, bool dbl)
    {
        var a = _a;
        a.MovqFromXmm(R.Rax, x);
        if (!dbl) a.Mov(R.Rax, R.Rax, false);
        a.Store(Vr(rd), R.Rax);
        a.StoreImm(Vr(rd, 8), 0);
    }

    /// <summary>SHA-NI (CPUID 7 EBX bit 29); CSLINUX_BBJIT_SHA=0 turns it off.</summary>
    private static readonly bool s_sha = HostHasSha() && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SHA") != "0";

    private static bool HostHasSha() =>
        System.Runtime.Intrinsics.X86.X86Base.IsSupported && (System.Runtime.Intrinsics.X86.X86Base.CpuId(7, 0).Ebx & 1 << 29) != 0;

    /// <summary>
    /// SHA256H, SHA256H2, SHA256SU0 and SHA256SU1 with SHA-NI. SU0 is sha256msg1; SU1 is
    /// sha256msg2 of Vd plus {Vn[1..3], Vm[0]} with Vm. H and H2 (four rounds on {a,b,c,d} and
    /// {e,f,g,h}, element 0 first) are two sha256rnds2 on the host's {A,B,E,F} and {C,D,G,H}
    /// (A in the top element), the wk words in xmm0.
    /// </summary>
    private bool Sha256(uint w, int rd, int rn, int rm)
    {
        if (!s_sha) return false;
        var a = _a;
        if ((w & 0xfffffc00) == 0x5e282800)
        {
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            P38(X0, X1, 0xcc); // sha256msg1
            StoreV(rd, X0);
            return true;
        }
        uint op = w & 0xffe0fc00;
        if (op == 0x5e006000)
        {
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            LoadV(X2, rm);
            P(X3, X2, 0x6f);
            PImm(X3, X1, 4, 0x3a, 0x0f); // palignr: {n1, n2, n3, m0}
            P(X0, X3, 0xfe); // paddd
            P38(X0, X2, 0xcd); // sha256msg2
            StoreV(rd, X0);
            return true;
        }
        if (op is not (0x5e004000 or 0x5e005000)) return false;
        bool h2 = op == 0x5e005000;
        Begin();
        LoadV(X1, h2 ? rn : rd); // {a, b, c, d}
        LoadV(X2, h2 ? rd : rn); // {e, f, g, h}
        LoadV(X0, rm);
        P(X3, X2, 0x6f);
        Ps(X3, X1, 0xc6); // shufps: {f, e, b, a}, ABEF
        a.Byte(0x11);
        P(X4, X2, 0x6f);
        Ps(X4, X1, 0xc6); // {h, g, d, c}, CDGH
        a.Byte(0xbb);
        P38(X4, X3, 0xcb); // sha256rnds2: X4 = ABEF after two rounds
        PImm(X0, X0, 0x0e, 0x70); // pshufd: wk2, wk3 down
        P38(X3, X4, 0xcb); // X3 = ABEF after four, X4 its CDGH
        Ps(X3, X4, 0xc6);
        a.Byte(h2 ? 0x11 : 0xbb); // {e, f, g, h} or {a, b, c, d}
        StoreV(rd, X3);
        return true;
    }

    /// <summary>An SSE instruction without a prefix in the 0F 38 map (the SHA ones).</summary>
    private void P38(int x, int y, byte op)
    {
        _a.Byte(0x0f);
        _a.Byte(0x38);
        _a.Byte(op);
        _a.Byte(0xc0 | x << 3 | y); // xmm0-xmm5: no REX
    }
}
