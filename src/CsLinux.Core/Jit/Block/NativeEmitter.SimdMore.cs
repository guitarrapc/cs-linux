namespace CsLinux.Jit.Block;

/// <summary>
/// More AdvSIMD as SSE: the dot products, pairwise widening adds, ABS, REV16/REV32, USHL/SSHL by
/// a register, and the vector floating point a .NET program's Vector128 and AdvSimd code paths
/// use (FeatherQR's QR encoder and decoder ran 19 million of these through SimdFp).
/// </summary>
/// <remarks>
/// Floating point keeps the rules of <see cref="ScalarFp"/>: only with FPCR's default modes (FZ
/// changes even a rounding or a minimum, by flushing a subnormal operand), and
/// any NaN (an operand or a result) goes to SimdFp from a cold path, before Vd is written.
/// FPSR's cumulative exception flags are the host's MXCSR's (the stubs of <see cref="NativeCode"/>
/// clear them and add them to FPSR), so an instruction here must raise exactly the flags Arm's
/// does: a 64-bit form computes its two halves alike (<see cref="LoadFp"/>), not what the upper
/// half holds, and what the host would flag otherwise is looked for first. One case differs: the
/// host tells underflow after rounding, Arm before, so that an inexact result rounded up to
/// the least normal number is an underflow only on Arm.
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

    /// <summary>To slow if FPCR flushes denormal operands to zero (FZ): what rounds nothing minds no other mode. rcx holds the V file's address.</summary>
    private void NoFlushToZero(int slow)
    {
        _a.Load(R.Rax, new Mem(R.Rcx, -20), 4);
        _a.TestImm(R.Rax, 1 << 24, false);
        _a.J(CC.NE, slow);
    }

    /// <summary>x = Vv, or for a 64-bit form its low half twice: the upper elements raise no other flags.</summary>
    private void LoadFp(int x, int v, bool q)
    {
        if (q) LoadV(x, v);
        else
        {
            LoadS(x, v);
            P(x, x, 0x6c); // punpcklqdq
        }
    }

    /// <summary>
    /// x = the scalar in Vv, for a check of all of its elements: a single in each, not what is
    /// above it in the register, whose signaling NaN the check would flag.
    /// </summary>
    private void LoadFpScalar(int x, int v, bool dbl)
    {
        LoadS(x, v);
        if (!dbl) PImm(x, x, 0, 0x70); // pshufd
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

    /// <summary>AES-NI and PCLMULQDQ (CPUID 1 ECX bits 25 and 1); CSLINUX_BBJIT_AES=0 turns them off.</summary>
    private static readonly bool s_aes = HostHasAes() && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_AES") != "0";

    private static bool HostHasAes() =>
        System.Runtime.Intrinsics.X86.X86Base.IsSupported && (System.Runtime.Intrinsics.X86.X86Base.CpuId(1, 0).Ecx & (1 << 25 | 1 << 1)) == (1 << 25 | 1 << 1);

    /// <summary>
    /// AESE, AESD, AESMC and AESIMC. Arm adds the round key first and mixes the columns apart, x64
    /// the other way round: AESE is aesenclast of Vd ^ Vn with a zero key (AESD: aesdeclast), and
    /// AESMC undoes the row shift and the substitution (aesdeclast) that aesenc then does again.
    /// </summary>
    private bool Aes(uint op, int rd, int rn)
    {
        if (!s_aes || op is < 4 or > 7) return false;
        Begin();
        LoadV(X0, rn);
        if (op == 7)
        {
            P(X0, X0, 0x38, 0xdb); // aesimc
            StoreV(rd, X0);
            return true;
        }
        P(X1, X1, 0xef);
        if (op == 6)
        {
            P(X0, X1, 0x38, 0xdf); // aesdeclast
            P(X0, X1, 0x38, 0xdc); // aesenc
        }
        else
        {
            LoadV(X2, rd);
            P(X0, X2, 0xef);
            P(X0, X1, 0x38, op == 4 ? (byte)0xdd : (byte)0xdf); // aesenclast, aesdeclast
        }
        StoreV(rd, X0);
        return true;
    }

    /// <summary>PMULL .1Q (and PMULL2): the 128-bit carry-less product of the low (high) halves, pclmulqdq.</summary>
    private bool PolyMulQuad(bool q, int rd, int rn, int rm)
    {
        if (!s_aes) return false;
        Begin();
        LoadV(X0, rn);
        LoadV(X1, rm);
        PImm(X0, X1, q ? 0x11 : 0x00, 0x3a, 0x44);
        StoreV(rd, X0);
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
            case (0x19, false, _) when s_fma: kind = 4; opcode = hi ? (byte)0xbc : (byte)0xb8; break; // FMLA, FMLS
            case (0x1e, false, _) or (0x18, false, _): kind = 1; opcode = hi ? (byte)0x5d : (byte)0x5f; max = !hi; break; // FMAX(NM), FMIN(NM)
            case (0x1c, false, false): kind = 2; opcode = 0; break; // FCMEQ: cmpeq
            case (0x1c, true, false): kind = 2; opcode = 2; swap = true; break; // FCMGE: m <= n
            case (0x1c, true, true): kind = 2; opcode = 1; swap = true; break; // FCMGT: m < n
            default: return false;
        }
        var (slow, done) = Cold(w);
        Begin();
        FpcrDefault(slow);
        LoadFp(X0, rn, q);
        LoadFp(X1, rm, q);
        switch (kind)
        {
            case 0:
                Pf(dbl, X0, X1, opcode);
                IfNaN(dbl, q, X0, slow);
                End(X0, rd, q);
                break;
            case 4:
                LoadFp(X2, rd, q);
                a.Fma(opcode, X2, X0, X1, dbl);
                IfNaN(dbl, q, X2, slow);
                End(X2, rd, q);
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
            (0x19, true, true) => 0, // FRINTI (FPCR's mode: the default, nearest)
            (0x19, true, false) => 4, // FRINTX: FRINTI that flags an inexact result
            _ => -1,
        };
        if (round >= 0)
        {
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow); // FZ flushes a subnormal operand first
            LoadFp(X1, rn, q);
            a.Sse(0x66, X0, X1, 0x3a, dbl ? (byte)0x09 : (byte)0x08); // roundps/pd
            a.Byte(round == 4 ? 0 : round | 8);
            IfNaN(dbl, q, X0, slow);
            End(X0, rd, q);
            a.Bind(done);
            return true;
        }
        if (op == 0x1f && u && hi)
        {
            // FSQRT: a NaN (of a negative operand too) to SimdFp.
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadFp(X1, rn, q);
            Pf(dbl, X0, X1, 0x51); // sqrtps/pd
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
            NoFlushToZero(slow);
            LoadFp(X1, rn, q);
            if (u)
            {
                // Negative, 2^31 and up or a NaN: SimdFp, before the host flags it as a signed one.
                Const(X2, 0x4effffff4effffff, 0x4effffff4effffff);
                P(X0, X1, 0x6f);
                P(X0, X2, 0x66); // pcmpgtd
                P(X0, X1, 0xeb);
                MoveMask(false, X0);
                a.TestImm(R.Rax, 0xf, false);
                a.J(CC.NE, slow);
            }
            a.Sse(0xf3, X0, X1, 0x5b); // cvttps2dq
            if (!u)
            {
                // 0x80000000: out of range or a NaN (or exactly -2^31; SimdFp gives the same).
                Const(X2, 0x8000000080000000, 0x8000000080000000);
                P(X2, X0, 0x76); // pcmpeqd
                MoveMask(false, X2);
                a.TestImm(R.Rax, q ? 0xf : 3, false);
                a.J(CC.NE, slow);
            }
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
            LoadFp(X1, rn, q);
            Ps(X0, X1, 0x5b); // cvtdq2ps
            End(X0, rd, q);
            a.Bind(done);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Scalar FRINTN, FRINTM, FRINTP, FRINTZ, FRINTI, FRINTX (roundss/sd), FCVT between single and double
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
            if (mode == 4) return false; // FRINTA (ties away)
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadS(X1, rn);
            P(X0, X0, 0xef);
            a.Sse(0x66, X0, X1, 0x3a, dbl ? (byte)0x0b : (byte)0x0a); // roundsd/ss
            a.Byte(mode switch { 1 => 10, 2 => 9, 3 => 11, 6 => 0, _ => 8 }); // FRINTX (6) flags an inexact result
            IfNaN(dbl, false, X0, slow);
            StoreScalar(X0, rd, dbl);
            a.Bind(done);
            return true;
        }
        if ((w & 0xff3ffc00) == 0x1e21c000)
        {
            // FSQRT
            var (slow, done) = Cold(w);
            Begin();
            FpcrDefault(slow);
            LoadS(X1, rn);
            P(X0, X0, 0xef);
            a.Sse(dbl ? 0xf2 : 0xf3, X0, X1, 0x51); // sqrtsd/ss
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
            LoadFpScalar(X0, rn, dbl);
            LoadFpScalar(X1, rm, dbl);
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

    /// <summary>FMA3 (CPUID 1 ECX bit 12); CSLINUX_BBJIT_FMA=0 turns it off.</summary>
    private static readonly bool s_fma = System.Runtime.Intrinsics.X86.Fma.IsSupported && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_FMA") != "0";

    /// <summary>FMADD, FMSUB, FNMADD and FNMSUB with FMA3: a NaN result to SimdFp.</summary>
    private bool MulAddFp(uint w, int rd, int rn, int rm)
    {
        uint type = w >> 22 & 3;
        if (type > 1 || !s_fma) return false;
        bool dbl = type == 1;
        var (slow, done) = Cold(w);
        Begin();
        FpcrDefault(slow);
        LoadFpScalar(X0, (int)(w >> 10 & 31), dbl);
        LoadS(X1, rn);
        LoadS(X2, rm);
        // Va + Vn * Vm, Va - Vn * Vm, -Va - Vn * Vm, -Va + Vn * Vm.
        int op = ((w >> 21 & 1) != 0, (w >> 15 & 1) != 0) switch { (false, false) => 0xb9, (false, true) => 0xbd, (true, false) => 0xbf, _ => 0xbb };
        _a.Fma(op, X0, X1, X2, dbl);
        IfNaN(dbl, false, X0, slow);
        StoreScalar(X0, rd, dbl);
        _a.Bind(done);
        return true;
    }

    /// <summary>FMUL, FMLA and FMLS by element, vector and scalar (<see cref="SimdFp"/> has FMULX).</summary>
    private bool FpByElement(uint w, bool u, bool q, int rd, int rn)
    {
        uint op = w >> 12 & 15;
        bool scalar = (w & 0x10000000) != 0, dbl = (w >> 22 & 1) != 0;
        if (u || op is not (1 or 5 or 9) || op != 9 && !s_fma) return false;
        bool h = (w >> 11 & 1) != 0, l = (w >> 21 & 1) != 0;
        if (dbl && (l || !q)) return false;
        int rm = (int)(w >> 16 & 31), index = dbl ? (h ? 1 : 0) : (h ? 2 : 0) + (l ? 1 : 0);
        var a = _a;
        var (slow, done) = Cold(w);
        Begin();
        FpcrDefault(slow);
        LoadV(X1, rm);
        PImm(X1, X1, dbl ? (h ? 0xee : 0x44) : index * 0x55, 0x70); // pshufd: the element to all
        if (scalar)
        {
            LoadFpScalar(X0, rn, dbl);
            if (op == 9) a.Sse(dbl ? 0xf2 : 0xf3, X0, X1, 0x59);
            else
            {
                P(X2, X0, 0x6f);
                LoadFpScalar(X0, rd, dbl);
                a.Fma(op == 1 ? 0xb9 : 0xbd, X0, X2, X1, dbl);
            }
            IfNaN(dbl, false, X0, slow);
            StoreScalar(X0, rd, dbl);
        }
        else
        {
            LoadFp(X0, rn, q);
            if (op == 9) Pf(dbl, X0, X1, 0x59);
            else
            {
                P(X2, X0, 0x6f);
                LoadFp(X0, rd, q);
                a.Fma(op == 1 ? 0xb8 : 0xbc, X0, X2, X1, dbl);
            }
            IfNaN(dbl, q, X0, slow);
            End(X0, rd, q);
        }
        a.Bind(done);
        return true;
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
        var a = _a;
        if ((w & 0xfffffc00) == 0x5e282800)
        {
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            if (s_sha) P38(X0, X1, 0xcc); // sha256msg1
            else
            {
                PImm(X1, X0, 4, 0x3a, 0x0f); // palignr: {d1, d2, d3, n0}
                AddSigma(X0, X1, 7, 18, 3);
            }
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
            if (s_sha) P38(X0, X2, 0xcd); // sha256msg2
            else
            {
                // Elements 0 and 1 take the sigma of m2 and m3, 2 and 3 that of those two results.
                PImm(3, X2, 8, 0x73);
                AddSigma(X0, X2, 17, 19, 10);
                P(X2, X0, 0x6f);
                PImm(7, X2, 8, 0x73);
                AddSigma(X0, X2, 17, 19, 10);
            }
            StoreV(rd, X0);
            return true;
        }
        if (!s_sha) return false;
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

    /// <summary>
    /// x += ror(y, r1) ^ ror(y, r2) ^ (y >> shift) in each 32-bit element (64-bit if quad), which
    /// is 0 for an element of zero. xmm3-xmm5 are clobbered.
    /// </summary>
    private void AddSigma(int x, int y, int r1, int r2, int shift, bool quad = false)
    {
        byte op = quad ? (byte)0x73 : (byte)0x72;
        int bits = quad ? 64 : 32;
        P(X3, y, 0x6f);
        PImm(2, X3, shift, op);
        foreach (int n in (ReadOnlySpan<int>)[r1, r2])
        {
            P(X4, y, 0x6f);
            P(X5, y, 0x6f);
            PImm(2, X4, n, op);
            PImm(6, X5, bits - n, op);
            P(X3, X4, 0xef);
            P(X3, X5, 0xef);
        }
        P(x, X3, quad ? (byte)0xd4 : (byte)0xfe);
    }

    /// <summary>x's 32-bit elements (64-bit if quad) rotated left by n; tmp is clobbered.</summary>
    private void RotateLeft(int x, int tmp, int n, bool quad = false)
    {
        byte op = quad ? (byte)0x73 : (byte)0x72;
        P(tmp, x, 0x6f);
        PImm(6, x, n, op);
        PImm(2, tmp, (quad ? 64 : 32) - n, op);
        P(x, tmp, 0xeb);
    }

    /// <summary>
    /// SHA1H, SHA1SU0 and SHA1SU1 as SSE; SHA1C, SHA1P and SHA1M with SHA-NI's sha1rnds4, which has
    /// the elements in the other order, takes e in the first word and adds the round constant itself
    /// (the guest's words have it already).
    /// </summary>
    private bool Sha1(uint w, int rd, int rn, int rm)
    {
        if ((w & 0xfffffc00) == 0x5e280800)
        {
            // SHA1H: rol(Sn, 30).
            Begin();
            _a.Load(R.Rax, Vr(rn), 4);
            _a.Rorx(R.Rax, R.Rax, 2, false);
            _a.Store(Vr(rd), R.Rax);
            _a.StoreImm(Vr(rd, 8), 0);
            return true;
        }
        if ((w & 0xfffffc00) == 0x5e281800)
        {
            // SHA1SU1: t = Vd ^ (Vn >> 32); rol(t, 1), and rol(t[0], 2) into the last element.
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            PImm(3, X1, 4, 0x73);
            P(X0, X1, 0xef);
            P(X1, X0, 0x6f);
            PImm(7, X1, 12, 0x73);
            RotateLeft(X0, X2, 1);
            RotateLeft(X1, X2, 2);
            P(X0, X1, 0xef);
            StoreV(rd, X0);
            return true;
        }
        uint op = w & 0xffe0fc00;
        if (op == 0x5e003000)
        {
            // SHA1SU0: {d2, d3, n0, n1} ^ Vd ^ Vm.
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            LoadV(X2, rm);
            PImm(X1, X0, 8, 0x3a, 0x0f); // palignr
            P(X0, X1, 0xef);
            P(X0, X2, 0xef);
            StoreV(rd, X0);
            return true;
        }
        if (!s_sha || op is not (0x5e000000 or 0x5e001000 or 0x5e002000)) return false;
        int f = (int)(w >> 12 & 3);
        uint k = f switch { 0 => 0x5a827999, 1 => 0x6ed9eba1, _ => 0x8f1bbcdc };
        Begin();
        Const(X2, (ulong)k << 32 | k, (ulong)k << 32 | k);
        LoadV(X1, rm);
        P(X1, X2, 0xfa); // psubd
        LoadV(X2, rn);
        PImm(7, X2, 12, 0x73); // e alone, in the last element
        PImm(X1, X1, 0x1b, 0x70); // pshufd: the first word last
        P(X1, X2, 0xfe);
        LoadV(X0, rd);
        PImm(X0, X0, 0x1b, 0x70);
        var a = _a; // sha1rnds4 X0, X1, f
        a.Byte(0x0f);
        a.Byte(0x3a);
        a.Byte(0xcc);
        a.Byte(0xc0 | X0 << 3 | X1);
        a.Byte((byte)f);
        PImm(X0, X0, 0x1b, 0x70);
        StoreV(rd, X0);
        return true;
    }

    /// <summary>SHA512SU0, SHA512SU1 and RAX1 as SSE, SHA512H and SHA512H2 in general registers (rorx).</summary>
    private bool Sha512(uint w, int rd, int rn, int rm)
    {
        var a = _a;
        if ((w & 0xfffffc00) == 0xcec08000)
        {
            // SHA512SU0: Vd + sigma({d1, n0}).
            Begin();
            LoadV(X0, rd);
            LoadV(X1, rn);
            PImm(X1, X0, 8, 0x3a, 0x0f);
            AddSigma(X0, X1, 1, 8, 7, true);
            StoreV(rd, X0);
            return true;
        }
        switch (w >> 10 & 3)
        {
            case 2:
                // SHA512SU1: Vd + Vm + sigma(Vn).
                Begin();
                LoadV(X0, rd);
                LoadV(X1, rn);
                LoadV(X2, rm);
                P(X0, X2, 0xd4); // paddq
                AddSigma(X0, X1, 19, 61, 6, true);
                StoreV(rd, X0);
                return true;
            case 3:
                // RAX1: Vn ^ rol(Vm, 1).
                Begin();
                LoadV(X0, rm);
                LoadV(X1, rn);
                RotateLeft(X0, X2, 1, true);
                P(X0, X1, 0xef);
                StoreV(rd, X0);
                return true;
        }
        bool h2 = (w >> 10 & 3) == 1;
        Begin();
        // Two rounds' half each: the high doubleword's sum first, which the low one's then uses.
        if (!h2)
        {
            // SHA512H: hi = d1 + Ch(m1, n0, n1) + S1(m1); t = hi + m0; lo = d0 + Ch(t, m1, n0) + S1(t).
            a.Load(R.Rdx, Vr(rm, 8));
            BigSigma(R.R11, R.Rdx, R.Rax, 14, 18, 41);
            a.Load(R.Rax, Vr(rn, 8));
            a.Alu(X64.Xor, R.Rax, Vr(rn));
            a.Alu(X64.And, R.Rax, R.Rdx);
            a.Alu(X64.Xor, R.Rax, Vr(rn, 8));
            a.Alu(X64.Add, R.R11, R.Rax);
            a.Alu(X64.Add, R.R11, Vr(rd, 8));
            a.MovqToXmm(X1, R.R11);
            a.Alu(X64.Add, R.R11, Vr(rm));
            a.Load(R.Rax, Vr(rn));
            a.Alu(X64.Xor, R.Rdx, R.Rax);
            a.Alu(X64.And, R.Rdx, R.R11);
            a.Alu(X64.Xor, R.Rdx, R.Rax);
            a.Alu(X64.Add, R.Rdx, Vr(rd));
            BigSigma(R.Rcx, R.R11, R.Rax, 14, 18, 41);
            a.Alu(X64.Add, R.Rdx, R.Rcx);
        }
        else
        {
            // SHA512H2: hi = d1 + Maj(n0, m1, m0) + S0(m0); lo = d0 + Maj(hi, m0, m1) + S0(hi).
            a.Load(R.Rdx, Vr(rm));
            BigSigma(R.R11, R.Rdx, R.Rax, 28, 34, 39);
            a.Alu(X64.Add, R.R11, Vr(rd, 8));
            a.Load(R.Rax, Vr(rm, 8));
            a.Alu(X64.Xor, R.Rax, R.Rdx);
            a.Alu(X64.And, R.Rax, Vr(rn)); // Maj(a, b, c) = (b ^ c) & a ^ b & c
            a.Alu(X64.And, R.Rdx, Vr(rm, 8));
            a.Alu(X64.Xor, R.Rax, R.Rdx);
            a.Alu(X64.Add, R.R11, R.Rax);
            a.MovqToXmm(X1, R.R11);
            a.Load(R.Rax, Vr(rm, 8));
            a.Alu(X64.Xor, R.Rax, Vr(rm));
            a.Alu(X64.And, R.Rax, R.R11);
            a.Alu(X64.Xor, R.Rdx, R.Rax);
            a.Alu(X64.Add, R.Rdx, Vr(rd));
            BigSigma(R.Rcx, R.R11, R.Rax, 28, 34, 39);
            a.Alu(X64.Add, R.Rdx, R.Rcx);
        }
        a.MovqToXmm(X0, R.Rdx);
        P(X0, X1, 0x6c); // punpcklqdq
        Begin();
        StoreV(rd, X0);
        return true;
    }

    /// <summary>dst = ror(src, r1) ^ ror(src, r2) ^ ror(src, r3), 64 bits; tmp is clobbered.</summary>
    private void BigSigma(R dst, R src, R tmp, int r1, int r2, int r3)
    {
        var a = _a;
        a.Rorx(dst, src, r1);
        a.Rorx(tmp, src, r2);
        a.Alu(X64.Xor, dst, tmp);
        a.Rorx(tmp, src, r3);
        a.Alu(X64.Xor, dst, tmp);
    }

    /// <summary>
    /// CRC32B/H/W/X and CRC32CB/CH/CW/CX with two carry-less products: with v the data xor the
    /// accumulator (at the top of 64 bits) and p the 33-bit bit-reversed polynomial, t = v / p
    /// modulo x^64 makes v ^ t * p zero in its low 64 bits, and what is above them is the CRC.
    /// </summary>
    private bool Crc(uint w, int rd, int rn, int rm)
    {
        if (!s_aes) return false;
        var a = _a;
        int bits = 8 << (int)(w >> 10 & 3);
        bool c = (w >> 12 & 1) != 0;
        Ld(R.Rax, rn, false, false); // the accumulator, zero-extended
        Ld(R.Rcx, rm, false, bits == 64);
        a.Mov(R.Rdx, R.Rax, false);
        a.Alu(X64.Xor, R.Rax, R.Rcx);
        if (bits < 64) a.Shift(X64.Shl, R.Rax, 64 - bits);
        a.MovqToXmm(X0, R.Rax);
        Const(X1, c ? 0x4869ec38dea713f1 : 0xb4e5b025f7011641, c ? 0x105ec76f1UL : 0x1db710641UL);
        PImm(X0, X1, 0x00, 0x3a, 0x44); // pclmulqdq: t in the low half
        PImm(X0, X1, 0x10, 0x3a, 0x44);
        PImm(X0, X0, 0x0e, 0x70); // pshufd: the high half down
        a.MovqFromXmm(R.Rax, X0);
        if (bits < 32)
        {
            a.Shift(X64.Shr, R.Rdx, bits, false);
            a.Alu(X64.Xor, R.Rax, R.Rdx, false);
        }
        St(rd, R.Rax);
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
