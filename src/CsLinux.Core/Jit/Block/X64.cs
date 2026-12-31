using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace CsLinux.Jit.Block;

/// <summary>x64 general registers, by their encoding.</summary>
internal enum R : byte { Rax, Rcx, Rdx, Rbx, Rsp, Rbp, Rsi, Rdi, R8, R9, R10, R11, R12, R13, R14, R15 }

/// <summary>x64 condition codes (the low nibble of Jcc, SETcc and CMOVcc).</summary>
internal enum CC : byte { O, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G }

/// <summary>A memory operand: [base + index * scale + disp].</summary>
internal readonly record struct Mem(R Base, int Disp = 0, R Index = R.Rsp, int Scale = 1)
{
    /// <summary>Whether it has an index (rsp cannot be one).</summary>
    public bool Indexed => Index != R.Rsp;
}

/// <summary>
/// A small x64 assembler: the instructions <see cref="NativeEmitter"/> uses, into a byte buffer,
/// with labels for forward and backward jumps (always rel32).
/// </summary>
internal sealed class X64
{
    // ALU group opcodes (the /digit of 0x81 and 0x83, and opcode / 8 of the register forms).
    public const int Add = 0, Or = 1, Adc = 2, Sbb = 3, And = 4, Sub = 5, Xor = 6, Cmp = 7;
    // Shift group /digit.
    public const int Rol = 0, Ror = 1, Shl = 4, Shr = 5, Sar = 7;

    private byte[] _buf = new byte[4096];
    private readonly List<int> _labels = [];
    private readonly List<(int At, int Label)> _fixups = [];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Code => _buf.AsSpan(0, Length);

    // Translation writes every byte through these (1.4% of the SDK workload's time when Byte was a
    // call): they inline, the buffer grows out of line.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Byte(int b)
    {
        int at = Length;
        byte[] buf = _buf;
        if ((uint)at >= (uint)buf.Length) buf = Grow(1);
        buf[at] = (byte)b;
        Length = at + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[] Grow(int n)
    {
        int size = _buf.Length * 2;
        while (size < Length + n) size *= 2;
        Array.Resize(ref _buf, size);
        return _buf;
    }

    /// <summary>Empties the buffer for new code (its memory kept).</summary>
    public void Reset()
    {
        Length = 0;
        Split = -1;
        _stEnd = _bound = -1;
        _labels.Clear();
        _fixups.Clear();
        _abs.Clear();
        _startLeas.Clear();
    }

    /// <summary>
    /// Where the code's cold part starts (-1: none), which <see cref="CopyTo(byte*, byte*, byte*, byte*)"/>
    /// puts elsewhere, away from the hot parts of other code.
    /// </summary>
    public int Split { get; private set; } = -1;

    /// <summary>What follows is cold.</summary>
    public void MarkCold() => Split = Length;

    /// <summary>The rel32 offsets of <see cref="LeaStart"/>s.</summary>
    private readonly List<int> _startLeas = [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void I32(int v)
    {
        int at = Length;
        byte[] buf = _buf;
        if ((uint)at > (uint)(buf.Length - 4)) buf = Grow(4);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(at, 4), v);
        Length = at + 4;
    }

    private void I64(ulong v)
    {
        I32((int)v);
        I32((int)(v >> 32));
    }

    // ---- labels ------------------------------------------------------------------

    public int NewLabel()
    {
        _labels.Add(-1);
        return _labels.Count - 1;
    }

    public void Bind(int label)
    {
        _labels[label] = Length;
        _bound = Length;
    }

    // The last store of a guest register to the register file: a load of it right after (no
    // label in between) becomes a register move.
    private int _stEnd = -1, _bound = -1;
    private Mem _stMem;
    private R _stSrc;

    public bool Bound(int label) => _labels[label] >= 0;

    /// <summary>dst = the address the code starts at (lea dst, [rip - here]).</summary>
    public void LeaStart(R dst)
    {
        int r = (int)dst;
        Byte(0x48 | (r >= 8 ? 4 : 0));
        Byte(0x8d);
        Byte(0x05 | (r & 7) << 3);
        _startLeas.Add(Length);
        I32(-(Length + 4));
    }

    /// <summary>Where a bound label is, from the start of the code.</summary>
    public int Offset(int label) => _labels[label];

    /// <summary>Patches the jumps to their labels; every label used must be bound.</summary>
    public void Resolve()
    {
        foreach (var (at, label) in _fixups)
        {
            int target = _labels[label];
            if (target < 0) throw new InvalidOperationException("x64: unbound label");
            int rel = target - (at + 4);
            _buf[at] = (byte)rel;
            _buf[at + 1] = (byte)(rel >> 8);
            _buf[at + 2] = (byte)(rel >> 16);
            _buf[at + 3] = (byte)(rel >> 24);
        }
    }

    private void Rel(int label)
    {
        _fixups.Add((Length, label));
        I32(0);
    }

    public void Jmp(int label)
    {
        Byte(0xe9);
        Rel(label);
    }

    public void J(CC cc, int label)
    {
        Byte(0x0f);
        Byte(0x80 + (int)cc);
        Rel(label);
    }

    // ---- encoding ------------------------------------------------------------------

    /// <summary>REX for a register reg and a register-direct r/m; byteRegs: 8-bit operands (spl..dil need a REX).</summary>
    private void RexRR(bool w, int reg, int rm, bool byteRegs = false)
    {
        int rex = (w ? 8 : 0) | (reg >= 8 ? 4 : 0) | (rm >= 8 ? 1 : 0);
        if (rex != 0 || byteRegs && (reg is >= 4 and < 8 || rm is >= 4 and < 8)) Byte(0x40 | rex);
    }

    private void RexRM(bool w, int reg, Mem m, bool byteReg = false)
    {
        int rex = (w ? 8 : 0) | (reg >= 8 ? 4 : 0) | ((int)m.Index >= 8 ? 2 : 0) | ((int)m.Base >= 8 ? 1 : 0);
        if (rex != 0 || byteReg && reg is >= 4 and < 8) Byte(0x40 | rex);
    }

    private void ModRR(int reg, int rm) => Byte(0xc0 | (reg & 7) << 3 | (rm & 7));

    private void ModRM(int reg, Mem m)
    {
        int b = (int)m.Base & 7;
        // r15 (the state) points StateLayout.Bias bytes into the state: displacements are given
        // from the state's start.
        int disp = m.Base == R.R15 ? m.Disp - StateLayout.Bias : m.Disp;
        int mod = disp == 0 && b != 5 ? 0 : disp is >= -128 and <= 127 ? 1 : 2;
        if (m.Indexed || b == 4)
        {
            Byte(mod << 6 | (reg & 7) << 3 | 4);
            int ss = m.Scale switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new ArgumentException("scale") };
            Byte(ss << 6 | ((int)m.Index & 7) << 3 | b);
        }
        else
        {
            Byte(mod << 6 | (reg & 7) << 3 | b);
        }
        if (mod == 1) Byte(disp);
        else if (mod == 2) I32(disp);
    }

    /// <summary>op reg, r/m (or r/m, reg by the opcode) with register operands.</summary>
    private void RR(bool w, int opcode, R reg, R rm, bool byteRegs = false, bool twoByte = false)
    {
        RexRR(w, (int)reg, (int)rm, byteRegs);
        if (twoByte) Byte(0x0f);
        Byte(opcode);
        ModRR((int)reg, (int)rm);
    }

    private void RM(bool w, int opcode, int reg, Mem m, bool byteReg = false, bool twoByte = false)
    {
        RexRM(w, reg, m, byteReg);
        if (twoByte) Byte(0x0f);
        Byte(opcode);
        ModRM(reg, m);
    }

    /// <summary>An SSE instruction xmm(reg), m (a mandatory prefix, 0x66 or 0xf3; then 0f and the opcode bytes).</summary>
    public void Sse(int prefix, int reg, Mem m, params ReadOnlySpan<byte> opcode)
    {
        Byte(prefix);
        RexRM(false, reg, m);
        Byte(0x0f);
        foreach (byte b in opcode) Byte(b);
        ModRM(reg, m);
    }

    /// <summary>movq xmm(x), r64.</summary>
    public void MovqToXmm(int x, R r)
    {
        Byte(0x66);
        RexRR(true, x, (int)r);
        Byte(0x0f);
        Byte(0x6e);
        ModRR(x, (int)r);
    }

    /// <summary>movq r64, xmm(x).</summary>
    public void MovqFromXmm(R r, int x)
    {
        Byte(0x66);
        RexRR(true, x, (int)r);
        Byte(0x0f);
        Byte(0x7e);
        ModRR(x, (int)r);
    }

    /// <summary>
    /// An SSE instruction between registers where one is a general register (cvtsi2sd xmm, r;
    /// cvttsd2si r, xmm): prefix, REX.W if wide, 0F op, ModRM reg, rm.
    /// </summary>
    public void SseWide(int prefix, int reg, int rm, bool wide, byte opcode)
    {
        if (prefix != 0) Byte(prefix);
        RexRR(wide, reg, rm);
        Byte(0x0f);
        Byte(opcode);
        ModRR(reg, rm);
    }

    /// <summary>An SSE instruction xmm(reg), xmm(rm).</summary>
    public void Sse(int prefix, int reg, int rm, params ReadOnlySpan<byte> opcode)
    {
        Byte(prefix);
        RexRR(false, reg, rm, false);
        Byte(0x0f);
        foreach (byte b in opcode) Byte(b);
        ModRR(reg, rm);
    }

    // ---- moves ---------------------------------------------------------------------

    /// <summary>mov dst, src (64 or 32 bits; the 32-bit form zero-extends).</summary>
    public void Mov(R dst, R src, bool w = true)
    {
        if (dst == src && w) return;
        RR(w, 0x89, src, dst);
    }

    /// <summary>A load of size bytes (1, 2, 4, 8), zero-extended, or sign-extended to 64 bits if signed.</summary>
    public void Load(R dst, Mem m, int size = 8, bool signed = false)
    {
        if (Length == _stEnd && _bound != Length && Split != Length && m == _stMem && (size == 8 || size == 4 && !signed))
        {
            if (size == 8) Mov(dst, _stSrc);
            else RR(false, 0x89, _stSrc, dst);
            return;
        }
        switch (size)
        {
            case 8: RM(true, 0x8b, (int)dst, m); break;
            case 4 when signed: RM(true, 0x63, (int)dst, m); break;
            case 4: RM(false, 0x8b, (int)dst, m); break;
            case 2: RM(signed, signed ? 0xbf : 0xb7, (int)dst, m, twoByte: true); break;
            default: RM(signed, signed ? 0xbe : 0xb6, (int)dst, m, twoByte: true); break;
        }
    }

    /// <summary>A store of the low size bytes of src.</summary>
    public void Store(Mem m, R src, int size = 8)
    {
        switch (size)
        {
            case 8:
                RM(true, 0x89, (int)src, m);
                if (m.Base == R.R15 && !m.Indexed && m.Disp >= StateLayout.X && m.Disp < StateLayout.X + 8 * 32)
                    (_stEnd, _stMem, _stSrc) = (Length, m, src);
                break;
            case 4: RM(false, 0x89, (int)src, m); break;
            case 2: Byte(0x66); RM(false, 0x89, (int)src, m); break;
            default: RM(false, 0x88, (int)src, m, byteReg: true); break;
        }
    }

    /// <summary>A store of an immediate (sign-extended to 64 bits for size 8).</summary>
    public void StoreImm(Mem m, int imm, int size = 8)
    {
        switch (size)
        {
            case 8: RM(true, 0xc7, 0, m); I32(imm); break;
            case 4: RM(false, 0xc7, 0, m); I32(imm); break;
            case 2: Byte(0x66); RM(false, 0xc7, 0, m); Byte(imm); Byte(imm >> 8); break;
            default: RM(false, 0xc6, 0, m); Byte(imm); break;
        }
    }

    /// <summary>mov dst, imm64 in its 10-byte form, whatever the value (an immediate patched later).</summary>
    public void MovAbs(R dst, ulong imm)
    {
        RexRR(true, 0, (int)dst);
        Byte(0xb8 + ((int)dst & 7));
        I32((int)imm);
        I32((int)(imm >> 32));
    }

    /// <summary>mov dst, imm (the shortest form).</summary>
    public void MovImm(R dst, ulong imm)
    {
        if (imm <= uint.MaxValue)
        {
            if (imm == 0)
            {
                RR(false, 0x31, dst, dst); // xor r32, r32
                return;
            }
            RexRR(false, 0, (int)dst);
            Byte(0xb8 + ((int)dst & 7));
            I32((int)imm);
        }
        else if ((long)imm >= int.MinValue && (long)imm < 0)
        {
            RexRR(true, 0, (int)dst);
            Byte(0xc7);
            ModRR(0, (int)dst);
            I32((int)imm);
        }
        else
        {
            RexRR(true, 0, (int)dst);
            Byte(0xb8 + ((int)dst & 7));
            I64(imm);
        }
    }

    /// <summary>The bytes <see cref="MovImm"/> takes for a register below r8.</summary>
    public static int MovImmLength(ulong imm) =>
        imm == 0 ? 2 : imm <= uint.MaxValue ? 5 : (long)imm >= int.MinValue && (long)imm < 0 ? 7 : 10;

    /// <summary>mov dst, imm without touching the flags (no xor for 0).</summary>
    public void MovImmKeepFlags(R dst, ulong imm)
    {
        if (imm == 0)
        {
            RexRR(false, 0, (int)dst);
            Byte(0xb8 + ((int)dst & 7));
            I32(0);
            return;
        }
        MovImm(dst, imm);
    }

    public void Lea(R dst, Mem m, bool w = true) => RM(w, 0x8d, (int)dst, m);

    public void Movzx8(R dst, R src) => RR(false, 0xb6, dst, src, byteRegs: true, twoByte: true);
    public void Movzx16(R dst, R src) => RR(false, 0xb7, dst, src, twoByte: true);
    public void Movsx8(R dst, R src, bool w) => RR(w, 0xbe, dst, src, byteRegs: true, twoByte: true);
    public void Movsx16(R dst, R src, bool w) => RR(w, 0xbf, dst, src, twoByte: true);
    public void Movsxd(R dst, R src) => RR(true, 0x63, dst, src);

    // ---- arithmetic -----------------------------------------------------------------

    /// <summary>op dst, src for the ALU group (Add .. Cmp).</summary>
    public void Alu(int op, R dst, R src, bool w = true) => RR(w, 8 * op + 1, src, dst);

    public void Alu(int op, R dst, Mem src, bool w = true) => RM(w, 8 * op + 3, (int)dst, src);

    public void Alu(int op, Mem dst, R src, bool w = true) => RM(w, 8 * op + 1, (int)src, dst);

    /// <summary>op dst, imm (imm sign-extended from 32 bits).</summary>
    public void AluImm(int op, R dst, int imm, bool w = true)
    {
        RexRR(w, 0, (int)dst);
        if (imm is >= -128 and <= 127)
        {
            Byte(0x83);
            ModRR(op, (int)dst);
            Byte(imm);
        }
        else
        {
            Byte(0x81);
            ModRR(op, (int)dst);
            I32(imm);
        }
    }

    public void AluImm(int op, Mem dst, int imm, bool w = true)
    {
        if (imm is >= -128 and <= 127)
        {
            RM(w, 0x83, op, dst);
            Byte(imm);
        }
        else
        {
            RM(w, 0x81, op, dst);
            I32(imm);
        }
    }

    public void Test(R a, R b, bool w = true) => RR(w, 0x85, b, a);

    public void TestImm(R a, int imm, bool w = true)
    {
        RexRR(w, 0, (int)a);
        Byte(0xf7);
        ModRR(0, (int)a);
        I32(imm);
    }

    public void TestImm(Mem m, int imm)
    {
        RM(false, 0xf7, 0, m);
        I32(imm);
    }

    public void Not(R r, bool w = true) => RR(w, 0xf7, (R)2, r);
    public void Neg(R r, bool w = true) => RR(w, 0xf7, (R)3, r);
    /// <summary>rdx:rax = rax * src, unsigned.</summary>
    public void Mul(R src, bool w = true) => RR(w, 0xf7, (R)4, src);
    /// <summary>rdx:rax = rax * src, signed.</summary>
    public void Imul1(R src, bool w = true) => RR(w, 0xf7, (R)5, src);
    public void Div(R src, bool w = true) => RR(w, 0xf7, (R)6, src);
    public void Idiv(R src, bool w = true) => RR(w, 0xf7, (R)7, src);
    public void Imul(R dst, R src, bool w = true) => RR(w, 0xaf, dst, src, twoByte: true);

    /// <summary>cqo (w) or cdq: sign-extends rax into rdx.</summary>
    public void Cqo(bool w = true)
    {
        if (w) Byte(0x48);
        Byte(0x99);
    }

    /// <summary>rorx dst, src, imm (BMI2: rotate right into another register, the flags kept).</summary>
    public void Rorx(R dst, R src, int imm, bool w = true)
    {
        int d = (int)dst, s = (int)src;
        // VEX.LZ.F2.0F3A.W1 F0 /r ib: the R, X and B bits inverted, map 0F3A; W, no vvvv, L0, pp F2.
        Byte(0xc4);
        Byte((d >= 8 ? 0 : 0x80) | 0x40 | (s >= 8 ? 0 : 0x20) | 0x03);
        Byte((w ? 0x80 : 0) | 0x78 | 0x03);
        Byte(0xf0);
        ModRR(d, s);
        Byte(imm);
    }

    /// <summary>
    /// The FMA3 form op (0xb8-0xbf: x = ±(y * z) ± x) of packed (even) or the low (odd) singles, or
    /// doubles if dbl: VEX.128.66.0F38.W0/W1 op /r.
    /// </summary>
    public void Fma(int op, int x, int y, int z, bool dbl)
    {
        Byte(0xc4);
        Byte((x >= 8 ? 0 : 0x80) | 0x40 | (z >= 8 ? 0 : 0x20) | 0x02);
        Byte((dbl ? 0x80 : 0) | (~y & 15) << 3 | 0x01);
        Byte(op);
        ModRR(x, z);
    }

    public void Shift(int op, R r, int imm, bool w = true)
    {
        RexRR(w, 0, (int)r);
        if (imm == 1)
        {
            Byte(0xd1);
            ModRR(op, (int)r);
        }
        else
        {
            Byte(0xc1);
            ModRR(op, (int)r);
            Byte(imm);
        }
    }

    /// <summary>A shift by cl.</summary>
    public void ShiftCl(int op, R r, bool w = true) => RR(w, 0xd3, (R)op, r);

    /// <summary>shrd dst, src, imm: dst = dst >> imm | src << (width - imm).</summary>
    public void Shrd(R dst, R src, int imm, bool w = true)
    {
        RR(w, 0xac, src, dst, twoByte: true);
        Byte(imm);
    }

    public void Bswap(R r, bool w = true)
    {
        RexRR(w, 0, (int)r);
        Byte(0x0f);
        Byte(0xc8 + ((int)r & 7));
    }

    public void Lzcnt(R dst, R src, bool w = true)
    {
        Byte(0xf3);
        RR(w, 0xbd, dst, src, twoByte: true);
    }

    /// <summary>bt dword [m], bit: CF = the bit.</summary>
    public void Bt(Mem m, int bit)
    {
        RM(false, 0xba, 4, m, twoByte: true);
        Byte(bit);
    }

    public void Cmc() => Byte(0xf5);

    /// <summary>mfence.</summary>
    public void Mfence()
    {
        Byte(0x0f);
        Byte(0xae);
        Byte(0xf0);
    }

    /// <summary>ldmxcsr / stmxcsr m32.</summary>
    public void Ldmxcsr(Mem m) => RM(false, 0xae, 2, m, twoByte: true);
    public void Stmxcsr(Mem m) => RM(false, 0xae, 3, m, twoByte: true);

    public void Cmov(CC cc, R dst, R src, bool w = true) => RR(w, 0x40 + (int)cc, dst, src, twoByte: true);

    /// <summary>setcc on the low byte of r (the rest of r is kept).</summary>
    public void Set(CC cc, R r) => RR(false, 0x90 + (int)cc, 0, r, byteRegs: true, twoByte: true);

    /// <summary>setcc on a byte of memory.</summary>
    public void SetMem(CC cc, Mem m) => RM(false, 0x90 + (int)cc, 0, m, twoByte: true);

    /// <summary>lock cmpxchg [m], src of size bytes: compares with rax (al, ax, eax).</summary>
    public void LockCmpxchg(Mem m, R src, int size)
    {
        Byte(0xf0);
        if (size == 2) Byte(0x66);
        RM(size == 8, size == 1 ? 0xb0 : 0xb1, (int)src, m, byteReg: size == 1, twoByte: true);
    }

    // ---- control -----------------------------------------------------------------------

    public void Push(R r)
    {
        if ((int)r >= 8) Byte(0x41);
        Byte(0x50 + ((int)r & 7));
    }

    public void Pop(R r)
    {
        if ((int)r >= 8) Byte(0x41);
        Byte(0x58 + ((int)r & 7));
    }

    public void Ret() => Byte(0xc3);

    public void JmpReg(R r) => RR(false, 0xff, (R)4, r);

    public void JmpMem(Mem m) => RM(false, 0xff, 4, m);

    public void CallReg(R r) => RR(false, 0xff, (R)2, r);

    /// <summary>One-byte no-ops until the rel32 of an instruction of opLength bytes before it, starting here, is 4-byte aligned.</summary>
    public void AlignRel32(int opLength)
    {
        while ((Length + opLength) % 4 != 0) Byte(0x90);
    }

    /// <summary>A call to label (rel32).</summary>
    public void Call(int label)
    {
        Byte(0xe8);
        Rel(label);
    }

    private readonly List<(int At, long Target)> _abs = [];

    /// <summary>The jumps and calls to absolute addresses: {offset of their rel32, target}.</summary>
    public ReadOnlySpan<(int At, long Target)> Absolutes => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_abs);

    /// <summary>A jump to an absolute address: rel32, fixed when the code is copied to where it runs.</summary>
    public void JmpTo(long target)
    {
        Byte(0xe9);
        AbsRel(target);
    }

    public void JTo(CC cc, long target)
    {
        Byte(0x0f);
        Byte(0x80 + (int)cc);
        AbsRel(target);
    }

    public void CallTo(long target)
    {
        Byte(0xe8);
        AbsRel(target);
    }

    private void AbsRel(long target)
    {
        _abs.Add((Length, target));
        I32(0);
    }

    /// <summary>
    /// Copies the code to dst, where it is written, for it to run at runAt (the same memory through
    /// another mapping), fixing jumps to absolute addresses.
    /// </summary>
    public unsafe void CopyTo(byte* dst, byte* runAt)
    {
        Resolve();
        Code.CopyTo(new Span<byte>(dst, Length));
        foreach (var (at, target) in _abs)
        {
            long rel = target - ((long)runAt + at + 4);
            if (rel is < int.MinValue or > int.MaxValue) throw new InvalidOperationException("x64: jump out of reach");
            *(int*)(dst + at) = (int)rel;
        }
    }

    /// <summary>
    /// Copies the code before <see cref="Split"/> to hot and the rest to cold (each written at its
    /// dst, run at its run), fixing the jumps between them and to absolute addresses and the
    /// LEAs of the start: the same code, in two places.
    /// </summary>
    public unsafe void CopyTo(byte* hotDst, byte* hotRun, byte* coldDst, byte* coldRun)
    {
        Resolve();
        int split = Split;
        Code[..split].CopyTo(new Span<byte>(hotDst, split));
        Code[split..].CopyTo(new Span<byte>(coldDst, Length - split));
        long Run(int offset) => offset < split ? (long)hotRun + offset : (long)coldRun + (offset - split);
        byte* Dst(int offset) => offset < split ? hotDst + offset : coldDst + (offset - split);
        void Put(int at, long target)
        {
            long rel = target - (Run(at) + 4);
            if (rel is < int.MinValue or > int.MaxValue) throw new InvalidOperationException("x64: jump out of reach");
            *(int*)Dst(at) = (int)rel;
        }
        foreach (var (at, label) in _fixups) Put(at, Run(_labels[label]));
        foreach (var (at, target) in _abs) Put(at, target);
        foreach (int at in _startLeas) Put(at, (long)hotRun);
    }

    /// <summary>Where offset runs, after <see cref="CopyTo(byte*, byte*, byte*, byte*)"/> to hotRun and coldRun.</summary>
    public long RunAt(int offset, long hotRun, long coldRun) => Split < 0 || offset < Split ? hotRun + offset : coldRun + (offset - Split);

    /// <summary>bt r, bit: CF = the bit.</summary>
    public void Bt(R r, int bit, bool w = true)
    {
        RR(w, 0xba, (R)4, r, twoByte: true);
        Byte(bit);
    }

    public static CC Not(CC cc) => (CC)((int)cc ^ 1);
}
