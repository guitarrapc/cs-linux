using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using L = CsLinux.Jit.Block.StateLayout;
using static CsLinux.Jit.Block.A64;

namespace CsLinux.Jit.Block;

/// <summary>
/// The interpreter (<see cref="InstallInterpreter"/>): kw_run on the first tier's decoded forms
/// (<see cref="FOp"/>) alone, with no code made at all, and kwemu for each instruction they do not
/// take. A page's forms are 1,024 in a row in a slot (<see cref="_slots"/>), found by the page's
/// linear address, and one more after them that ends the page (<see cref="K.End"/>), so that the
/// loop goes by the form's address alone: the next instruction is the next form, a branch within
/// the page is the form at the target's offset (no look-up), and the instruction's address is
/// worked out from the form where an instruction asks for it. The loop goes on from page to page
/// itself, and comes back only for an instruction it does not take, an event or the end of a slice
/// of <see cref="Slice"/> instructions (where interrupts are taken).
/// </summary>
/// <remarks>
/// A form is made from its word the first time it runs (an entry of zeros is one not made yet,
/// <see cref="K.Slow"/> with word 0) and is not compared with the word again: what changes code
/// unmakes the forms of the words it changes. A store of the loop or of kwemu into a page with
/// forms resets the forms it writes over (such a page has no write entry in the TLB:
/// <see cref="Protect"/> when its slot is taken, and <see cref="Fill"/> leaves the entry out); an
/// IC IVAU resets its page's; and after any flush of the TLB (a mapping changed, another address
/// space: the kernel may have given the page other code) a page's forms are compared with its
/// words before the loop runs it again.
/// </remarks>
internal sealed unsafe partial class BlockCpu
{
    /// <summary>The instructions the loop runs before it looks for an interrupt.</summary>
    private const int Slice = 1 << 14;

    /// <summary>Slots: 1,024 forms (16 KiB) and the end's, at a multiple of SlotBytes.</summary>
    private const int SlotBits = 9, SlotBytes = 1 << 15, OpsBytes = 1 << 14;

    /// <summary>Whether this CPU is the interpreter (kw_run is <see cref="RunInterp"/>).</summary>
    private readonly bool _interp;

    /// <summary>The pages' forms: 1 &lt;&lt; SlotBits slots of 1,024 (16 KiB-aligned); null but in the interpreter.</summary>
    private readonly FOp* _slots;

    /// <summary>The linear address of each slot's page (<see cref="InvalidTag"/>: none).</summary>
    private readonly ulong[]? _slotLin;

    /// <summary>The flushes (<see cref="_opsFlushes"/>) each slot's forms were last compared with its words at.</summary>
    private readonly ulong[]? _slotChecked;

    /// <summary>Flushes of the TLB, of any kind: a page's forms are compared with its words after one.</summary>
    private ulong _opsFlushes = 1;

    /// <summary>The virtual address of the page the loop is in.</summary>
    private ulong _pageVa;

    private static FOp* NewSlots()
    {
        var t = (FOp*)NativeMemory.AlignedAlloc((nuint)SlotBytes << SlotBits, SlotBytes);
        // Touched as slots are taken (EnterPage clears the forms and writes the end).
        return t;
    }

    /// <summary>
    /// Puts the interpreter in the kernel's table in place of kwemu's functions: the guest's code
    /// runs on decoded forms, and nothing is translated (no executable memory is asked for).
    /// </summary>
    public static BlockCpu InstallInterpreter(Machine machine)
    {
        var table = machine.Kernel.__indirect_function_table;
        return Install(machine, table, KwRunSlot, null, interp: true)!;
    }

    private static int RunInterpEntry(object self, long cpu, long regs) => (int)Unsafe.As<BlockCpu>(self).RunInterp((ulong)cpu, (ulong)regs);

    /// <summary>kw_run(cpu, regs) of the interpreter.</summary>
    public uint RunInterp(ulong cpu, ulong regs)
    {
        if (cpu > _size - 64 || regs > _size - (RegsV + 512) || (regs & 15) != 0)
            throw new InvalidOperationException($"bbjit: struct kw_cpu at {cpu:x} or kw_regs at {regs:x} is outside the memory");
        _cpu = cpu;
        ulong left = Le64(cpu + CpuBudget);
        if (left == 0) return Event(cpu, EvBudget, 0);
        int* irq = IrqWord(cpu);
        if (*irq != 0) return Event(cpu, EvInterrupt, left);
        *(nint*)(_s + L.Irq) = (nint)irq;
        *(nint*)(_s + L.VRegs) = (nint)(_base + regs + RegsV);
        LoadRegs(regs);
        int turns = 0;
        while (true)
        {
            if (left == 0)
            {
                StoreRegs(regs);
                return Event(cpu, EvBudget, 0);
            }
            if ((++turns & 255) == 0 && _machine.Exited) throw StackDropped.Instance;
            FOp* f = null;
            nint bias = 0;
            if ((_pc & 3) != 0 || !EnterPage(cpu, _pc, ref f, ref bias))
            {
                if (!KwemuRun(cpu, regs, ref left, 1, out uint fev)) return fev;
                continue;
            }
            long n = (long)Math.Min(left, (ulong)Slice);
            _bias = bias;
            long rest = s_threaded ? Loop(f, n) : LoopSource(f, n);
            bool refused = _refused;
            ulong ran = (ulong)(n - rest);
            left -= ran;
            _c.FirstTier += (long)ran;
            Put64(cpu + CpuICount, Le64(cpu + CpuICount) + ran);
            if (refused)
            {
                // An instruction no form takes (or a fault, a page crossed): kwemu runs it, and raises.
                if (!KwemuRun(cpu, regs, ref left, 1, out uint ev)) return ev;
                continue;
            }
            if (*irq != 0)
            {
                StoreRegs(regs);
                return Event(cpu, EvInterrupt, left);
            }
        }
    }

    /// <summary>The slot of the page at lin, by a hash of its page number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotOf(ulong lin) => (int)((lin >> 12) * 0x9E3779B97F4A7C15UL >> (64 - SlotBits));

    private FOp* Ops(int slot) => (FOp*)((byte*)_slots + ((nint)slot << 15));

    /// <summary>The form of the instruction at pc, in its page's slot (taken if it held another page); false where the fetch faults.</summary>
    private bool EnterPage(ulong cpu, ulong pc, ref FOp* f, ref nint bias)
    {
        if (!FetchPage(cpu, pc, out ulong lin)) return false;
        int slot = SlotOf(lin);
        FOp* fpage = Ops(slot);
        if (_slotLin![slot] != lin)
        {
            // Zeros: forms not made yet. The page's write entries go: its stores come by Fill.
            NativeMemory.Clear(fpage, OpsBytes);
            fpage[1024] = new FOp { K = K.End };
            _slotLin[slot] = lin;
            _slotChecked![slot] = _opsFlushes;
            Protect(lin);
        }
        else if (_slotChecked![slot] != _opsFlushes)
        {
            CheckOps(fpage, (uint*)(_base + lin));
            _slotChecked[slot] = _opsFlushes;
        }
        _pageVa = pc & ~0xfffUL;
        f = fpage + (int)((pc & 0xfff) >> 2);
        // The word of the form at f is at (f >> 2) + bias.
        bias = (nint)(_base + lin) - ((nint)fpage >> 2);
        return true;
    }

    /// <summary>Unmakes the forms whose words are no longer theirs.</summary>
    private static void CheckOps(FOp* ops, uint* words)
    {
        for (int i = 0; i < 1024; i++)
            if (ops[i].W != words[i] && (ops[i].W | ops[i].K) != 0) ops[i] = default;
    }

    /// <summary>
    /// A store of bytes at va (in the page at lin) of the loop or kwemu: unmakes the forms it
    /// writes over; true if the page has forms (its write entry stays out of the TLB).
    /// </summary>
    private bool StoreOps(ulong lin, ulong va, int bytes)
    {
        int slot = SlotOf(lin);
        if (_slotLin![slot] != lin) return false;
        FOp* ops = Ops(slot);
        uint first = (uint)(va & 0xfff) >> 2, last = (uint)Math.Min((va & 0xfff) + (ulong)bytes - 1, 0xfff) >> 2;
        for (uint i = first; i <= last; i++) ops[i] = default;
        return true;
    }

    /// <summary>Unmakes all of a page's forms (IC IVAU).</summary>
    private void DropOps(ulong lin)
    {
        int slot = SlotOf(lin);
        if (_slotLin![slot] == lin) NativeMemory.Clear(Ops(slot), OpsBytes);
    }

    /// <summary>The loop's own forms for the first tier's (<see cref="K.LdX"/> and on).</summary>
    private static void Specialize(FOp* f)
    {
        long imm = f->Imm >> 8;
        int sz = (int)(f->Imm & 0xff);
        switch (f->K)
        {
            case K.Ld:
                f->K = sz switch
                {
                    3 => K.LdX, 2 => K.LdW, 1 => K.LdH, 0 => K.LdB,
                    2 | 2 << 2 => K.LdSW, 1 | 2 << 2 => K.LdSH, 0 | 2 << 2 => K.LdSB,
                    1 | 1 << 2 => K.LdSH32, 0 | 1 << 2 => K.LdSB32,
                    _ => K.Ld,
                };
                break;
            case K.St:
                f->K = (sz & 3) switch { 3 => K.StX, 2 => K.StW, 1 => K.StH, _ => K.StB };
                break;
            case K.Ldp when sz == 3: f->K = K.LdpX; break;
            case K.Stp when sz == 3: f->K = K.StpX; break;
            case K.LdpPost when sz == 3: f->K = K.LdpXPost; break;
            case K.StpPre when sz == 3: f->K = K.StpXPre; break;
            case K.OrrR when f->Imm == 0 && f->B == Zr: f->K = K.MovR; return;
            case K.OrrR32 when f->Imm == 0 && f->B == Zr: f->K = K.MovR32; return;
            case K.AddR when f->Imm == 0: f->K = K.AddR0; return;
            case K.AddR32 when f->Imm == 0: f->K = K.AddR320; return;
            case K.SubR when f->Imm == 0: f->K = K.SubR0; return;
            case K.SubR32 when f->Imm == 0: f->K = K.SubR320; return;
            case K.SubsR when f->Imm == 0: f->K = K.SubsR0; return;
            case K.SubsR32 when f->Imm == 0: f->K = K.SubsR320; return;
            case K.LdR:
            {
                // Bits 8-10 the option (3: LSL/UXTX), 12-17 the shift (0 or the size).
                int option = (int)(f->Imm >> 8 & 7), amount = (int)(f->Imm >> 12 & 63);
                if (option != 3) return;
                if (sz == 3 && (amount == 0 || amount == 3)) f->K = K.LdRX;
                else if (sz == 2 && (amount == 0 || amount == 2)) f->K = K.LdRW;
                else if (sz == 0 && amount == 0) f->K = K.LdRB;
                else return;
                f->Imm = amount;
                return;
            }
            default: return;
        }
        if (f->K >= K.LdX) f->Imm = imm;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetF(byte* s, int kind, ulong a, ulong b)
    {
        *(ulong*)(s + L.FlagA) = a;
        *(ulong*)(s + L.FlagB) = b;
        *(int*)(s + L.FlagKind) = kind;
    }

    /// <summary>The host address of size bytes at va for a load (write: a store), through the TLB; null where kwemu has to run the access.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* Mem(byte* s, ulong va, int size, bool write)
    {
        ulong vpn = va >> 12;
        ulong* e = (ulong*)(s + L.Tlb + (int)(vpn & (L.TlbSets - 1)) * L.TlbEntry + (write ? 16 : 0));
        if (e[0] == vpn && (va & 0xfff) <= (ulong)(PageSize - size)) return (byte*)(e[1] + (va & 0xfff));
        return MemMiss(va, size, write);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte* MemMiss(ulong va, int size, bool write)
    {
        if ((va & 0xfff) > (ulong)(PageSize - size)) return null;
        return (byte*)Fill(va, size, write);
    }

    /// <summary>Whether <see cref="Loop"/> stopped at an instruction it does not take (a field: an out parameter would hold a register).</summary>
    private bool _refused;

    /// <summary>The bias of the page <see cref="Far"/> went to.</summary>
    private nint _bias;

    /// <summary>
    /// The form at t, in another page (its bias in <see cref="_bias"/>); null where the fetch
    /// faults or t is not aligned (_pc is t). Out of the loop, which keeps its form and bias in
    /// registers (a ref to them would put them on the stack).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private FOp* Far(ulong t)
    {
        _pc = t;
        FOp* f = null;
        nint bias = 0;
        if ((t & 3) != 0 || !EnterPage(_cpu, t, ref f, ref bias)) return null;
        _bias = bias;
        return f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong PcOf(FOp* f) => _pageVa + (ulong)(((nint)f & 0x7ff0) >> 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SamePage(FOp* a, FOp* b) => (((nint)a ^ (nint)b) & ~(nint)0x3fff) == 0;

    /// <summary>
    /// CSLINUX_INTERP_THREADED=0: <see cref="LoopSource"/> runs instead of <see cref="Loop"/>, to compare.
    /// </summary>
    private static readonly bool s_threaded = Environment.GetEnvironmentVariable("CSLINUX_INTERP_THREADED") != "0";

    /// <summary>
    /// Runs from f for at most n instructions; the instructions left of n. The source of
    /// <see cref="Loop"/> (BlockCpu.Loop.g.cs), which scripts/gen-interp-loop.py makes from this
    /// method: each case its own label, and each ending in a jump by the next form of its own
    /// (one indirect jump the host predicts by what came before, where a switch has one for all).
    /// Edit this, then run the script. refused: it stopped at
    /// an instruction it does not take (_pc its address); else _pc is the next instruction's.
    /// </summary>
    [SkipLocalsInit]
    private long LoopSource(FOp* f, long n)
    {
        // The state in a register: the guest's registers, flags and TLB at offsets of it.
        byte* s = _s;
        ulong* x = (ulong*)(s + L.X);
        ulong t;
        _refused = false;
        while (true)
        {
        Again:
            switch (f->K)
            {
                case K.Nop: break;
                case K.AddI: x[f->A] = x[f->B] + (ulong)f->Imm; break;
                case K.AddI32: x[f->A] = (uint)(x[f->B] + (ulong)f->Imm); break;
                case K.SubI: x[f->A] = x[f->B] - (ulong)f->Imm; break;
                case K.SubI32: x[f->A] = (uint)(x[f->B] - (ulong)f->Imm); break;
                case K.AddsI: { ulong a = x[f->B]; SetF(s, 1 + 2 * 1, a, (ulong)f->Imm); W(x, f->A, a + (ulong)f->Imm); break; }
                case K.AddsI32: { ulong a = x[f->B]; SetF(s, 1 + 2 * 1 + 1, a, (ulong)f->Imm); W(x, f->A, (uint)(a + (ulong)f->Imm)); break; }
                case K.SubsI: { ulong a = x[f->B]; SetF(s, 1, a, (ulong)f->Imm); W(x, f->A, a - (ulong)f->Imm); break; }
                case K.SubsI32: { ulong a = x[f->B]; SetF(s, 2, a, (ulong)f->Imm); W(x, f->A, (uint)(a - (ulong)f->Imm)); break; }
                case K.Const: x[f->A] = (ulong)f->Imm; break;
                case K.MovK: x[f->A] = x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm; break;
                case K.AndI: x[f->A] = R(x, f->B) & (ulong)f->Imm; break;
                case K.AndI32: x[f->A] = (uint)(R(x, f->B) & (ulong)f->Imm); break;
                case K.OrrI: x[f->A] = R(x, f->B) | (ulong)f->Imm; break;
                case K.OrrI32: x[f->A] = (uint)(R(x, f->B) | (ulong)f->Imm); break;
                case K.EorI: x[f->A] = R(x, f->B) ^ (ulong)f->Imm; break;
                case K.EorI32: x[f->A] = (uint)(R(x, f->B) ^ (ulong)f->Imm); break;
                case K.AndsI: { ulong v = R(x, f->B) & (ulong)f->Imm; SetF(s, 1 + 2 * 2, v, 0); W(x, f->A, v); break; }
                case K.AndsI32: { ulong v = (uint)(R(x, f->B) & (ulong)f->Imm); SetF(s, 1 + 2 * 2 + 1, v, 0); W(x, f->A, v); break; }
                case K.AddR: W(x, f->A, R(x, f->B) + Shift(R(x, f->C), f->Imm, true)); break;
                case K.AddR32: W(x, f->A, (uint)(R(x, f->B) + Shift(R(x, f->C), f->Imm, false))); break;
                case K.SubR: W(x, f->A, R(x, f->B) - Shift(R(x, f->C), f->Imm, true)); break;
                case K.SubR32: W(x, f->A, (uint)(R(x, f->B) - Shift(R(x, f->C), f->Imm, false))); break;
                case K.AddsR: { ulong a = R(x, f->B), b = Shift(R(x, f->C), f->Imm, true); SetF(s, 1 + 2 * 1, a, b); W(x, f->A, a + b); break; }
                case K.AddsR32: { ulong a = R(x, f->B), b = (uint)Shift(R(x, f->C), f->Imm, false); SetF(s, 1 + 2 * 1 + 1, a, b); W(x, f->A, (uint)(a + b)); break; }
                case K.SubsR: { ulong a = R(x, f->B), b = Shift(R(x, f->C), f->Imm, true); SetF(s, 1, a, b); W(x, f->A, a - b); break; }
                case K.SubsR32: { ulong a = R(x, f->B), b = (uint)Shift(R(x, f->C), f->Imm, false); SetF(s, 2, a, b); W(x, f->A, (uint)(a - b)); break; }
                case K.AndR: W(x, f->A, R(x, f->B) & (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.AndR32: W(x, f->A, (uint)(R(x, f->B) & (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.OrrR: W(x, f->A, R(x, f->B) | (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.OrrR32: W(x, f->A, (uint)(R(x, f->B) | (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.EorR: W(x, f->A, R(x, f->B) ^ (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.EorR32: W(x, f->A, (uint)(R(x, f->B) ^ (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1)))); break;
                case K.AndsR: { ulong v = R(x, f->B) & (Shift(R(x, f->C), f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); SetF(s, 1 + 2 * 2, v, 0); W(x, f->A, v); break; }
                case K.AndsR32: { ulong v = (uint)(R(x, f->B) & (Shift(R(x, f->C), f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); SetF(s, 1 + 2 * 2 + 1, v, 0); W(x, f->A, v); break; }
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
                case K.Adr: x[f->A] = PcOf(f) + (ulong)f->Imm; break;
                case K.Adrp: x[f->A] = (PcOf(f) & ~0xfffUL) + (ulong)f->Imm; break;
                case K.B:
                {
                    FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                    if (SamePage(f, g)) { f = g; goto Taken; }
                    t = PcOf(f) + (ulong)f->Imm;
                    goto Away;
                }
                case K.Bl:
                {
                    ulong pc = PcOf(f);
                    x[30] = pc + 4;
                    FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                    if (SamePage(f, g)) { f = g; goto Taken; }
                    t = pc + (ulong)f->Imm;
                    goto Away;
                }
                case K.BCond:
                    if (!Cond(f->C)) break;
                    goto Jump;
                case K.Cbz:
                    if (R(x, f->A) != 0) break;
                    goto Jump;
                case K.Cbz32:
                    if ((uint)R(x, f->A) != 0) break;
                    goto Jump;
                case K.Cbnz:
                    if (R(x, f->A) == 0) break;
                    goto Jump;
                case K.Cbnz32:
                    if ((uint)R(x, f->A) == 0) break;
                    goto Jump;
                case K.Tbz:
                    if ((R(x, f->A) >> f->C & 1) != 0) break;
                    goto Jump;
                case K.Tbnz:
                    if ((R(x, f->A) >> f->C & 1) == 0) break;
                    goto Jump;
                case K.Br: t = Untag(R(x, f->B)); goto Away;
                case K.Blr: t = Untag(R(x, f->B)); x[30] = PcOf(f) + 4; goto Away;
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
                case K.Sbfx:
                {
                    int width = (int)(f->Imm & 0xff);
                    long v = (long)(R(x, f->B) >> f->C << (64 - width)) >> (64 - width);
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : (ulong)v;
                    break;
                }
                case K.Csinv: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : ~R(x, f->C)); break;
                case K.Csinv32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : ~R(x, f->C))); break;
                case K.Csneg: W(x, f->A, Cond((int)f->Imm) ? R(x, f->B) : 0 - R(x, f->C)); break;
                case K.Csneg32: W(x, f->A, (uint)(Cond((int)f->Imm) ? R(x, f->B) : 0 - R(x, f->C))); break;
                case K.Madd: W(x, f->A, R(x, (byte)f->Imm) + R(x, f->B) * R(x, f->C)); break;
                case K.Madd32: W(x, f->A, (uint)(R(x, (byte)f->Imm) + R(x, f->B) * R(x, f->C))); break;
                case K.Msub: W(x, f->A, R(x, (byte)f->Imm) - R(x, f->B) * R(x, f->C)); break;
                case K.Msub32: W(x, f->A, (uint)(R(x, (byte)f->Imm) - R(x, f->B) * R(x, f->C))); break;
                case K.LdR:
                case K.StR:
                {
                    int sz = (int)(f->Imm & 0xff);
                    ulong va = x[f->B] + ExtendReg(R(x, f->C), (int)(f->Imm >> 8 & 7), (int)(f->Imm >> 12 & 63));
                    byte* p = At(va, 1 << (sz & 3), f->K == K.StR);
                    if (p == null) goto Refused;
                    if (f->K == K.LdR) W(x, f->A, Load(p, sz));
                    else Store(p, sz, R(x, f->A));
                    break;
                }
                case K.MovK32: x[f->A] = (uint)(x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm); break;
                case K.Ubfiz:
                case K.Sbfiz:
                {
                    int width = (int)(f->Imm & 0xff);
                    ulong v = R(x, f->B);
                    v = f->K == K.Ubfiz ? (width >= 64 ? v : v & ((1UL << width) - 1)) : (ulong)((long)(v << (64 - width)) >> (64 - width));
                    v <<= f->C;
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : v;
                    break;
                }
                case K.Extr:
                {
                    bool sf = (f->Imm >> 8) != 0;
                    int lsb = (int)(f->Imm & 63);
                    ulong lo = R(x, f->C), hi = R(x, f->B);
                    if (!sf) { lo = (uint)lo; hi = (uint)hi; }
                    ulong v = lsb == 0 ? lo : lo >> lsb | hi << ((sf ? 64 : 32) - lsb);
                    W(x, f->A, sf ? v : (uint)v);
                    break;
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
                    break;
                }
                case K.LdX: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 8, false); if (p == null) goto Refused; W(x, f->A, *(ulong*)p); break; }
                case K.LdW: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 4, false); if (p == null) goto Refused; W(x, f->A, *(uint*)p); break; }
                case K.LdH: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 2, false); if (p == null) goto Refused; W(x, f->A, *(ushort*)p); break; }
                case K.LdB: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 1, false); if (p == null) goto Refused; W(x, f->A, *p); break; }
                case K.LdSW: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 4, false); if (p == null) goto Refused; W(x, f->A, (ulong)*(int*)p); break; }
                case K.LdSH: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 2, false); if (p == null) goto Refused; W(x, f->A, (ulong)*(short*)p); break; }
                case K.LdSB: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 1, false); if (p == null) goto Refused; W(x, f->A, (ulong)*(sbyte*)p); break; }
                case K.LdSH32: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 2, false); if (p == null) goto Refused; W(x, f->A, (uint)*(short*)p); break; }
                case K.LdSB32: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 1, false); if (p == null) goto Refused; W(x, f->A, (uint)*(sbyte*)p); break; }
                case K.StX: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 8, true); if (p == null) goto Refused; *(ulong*)p = R(x, f->A); break; }
                case K.StW: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 4, true); if (p == null) goto Refused; *(uint*)p = (uint)R(x, f->A); break; }
                case K.StH: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 2, true); if (p == null) goto Refused; *(ushort*)p = (ushort)R(x, f->A); break; }
                case K.StB: { byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 1, true); if (p == null) goto Refused; *p = (byte)R(x, f->A); break; }
                case K.LdpX:
                {
                    byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 16, false);
                    if (p == null) goto Refused;
                    ulong v0 = *(ulong*)p, v1 = *(ulong*)(p + 8);
                    W(x, f->C, v1);
                    W(x, f->A, v0);
                    break;
                }
                case K.LdpXPost:
                {
                    ulong va = x[f->B];
                    byte* p = Mem(s, va, 16, false);
                    if (p == null) goto Refused;
                    ulong v0 = *(ulong*)p, v1 = *(ulong*)(p + 8);
                    W(x, f->C, v1);
                    W(x, f->A, v0);
                    x[f->B] = va + (ulong)f->Imm;
                    break;
                }
                case K.StpX:
                {
                    byte* p = Mem(s, x[f->B] + (ulong)f->Imm, 16, true);
                    if (p == null) goto Refused;
                    *(ulong*)p = R(x, f->A);
                    *(ulong*)(p + 8) = R(x, f->C);
                    break;
                }
                case K.StpXPre:
                {
                    ulong va = x[f->B] + (ulong)f->Imm;
                    byte* p = Mem(s, va, 16, true);
                    if (p == null) goto Refused;
                    *(ulong*)p = R(x, f->A);
                    *(ulong*)(p + 8) = R(x, f->C);
                    x[f->B] = va;
                    break;
                }
                case K.MovR: W(x, f->A, R(x, f->C)); break;
                case K.MovR32: W(x, f->A, (uint)R(x, f->C)); break;
                case K.AddR0: W(x, f->A, R(x, f->B) + R(x, f->C)); break;
                case K.AddR320: W(x, f->A, (uint)(R(x, f->B) + R(x, f->C))); break;
                case K.SubR0: W(x, f->A, R(x, f->B) - R(x, f->C)); break;
                case K.SubR320: W(x, f->A, (uint)(R(x, f->B) - R(x, f->C))); break;
                case K.SubsR0: { ulong a = R(x, f->B), b = R(x, f->C); SetF(s, 1, a, b); W(x, f->A, a - b); break; }
                case K.SubsR320: { ulong a = R(x, f->B), b = (uint)R(x, f->C); SetF(s, 2, a, b); W(x, f->A, (uint)(a - b)); break; }
                case K.LdRX: { byte* p = Mem(s, x[f->B] + (R(x, f->C) << (int)f->Imm), 8, false); if (p == null) goto Refused; W(x, f->A, *(ulong*)p); break; }
                case K.LdRW: { byte* p = Mem(s, x[f->B] + (R(x, f->C) << (int)f->Imm), 4, false); if (p == null) goto Refused; W(x, f->A, *(uint*)p); break; }
                case K.LdRB: { byte* p = Mem(s, x[f->B] + R(x, f->C), 1, false); if (p == null) goto Refused; W(x, f->A, *p); break; }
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
                    break;
                }
                case K.Ccmp:
                {
                    long m = f->Imm;
                    bool sf = (m >> 10 & 1) != 0;
                    if (Cond((int)(m & 15)))
                    {
                        ulong a = R(x, f->B), b = (m >> 9 & 1) != 0 ? f->C : R(x, f->C);
                        if (!sf) { a = (uint)a; b = (uint)b; }
                        SetF(s, 1 + 2 * ((m >> 8 & 1) != 0 ? 0 : 1) + (sf ? 0 : 1), a, b);
                    }
                    else
                    {
                        *(uint*)(s + L.Nzcv) = (uint)(m >> 4 & 15) << 28;
                        *(int*)(s + L.FlagKind) = 0;
                    }
                    break;
                }
                case K.End: t = _pageVa + PageSize; goto Next;
                case K.Slow:
                {
                    // Not made yet (or no form takes it): made from its word, or run by Step.
                    uint w = *(uint*)(((nint)f >> 2) + _bias);
                    if (f->W != w || w == 0)
                    {
                        Refill(f, w);
                        Specialize(f);
                        if (f->K != K.Slow) goto Again;
                    }
                    int r = SlowStep(w, x, PcOf(f));
                    if (r == 0) goto Refused;
                    if (r == 2)
                    {
                        t = _pc;
                        goto Away;
                    }
                    break;
                }
                default:
                {
                    int r = Rare(f, x);
                    if (r == 0) goto Refused;
                    if (r == 2)
                    {
                        t = _pc;
                        goto Away;
                    }
                    break;
                }
            }
            // On to the next instruction: the next form (the end's, at the end of the page).
            f++;
            if (--n == 0) break;
            continue;
        Jump:
            {
                // A conditional branch taken: within the page, the form at its offset.
                FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                if (SamePage(f, g))
                {
                    f = g;
                    goto Taken;
                }
                t = PcOf(f) + (ulong)f->Imm;
            }
        Away:
            n--;
        Next:
            f = Far(t);
            if (f == null) return n;
            if (n == 0) return 0;
            continue;
        Taken:
            if (--n == 0) break;
            continue;
        Refused:
            _pc = PcOf(f);
            _refused = true;
            return n;
        }
        _pc = PcOf(f);
        return 0;
    }
}
