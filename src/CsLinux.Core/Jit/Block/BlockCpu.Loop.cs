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

    /// <summary>How far past its n the loop may run: a page of instructions with no branch, and one.</summary>
    private const int Overrun = 1025;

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
            // What it ran past the budget is spent, as native code's (BlockCpu.Run): the slice is over.
            ulong ran = (ulong)(n - rest);
            left = ran >= left ? 0 : left - ran;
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
    private static int SlotOf(ulong lin) => (int)((lin >> 12) * 0x9E3779B97F4A7C15UL >> (64 - SlotBits)) & ~1;

    /// <summary>
    /// The slot that holds the page at lin, or -1: a page may be in either slot of its pair (two
    /// ways), so that two pages whose numbers hash alike both keep their forms.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SlotHolding(ulong lin)
    {
        int slot = SlotOf(lin);
        if (_slotLin![slot] == lin) return slot;
        if (_slotLin[slot + 1] == lin) return slot + 1;
        return -1;
    }

    /// <summary>When each slot was last taken or entered by <see cref="EnterPage"/>: the older of a pair goes.</summary>
    private readonly ulong[]? _slotUsed;
    private ulong _slotTick;

    private FOp* Ops(int slot) => (FOp*)((byte*)_slots + ((nint)slot << 15));

    /// <summary>The form of the instruction at pc, in its page's slot (taken if it held another page); false where the fetch faults.</summary>
    private bool EnterPage(ulong cpu, ulong pc, ref FOp* f, ref nint bias)
    {
        if (!FetchPage(cpu, pc, out ulong lin)) return false;
        int slot = SlotHolding(lin);
        bool taken = slot < 0;
        if (taken)
        {
            slot = SlotOf(lin);
            if (_slotUsed![slot + 1] < _slotUsed[slot]) slot++;
        }
        _slotUsed![slot] = ++_slotTick;
        FOp* fpage = Ops(slot);
        if (taken)
        {
            // Zeros: forms not made yet. The page's write entries go: its stores come by Fill.
            NativeMemory.Clear(fpage, OpsBytes);
            fpage[1024] = new FOp { K = K.End };
            new ReadOnlySpan<uint>((uint*)(_base + lin), 1024).CopyTo(new Span<uint>(WordsOf(fpage), 1024));
            if (_slotLin[slot] != InvalidTag) _hitGen++;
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

    /// <summary>
    /// Unmakes the forms whose words are no longer theirs. The slot keeps the word each form was
    /// made from (<see cref="WordsOf"/>, the page's words as of its last check, and each form's
    /// own word as it is made), so that a page whose words are all as they were is told by one
    /// comparison of 4 KiB rather than form by form.
    /// </summary>
    private static void CheckOps(FOp* ops, uint* words)
    {
        var kept = new Span<uint>(WordsOf(ops), 1024);
        var now = new ReadOnlySpan<uint>(words, 1024);
        if (now.SequenceEqual(kept)) return;
        for (int i = 0; i < 1024; i++)
            if (ops[i].W != words[i] && (ops[i].W | ops[i].K) != 0) ops[i] = default;
        now.CopyTo(kept);
    }

    /// <summary>The slot's words, past its forms and the end's: for each form made, the word it was made from.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint* WordsOf(FOp* ops) => (uint*)((byte*)ops + OpsBytes + 64);

    /// <summary>Notes the word the form at f (in a slot) was made from.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Made(FOp* f, uint w) =>
        WordsOf((FOp*)((nint)f & ~(nint)(SlotBytes - 1)))[((nint)f & (SlotBytes - 1)) >> 4] = w;

    /// <summary>
    /// Has the compare or test at f run the B.cond after it too, where there is one in the page:
    /// that form made now (the B.cond's own, which runs it where something jumps to it), and
    /// looked at by the compare's each run (a form unmade or made again from another word is
    /// no B.cond's: the compare then runs alone, the next form after it).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Fuse(FOp* f)
    {
        if ((((nint)f & (SlotBytes - 1)) >> 4) >= 1023) return;
        FOp* nx = f + 1;
        uint w = *(uint*)(((nint)nx >> 2) + _bias);
        if ((w & 0xff000010) != 0x54000000) return;
        if (nx->W != w || nx->K == K.Slow)
        {
            Refill(nx, w);
            Made(nx, w);
            Specialize(nx);
        }
        if (nx->K != K.BCond) return;
        f->K = f->K switch
        {
            K.SubsI => K.SubsIBc, K.SubsI32 => K.SubsI32Bc, K.SubsR0 => K.SubsRBc, K.SubsR320 => K.SubsR32Bc,
            K.AndsI => K.AndsIBc, K.AndsI32 => K.AndsI32Bc,
            K.AddsI => K.AddsIBc, K.AddsI32 => K.AddsI32Bc, K.AddsR => K.AddsRBc, _ => K.AddsR32Bc,
        };
    }

    /// <summary>
    /// A store of bytes at va (in the page at lin) of the loop or kwemu: unmakes the forms it
    /// writes over; true if the page has forms (its write entry stays out of the TLB).
    /// </summary>
    private bool StoreOps(ulong lin, ulong va, int bytes)
    {
        int slot = SlotHolding(lin);
        if (slot < 0) return false;
        FOp* ops = Ops(slot);
        uint first = (uint)(va & 0xfff) >> 2, last = (uint)Math.Min((va & 0xfff) + (ulong)bytes - 1, 0xfff) >> 2;
        for (uint i = first; i <= last; i++) ops[i] = default;
        return true;
    }

    /// <summary>Unmakes all of a page's forms (IC IVAU).</summary>
    private void DropOps(ulong lin)
    {
        int slot = SlotHolding(lin);
        if (slot >= 0) NativeMemory.Clear(Ops(slot), OpsBytes);
    }

    /// <summary>
    /// The loop's own forms for the first tier's (<see cref="K.LdX"/> and on), with the zero
    /// register as a source at <see cref="ZeroReg"/> and as a destination at <see cref="SinkReg"/>
    /// (so the loop reads and writes its registers without a test for it).
    /// </summary>
    private static void Specialize(FOp* f)
    {
        SpecializeKind(f);
        byte roles = s_roles[f->K];
        if (roles == 0) return;
        if (f->A == Zr) f->A = (roles & RoleADst) != 0 ? SinkReg : (roles & RoleASrc) != 0 ? ZeroReg : Zr;
        if (f->B == Zr && (roles & RoleBSrc) != 0) f->B = ZeroReg;
        if (f->C == Zr) f->C = (roles & RoleCDst) != 0 ? SinkReg : (roles & RoleCSrc) != 0 ? ZeroReg : Zr;
    }

    /// <summary>
    /// x[ZeroReg] (a word of the state nothing writes) is zero; x[SinkReg] the next word, which
    /// nothing reads: where the loop's forms have the zero register.
    /// </summary>
    internal const byte ZeroReg = (L.LoopZero - L.X) / 8, SinkReg = ZeroReg + 1;

    private const byte RoleADst = 1, RoleASrc = 2, RoleBSrc = 4, RoleCSrc = 8, RoleCDst = 16;

    /// <summary>What the loop's forms' A, B and C are where they name a register (none: the form keeps the zero register as it is).</summary>
    private static readonly byte[] s_roles = Roles();

    private static byte[] Roles()
    {
        var r = new byte[256];
        void Set(byte roles, params byte[] ks) { foreach (byte k in ks) r[k] = roles; }
        const byte DB = RoleADst | RoleBSrc, DBC = DB | RoleCSrc;
        Set(DB, K.AddI, K.AddI32, K.SubI, K.SubI32, K.AddsI, K.AddsI32, K.SubsI, K.SubsI32,
            K.AndI, K.AndI32, K.OrrI, K.OrrI32, K.EorI, K.EorI32, K.AndsI, K.AndsI32,
            K.Lsr, K.Lsr32, K.Asr, K.Asr32, K.Lsl, K.Lsl32, K.Ubfx, K.Sbfx, K.Ubfiz, K.Sbfiz);
        Set(RoleADst, K.Const, K.MovK, K.MovK32, K.Adr, K.Adrp);
        Set(DBC, K.AddR, K.AddR32, K.SubR, K.SubR32, K.AddsR, K.AddsR32, K.SubsR, K.SubsR32,
            K.AndR, K.AndR32, K.OrrR, K.OrrR32, K.EorR, K.EorR32, K.AndsR, K.AndsR32,
            K.Csel, K.Csel32, K.Csinc, K.Csinc32, K.Csinv, K.Csinv32, K.Csneg, K.Csneg32,
            K.Madd, K.Madd32, K.Msub, K.Msub32, K.Extr, K.MulL, K.Dp2,
            K.MovR, K.MovR32, K.AddR0, K.AddR320, K.SubR0, K.SubR320, K.SubsR0, K.SubsR320,
            K.LdR, K.LdRX, K.LdRW, K.LdRB);
        Set(DBC, K.LdRXU, K.LdRXS, K.LdRWU, K.LdRWS, K.LdRH, K.LdRHU, K.LdRHS, K.LdRBU, K.LdRBS);
        Set(RoleASrc | RoleBSrc | RoleCSrc, K.StRX, K.StRXU, K.StRXS, K.StRW, K.StRWU, K.StRWS, K.StRH, K.StRHU, K.StRHS, K.StRB, K.StRBU, K.StRBS);
        Set(RoleASrc, K.Cbz, K.Cbz32, K.Cbnz, K.Cbnz32, K.Tbz, K.Tbnz);
        Set(RoleBSrc, K.Br, K.Blr);
        Set(DB, K.UbfxM, K.LdXPost, K.LdWPost, K.LdBPost, K.SubsIBc, K.SubsI32Bc, K.AndsIBc, K.AndsI32Bc);
        Set(DBC, K.SubsRBc, K.SubsR32Bc);
        Set(DBC, K.AndRLsl, K.AndRLsl32, K.AndRLsr, K.AndRLsr32, K.AndRAsr, K.AndRAsr32, K.AndRRor, K.AndRRor32, K.OrrRLsl, K.OrrRLsl32, K.OrrRLsr, K.OrrRLsr32, K.OrrRAsr, K.OrrRAsr32, K.OrrRRor, K.OrrRRor32, K.EorRLsl, K.EorRLsl32, K.EorRLsr, K.EorRLsr32, K.EorRAsr, K.EorRAsr32, K.EorRRor, K.EorRRor32, K.AddRLsl, K.AddRLsl32, K.SubRLsl, K.SubRLsl32, K.RorI, K.RorI32);
        Set(DBC, K.LslV, K.LslV32, K.LsrV, K.LsrV32, K.AsrV, K.AsrV32);
        Set(DB, K.Ld, K.LdPre, K.LdPost, K.LdX, K.LdW, K.LdH, K.LdB, K.LdSW, K.LdSH, K.LdSB, K.LdSH32, K.LdSB32);
        Set(RoleASrc | RoleBSrc, K.St, K.StPre, K.StPost, K.StX, K.StW, K.StH, K.StB);
        Set(RoleASrc | RoleBSrc | RoleCSrc, K.StR, K.Stp, K.StpPre, K.StpPost, K.StpX, K.StpXPre);
        Set(DB | RoleCDst, K.Ldp, K.LdpPre, K.LdpPost, K.LdpX, K.LdpXPost);
        return r;
    }

    /// <summary>The logical register forms by the shift's type (LSL, LSR, ASR, ROR).</summary>
    private static readonly byte[] s_andR = [K.AndRLsl, K.AndRLsr, K.AndRAsr, K.AndRRor], s_andR32 = [K.AndRLsl32, K.AndRLsr32, K.AndRAsr32, K.AndRRor32],
        s_orrR = [K.OrrRLsl, K.OrrRLsr, K.OrrRAsr, K.OrrRRor], s_orrR32 = [K.OrrRLsl32, K.OrrRLsr32, K.OrrRAsr32, K.OrrRRor32],
        s_eorR = [K.EorRLsl, K.EorRLsr, K.EorRAsr, K.EorRRor], s_eorR32 = [K.EorRLsl32, K.EorRLsr32, K.EorRAsr32, K.EorRRor32];

    /// <summary>Loads and stores at a register's offset by size (X, W, H, B) and option (LSL, UXTW, SXTW).</summary>
    private static readonly byte[] s_ldR = [K.LdRX, K.LdRXU, K.LdRXS, K.LdRW, K.LdRWU, K.LdRWS, K.LdRH, K.LdRHU, K.LdRHS, K.LdRB, K.LdRBU, K.LdRBS],
        s_stR = [K.StRX, K.StRXU, K.StRXS, K.StRW, K.StRWU, K.StRWS, K.StRH, K.StRHU, K.StRHS, K.StRB, K.StRBU, K.StRBS];

    private static void SpecializeKind(FOp* f)
    {
        long imm = f->Imm >> 8;
        int sz = (int)(f->Imm & 0xff);
        byte k0 = f->K;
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
            case K.AndR or K.AndR32 or K.OrrR or K.OrrR32 or K.EorR or K.EorR32 when (f->Imm >> 16 & 1) == 0:
            {
                // Not inverted: a form of the shift's type, Imm its amount.
                int type = (int)(f->Imm >> 8) & 3;
                f->K = f->K switch
                {
                    K.AndR => s_andR[type], K.AndR32 => s_andR32[type], K.OrrR => s_orrR[type],
                    K.OrrR32 => s_orrR32[type], K.EorR => s_eorR[type], _ => s_eorR32[type],
                };
                f->Imm &= 63;
                return;
            }
            case K.AddR when ((f->Imm >> 8) & 3) == 0: f->K = K.AddRLsl; f->Imm &= 63; return;
            case K.AddR32 when ((f->Imm >> 8) & 3) == 0: f->K = K.AddRLsl32; f->Imm &= 63; return;
            case K.SubR when ((f->Imm >> 8) & 3) == 0: f->K = K.SubRLsl; f->Imm &= 63; return;
            case K.SubR32 when ((f->Imm >> 8) & 3) == 0: f->K = K.SubRLsl32; f->Imm &= 63; return;
            case K.Extr when f->B == f->C:
                // ROR (immediate): EXTR of one register.
                f->K = (f->Imm >> 8) != 0 ? K.RorI : K.RorI32;
                f->Imm &= 63;
                return;
            case K.BCond:
            {
                // Its conditions' NZCV mask in A (low byte) and B, for a compare that runs it (Fuse).
                ushort mask = f->C >= 14 ? (ushort)0xffff : s_conds[f->C];
                f->A = (byte)mask;
                f->B = (byte)(mask >> 8);
                return;
            }
            case K.VSt when (f->Imm & 7) == 4: f->K = K.VStQ; return;
            case K.VStp when (f->Imm & 7) == 4: f->K = K.VStpQ; return;
            case K.VLd when (f->Imm & 7) is 3 or 4: f->K = (f->Imm & 7) == 4 ? K.VLdQ : K.VLdD; return;
            case K.VLdp when (f->Imm & 7) is 3 or 4: f->K = (f->Imm & 7) == 4 ? K.VLdpQ : K.VLdpD; return;
            case K.Ubfx:
                f->K = K.UbfxM;
                f->Imm = f->Imm >= 64 ? -1 : (long)((1UL << (int)f->Imm) - 1);
                return;
            case K.Dp2:
            {
                bool sf = (f->Imm >> 8) != 0;
                f->K = (f->Imm & 0x3f) switch
                {
                    8 => sf ? K.LslV : K.LslV32,
                    9 => sf ? K.LsrV : K.LsrV32,
                    10 => sf ? K.AsrV : K.AsrV32,
                    _ => K.Dp2,
                };
                return;
            }
            case K.LdPost:
                f->K = sz switch { 3 => K.LdXPost, 2 => K.LdWPost, 0 => K.LdBPost, _ => K.LdPost };
                break;
            case K.LdR or K.StR:
            {
                // Bits 8-10 the option (LSL/UXTX or SXTX, UXTW, SXTW), 12-17 the shift (0 or the
                // size): a form of each size (no sign extension) and option, Imm the shift.
                int option = (int)(f->Imm >> 8 & 7), amount = (int)(f->Imm >> 12 & 63);
                int o = option switch { 3 or 7 => 0, 2 => 1, 6 => 2, _ => -1 };
                if (o < 0 || sz > 3) return;
                f->K = (f->K == K.LdR ? s_ldR : s_stR)[(3 - sz) * 3 + o];
                f->Imm = amount;
                return;
            }
            default: return;
        }
        // A load or store of one size: Imm the offset alone.
        if (f->K != k0) f->Imm = imm;
    }

    /// <summary>
    /// The loop's own form for an instruction <see cref="Prepare"/> gives none and <see cref="Step"/>
    /// would run (by its decoding, which <see cref="Refill"/> left in the table); K.Slow where none fits.
    /// </summary>
    private void LoopOnly(FOp* f, uint w)
    {
        ref Insn d = ref _decoded[(int)((w * 0x9E3779B1u) >> (32 - DecodedBits))];
        if (d.W != w) return;
        byte rd = (byte)(w & 31), rn = (byte)(w >> 5 & 31);
        byte dst = rd == 31 ? SinkReg : rd, src = rn == 31 ? ZeroReg : rn;
        bool sf = (w >> 31) != 0;
        switch (d.Op)
        {
            case Op.DataProc1:
                f->K = (w >> 10 & 63, sf) switch
                {
                    (0, true) => K.Rbit,
                    (0, false) => K.Rbit32,
                    (2, false) => K.Rev32,
                    (3, true) => K.Rev,
                    (4, true) => K.Clz,
                    (4, false) => K.Clz32,
                    _ => K.Slow,
                };
                if (f->K != K.Slow) (f->A, f->B) = (dst, src);
                return;
            case Op.Bitfield when (w >> 29 & 3) == 1 && rd != 31:
            {
                // BFM: rd keeps the bits outside wmask & tmask, the rest from rn rotated right.
                uint immr = w >> 16 & 63, imms = w >> 10 & 63;
                if (!BitMasks(w >> 22 & 1, imms, immr, false, sf ? 64 : 32, out ulong wmask, out ulong tmask)) return;
                f->K = sf ? K.Bfm : K.Bfm32;
                (f->A, f->B, f->C) = (rd, src, (byte)immr);
                f->Imm = (long)(wmask & tmask);
                return;
            }
            case Op.Mrs when d.Sys == 4:
                f->K = K.MrsFpcr;
                f->A = d.Rt == 31 ? SinkReg : (byte)d.Rt;
                return;
            case Op.Mrs when d.Sys == 1:
                f->K = K.MrsTpidr;
                f->A = d.Rt == 31 ? SinkReg : (byte)d.Rt;
                return;
            case Op.LoadStore when !d.Simd && d.Size >= 2 && d.Excl is 1 or 2:
            {
                // LDAR, STLR (and LDAPR), LDXR, LDAXR, STXR, STLXR of X and W: A the register
                // loaded or stored, B the base (31: sp), C the status register of a store.
                bool x64 = d.Size == 3;
                f->K = (d.Excl, d.Load) switch
                {
                    (2, true) => x64 ? K.LdarX : K.LdarW,
                    (2, false) => x64 ? K.StlrX : K.StlrW,
                    (1, true) => x64 ? K.LdxrX : K.LdxrW,
                    _ => x64 ? K.StxrX : K.StxrW,
                };
                f->A = d.Rt == 31 ? (d.Load ? SinkReg : ZeroReg) : (byte)d.Rt;
                f->B = (byte)d.Rn;
                f->C = d.Rs == 31 ? SinkReg : (byte)d.Rs;
                return;
            }
            case Op.LoadStore when d.Mode == Mode.Literal && !d.Simd && d.Sext == 0:
                // LDR (literal) of X and W: Imm the offset from the instruction.
                f->K = d.Size == 3 ? K.LdLitX : K.LdLitW;
                f->A = dst;
                f->Imm = d.Off;
                return;
            case Op.Simd:
                switch (d.Sop)
                {
                    case SimdOp.FmovFrom:
                        f->K = d.Index == 1 ? K.FmovFromHi : d.Esize == 4 ? K.FmovFromS : K.FmovFromD;
                        (f->A, f->B) = (dst, rn);
                        return;
                    case SimdOp.FmovTo:
                        f->K = d.Index == 1 ? K.FmovToHi : d.Esize == 4 ? K.FmovToS : K.FmovToD;
                        (f->A, f->B) = (rd, src);
                        return;
                    case SimdOp.MovImm when d.Mode2 == 0:
                        f->K = K.VMovI;
                        (f->A, f->C) = (rd, (byte)(d.Q ? 1 : 0));
                        f->Imm = (long)d.Const;
                        return;
                    case SimdOp.DupGen:
                        f->K = K.VDup;
                        (f->A, f->B, f->C) = (rd, src, (byte)(d.Esize | (d.Q ? 16 : 0)));
                        return;
                }
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetF(byte* s, int kind, ulong a, ulong b)
    {
        *(ulong*)(s + L.FlagA) = a;
        *(ulong*)(s + L.FlagB) = b;
        *(int*)(s + L.FlagKind) = kind;
    }

    /// <summary>
    /// The TLB entry of va (its write one for a store), indexed by the page of an access's first
    /// byte: it holds the access where its tag is the page of the last (an access across pages
    /// misses). Else the second way's (as native code looks there), else <see cref="MemMiss"/>.
    /// </summary>
    /// <summary>The second way's entry, from the first's (in words).</summary>
    private const int Way2 = (L.Tlb2 - L.Tlb) / 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong* TlbOf(byte* s, ulong va, bool write) =>
        (ulong*)(s + L.Tlb + (int)((va >> 12) & (L.TlbSets - 1)) * L.TlbEntry + (write ? 16 : 0));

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

    /// <summary>Where the branch of a form went to in another page last time: its form there and that page's bias, while <see cref="_hitGen"/> is the same.</summary>
    private struct Link
    {
        public FOp* Ops;
        public ulong Pc, Gen;
        public nint Bias;
    }

    /// <summary>The forms' <see cref="Link"/>s, one for each form of each slot (32 bytes for each 16 of the slots).</summary>
    private readonly Link* _links;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Link* LinkOf(FOp* f) => (Link*)((byte*)_links + (((byte*)f - (byte*)_slots) << 1));

    /// <summary>
    /// Bumped at each flush of the TLB (with <see cref="_opsFlushes"/>) and where a slot is given
    /// another page: the forms' <see cref="Link"/>s hold while it is the same.
    /// </summary>
    private ulong _hitGen = 1;

    /// <summary>The form at t in another page, for the branch at f: where it went last time (its <see cref="Link"/>), else <see cref="Near"/>. Out of the loop, which it leaves as it is.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private FOp* Hop(FOp* f, ulong t)
    {
        Link* l = LinkOf(f);
        if (l->Pc == t && l->Gen == _hitGen)
        {
            _pageVa = t & ~0xfffUL;
            _bias = l->Bias;
            return l->Ops;
        }
        FOp* g = Near(t);
        if (g != null) *l = new Link { Ops = g, Pc = t, Gen = _hitGen, Bias = _bias };
        return g;
    }

    /// <summary>A page the loop went to, for going there again without the look-ups of <see cref="Far"/>: true while its flushes and slot are the same.</summary>
    private struct PageHit
    {
        public ulong Vpn, Flushes, OpsFlushes, Lin;
        public nint Bias;
        public FOp* Ops;
        public int Slot;
    }

    private const int Hits = 256;

    /// <summary>The pages the loop went to, by virtual page number.</summary>
    private PageHit[]? _hits;

    /// <summary>The form at t, in another page: <see cref="Far"/> but for the pages it went to before.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private FOp* Near(ulong t)
    {
        ulong vpn = t >> 12;
        ref PageHit h = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_hits!), (int)(vpn & (Hits - 1)));
        if (h.Vpn == vpn && h.Flushes == _flushes && h.OpsFlushes == _opsFlushes && (t & 3) == 0
            && Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_slotLin!), h.Slot) == h.Lin)
        {
            _pageVa = t & ~0xfffUL;
            _bias = h.Bias;
            return h.Ops + (int)((t & 0xfff) >> 2);
        }
        return Far(t);
    }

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
        ulong vpn = t >> 12;
        ref PageHit h = ref _hits![(int)(vpn & (Hits - 1))];
        FOp* ops = (FOp*)((nint)f & ~(nint)(SlotBytes - 1));
        int slot = (int)(((byte*)ops - (byte*)_slots) >> 15);
        h = new PageHit { Vpn = vpn, Flushes = _flushes, OpsFlushes = _opsFlushes, Lin = _slotLin![slot], Bias = bias, Ops = ops, Slot = slot };
        return f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong PcOf(FOp* f) => _pageVa + (ulong)(((nint)f & 0x7ff0) >> 2);

    /// <summary>The instructions from a to b (forms of one page, b not before a).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Run(FOp* a, FOp* b) => (long)((ulong)((nint)b - (nint)a) >> 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SamePage(FOp* a, FOp* b) => (((nint)a ^ (nint)b) & ~(nint)0x3fff) == 0;

    /// <summary>
    /// CSLINUX_INTERP_THREADED=0: <see cref="LoopSource"/> runs instead of <see cref="Loop"/>, to compare.
    /// </summary>
    private static readonly bool s_threaded = Environment.GetEnvironmentVariable("CSLINUX_INTERP_THREADED") != "0";

    /// <summary>
    /// Runs from f for n instructions and up to <see cref="Overrun"/> more (it counts them at the
    /// branches and stops that end each run of them): the instructions left of n, below zero
    /// where it ran past. The source of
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
        // The form the run of instructions not counted yet starts at (in the state: read and
        // written at branches only, it would take a register the forms want).
        *(FOp**)(s + L.LoopSeg) = f;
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
                case K.AddsI: { ulong a = x[f->B]; SetF(s, 1 + 2 * 1, a, (ulong)f->Imm); x[f->A] = a + (ulong)f->Imm; break; }
                case K.AddsI32: { ulong a = x[f->B]; SetF(s, 1 + 2 * 1 + 1, a, (ulong)f->Imm); x[f->A] = (uint)(a + (ulong)f->Imm); break; }
                case K.SubsI: { ulong a = x[f->B]; SetF(s, 1, a, (ulong)f->Imm); x[f->A] = a - (ulong)f->Imm; break; }
                case K.SubsI32: { ulong a = x[f->B]; SetF(s, 2, a, (ulong)f->Imm); x[f->A] = (uint)(a - (ulong)f->Imm); break; }
                case K.Const: x[f->A] = (ulong)f->Imm; break;
                case K.MovK: x[f->A] = x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm; break;
                case K.AndI: x[f->A] = x[f->B] & (ulong)f->Imm; break;
                case K.AndI32: x[f->A] = (uint)(x[f->B] & (ulong)f->Imm); break;
                case K.OrrI: x[f->A] = x[f->B] | (ulong)f->Imm; break;
                case K.OrrI32: x[f->A] = (uint)(x[f->B] | (ulong)f->Imm); break;
                case K.EorI: x[f->A] = x[f->B] ^ (ulong)f->Imm; break;
                case K.EorI32: x[f->A] = (uint)(x[f->B] ^ (ulong)f->Imm); break;
                case K.AndsI: { ulong v = x[f->B] & (ulong)f->Imm; SetF(s, 1 + 2 * 2, v, 0); x[f->A] = v; break; }
                case K.AndsI32: { ulong v = (uint)(x[f->B] & (ulong)f->Imm); SetF(s, 1 + 2 * 2 + 1, v, 0); x[f->A] = v; break; }
                case K.AddR: x[f->A] = x[f->B] + Shift(x[f->C], f->Imm, true); break;
                case K.AddR32: x[f->A] = (uint)(x[f->B] + Shift(x[f->C], f->Imm, false)); break;
                case K.SubR: x[f->A] = x[f->B] - Shift(x[f->C], f->Imm, true); break;
                case K.SubR32: x[f->A] = (uint)(x[f->B] - Shift(x[f->C], f->Imm, false)); break;
                case K.AddsR: { ulong a = x[f->B], b = Shift(x[f->C], f->Imm, true); SetF(s, 1 + 2 * 1, a, b); x[f->A] = a + b; break; }
                case K.AddsR32: { ulong a = x[f->B], b = (uint)Shift(x[f->C], f->Imm, false); SetF(s, 1 + 2 * 1 + 1, a, b); x[f->A] = (uint)(a + b); break; }
                case K.SubsR: { ulong a = x[f->B], b = Shift(x[f->C], f->Imm, true); SetF(s, 1, a, b); x[f->A] = a - b; break; }
                case K.SubsR32: { ulong a = x[f->B], b = (uint)Shift(x[f->C], f->Imm, false); SetF(s, 2, a, b); x[f->A] = (uint)(a - b); break; }
                case K.AndR: x[f->A] = x[f->B] & (Shift(x[f->C], f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); break;
                case K.AndR32: x[f->A] = (uint)(x[f->B] & (Shift(x[f->C], f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.OrrR: x[f->A] = x[f->B] | (Shift(x[f->C], f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); break;
                case K.OrrR32: x[f->A] = (uint)(x[f->B] | (Shift(x[f->C], f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.EorR: x[f->A] = x[f->B] ^ (Shift(x[f->C], f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); break;
                case K.EorR32: x[f->A] = (uint)(x[f->B] ^ (Shift(x[f->C], f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); break;
                case K.AndsR: { ulong v = x[f->B] & (Shift(x[f->C], f->Imm, true) ^ (ulong)-(f->Imm >> 16 & 1)); SetF(s, 1 + 2 * 2, v, 0); x[f->A] = v; break; }
                case K.AndsR32: { ulong v = (uint)(x[f->B] & (Shift(x[f->C], f->Imm, false) ^ (ulong)-(f->Imm >> 16 & 1))); SetF(s, 1 + 2 * 2 + 1, v, 0); x[f->A] = v; break; }
                case K.Lsr: x[f->A] = x[f->B] >> f->C; break;
                case K.Lsr32: x[f->A] = (uint)x[f->B] >> f->C; break;
                case K.Asr: x[f->A] = (ulong)((long)x[f->B] >> f->C); break;
                case K.Asr32: x[f->A] = (uint)((int)x[f->B] >> f->C); break;
                case K.Lsl: x[f->A] = x[f->B] << f->C; break;
                case K.Lsl32: x[f->A] = (uint)(x[f->B] << f->C); break;
                case K.Ubfx:
                {
                    int width = (int)f->Imm;
                    ulong v = x[f->B] >> f->C;
                    x[f->A] = width >= 64 ? v : v & ((1UL << width) - 1);
                    break;
                }
                case K.Adr: x[f->A] = PcOf(f) + (ulong)f->Imm; break;
                case K.Adrp: x[f->A] = (PcOf(f) & ~0xfffUL) + (ulong)f->Imm; break;
                case K.B:
                {
                    FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                    if (SamePage(f, g)) { n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1; f = g; *(FOp**)(s + L.LoopSeg) = g; goto Taken; }
                    t = PcOf(f) + (ulong)f->Imm;
                    goto Away;
                }
                case K.Bl:
                {
                    ulong pc = PcOf(f);
                    x[30] = pc + 4;
                    FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                    if (SamePage(f, g)) { n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1; f = g; *(FOp**)(s + L.LoopSeg) = g; goto Taken; }
                    t = pc + (ulong)f->Imm;
                    goto Away;
                }
                case K.BCond:
                    if (!Cond(f->C)) break;
                    goto Jump;
                case K.Cbz:
                    if (x[f->A] != 0) break;
                    goto Jump;
                case K.Cbz32:
                    if ((uint)x[f->A] != 0) break;
                    goto Jump;
                case K.Cbnz:
                    if (x[f->A] == 0) break;
                    goto Jump;
                case K.Cbnz32:
                    if ((uint)x[f->A] == 0) break;
                    goto Jump;
                case K.Tbz:
                    if ((x[f->A] >> f->C & 1) != 0) break;
                    goto Jump;
                case K.Tbnz:
                    if ((x[f->A] >> f->C & 1) == 0) break;
                    goto Jump;
                case K.Br:
                {
                    t = Untag(x[f->B]);
                    if (((t ^ _pageVa) >> 12) != 0 || (t & 3) != 0) goto Away;
                    // Within the page (a return to the caller's page): its form, without a look-up.
                    FOp* g = (FOp*)((nint)f & ~(nint)(SlotBytes - 1)) + (int)((t & 0xfff) >> 2);
                    n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1;
                    f = g; *(FOp**)(s + L.LoopSeg) = g;
                    goto Taken;
                }
                case K.Blr:
                {
                    t = Untag(x[f->B]);
                    x[30] = PcOf(f) + 4;
                    if (((t ^ _pageVa) >> 12) != 0 || (t & 3) != 0) goto Away;
                    FOp* g = (FOp*)((nint)f & ~(nint)(SlotBytes - 1)) + (int)((t & 0xfff) >> 2);
                    n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1;
                    f = g; *(FOp**)(s + L.LoopSeg) = g;
                    goto Taken;
                }
                case K.Csel: x[f->A] = Cond((int)f->Imm) ? x[f->B] : x[f->C]; break;
                case K.Csel32: x[f->A] = (uint)(Cond((int)f->Imm) ? x[f->B] : x[f->C]); break;
                case K.Csinc: x[f->A] = Cond((int)f->Imm) ? x[f->B] : x[f->C] + 1; break;
                case K.Csinc32: x[f->A] = (uint)(Cond((int)f->Imm) ? x[f->B] : x[f->C] + 1); break;
                case K.Ld:
                case K.LdPre:
                case K.LdPost:
                {
                    int sz = (int)(f->Imm & 0xff);
                    long imm = f->Imm >> 8;
                    ulong b = x[f->B], va = f->K == K.LdPost ? b : b + (ulong)imm;
                    byte* p = At(va, 1 << (sz & 3), false);
                    if (p == null) goto Refused;
                    x[f->A] = Load(p, sz);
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
                    Store(p, sz, x[f->A]);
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
                    x[f->C] = v1;
                    x[f->A] = v0;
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
                    Store(p, sz, x[f->A]);
                    Store(p + bytes, sz, x[f->C]);
                    if (f->K != K.Stp) x[f->B] = f->K == K.StpPre ? va : va + (ulong)imm;
                    break;
                }
                case K.Sbfx:
                {
                    int width = (int)(f->Imm & 0xff);
                    long v = (long)(x[f->B] >> f->C << (64 - width)) >> (64 - width);
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : (ulong)v;
                    break;
                }
                case K.Csinv: x[f->A] = Cond((int)f->Imm) ? x[f->B] : ~x[f->C]; break;
                case K.Csinv32: x[f->A] = (uint)(Cond((int)f->Imm) ? x[f->B] : ~x[f->C]); break;
                case K.Csneg: x[f->A] = Cond((int)f->Imm) ? x[f->B] : 0 - x[f->C]; break;
                case K.Csneg32: x[f->A] = (uint)(Cond((int)f->Imm) ? x[f->B] : 0 - x[f->C]); break;
                case K.Madd: x[f->A] = R(x, (byte)f->Imm) + x[f->B] * x[f->C]; break;
                case K.Madd32: x[f->A] = (uint)(R(x, (byte)f->Imm) + x[f->B] * x[f->C]); break;
                case K.Msub: x[f->A] = R(x, (byte)f->Imm) - x[f->B] * x[f->C]; break;
                case K.Msub32: x[f->A] = (uint)(R(x, (byte)f->Imm) - x[f->B] * x[f->C]); break;
                case K.LdR:
                case K.StR:
                {
                    int sz = (int)(f->Imm & 0xff);
                    ulong va = x[f->B] + ExtendReg(x[f->C], (int)(f->Imm >> 8 & 7), (int)(f->Imm >> 12 & 63));
                    byte* p = At(va, 1 << (sz & 3), f->K == K.StR);
                    if (p == null) goto Refused;
                    if (f->K == K.LdR) x[f->A] = Load(p, sz);
                    else Store(p, sz, x[f->A]);
                    break;
                }
                case K.MovK32: x[f->A] = (uint)(x[f->A] & ~(0xffffUL << f->C) | (ulong)f->Imm); break;
                case K.Ubfiz:
                case K.Sbfiz:
                {
                    int width = (int)(f->Imm & 0xff);
                    ulong v = x[f->B];
                    v = f->K == K.Ubfiz ? (width >= 64 ? v : v & ((1UL << width) - 1)) : (ulong)((long)(v << (64 - width)) >> (64 - width));
                    v <<= f->C;
                    x[f->A] = (f->Imm >> 8) != 0 ? (uint)v : v;
                    break;
                }
                case K.Extr:
                {
                    bool sf = (f->Imm >> 8) != 0;
                    int lsb = (int)(f->Imm & 63);
                    ulong lo = x[f->C], hi = x[f->B];
                    if (!sf) { lo = (uint)lo; hi = (uint)hi; }
                    ulong v = lsb == 0 ? lo : lo >> lsb | hi << ((sf ? 64 : 32) - lsb);
                    x[f->A] = sf ? v : (uint)v;
                    break;
                }
                case K.MulL:
                {
                    long m = f->Imm;
                    ulong nn = x[f->B], mm = x[f->C], v;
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
                    x[f->A] = v;
                    break;
                }
                case K.LdX: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = *(ulong*)p; break; }
                case K.LdW: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = *(uint*)p; break; }
                case K.LdH: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = *(ushort*)p; break; }
                case K.LdB: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = *p; break; }
                case K.LdSW: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = (ulong)*(int*)p; break; }
                case K.LdSH: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = (ulong)*(short*)p; break; }
                case K.LdSB: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = (ulong)*(sbyte*)p; break; }
                case K.LdSH32: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = (uint)*(short*)p; break; }
                case K.LdSB32: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = (uint)*(sbyte*)p; break; }
                case K.StX: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused; *(ulong*)p = x[f->A]; break; }
                case K.StW: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused; *(uint*)p = (uint)x[f->A]; break; }
                case K.StH: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, true)) == null) goto Refused; *(ushort*)p = (ushort)x[f->A]; break; }
                case K.StB: { ulong va = x[f->B] + (ulong)f->Imm; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, true)) == null) goto Refused; *p = (byte)x[f->A]; break; }
                case K.LdpX:
                {
                    ulong va = x[f->B] + (ulong)f->Imm;
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == (va + 15) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 15) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 16, false)) == null) goto Refused;
                    ulong v0 = *(ulong*)p, v1 = *(ulong*)(p + 8);
                    x[f->C] = v1;
                    x[f->A] = v0;
                    break;
                }
                case K.LdpXPost:
                {
                    ulong va = x[f->B];
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == (va + 15) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 15) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 16, false)) == null) goto Refused;
                    ulong v0 = *(ulong*)p, v1 = *(ulong*)(p + 8);
                    x[f->C] = v1;
                    x[f->A] = v0;
                    x[f->B] = va + (ulong)f->Imm;
                    break;
                }
                case K.StpX:
                {
                    ulong va = x[f->B] + (ulong)f->Imm;
                    ulong* e = TlbOf(s, va, true);
                    byte* p;
                    if (e[0] == (va + 15) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 15) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 16, true)) == null) goto Refused;
                    *(ulong*)p = x[f->A];
                    *(ulong*)(p + 8) = x[f->C];
                    break;
                }
                case K.StpXPre:
                {
                    ulong va = x[f->B] + (ulong)f->Imm;
                    ulong* e = TlbOf(s, va, true);
                    byte* p;
                    if (e[0] == (va + 15) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 15) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 16, true)) == null) goto Refused;
                    *(ulong*)p = x[f->A];
                    *(ulong*)(p + 8) = x[f->C];
                    x[f->B] = va;
                    break;
                }
                case K.UbfxM: x[f->A] = x[f->B] >> f->C & (ulong)f->Imm; break;
                case K.LslV: x[f->A] = x[f->B] << (int)x[f->C]; break;
                case K.LslV32: x[f->A] = (uint)x[f->B] << (int)x[f->C]; break;
                case K.LsrV: x[f->A] = x[f->B] >> (int)x[f->C]; break;
                case K.LsrV32: x[f->A] = (uint)x[f->B] >> ((int)x[f->C] & 31); break;
                case K.AsrV: x[f->A] = (ulong)((long)x[f->B] >> (int)x[f->C]); break;
                case K.AsrV32: x[f->A] = (uint)((int)x[f->B] >> (int)x[f->C]); break;
                case K.LdXPost:
                {
                    ulong va = x[f->B];
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 8, false)) == null) goto Refused;
                    ulong v = *(ulong*)p;
                    x[f->A] = v;
                    x[f->B] = va + (ulong)f->Imm;
                    break;
                }
                case K.LdWPost:
                {
                    ulong va = x[f->B];
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 4, false)) == null) goto Refused;
                    ulong v = *(uint*)p;
                    x[f->A] = v;
                    x[f->B] = va + (ulong)f->Imm;
                    break;
                }
                case K.LdBPost:
                {
                    ulong va = x[f->B];
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == va >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == va >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 1, false)) == null) goto Refused;
                    ulong v = *p;
                    x[f->A] = v;
                    x[f->B] = va + (ulong)f->Imm;
                    break;
                }
                case K.SubsIBc:
                {
                    ulong a = x[f->B], b = (ulong)f->Imm, r = a - b;
                    SetF(s, 1, a, b);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 63) << 3 | (r == 0 ? 4 : 0) | (a >= b ? 2 : 0) | (int)(((a ^ b) & (a ^ r)) >> 63);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.SubsI32Bc:
                {
                    ulong a = x[f->B];
                    uint a32 = (uint)a, b32 = (uint)f->Imm, r = a32 - b32;
                    SetF(s, 2, a, b32);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 31) << 3 | (r == 0 ? 4 : 0) | (a32 >= b32 ? 2 : 0) | (int)(((a32 ^ b32) & (a32 ^ r)) >> 31);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.SubsRBc:
                {
                    ulong a = x[f->B], b = x[f->C], r = a - b;
                    SetF(s, 1, a, b);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 63) << 3 | (r == 0 ? 4 : 0) | (a >= b ? 2 : 0) | (int)(((a ^ b) & (a ^ r)) >> 63);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.SubsR32Bc:
                {
                    ulong a = x[f->B];
                    uint a32 = (uint)a, b32 = (uint)x[f->C], r = a32 - b32;
                    SetF(s, 2, a, b32);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 31) << 3 | (r == 0 ? 4 : 0) | (a32 >= b32 ? 2 : 0) | (int)(((a32 ^ b32) & (a32 ^ r)) >> 31);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AndsIBc:
                {
                    ulong v = x[f->B] & (ulong)f->Imm;
                    SetF(s, 1 + 2 * 2, v, 0);
                    x[f->A] = v;
                    int nzcv = (int)(v >> 63) << 3 | (v == 0 ? 4 : 0);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AndsI32Bc:
                {
                    ulong v = (uint)(x[f->B] & (ulong)f->Imm);
                    SetF(s, 1 + 2 * 2 + 1, v, 0);
                    x[f->A] = v;
                    int nzcv = (int)(v >> 31) << 3 | (v == 0 ? 4 : 0);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AddsIBc:
                {
                    ulong a = x[f->B], b = (ulong)f->Imm, r = a + b;
                    SetF(s, 1 + 2 * 1, a, b);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 63) << 3 | (r == 0 ? 4 : 0) | (r < a ? 2 : 0) | (int)(((a ^ r) & (b ^ r)) >> 63);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AddsI32Bc:
                {
                    ulong a = x[f->B];
                    uint a32 = (uint)a, b32 = (uint)f->Imm, r = a32 + b32;
                    SetF(s, 1 + 2 * 1 + 1, a, b32);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 31) << 3 | (r == 0 ? 4 : 0) | (r < a32 ? 2 : 0) | (int)(((a32 ^ r) & (b32 ^ r)) >> 31);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AddsRBc:
                {
                    ulong a = x[f->B], b = x[f->C], r = a + b;
                    SetF(s, 1 + 2 * 1, a, b);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 63) << 3 | (r == 0 ? 4 : 0) | (r < a ? 2 : 0) | (int)(((a ^ r) & (b ^ r)) >> 63);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
                }
                case K.AddsR32Bc:
                {
                    ulong a = x[f->B];
                    uint a32 = (uint)a, b32 = (uint)x[f->C], r = a32 + b32;
                    SetF(s, 1 + 2 * 1 + 1, a, b32);
                    x[f->A] = r;
                    int nzcv = (int)(r >> 31) << 3 | (r == 0 ? 4 : 0) | (r < a32 ? 2 : 0) | (int)(((a32 ^ r) & (b32 ^ r)) >> 31);
                    FOp* nx = f + 1;
                    if (nx->K != K.BCond) break;
                    f = nx;
                    if (((f->A | f->B << 8) >> nzcv & 1) == 0) break;
                    goto Jump;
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
                        SetF(s, 1 + 2 * (sub ? 0 : 1) + (sf ? 0 : 1), a, b);
                        W(x, f->A, sf ? v : (uint)v);
                    }
                    else x[f->A] = sf ? v : (uint)v;
                    break;
                }
                case K.VStQ:
                {
                    long m = f->Imm, imm = m >> 8;
                    int mode = (int)(m >> 4 & 3);
                    ulong b = x[f->B], va = mode == 2 ? b : b + (ulong)imm;
                    ulong* e = TlbOf(s, va, true);
                    byte* p;
                    if (e[0] == (va + 15) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 15) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 16, true)) == null) goto Refused;
                    ulong* q = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A);
                    Unsafe.WriteUnaligned(p, q[0]);
                    Unsafe.WriteUnaligned(p + 8, q[1]);
                    if (mode == 1) x[f->B] = va;
                    else if (mode == 2) x[f->B] = va + (ulong)imm;
                    break;
                }
                case K.VStpQ:
                {
                    long m = f->Imm, imm = m >> 8;
                    int mode = (int)(m >> 4 & 3);
                    ulong b = x[f->B], va = mode == 2 ? b : b + (ulong)imm;
                    ulong* e = TlbOf(s, va, true);
                    byte* p;
                    if (e[0] == (va + 31) >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == (va + 31) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 32, true)) == null) goto Refused;
                    byte* vr = *(byte**)(s + L.VRegs);
                    ulong* q = (ulong*)(vr + 16 * f->A), q2 = (ulong*)(vr + 16 * f->C);
                    Unsafe.WriteUnaligned(p, q[0]);
                    Unsafe.WriteUnaligned(p + 8, q[1]);
                    Unsafe.WriteUnaligned(p + 16, q2[0]);
                    Unsafe.WriteUnaligned(p + 24, q2[1]);
                    if (mode == 1) x[f->B] = va;
                    else if (mode == 2) x[f->B] = va + (ulong)imm;
                    break;
                }
                case K.VLdQ:
                case K.VLdD:
                {
                    // As the generic VLd: the other half of a D load's register is zeroed.
                    long m = f->Imm, imm = m >> 8;
                    int mode = (int)(m >> 4 & 3);
                    bool q = f->K == K.VLdQ;
                    ulong b = x[f->B], va = mode == 2 ? b : b + (ulong)imm, end = va + (q ? 15UL : 7UL);
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == end >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == end >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, q ? 16 : 8, false)) == null) goto Refused;
                    ulong* r = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A);
                    ulong lo = Unsafe.ReadUnaligned<ulong>(p), hi = q ? Unsafe.ReadUnaligned<ulong>(p + 8) : 0;
                    r[0] = lo;
                    r[1] = hi;
                    if (mode == 1) x[f->B] = va;
                    else if (mode == 2) x[f->B] = va + (ulong)imm;
                    break;
                }
                case K.VLdpQ:
                case K.VLdpD:
                {
                    long m = f->Imm, imm = m >> 8;
                    int mode = (int)(m >> 4 & 3), w = f->K == K.VLdpQ ? 16 : 8;
                    ulong b = x[f->B], va = mode == 2 ? b : b + (ulong)imm, end = va + (ulong)(2 * w - 1);
                    ulong* e = TlbOf(s, va, false);
                    byte* p;
                    if (e[0] == end >> 12) p = (byte*)(e[1] + (va & 0xfff));
                    else if (e[Way2] == end >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff));
                    else if ((p = MemMiss(va, 2 * w, false)) == null) goto Refused;
                    // Both read before either is written (A may equal C, which is unpredictable).
                    ulong a0 = Unsafe.ReadUnaligned<ulong>(p), a1 = w == 16 ? Unsafe.ReadUnaligned<ulong>(p + 8) : 0;
                    ulong c0 = Unsafe.ReadUnaligned<ulong>(p + w), c1 = w == 16 ? Unsafe.ReadUnaligned<ulong>(p + w + 8) : 0;
                    byte* vr = *(byte**)(s + L.VRegs);
                    ulong* ra = (ulong*)(vr + 16 * f->A), rc = (ulong*)(vr + 16 * f->C);
                    ra[0] = a0; ra[1] = a1;
                    rc[0] = c0; rc[1] = c1;
                    if (mode == 1) x[f->B] = va;
                    else if (mode == 2) x[f->B] = va + (ulong)imm;
                    break;
                }
                case K.LdarX: { ulong va = x[f->B]; if ((va & 7) != 0) goto Refused; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = System.Threading.Volatile.Read(ref *(ulong*)p); break; }
                case K.StlrX: { ulong va = x[f->B]; if ((va & 7) != 0) goto Refused; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused; System.Threading.Volatile.Write(ref *(ulong*)p, (ulong)x[f->A]); break; }
                case K.LdxrX:
                {
                    // As Step's ExclusiveOp: through the write TLB (the store after it must find
                    // the page writable), setting the monitor's address and the value read.
                    ulong va = x[f->B];
                    if ((va & 7) != 0) goto Refused;
                    ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused;
                    ulong v = System.Threading.Volatile.Read(ref *(ulong*)p);
                    *(ulong*)(s + L.ExAddr) = va;
                    *(ulong*)(s + L.ExVal) = v;
                    x[f->A] = v;
                    break;
                }
                case K.StxrX:
                {
                    // Succeeds where the address is the monitor's and the memory still holds the
                    // value read (one compare-exchange); a store at another address is kwemu's.
                    ulong va = x[f->B];
                    if ((va & 7) != 0 || va != *(ulong*)(s + L.ExAddr)) goto Refused;
                    ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused;
                    ulong old = (ulong)*(ulong*)(s + L.ExVal);
                    bool ok = System.Threading.Interlocked.CompareExchange(ref *(ulong*)p, (ulong)x[f->A], old) == old;
                    x[f->C] = ok ? 0UL : 1UL;
                    *(ulong*)(s + L.ExAddr) = ulong.MaxValue;
                    break;
                }
                case K.LdLitX: { ulong va = PcOf(f) + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = *(ulong*)p; break; }
                case K.LdarW: { ulong va = x[f->B]; if ((va & 3) != 0) goto Refused; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = System.Threading.Volatile.Read(ref *(uint*)p); break; }
                case K.StlrW: { ulong va = x[f->B]; if ((va & 3) != 0) goto Refused; ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused; System.Threading.Volatile.Write(ref *(uint*)p, (uint)x[f->A]); break; }
                case K.LdxrW:
                {
                    // As Step's ExclusiveOp: through the write TLB (the store after it must find
                    // the page writable), setting the monitor's address and the value read.
                    ulong va = x[f->B];
                    if ((va & 3) != 0) goto Refused;
                    ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused;
                    ulong v = System.Threading.Volatile.Read(ref *(uint*)p);
                    *(ulong*)(s + L.ExAddr) = va;
                    *(ulong*)(s + L.ExVal) = v;
                    x[f->A] = v;
                    break;
                }
                case K.StxrW:
                {
                    // Succeeds where the address is the monitor's and the memory still holds the
                    // value read (one compare-exchange); a store at another address is kwemu's.
                    ulong va = x[f->B];
                    if ((va & 3) != 0 || va != *(ulong*)(s + L.ExAddr)) goto Refused;
                    ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused;
                    uint old = (uint)*(ulong*)(s + L.ExVal);
                    bool ok = System.Threading.Interlocked.CompareExchange(ref *(uint*)p, (uint)x[f->A], old) == old;
                    x[f->C] = ok ? 0UL : 1UL;
                    *(ulong*)(s + L.ExAddr) = ulong.MaxValue;
                    break;
                }
                case K.LdLitW: { ulong va = PcOf(f) + (ulong)f->Imm; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = *(uint*)p; break; }
                case K.MrsTpidr: x[f->A] = *(ulong*)(s + L.Tpidr); break;
                case K.Rbit: x[f->A] = BlockOps.Rbit64(x[f->B]); break;
                case K.Rbit32: x[f->A] = BlockOps.Rbit32(x[f->B]); break;
                case K.Rev: x[f->A] = BlockOps.Rev64(x[f->B]); break;
                case K.Rev32: x[f->A] = BlockOps.Rev32(x[f->B]); break;
                case K.Clz: x[f->A] = BlockOps.Clz64(x[f->B]); break;
                case K.Clz32: x[f->A] = BlockOps.Clz32(x[f->B]); break;
                case K.Bfm:
                {
                    ulong m = (ulong)f->Imm;
                    x[f->A] = x[f->A] & ~m | System.Numerics.BitOperations.RotateRight(x[f->B], f->C) & m;
                    break;
                }
                case K.Bfm32:
                {
                    uint m = (uint)f->Imm;
                    x[f->A] = (uint)x[f->A] & ~m | System.Numerics.BitOperations.RotateRight((uint)x[f->B], f->C) & m;
                    break;
                }
                case K.MrsFpcr: x[f->A] = *(uint*)(*(byte**)(s + L.VRegs) - (int)(RegsV - RegsFpcr)); break;
                case K.FmovFromD: x[f->A] = *(ulong*)(*(byte**)(s + L.VRegs) + 16 * f->B); break;
                case K.FmovFromS: x[f->A] = *(uint*)(*(byte**)(s + L.VRegs) + 16 * f->B); break;
                case K.FmovFromHi: x[f->A] = *(ulong*)(*(byte**)(s + L.VRegs) + 16 * f->B + 8); break;
                case K.FmovToD: { ulong* q = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A); q[0] = x[f->B]; q[1] = 0; break; }
                case K.FmovToS: { ulong* q = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A); q[0] = (uint)x[f->B]; q[1] = 0; break; }
                case K.FmovToHi: *(ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A + 8) = x[f->B]; break;
                case K.VMovI: { ulong* q = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A); q[0] = (ulong)f->Imm; q[1] = f->C != 0 ? (ulong)f->Imm : 0; break; }
                case K.VDup:
                {
                    ulong v = x[f->B];
                    v = (f->C & 15) switch
                    {
                        1 => (byte)v * 0x0101010101010101UL,
                        2 => (ushort)v * 0x0001000100010001UL,
                        4 => (uint)v * 0x0000000100000001UL,
                        _ => v,
                    };
                    ulong* q = (ulong*)(*(byte**)(s + L.VRegs) + 16 * f->A);
                    q[0] = v;
                    q[1] = f->C >= 16 ? v : 0;
                    break;
                }
                case K.MovR: x[f->A] = x[f->C]; break;
                case K.MovR32: x[f->A] = (uint)x[f->C]; break;
                case K.AddR0: x[f->A] = x[f->B] + x[f->C]; break;
                case K.AddR320: x[f->A] = (uint)(x[f->B] + x[f->C]); break;
                case K.SubR0: x[f->A] = x[f->B] - x[f->C]; break;
                case K.SubR320: x[f->A] = (uint)(x[f->B] - x[f->C]); break;
                case K.SubsR0: { ulong a = x[f->B], b = x[f->C]; SetF(s, 1, a, b); x[f->A] = a - b; break; }
                case K.SubsR320: { ulong a = x[f->B], b = (uint)x[f->C]; SetF(s, 2, a, b); x[f->A] = (uint)(a - b); break; }
                case K.AndRLsl: x[f->A] = x[f->B] & (x[f->C] << (int)f->Imm); break;
                case K.AndRLsl32: x[f->A] = (uint)(x[f->B] & ((uint)x[f->C] << (int)f->Imm)); break;
                case K.AndRLsr: x[f->A] = x[f->B] & (x[f->C] >> (int)f->Imm); break;
                case K.AndRLsr32: x[f->A] = (uint)(x[f->B] & ((uint)x[f->C] >> (int)f->Imm)); break;
                case K.AndRAsr: x[f->A] = x[f->B] & ((ulong)((long)x[f->C] >> (int)f->Imm)); break;
                case K.AndRAsr32: x[f->A] = (uint)(x[f->B] & ((uint)((int)x[f->C] >> (int)f->Imm))); break;
                case K.AndRRor: x[f->A] = x[f->B] & (System.Numerics.BitOperations.RotateRight(x[f->C], (int)f->Imm)); break;
                case K.AndRRor32: x[f->A] = (uint)(x[f->B] & (System.Numerics.BitOperations.RotateRight((uint)x[f->C], (int)f->Imm))); break;
                case K.OrrRLsl: x[f->A] = x[f->B] | (x[f->C] << (int)f->Imm); break;
                case K.OrrRLsl32: x[f->A] = (uint)(x[f->B] | ((uint)x[f->C] << (int)f->Imm)); break;
                case K.OrrRLsr: x[f->A] = x[f->B] | (x[f->C] >> (int)f->Imm); break;
                case K.OrrRLsr32: x[f->A] = (uint)(x[f->B] | ((uint)x[f->C] >> (int)f->Imm)); break;
                case K.OrrRAsr: x[f->A] = x[f->B] | ((ulong)((long)x[f->C] >> (int)f->Imm)); break;
                case K.OrrRAsr32: x[f->A] = (uint)(x[f->B] | ((uint)((int)x[f->C] >> (int)f->Imm))); break;
                case K.OrrRRor: x[f->A] = x[f->B] | (System.Numerics.BitOperations.RotateRight(x[f->C], (int)f->Imm)); break;
                case K.OrrRRor32: x[f->A] = (uint)(x[f->B] | (System.Numerics.BitOperations.RotateRight((uint)x[f->C], (int)f->Imm))); break;
                case K.EorRLsl: x[f->A] = x[f->B] ^ (x[f->C] << (int)f->Imm); break;
                case K.EorRLsl32: x[f->A] = (uint)(x[f->B] ^ ((uint)x[f->C] << (int)f->Imm)); break;
                case K.EorRLsr: x[f->A] = x[f->B] ^ (x[f->C] >> (int)f->Imm); break;
                case K.EorRLsr32: x[f->A] = (uint)(x[f->B] ^ ((uint)x[f->C] >> (int)f->Imm)); break;
                case K.EorRAsr: x[f->A] = x[f->B] ^ ((ulong)((long)x[f->C] >> (int)f->Imm)); break;
                case K.EorRAsr32: x[f->A] = (uint)(x[f->B] ^ ((uint)((int)x[f->C] >> (int)f->Imm))); break;
                case K.EorRRor: x[f->A] = x[f->B] ^ (System.Numerics.BitOperations.RotateRight(x[f->C], (int)f->Imm)); break;
                case K.EorRRor32: x[f->A] = (uint)(x[f->B] ^ (System.Numerics.BitOperations.RotateRight((uint)x[f->C], (int)f->Imm))); break;
                case K.AddRLsl: x[f->A] = x[f->B] + (x[f->C] << (int)f->Imm); break;
                case K.AddRLsl32: x[f->A] = (uint)(x[f->B] + (x[f->C] << (int)f->Imm)); break;
                case K.SubRLsl: x[f->A] = x[f->B] - (x[f->C] << (int)f->Imm); break;
                case K.SubRLsl32: x[f->A] = (uint)(x[f->B] - (x[f->C] << (int)f->Imm)); break;
                case K.RorI: x[f->A] = System.Numerics.BitOperations.RotateRight(x[f->C], (int)f->Imm); break;
                case K.RorI32: x[f->A] = System.Numerics.BitOperations.RotateRight((uint)x[f->C], (int)f->Imm); break;
                case K.LdRX: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = *(ulong*)p; break; }
                case K.LdRW: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = *(uint*)p; break; }
                case K.LdRB: { ulong va = x[f->B] + x[f->C]; ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = *p; break; }
                case K.LdRXU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = *(ulong*)p; break; }
                case K.LdRXS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, false)) == null) goto Refused; x[f->A] = *(ulong*)p; break; }
                case K.LdRWU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = *(uint*)p; break; }
                case K.LdRWS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, false)) == null) goto Refused; x[f->A] = *(uint*)p; break; }
                case K.LdRH: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = *(ushort*)p; break; }
                case K.LdRHU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = *(ushort*)p; break; }
                case K.LdRHS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, false)) == null) goto Refused; x[f->A] = *(ushort*)p; break; }
                case K.LdRBU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = *(byte*)p; break; }
                case K.LdRBS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, false); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, false)) == null) goto Refused; x[f->A] = *(byte*)p; break; }
                case K.StRX: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused; *(ulong*)p = (ulong)x[f->A]; break; }
                case K.StRXU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused; *(ulong*)p = (ulong)x[f->A]; break; }
                case K.StRXS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 7) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 7) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 8, true)) == null) goto Refused; *(ulong*)p = (ulong)x[f->A]; break; }
                case K.StRW: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused; *(uint*)p = (uint)x[f->A]; break; }
                case K.StRWU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused; *(uint*)p = (uint)x[f->A]; break; }
                case K.StRWS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 3) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 3) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 4, true)) == null) goto Refused; *(uint*)p = (uint)x[f->A]; break; }
                case K.StRH: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, true)) == null) goto Refused; *(ushort*)p = (ushort)x[f->A]; break; }
                case K.StRHU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, true)) == null) goto Refused; *(ushort*)p = (ushort)x[f->A]; break; }
                case K.StRHS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 1) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 1) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 2, true)) == null) goto Refused; *(ushort*)p = (ushort)x[f->A]; break; }
                case K.StRB: { ulong va = x[f->B] + (x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, true)) == null) goto Refused; *(byte*)p = (byte)x[f->A]; break; }
                case K.StRBU: { ulong va = x[f->B] + ((ulong)(uint)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, true)) == null) goto Refused; *(byte*)p = (byte)x[f->A]; break; }
                case K.StRBS: { ulong va = x[f->B] + ((ulong)(long)(int)x[f->C] << (int)f->Imm); ulong* e = TlbOf(s, va, true); byte* p; if (e[0] == (va + 0) >> 12) p = (byte*)(e[1] + (va & 0xfff)); else if (e[Way2] == (va + 0) >> 12) p = (byte*)(e[Way2 + 1] + (va & 0xfff)); else if ((p = MemMiss(va, 1, true)) == null) goto Refused; *(byte*)p = (byte)x[f->A]; break; }
                case K.Dp2:
                {
                    bool sf = (f->Imm >> 8) != 0;
                    ulong a = x[f->B], b = x[f->C];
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
                    x[f->A] = sf ? v : (uint)v;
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
                case K.End: t = _pageVa + PageSize; n -= Run(*(FOp**)(s + L.LoopSeg), f); goto Next;
                case K.Slow:
                {
                    // Not made yet (or no form takes it): made from its word, or run by Step.
                    uint w = *(uint*)(((nint)f >> 2) + _bias);
                    if (f->W != w || w == 0)
                    {
                        Refill(f, w);
                        Made(f, w);
                        Specialize(f);
                        if (f->K is K.SubsI or K.SubsI32 or K.SubsR0 or K.SubsR320 or K.AndsI or K.AndsI32 or K.AddsI or K.AddsI32
                            || (f->K is K.AddsR or K.AddsR32 && f->Imm == 0)) Fuse(f);
                        else if (f->K == K.Slow) LoopOnly(f, w);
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
            // Not counted here: the run from L.LoopSeg is, at the branch or stop that ends it.
            f++;
            continue;
        Jump:
            {
                // A conditional branch taken: within the page, the form at its offset.
                FOp* g = (FOp*)((byte*)f + (f->Imm << 2));
                if (SamePage(f, g))
                {
                    n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1;
                    f = g; *(FOp**)(s + L.LoopSeg) = g;
                    goto Taken;
                }
                t = PcOf(f) + (ulong)f->Imm;
            }
        Away:
            n -= Run(*(FOp**)(s + L.LoopSeg), f) + 1;
            if (n <= 0)
            {
                _pc = t;
                return n;
            }
            f = Hop(f, t);
            if (f == null) return n;
            *(FOp**)(s + L.LoopSeg) = f;
            continue;
        Next:
            if (n <= 0)
            {
                // Done before the next page: its forms wait for the next run there.
                _pc = t;
                return n;
            }
            f = Near(t);
            if (f == null) return n;
            *(FOp**)(s + L.LoopSeg) = f;
            continue;
        Taken:
            if (n <= 0) break;
            continue;
        Refused:
            n -= Run(*(FOp**)(s + L.LoopSeg), f);
            _pc = PcOf(f);
            _refused = true;
            return n;
        }
        _pc = PcOf(f);
        return n;
    }
}
