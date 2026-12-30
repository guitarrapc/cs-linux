using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Translates a block of guest instructions (straight-line code in one page, up to its first branch
/// or SVC) into a method of IL: <c>ulong Block(object self, nint state)</c>, which runs the block on
/// the state (<see cref="StateLayout"/>) and returns the guest pc to continue at.
/// </summary>
/// <remarks>
/// The block keeps the guest registers it uses in locals, loaded on entry and stored on every exit.
/// It charges its instructions to the budget on entry (and returns at once if they do not fit), and
/// gives back those it did not retire when it leaves early. A branch back to the block's own start
/// loops inside the method, after a look at the interrupt word. Flags are kept as what set them (a
/// subtraction, an addition or a logical result, with its operands) until something reads them as
/// NZCV or the block leaves; a condition on them is a compare of those operands. Loads and stores
/// go through the TLB: a hit adds the access's offset within its page to the host address of the
/// page; a miss calls <see cref="BlockCpu.Miss"/>, which fills the entry from the guest's page
/// tables, or leaves the instruction to kwemu.
/// </remarks>
[RequiresDynamicCode("emits IL")]
internal sealed class BlockEmitter
{
    private enum Flags : byte { Incoming, Mat, Sub, Add, Logic }

    private static readonly MethodInfo s_miss = typeof(BlockCpu).GetMethod(nameof(BlockCpu.Miss), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    private readonly ILGenerator _il;
    /// <summary>The blocks: the first is the entry; the others are reached only from these (a region).</summary>
    private readonly (ulong Pc, Insn[] Code)[] _blocks;
    private readonly Label[] _starts;
    private readonly List<int> _returns = [];
    // The block being emitted.
    private int _bi;
    private Insn _cur;
    private Insn[] _code = [];
    private ulong _pc0;
    private int _n;

    private readonly LocalBuilder?[] _x = new LocalBuilder?[32];
    private uint _used, _written;
    private readonly uint _resident;
    private readonly LocalBuilder _st;
    private readonly LocalBuilder _budget, _retpc, _nzcv, _fa, _fb, _fr, _va, _p, _e, _t, _sh;
    private LocalBuilder? _vregs;
    private Flags _fl = Flags.Incoming;
    private bool _fl64;
    private readonly Label _epilogue, _chain;
    private readonly List<(Label Label, ulong Pc0, int N, int K, Flags Fl, bool Fl64)> _exits = [];
    private int _k;
    /// <summary>The index of the exclusive load whose store is being emitted, where that store's exits go back to.</summary>
    private int _exK = -1, _exitK = -1;

    public DynamicMethod Method { get; }

    public BlockEmitter(ulong pc, Insn[] code, (ulong Pc, Insn[] Code)[]? more = null)
    {
        _blocks = [(pc, code), .. more ?? []];
        int total = 0;
        foreach (var (_, c) in _blocks) total += c.Length;
        Method = new DynamicMethod("bb_" + pc.ToString("x"), typeof(ulong), [typeof(object), typeof(nint)], typeof(BlockEmitter).Module, skipVisibility: true);
        _il = Method.GetILGenerator(256 + 64 * total);
        _resident = Resident(_blocks);
        _st = _il.DeclareLocal(typeof(ulong));
        // The blocks that follow a call (BL) of one of the blocks: where its returns go.
        for (int j = 0; j < _blocks.Length; j++)
            foreach (var (bpc, bcode) in _blocks)
                if (bcode[^1] is { Op: Op.B } bl && Bits(bl.W, 31, 31) == 1 && bpc + 4 * (ulong)bcode.Length == _blocks[j].Pc)
                {
                    _returns.Add(j);
                    break;
                }
        _starts = new Label[_blocks.Length];
        for (int i = 0; i < _starts.Length; i++) _starts[i] = _il.DefineLabel();
        _budget = _il.DeclareLocal(typeof(long));
        _retpc = _il.DeclareLocal(typeof(ulong));
        _nzcv = _il.DeclareLocal(typeof(int));
        _fa = _il.DeclareLocal(typeof(ulong));
        _fb = _il.DeclareLocal(typeof(ulong));
        _fr = _il.DeclareLocal(typeof(ulong));
        _va = _il.DeclareLocal(typeof(ulong));
        _p = _il.DeclareLocal(typeof(nint));
        _e = _il.DeclareLocal(typeof(nint));
        _t = _il.DeclareLocal(typeof(ulong));
        _sh = _il.DeclareLocal(typeof(int));
        _epilogue = _il.DefineLabel();
        _chain = _il.DefineLabel();
    }

    /// <summary>Emits the method.</summary>
    public DynamicMethod Emit()
    {
        var il = _il;
        var prologue = il.DefineLabel();
        // The self argument: a null one only has .NET compile the method (BlockCpu's compile thread).
        var run = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue, run);
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(run);
        il.Emit(OpCodes.Br, prologue);

        var noBudget = new List<(Label, ulong)>();
        for (_bi = 0; _bi < _blocks.Length; _bi++)
        {
            (_pc0, _code) = _blocks[_bi];
            _n = _code.Length;
            // Each block starts with the flags in the state (Incoming): the edges into it leave them there.
            _fl = Flags.Incoming;
            il.MarkLabel(_starts[_bi]);
            var nb = il.DefineLabel();
            noBudget.Add((nb, _pc0));
            il.Emit(OpCodes.Ldloc, _budget);
            il.Emit(OpCodes.Ldc_I8, (long)_n);
            il.Emit(OpCodes.Blt, nb);
            il.Emit(OpCodes.Ldloc, _budget);
            il.Emit(OpCodes.Ldc_I8, (long)_n);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, _budget);

            bool ended = false;
            for (_k = 0; _k < _n; _k++) ended = Insn(_cur = _code[_k]);
            if (!ended) ExitNext(_pc0 + 4 * (ulong)_n);
        }

        foreach (var (label, pc) in noBudget)
        {
            il.MarkLabel(label);
            SetReason(Exit.Budget);
            LdU(pc);
            il.Emit(OpCodes.Stloc, _retpc);
            il.Emit(OpCodes.Br, _epilogue);
        }

        foreach (var (label, pc0, n, k, fl, fl64) in _exits)
        {
            il.MarkLabel(label);
            il.Emit(OpCodes.Ldloc, _budget);
            il.Emit(OpCodes.Ldc_I8, (long)(n - k));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, _budget);
            SetReason(Exit.Kwemu);
            Spill(fl, fl64);
            LdU(pc0 + 4 * (ulong)k);
            il.Emit(OpCodes.Stloc, _retpc);
            il.Emit(OpCodes.Br, _epilogue);
        }

        il.MarkLabel(_epilogue);
        StoreState();
        il.Emit(OpCodes.Ldloc, _retpc);
        il.Emit(OpCodes.Ret);

        // A branch goes on to the next method through the jump cache, if it has code for the pc,
        // else returns to the dispatcher. (The interrupt word waits for the budget's end: the
        // dispatcher gives at most MaxRun instructions.)
        il.MarkLabel(_chain);
        StoreState();
        var ret = il.DefineLabel();
        // e = jump + JumpIndex(pc) * 32: {tag, code, page's cell}
        State(L.Jump);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Ldloc, _retpc);
        I4(2);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Ldc_I8, unchecked((long)L.JumpHash));
        il.Emit(OpCodes.Mul);
        I4(64 - L.JumpBits);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Conv_I4);
        I4(5);
        il.Emit(OpCodes.Shl);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, _e);
        il.Emit(OpCodes.Ldloc, _e);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, _retpc);
        State(L.Epoch);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Xor);
        il.Emit(OpCodes.Bne_Un, ret);
        il.Emit(OpCodes.Ldloc, _e);
        I4(16);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Ldind_I8);
        State(L.Gen);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Bne_Un, ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, _e);
        I4(8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Tailcall);
        il.EmitCalli(OpCodes.Calli, System.Reflection.CallingConventions.Standard, typeof(ulong), [typeof(object), typeof(nint)], null);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ret);
        il.Emit(OpCodes.Ldloc, _retpc);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(prologue);
        if (s_count) Count(L.Entries);
        for (int r = 0; r < 32; r++)
        {
            if ((_used & 1u << r) == 0) continue;
            State(L.X + 8 * r);
            il.Emit(OpCodes.Ldind_I8);
            il.Emit(OpCodes.Stloc, _x[r]!);
        }
        State(L.Budget);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Stloc, _budget);
        if (_vregs != null)
        {
            State(L.VRegs);
            il.Emit(OpCodes.Ldind_I);
            il.Emit(OpCodes.Stloc, _vregs);
        }
        il.Emit(OpCodes.Br, _starts[0]);
        return Method;
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>Stores the registers in locals that the method wrote, and the budget.</summary>
    private void StoreState()
    {
        for (int r = 0; r < 32; r++)
        {
            if ((_written & 1u << r) == 0) continue;
            State(L.X + 8 * r);
            _il.Emit(OpCodes.Ldloc, _x[r]!);
            _il.Emit(OpCodes.Stind_I8);
        }
        State(L.Budget);
        _il.Emit(OpCodes.Ldloc, _budget);
        _il.Emit(OpCodes.Stind_I8);
    }

    private ulong Pc => _pc0 + 4 * (ulong)_k;

    /// <summary>Pushes the address of a field of the state.</summary>
    private void State(int offset)
    {
        _il.Emit(OpCodes.Ldarg_1);
        if (offset != 0)
        {
            _il.Emit(OpCodes.Ldc_I4, offset);
            _il.Emit(OpCodes.Add);
        }
    }

    private void SetReason(int reason)
    {
        State(L.Reason);
        _il.Emit(OpCodes.Ldc_I4, reason);
        _il.Emit(OpCodes.Stind_I4);
    }

    private void LdU(ulong v) => _il.Emit(OpCodes.Ldc_I8, (long)v);

    private void I4(int v) => _il.Emit(OpCodes.Ldc_I4, v);

    private LocalBuilder Reg(int r)
    {
        _used |= 1u << r;
        return _x[r] ??= _il.DeclareLocal(typeof(ulong));
    }

    /// <summary>Pushes register r: number 31 is sp if sp, else zero.</summary>
    private void LdX(int r, bool sp = false)
    {
        if (r == 31 && !sp) _il.Emit(OpCodes.Ldc_I8, 0L);
        else if ((_resident & 1u << r) != 0) _il.Emit(OpCodes.Ldloc, Reg(r));
        else
        {
            State(L.X + 8 * r);
            _il.Emit(OpCodes.Ldind_I8);
        }
    }

    /// <summary>Pushes register r as an operand of a 64-bit or (zero-extended) 32-bit operation.</summary>
    private void Src(int r, bool sp, bool is64)
    {
        LdX(r, sp);
        if (!is64) Trunc();
    }

    /// <summary>Zero-extends the low 32 bits of the value on the stack.</summary>
    private void Trunc()
    {
        _il.Emit(OpCodes.Conv_U4);
        _il.Emit(OpCodes.Conv_U8);
    }

    /// <summary>Pops a value into register r (a 32-bit result zero-extended); number 31 is sp if sp, else the value is dropped.</summary>
    private void StX(int r, bool sp, bool is64)
    {
        if (r == 31 && !sp)
        {
            _il.Emit(OpCodes.Pop);
            return;
        }
        if (!is64) Trunc();
        if ((_resident & 1u << r) == 0)
        {
            _il.Emit(OpCodes.Stloc, _st);
            State(L.X + 8 * r);
            _il.Emit(OpCodes.Ldloc, _st);
            _il.Emit(OpCodes.Stind_I8);
            return;
        }
        _il.Emit(OpCodes.Stloc, Reg(r));
        _written |= 1u << r;
    }

    /// <summary>How many registers a method keeps in locals (CSLINUX_BBJIT_REGS; 8 measured best).</summary>
    private static readonly int s_resident = int.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_REGS"), out int n) ? n : 8;

    /// <summary>
    /// The registers kept in locals (loaded on entry, stored on exit): those the blocks name most
    /// (twice or more), up to a few; the others are read and written in the state where used, so that
    /// going from one method to the next moves few registers.
    /// </summary>
    private static uint Resident((ulong Pc, Insn[] Code)[] blocks)
    {
        Span<int> count = stackalloc int[32];
        foreach (var (_, code) in blocks)
        {
            foreach (var i in code)
            {
                uint w = i.W;
                count[(int)(w & 31)]++;
                count[(int)(w >> 5 & 31)]++;
                if (i.Op is Op.LogicReg or Op.AddSubReg or Op.AddSubExt or Op.AddSubCarry or Op.CondSelect or Op.DataProc2 or Op.DataProc3 or Op.CondCompare
                    || i.Op == Op.LoadStore && i.Mode == Mode.Reg)
                    count[(int)(w >> 16 & 31)]++;
                if (i.Op == Op.DataProc3 || i.Op == Op.LoadStore && i.Pair) count[(int)(w >> 10 & 31)]++;
            }
        }
        uint mask = 0;
        for (int k = 0; k < s_resident; k++)
        {
            int best = -1;
            for (int r = 0; r < 32; r++)
                if ((mask & 1u << r) == 0 && count[r] >= 2 && (best < 0 || count[r] > count[best])) best = r;
            if (best < 0) break;
            mask |= 1u << best;
        }
        return mask;
    }

    private static uint Bits(uint w, int hi, int lo) => A64.Bits(w, hi, lo);

    /// <summary>
    /// CSLINUX_BBJIT_EXITCOUNTS=1: translated code counts its entries and exits by kind in the
    /// state (printed with CSLINUX_BBJIT_TRACE=1). The counts change the code: with them, links
    /// into the region's own page are no bare jumps (NativeEmitter.BareLink).
    /// </summary>
    internal static readonly bool s_count = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_EXITCOUNTS") == "1";

    /// <summary>Adds 1 to a counter of the state (traces).</summary>
    private void Count(int offset)
    {
        State(offset);
        State(offset);
        _il.Emit(OpCodes.Ldind_I8);
        _il.Emit(OpCodes.Ldc_I8, 1L);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stind_I8);
    }

    // ---- exits -------------------------------------------------------------

    /// <summary>Leaves the block for the guest pc on the stack.</summary>
    private void ExitDynamic(bool chain = true)
    {
        if (s_count && chain) Count(L.Entries + 24);
        _il.Emit(OpCodes.Stloc, _retpc);
        Spill(_fl, _fl64);
        // A return to a call of the method's goes on in it.
        if (chain)
        {
            foreach (int j in _returns)
            {
                _il.Emit(OpCodes.Ldloc, _retpc);
                LdU(_blocks[j].Pc);
                _il.Emit(OpCodes.Beq, _starts[j]);
            }
        }
        _il.Emit(OpCodes.Br, chain ? _chain : _epilogue);
    }

    /// <summary>Continues at the guest pc: in a block of the method (a loop back after a look at the interrupt word), or out.</summary>
    private void ExitNext(ulong pc)
    {
        Spill(_fl, _fl64);
        int j = Array.FindIndex(_blocks, b => b.Pc == pc);
        if (j > _bi)
        {
            _il.Emit(OpCodes.Br, _starts[j]);
            return;
        }
        LdU(pc);
        _il.Emit(OpCodes.Stloc, _retpc);
        if (j >= 0)
        {
            // A loop back: the blocks' budget checks end it.
            if (s_count) Count(L.Entries + 8);
            _il.Emit(OpCodes.Br, _starts[j]);
            return;
        }
        if (s_count) Count(_cur.Op == Op.BCond || _cur.Op == Op.CB || _cur.Op == Op.TB ? L.Entries + 32 : _cur.Op == Op.B && Bits(_cur.W, 31, 31) == 1 ? L.Entries + 40 : L.Entries + 16);
        _il.Emit(OpCodes.Br, _chain);
    }

    /// <summary>The label of an exit to kwemu at the current instruction, with nothing of it done.</summary>
    private Label ExitHere()
    {
        var label = _il.DefineLabel();
        _exits.Add((label, _pc0, _n, _exitK >= 0 ? _exitK : _k, _fl, _fl64));
        return label;
    }

    // ---- flags -------------------------------------------------------------

    /// <summary>The flags are read as NZCV here: the incoming ones (in the state) are loaded.</summary>
    private void FlagsTouched()
    {
        if (_fl != Flags.Incoming) return;
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Call, typeof(BlockOps).GetMethod(nameof(BlockOps.LoadFlags))!);
        _il.Emit(OpCodes.Stloc, _nzcv);
        _fl = Flags.Mat;
    }

    /// <summary>Sets the flags as of a subtraction or addition of the operands in _fa and _fb, or a logical result in _fa.</summary>
    private void SetFlags(Flags kind, bool is64)
    {
        _fl = kind;
        _fl64 = is64;
    }

    /// <summary>Leaves the flags in the state, as what set them (the state's flags are as they came if the block has not touched them).</summary>
    private void Spill(Flags kind, bool is64)
    {
        var il = _il;
        switch (kind)
        {
            case Flags.Incoming:
                return;
            case Flags.Mat:
                State(L.Nzcv);
                il.Emit(OpCodes.Ldloc, _nzcv);
                il.Emit(OpCodes.Stind_I4);
                State(L.FlagKind);
                I4(0);
                il.Emit(OpCodes.Stind_I4);
                return;
        }
        State(L.FlagA);
        il.Emit(OpCodes.Ldloc, _fa);
        il.Emit(OpCodes.Stind_I8);
        if (kind != Flags.Logic)
        {
            State(L.FlagB);
            il.Emit(OpCodes.Ldloc, _fb);
            il.Emit(OpCodes.Stind_I8);
        }
        State(L.FlagKind);
        I4(BlockOps.FlagKind(kind switch { Flags.Sub => 0, Flags.Add => 1, _ => 2 }, is64));
        il.Emit(OpCodes.Stind_I4);
    }

    /// <summary>Emits NZCV of what set the flags into _nzcv (nothing if it is there already).</summary>
    private void Materialize(Flags kind, bool is64)
    {
        if (kind is Flags.Mat or Flags.Incoming) return;
        var il = _il;
        int top = is64 ? 63 : 31;
        if (kind == Flags.Logic)
        {
            il.Emit(OpCodes.Ldloc, _fa);
            il.Emit(OpCodes.Stloc, _fr);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, _fa);
            il.Emit(OpCodes.Ldloc, _fb);
            il.Emit(kind == Flags.Sub ? OpCodes.Sub : OpCodes.Add);
            il.Emit(OpCodes.Stloc, _fr);
        }
        // N
        il.Emit(OpCodes.Ldloc, _fr);
        I4(top);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Conv_I4);
        I4(31);
        il.Emit(OpCodes.Shl);
        // Z
        il.Emit(OpCodes.Ldloc, _fr);
        if (!is64) Trunc();
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Ceq);
        I4(30);
        il.Emit(OpCodes.Shl);
        il.Emit(OpCodes.Or);
        if (kind != Flags.Logic)
        {
            // C
            if (kind == Flags.Sub)
            {
                il.Emit(OpCodes.Ldloc, _fa);
                il.Emit(OpCodes.Ldloc, _fb);
                il.Emit(OpCodes.Clt_Un);
                I4(1);
                il.Emit(OpCodes.Xor);
            }
            else if (is64)
            {
                il.Emit(OpCodes.Ldloc, _fr);
                il.Emit(OpCodes.Ldloc, _fa);
                il.Emit(OpCodes.Clt_Un);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, _fr);
                I4(32);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Conv_I4);
                I4(1);
                il.Emit(OpCodes.And);
            }
            I4(29);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);
            // V: sub ((a^b)&(a^r)), add (~(a^b)&(a^r)), bit top
            il.Emit(OpCodes.Ldloc, _fa);
            il.Emit(OpCodes.Ldloc, _fb);
            il.Emit(OpCodes.Xor);
            if (kind == Flags.Add) il.Emit(OpCodes.Not);
            il.Emit(OpCodes.Ldloc, _fa);
            il.Emit(OpCodes.Ldloc, _fr);
            il.Emit(OpCodes.Xor);
            il.Emit(OpCodes.And);
            I4(top);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            I4(1);
            il.Emit(OpCodes.And);
            I4(28);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Or);
        }
        il.Emit(OpCodes.Stloc, _nzcv);
    }

    /// <summary>Makes the flags NZCV in _nzcv from here on.</summary>
    private void MaterializeHere()
    {
        FlagsTouched();
        Materialize(_fl, _fl64);
        _fl = Flags.Mat;
    }

    /// <summary>Pushes 1 if condition cond holds, else 0.</summary>
    private void Cond(uint cond)
    {
        FlagsTouched();
        var il = _il;
        uint c = cond >> 1;
        if (c == 7)
        {
            I4(1);
            return;
        }
        bool invert = (cond & 1) == 1;
        switch (_fl)
        {
            case Flags.Sub:
            {
                switch (c)
                {
                    case 0: // EQ
                        Ab(false);
                        il.Emit(OpCodes.Ceq);
                        break;
                    case 1: // CS: a >= b unsigned
                        Ab(false);
                        il.Emit(OpCodes.Clt_Un);
                        invert = !invert;
                        break;
                    case 2: // MI
                        Result(Flags.Sub);
                        Negative();
                        break;
                    case 3: // VS
                        Overflow(Flags.Sub);
                        break;
                    case 4: // HI: a > b unsigned
                        Ab(false);
                        il.Emit(OpCodes.Cgt_Un);
                        break;
                    case 5: // GE: a >= b signed
                        Ab(true);
                        il.Emit(OpCodes.Clt);
                        invert = !invert;
                        break;
                    default: // GT
                        Ab(true);
                        il.Emit(OpCodes.Cgt);
                        break;
                }
                break;
            }
            case Flags.Logic:
            {
                switch (c)
                {
                    case 0:
                        Result(Flags.Logic);
                        il.Emit(OpCodes.Ldc_I8, 0L);
                        il.Emit(OpCodes.Ceq);
                        break;
                    case 2: // MI
                    case 5: // GE (V clear): !N
                        Result(Flags.Logic);
                        Negative();
                        if (c == 5) invert = !invert;
                        break;
                    case 1: // CS: C clear
                    case 3: // VS: V clear
                    case 4: // HI: C clear
                        I4(0);
                        break;
                    default: // GT: !Z && !N: r > 0 signed
                        Result(Flags.Logic);
                        if (!_fl64) il.Emit(OpCodes.Conv_I4);
                        if (_fl64) il.Emit(OpCodes.Ldc_I8, 0L);
                        else I4(0);
                        il.Emit(OpCodes.Cgt);
                        break;
                }
                break;
            }
            case Flags.Add when c is 0 or 2:
                Result(Flags.Add);
                if (c == 0)
                {
                    if (!_fl64) Trunc();
                    il.Emit(OpCodes.Ldc_I8, 0L);
                    il.Emit(OpCodes.Ceq);
                }
                else
                {
                    Negative();
                }
                break;
            default:
            {
                MaterializeHere();
                switch (c)
                {
                    case 0:
                        NzcvBit(30);
                        break;
                    case 1:
                        NzcvBit(29);
                        break;
                    case 2:
                        NzcvBit(31);
                        break;
                    case 3:
                        NzcvBit(28);
                        break;
                    case 4: // HI: C && !Z
                        il.Emit(OpCodes.Ldloc, _nzcv);
                        I4(0x60000000);
                        il.Emit(OpCodes.And);
                        I4(0x20000000);
                        il.Emit(OpCodes.Ceq);
                        break;
                    case 5: // GE: N == V
                        NEqualsV();
                        break;
                    default: // GT: !Z && N == V
                        NEqualsV();
                        NzcvBit(30);
                        I4(1);
                        il.Emit(OpCodes.Xor);
                        il.Emit(OpCodes.And);
                        break;
                }
                break;
            }
        }
        if (invert)
        {
            I4(1);
            il.Emit(OpCodes.Xor);
        }
    }

    /// <summary>Pushes the flag operands a and b, as signed 32-bit values for a signed compare of 32-bit ones.</summary>
    private void Ab(bool signed)
    {
        _il.Emit(OpCodes.Ldloc, _fa);
        if (signed && !_fl64) _il.Emit(OpCodes.Conv_I4);
        _il.Emit(OpCodes.Ldloc, _fb);
        if (signed && !_fl64) _il.Emit(OpCodes.Conv_I4);
    }

    /// <summary>Pushes the result the flags are of.</summary>
    private void Result(Flags kind)
    {
        _il.Emit(OpCodes.Ldloc, _fa);
        if (kind == Flags.Logic) return;
        _il.Emit(OpCodes.Ldloc, _fb);
        _il.Emit(kind == Flags.Sub ? OpCodes.Sub : OpCodes.Add);
    }

    /// <summary>Replaces the result on the stack with 1 if it is negative (bit 63 or 31), else 0.</summary>
    private void Negative()
    {
        I4(_fl64 ? 63 : 31);
        _il.Emit(OpCodes.Shr_Un);
        _il.Emit(OpCodes.Conv_I4);
        I4(1);
        _il.Emit(OpCodes.And);
    }

    private void Overflow(Flags kind)
    {
        var il = _il;
        il.Emit(OpCodes.Ldloc, _fa);
        il.Emit(OpCodes.Ldloc, _fb);
        il.Emit(OpCodes.Xor);
        if (kind == Flags.Add) il.Emit(OpCodes.Not);
        il.Emit(OpCodes.Ldloc, _fa);
        Result(kind);
        il.Emit(OpCodes.Xor);
        il.Emit(OpCodes.And);
        Negative();
    }

    private void NzcvBit(int bit)
    {
        _il.Emit(OpCodes.Ldloc, _nzcv);
        I4(bit);
        _il.Emit(OpCodes.Shr_Un);
        I4(1);
        _il.Emit(OpCodes.And);
    }

    private void NEqualsV()
    {
        _il.Emit(OpCodes.Ldloc, _nzcv);
        I4(31);
        _il.Emit(OpCodes.Shr_Un);
        _il.Emit(OpCodes.Ldloc, _nzcv);
        I4(28);
        _il.Emit(OpCodes.Shr_Un);
        _il.Emit(OpCodes.Xor);
        I4(1);
        _il.Emit(OpCodes.And);
        I4(0);
        _il.Emit(OpCodes.Ceq);
    }

    // ---- instructions --------------------------------------------------------

    /// <summary>Emits one instruction; true if it ended the block (every path left it).</summary>
    private bool Insn(Insn i)
    {
        uint w = i.W;
        bool sf = Bits(w, 31, 31) == 1;
        int rd = (int)Bits(w, 4, 0), rn = (int)Bits(w, 9, 5), rm = (int)Bits(w, 20, 16);
        var il = _il;
        switch (i.Op)
        {
            case Op.Nop:
                return false;
            case Op.AddSubImm:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                ulong imm = (ulong)Bits(w, 21, 10) << (Bits(w, 22, 22) == 1 ? 12 : 0);
                Src(rn, true, sf);
                if (s)
                {
                    il.Emit(OpCodes.Stloc, _fa);
                    LdU(imm);
                    il.Emit(OpCodes.Stloc, _fb);
                    SetFlags(sub ? Flags.Sub : Flags.Add, sf);
                    if (rd == 31) return false;
                    Result(_fl);
                }
                else
                {
                    LdU(imm);
                    il.Emit(sub ? OpCodes.Sub : OpCodes.Add);
                }
                StX(rd, !s, sf);
                return false;
            }
            case Op.LogicImm:
            {
                uint opc = Bits(w, 30, 29);
                A64.BitMasks(Bits(w, 22, 22), Bits(w, 15, 10), Bits(w, 21, 16), true, sf ? 64 : 32, out ulong mask, out _);
                if (opc == 1 && rn == 31)
                {
                    LdU(mask);
                }
                else
                {
                    Src(rn, false, sf);
                    LdU(mask);
                    il.Emit(opc switch { 1 => OpCodes.Or, 2 => OpCodes.Xor, _ => OpCodes.And });
                }
                if (opc == 3)
                {
                    il.Emit(OpCodes.Stloc, _fa);
                    SetFlags(Flags.Logic, sf);
                    il.Emit(OpCodes.Ldloc, _fa);
                }
                StX(rd, opc != 3, sf);
                return false;
            }
            case Op.MovWide:
            {
                uint opc = Bits(w, 30, 29);
                int shift = 16 * (int)Bits(w, 22, 21);
                ulong imm = (ulong)Bits(w, 20, 5) << shift;
                if (opc == 3)
                {
                    Src(rd, false, true);
                    LdU(~(0xffffUL << shift));
                    il.Emit(OpCodes.And);
                    LdU(imm);
                    il.Emit(OpCodes.Or);
                }
                else
                {
                    LdU(opc == 0 ? ~imm : imm);
                }
                StX(rd, false, sf);
                return false;
            }
            case Op.Bitfield:
                Bitfield(w, sf, rd, rn);
                return false;
            case Op.Extract:
            {
                int lsb = (int)Bits(w, 15, 10), ds = sf ? 64 : 32;
                Src(rm, false, sf);
                if (lsb != 0 && rn == rm)
                {
                    RotateRight(lsb, sf); // ROR (immediate)
                }
                else if (lsb != 0)
                {
                    I4(lsb);
                    il.Emit(OpCodes.Shr_Un);
                    Src(rn, false, sf);
                    I4(ds - lsb);
                    il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Or);
                }
                StX(rd, false, sf);
                return false;
            }
            case Op.Adr:
                LdU(Bits(w, 31, 31) == 1 ? (Pc & ~0xfffUL) + (ulong)i.Off : Pc + (ulong)i.Off);
                StX(rd, false, true);
                return false;
            case Op.LogicReg:
            {
                uint opc = Bits(w, 30, 29);
                bool invert = Bits(w, 21, 21) == 1;
                if (opc == 1 && rn == 31 && !invert)
                {
                    Shifted(w, rm, sf);
                }
                else
                {
                    Src(rn, false, sf);
                    Shifted(w, rm, sf);
                    if (invert)
                    {
                        il.Emit(OpCodes.Not);
                        if (!sf) Trunc();
                    }
                    il.Emit(opc switch { 1 => OpCodes.Or, 2 => OpCodes.Xor, _ => OpCodes.And });
                }
                if (opc == 3)
                {
                    il.Emit(OpCodes.Stloc, _fa);
                    SetFlags(Flags.Logic, sf);
                    if (rd == 31) return false;
                    il.Emit(OpCodes.Ldloc, _fa);
                }
                StX(rd, false, sf);
                return false;
            }
            case Op.AddSubReg:
            case Op.AddSubExt:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1, ext = i.Op == Op.AddSubExt;
                Src(rn, ext, sf);
                if (ext)
                {
                    LdX(rm);
                    Extend((int)Bits(w, 15, 13), (int)Bits(w, 12, 10));
                    if (!sf) Trunc();
                }
                else
                {
                    Shifted(w, rm, sf);
                }
                if (s)
                {
                    il.Emit(OpCodes.Stloc, _fb);
                    il.Emit(OpCodes.Stloc, _fa);
                    SetFlags(sub ? Flags.Sub : Flags.Add, sf);
                    if (rd == 31) return false;
                    Result(_fl);
                }
                else
                {
                    il.Emit(sub ? OpCodes.Sub : OpCodes.Add);
                }
                StX(rd, ext && !s, sf);
                return false;
            }
            case Op.AddSubCarry:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                MaterializeHere();
                Src(rn, false, sf);
                Src(rm, false, sf);
                if (sub)
                {
                    il.Emit(OpCodes.Not);
                    if (!sf) Trunc();
                }
                if (s)
                {
                    il.Emit(OpCodes.Ldloc, _nzcv);
                    I4(sf ? 1 : 0);
                    il.Emit(OpCodes.Ldloca, _nzcv);
                    il.Emit(OpCodes.Call, typeof(BlockOps).GetMethod(nameof(BlockOps.AddWithCarry))!);
                }
                else
                {
                    il.Emit(OpCodes.Add);
                    NzcvBit(29);
                    il.Emit(OpCodes.Conv_U8);
                    il.Emit(OpCodes.Add);
                }
                StX(rd, false, sf);
                return false;
            }
            case Op.CondCompare:
            {
                bool sub = Bits(w, 30, 30) == 1, imm = Bits(w, 11, 11) == 1;
                var other = il.DefineLabel();
                var end = il.DefineLabel();
                Cond(Bits(w, 15, 12));
                il.Emit(OpCodes.Brfalse, other);
                Src(rn, false, sf);
                il.Emit(OpCodes.Stloc, _fa);
                if (imm) LdU(Bits(w, 20, 16));
                else Src(rm, false, sf);
                il.Emit(OpCodes.Stloc, _fb);
                Materialize(sub ? Flags.Sub : Flags.Add, sf);
                il.Emit(OpCodes.Br, end);
                il.MarkLabel(other);
                I4((int)(Bits(w, 3, 0) << 28));
                il.Emit(OpCodes.Stloc, _nzcv);
                il.MarkLabel(end);
                _fl = Flags.Mat;
                return false;
            }
            case Op.CondSelect:
            {
                uint op = Bits(w, 30, 30), o2 = Bits(w, 10, 10);
                var other = il.DefineLabel();
                var end = il.DefineLabel();
                Cond(Bits(w, 15, 12));
                il.Emit(OpCodes.Brfalse, other);
                Src(rn, false, sf);
                il.Emit(OpCodes.Br, end);
                il.MarkLabel(other);
                Src(rm, false, sf);
                if (op == 0 && o2 == 1)
                {
                    il.Emit(OpCodes.Ldc_I8, 1L);
                    il.Emit(OpCodes.Add);
                }
                else if (op == 1 && o2 == 0)
                {
                    il.Emit(OpCodes.Not);
                }
                else if (op == 1)
                {
                    il.Emit(OpCodes.Neg);
                }
                il.MarkLabel(end);
                StX(rd, false, sf);
                return false;
            }
            case Op.DataProc2:
            {
                uint opcode = Bits(w, 15, 10);
                Src(rn, false, sf);
                Src(rm, false, sf);
                switch (opcode)
                {
                    case 2:
                        Call(nameof(BlockOps.Udiv));
                        break;
                    case 3:
                        Call(sf ? nameof(BlockOps.Sdiv64) : nameof(BlockOps.Sdiv32));
                        break;
                    case 11:
                        Call(sf ? nameof(BlockOps.Ror64) : nameof(BlockOps.Ror32));
                        break;
                    default:
                        il.Emit(OpCodes.Conv_I4);
                        I4(sf ? 63 : 31);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Stloc, _sh);
                        if (opcode == 10 && !sf) il.Emit(OpCodes.Conv_I4);
                        il.Emit(OpCodes.Ldloc, _sh);
                        il.Emit(opcode switch { 8 => OpCodes.Shl, 9 => OpCodes.Shr_Un, _ => OpCodes.Shr });
                        if (opcode == 10 && !sf) il.Emit(OpCodes.Conv_U8);
                        break;
                }
                StX(rd, false, sf);
                return false;
            }
            case Op.DataProc1:
            {
                uint opcode = Bits(w, 15, 10);
                Src(rn, false, sf);
                Call(opcode switch
                {
                    0 => sf ? nameof(BlockOps.Rbit64) : nameof(BlockOps.Rbit32),
                    1 => nameof(BlockOps.Rev16),
                    2 => sf ? nameof(BlockOps.Rev32x) : nameof(BlockOps.Rev32),
                    3 => nameof(BlockOps.Rev64),
                    4 => sf ? nameof(BlockOps.Clz64) : nameof(BlockOps.Clz32),
                    _ => sf ? nameof(BlockOps.Cls64) : nameof(BlockOps.Cls32),
                });
                StX(rd, false, sf);
                return false;
            }
            case Op.DataProc3:
            {
                uint op31 = Bits(w, 23, 21);
                bool sub = Bits(w, 15, 15) == 1;
                int ra = (int)Bits(w, 14, 10);
                if (op31 is 2 or 6)
                {
                    Src(rn, false, true);
                    Src(rm, false, true);
                    Call(op31 == 2 ? nameof(BlockOps.Smulh) : nameof(BlockOps.Umulh));
                    StX(rd, false, true);
                    return false;
                }
                bool is64 = op31 == 0 ? sf : true;
                Src(ra, false, is64);
                LdX(rn);
                if (op31 == 1) { il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Conv_I8); }
                else if (op31 == 5) Trunc();
                LdX(rm);
                if (op31 == 1) { il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Conv_I8); }
                else if (op31 == 5) Trunc();
                il.Emit(OpCodes.Mul);
                il.Emit(sub ? OpCodes.Sub : OpCodes.Add);
                StX(rd, false, is64);
                return false;
            }
            case Op.B:
                if (Bits(w, 31, 31) == 1)
                {
                    LdU(Pc + 4);
                    StX(30, false, true);
                }
                ExitNext(Pc + (ulong)i.Off);
                return true;
            case Op.BCond:
            case Op.CB:
            case Op.TB:
            {
                var notTaken = il.DefineLabel();
                if (i.Op == Op.BCond)
                {
                    Cond(Bits(w, 3, 0));
                    il.Emit(OpCodes.Brfalse, notTaken);
                }
                else if (i.Op == Op.CB)
                {
                    Src(i.Rt, false, sf);
                    il.Emit(Bits(w, 24, 24) == 1 ? OpCodes.Brfalse : OpCodes.Brtrue, notTaken);
                }
                else
                {
                    LdX(i.Rt);
                    I4((int)(Bits(w, 31, 31) << 5 | Bits(w, 23, 19)));
                    il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Ldc_I8, 1L);
                    il.Emit(OpCodes.And);
                    il.Emit(Bits(w, 24, 24) == 1 ? OpCodes.Brfalse : OpCodes.Brtrue, notTaken);
                }
                if (_k < _n - 1)
                {
                    // In an exclusive sequence (Translate): taken, it leaves the block here.
                    il.Emit(OpCodes.Ldloc, _budget);
                    il.Emit(OpCodes.Ldc_I8, (long)(_n - _k - 1));
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, _budget);
                    ExitNext(Pc + (ulong)i.Off);
                    il.MarkLabel(notTaken);
                    return false;
                }
                ExitNext(Pc + (ulong)i.Off);
                il.MarkLabel(notTaken);
                ExitNext(Pc + 4);
                return true;
            }
            case Op.BR:
                LdX(i.Rn);
                // TBI: the top byte of a branch target is not part of it (A64.Untag).
                il.Emit(OpCodes.Call, typeof(A64).GetMethod(nameof(A64.Untag))!);
                if (Bits(w, 24, 21) == 1)
                {
                    il.Emit(OpCodes.Stloc, _t);
                    LdU(Pc + 4);
                    StX(30, false, true);
                    il.Emit(OpCodes.Ldloc, _t);
                }
                ExitDynamic();
                return true;
            case Op.Svc:
                SetReason(Exit.Syscall);
                LdU(Pc + 4);
                ExitDynamic(chain: false);
                return true;
            case Op.Mrs:
                switch (i.Sys)
                {
                    case 1:
                        State(L.Tpidr);
                        il.Emit(OpCodes.Ldind_I8);
                        break;
                    case 2:
                        MaterializeHere();
                        il.Emit(OpCodes.Ldloc, _nzcv);
                        il.Emit(OpCodes.Conv_U8);
                        break;
                    case 4:
                        State(L.VRegs);
                        il.Emit(OpCodes.Ldind_I);
                        I4(-20);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldind_U4);
                        il.Emit(OpCodes.Conv_U8);
                        break;
                    case 5:
                        State(L.Counter);
                        il.Emit(OpCodes.Ldind_I8);
                        il.Emit(OpCodes.Ldloc, _budget);
                        il.Emit(OpCodes.Sub);
                        il.Emit(OpCodes.Ldc_I8, (long)(_n - _k));
                        il.Emit(OpCodes.Sub);
                        break;
                    default:
                        LdU(i.Const);
                        break;
                }
                StX(i.Rt, false, true);
                return false;
            case Op.Msr:
                if (i.Sys == 1)
                {
                    State(L.Tpidr);
                    LdX(i.Rt);
                    il.Emit(OpCodes.Stind_I8);
                }
                else
                {
                    LdX(i.Rt);
                    il.Emit(OpCodes.Conv_U4);
                    I4(unchecked((int)0xf0000000));
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Stloc, _nzcv);
                    _fl = Flags.Mat;
                }
                return false;
            case Op.DcZva:
                LdX(i.Rt);
                LdU(~63UL);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, _va);
                Access(64, true);
                il.Emit(OpCodes.Ldloc, _p);
                I4(0);
                I4(64);
                il.Emit(OpCodes.Initblk);
                return false;
            case Op.LoadStore:
                if (i.Excl == 1) Exclusive(i);
                else if (i.Excl >= 3) Atomic(i);
                else LoadStore(i);
                return false;
            case Op.Simd when i.Sop == SimdOp.Helper:
                Helper(i);
                return false;
            case Op.Simd:
                Simd(i, rd, rn, rm);
                return false;
            default:
                throw new InvalidOperationException("instruction kwemu runs: " + w.ToString("x8"));
        }
    }

    private void LdV()
    {
        _vregs ??= _il.DeclareLocal(typeof(nint));
        _il.Emit(OpCodes.Ldloc, _vregs);
    }

    private void Simd(Insn i, int rd, int rn, int rm)
    {
        var il = _il;
        int q = i.Q ? 1 : 0;
        LdV();
        switch (i.Sop)
        {
            case SimdOp.DupGen:
                I4(rd);
                LdX(rn);
                I4(i.Esize);
                I4(q);
                Call(nameof(BlockOps.DupGen));
                break;
            case SimdOp.MovImm:
                I4(rd);
                LdU(i.Const);
                I4(q);
                I4(i.Mode2);
                Call(nameof(BlockOps.MovImm));
                break;
            case SimdOp.Umov:
                I4(rn);
                I4(i.Index);
                I4(i.Esize);
                Call(nameof(BlockOps.Umov));
                StX(rd, false, true);
                break;
            case SimdOp.InsGen:
                I4(rd);
                I4(i.Index);
                I4(i.Esize);
                LdX(rn);
                Call(nameof(BlockOps.InsGen));
                break;
            case SimdOp.Logic:
                I4(rd);
                I4(rn);
                I4(rm);
                I4(i.Mode2);
                I4(q);
                Call(nameof(BlockOps.Logic));
                break;
            case SimdOp.CmEq:
                I4(rd);
                I4(rn);
                I4(rm);
                I4(i.Esize);
                I4(q);
                I4(i.Mode2);
                Call(nameof(BlockOps.CmEq));
                break;
            case SimdOp.FmovTo:
                I4(rd);
                LdX(rn);
                I4(i.Esize);
                I4(i.Index);
                Call(nameof(BlockOps.FmovTo));
                break;
            case SimdOp.FmovFrom:
                I4(rn);
                I4(i.Esize);
                I4(i.Index);
                Call(nameof(BlockOps.FmovFrom));
                StX(rd, false, true);
                break;
            default:
                il.Emit(OpCodes.Pop);
                throw new InvalidOperationException("SIMD instruction kwemu runs: " + i.W.ToString("x8"));
        }
    }

    /// <summary>
    /// LDXR and STXR (and their acquire/release forms) with the translated code's own monitor: a
    /// store-exclusive succeeds if the monitor holds its address and the memory still the value
    /// the load read; one whose monitor is not set here goes to kwemu (with its monitor).
    /// </summary>
    private void Exclusive(Insn i)
    {
        var il = _il;
        int bytes = 1 << i.Size;
        // Translate pairs a store with its load (in the block, only register work between that can
        // run again): where the store cannot be made here, the block exits at the load, and kwemu runs
        // the sequence again, with its own monitor, through the store.
        if (i.Load) _exK = _k;
        else _exitK = _exK;
        LdX(i.Rn, true);
        il.Emit(OpCodes.Stloc, _va);
        if (bytes > 1)
        {
            il.Emit(OpCodes.Ldloc, _va);
            il.Emit(OpCodes.Ldc_I8, (long)(bytes - 1));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, ExitHere());
        }
        if (i.Load)
        {
            Access(bytes, false);
            GLoad(i, 0);
            il.Emit(OpCodes.Stloc, _t);
            State(L.ExAddr);
            il.Emit(OpCodes.Ldloc, _va);
            il.Emit(OpCodes.Stind_I8);
            State(L.ExVal);
            il.Emit(OpCodes.Ldloc, _t);
            il.Emit(OpCodes.Stind_I8);
            il.Emit(OpCodes.Ldloc, _t);
            StX(i.Rt, false, true);
            return;
        }
        State(L.ExAddr);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, _va);
        il.Emit(OpCodes.Bne_Un, ExitHere());
        Access(bytes, true);
        var fail = il.DefineLabel();
        var done = il.DefineLabel();
        GLoad(i, 0);
        State(L.ExVal);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Bne_Un, fail);
        GStore(i, i.Rt, 0);
        il.Emit(OpCodes.Ldc_I8, 0L);
        StX(i.Rs, false, true);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(fail);
        il.Emit(OpCodes.Ldc_I8, 1L);
        StX(i.Rs, false, true);
        il.MarkLabel(done);
        State(L.ExAddr);
        il.Emit(OpCodes.Ldc_I8, -1L);
        il.Emit(OpCodes.Stind_I8);
        _exitK = _exK = -1;
    }

    /// <summary>An instruction <see cref="SimdFp"/> runs on the state (kwemu if it refuses).</summary>
    private void Helper(Insn i)
    {
        var il = _il;
        if ((i.HFlags & SimdFp.ReadsFlags) != 0)
        {
            MaterializeHere();
            State(L.Nzcv);
            il.Emit(OpCodes.Ldloc, _nzcv);
            il.Emit(OpCodes.Stind_I4);
        }
        for (int r = 0; r < 31; r++)
        {
            if ((i.XRead >> r & 1) == 0) continue;
            State(L.X + 8 * r);
            LdX(r);
            il.Emit(OpCodes.Stind_I8);
        }
        var exit = ExitHere();
        il.Emit(OpCodes.Ldarg_1);
        I4((int)i.W);
        I4((int)i.Hop);
        il.Emit(OpCodes.Call, typeof(SimdFp).GetMethod(nameof(SimdFp.Exec))!);
        il.Emit(OpCodes.Brtrue, exit);
        if (i.XWrite >= 0)
        {
            State(L.X + 8 * i.XWrite);
            il.Emit(OpCodes.Ldind_I8);
            StX(i.XWrite, false, true);
        }
        if ((i.HFlags & SimdFp.WritesFlags) != 0)
        {
            State(L.Nzcv);
            il.Emit(OpCodes.Ldind_I4);
            il.Emit(OpCodes.Stloc, _nzcv);
            _fl = Flags.Mat;
        }
    }

    /// <summary>CAS and the LSE atomics (<see cref="BlockOps.Atomic"/>); a misaligned address goes to kwemu.</summary>
    private void Atomic(Insn i)
    {
        var il = _il;
        int bytes = 1 << i.Size;
        LdX(i.Rn, true);
        il.Emit(OpCodes.Stloc, _va);
        if (bytes > 1)
        {
            il.Emit(OpCodes.Ldloc, _va);
            il.Emit(OpCodes.Ldc_I8, (long)(bytes - 1));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, ExitHere());
        }
        Access(bytes, true);
        At(0);
        LdX(i.Rs);
        LdX(i.Rt);
        I4(i.Size);
        I4(i.Excl == 3 ? 9 : i.Mode2);
        Call(nameof(BlockOps.Atomic));
        StX(i.Excl == 3 ? i.Rs : i.Rt, false, true);
    }

    private static readonly MethodInfo s_ror64 = typeof(System.Numerics.BitOperations).GetMethod(nameof(System.Numerics.BitOperations.RotateRight), [typeof(ulong), typeof(int)])!;
    private static readonly MethodInfo s_ror32 = typeof(System.Numerics.BitOperations).GetMethod(nameof(System.Numerics.BitOperations.RotateRight), [typeof(uint), typeof(int)])!;

    /// <summary>Rotates the (zero-extended, if 32-bit) value on the stack right by n: an x64 ror.</summary>
    private void RotateRight(int n, bool sf)
    {
        if (!sf) _il.Emit(OpCodes.Conv_U4);
        I4(n);
        _il.Emit(OpCodes.Call, sf ? s_ror64 : s_ror32);
        if (!sf) _il.Emit(OpCodes.Conv_U8);
    }

    private void Call(string name) => _il.Emit(OpCodes.Call, typeof(BlockOps).GetMethod(name)!);

    /// <summary>Pushes Rm shifted as a shifted-register operand (LSL, LSR, ASR, ROR by imm6).</summary>
    private void Shifted(uint w, int rm, bool sf)
    {
        var il = _il;
        uint type = Bits(w, 23, 22);
        int amount = (int)Bits(w, 15, 10);
        Src(rm, false, sf);
        if (amount == 0) return;
        switch (type)
        {
            case 0:
                I4(amount);
                il.Emit(OpCodes.Shl);
                if (!sf) Trunc();
                break;
            case 1:
                I4(amount);
                il.Emit(OpCodes.Shr_Un);
                break;
            case 2:
                if (!sf) il.Emit(OpCodes.Conv_I4);
                I4(amount);
                il.Emit(OpCodes.Shr);
                if (!sf) Trunc();
                break;
            default:
                RotateRight(amount, sf);
                break;
        }
    }

    /// <summary>Extends the 64-bit value on the stack as ExtendReg(option) and shifts it left.</summary>
    private void Extend(int option, int shift)
    {
        var il = _il;
        switch (option)
        {
            case 0: il.Emit(OpCodes.Conv_U1); il.Emit(OpCodes.Conv_U8); break;
            case 1: il.Emit(OpCodes.Conv_U2); il.Emit(OpCodes.Conv_U8); break;
            case 2: il.Emit(OpCodes.Conv_U4); il.Emit(OpCodes.Conv_U8); break;
            case 4: il.Emit(OpCodes.Conv_I1); il.Emit(OpCodes.Conv_I8); break;
            case 5: il.Emit(OpCodes.Conv_I2); il.Emit(OpCodes.Conv_I8); break;
            case 6: il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Conv_I8); break;
        }
        if (shift != 0)
        {
            I4(shift);
            il.Emit(OpCodes.Shl);
        }
    }

    private static ulong Ones(int k) => k >= 64 ? ulong.MaxValue : (1UL << k) - 1;

    /// <summary>SBFM, BFM, UBFM, by their aliases' forms (bitfield extract or insert).</summary>
    private void Bitfield(uint w, bool sf, int rd, int rn)
    {
        var il = _il;
        uint opc = Bits(w, 30, 29);
        int r = (int)Bits(w, 21, 16), s = (int)Bits(w, 15, 10), ds = sf ? 64 : 32;
        if (opc == 2)
        {
            Src(rn, false, sf);
            if (s >= r)
            {
                if (r != 0)
                {
                    I4(r);
                    il.Emit(OpCodes.Shr_Un);
                }
                if (s - r + 1 < ds)
                {
                    LdU(Ones(s - r + 1));
                    il.Emit(OpCodes.And);
                }
            }
            else
            {
                LdU(Ones(s + 1));
                il.Emit(OpCodes.And);
                I4(ds - r);
                il.Emit(OpCodes.Shl);
            }
            StX(rd, false, sf);
            return;
        }
        if (opc == 0)
        {
            Src(rn, false, sf);
            I4(63 - s);
            il.Emit(OpCodes.Shl);
            if (s >= r)
            {
                I4(63 - s + r);
                il.Emit(OpCodes.Shr);
            }
            else
            {
                I4(63 - s);
                il.Emit(OpCodes.Shr);
                I4(ds - r);
                il.Emit(OpCodes.Shl);
            }
            StX(rd, false, sf);
            return;
        }
        // BFM: BFXIL or BFI.
        ulong mask;
        Src(rn, false, sf);
        if (s >= r)
        {
            mask = Ones(s - r + 1);
            if (r != 0)
            {
                I4(r);
                il.Emit(OpCodes.Shr_Un);
            }
        }
        else
        {
            mask = Ones(s + 1) << (ds - r);
            I4(ds - r);
            il.Emit(OpCodes.Shl);
        }
        LdU(mask);
        il.Emit(OpCodes.And);
        Src(rd, false, sf);
        LdU(~mask);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Or);
        StX(rd, false, sf);
    }

    /// <summary>
    /// Has _p the host address of the access of bytes at the guest address in _va, write or read,
    /// through the TLB; or leaves the block for kwemu to run the instruction.
    /// </summary>
    private void Access(int bytes, bool write)
    {
        var il = _il;
        var miss = il.DefineLabel();
        var done = il.DefineLabel();
        int tag = L.Tlb + (write ? 16 : 0);
        // e = state + ((va >> 12) & (sets - 1)) * 32
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, _va);
        I4(12 - 5);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Conv_I);
        I4((L.TlbSets - 1) << 5);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, _e);
        il.Emit(OpCodes.Ldloc, _e);
        I4(tag);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, _va);
        if (bytes > 1)
        {
            il.Emit(OpCodes.Ldc_I8, (long)(bytes - 1));
            il.Emit(OpCodes.Add);
        }
        I4(12);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Bne_Un, miss);
        il.Emit(OpCodes.Ldloc, _e);
        I4(tag + 8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Ldloc, _va);
        I4(0xfff);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, _p);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(miss);
        // The second way, here rather than in the miss call: two pages of one set that take
        // turns (a stack page and a data page 16 MiB apart) hit it.
        var slow = il.DefineLabel();
        int tag2 = L.Tlb2 + (write ? 16 : 0);
        il.Emit(OpCodes.Ldloc, _e);
        I4(tag2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I8);
        il.Emit(OpCodes.Ldloc, _va);
        if (bytes > 1)
        {
            il.Emit(OpCodes.Ldc_I8, (long)(bytes - 1));
            il.Emit(OpCodes.Add);
        }
        I4(12);
        il.Emit(OpCodes.Shr_Un);
        il.Emit(OpCodes.Bne_Un, slow);
        il.Emit(OpCodes.Ldloc, _e);
        I4(tag2 + 8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldind_I);
        il.Emit(OpCodes.Ldloc, _va);
        I4(0xfff);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, _p);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(slow);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, _va);
        I4(bytes | (write ? 1 << 16 : 0));
        il.Emit(OpCodes.Call, s_miss);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, _p);
        il.Emit(OpCodes.Brfalse, ExitHere());
        il.MarkLabel(done);
    }

    private void LoadStore(Insn i)
    {
        var il = _il;
        int bytes = 1 << i.Size;
        int total = i.Regs * bytes;
        // The address.
        switch (i.Mode)
        {
            case Mode.Literal:
                LdU(Pc + (ulong)i.Off);
                break;
            case Mode.Post:
                LdX(i.Rn, true);
                break;
            case Mode.Reg:
                LdX(i.Rn, true);
                LdX(i.Rm);
                Extend(i.Option, i.Amount);
                il.Emit(OpCodes.Add);
                break;
            default:
                LdX(i.Rn, true);
                if (i.Imm != 0)
                {
                    il.Emit(OpCodes.Ldc_I8, i.Imm);
                    il.Emit(OpCodes.Add);
                }
                break;
        }
        il.Emit(OpCodes.Stloc, _va);
        Access(total, !i.Load);
        // The data.
        if (i.Simd)
        {
            _vregs ??= il.DeclareLocal(typeof(nint));
            if (i.Selem != 0) StructAccess(i);
            else for (int k = 0; k < i.Regs; k++) VAccess(i.Reg(k), k * bytes, i);
        }
        else if (i.Load)
        {
            // Both loads before either register is written: a pair may load its base register.
            GLoad(i, 0);
            if (i.Pair)
            {
                GLoad(i, bytes);
                StX(i.Rt2, false, true);
            }
            StX(i.Rt, false, true);
        }
        else
        {
            GStore(i, i.Rt, 0);
            if (i.Pair) GStore(i, i.Rt2, bytes);
        }
        // Write-back.
        if (i.Mode == Mode.Pre)
        {
            il.Emit(OpCodes.Ldloc, _va);
            StX(i.Rn, true, true);
        }
        else if (i.PostRm)
        {
            il.Emit(OpCodes.Ldloc, _va);
            LdX(i.Rm);
            il.Emit(OpCodes.Add);
            StX(i.Rn, true, true);
        }
        else if (i.Mode == Mode.Post)
        {
            il.Emit(OpCodes.Ldloc, _va);
            il.Emit(OpCodes.Ldc_I8, i.Imm);
            il.Emit(OpCodes.Add);
            StX(i.Rn, true, true);
        }
    }

    private void At(int offset)
    {
        _il.Emit(OpCodes.Ldloc, _p);
        if (offset != 0)
        {
            I4(offset);
            _il.Emit(OpCodes.Add);
        }
    }

    /// <summary>Pushes a general register's load from _p + offset, extended to 64 bits.</summary>
    private void GLoad(Insn i, int offset)
    {
        var il = _il;
        At(offset);
        bool signed = i.Sext != 0;
        switch (i.Size)
        {
            case 0: il.Emit(signed ? OpCodes.Ldind_I1 : OpCodes.Ldind_U1); break;
            case 1: il.Emit(signed ? OpCodes.Ldind_I2 : OpCodes.Ldind_U2); break;
            case 2: il.Emit(signed ? OpCodes.Ldind_I4 : OpCodes.Ldind_U4); break;
            default: il.Emit(OpCodes.Ldind_I8); return;
        }
        // An int32 on the stack: to 64 bits sign-extended, or as a 32-bit value zero-extended.
        il.Emit(i.Sext == 64 ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
    }

    private void GStore(Insn i, int rt, int offset)
    {
        At(offset);
        LdX(rt);
        if (i.Size < 3) _il.Emit(OpCodes.Conv_U4);
        _il.Emit(i.Size switch { 0 => OpCodes.Stind_I1, 1 => OpCodes.Stind_I2, 2 => OpCodes.Stind_I4, _ => OpCodes.Stind_I8 });
    }

    /// <summary>An interleaving or single-lane load or store, element by element (<see cref="A64.StructMoves"/>).</summary>
    private void StructAccess(Insn i)
    {
        var il = _il;
        var (ld, st) = i.Esize switch
        {
            1 => (OpCodes.Ldind_U1, OpCodes.Stind_I1),
            2 => (OpCodes.Ldind_U2, OpCodes.Stind_I2),
            4 => (OpCodes.Ldind_U4, OpCodes.Stind_I4),
            _ => (OpCodes.Ldind_I8, OpCodes.Stind_I8),
        };
        void V(int off)
        {
            il.Emit(OpCodes.Ldloc, _vregs!);
            I4(off);
            il.Emit(OpCodes.Add);
        }
        foreach (var (_, voff, moff) in A64.StructMoves(i))
        {
            if (i.Load)
            {
                V(voff);
                At(moff);
            }
            else
            {
                At(moff);
                V(voff);
            }
            il.Emit(ld);
            il.Emit(st);
        }
        if (A64.ZeroUpper(i))
        {
            for (int k = 0; k < i.Regs; k++)
            {
                V(16 * i.Reg(k) + 8);
                il.Emit(OpCodes.Ldc_I8, 0L);
                il.Emit(OpCodes.Stind_I8);
            }
        }
    }

    /// <summary>A V register's load or store at _p + offset: a load zeroes the register's bytes past those loaded.</summary>
    private void VAccess(int v, int offset, Insn i)
    {
        var il = _il;
        void Reg(int part)
        {
            il.Emit(OpCodes.Ldloc, _vregs!);
            I4(16 * v + part);
            il.Emit(OpCodes.Add);
        }
        if (i.Load)
        {
            Reg(0);
            At(offset);
            switch (i.Size)
            {
                case 0: il.Emit(OpCodes.Ldind_U1); il.Emit(OpCodes.Conv_U8); break;
                case 1: il.Emit(OpCodes.Ldind_U2); il.Emit(OpCodes.Conv_U8); break;
                case 2: il.Emit(OpCodes.Ldind_U4); il.Emit(OpCodes.Conv_U8); break;
                default: il.Emit(OpCodes.Ldind_I8); break;
            }
            il.Emit(OpCodes.Stind_I8);
            Reg(8);
            if (i.Size == 4)
            {
                At(offset + 8);
                il.Emit(OpCodes.Ldind_I8);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I8, 0L);
            }
            il.Emit(OpCodes.Stind_I8);
            return;
        }
        At(offset);
        Reg(0);
        switch (i.Size)
        {
            case 0: il.Emit(OpCodes.Ldind_U1); il.Emit(OpCodes.Stind_I1); break;
            case 1: il.Emit(OpCodes.Ldind_U2); il.Emit(OpCodes.Stind_I2); break;
            case 2: il.Emit(OpCodes.Ldind_U4); il.Emit(OpCodes.Stind_I4); break;
            default: il.Emit(OpCodes.Ldind_I8); il.Emit(OpCodes.Stind_I8); break;
        }
        if (i.Size == 4)
        {
            At(offset + 8);
            Reg(8);
            il.Emit(OpCodes.Ldind_I8);
            il.Emit(OpCodes.Stind_I8);
        }
    }
}
