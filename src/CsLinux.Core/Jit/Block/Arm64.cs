namespace CsLinux.Jit.Block;

/// <summary>
/// A small AArch64 assembler for <see cref="Arm64Emitter"/>: instruction words, labels with
/// branches to them, and the few encodings the emitter writes itself (the guest's own instructions
/// are copied with their registers renamed).
/// </summary>
internal sealed class Arm64
{
    /// <summary>The zero register (or sp, as a field allows), as a register number.</summary>
    public const int Zr = 31;

    private uint[] _code = new uint[4096];
    private readonly List<int> _labels = [];
    /// <summary>Branches to labels: {word index, label, kind}.</summary>
    private readonly List<(int At, int Label, Fix Kind)> _fixes = [];

    private enum Fix : byte { Imm26, Imm19, Imm14 }

    /// <summary>The code's length in bytes.</summary>
    public int Length => 4 * Count;

    public int Count { get; private set; }

    /// <summary>The code's words (branches to labels fixed once <see cref="Resolve"/> has run).</summary>
    public ReadOnlySpan<uint> Words => new(_code, 0, Count);

    public void Reset()
    {
        Count = 0;
        Split = -1;
        EntryImm = -1;
        (HotRun, ColdRun) = (0, 0);
        _labels.Clear();
        _fixes.Clear();
    }

    /// <summary>The word the code's cold part starts at (-1: none), which <see cref="NativeCode.Add(Arm64, ulong)"/> may put apart.</summary>
    public int Split { get; private set; } = -1;

    /// <summary>What follows is cold.</summary>
    public void MarkCold() => Split = Count;

    /// <summary>The word of the <see cref="MovEntry"/> (-1: none).</summary>
    public int EntryImm { get; private set; } = -1;

    /// <summary>rd = the address the code starts at: four words NativeCode.Add fills in (0 until then).</summary>
    public void MovEntry(int rd)
    {
        EntryImm = Count;
        Emit(0xd2800000 | (uint)rd); // movz rd, #0
        for (int hw = 1; hw < 4; hw++) Emit(0xf2800000 | (uint)hw << 21 | (uint)rd); // movk rd, #0, lsl 16 * hw
    }

    /// <summary>rd = v in four words always (movz, movk, movk, movk), which can be written over later.</summary>
    public void MovFixed(int rd, ulong v)
    {
        Emit(0xd2800000 | ((uint)v & 0xffff) << 5 | (uint)rd);
        for (int hw = 1; hw < 4; hw++) Emit(0xf2800000 | (uint)hw << 21 | ((uint)(v >> (16 * hw)) & 0xffff) << 5 | (uint)rd);
    }

    /// <summary>Puts v in the <see cref="MovEntry"/>.</summary>
    public void SetEntry(ulong v)
    {
        if (EntryImm < 0) return;
        for (int hw = 0; hw < 4; hw++)
            _code[EntryImm + hw] = _code[EntryImm + hw] & ~(0xffffu << 5) | ((uint)(v >> (16 * hw)) & 0xffff) << 5;
    }

    /// <summary>Where the code's two parts went (NativeCode.Add): cold 0 if in one piece.</summary>
    public long HotRun { get; private set; }

    public long ColdRun { get; private set; }

    public void Placed(long hot, long cold) => (HotRun, ColdRun) = (hot, cold);

    /// <summary>Where word runs, once <see cref="Placed"/>.</summary>
    public long RunAt(int word) => ColdRun == 0 || Split < 0 || word < Split ? HotRun + 4L * word : ColdRun + 4L * (word - Split);

    public void Nop() => Emit(0xd503201f);

    public void Emit(uint w)
    {
        if (Count == _code.Length) Array.Resize(ref _code, 2 * _code.Length);
        _code[Count++] = w;
    }

    public int NewLabel()
    {
        _labels.Add(-1);
        return _labels.Count - 1;
    }

    public void Bind(int label) => _labels[label] = _lastBound = Count;

    private int _lastBound = -1;

    /// <summary>
    /// Whether nothing goes on past the code so far: its last word is an unconditional branch (b,
    /// br or ret) and no label is bound after it.
    /// </summary>
    public bool Closed => Count > 0 && _lastBound != Count && ((_code[Count - 1] & 0xfc000000) == 0x14000000 || (_code[Count - 1] & 0xfffffc1f) is 0xd61f0000 or 0xd65f0000);

    /// <summary>The word a bound label is at.</summary>
    public int Offset(int label) => _labels[label];

    /// <summary>Fixes the branches to labels; false if one is out of its reach (TBZ: 32 KiB).</summary>
    /// <summary>Fills in the branches for the code in one piece; false if one is out of reach.</summary>
    public bool Resolve() => Resolve(0, 0);

    /// <summary>
    /// Fills in the branches for the code before <see cref="Split"/> at hot and the rest at cold
    /// (byte addresses, or both 0 for one piece); false if one is out of reach.
    /// </summary>
    public bool Resolve(long hot, long cold)
    {
        int split = Split < 0 || hot == 0 && cold == 0 ? int.MaxValue : Split;
        long Run(int word) => word < split ? hot + 4L * word : cold + 4L * (word - split);
        foreach (var (at, label, kind) in _fixes)
        {
            int to = _labels[label];
            if (to < 0) throw new InvalidOperationException("arm64: unbound label");
            long d = (Run(to) - Run(at)) / 4;
            switch (kind)
            {
                case Fix.Imm26:
                    if (d is < -(1 << 25) or >= 1 << 25) return false;
                    _code[at] = _code[at] & ~0x3ffffffu | (uint)d & 0x3ffffff;
                    break;
                case Fix.Imm19:
                    if (d is < -(1 << 18) or >= 1 << 18) return false;
                    _code[at] = _code[at] & ~(0x7ffffu << 5) | ((uint)d & 0x7ffff) << 5;
                    break;
                default:
                    if (d is < -(1 << 13) or >= 1 << 13) return false;
                    _code[at] = _code[at] & ~(0x3fffu << 5) | ((uint)d & 0x3fff) << 5;
                    break;
            }
        }
        return true;
    }

    /// <summary>Copies the words from first (to the end, or count of them) to dst.</summary>
    public unsafe void CopyTo(byte* dst, int first, int count) => new ReadOnlySpan<uint>(_code, first, count).CopyTo(new Span<uint>(dst, count));

    public unsafe void CopyTo(byte* dst) => new ReadOnlySpan<uint>(_code, 0, Count).CopyTo(new Span<uint>(dst, Count));

    // ---- branches ------------------------------------------------------------------

    public void B(int label)
    {
        _fixes.Add((Count, label, Fix.Imm26));
        Emit(0x14000000);
    }

    /// <summary>B.cond (an A64 condition code).</summary>
    public void BCond(int cond, int label)
    {
        _fixes.Add((Count, label, Fix.Imm19));
        Emit(0x54000000 | (uint)cond);
    }

    public void Cbz(int rt, int label, bool x = true) => Cb(0x34000000, rt, label, x);

    public void Cbnz(int rt, int label, bool x = true) => Cb(0x35000000, rt, label, x);

    private void Cb(uint op, int rt, int label, bool x)
    {
        _fixes.Add((Count, label, Fix.Imm19));
        Emit(op | (x ? 1u << 31 : 0) | (uint)rt);
    }

    public void Tbz(int rt, int bit, int label) => Tb(0x36000000, rt, bit, label);

    public void Tbnz(int rt, int bit, int label) => Tb(0x37000000, rt, bit, label);

    private void Tb(uint op, int rt, int bit, int label)
    {
        _fixes.Add((Count, label, Fix.Imm14));
        Emit(op | (uint)(bit >> 5) << 31 | (uint)(bit & 31) << 19 | (uint)rt);
    }

    /// <summary>BL to a label (only in the guest call form, <see cref="Arm64Emitter"/>'s CallOut).</summary>
    public void Bl(int label)
    {
        _fixes.Add((Count, label, Fix.Imm26));
        Emit(0x94000000);
    }

    public void Br(int rn) => Emit(0xd61f0000 | (uint)rn << 5);

    public void Blr(int rn) => Emit(0xd63f0000 | (uint)rn << 5);

    public void Ret() => Emit(0xd65f03c0);

    // ---- moves and arithmetic ------------------------------------------------------

    /// <summary>rd = rm (64 bits, or 32 zero-extended).</summary>
    public void Mov(int rd, int rm, bool x = true)
    {
        if (rd == rm && x) return;
        Emit((x ? 0xaa0003e0u : 0x2a0003e0u) | (uint)rm << 16 | (uint)rd);
    }

    /// <summary>rd = a constant: MOVZ (or MOVN) and MOVK for its other halfwords.</summary>
    public void MovImm(int rd, ulong v)
    {
        int ones = 0, zeros = 0;
        for (int k = 0; k < 4; k++)
        {
            uint h = (uint)(v >> (16 * k)) & 0xffff;
            if (h == 0xffff) ones++;
            else if (h == 0) zeros++;
        }
        // MOVN where more halfwords are ones than zeros: the halfwords left are those of ~0.
        bool inverted = ones > zeros;
        uint skip = inverted ? 0xffffu : 0u;
        int first = 0;
        while (first < 3 && ((uint)(v >> (16 * first)) & 0xffff) == skip) first++;
        if (((uint)(v >> (16 * first)) & 0xffff) == skip) first = 0;
        uint h0 = (uint)(v >> (16 * first)) & 0xffff;
        Emit((inverted ? 0x92800000u : 0xd2800000u) | (uint)first << 21 | (inverted ? ~h0 & 0xffff : h0) << 5 | (uint)rd);
        for (int k = first + 1; k < 4; k++)
        {
            uint h = (uint)(v >> (16 * k)) & 0xffff;
            if (h != skip) Emit(0xf2800000 | (uint)k << 21 | h << 5 | (uint)rd);
        }
    }

    /// <summary>ADD (immediate, 0-4095, or a multiple of 4096 up to 0xfff000); rd and rn may be sp (31).</summary>
    public void AddImm(int rd, int rn, int imm, bool x = true) => AddSubImm(false, rd, rn, imm, x);

    public void SubImm(int rd, int rn, int imm, bool x = true) => AddSubImm(true, rd, rn, imm, x);

    private void AddSubImm(bool sub, int rd, int rn, int imm, bool x)
    {
        uint sh = 0;
        if (imm < 0)
        {
            sub = !sub;
            imm = -imm;
        }
        if (imm > 0xfff)
        {
            if ((imm & 0xfff) != 0 || imm > 0xfff000) throw new ArgumentOutOfRangeException(nameof(imm));
            imm >>= 12;
            sh = 1;
        }
        Emit((x ? 1u << 31 : 0) | (sub ? 0x51000000u : 0x11000000u) | sh << 22 | (uint)imm << 10 | (uint)rn << 5 | (uint)rd);
    }

    /// <summary>rd = rn + rm &lt;&lt; shift (shifted register: no sp).</summary>
    public void Add(int rd, int rn, int rm, int shift = 0) => Emit(0x8b000000 | (uint)rm << 16 | (uint)shift << 10 | (uint)rn << 5 | (uint)rd);

    public void Sub(int rd, int rn, int rm) => Emit(0xcb000000 | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    /// <summary>ADD (extended register): rd = rn + extend(rm, option) &lt;&lt; amount; rd and rn may be sp.</summary>
    public void AddExt(int rd, int rn, int rm, int option, int amount) =>
        Emit(0x8b200000 | (uint)rm << 16 | (uint)option << 13 | (uint)amount << 10 | (uint)rn << 5 | (uint)rd);

    public void Eor(int rd, int rn, int rm, bool x = true) => Emit((x ? 0xca000000u : 0x4a000000u) | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    /// <summary>EOR (shifted register, 64 bits): rd = rn ^ (rm &gt;&gt; lsr).</summary>
    public void EorLsr(int rd, int rn, int rm, int lsr) => Emit(0xca400000u | (uint)rm << 16 | (uint)lsr << 10 | (uint)rn << 5 | (uint)rd);

    public void Orr(int rd, int rn, int rm) => Emit(0xaa000000 | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    public void And(int rd, int rn, int rm) => Emit(0x8a000000 | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    /// <summary>BIC: rd = rn &amp; ~rm.</summary>
    public void Bic(int rd, int rn, int rm) => Emit(0x8a200000 | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    public void Mul(int rd, int rn, int rm) => Emit(0x9b007c00 | (uint)rm << 16 | (uint)rn << 5 | (uint)rd);

    /// <summary>UBFM (64 bits): LSR, LSL and UBFX are its aliases.</summary>
    public void Ubfm(int rd, int rn, int immr, int imms) => Emit(0xd3400000 | (uint)immr << 16 | (uint)imms << 10 | (uint)rn << 5 | (uint)rd);

    public void Lsr(int rd, int rn, int shift) => Ubfm(rd, rn, shift, 63);

    /// <summary>rd = rn's bits lsb up, width wide, sign-extended.</summary>
    public void Sbfx(int rd, int rn, int lsb, int width) => Emit(0x93400000 | (uint)lsb << 16 | (uint)(lsb + width - 1) << 10 | (uint)rn << 5 | (uint)rd);

    public void Lsl(int rd, int rn, int shift) => Ubfm(rd, rn, (64 - shift) & 63, 63 - shift);

    /// <summary>rd = the bits lsb up of rn, width wide.</summary>
    public void Ubfx(int rd, int rn, int lsb, int width) => Ubfm(rd, rn, lsb, lsb + width - 1);

    // ---- memory --------------------------------------------------------------------

    /// <summary>
    /// A load or store, unsigned scaled offset: size 0-3 (bytes 1 &lt;&lt; size), opc 0 store, 1
    /// load, 2 load signed to 64 bits, 3 load signed to 32; simd for a B/H/S/D register (Q: size 4).
    /// </summary>
    public void LdSt(int size, int opc, int rt, int rn, int offset, bool simd = false)
    {
        int scale = size;
        uint sz = (uint)size, op = (uint)opc;
        if (simd && size == 4)
        {
            sz = 0;
            op = opc == 0 ? 2u : 3u;
        }
        if (offset < 0 || (offset & ((1 << scale) - 1)) != 0 || offset >> scale > 0xfff) throw new ArgumentOutOfRangeException(nameof(offset));
        Emit(sz << 30 | 0x39000000 | (simd ? 1u << 26 : 0) | op << 22 | (uint)(offset >> scale) << 10 | (uint)rn << 5 | (uint)rt);
    }

    /// <summary>The same at rn + rm (register offset, LSL 0).</summary>
    public void LdStReg(int size, int opc, int rt, int rn, int rm, bool simd = false)
    {
        uint sz = (uint)size, op = (uint)opc;
        if (simd && size == 4)
        {
            sz = 0;
            op = opc == 0 ? 2u : 3u;
        }
        Emit(sz << 30 | 0x38200800 | (simd ? 1u << 26 : 0) | op << 22 | (uint)rm << 16 | 3u << 13 | (uint)rn << 5 | (uint)rt);
    }

    public void Ldr(int rt, int rn, int offset) => LdSt(3, 1, rt, rn, offset);

    public void Str(int rt, int rn, int offset) => LdSt(3, 0, rt, rn, offset);

    public void LdrW(int rt, int rn, int offset) => LdSt(2, 1, rt, rn, offset);

    public void StrW(int rt, int rn, int offset) => LdSt(2, 0, rt, rn, offset);

    public void LdrQ(int vt, int rn, int offset) => LdSt(4, 1, vt, rn, offset, true);

    public void StrQ(int vt, int rn, int offset) => LdSt(4, 0, vt, rn, offset, true);

    /// <summary>STP (64 bits), pre-indexed by offset (bytes).</summary>
    public void StpPre(int rt, int rt2, int rn, int offset, bool simdD = false) =>
        Emit((simdD ? 0x6d800000u : 0xa9800000u) | ((uint)(offset / 8) & 0x7f) << 15 | (uint)rt2 << 10 | (uint)rn << 5 | (uint)rt);

    /// <summary>LDP (64 bits), post-indexed by offset (bytes).</summary>
    public void LdpPost(int rt, int rt2, int rn, int offset, bool simdD = false) =>
        Emit((simdD ? 0x6cc00000u : 0xa8c00000u) | ((uint)(offset / 8) & 0x7f) << 15 | (uint)rt2 << 10 | (uint)rn << 5 | (uint)rt);

    /// <summary>STP (64 bits) at rn + offset.</summary>
    public void Stp(int rt, int rt2, int rn, int offset) =>
        Emit(0xa9000000 | ((uint)(offset / 8) & 0x7f) << 15 | (uint)rt2 << 10 | (uint)rn << 5 | (uint)rt);

    /// <summary>LDAXR (size 0-3).</summary>
    public void Ldaxr(int size, int rt, int rn) => Emit((uint)size << 30 | 0x085ffc00 | (uint)rn << 5 | (uint)rt);

    /// <summary>STLXR (size 0-3): ws = 0 if stored.</summary>
    public void Stlxr(int size, int ws, int rt, int rn) => Emit((uint)size << 30 | 0x0800fc00 | (uint)ws << 16 | (uint)rn << 5 | (uint)rt);

    public void Clrex() => Emit(0xd5033f5f);

    /// <summary>DMB ISH (inner shareable) for kind 3 (all), 1 (loads: ISHLD) or 2 (stores: ISHST).</summary>
    public void Dmb(int kind) => Emit(0xd50330bf | (uint)(8 | kind) << 8);

    // ---- system ------------------------------------------------------------------

    public void MrsNzcv(int rt) => Emit(0xd53b4200 | (uint)rt);

    /// <summary>cmp rn, rm (64 or 32 bits).</summary>
    public void Cmp(int rn, int rm, bool w64) => Emit((w64 ? 0xeb00001f : 0x6b00001f) | (uint)rm << 16 | (uint)rn << 5);

    /// <summary>csel rd, rn, rm, cond (64 bits).</summary>
    public void Csel(int rd, int rn, int rm, int cond) => Emit(0x9a800000 | (uint)rm << 16 | (uint)cond << 12 | (uint)rn << 5 | (uint)rd);

    public void MsrNzcv(int rt) => Emit(0xd51b4200 | (uint)rt);

    public void MrsCtr(int rt) => Emit(0xd53b0020 | (uint)rt);

    public void DcCvau(int rt) => Emit(0xd50b7b20 | (uint)rt);

    public void IcIvau(int rt) => Emit(0xd50b7520 | (uint)rt);

    public void DsbIsh() => Emit(0xd5033b9f);

    public void Isb() => Emit(0xd5033fdf);
}
