using System.Numerics;
using System.Runtime.CompilerServices;
using L = CsLinux.Jit.Block.StateLayout;
using static CsLinux.Jit.Block.A64;

namespace CsLinux.Jit.Block;

/// <summary>
/// The first tier: a block that has no native code (yet) runs here, on the translator's decoder
/// and the native code's registers, lazy flags and TLB, as far as it goes with the integer
/// instructions, branches, loads and stores of general and SIMD&amp;FP registers (single and pair;
/// acquire/release of general ones), the LSE atomics and CAS, and the SIMD&amp;FP instructions the
/// translator runs (<see cref="BlockOps"/>, <see cref="SimdFp"/>, which refuses non-default FPCR);
/// kwemu runs each instruction this does not take (<see cref="Cold"/>). On cold code kwemu
/// took about 0.35 us an instruction (its block cache, and its code-page marks, which overflow on
/// large programs: every eviction walks the whole exec TLB); this takes about 0.1 us.
/// </summary>
/// <remarks>
/// Memory goes through the TLB the native code uses, so stores are safe the same way: <see
/// cref="Fill"/> makes no write entry for a page with translations (it drops them, and kwemu makes
/// that store), and makes none for an access that faults or crosses a page, which kwemu then runs
/// and raises. The fuzzer checks it against kwemu (scripts/jit-fuzz.sh, CSLINUX_BBJIT_INTERP=only).
/// </remarks>
internal sealed unsafe partial class BlockCpu
{
    private static readonly string? s_interpEnv = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_INTERP");

    /// <summary>CSLINUX_BBJIT_INTERP=0: kwemu runs all of a block without native code.</summary>
    private static readonly bool s_interp = s_interpEnv != "0";

    /// <summary>
    /// CSLINUX_BBJIT_INTERP=only: nothing is translated, so every block runs on the first tier
    /// (and kwemu): what tests check the first tier against kwemu with.
    /// </summary>
    private static readonly bool s_interpOnly = s_interpEnv == "only";

    /// <summary>
    /// Runs the block at _pc from lin (its page's linear address) for at most n instructions and
    /// the budget: true if it ran to its end (a branch, _pc its target), false if it stopped
    /// before an instruction it does not take (_pc that instruction's).
    /// </summary>
    private const int DecodedBits = 14;

    /// <summary>
    /// Decoded instructions by their word (direct-mapped, tagged by <see cref="Insn.W"/>): an
    /// instruction's decoding depends on its word alone, and the word is read from the page at
    /// every run, so code that changes is decoded again without any invalidation.
    /// </summary>
    private readonly Insn[] _decoded = NewDecoded();

    private static Insn[] NewDecoded()
    {
        var t = new Insn[1 << DecodedBits];
        var zero = Decode(0);
        Array.Fill(t, zero);
        return t;
    }

    private bool Interp(ulong lin, int n, ref ulong left, ref int hops)
    {
        if (s_fast) return Fast(lin, n, ref left, ref hops);
        ulong* x = (ulong*)(_s + L.X);
        uint* code = (uint*)(_base + lin + (_pc & 0xfff));
        ulong pc = _pc;
        for (int k = 0; k < n; k++)
        {
            if (left == 0) break;
            uint w = code[k];
            ref Insn i = ref _decoded[(int)((w * 0x9E3779B1u) >> (32 - DecodedBits))];
            if (i.W != w) i = Decode(w);
            int r = Step(ref i, x, pc);
            if (r == 0) break;
            left--;
            _c.FirstTier++;
            if (r == 2) return true; // a branch: _pc is where it goes
            pc += 4;
            _pc = pc;
        }
        _pc = pc;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Rd(ulong* x, int r, bool sp, bool is64)
    {
        ulong v = r == 31 && !sp ? 0 : x[r];
        return is64 ? v : (uint)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Wr(ulong* x, int r, bool sp, bool is64, ulong v)
    {
        if (r == 31 && !sp) return;
        x[r] = is64 ? v : (uint)v;
    }

    private void Flags(int op, bool is64, ulong a, ulong b)
    {
        *(ulong*)(_s + L.FlagA) = a;
        *(ulong*)(_s + L.FlagB) = b;
        *(int*)(_s + L.FlagKind) = BlockOps.FlagKind(op, is64);
    }

    private void SetNzcv(uint nzcv)
    {
        *(uint*)(_s + L.Nzcv) = nzcv;
        *(int*)(_s + L.FlagKind) = 0;
    }

    private bool Holds(uint cond)
    {
        if (cond >> 1 == 7) return true;
        uint f = (uint)BlockOps.LoadFlags((nint)_s);
        bool n = (f >> 31 & 1) != 0, z = (f >> 30 & 1) != 0, c = (f >> 29 & 1) != 0, v = (f >> 28 & 1) != 0;
        bool h = (cond >> 1) switch
        {
            0 => z,
            1 => c,
            2 => n,
            3 => v,
            4 => c && !z,
            5 => n == v,
            _ => n == v && !z,
        };
        return (cond & 1) != 0 ? !h : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Ror(ulong v, int a, bool sf) => sf ? BitOperations.RotateRight(v, a) : BitOperations.RotateRight((uint)v, a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShiftReg(uint w, ulong* x, int rm, bool sf)
    {
        uint type = Bits(w, 23, 22);
        int amount = (int)Bits(w, 15, 10);
        ulong v = Rd(x, rm, false, sf);
        if (amount == 0) return v;
        return type switch
        {
            0 => sf ? v << amount : (uint)(v << amount),
            1 => v >> amount,
            2 => sf ? (ulong)((long)v >> amount) : (uint)((int)v >> amount),
            _ => Ror(v, amount, sf),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ExtendReg(ulong v, int option, int shift)
    {
        v = option switch
        {
            0 => (byte)v,
            1 => (ushort)v,
            2 => (uint)v,
            4 => (ulong)(sbyte)v,
            5 => (ulong)(short)v,
            6 => (ulong)(int)v,
            _ => v,
        };
        return v << shift;
    }

    /// <summary>One instruction: 0 not taken (nothing changed), 1 done, 2 a branch done (_pc set).</summary>
    private int Step(ref Insn i, ulong* x, ulong pc)
    {
        uint w = i.W;
        bool sf = Bits(w, 31, 31) == 1;
        int rd = (int)Bits(w, 4, 0), rn = (int)Bits(w, 9, 5), rm = (int)Bits(w, 20, 16);
        switch (i.Op)
        {
            case Op.Nop:
                if (_shared != null && IsIsb(w)) return 0; // back to the dispatcher, as Translate does
                // DMB/DSB on SMP: a full barrier covers every kind (the native code's MFENCE or DMB).
                if (_shared != null && Barrier(w) > 0) Interlocked.MemoryBarrier();
                return 1;
            case Op.AddSubImm:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                ulong a = Rd(x, rn, true, sf), b = (ulong)Bits(w, 21, 10) << (Bits(w, 22, 22) == 1 ? 12 : 0);
                if (s) Flags(sub ? 0 : 1, sf, a, b);
                Wr(x, rd, !s, sf, sub ? a - b : a + b);
                return 1;
            }
            case Op.LogicImm:
            {
                uint opc = Bits(w, 30, 29);
                BitMasks(Bits(w, 22, 22), Bits(w, 15, 10), Bits(w, 21, 16), true, sf ? 64 : 32, out ulong mask, out _);
                ulong a = Rd(x, rn, false, sf);
                ulong v = opc switch { 1 => a | mask, 2 => a ^ mask, _ => a & mask };
                if (opc == 3) Flags(2, sf, v, 0);
                Wr(x, rd, opc != 3, sf, v);
                return 1;
            }
            case Op.MovWide:
            {
                uint opc = Bits(w, 30, 29);
                int shift = 16 * (int)Bits(w, 22, 21);
                ulong imm = (ulong)Bits(w, 20, 5) << shift;
                ulong v = opc == 3 ? Rd(x, rd, false, true) & ~(0xffffUL << shift) | imm : opc == 0 ? ~imm : imm;
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.Bitfield:
            {
                uint opc = Bits(w, 30, 29);
                int r = (int)Bits(w, 21, 16), s = (int)Bits(w, 15, 10), ds = sf ? 64 : 32;
                BitMasks(Bits(w, 22, 22), (uint)s, (uint)r, false, ds, out ulong wmask, out ulong tmask);
                ulong src = Rd(x, rn, false, sf), rot = Ror(src, r, sf), v;
                if (opc == 0)
                {
                    ulong top = ((src >> s) & 1) != 0 ? ulong.MaxValue : 0;
                    v = top & ~tmask | rot & wmask & tmask;
                }
                else if (opc == 1)
                {
                    ulong dst = Rd(x, rd, false, sf), bot = dst & ~wmask | rot & wmask;
                    v = dst & ~tmask | bot & tmask;
                }
                else
                {
                    v = rot & wmask & tmask;
                }
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.Extract:
            {
                int lsb = (int)Bits(w, 15, 10), ds = sf ? 64 : 32;
                ulong lo = Rd(x, rm, false, sf), hi = Rd(x, rn, false, sf);
                ulong v = lsb == 0 ? lo : lo >> lsb | hi << (ds - lsb);
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.Adr:
                Wr(x, rd, false, true, sf ? (pc & ~0xfffUL) + (ulong)i.Off : pc + (ulong)i.Off);
                return 1;
            case Op.LogicReg:
            {
                uint opc = Bits(w, 30, 29);
                ulong b = ShiftReg(w, x, rm, sf);
                if (Bits(w, 21, 21) == 1) b = sf ? ~b : (uint)~b;
                ulong a = Rd(x, rn, false, sf);
                ulong v = opc switch { 1 => a | b, 2 => a ^ b, _ => a & b };
                if (opc == 3) Flags(2, sf, v, 0);
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.AddSubReg:
            case Op.AddSubExt:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1, ext = i.Op == Op.AddSubExt;
                ulong a = Rd(x, rn, ext, sf);
                ulong b = ext ? ExtendReg(Rd(x, rm, false, true), (int)Bits(w, 15, 13), (int)Bits(w, 12, 10)) : ShiftReg(w, x, rm, sf);
                if (!sf) b = (uint)b;
                if (s) Flags(sub ? 0 : 1, sf, a, b);
                Wr(x, rd, ext && !s, sf, sub ? a - b : a + b);
                return 1;
            }
            case Op.AddSubCarry:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                int nzcv = BlockOps.LoadFlags((nint)_s);
                ulong a = Rd(x, rn, false, sf), b = Rd(x, rm, false, sf);
                if (sub) b = sf ? ~b : (uint)~b;
                ulong v;
                if (s)
                {
                    int f = 0;
                    v = BlockOps.AddWithCarry(a, b, nzcv, sf, ref f);
                    SetNzcv((uint)f);
                }
                else
                {
                    v = a + b + (ulong)((uint)nzcv >> 29 & 1);
                }
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.CondCompare:
            {
                bool sub = Bits(w, 30, 30) == 1, imm = Bits(w, 11, 11) == 1;
                if (Holds(Bits(w, 15, 12)))
                {
                    Flags(sub ? 0 : 1, sf, Rd(x, rn, false, sf), imm ? Bits(w, 20, 16) : Rd(x, rm, false, sf));
                    BlockOps.LoadFlags((nint)_s);
                }
                else
                {
                    SetNzcv(Bits(w, 3, 0) << 28);
                }
                return 1;
            }
            case Op.CondSelect:
            {
                uint op = Bits(w, 30, 30), o2 = Bits(w, 10, 10);
                ulong v;
                if (Holds(Bits(w, 15, 12)))
                {
                    v = Rd(x, rn, false, sf);
                }
                else
                {
                    v = Rd(x, rm, false, sf);
                    if (op == 0 && o2 == 1) v++;
                    else if (op == 1 && o2 == 0) v = ~v;
                    else if (op == 1) v = 0 - v;
                }
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.DataProc2:
            {
                uint opcode = Bits(w, 15, 10);
                ulong a = Rd(x, rn, false, sf), b = Rd(x, rm, false, sf);
                int sh = (int)b & (sf ? 63 : 31);
                ulong v = opcode switch
                {
                    2 => BlockOps.Udiv(a, b),
                    3 => sf ? BlockOps.Sdiv64(a, b) : BlockOps.Sdiv32(a, b),
                    11 => sf ? BlockOps.Ror64(a, b) : BlockOps.Ror32(a, b),
                    8 => a << sh,
                    9 => a >> sh,
                    _ => sf ? (ulong)((long)a >> sh) : (uint)((int)a >> sh),
                };
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.DataProc1:
            {
                uint opcode = Bits(w, 15, 10);
                ulong a = Rd(x, rn, false, sf);
                ulong v = opcode switch
                {
                    0 => sf ? BlockOps.Rbit64(a) : BlockOps.Rbit32(a),
                    1 => BlockOps.Rev16(a),
                    2 => sf ? BlockOps.Rev32x(a) : BlockOps.Rev32(a),
                    3 => BlockOps.Rev64(a),
                    4 => sf ? BlockOps.Clz64(a) : BlockOps.Clz32(a),
                    _ => sf ? BlockOps.Cls64(a) : BlockOps.Cls32(a),
                };
                Wr(x, rd, false, sf, v);
                return 1;
            }
            case Op.DataProc3:
            {
                uint op31 = Bits(w, 23, 21);
                bool sub = Bits(w, 15, 15) == 1;
                int ra = (int)Bits(w, 14, 10);
                if (op31 is 2 or 6)
                {
                    ulong p = op31 == 2 ? BlockOps.Smulh(Rd(x, rn, false, true), Rd(x, rm, false, true)) : BlockOps.Umulh(Rd(x, rn, false, true), Rd(x, rm, false, true));
                    Wr(x, rd, false, true, p);
                    return 1;
                }
                bool is64 = op31 == 0 ? sf : true;
                ulong a = Rd(x, ra, false, is64), n = Rd(x, rn, false, true), m = Rd(x, rm, false, true);
                if (op31 == 1) { n = (ulong)(int)n; m = (ulong)(int)m; }
                else if (op31 == 5) { n = (uint)n; m = (uint)m; }
                ulong prod = n * m;
                Wr(x, rd, false, is64, sub ? a - prod : a + prod);
                return 1;
            }
            case Op.B:
                if (Bits(w, 31, 31) == 1) x[30] = pc + 4;
                _pc = pc + (ulong)i.Off;
                return 2;
            case Op.BCond:
            case Op.CB:
            case Op.TB:
            {
                bool taken;
                if (i.Op == Op.BCond) taken = Holds(Bits(w, 3, 0));
                else if (i.Op == Op.CB) taken = (Rd(x, i.Rt, false, sf) == 0) == (Bits(w, 24, 24) == 0);
                else taken = ((Rd(x, i.Rt, false, true) >> (int)(Bits(w, 31, 31) << 5 | Bits(w, 23, 19)) & 1) == 0) == (Bits(w, 24, 24) == 0);
                _pc = taken ? pc + (ulong)i.Off : pc + 4;
                return 2;
            }
            case Op.BR:
            {
                ulong t = Untag(Rd(x, i.Rn, false, true));
                if (Bits(w, 24, 21) == 1) x[30] = pc + 4;
                _pc = t;
                return 2;
            }
            case Op.Mrs:
            {
                ulong v;
                switch (i.Sys)
                {
                    case 1: v = *(ulong*)(_s + L.Tpidr); break;
                    case 2: v = (uint)BlockOps.LoadFlags((nint)_s); break;
                    case 3: v = i.Const; break;
                    case 4: v = *(uint*)(*(byte**)(_s + L.VRegs) - (int)(RegsV - RegsFpcr)); break;
                    default: return 0;
                }
                Wr(x, i.Rt, false, true, v);
                return 1;
            }
            case Op.Msr:
                if (i.Sys == 1) *(ulong*)(_s + L.Tpidr) = Rd(x, i.Rt, false, true);
                else if (i.Sys == 2) SetNzcv((uint)Rd(x, i.Rt, false, true) & 0xf0000000);
                else return 0;
                return 1;
            case Op.DcZva:
            {
                // As the native code: the 64-byte block (DCZID_EL0 4) through the write TLB.
                byte* p = At(Rd(x, i.Rt, false, true) & ~63UL, 64, true);
                if (p == null) return 0;
                new Span<byte>(p, 64).Clear();
                return 1;
            }
            case Op.LoadStore:
                if (i.Excl is 3 or 4) return AtomicOp(ref i, x);
                if (i.Excl == 1) return ExclusiveOp(ref i, x);
                return i.Excl is 0 or 2 && (!i.Simd || i.Excl == 0) && i.Count == 0 && i.Selem == 0 && !i.PostRm ? Access(ref i, x, pc) : 0;
            case Op.Simd when i.Sop == SimdOp.Helper:
            {
                if (i.HFlags != 0) BlockOps.LoadFlags((nint)_s);
                // It writes its general register in the state; number 31 there is xzr, not sp.
                ulong sp = x[31];
                int refused = SimdFp.Exec((nint)_s, w, (int)i.Hop);
                x[31] = sp;
                return refused == 0 ? 1 : 0;
            }
            case Op.Simd:
            {
                nint v = *(nint*)(_s + L.VRegs);
                switch (i.Sop)
                {
                    case SimdOp.DupGen: BlockOps.DupGen(v, rd, Rd(x, rn, false, true), i.Esize, i.Q); return 1;
                    case SimdOp.MovImm: BlockOps.MovImm(v, rd, i.Const, i.Q, i.Mode2); return 1;
                    case SimdOp.Umov: Wr(x, rd, false, true, BlockOps.Umov(v, rn, i.Index, i.Esize)); return 1;
                    case SimdOp.InsGen: BlockOps.InsGen(v, rd, i.Index, i.Esize, Rd(x, rn, false, true)); return 1;
                    case SimdOp.Logic: BlockOps.Logic(v, rd, rn, rm, i.Mode2, i.Q); return 1;
                    case SimdOp.CmEq: BlockOps.CmEq(v, rd, rn, rm, i.Esize, i.Q, i.Mode2 != 0); return 1;
                    case SimdOp.FmovTo: BlockOps.FmovTo(v, rd, Rd(x, rn, false, true), i.Esize, i.Index); return 1;
                    case SimdOp.FmovFrom: Wr(x, rd, false, true, BlockOps.FmovFrom(v, rn, i.Esize, i.Index)); return 1;
                    default: return 0;
                }
            }
            default:
                return 0;
        }
    }

    /// <summary>A general register load or store (or pair) through the TLB; 0 where the TLB has no entry and Fill makes none.</summary>
    private int Access(ref Insn i, ulong* x, ulong pc)
    {
        int bytes = 1 << i.Size, total = i.Regs * bytes;
        ulong va = i.Mode switch
        {
            Mode.Literal => pc + (ulong)i.Off,
            Mode.Post => Rd(x, i.Rn, true, true),
            Mode.Reg => Rd(x, i.Rn, true, true) + ExtendReg(Rd(x, i.Rm, false, true), i.Option, i.Amount),
            _ => Rd(x, i.Rn, true, true) + (ulong)i.Imm,
        };
        bool write = !i.Load;
        ulong vpn = va >> 12;
        if ((va + (ulong)total - 1) >> 12 != vpn) return 0;
        // LDAR and STLR at an address that is not aligned: kwemu's (the native code's too). Here they
        // are the host's acquire and release accesses, which fault on an arm64 host there.
        if (i.Excl == 2 && (va & (ulong)(bytes - 1)) != 0) return 0;
        ulong* e = (ulong*)(_s + L.Tlb + (int)(vpn & (L.TlbSets - 1)) * L.TlbEntry + (write ? 16 : 0));
        byte* p;
        if (e[0] == vpn) p = (byte*)(e[1] + (va & 0xfff));
        else
        {
            p = (byte*)Fill(va, total, write);
            if (p == null) return 0;
        }
        if (i.Simd)
        {
            byte* vr = *(byte**)(_s + L.VRegs);
            for (int k = 0; k < i.Regs; k++)
            {
                ulong* r = (ulong*)(vr + 16 * i.Reg(k));
                byte* m = p + k * bytes;
                if (i.Load)
                {
                    r[0] = i.Size switch { 0 => *m, 1 => Unsafe.ReadUnaligned<ushort>(m), 2 => Unsafe.ReadUnaligned<uint>(m), _ => Unsafe.ReadUnaligned<ulong>(m) };
                    r[1] = i.Size == 4 ? Unsafe.ReadUnaligned<ulong>(m + 8) : 0;
                }
                else
                {
                    switch (i.Size)
                    {
                        case 0: *m = (byte)r[0]; break;
                        case 1: Unsafe.WriteUnaligned(m, (ushort)r[0]); break;
                        case 2: Unsafe.WriteUnaligned(m, (uint)r[0]); break;
                        case 3: Unsafe.WriteUnaligned(m, r[0]); break;
                        default: Unsafe.WriteUnaligned(m, r[0]); Unsafe.WriteUnaligned(m + 8, r[1]); break;
                    }
                }
            }
        }
        else if (i.Load)
        {
            ulong v0 = LoadG(ref i, p, i.Excl == 2), v1 = i.Pair ? LoadG(ref i, p + bytes, false) : 0;
            if (i.Pair) Wr(x, i.Rt2, false, true, v1);
            Wr(x, i.Rt, false, true, v0);
        }
        else
        {
            StoreG(ref i, p, Rd(x, i.Rt, false, true), i.Excl == 2);
            if (i.Pair) StoreG(ref i, p + bytes, Rd(x, i.Rt2, false, true), false);
        }
        if (i.Mode == Mode.Pre) x[i.Rn] = va;
        else if (i.Mode == Mode.Post) x[i.Rn] = va + (ulong)i.Imm;
        return 1;
    }

    /// <summary>
    /// LDXR, LDAXR, STXR and STLXR as the native code runs them (NativeEmitter.Exclusive): the load
    /// sets the monitor (the address and the value read), the store succeeds where the address is
    /// the monitor's and the memory still holds that value (one compare-exchange, so it stays
    /// atomic against the other CPUs' threads); a store at another address is kwemu's.
    /// </summary>
    private int ExclusiveOp(ref Insn i, ulong* x)
    {
        int bytes = 1 << i.Size;
        ulong va = Rd(x, i.Rn, true, true);
        if ((va & (ulong)(bytes - 1)) != 0) return 0;
        if (i.Load)
        {
            // Only where the page is writable here (the write TLB has it, or gets it now): the
            // store that follows must find it writable here too, or kwemu (whose own monitor this
            // does not set) would fail it without ever taking the fault that makes the page
            // writable, and the guest's retry would come back here for good. kwemu runs the load
            // otherwise (a page not writable yet: it raises the fault), and then the store.
            ulong vpn = va >> 12;
            ulong* e = (ulong*)(_s + L.Tlb + (int)(vpn & (L.TlbSets - 1)) * L.TlbEntry + 16);
            byte* p = e[0] == vpn ? (byte*)(e[1] + (va & 0xfff)) : (byte*)Fill(va, bytes, true);
            if (p == null) return 0;
            ulong v = i.Size switch
            {
                0 => Volatile.Read(ref *p),
                1 => Volatile.Read(ref *(ushort*)p),
                2 => Volatile.Read(ref *(uint*)p),
                _ => Volatile.Read(ref *(ulong*)p),
            };
            *(ulong*)(_s + L.ExAddr) = va;
            *(ulong*)(_s + L.ExVal) = v;
            Wr(x, i.Rt, false, true, v);
            return 1;
        }
        if (va != *(ulong*)(_s + L.ExAddr)) return 0;
        byte* q = At(va, bytes, true);
        if (q == null) return 0;
        ulong old = *(ulong*)(_s + L.ExVal), nv = Rd(x, i.Rt, false, true);
        bool ok = i.Size switch
        {
            0 => Interlocked.CompareExchange(ref *q, (byte)nv, (byte)old) == (byte)old,
            1 => Interlocked.CompareExchange(ref *(ushort*)q, (ushort)nv, (ushort)old) == (ushort)old,
            2 => Interlocked.CompareExchange(ref *(uint*)q, (uint)nv, (uint)old) == (uint)old,
            _ => Interlocked.CompareExchange(ref *(ulong*)q, nv, old) == old,
        };
        Wr(x, i.Rs, false, true, ok ? 0UL : 1UL);
        *(ulong*)(_s + L.ExAddr) = ulong.MaxValue;
        return 1;
    }

    /// <summary>CAS and the LSE atomics (<see cref="BlockOps.Atomic"/>), aligned, through the TLB.</summary>
    private int AtomicOp(ref Insn i, ulong* x)
    {
        int bytes = 1 << i.Size;
        ulong va = Rd(x, i.Rn, true, true);
        if ((va & (ulong)(bytes - 1)) != 0) return 0;
        ulong vpn = va >> 12;
        ulong* e = (ulong*)(_s + L.Tlb + (int)(vpn & (L.TlbSets - 1)) * L.TlbEntry + 16);
        nint p = e[0] == vpn ? (nint)(e[1] + (va & 0xfff)) : Fill(va, bytes, true);
        if (p == 0) return 0;
        ulong old = BlockOps.Atomic(p, Rd(x, i.Rs, false, true), Rd(x, i.Rt, false, true), i.Size, i.Excl == 3 ? 9 : i.Mode2);
        Wr(x, i.Excl == 3 ? i.Rs : i.Rt, false, true, old);
        return 1;
    }

    private static ulong LoadG(ref Insn i, byte* p, bool acquire)
    {
        ulong v;
        if (acquire)
        {
            v = i.Size switch
            {
                0 => Volatile.Read(ref *p),
                1 => Volatile.Read(ref *(ushort*)p),
                2 => Volatile.Read(ref *(uint*)p),
                _ => Volatile.Read(ref *(ulong*)p),
            };
        }
        else
        {
            v = i.Size switch
            {
                0 => *p,
                1 => Unsafe.ReadUnaligned<ushort>(p),
                2 => Unsafe.ReadUnaligned<uint>(p),
                _ => Unsafe.ReadUnaligned<ulong>(p),
            };
        }
        if (i.Sext == 0 || i.Size == 3) return v;
        long s = i.Size switch { 0 => (sbyte)v, 1 => (short)v, _ => (int)v };
        return i.Sext == 64 ? (ulong)s : (uint)s;
    }

    private static void StoreG(ref Insn i, byte* p, ulong v, bool release)
    {
        if (release)
        {
            switch (i.Size)
            {
                case 0: Volatile.Write(ref *p, (byte)v); break;
                case 1: Volatile.Write(ref *(ushort*)p, (ushort)v); break;
                case 2: Volatile.Write(ref *(uint*)p, (uint)v); break;
                default: Volatile.Write(ref *(ulong*)p, v); break;
            }
            return;
        }
        switch (i.Size)
        {
            case 0: *p = (byte)v; break;
            case 1: Unsafe.WriteUnaligned(p, (ushort)v); break;
            case 2: Unsafe.WriteUnaligned(p, (uint)v); break;
            default: Unsafe.WriteUnaligned(p, v); break;
        }
    }
}
