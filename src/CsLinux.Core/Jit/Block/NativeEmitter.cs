using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Translates a region of guest blocks (as <see cref="BlockEmitter"/> takes them) to x64 machine
/// code that runs in <see cref="NativeCode"/>: the same work as the IL, without .NET's JIT.
/// </summary>
/// <remarks>
/// The guest registers of <see cref="NativeCode.Map"/> stay in host registers across blocks and
/// regions (a jump from one region to another is a jump), the others are read and written in the
/// state. Each block charges its instructions to the budget in the state on entry. Flags are kept
/// as in the IL (what set them, operands in the state's FlagA and FlagB) and, while nothing has
/// changed them since, in the host's flags: a condition right after a compare is one Jcc. Loads
/// and stores look the TLB up inline (two ways), and call <see cref="NativeCode.Miss"/> when both
/// miss. A branch out goes through the native jump cache to the next region's code, or back to
/// the dispatcher.
/// </remarks>
internal sealed partial class NativeEmitter
{
    private enum Flags : byte { Incoming, Mat, Sub, Add, Logic }

    /// <summary>The host register of each guest register in this region (fixed and pooled ones), else Rsp.</summary>
    private readonly R[] _map;
    /// <summary>The pooled guest registers: loaded on entry, stored on every way out.</summary>
    private readonly List<int> _pooled;
    /// <summary>
    /// The fixed guest registers whose host register a loop of the region gives to a busier one:
    /// stored on entry, reloaded on every way out.
    /// </summary>
    private readonly List<int> _lent;
    /// <summary>The guest registers the region may write (a bit each).</summary>
    private readonly uint _written;
    /// <summary>The guest registers a path from the region's entry may have written by here (pooled ones are stored on the way out).</summary>
    private uint _wmask;

    private readonly X64 _a;
    private readonly NativeCode _code;
    private readonly long _jump;
    private readonly (ulong Pc, Insn[] Code)[] _blocks;
    private readonly int[] _starts;
    private readonly List<int> _returns;
    /// <summary>The region's loops: from a back branch's target to the branch.</summary>
    private readonly List<(ulong From, ulong To)> _loops;
    /// <summary>For each loop, the registers it sets other than by adding a constant.</summary>
    private readonly List<uint> _moved;
    /// <summary>
    /// The cold paths, emitted after the hot code in order (one may add others). The common ones
    /// are plain records, not closures: emitting a region allocated about 6 KB of them, and the
    /// collections that came of it stopped the guest's thread too.
    /// </summary>
    private readonly List<ColdPath> _cold;

    private enum ColdKind : byte { Call, Budget, ToStub, Unlinked, Miss, MissRcx, Line, KwemuExit }

    /// <summary>A cold path (<see cref="_cold"/>): Call runs Act; the others' fields are what <see cref="EmitCold"/> says.</summary>
    private readonly record struct ColdPath(ColdKind Kind, int L1 = 0, int L2 = 0, int L3 = 0, int N = 0, ulong P = 0, uint M = 0, bool Flag = false, Action? Act = null);

    private void ColdAct(Action act) => _cold.Add(new ColdPath(ColdKind.Call, Act: act));

    private void EmitCold(in ColdPath c)
    {
        var a = _a;
        switch (c.Kind)
        {
            case ColdKind.Call:
                c.Act!();
                break;
            case ColdKind.Budget:
                // Out of budget at a block's start (L1), its n (N) instructions given back.
                a.Bind(c.L1);
                a.AluImm(X64.Add, S(L.Budget), c.N);
                a.StoreImm(S(L.Reason), Exit.Budget, 4);
                a.MovImm(R.Rax, c.P);
                Leave(c.M);
                break;
            case ColdKind.ToStub:
                // An instruction's exit to kwemu (L1): its index (P) in eax, on to the block's shared exit (L2).
                a.Bind(c.L1);
                a.MovImm(R.Rax, c.P);
                a.Jmp(c.L2);
                break;
            case ColdKind.Unlinked:
                // A link site not linked yet (L1): out with the pc (P) and the site (N).
                a.Bind(c.L1);
                if (c.Flag) Count(8);
                a.MovImm(R.Rax, c.P);
                a.StoreImm(S(L.LinkSite), c.N + 1, 4);
                a.JmpTo(_code.Exit);
                break;
            case ColdKind.Miss or ColdKind.MissRcx:
                // A TLB miss (L1) back to its hit (L2) or the exit (L3); the stub's inputs: rax the
                // address, rdx the tag (it finds the set itself); N the size and whether it writes.
                a.Bind(c.L1);
                if (c.Kind == ColdKind.MissRcx)
                {
                    a.Mov(R.Rdx, R.Rax);
                    a.Mov(R.Rax, R.Rcx);
                }
                a.MovImm(R.R11, (ulong)c.N);
                a.CallTo(_code.MissStub[(c.N >> 16) & 1]);
                a.Test(R.Rdx, R.Rdx);
                a.J(CC.E, c.L3);
                a.Jmp(c.L2);
                break;
            case ColdKind.Line:
                LineMiss(c);
                break;
            case ColdKind.KwemuExit:
                // A block's shared exit to kwemu (L1): the instruction's index in eax; the block's n
                // (N) and pc (P), the flags' state (L2, Flag) and the registers written (M).
                a.Bind(c.L1);
                if (c.N >= 0) // N < 0: the block charged nothing (its region's check did, BudgetCharges)
                {
                    a.AluImm(X64.Add, S(L.Budget), c.N);
                    a.Alu(X64.Sub, S(L.Budget), R.Rax);
                }
                Spill((Flags)c.L2, c.Flag);
                a.StoreImm(S(L.Reason), Exit.Kwemu, 4);
                a.Shift(X64.Shl, R.Rax, 2);
                a.MovImm(R.Rcx, c.P);
                a.Alu(X64.Add, R.Rax, R.Rcx);
                Leave(c.M);
                break;
        }
    }
    private int _bi, _k, _n;
    private ulong _pc0;
    private Insn[] _insns = [];
    private Insn _cur;
    private Flags _fl;
    private bool _fl64;
    /// <summary>The host flags are those of what set the guest's (a lazy kind), as a compare of FlagA and FlagB would set them.</summary>
    private bool _host;
    private int _exK = -1, _exitK = -1;
    /// <summary>What the block being emitted took from the budget at its start (<see cref="BudgetCharges"/>): 0, none, and none to give back.</summary>
    private int _charge;

    /// <summary>What a way from the block's start runs at most before it leaves the region or comes to a block that charges: charged already as it starts.</summary>
    private int _onward;

    private NativeEmitter(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks)
    {
        _code = code;
        _jump = jump;
        _blocks = blocks;
        _a = code.Assembler;
        _a.Reset();
        // The collections of the thread's last region, emptied: emitting allocates little (the
        // collections that came of it stopped the guest's thread too).
        var sc = t_scratch ??= new Scratch();
        sc.Clear();
        (_map, _pooled, _lent, _returns, _loops, _moved, _cold) = (sc.Map, sc.Pooled, sc.Lent, sc.Returns, sc.Loops, sc.Moved, sc.Cold);
        (_pending, _marks, _exits, _sites, _scratch) = (sc.Pending, sc.Marks, sc.Exits, sc.Sites, sc);
        NativeCode.Map.CopyTo(_map, 0);
        // The pool goes to the registers the region names most (twice or more), loops counting more.
        Span<int> count = stackalloc int[32];
        int sp31 = 0;
        var loops = _loops;
        foreach (var (bpc, insns) in blocks)
            for (int k = 0; k < insns.Length; k++)
            {
                var i = insns[k];
                if (i.Op is Op.B or Op.BCond or Op.CB or Op.TB && i.Off <= 0)
                {
                    ulong pc = bpc + 4 * (ulong)k, target = pc + (ulong)i.Off;
                    if (IndexOf(blocks, target) >= 0) loops.Add((target, pc));
                }
            }
        // The loops that stay in the region while they go round: no call, indirect branch or
        // system call in them. Only those lend registers and weigh their uses: a loop that leaves
        // the region on its way round stores and loads the lent registers each time (a shell's
        // loop got 4% slower with registers lent across its calls, a JavaScript loop without
        // calls 25% faster).
        var tight = sc.Tight;
        foreach (var (from, to) in loops)
        {
            bool leaves = false;
            foreach (var (bpc, insns) in blocks)
                for (int k = 0; k < insns.Length && !leaves; k++)
                {
                    ulong pc = bpc + 4 * (ulong)k;
                    if (pc >= from && pc <= to && (insns[k].Op is Op.BR or Op.Svc || insns[k].Op == Op.B && A64.Bits(insns[k].W, 31, 31) == 1)) leaves = true;
                }
            if (!leaves) tight.Add((from, to));
        }
        foreach (var (bpc, insns) in blocks)
            for (int k = 0; k < insns.Length; k++)
            {
                var i = insns[k];
                ulong pc = bpc + 4 * (ulong)k;
                int weight = InAnyLoop(tight, pc) ? 16 : 1;
                uint w = i.W;
                count[(int)(w & 31)] += weight;
                count[(int)(w >> 5 & 31)] += weight;
                count[(int)(w >> 16 & 31)] += weight;
                count[(int)(w >> 10 & 31)] += weight;
                // 31 is sp only as a base or in an immediate (or extended) add or subtract.
                bool sp = i.Op is Op.LoadStore && i.Rn == 31 || i.Op is Op.AddSubImm or Op.AddSubExt && ((w & 31) == 31 || (w >> 5 & 31) == 31);
                sp31 += sp ? 2 * weight : 0;
                // What the instruction may write: rd (Rt), and for a load or store Rt2, a written-back
                // base and a status register.
                _written |= Writes(i);
            }
        count[31] = sp31;
        // The registers each loop sets other than by adding a constant to them: a base among them
        // tends to move from page to page (a list's next node), one not among them to stay or step.
        foreach (var (from, to) in loops)
        {
            uint moved = 0;
            foreach (var (bpc, insns) in blocks)
                for (int k = 0; k < insns.Length; k++)
                {
                    ulong pc = bpc + 4 * (ulong)k;
                    if (pc < from || pc > to) continue;
                    moved |= Moves(insns[k]);
                }
            _moved.Add(moved);
        }
        foreach (var host in NativeCode.Pool)
        {
            int best = -1;
            for (int r = 0; r < 32; r++)
                if (_map[r] == R.Rsp && count[r] >= 2 && (best < 0 || count[r] > count[best])) best = r;
            if (best < 0) break;
            _map[best] = host;
            _pooled.Add(best);
        }
        // A loop that stays in the region may borrow the host register of a fixed one it names
        // little, for one it names often.
        if (tight.Count > 0)
            while (true)
            {
                int best = -1, idle = -1;
                for (int r = 0; r < 32; r++)
                    if (_map[r] == R.Rsp && !_lent.Contains(r) && (best < 0 || count[r] > count[best])) best = r;
                for (int r = 0; r < 31; r++)
                    if (_map[r] != R.Rsp && !_pooled.Contains(r) && (idle < 0 || count[r] < count[idle])) idle = r;
                if (best < 0 || idle < 0 || count[best] < 32 || count[best] < count[idle] + 32) break;
                _map[best] = _map[idle];
                _map[idle] = R.Rsp;
                _lent.Add(idle);
                _pooled.Add(best);
            }
        _starts = sc.Starts.Length >= blocks.Length ? sc.Starts : sc.Starts = new int[Math.Max(blocks.Length, 2 * sc.Starts.Length)];
        for (int i = 0; i < blocks.Length; i++) _starts[i] = _a.NewLabel();
        for (int j = 0; j < blocks.Length; j++)
            foreach (var (bpc, bcode) in blocks)
                if (bcode[^1] is { Op: Op.B } bl && A64.Bits(bl.W, 31, 31) == 1 && bpc + 4 * (ulong)bcode.Length == blocks[j].Pc)
                {
                    _returns.Add(j);
                    break;
                }
    }

    private readonly Scratch _scratch;

    [ThreadStatic] private static Scratch? t_scratch;

    /// <summary>A thread's emitter collections, used again for each region it emits.</summary>
    private sealed class Scratch
    {
        public readonly R[] Map = new R[NativeCode.Map.Length];
        public readonly List<int> Pooled = [], Lent = [], Returns = [];
        public readonly List<(ulong From, ulong To)> Loops = [], Tight = [];
        public readonly List<uint> Moved = [];
        public readonly List<ColdPath> Cold = [];
        public readonly List<(ulong Pc, nint Counter, int From, byte[] Code)> Pending = [];
        public readonly List<(int Start, int End, nint Counter)> Marks = [];
        public readonly Dictionary<(Flags, bool, uint), int> Exits = [];
        public readonly List<(int Mov, int Jmp, int N)> Sites = [];
        public readonly Dictionary<ulong, int> Index = [];
        public readonly List<List<int>> Succ = [];
        public int[] Starts = new int[32];
        public uint[] Into = new uint[32], All = new uint[32];

        public void Clear()
        {
            Pooled.Clear();
            Lent.Clear();
            Returns.Clear();
            Loops.Clear();
            Tight.Clear();
            Moved.Clear();
            // Its actions hold the last emitter: let it go.
            if (Cold.Count > 0) Cold.Clear();
            Pending.Clear();
            Marks.Clear();
            Exits.Clear();
            Sites.Clear();
        }
    }

    /// <summary>
    /// The registers an instruction may set other than by adding to them (a load's, say): a base
    /// register among them tends to go to another page, one only added to to stay or step.
    /// </summary>
    private static uint Moves(in Insn i)
    {
        uint w = i.W, m = 0;
        if (i.Op == Op.LoadStore)
        {
            if (i.Load && !i.Simd) m |= 1u << i.Rt | (i.Pair ? 1u << i.Rt2 : 0);
            if (i.Excl is 1 or 3) m |= 1u << i.Rs;
            if (i.Excl == 4) m |= 1u << i.Rt;
        }
        else if (!(i.Op is Op.AddSubImm or Op.AddSubReg or Op.AddSubExt && (w & 31) == (w >> 5 & 31))) m |= 1u << (int)(w & 31);
        if (i.Op is Op.B or Op.BR) m |= 1u << 30;
        return m;
    }

    /// <summary>The guest registers an instruction may write: rd (Rt), and for a load or store Rt2, a written-back base and a status register.</summary>
    /// <summary>Whether w is a MOVK into guest register rd of the same width (sf).</summary>
    private static bool MovK(uint w, int rd, bool sf) =>
        Bits(w, 30, 29) == 3 && (int)(w & 31) == rd && (Bits(w, 31, 31) == 1) == sf && (sf || Bits(w, 22, 22) == 0);

    private static uint Writes(in Insn i)
    {
        uint m = 1u << (int)(i.W & 31);
        if (i.Op == Op.LoadStore) m |= 1u << i.Rt | 1u << i.Rt2 | 1u << i.Rn | 1u << i.Rs;
        if (i.Op is Op.B or Op.BR) m |= 1u << 30;
        return m;
    }

    /// <summary>The index of the block at pc in the region, else -1 (no lambda: emitting allocates little).</summary>
    private static int IndexOf((ulong Pc, Insn[] Code)[] blocks, ulong pc)
    {
        for (int j = 0; j < blocks.Length; j++)
            if (blocks[j].Pc == pc) return j;
        return -1;
    }

    /// <summary>Whether every block of the region is in pc's page.</summary>
    private static bool AllInPage((ulong Pc, Insn[] Code)[] blocks, ulong pc)
    {
        foreach (var b in blocks)
            if (b.Pc >> 12 != pc >> 12) return false;
        return true;
    }

    private static bool InAnyLoop(List<(ulong From, ulong To)> loops, ulong pc)
    {
        foreach (var (from, to) in loops)
            if (pc >= from && pc <= to) return true;
        return false;
    }

    /// <summary>
    /// For each block, the registers a path from the region's entry may have written before it
    /// starts: its predecessors' (the targets of their last branch, their fall-through, and the
    /// blocks after calls for an indirect branch) with what those write.
    /// </summary>
    private uint[] WrittenBefore()
    {
        int nb = _blocks.Length;
        var sc = _scratch;
        if (sc.Into.Length < nb) (sc.Into, sc.All) = (new uint[2 * nb], new uint[2 * nb]);
        var into = sc.Into.AsSpan(0, nb);
        var all = sc.All.AsSpan(0, nb);
        into.Clear();
        all.Clear();
        // Each block's successors in the region, found once: its fall-through, its branches'
        // targets, and the blocks after calls for an indirect branch.
        var index = sc.Index;
        index.Clear();
        for (int b = 0; b < nb; b++) index[_blocks[b].Pc] = b;
        var succ = sc.Succ;
        while (succ.Count < nb) succ.Add([]);
        for (int b = 0; b < nb; b++)
        {
            var (pc, code) = _blocks[b];
            var list = succ[b];
            list.Clear();
            if (index.TryGetValue(pc + 4 * (ulong)code.Length, out int f)) list.Add(f);
            for (int k = 0; k < code.Length; k++)
            {
                var i = code[k];
                all[b] |= Writes(i);
                if (i.Op is Op.B or Op.BCond or Op.CB or Op.TB && index.TryGetValue(pc + 4 * (ulong)k + (ulong)i.Off, out int t)) list.Add(t);
                else if (i.Op == Op.BR) list.AddRange(_returns);
                // A group's first on two pages goes on at the next instruction (First), which may
                // be another block's start (blocks overlap): that block is reached with this
                // block's writes too.
                else if (i.Op == Op.LoadStore && k + 1 < code.Length && index.TryGetValue(pc + 4 * (ulong)k + 4, out int m)) list.Add(m);
            }
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int b = 0; b < nb; b++)
            {
                uint o = into[b] | all[b];
                foreach (int t in succ[b])
                {
                    if ((into[t] | o) != into[t])
                    {
                        into[t] |= o;
                        changed = true;
                    }
                }
            }
        }
        return sc.Into; // the first nb, by block
    }

    /// <summary>Whether the emitter translates every instruction of the blocks.</summary>
    public static bool Handles((ulong Pc, Insn[] Code)[] blocks, out uint refused)
    {
        foreach (var (_, code) in blocks)
            foreach (var i in code)
            {
                switch (i.Op)
                {
                    case Op.Simd when i.Sop == SimdOp.None:
                        refused = i.W;
                        return false;
                }
            }
        refused = 0;
        return true;
    }

    /// <summary>
    /// The region's code in the arena; 0 if the arena is full or the check refuses it. Its entry starts with a
    /// <see cref="GuardSize"/>-byte no-op that <see cref="NativeCode.Guard"/> turns into a jump to
    /// stale, so that links to code that no longer holds stop at it.
    /// </summary>
    public static nint Emit(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks, out nint stale)
    {
        var e = new NativeEmitter(code, jump, blocks);
        e.EmitAll();
        stale = 0;
        if (code.X64Check is { } v)
        {
            e._a.Resolve();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            // Code that fails never runs: kwemu runs the region instead.
            if (!CodeCheck.Done(start, v.Verify(e._a.Code, e._a.Absolutes, new X64Verifier.Stubs(code.Exit, code.StaleStub, code.Flags, code.HelperStub, code.MissStub[0], code.MissStub[1], code.LookupStubs), jump, e.Fails()), "x64", blocks[0].Pc)) return 0;
        }
        nint at = code.Add(e._a, blocks[0].Pc, e._fails, out nint cold);
        if (at != 0 && e._pending.Count > 0)
            lock (s_counted)
                foreach (var (pc, counter, from, bytes) in e._pending) s_counted.Add((pc, counter, at + from, bytes));
        if (at != 0) code.AddSites(e._a, at, cold, e._sites);
        stale = at == 0 ? 0 : (nint)e._a.RunAt(e._a.Offset(e._stale), at, cold);
        return at;
    }

    /// <summary>
    /// Why the checker refuses the code the emitter makes of the region (null: it passes), made
    /// but not added to the arena: for tests.
    /// </summary>
    internal static string? Check(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks)
    {
        var e = new NativeEmitter(code, jump, blocks);
        e.EmitAll();
        e._a.Resolve();
        return code.X64Checker.Verify(e._a.Code, e._a.Absolutes, new X64Verifier.Stubs(code.Exit, code.StaleStub, code.Flags, code.HelperStub, code.MissStub[0], code.MissStub[1], code.LookupStubs), jump, e.Fails());
    }

    /// <summary>The no-op every region's code starts with (nopl 0(rax,rax)), as long as a jmp rel32.</summary>
    public const int GuardSize = 5;
    public static ReadOnlySpan<byte> GuardNop => [0x0f, 0x1f, 0x44, 0x00, 0x00];

    private int _stale;

    /// <summary>
    /// Where a link to the region goes once it no longer holds (<see cref="NativeCode.Guard"/>):
    /// on to the jump cache's code for the region's pc if that is other code, else out to the
    /// dispatcher. Nothing of the region has run: no pool to store.
    /// </summary>
    private void EmitStale()
    {
        _a.LeaStart(R.R11);
        _a.MovImm(R.Rax, _blocks[0].Pc);
        _a.JmpTo(_code.StaleStub);
    }

    /// <summary>
    /// The stub of <see cref="EmitStale"/>, shared: rax the pc, r11 the guarded code. The jump
    /// cache's code for the pc if it holds and is other code, else out to the dispatcher.
    /// </summary>
    public static void EmitStaleStub(X64 a, long exit, long jump, bool shared = false)
    {
        a.Mov(R.Rcx, R.Rax);
        a.Shift(X64.Shr, R.Rcx, 2);
        a.MovImm(R.Rdx, L.JumpHash);
        a.Imul(R.Rcx, R.Rdx);
        a.Shift(X64.Shr, R.Rcx, 64 - L.JumpBits);
        a.Shift(X64.Shl, R.Rcx, 5, false);
        if (shared) a.Lea(R.Rcx, new Mem(R.R15, L.XJump, R.Rcx));
        else
        {
            a.MovImm(R.Rdx, (ulong)jump);
            a.Alu(X64.Add, R.Rcx, R.Rdx);
        }
        a.Mov(R.Rdx, R.Rax);
        a.Alu(X64.Xor, R.Rdx, S(L.Epoch));
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.Rcx));
        a.JTo(CC.NE, exit);
        a.Load(R.Rdx, new Mem(R.Rcx, 16));
        a.Load(R.Rdx, new Mem(R.Rdx));
        a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
        a.JTo(CC.NE, exit);
        a.Load(R.Rdx, new Mem(R.Rcx, 8));
        // The guarded code itself (it holds again): the dispatcher, which lets links in again.
        a.Alu(X64.Cmp, R.Rdx, R.R11);
        a.JTo(CC.E, exit);
        a.JmpReg(R.Rdx);
    }

    private void EmitAll()
    {
        var a = _a;
        foreach (byte b in GuardNop) a.Byte(b);
        Prologue();
        var before = WrittenBefore();
        Span<bool> check = _blocks.Length <= 256 ? stackalloc bool[_blocks.Length] : new bool[_blocks.Length];
        BudgetChecks(_blocks, _returns, check);
        Span<int> charges = _blocks.Length <= 256 ? stackalloc int[_blocks.Length] : new int[_blocks.Length];
        Span<int> onward = _blocks.Length <= 256 ? stackalloc int[_blocks.Length] : new int[_blocks.Length];
        BudgetCharges(_blocks, check, charges, onward);
        for (_bi = 0; _bi < _blocks.Length; _bi++)
        {
            (_pc0, _insns) = _blocks[_bi];
            _n = _insns.Length;
            _wmask = before[_bi];
            uint m0 = _wmask;
            // A store exclusive goes back to its load exclusive only in the same block: _exK
            // counts from the block's first instruction.
            _exitK = _exK = -1;
            _groupEnd = -1;
            _exits.Clear();
            _fl = Flags.Incoming;
            _host = false;
            a.Bind(_starts[_bi]);
            if (s_insnCount)
            {
                // A counter of the block's runs (push rax; movabs; add [rax], 1; pop rax): flags are dead here.
                int m = a.Length;
                nint counter = Counter();
                a.Byte(0x50);
                a.MovImm(R.Rax, (ulong)counter);
                a.AluImm(X64.Add, new Mem(R.Rax), 1);
                a.Byte(0x58);
                _marks.Add((m, a.Length, counter));
            }
            int nob = a.NewLabel();
            ulong pc0 = _pc0;
            (_charge, _onward) = (charges[_bi], onward[_bi]);
            if (_charge > 0) a.AluImm(X64.Sub, S(L.Budget), _charge);
            if (check[_bi])
            {
                a.J(CC.L, nob);
                _cold.Add(new ColdPath(ColdKind.Budget, L1: nob, N: _charge, P: pc0, M: m0));
            }
            bool ended = false;
            for (_k = 0; _k < _n; _k++)
            {
                _cur = _insns[_k];
                _wmask |= Writes(_cur);
                ended = Insn(_cur);
            }
            if (!ended) ExitNext(_pc0 + 4 * (ulong)_n, end: true);
        }
        // Cold paths may add others. They go apart from the hot code (NativeCode.Add), so that the
        // code that runs packs into fewer cache lines and pages.
        // In a shared arena the cold part starts 4-byte aligned, as it goes to an aligned place:
        // its link sites' rel32 stay aligned there (NativeCode.Link).
        if (_code.Shared && s_split) a.AlignRel32(0);
        int hotEnd = a.Length;
        if (s_split) a.MarkCold();
        _inCold = true;
        for (int i = 0; i < _cold.Count; i++) EmitCold(_cold[i]);
        _stale = a.NewLabel();
        a.Bind(_stale);
        EmitStale();
        if (s_insnCount)
        {
            a.Resolve();
            // Each block's hot code: from its counter to the next block's (the first with the prologue).
            for (int i = 0; i < _marks.Count; i++)
            {
                int from = i == 0 ? 0 : _marks[i].End, to = i + 1 < _marks.Count ? _marks[i + 1].Start : hotEnd;
                var bytes = a.Code[from..to].ToArray();
                if (i == 0) bytes = [.. a.Code[0.._marks[0].Start], .. a.Code[_marks[0].End..to]];
                _pending.Add((_blocks[i].Pc, _marks[i].Counter, i == 0 ? 0 : from, bytes));
            }
        }
    }

    /// <summary>
    /// The blocks whose start looks at the budget (check): the entry, which every way into the
    /// region takes, and the blocks a way inside the region may come back to (a branch or a
    /// fall-through from a block at the same index or after it, or a return after a call). Every
    /// loop inside the region goes through one of them, so the others only charge their
    /// instructions: the budget goes below zero by at most the region's instructions, which the
    /// dispatcher takes as spent (<see cref="BlockCpu.Run"/>). Deterministic runs and
    /// CSLINUX_BBJIT_BUDGET=all look at it in every block, so that a run stops where its budget ends.
    /// </summary>
    internal static void BudgetChecks((ulong Pc, Insn[] Code)[] blocks, List<int> returns, Span<bool> check)
    {
        bool all = s_budgetAll;
        for (int b = 0; b < check.Length; b++) check[b] = all || b == 0;
        foreach (int j in returns) check[j] = true;
        if (all) return;
        for (int b = 0; b < blocks.Length; b++)
        {
            var (pc, code) = blocks[b];
            for (int k = 0; k < code.Length; k++)
            {
                // Any instruction's next pc (a fall-through, a call's return, an exit after a
                // group's first or in an exclusive sequence) and any direct branch's target.
                ulong at = pc + 4 * (ulong)k;
                Mark(blocks, check, b, at + 4);
                if (code[k].Op is Op.B or Op.BCond or Op.CB or Op.TB) Mark(blocks, check, b, at + (ulong)code[k].Off);
            }
        }
    }

    /// <summary>
    /// What each block's start takes from the budget (charges; x64): a block that looks at it
    /// (check) charges its instructions and the most that a way on through blocks that do not look
    /// may run before it leaves the region or comes to one that does; those others charge nothing.
    /// They are only reached from blocks before them (<see cref="BudgetChecks"/>), so the longest
    /// way is found backwards. A slice may end sooner than its instructions say, never later than
    /// a region's instructions after. On x64 the budget is in memory: a subtraction at every block
    /// was 4% of the host instructions run (node's start). Deterministic runs, shadow runs
    /// (CSLINUX_BBJIT_VERIFY) and CSLINUX_BBJIT_BUDGET=all check and charge every block's own
    /// instructions.
    /// </summary>
    internal static void BudgetCharges((ulong Pc, Insn[] Code)[] blocks, ReadOnlySpan<bool> check, Span<int> charges, Span<int> onward)
    {
        for (int b = blocks.Length - 1; b >= 0; b--)
        {
            var (pc, code) = blocks[b];
            int most = 0;
            for (int k = 0; k < code.Length; k++)
            {
                ulong at = pc + 4 * (ulong)k;
                most = Math.Max(most, Onward(blocks, check, charges, b, at + 4));
                if (code[k].Op is Op.B or Op.BCond or Op.CB or Op.TB) most = Math.Max(most, Onward(blocks, check, charges, b, at + (ulong)code[k].Off));
            }
            // Here charges holds, for a block that does not look, what a way from its start runs.
            charges[b] = code.Length + most;
        }
        charges.CopyTo(onward);
        for (int b = 0; b < blocks.Length; b++)
            if (!check[b]) charges[b] = 0;
    }

    private static int Onward((ulong Pc, Insn[] Code)[] blocks, ReadOnlySpan<bool> check, Span<int> charges, int from, ulong pc)
    {
        int j = IndexOf(blocks, pc);
        return j > from && !check[j] ? charges[j] : 0;
    }

    private static void Mark((ulong Pc, Insn[] Code)[] blocks, Span<bool> check, int from, ulong pc)
    {
        int j = IndexOf(blocks, pc);
        if (j >= 0 && j <= from) check[j] = true;
    }

    private static bool s_budgetAll => BlockCpu.ExactBudget || s_budgetEnv;
    private static readonly bool s_budgetEnv = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_BUDGET") == "all";

    /// <summary>
    /// CSLINUX_BBJIT_COUNT=path (x64 profiling only, with CSLINUX_BBJIT_CHECK=0): every block counts its
    /// runs; <see cref="WriteCounts"/> writes the stubs and then (pc, runs, address, hot code) per
    /// block to the file. Runs times the block's instructions gives the host instructions executed,
    /// deterministically, where timing is too noisy to compare code shapes.
    /// </summary>
    internal static readonly string? s_countPath = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_COUNT");
    internal static readonly bool s_insnCount = s_countPath != null;
    private static readonly List<(ulong Pc, nint Counter, long At, byte[] Code)> s_counted = [];
    private readonly List<(ulong Pc, nint Counter, int From, byte[] Code)> _pending;
    private readonly List<(int Start, int End, nint Counter)> _marks;

    /// <summary>The shared stubs' address and code (for <see cref="WriteCounts"/>).</summary>
    internal static (long At, byte[] Code) s_stubs = (0, []);

    private static unsafe nint Counter() => (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);

    internal static unsafe void WriteCounts()
    {
        if (s_countPath == null) return;
        lock (s_counted)
        {
            using var w = new BinaryWriter(File.Create(s_countPath));
            // The stubs: pc 0, no runs.
            w.Write(0UL); w.Write(0L); w.Write(s_stubs.At); w.Write(s_stubs.Code.Length); w.Write(s_stubs.Code);
            foreach (var (pc, counter, at, code) in s_counted)
            {
                long runs = *(long*)counter;
                if (runs == 0) continue;
                w.Write(pc);
                w.Write(runs);
                w.Write(at);
                w.Write(code.Length);
                w.Write(code);
            }
        }
    }

    // ---- operands ------------------------------------------------------------------

    private static Mem S(int offset) => new(R.R15, offset);

    private static Mem XMem(int r) => S(L.X + 8 * r);

    private bool Mapped(int r) => _map[r] != R.Rsp;

    private ulong Pc => _pc0 + 4 * (ulong)_k;

    /// <summary>dst = guest register r (31: sp if sp, else zero), 64 bits or the low 32 zero-extended.</summary>
    private void Ld(R dst, int r, bool sp = false, bool w = true)
    {
        if (r == 31 && !sp) _a.MovImmKeepFlags(dst, 0);
        else if (Mapped(r))
        {
            if (w) _a.Mov(dst, _map[r]);
            else _a.Mov(dst, _map[r], false);
        }
        else _a.Load(dst, XMem(r), w ? 8 : 4);
    }

    /// <summary>The host register guest register r is in, or dst with it loaded there.</summary>
    private R In(R dst, int r, bool sp = false, bool w = true)
    {
        if (r != 31 || sp)
            if (Mapped(r) && w) return _map[r];
        Ld(dst, r, sp, w);
        return dst;
    }

    /// <summary>Guest register r = src (a 32-bit result must be zero-extended in src already).</summary>
    private void St(int r, R src, bool sp = false)
    {
        if (r == 31 && !sp) return;
        if (Mapped(r)) _a.Mov(_map[r], src);
        else _a.Store(XMem(r), src);
    }

    /// <summary>Guest register r = a constant: straight into its host register, else through scratch.</summary>
    private void StConst(int r, ulong v, R scratch)
    {
        if (Mapped(r) && r != 31)
        {
            _a.MovImm(_map[r], v);
            return;
        }
        _a.MovImm(scratch, v);
        St(r, scratch);
    }

    /// <summary>The host register guest register r lives in (31: sp if sp); Rsp if none (memory, or zero).</summary>
    private R HostOf(int r, bool sp = false) => (r == 31 && !sp) || !Mapped(r) ? R.Rsp : _map[r];

    /// <summary>Where to compute a result for guest register rd: its host register, else rax.</summary>
    private R Dest(int rd, bool sp = false) => HostOf(rd, sp) is var h && h != R.Rsp ? h : R.Rax;

    /// <summary>dst = guest register r, unless it is there already (32-bit: if a 32-bit op on dst follows, which zero-extends).</summary>
    private void Into(R dst, int r, bool sp = false, bool w = true, bool op32 = false)
    {
        if ((w || op32) && HostOf(r, sp) == dst) return;
        Ld(dst, r, sp, w);
    }

    /// <summary>
    /// rd = rn op src, in rd's host register where it can be (src a host register other than rax,
    /// or a constant if src is null). Flags: the lazy kind it sets, if it sets them.
    /// </summary>
    private void Bin(int op, int rd, int rn, R? src, ulong imm, bool w, bool rnSp, bool rdSp, Flags? flags)
    {
        var a = _a;
        bool discard = rd == 31 && !rdSp;
        R hn = HostOf(rn, rnSp);
        if (discard && flags == Flags.Sub && op == X64.Sub)
        {
            // CMP: no result.
            var x = hn != R.Rsp ? hn : R.Rax;
            if (x == R.Rax) Ld(R.Rax, rn, rnSp, w);
            SetFlags(Flags.Sub, w, x, src, imm);
            if (src is R s) a.Alu(X64.Cmp, x, s, w);
            else AluConst(X64.Cmp, x, imm, w);
            return;
        }
        R d = discard ? R.Rax : Dest(rd, rdSp);
        if (d != R.Rax && src == d && hn != d) d = R.Rax;
        if (flags is null && src is null && w && op is X64.Add or X64.Sub && d == R.Rax && !discard && !Mapped(rd) && rd == rn
            && (long)imm is >= int.MinValue and <= int.MaxValue)
        {
            // Read-modify-write of a register in memory.
            a.AluImm(op, XMem(rd), unchecked((int)imm));
            return;
        }
        if (flags is null && src is null && op is X64.Add or X64.Sub && hn != R.Rsp && hn != d && imm <= int.MaxValue)
        {
            a.Lea(d, new Mem(hn, op == X64.Add ? (int)imm : -(int)imm), w);
        }
        else
        {
            Into(d, rn, rnSp, w, true);
            if (flags is Flags f and not Flags.Logic) SetFlags(f, w, d, src, imm);
            if (src is R s) a.Alu(op, d, s, w);
            else AluConst(op, d, imm, w);
            if (flags == Flags.Logic) SetFlags(Flags.Logic, w, d, null);
        }
        if (d == R.Rax && !discard) St(rd, R.Rax, rdSp);
    }

    /// <summary>A shifted-register operand: rm's host register if unshifted (and w), else rcx with it.</summary>
    private R Operand(uint w, int rm, bool sf)
    {
        int amount = (int)Bits(w, 15, 10);
        // A 32-bit op reads the register's low half.
        if (amount == 0 && rm != 31) return In(R.Rcx, rm);
        Shifted(w, rm, sf);
        return R.Rcx;
    }

    /// <summary>rax op= guest register r (31 zero).</summary>
    private void AluX(int op, int r, bool w)
    {
        if (r == 31) _a.AluImm(op, R.Rax, 0, w);
        else if (Mapped(r)) _a.Alu(op, R.Rax, _map[r], w);
        else _a.Alu(op, R.Rax, XMem(r), w);
    }

    /// <summary>A 64-bit constant into rax (op) with what it needs: imm32 if it fits.</summary>
    private void AluConst(int op, R dst, ulong v, bool w)
    {
        bool fits = w ? (long)v is >= int.MinValue and <= int.MaxValue : v <= uint.MaxValue;
        if (fits)
        {
            _a.AluImm(op, dst, unchecked((int)v), w);
            return;
        }
        _a.MovImm(R.R11, v);
        _a.Alu(op, dst, R.R11, w);
    }

    // ---- exits -------------------------------------------------------------------

    /// <summary>Leaves the flags in the state for what follows (lazy operands are there already).</summary>
    private void Spill(Flags kind, bool is64)
    {
        if (kind is Flags.Incoming or Flags.Mat) return;
        _a.StoreImm(S(L.FlagKind), BlockOps.FlagKind(kind switch { Flags.Sub => 0, Flags.Add => 1, _ => 2 }, is64), 4);
    }

    /// <summary>The label of an exit to kwemu at the current instruction, with nothing of it done.</summary>
    private int ExitHere()
    {
        var a = _a;
        int label = a.NewLabel();
        int k = _exitK >= 0 ? _exitK : _k;
        var key = (_fl, _fl64, _wmask);
        if (!_exits.TryGetValue(key, out int stub))
        {
            // One exit per block and state of the flags and the pool: the instruction's index in eax.
            stub = a.NewLabel();
            _exits.Add(key, stub);
            ExitStub(stub, _n, _pc0, key.Item1, key.Item2, key.Item3);
        }
        _cold.Add(new ColdPath(ColdKind.ToStub, L1: label, L2: stub, P: (ulong)k));
        return label;
    }

    /// <summary>A block's shared exit to kwemu (<see cref="ExitHere"/>): the instruction's index in eax.</summary>
    private void ExitStub(int stub, int n, ulong pc0, Flags fl, bool fl64, uint m) =>
        _cold.Add(new ColdPath(ColdKind.KwemuExit, L1: stub, L2: (int)fl, N: _charge > 0 ? n : -1, P: pc0, M: m, Flag: fl64));

    /// <summary>The block's shared exits to kwemu, by the flags' state and the registers written (<see cref="ExitHere"/>).</summary>
    private readonly Dictionary<(Flags, bool, uint), int> _exits;

    /// <summary>Continues at a static pc: a block of the region, or through the jump cache.</summary>
    private void ExitNext(ulong pc, bool end = false)
    {
        var a = _a;
        Spill(_fl, _fl64);
        int j = IndexOf(_blocks, pc);
        if (j >= 0)
        {
            // At the end of a block, the next one follows.
            if (!end || j != _bi + 1) a.Jmp(_starts[j]);
            return;
        }
        if (!s_direct || _code.Shared && !(s_samePage && pc >> 12 == _blocks[0].Pc >> 12 && AllInPage(_blocks, pc)))
        {
            ExitSlot(pc);
            return;
        }
        // A direct link (NativeCode.Link): the dispatcher points it at the code for pc.
        {
            StorePool();
            Count(0);
            int unlinked = a.NewLabel();
            if (s_samePage && pc >> 12 == _blocks[0].Pc >> 12 && AllInPage(_blocks, pc))
            {
                // Into the region's own page: no cell to check. The region runs only while that
                // page's cell holds (every way into translated code checks it, and it changes only
                // outside translated code), and Link points the jmp only at a block the dispatcher
                // found holding for this mapping, so the target holds too, or its entry guard stops it.
                // A shared arena's sites are patched while other CPUs run the code: the rel32 aligned
                // (NativeCode.Link writes it in one store).
                if (_code.Shared) a.AlignRel32(1);
                int at = a.Length;
                a.Jmp(unlinked);
                int sn = _code.ReserveSite();
                _sites.Add((-1, at, sn));
                _cold.Add(new ColdPath(ColdKind.Unlinked, L1: unlinked, N: sn, P: pc, Flag: true));
                return;
            }
            int mov = a.Length;
            a.MovAbs(R.Rdx, (ulong)_code.ZeroCell);
            a.Load(R.Rdx, new Mem(R.Rdx));
            a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
            a.J(CC.NE, unlinked);
            int jmp = a.Length;
            a.Jmp(unlinked);
            int n = _code.ReserveSite();
            _sites.Add((mov, jmp, n));
            _cold.Add(new ColdPath(ColdKind.Unlinked, L1: unlinked, N: n, P: pc, Flag: true));
            return;
        }
    }

    /// <summary>
    /// Whether ExitNext(pc) would be a bare jmp alone: a link into the region's own page, from a
    /// region that keeps no registers apart, with no trace counter.
    /// </summary>
    private bool BareLink(ulong pc) =>
        s_direct && s_samePage && s_jccLink && !BlockEmitter.s_count && _pooled.Count == 0 && _lent.Count == 0
        && IndexOf(_blocks, pc) < 0 && AllInPage(_blocks, pc);

    /// <summary>A conditional link into the region's own page (<see cref="BareLink"/>): the jcc is the site.</summary>
    private void LinkJump(CC cc, ulong pc)
    {
        var a = _a;
        int unlinked = a.NewLabel();
        if (_code.Shared) a.AlignRel32(2);
        int at = a.Length;
        a.J(cc, unlinked);
        int sn = _code.ReserveSite();
        _sites.Add((-1, at, sn));
        _cold.Add(new ColdPath(ColdKind.Unlinked, L1: unlinked, N: sn, P: pc));
    }

    /// <summary>CSLINUX_BBJIT_JCCLINK=0: a conditional exit jumps over a jmp link instead of being one.</summary>
    private static readonly bool s_jccLink = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_JCCLINK") != "0";

    /// <summary>The link sites of the region's exits (offsets of their mov and jmp).</summary>
    private readonly List<(int Mov, int Jmp, int N)> _sites;

    /// <summary>CSLINUX_BBJIT_CALLLINK=0: a BL's call goes to the cold part, which links on from there.</summary>
    private static readonly bool s_callLink = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_CALLLINK") != "0";

    /// <summary>CSLINUX_BBJIT_SPLIT=0: a region's cold paths follow its hot code, not apart from it.</summary>
    private static readonly bool s_split = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SPLIT") != "0";

    /// <summary>CSLINUX_BBJIT_SAMEPAGE=0: links into the region's own page check the cell too.</summary>
    internal static bool SamePage => s_samePage;

    private static readonly bool s_samePage = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SAMEPAGE") != "0";

    /// <summary>CSLINUX_BBJIT_DIRECT=0: static exits link through {code, cell} slots, not directly.</summary>
    private static readonly bool s_direct = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_DIRECT") != "0";

    /// <summary>Continues at a static pc through a {code, cell} slot (CSLINUX_BBJIT_DIRECT=0).</summary>
    private void ExitSlot(ulong pc)
    {
        var a = _a;
        int i = L.JumpIndex(pc);
        long slot = _code.NewSlot();
        if (slot == 0)
        {
            a.MovImm(R.Rax, pc);
            if (_code.Shared) a.Lea(R.Rcx, S(L.XJump + 32 * i));
            else a.MovImm(R.Rcx, (ulong)(_jump + 32L * i));
            Chain();
            return;
        }
        // Linked: the code the slot holds while the page it is in holds (its cell is this flush
        // generation's: code that no longer holds is guarded at its entry); else through the jump
        // cache, which links it.
        _code.ZeroCells(slot, 1);
        StorePool();
        Count(0);
        int unlinked = a.NewLabel();
        SlotAddress(slot);
        a.Load(R.Rdx, new Mem(R.Rcx, 8));
        a.Load(R.Rdx, new Mem(R.Rdx));
        a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
        a.J(CC.NE, unlinked);
        a.JmpMem(new Mem(R.Rcx));
        ColdAct(() =>
        {
            a.Bind(unlinked);
            Count(8);
            a.MovImm(R.Rax, pc);
            if (_code.Shared) a.Lea(R.R11, S(L.XJump + 32 * i));
            else a.MovImm(R.R11, (ulong)(_jump + 32L * i));
            Link(R.R11, R.Rcx, dynamic: false);
        });
    }

    /// <summary>rcx = the link slot's address: this CPU's copy of it in a shared arena.</summary>
    private void SlotAddress(long slot)
    {
        if (_code.Shared) _a.Lea(R.Rcx, S(L.Slots + (int)(slot - _code.SlotsBase)));
        else _a.MovImm(R.Rcx, (ulong)slot);
    }

    /// <summary>Stores the pooled registers and goes to the exit (rax the pc).</summary>
    private void Leave() => Leave(_wmask);

    private void Leave(uint written)
    {
        StorePool(written);
        _a.JmpTo(_code.Exit);
    }

    private void StorePool() => StorePool(_wmask);

    /// <summary>
    /// The region's guest registers apart as its code wants them: the lent ones stored, the pooled
    /// ones loaded. On entry, and where code goes on in the region after <see cref="StorePool"/>
    /// (which it undoes: the two are not to be repeated one without the other).
    /// </summary>
    private void Prologue()
    {
        foreach (int g in _lent) _a.Store(XMem(g), NativeCode.Map[g]);
        foreach (int g in _pooled) _a.Load(_map[g], XMem(g));
    }

    private void StorePool(uint written)
    {
        foreach (int g in _pooled)
            if ((written >> g & 1) != 0) _a.Store(XMem(g), _map[g]);
        foreach (int g in _lent) _a.Load(NativeCode.Map[g], XMem(g));
    }

    /// <summary>The jump cache entry at rcx for the pc in rax: its code if it holds it, else the exit.</summary>
    private void Chain()
    {
        var a = _a;
        StorePool();
        a.Mov(R.Rdx, R.Rax);
        a.Alu(X64.Xor, R.Rdx, S(L.Epoch));
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.Rcx));
        a.JTo(CC.NE, _code.Exit);
        a.Load(R.Rdx, new Mem(R.Rcx, 16));
        a.Load(R.Rdx, new Mem(R.Rdx));
        a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
        a.JTo(CC.NE, _code.Exit);
        a.JmpMem(new Mem(R.Rcx, 8));
    }

    /// <summary>Continues at the pc in rax: a return into the region, else through the jump cache (or out, for an SVC).</summary>
    /// <summary>TBI: the top byte of a branch target (rax) is not part of it (A64.Untag). Uses t.</summary>
    private void Untag(R t = R.Rcx)
    {
        var a = _a;
        a.Mov(t, R.Rax);
        a.Shift(X64.Shl, t, 8);
        a.Shift(X64.Sar, t, 8);
        a.Alu(X64.And, R.Rax, t);
    }

    private void ExitDynamic(bool chain = true, bool ret = false, bool untag = false)
    {
        var a = _a;
        Spill(_fl, _fl64);
        if (!chain)
        {
            Leave();
            return;
        }
        foreach (int j in _returns)
        {
            a.MovImm(R.Rcx, _blocks[j].Pc);
            a.Alu(X64.Cmp, R.Rax, R.Rcx);
            a.J(CC.E, _starts[j]);
        }
        bool pool = _pooled.Count != 0 || _lent.Count != 0;
        if (ret && s_hostRet && (!pool || s_poolCall))
        {
            // The return the innermost call kept (CallOut) if it is to it: the host's ret, which
            // its return stack predicts. The pool stored first, and back as it was if not.
            if (pool) StorePool();
            int other = a.NewLabel();
            a.Alu(X64.Cmp, R.Rax, new Mem(R.Rsp, 8));
            a.J(CC.NE, other);
            a.Ret();
            a.Bind(other);
            if (pool) Prologue();
        }
        long slot = _code.NewSlot(3);
        // A tagged target (TBI) is untagged in the cold part only: the slots hold untagged pcs, so
        // a tagged one matches neither and goes there, and the hot path has no untag of its own.
        if (untag && slot == 0) Untag();
        if (slot != 0)
        {
            // Two targets remembered, {code, cell, pc} each; a third one replaces the older.
            _code.ZeroCells(slot, 3);
            StorePool();
            Count(16);
            int second = a.NewLabel(), other = a.NewLabel();
            SlotAddress(slot);
            a.Alu(X64.Cmp, R.Rax, new Mem(R.Rcx, 16));
            a.J(CC.NE, second);
            a.Load(R.Rdx, new Mem(R.Rcx, 8));
            a.Load(R.Rdx, new Mem(R.Rdx));
            a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
            a.J(CC.NE, other);
            a.JmpMem(new Mem(R.Rcx));
            ColdAct(() =>
            {
                a.Bind(second);
                a.Alu(X64.Cmp, R.Rax, new Mem(R.Rcx, 40));
                a.J(CC.NE, other);
                a.Load(R.Rdx, new Mem(R.Rcx, 32));
                a.Load(R.Rdx, new Mem(R.Rdx));
                a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
                a.J(CC.NE, other);
                a.JmpMem(new Mem(R.Rcx, 24));
                a.Bind(other);
                Count(24);
                if (untag) Untag(R.Rdx);
                JumpEntry(R.R11);
                Link(R.R11, R.Rcx, dynamic: true);
            });
            return;
        }
        JumpEntry(R.Rcx);
        Chain();
    }

    /// <summary>
    /// CSLINUX_BBJIT_HOSTCALL=0: guest calls and returns are jumps only, not also host calls and
    /// returns (<see cref="CallOut"/>).
    /// </summary>
    /// <summary>
    /// CSLINUX_BBJIT_POOLCALL=0: a region that keeps guest registers apart (pooled or lent) does
    /// not make host calls and returns (<see cref="CallOut"/>), as before they stored the pool.
    /// </summary>
    private static readonly bool s_poolCall = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_POOLCALL") != "0";

    private static readonly bool s_hostRet = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_HOSTCALL") != "0";

    /// <summary>
    /// A guest call returning to ret, as a host one: pushes ret and calls out (the code there), so
    /// that a guest return to ret (ExitDynamic) is the host's ret, to just after the call, which
    /// goes on at ret. The host's return stack predicts it, where a jump through the exit's slot
    /// to one of the many places a function returns to would mostly not be. The code after the
    /// call starts as an entry does (a region that keeps guest registers apart, pooled or lent,
    /// stores them before the call and takes them apart again there). Not deeper than the host
    /// stack keeps (<see cref="NativeCode.CallDepth"/>): there, a plain jump.
    /// </summary>
    /// <remarks>
    /// Frames are {ret, the host return}; the entry pushes a bottom one that returns to the exit,
    /// and the exit drops them all (a return that does not match the top frame, as after a
    /// longjmp, a context switch or a call deeper than kept, goes the usual way and leaves them).
    /// A return goes to the top frame's code only if the guest's return pc is its ret, so the
    /// code after a call goes on at the right pc whatever called it. X64Verifier keeps the forms.
    /// </remarks>
    private bool CallOut(ulong ret, Action @out, ulong? to = null)
    {
        if (!s_hostRet) return false;
        bool pool = _pooled.Count != 0 || _lent.Count != 0;
        if (pool && !s_poolCall) return false;
        var a = _a;
        Spill(_fl, _fl64);
        _fl = Flags.Incoming;
        // A region that keeps guest registers apart stores them as an exit does, and both ways
        // on (after the call, and out) start by taking them apart again, as on entry.
        if (pool) StorePool();
        int deep = a.NewLabel(), call = a.NewLabel();
        if (to is { } pc && s_direct && s_callLink && IndexOf(_blocks, pc) < 0
            // A shared arena's code names no CPU's cells: only calls into the region's own page link.
            && !(_code.Shared && !(s_samePage && AllInPage(_blocks, pc))))
        {
            // The call itself is the link (NativeCode.Link points its rel32 at the code for pc), the
            // cell checked first as ExitNext does: no jump to the cold part and on from there.
            Count(0);
            int mov = -1;
            if (!(s_samePage && AllInPage(_blocks, pc)))
            {
                mov = a.Length;
                a.MovAbs(R.Rdx, (ulong)_code.ZeroCell);
                a.Load(R.Rdx, new Mem(R.Rdx));
                a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
                a.J(CC.NE, call);
            }
            // A shared arena's call's rel32 aligned (NativeCode.Link writes it in one store while
            // other CPUs may run the code); the form is fixed, so the no-ops go before it: cmp rsp,
            // [r15+HostLimit], jbe (rel32), mov rcx, push rcx. (Off by any, the site stays unlinked.)
            if (_code.Shared) a.AlignRel32(3 + (L.HostLimit is >= -128 and <= 127 ? 1 : 4) + 6 + X64.MovImmLength(ret) + 1 + 1);
            a.Alu(X64.Cmp, R.Rsp, S(L.HostLimit));
            a.J(CC.BE, deep);
            a.MovImm(R.Rcx, ret);
            a.Push(R.Rcx);
            int site = a.Length;
            a.Call(call);
            int n = _code.ReserveSite();
            _sites.Add((mov, site, n));
            a.Lea(R.Rsp, new Mem(R.Rsp, 8));
            if (pool) Prologue();
            ExitNext(ret, end: true);
            ColdAct(() =>
            {
                // Unlinked (the host's return address may be pushed: the exit stub takes the stack back).
                a.Bind(call);
                Count(8);
                a.MovImm(R.Rax, pc);
                a.StoreImm(S(L.LinkSite), n + 1, 4);
                a.JmpTo(_code.Exit);
                a.Bind(deep);
                if (pool) Prologue();
                _fl = Flags.Incoming;
                @out();
            });
            return true;
        }
        a.Alu(X64.Cmp, R.Rsp, S(L.HostLimit));
        a.J(CC.BE, deep);
        a.MovImm(R.Rcx, ret);
        a.Push(R.Rcx);
        a.Call(call);
        a.Lea(R.Rsp, new Mem(R.Rsp, 8));
        if (pool) Prologue();
        ExitNext(ret, end: true);
        ColdAct(() =>
        {
            a.Bind(call);
            a.Bind(deep);
            if (pool) Prologue();
            _fl = Flags.Incoming;
            @out();
        });
        return true;
    }

    /// <summary>Counts in the state's trace counters (CSLINUX_BBJIT_EXITCOUNTS=1): {static exits, relinked; dynamic exits, missed}.</summary>
    private void Count(int k)
    {
        if (BlockEmitter.s_count) _a.AluImm(X64.Add, S(L.Entries + k), 1);
    }

    /// <summary>r = the jump cache entry of the pc in rax (uses rdx).</summary>
    private void JumpEntry(R r)
    {
        var a = _a;
        a.Mov(r, R.Rax);
        a.Shift(X64.Shr, r, 2);
        a.MovImm(R.Rdx, L.JumpHash);
        a.Imul(r, R.Rdx);
        a.Shift(X64.Shr, r, 64 - L.JumpBits);
        a.Shift(X64.Shl, r, 5, false);
        if (_code.Shared) a.Lea(r, new Mem(R.R15, L.XJump, r));
        else
        {
            a.MovImm(R.Rdx, (ulong)_jump);
            a.Alu(X64.Add, r, R.Rdx);
        }
    }

    /// <summary>
    /// Links the slot at rcx to the code of jump cache entry e for the pc in rax and goes there, if
    /// it holds it; else leaves for the dispatcher (the pool stored already).
    /// </summary>
    private void Link(R e, R slot, bool dynamic)
    {
        var a = _a;
        a.Mov(R.Rdx, R.Rax);
        a.Alu(X64.Xor, R.Rdx, S(L.Epoch));
        a.Alu(X64.Cmp, R.Rdx, new Mem(e));
        a.JTo(CC.NE, _code.Exit);
        a.Load(R.Rdx, new Mem(e, 16));
        a.Load(R.Rdx, new Mem(R.Rdx));
        a.Alu(X64.Cmp, R.Rdx, S(L.Gen));
        a.JTo(CC.NE, _code.Exit);
        if (dynamic)
            for (int d = 0; d < 24; d += 8)
            {
                a.Load(R.Rdx, new Mem(slot, d));
                a.Store(new Mem(slot, 24 + d), R.Rdx);
            }
        a.Load(R.Rdx, new Mem(e, 8));
        a.Store(new Mem(slot), R.Rdx);
        a.Load(R.Rdx, new Mem(e, 16));
        a.Store(new Mem(slot, 8), R.Rdx);
        if (dynamic) a.Store(new Mem(slot, 16), R.Rax);
        a.JmpMem(new Mem(slot));
    }

    // ---- flags -------------------------------------------------------------------

    /// <summary>Lazy flags of x op b: their operands into the state (b a register or a constant); for Logic, x the result.</summary>
    private void SetFlags(Flags kind, bool w, R x, R? b, ulong imm = 0)
    {
        // 32-bit kinds: whatever materializes the flags reads the low 32 bits of the operands only
        // (the flags stub's 32-bit forms, the re-made flags' dword loads, BlockOps.Nzcv), so the
        // registers are stored as they are.
        _a.Store(S(L.FlagA), x);
        if (kind != Flags.Logic)
        {
            if (b is R r)
            {
                _a.Store(S(L.FlagB), r);
            }
            else if (imm <= int.MaxValue) _a.StoreImm(S(L.FlagB), (int)imm);
            else
            {
                _a.MovImm(R.R11, imm);
                _a.Store(S(L.FlagB), R.R11);
            }
        }
        _fl = kind;
        _fl64 = w;
    }

    /// <summary>Has the flags in the state's Nzcv where they are not lazy ones the code knows (an incoming kind is made NZCV).</summary>
    private void Prepare()
    {
        if (_fl != Flags.Incoming) return;
        var a = _a;
        int done = a.NewLabel();
        a.TestImm(S(L.FlagKind), -1);
        a.J(CC.E, done);
        a.CallTo(_code.Flags);
        a.Bind(done);
        _fl = Flags.Mat;
        _host = false;
    }

    /// <summary>The host flags as of the lazy kind, from its operands if they are not still there.</summary>
    private void HostFlags()
    {
        if (_host) return;
        var a = _a;
        a.Load(R.Rax, S(L.FlagA), _fl64 ? 8 : 4);
        switch (_fl)
        {
            case Flags.Sub: a.Alu(X64.Cmp, R.Rax, S(L.FlagB), _fl64); break;
            case Flags.Add: a.Alu(X64.Add, R.Rax, S(L.FlagB), _fl64); break;
            default: a.Test(R.Rax, R.Rax, _fl64); break;
        }
        _host = true;
    }

    /// <summary>Makes the flags NZCV in the state's Nzcv (FlagKind 0).</summary>
    private void Materialize()
    {
        Prepare();
        if (_fl == Flags.Mat) return;
        HostFlags();
        NativeCode.NzcvFromHost(_a, _fl switch { Flags.Sub => 0, Flags.Add => 1, _ => 2 });
        _fl = Flags.Mat;
        _host = false;
    }

    /// <summary>
    /// Sets the host flags so that the returned condition holds where guest condition cond does
    /// (after <see cref="Prepare"/>). Uses rax and rcx.
    /// </summary>
    private CC Cond(uint cond)
    {
        var a = _a;
        uint c = cond >> 1;
        bool invert = (cond & 1) == 1;
        if (c == 7)
        {
            // AL and NV hold always: a compare that holds, which ends lazy flags kept in the host's
            // (the fuzzer found CSNEG ..., NV between SUBS and FCCMP ..., LE taking Z from it).
            a.Alu(X64.Cmp, R.Rax, R.Rax);
            _host = false;
            return CC.E;
        }
        CC? cc = null;
        switch (_fl)
        {
            case Flags.Sub:
                cc = c switch { 0 => CC.E, 1 => CC.AE, 2 => CC.S, 3 => CC.O, 4 => CC.A, 5 => CC.GE, _ => CC.G };
                break;
            case Flags.Add when c is not 4:
                cc = c switch { 0 => CC.E, 1 => CC.B, 2 => CC.S, 3 => CC.O, 5 => CC.GE, _ => CC.G };
                break;
            case Flags.Logic:
                switch (c)
                {
                    case 1 or 3 or 4: // CS, VS, HI: C and V are clear
                        a.Alu(X64.Cmp, R.Rax, R.Rax);
                        _host = false;
                        return invert ? CC.E : CC.NE;
                    default:
                        cc = c switch { 0 => CC.E, 2 => CC.S, 5 => CC.GE, _ => CC.G };
                        break;
                }
                break;
        }
        if (cc is CC lazy)
        {
            HostFlags();
            return invert ? X64.Not(lazy) : lazy;
        }
        Materialize();
        var nz = S(L.Nzcv);
        CC r;
        switch (c)
        {
            case 0: a.TestImm(nz, 1 << 30); r = CC.NE; break;
            case 1: a.TestImm(nz, 1 << 29); r = CC.NE; break;
            case 2: a.TestImm(nz, 1 << 31); r = CC.NE; break;
            case 3: a.TestImm(nz, 1 << 28); r = CC.NE; break;
            case 4: // HI: C && !Z
                a.Load(R.Rax, nz, 4);
                a.AluImm(X64.And, R.Rax, 0x60000000, false);
                a.AluImm(X64.Cmp, R.Rax, 0x20000000, false);
                r = CC.E;
                break;
            default:
                // GE: N == V; GT: !Z && N == V. eax bit 0 = (N ^ V) | (GT ? Z : 0)
                a.Load(R.Rax, nz, 4);
                a.Mov(R.Rcx, R.Rax, false);
                a.Shift(X64.Shr, R.Rax, 31, false);
                a.Shift(X64.Shr, R.Rcx, 28, false);
                a.Alu(X64.Xor, R.Rax, R.Rcx, false);
                if (c == 6)
                {
                    a.Load(R.Rcx, nz, 4);
                    a.Shift(X64.Shr, R.Rcx, 30, false);
                    a.Alu(X64.Or, R.Rax, R.Rcx, false);
                }
                a.TestImm(R.Rax, 1, false);
                r = CC.E;
                break;
        }
        return invert ? X64.Not(r) : r;
    }

    // ---- instructions --------------------------------------------------------------

    private static uint Bits(uint w, int hi, int lo) => A64.Bits(w, hi, lo);

    private static ulong Ones(int k) => k >= 64 ? ulong.MaxValue : (1UL << k) - 1;

    /// <summary>Emits one instruction; true if it ended the block.</summary>
    private bool Insn(Insn i)
    {
        uint w = i.W;
        bool sf = Bits(w, 31, 31) == 1;
        int rd = (int)Bits(w, 4, 0), rn = (int)Bits(w, 9, 5), rm = (int)Bits(w, 20, 16);
        var a = _a;
        bool setsFlags = false;
        switch (i.Op)
        {
            case Op.Nop:
                // Stores stay in order and loads are not moved before loads or stores on x64: only a
                // barrier that orders stores before later loads needs an instruction, and only when
                // other CPUs share the memory.
                if (_code.Smp && A64.Barrier(w) == 3) a.Mfence();
                return false;
            case Op.AddSubImm:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                ulong imm = (ulong)Bits(w, 21, 10) << (Bits(w, 22, 22) == 1 ? 12 : 0);
                Bin(sub ? X64.Sub : X64.Add, rd, rn, null, imm, sf, true, !s, s ? (sub ? Flags.Sub : Flags.Add) : null);
                setsFlags = s;
                break;
            }
            case Op.LogicImm:
            {
                uint opc = Bits(w, 30, 29);
                A64.BitMasks(Bits(w, 22, 22), Bits(w, 15, 10), Bits(w, 21, 16), true, sf ? 64 : 32, out ulong mask, out _);
                if (opc == 1 && rn == 31)
                {
                    var d = Dest(rd, true);
                    a.MovImm(d, mask);
                    if (d == R.Rax) St(rd, R.Rax, true);
                }
                else
                {
                    Bin(opc switch { 1 => X64.Or, 2 => X64.Xor, _ => X64.And }, rd, rn, null, mask, sf, false, opc != 3, opc == 3 ? Flags.Logic : null);
                }
                setsFlags = opc == 3;
                break;
            }
            case Op.MovWide:
            {
                uint opc = Bits(w, 30, 29);
                int shift = 16 * (int)Bits(w, 22, 21);
                ulong imm = (ulong)Bits(w, 20, 5) << shift;
                if (opc == 3)
                {
                    Ld(R.Rax, rd, false, sf);
                    AluConst(X64.And, R.Rax, ~(0xffffUL << shift) & (sf ? ulong.MaxValue : uint.MaxValue), sf);
                    if (imm != 0) AluConst(X64.Or, R.Rax, imm, sf);
                }
                else
                {
                    // The MOVKs into the same register that follow make one constant with it (a
                    // 32- or 64-bit constant is MOVZ or MOVN and up to three MOVKs): one mov.
                    ulong v = opc == 0 ? ~imm : imm;
                    if (!sf) v = (uint)v;
                    while (_k + 1 < _n && _insns[_k + 1] is { Op: Op.MovWide } next && MovK(next.W, rd, sf))
                    {
                        int s = 16 * (int)Bits(next.W, 22, 21);
                        v = v & ~(0xffffUL << s) | (ulong)Bits(next.W, 20, 5) << s;
                        _cur = _insns[++_k];
                    }
                    StConst(rd, v, R.Rax);
                    break;
                }
                St(rd, R.Rax);
                break;
            }
            case Op.Bitfield:
                Bitfield(w, sf, rd, rn);
                break;
            case Op.Extract:
            {
                int lsb = (int)Bits(w, 15, 10);
                var d = Dest(rd);
                if (lsb != 0 && rn != rm && HostOf(rn) == d) d = R.Rax;
                Into(d, rm, false, sf, lsb != 0);
                if (lsb != 0 && rn == rm)
                {
                    a.Shift(X64.Ror, d, lsb, sf);
                }
                else if (lsb != 0)
                {
                    var src = In(R.Rcx, rn, false, sf);
                    a.Shrd(d, src, lsb, sf);
                }
                if (d == R.Rax) St(rd, R.Rax);
                break;
            }
            case Op.Adr:
                a.MovImm(R.Rax, Bits(w, 31, 31) == 1 ? (Pc & ~0xfffUL) + (ulong)i.Off : Pc + (ulong)i.Off);
                St(rd, R.Rax);
                break;
            case Op.LogicReg:
            {
                uint opc = Bits(w, 30, 29);
                bool invert = Bits(w, 21, 21) == 1;
                var src = Operand(w, rm, sf);
                if (invert)
                {
                    if (src != R.Rcx) a.Mov(R.Rcx, src, sf);
                    a.Not(R.Rcx, sf);
                    src = R.Rcx;
                }
                if (opc == 1 && rn == 31)
                {
                    var d = Dest(rd);
                    // A 32-bit MOV zero-extends, even into the register it reads (mov w1, w1).
                    if (d != src || !sf) a.Mov(d, src, sf);
                    if (d == R.Rax) St(rd, R.Rax);
                }
                else
                {
                    Bin(opc switch { 1 => X64.Or, 2 => X64.Xor, _ => X64.And }, rd, rn, src, 0, sf, false, false, opc == 3 ? Flags.Logic : null);
                }
                setsFlags = opc == 3;
                break;
            }
            case Op.AddSubReg:
            case Op.AddSubExt:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1, ext = i.Op == Op.AddSubExt;
                R src;
                if (ext)
                {
                    Ld(R.Rcx, rm);
                    Extend(R.Rcx, (int)Bits(w, 15, 13), (int)Bits(w, 12, 10));
                    if (!sf) a.Mov(R.Rcx, R.Rcx, false);
                    src = R.Rcx;
                }
                else
                {
                    src = Operand(w, rm, sf);
                }
                Bin(sub ? X64.Sub : X64.Add, rd, rn, src, 0, sf, ext, ext && !s, s ? (sub ? Flags.Sub : Flags.Add) : null);
                setsFlags = s;
                break;
            }
            case Op.AddSubCarry:
            {
                bool sub = Bits(w, 30, 30) == 1, s = Bits(w, 29, 29) == 1;
                Materialize();
                Ld(R.Rax, rn, false, sf);
                Ld(R.Rcx, rm, false, sf);
                a.Bt(S(L.Nzcv), 29);
                if (sub)
                {
                    a.Cmc();
                    a.Alu(X64.Sbb, R.Rax, R.Rcx, sf);
                }
                else
                {
                    a.Alu(X64.Adc, R.Rax, R.Rcx, sf);
                }
                if (s)
                {
                    NativeCode.NzcvFromHost(a, sub ? 0 : 1);
                    _fl = Flags.Mat;
                }
                St(rd, R.Rax);
                break;
            }
            case Op.CondCompare:
            {
                bool sub = Bits(w, 30, 30) == 1, imm = Bits(w, 11, 11) == 1;
                int other = a.NewLabel(), end = a.NewLabel();
                Prepare();
                a.J(X64.Not(Cond(Bits(w, 15, 12))), other);
                Ld(R.Rax, rn, false, sf);
                if (imm) a.AluImm(sub ? X64.Cmp : X64.Add, R.Rax, (int)Bits(w, 20, 16), sf);
                else AluX(sub ? X64.Cmp : X64.Add, rm, sf);
                NativeCode.NzcvFromHost(a, sub ? 0 : 1);
                a.Jmp(end);
                a.Bind(other);
                a.StoreImm(S(L.Nzcv), (int)(Bits(w, 3, 0) << 28), 4);
                a.StoreImm(S(L.FlagKind), 0, 4);
                a.Bind(end);
                _fl = Flags.Mat;
                break;
            }
            case Op.CondSelect:
            {
                uint op = Bits(w, 30, 30), o2 = Bits(w, 10, 10);
                Prepare();
                // The condition first: making NZCV for it (HI/LS of an addition, ...) uses rcx and rdx.
                // Nothing after it touches the host flags (loads keep them; -x is ~x + 1 through lea).
                var cc = Cond(Bits(w, 15, 12));
                Ld(R.Rdx, rm, false, sf);
                if (op == 1) a.Not(R.Rdx, sf);
                if (o2 == 1) a.Lea(R.Rdx, new Mem(R.Rdx, 1), sf);
                Ld(R.R11, rn, false, sf);
                a.Cmov(cc, R.Rdx, R.R11, sf);
                St(rd, R.Rdx);
                return false;
            }
            case Op.DataProc2:
            {
                uint opcode = Bits(w, 15, 10);
                Ld(R.Rax, rn, false, sf);
                Ld(R.Rcx, rm, false, sf);
                switch (opcode)
                {
                    case 2:
                    case 3:
                    {
                        int zero = a.NewLabel(), done = a.NewLabel();
                        a.Test(R.Rcx, R.Rcx, sf);
                        a.J(CC.E, zero);
                        if (opcode == 2)
                        {
                            a.Alu(X64.Xor, R.Rdx, R.Rdx, false);
                            a.Div(R.Rcx, sf);
                        }
                        else
                        {
                            int normal = a.NewLabel();
                            a.AluImm(X64.Cmp, R.Rcx, -1, sf);
                            a.J(CC.NE, normal);
                            a.Neg(R.Rax, sf);
                            a.Jmp(done);
                            a.Bind(normal);
                            a.Cqo(sf);
                            a.Idiv(R.Rcx, sf);
                        }
                        a.Jmp(done);
                        a.Bind(zero);
                        a.Alu(X64.Xor, R.Rax, R.Rax, false);
                        a.Bind(done);
                        if (!sf) a.Mov(R.Rax, R.Rax, false);
                        break;
                    }
                    default:
                        a.ShiftCl(opcode switch { 8 => X64.Shl, 9 => X64.Shr, 10 => X64.Sar, _ => X64.Ror }, R.Rax, sf);
                        break;
                }
                St(rd, R.Rax);
                break;
            }
            case Op.DataProc1:
            {
                uint opcode = Bits(w, 15, 10);
                Ld(R.Rax, rn, false, sf);
                switch (opcode)
                {
                    case 0: // RBIT: swap bits, pairs and nibbles, then the bytes
                        foreach (var (mask, sh) in (ReadOnlySpan<(ulong, int)>)[(0x5555555555555555, 1), (0x3333333333333333, 2), (0x0f0f0f0f0f0f0f0f, 4)])
                        {
                            a.Mov(R.Rcx, R.Rax, sf);
                            a.Shift(X64.Shr, R.Rcx, sh, sf);
                            if (sf)
                            {
                                a.MovImm(R.R11, mask);
                                a.Alu(X64.And, R.Rcx, R.R11);
                                a.Alu(X64.And, R.Rax, R.R11);
                            }
                            else
                            {
                                a.AluImm(X64.And, R.Rcx, unchecked((int)(uint)mask), false);
                                a.AluImm(X64.And, R.Rax, unchecked((int)(uint)mask), false);
                            }
                            a.Shift(X64.Shl, R.Rax, sh, sf);
                            a.Alu(X64.Or, R.Rax, R.Rcx, sf);
                        }
                        a.Bswap(R.Rax, sf);
                        break;
                    case 1: // REV16
                        a.Mov(R.Rcx, R.Rax, sf);
                        a.Shift(X64.Shr, R.Rax, 8, sf);
                        a.Shift(X64.Shl, R.Rcx, 8, sf);
                        AluConst(X64.And, R.Rax, 0x00ff00ff00ff00ffUL & (sf ? ulong.MaxValue : uint.MaxValue), sf);
                        AluConst(X64.And, R.Rcx, 0xff00ff00ff00ff00UL & (sf ? ulong.MaxValue : uint.MaxValue), sf);
                        a.Alu(X64.Or, R.Rax, R.Rcx, sf);
                        break;
                    case 2: // REV32 (REV of a W register)
                        a.Bswap(R.Rax, sf);
                        if (sf) a.Shift(X64.Ror, R.Rax, 32);
                        break;
                    case 3:
                        a.Bswap(R.Rax);
                        break;
                    case 4:
                        a.Lzcnt(R.Rax, R.Rax, sf);
                        break;
                    default: // CLS: clz(x ^ (x asr 1)) - 1
                        a.Mov(R.Rcx, R.Rax, sf);
                        a.Shift(X64.Sar, R.Rcx, 1, sf);
                        a.Alu(X64.Xor, R.Rax, R.Rcx, sf);
                        a.Lzcnt(R.Rax, R.Rax, sf);
                        a.AluImm(X64.Sub, R.Rax, 1, sf);
                        break;
                }
                St(rd, R.Rax);
                break;
            }
            case Op.DataProc3:
            {
                uint op31 = Bits(w, 23, 21);
                bool sub = Bits(w, 15, 15) == 1;
                int ra = (int)Bits(w, 14, 10);
                if (op31 is 2 or 6)
                {
                    Ld(R.Rax, rn);
                    Ld(R.Rcx, rm);
                    if (op31 == 2) a.Imul1(R.Rcx);
                    else a.Mul(R.Rcx);
                    St(rd, R.Rdx);
                    break;
                }
                bool is64 = op31 == 0 ? sf : true;
                if (op31 == 1)
                {
                    Ld(R.Rax, rn, false, false);
                    a.Movsxd(R.Rax, R.Rax);
                    Ld(R.Rcx, rm, false, false);
                    a.Movsxd(R.Rcx, R.Rcx);
                }
                else
                {
                    Ld(R.Rax, rn, false, op31 == 0 && sf);
                    Ld(R.Rcx, rm, false, op31 == 0 && sf);
                }
                a.Imul(R.Rax, R.Rcx, is64);
                if (sub)
                {
                    Ld(R.Rcx, ra, false, is64);
                    a.Alu(X64.Sub, R.Rcx, R.Rax, is64);
                    St(rd, R.Rcx);
                }
                else
                {
                    if (ra != 31) AluX(X64.Add, ra, is64);
                    St(rd, R.Rax);
                }
                break;
            }
            case Op.B:
                if (Bits(w, 31, 31) == 1)
                {
                    StConst(30, Pc + 4, R.Rax);
                    ulong target = Pc + (ulong)i.Off;
                    if (CallOut(Pc + 4, () => ExitNext(target), target)) return true;
                }
                ExitNext(Pc + (ulong)i.Off, end: true);
                return true;
            case Op.BCond:
            case Op.CB:
            case Op.TB:
            {
                int notTaken = a.NewLabel();
                CC taken;
                if (i.Op == Op.BCond)
                {
                    Prepare();
                    taken = Cond(Bits(w, 3, 0));
                }
                else if (i.Op == Op.CB)
                {
                    if (Mapped(i.Rt) && i.Rt != 31) a.Test(_map[i.Rt], _map[i.Rt], sf);
                    else if (i.Rt == 31) a.Alu(X64.Cmp, R.Rax, R.Rax);
                    else a.AluImm(X64.Cmp, XMem(i.Rt), 0, sf);
                    // CBZ (bit 24 0) is taken on zero.
                    taken = Bits(w, 24, 24) == 1 ? CC.NE : CC.E;
                    _host = false;
                }
                else
                {
                    int bit = (int)(Bits(w, 31, 31) << 5 | Bits(w, 23, 19));
                    var r = In(R.Rcx, i.Rt);
                    a.Bt(r, bit);
                    // TBZ (bit 24 0) is taken on a clear bit.
                    taken = Bits(w, 24, 24) == 1 ? CC.B : CC.AE;
                    _host = false;
                }
                int target = IndexOf(_blocks, Pc + (ulong)i.Off);
                if (_k == _n - 1 && target >= 0)
                {
                    // Taken, straight to a block of the region (the flags left as both ways need them:
                    // a store leaves the host's).
                    Spill(_fl, _fl64);
                    _fl = Flags.Incoming;
                    a.J(taken, _starts[target]);
                    ExitNext(Pc + 4, end: true);
                    return true;
                }
                if (_k == _n - 1)
                {
                    // Both ways leave the flags in the state: stored once, before the jump (a store
                    // leaves the host's).
                    Spill(_fl, _fl64);
                    _fl = Flags.Incoming;
                    if (BareLink(Pc + (ulong)i.Off))
                    {
                        // Taken, straight out by the jcc itself (a link site): not taken falls through.
                        LinkJump(taken, Pc + (ulong)i.Off);
                        ExitNext(Pc + 4, end: true);
                        return true;
                    }
                }
                a.J(X64.Not(taken), notTaken);
                if (_k < _n - 1)
                {
                    // In an exclusive sequence (Translate): taken, it leaves the block here.
                    var (fl, fl64, host) = (_fl, _fl64, _host);
                    if (_charge > 0) a.AluImm(X64.Add, S(L.Budget), _n - _k - 1);
                    ExitNext(Pc + (ulong)i.Off);
                    a.Bind(notTaken);
                    (_fl, _fl64, _host) = (fl, fl64, false);
                    return false;
                }
                ExitNext(Pc + (ulong)i.Off);
                a.Bind(notTaken);
                ExitNext(Pc + 4, end: true);
                return true;
            }
            case Op.BR:
                Ld(R.Rax, i.Rn);
                if (Bits(w, 24, 21) == 2)
                {
                    // A return: the target as it is first, against the pcs the region and the host's
                    // stack keep (a pc has no tag, so one equal to it has none to take off).
                    ExitDynamic(ret: true, untag: true);
                    return true;
                }
                if (Bits(w, 24, 21) == 1)
                {
                    StConst(30, Pc + 4, R.Rcx);
                    if (CallOut(Pc + 4, () => ExitDynamic(untag: true))) return true;
                }
                ExitDynamic(untag: true);
                return true;
            case Op.Svc:
                a.StoreImm(S(L.Reason), Exit.Syscall, 4);
                a.MovImm(R.Rax, Pc + 4);
                ExitDynamic(chain: false);
                return true;
            case Op.Mrs:
                switch (i.Sys)
                {
                    case 1:
                        a.Load(R.Rax, S(L.Tpidr));
                        break;
                    case 2:
                        Materialize();
                        a.Load(R.Rax, S(L.Nzcv), 4);
                        break;
                    case 4:
                        // FPCR: the word before the V registers' file's FPSR (SimdFp).
                        a.Load(R.Rax, S(L.VRegs));
                        a.Load(R.Rax, new Mem(R.Rax, -20), 4);
                        break;
                    case 5:
                        // CNTVCT_EL0: the counter word - the budget - what is charged from here on (the
                        // host flags stay: they may hold the guest's).
                        a.Load(R.Rcx, S(L.Budget));
                        a.Not(R.Rcx);
                        a.Load(R.Rax, S(L.Counter));
                        a.Lea(R.Rax, new Mem(R.Rax, 1 - (_onward - _k), R.Rcx));
                        break;
                    default:
                        a.MovImm(R.Rax, i.Const);
                        break;
                }
                St(i.Rt, R.Rax);
                return false;
            case Op.Msr:
                if (i.Sys == 1)
                {
                    Ld(R.Rax, i.Rt);
                    a.Store(S(L.Tpidr), R.Rax);
                }
                else
                {
                    Ld(R.Rax, i.Rt, false, false);
                    a.AluImm(X64.And, R.Rax, unchecked((int)0xf0000000), false);
                    a.Store(S(L.Nzcv), R.Rax, 4);
                    a.StoreImm(S(L.FlagKind), 0, 4);
                    _fl = Flags.Mat;
                }
                break;
            case Op.DcZva:
                Ld(R.Rax, i.Rt);
                a.AluImm(X64.And, R.Rax, ~63);
                Access(64, true);
                Fold();
                for (int k = 0; k < 64; k += 8) a.StoreImm(new Mem(R.Rdx, k), 0);
                break;
            case Op.Simd when i.Sop == SimdOp.Helper:
                if (!SimdNative(i)) Helper(i);
                break;
            case Op.Simd:
                Simd(i, rd, rn, rm);
                break;
            case Op.LoadStore:
                if (i.Excl == 1) Exclusive(i);
                else if (i.Excl >= 3) Atomic(i);
                else
                {
                    LoadStore(i);
                    // STLR then LDAR must not pass each other (x64 lets a load pass an earlier store).
                    if (i.Excl == 2 && !i.Load && _code.Smp) a.Mfence();
                }
                break;
            default:
                throw new InvalidOperationException("native: instruction kwemu runs: " + w.ToString("x8"));
        }
        if (!setsFlags) _host = false;
        else _host = true;
        return false;
    }

    /// <summary>The SIMD instructions the decoder takes, on the V registers (rcx their address).</summary>
    private void Simd(Insn i, int rd, int rn, int rm)
    {
        var a = _a;
        Mem V(int v, int offset = 0) => new(R.Rcx, 16 * v + offset);
        if (i.Sop is SimdOp.DupGen or SimdOp.InsGen or SimdOp.FmovTo) Ld(R.Rax, rn);
        a.Load(R.Rcx, S(L.VRegs));
        switch (i.Sop)
        {
            case SimdOp.DupGen:
                switch (i.Esize)
                {
                    case 1:
                        a.Movzx8(R.Rax, R.Rax);
                        a.MovImm(R.R11, 0x0101010101010101);
                        a.Imul(R.Rax, R.R11);
                        break;
                    case 2:
                        a.Movzx16(R.Rax, R.Rax);
                        a.MovImm(R.R11, 0x0001000100010001);
                        a.Imul(R.Rax, R.R11);
                        break;
                    case 4:
                        a.Mov(R.Rax, R.Rax, false);
                        a.Mov(R.R11, R.Rax);
                        a.Shift(X64.Shl, R.R11, 32);
                        a.Alu(X64.Or, R.Rax, R.R11);
                        break;
                }
                a.Store(V(rd), R.Rax);
                if (i.Q) a.Store(V(rd, 8), R.Rax);
                else a.StoreImm(V(rd, 8), 0);
                break;
            case SimdOp.MovImm:
                a.MovImm(R.Rax, i.Mode2 == 2 ? ~i.Const : i.Const);
                for (int k = 0; k < (i.Q ? 2 : 1); k++)
                {
                    if (i.Mode2 == 0) a.Store(V(rd, 8 * k), R.Rax);
                    else a.Alu(i.Mode2 == 1 ? X64.Or : X64.And, V(rd, 8 * k), R.Rax);
                }
                if (!i.Q) a.StoreImm(V(rd, 8), 0);
                break;
            case SimdOp.Umov:
                a.Load(R.Rax, V(rn, i.Index * i.Esize), i.Esize);
                St(rd, R.Rax);
                break;
            case SimdOp.InsGen:
                a.Store(V(rd, i.Index * i.Esize), R.Rax, i.Esize);
                break;
            case SimdOp.Logic:
                for (int k = 0; k < (i.Q ? 2 : 1); k++)
                {
                    a.Load(R.Rax, V(rn, 8 * k));
                    a.Load(R.Rdx, V(rm, 8 * k));
                    switch (i.Mode2)
                    {
                        case 0: a.Alu(X64.And, R.Rax, R.Rdx); break;
                        case 1: a.Not(R.Rdx); a.Alu(X64.And, R.Rax, R.Rdx); break;
                        case 2: a.Alu(X64.Or, R.Rax, R.Rdx); break;
                        case 3: a.Not(R.Rdx); a.Alu(X64.Or, R.Rax, R.Rdx); break;
                        case 4: a.Alu(X64.Xor, R.Rax, R.Rdx); break;
                        case 5: // BSL: b ^ ((a ^ b) & d)
                            a.Alu(X64.Xor, R.Rax, R.Rdx);
                            a.Alu(X64.And, R.Rax, V(rd, 8 * k));
                            a.Alu(X64.Xor, R.Rax, R.Rdx);
                            break;
                        default: // BIT: d ^ ((a ^ d) & b); BIF: d ^ ((a ^ d) & ~b)
                            a.Load(R.R11, V(rd, 8 * k));
                            a.Alu(X64.Xor, R.Rax, R.R11);
                            if (i.Mode2 == 7) a.Not(R.Rdx);
                            a.Alu(X64.And, R.Rax, R.Rdx);
                            a.Alu(X64.Xor, R.Rax, R.R11);
                            break;
                    }
                    a.Store(V(rd, 8 * k), R.Rax);
                }
                if (!i.Q) a.StoreImm(V(rd, 8), 0);
                break;
            case SimdOp.CmEq:
                // movdqu xmm0, Vn; xmm1 = Vm or zero; pcmpeq; movdqu Vd, xmm0
                a.Sse(0xf3, 0, V(rn), 0x6f);
                if (i.Mode2 == 1) a.Sse(0x66, 1, 1, 0xef);
                else a.Sse(0xf3, 1, V(rm), 0x6f);
                switch (i.Esize)
                {
                    case 1: a.Sse(0x66, 0, 1, 0x74); break;
                    case 2: a.Sse(0x66, 0, 1, 0x75); break;
                    case 4: a.Sse(0x66, 0, 1, 0x76); break;
                    default: a.Sse(0x66, 0, 1, 0x38, 0x29); break;
                }
                a.Sse(0xf3, 0, V(rd), 0x7f);
                if (!i.Q) a.StoreImm(V(rd, 8), 0);
                break;
            case SimdOp.FmovTo:
                if (i.Index == 1)
                {
                    a.Store(V(rd, 8), R.Rax);
                    break;
                }
                if (i.Esize == 4) a.Mov(R.Rax, R.Rax, false);
                a.Store(V(rd), R.Rax);
                a.StoreImm(V(rd, 8), 0);
                break;
            case SimdOp.FmovFrom:
                a.Load(R.Rax, V(rn, 8 * i.Index), i.Index == 1 ? 8 : i.Esize);
                St(rd, R.Rax);
                break;
            default:
                throw new InvalidOperationException("native: SIMD instruction kwemu runs: " + i.W.ToString("x8"));
        }
    }

    /// <summary>rcx = Rm shifted as a shifted-register operand (LSL, LSR, ASR, ROR by imm6), zero-extended if 32-bit.</summary>
    private void Shifted(uint w, int rm, bool sf)
    {
        Ld(R.Rcx, rm, false, sf);
        int amount = (int)Bits(w, 15, 10);
        if (amount == 0) return;
        _a.Shift(Bits(w, 23, 22) switch { 0 => X64.Shl, 1 => X64.Shr, 2 => X64.Sar, _ => X64.Ror }, R.Rcx, amount, sf);
    }

    /// <summary>r = ExtendReg(r, option) shifted left.</summary>
    private void Extend(R r, int option, int shift)
    {
        var a = _a;
        switch (option)
        {
            case 0: a.Movzx8(r, r); break;
            case 1: a.Movzx16(r, r); break;
            case 2: a.Mov(r, r, false); break;
            case 4: a.Movsx8(r, r, true); break;
            case 5: a.Movsx16(r, r, true); break;
            case 6: a.Movsxd(r, r); break;
        }
        if (shift != 0) a.Shift(X64.Shl, r, shift);
    }

    private void Bitfield(uint w, bool sf, int rd, int rn)
    {
        var a = _a;
        uint opc = Bits(w, 30, 29);
        int r = (int)Bits(w, 21, 16), s = (int)Bits(w, 15, 10), ds = sf ? 64 : 32;
        if (opc == 2)
        {
            // UBFM: the field moved to the top, then down.
            var d = Dest(rd);
            if (s == 7 && r == 0) a.Movzx8(d, In(R.Rax, rn));
            else if (s == 15 && r == 0) a.Movzx16(d, In(R.Rax, rn));
            else
            {
                Into(d, rn, false, sf);
                if (s >= r)
                {
                    if (ds - 1 - s != 0) a.Shift(X64.Shl, d, ds - 1 - s, sf);
                    if (ds - 1 - s + r != 0) a.Shift(X64.Shr, d, ds - 1 - s + r, sf);
                }
                else
                {
                    if (ds - 1 - s != 0) a.Shift(X64.Shl, d, ds - 1 - s, sf);
                    if (r - 1 - s != 0) a.Shift(X64.Shr, d, r - 1 - s, sf);
                }
            }
            if (d == R.Rax) St(rd, R.Rax);
            return;
        }
        if (opc == 0)
        {
            // SBFM, in 64 bits.
            Ld(R.Rax, rn, false, sf);
            a.Shift(X64.Shl, R.Rax, 63 - s);
            if (s >= r)
            {
                a.Shift(X64.Sar, R.Rax, 63 - s + r);
            }
            else
            {
                a.Shift(X64.Sar, R.Rax, 63 - s);
                a.Shift(X64.Shl, R.Rax, ds - r);
            }
            if (!sf) a.Mov(R.Rax, R.Rax, false);
            St(rd, R.Rax);
            return;
        }
        // BFM: BFXIL or BFI.
        ulong mask;
        Ld(R.Rax, rn, false, sf);
        if (s >= r)
        {
            mask = Ones(s - r + 1);
            if (r != 0) a.Shift(X64.Shr, R.Rax, r, sf);
        }
        else
        {
            mask = Ones(s + 1) << (ds - r);
            a.Shift(X64.Shl, R.Rax, ds - r, sf);
        }
        if (!sf) mask &= uint.MaxValue;
        a.MovImm(R.R11, mask);
        a.Alu(X64.And, R.Rax, R.R11, sf);
        a.Not(R.R11, sf);
        Ld(R.Rcx, rd, false, sf);
        a.Alu(X64.And, R.Rcx, R.R11, sf);
        a.Alu(X64.Or, R.Rax, R.Rcx, sf);
        St(rd, R.Rax);
    }

    // ---- memory --------------------------------------------------------------------

    /// <summary>
    /// rdx = the host address of the guest page of the access of bytes at the guest address in rax
    /// (kept), write or read, through the TLB, and rcx the offset in the page (the access is at
    /// [rdx + rcx]; <see cref="Fold"/> adds them); or leaves the block for kwemu to run the
    /// instruction. The host address is a guest page's plus the offset in the page, never the
    /// guest address plus something (Spectre variant 1: a mispredicted look-up stays within a page
    /// of guest memory). With a base register (bas), the page its accesses last found is tried first.
    /// inRcx: the address is in rcx, not rax, and rax is left as it may (one move fewer).
    /// </summary>
    private void Access(int bytes, bool write, int bas = -1, int exit = -1, bool inRcx = false)
    {
        var a = _a;
        if (bas >= 0)
        {
            // The page the base register's accesses last found first (one compare: the access lies in
            // it), else through the TLB, which then gives it. sp's goes through the write TLB, and
            // the frame pointer shares it (its accesses are mostly to sp's page).
            bool stack = bas is 31 or 29;
            int va = stack ? L.StackVa : L.Pages + 16 * (bas + (write ? 32 : 0));
            bool fill = write || stack;
            int other = a.NewLabel(), done = a.NewLabel(), kwemu = ExitHere();
            Count(40);
            // The address in rcx already (inRcx: rax is not needed past the access), else in rax.
            if (!inRcx) a.Mov(R.Rcx, R.Rax);
            a.Alu(X64.Xor, R.Rcx, S(va));
            a.AluImm(X64.Cmp, R.Rcx, 4096 - bytes);
            a.J(CC.A, other);
            a.Load(R.Rdx, S(va + 8));
            // rcx is the offset in the page by now; masked all the same, for a mispredicted
            // compare (Spectre variant 1).
            a.AluImm(X64.And, R.Rcx, 0xfff, false);
            a.Bind(done);
            _cold.Add(new ColdPath(ColdKind.Line, L1: other, L2: done, L3: kwemu, N: bytes | (write ? 1 << 16 : 0) | (fill ? 1 << 17 : 0), P: (ulong)va, Flag: inRcx));
            return;
        }
        int h = write ? 16 : 0;
        if (s_tlbCall && _code.LookupStub(bytes, write, inRcx) is long stub and not 0)
        {
            // The look-up out of line: a call instead of the sequence (front-end bound code).
            Count(16);
            if (s_tlbExit && exit < 0 && !_inCold)
            {
                // The stub itself goes to the exit where there is no page (NativeCode.FailureExit).
                a.CallTo(_code.LookupStub(bytes, write, inRcx, exits: true));
                _fails.Add((a.Length - 4, ExitHere()));
                return;
            }
            a.CallTo(stub);
            a.Test(R.Rdx, R.Rdx);
            if (exit < 0) exit = ExitHere();
            a.J(CC.E, exit);
            return;
        }
        int miss = a.NewLabel(), hit = a.NewLabel();
        Count(48);
        if (inRcx)
        {
            // The address in rcx (inRcx): the set in rdx, the page compared in rax, and the offset
            // straight from rcx, one move fewer than from rax; on a miss, the stub's registers.
            if (s_bmi2)
            {
                a.Rorx(R.Rdx, R.Rcx, 12 - 5);
            }
            else
            {
                a.Mov(R.Rdx, R.Rcx);
                a.Shift(X64.Shr, R.Rdx, 12 - 5);
            }
            a.AluImm(X64.And, R.Rdx, (L.TlbSets - 1) << 5, false);
            if (bytes > 1) a.Lea(R.Rax, new Mem(R.Rcx, bytes - 1));
            else a.Mov(R.Rax, R.Rcx);
            a.Shift(X64.Shr, R.Rax, 12);
            a.Alu(X64.Cmp, R.Rax, new Mem(R.R15, L.Tlb + h, R.Rdx));
            a.J(CC.NE, miss);
            a.Load(R.Rdx, new Mem(R.R15, L.Tlb + h + 8, R.Rdx));
            a.AluImm(X64.And, R.Rcx, 0xfff, false);
            a.Bind(hit);
            if (exit < 0) exit = ExitHere();
            _cold.Add(new ColdPath(ColdKind.MissRcx, L1: miss, L2: hit, L3: exit, N: bytes | (write ? 1 << 16 : 0)));
            return;
        }
        if (s_bmi2)
        {
            a.Rorx(R.Rcx, R.Rax, 12 - 5);
        }
        else
        {
            a.Mov(R.Rcx, R.Rax);
            a.Shift(X64.Shr, R.Rcx, 12 - 5);
        }
        a.AluImm(X64.And, R.Rcx, (L.TlbSets - 1) << 5, false);
        if (bytes > 1) a.Lea(R.Rdx, new Mem(R.Rax, bytes - 1));
        else a.Mov(R.Rdx, R.Rax);
        a.Shift(X64.Shr, R.Rdx, 12);
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Tlb + h, R.Rcx));
        a.J(CC.NE, miss);
        a.Load(R.Rdx, new Mem(R.R15, L.Tlb + h + 8, R.Rcx));
        Offset();
        a.Bind(hit);
        if (exit < 0) exit = ExitHere();
        // The second way and the fill are shared stubs: rdx the host address, or 0.
        _cold.Add(new ColdPath(ColdKind.Miss, L1: miss, L2: hit, L3: exit, N: bytes | (write ? 1 << 16 : 0)));
    }

    /// <summary>A page line's miss (<see cref="Access"/> with a base, <see cref="ColdKind.Line"/>): through the TLB, which refills the line.</summary>
    private void LineMiss(in ColdPath c)
    {
        var a = _a;
        int other = c.L1, done = c.L2, kwemu = c.L3, va = (int)c.P, bytes = c.N & 0xffff;
        bool write = (c.N >> 16 & 1) != 0, fill = (c.N >> 17 & 1) != 0, inRcx = c.Flag;
        a.Bind(other);
        if (inRcx)
        {
            // rax = the address again: rcx is it xor the line's page.
            a.Mov(R.Rax, R.Rcx);
            a.Alu(X64.Xor, R.Rax, S(va));
        }
        Count(32);
        // A read through sp's page on a page it may not write (copy-on-write after a fork,
        // say): through the read TLB, the page left as it was.
        int read = fill && !write ? a.NewLabel() : kwemu;
        int got = a.NewLabel();
        Access(bytes, fill, -1, read);
        a.Bind(got);
        // The line: the page's guest address and host address.
        a.Store(S(va + 8), R.Rdx);
        a.Mov(R.Rcx, R.Rax);
        a.AluImm(X64.And, R.Rcx, -4096);
        a.Store(S(va), R.Rcx);
        Offset();
        a.Jmp(done);
        if (read != kwemu)
        {
            a.Bind(read);
            Access(bytes, false, -1, kwemu);
            a.Jmp(done);
        }
    }

    /// <summary>CSLINUX_BBJIT_BMI2=0: not the BMI2 instructions, though the host has them.</summary>
    /// <summary>
    /// TLB look-ups through the shared stubs (<see cref="NativeCode.LookupStub"/>), unless
    /// CSLINUX_BBJIT_TLBCALL=0: translated code is front-end bound, and a call is 14 bytes where
    /// the inline sequence is about 48 (SDK commands: code -24%, IPC 1.24 -> 1.51).
    /// </summary>
    private static readonly bool s_tlbCall = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_TLBCALL") != "0";

    /// <summary>
    /// CSLINUX_BBJIT_TLBEXIT=1: a look-up call has no test after it; the stub goes to the exit
    /// recorded for the call (5 bytes an access instead of 14).
    /// </summary>
    private static readonly bool s_tlbExit = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_TLBEXIT") == "1";

    /// <summary>The look-up calls that do not return without a page: {offset of the rel32, label of the exit}; offsets once <see cref="Fails"/> ran.</summary>
    private readonly List<(int At, int Exit)> _fails = [];
    private bool _inCold;

    /// <summary>The calls' exits as offsets in the code, for the checker (labels before).</summary>
    private ReadOnlySpan<(int At, int Exit)> Fails()
    {
        var fails = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_fails);
        foreach (ref var f in fails) f.Exit = _a.Offset(f.Exit);
        return fails;
    }

    private static readonly bool s_bmi2 = System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_BMI2") != "0";

    /// <summary>rcx = the offset of the guest address in rax in its page.</summary>
    private void Offset()
    {
        _a.Mov(R.Rcx, R.Rax, false);
        _a.AluImm(X64.And, R.Rcx, 0xfff, false);
    }

    /// <summary>rdx = the host address of the access (<see cref="Access"/>'s page plus offset), for what needs rcx.</summary>
    private void Fold() => _a.Alu(X64.Add, R.Rdx, R.Rcx);

    /// <summary>Whether the innermost loop pc is in leaves register r as it is or steps it.</summary>
    private bool InLoopSteady(ulong pc, int r)
    {
        int best = -1;
        for (int j = 0; j < _loops.Count; j++)
            if (pc >= _loops[j].From && pc <= _loops[j].To && (best < 0 || _loops[j].To - _loops[j].From < _loops[best].To - _loops[best].From))
                best = j;
        return best >= 0 && (_moved[best] >> r & 1) == 0;
    }


    private void LoadStore(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        int total = i.Regs * bytes;
        if (_k <= _groupEnd)
        {
            Member(i);
            return;
        }
        // sp's page everywhere (and the frame pointer's, which mostly points into the stack too), a
        // base register's in the loops that leave it or step it.
        ulong pc = _pc0 + 4 * (ulong)_k;
        bool line = i.Mode != Mode.Literal && (i.Rn is 31 or 29 || InLoopSteady(pc, i.Rn));
        // Without write-back the address goes straight into rcx, where the line's compare and the
        // offset want it (Access): rax, the address, is not needed after the access then.
        bool inRcx = i.Mode is not (Mode.Pre or Mode.Post or Mode.Literal);
        var va = inRcx ? R.Rcx : R.Rax;
        switch (i.Mode)
        {
            case Mode.Literal:
                a.MovImm(R.Rax, Pc + (ulong)i.Off);
                break;
            case Mode.Post:
                Ld(R.Rax, i.Rn, true);
                break;
            case Mode.Reg when i.Option is 3 or 7 && i.Rm != 31 && i.Amount <= 3:
            {
                // LSL (UXTX/SXTX): base + index << amount in one lea.
                var idx = In(R.Rcx, i.Rm);
                var bas = In(R.Rax, i.Rn, true);
                a.Lea(va, new Mem(bas, 0, idx, 1 << i.Amount));
                break;
            }
            case Mode.Reg:
                Ld(R.Rcx, i.Rm);
                Extend(R.Rcx, i.Option, i.Amount);
                Ld(R.Rax, i.Rn, true);
                if (inRcx) a.Alu(X64.Add, R.Rcx, R.Rax);
                else a.Alu(X64.Add, R.Rax, R.Rcx);
                break;
            default:
                if (i.Imm != 0 && i.Imm is >= int.MinValue and <= int.MaxValue)
                {
                    a.Lea(va, new Mem(In(va, i.Rn, true), (int)i.Imm));
                }
                else
                {
                    Ld(va, i.Rn, true);
                    if (i.Imm != 0) AluConst(X64.Add, va, (ulong)i.Imm, true);
                }
                break;
        }
        Access(total, !i.Load, line ? i.Rn : -1, inRcx: inRcx);
        if (_exK < 0 && A64.Group(_insns, _k, out int end, out int lo, out int hi))
        {
            First(i, end, lo, hi);
            return;
        }

        // The page in rdx, the offset in it in rcx (Access): rcx is read by each access, so loads
        // put into it last and stores take their values through r11.
        Mem At(int disp) => new(R.Rdx, disp, R.Rcx);
        if (i.Simd)
        {
            Fold();
            // Write-back first: the data moves touch only V registers.
            WriteBack(i);
            a.Load(R.Rcx, S(L.VRegs));
            if (i.Selem != 0)
            {
                // Interleaved or single-lane: element by element.
                foreach (var (_, voff, moff) in A64.StructMoves(i))
                {
                    if (i.Load)
                    {
                        a.Load(R.R11, new Mem(R.Rdx, moff), i.Esize);
                        a.Store(new Mem(R.Rcx, voff), R.R11, i.Esize);
                    }
                    else
                    {
                        a.Load(R.R11, new Mem(R.Rcx, voff), i.Esize);
                        a.Store(new Mem(R.Rdx, moff), R.R11, i.Esize);
                    }
                }
                if (A64.ZeroUpper(i))
                    for (int k = 0; k < i.Regs; k++) a.StoreImm(new Mem(R.Rcx, 16 * i.Reg(k) + 8), 0);
                return;
            }
            for (int k = 0; k < i.Regs; k++) VAccess(i.Reg(k), k * bytes, i);
            return;
        }
        Plain(i);
        WriteBack(i);
    }

    /// <summary>A plain access (<see cref="A64.Plain"/>) at the page in rdx plus the offset in rcx, rdx kept.</summary>
    private void Plain(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        Mem At(int disp) => new(R.Rdx, disp, R.Rcx);
        int size = Math.Min(bytes, 8);
        bool signed = i.Sext != 0;
        if (i.Load)
        {
            if (i.Pair)
            {
                // The base is in rax by now (a pair may load its base register, without write-back).
                // The second first: the first may be rcx.
                var d1 = Dest(i.Rt);
                if (d1 == R.Rax) d1 = R.Rcx;
                var d2 = Dest(i.Rt2);
                if (d2 == R.Rax) d2 = R.R11;
                a.Load(d2, At(bytes), size, signed);
                if (i.Sext == 32 && size < 4) a.Mov(d2, d2, false);
                a.Load(d1, At(0), size, signed);
                if (i.Sext == 32 && size < 4) a.Mov(d1, d1, false);
                if (d2 == R.R11) St(i.Rt2, R.R11);
                if (d1 == R.Rcx) St(i.Rt, R.Rcx);
            }
            else
            {
                var dst = Mapped(i.Rt) && i.Rt != 31 ? _map[i.Rt] : R.Rcx;
                a.Load(dst, At(0), size, signed);
                if (signed && i.Sext == 32 && size < 4) a.Mov(dst, dst, false);
                if (dst == R.Rcx) St(i.Rt, R.Rcx);
            }
        }
        else
        {
            StoreReg(i.Rt, At(0), size);
            if (i.Pair) StoreReg(i.Rt2, At(bytes), size);
        }
    }

    // ---- accesses that share a lookup (A64.Group) ----------------------------------------

    /// <summary>The last instruction of the group of accesses being emitted (-1: none).</summary>
    private int _groupEnd = -1;

    /// <summary>A group's first access, looked up (rdx the page, rcx the offset): the test that the group lies in the page, then the access.</summary>
    private void First(Insn i, int end, int lo, int hi)
    {
        var a = _a;
        int alone = a.NewLabel();
        // rcx is the offset in the page (0-4095): with lo >= 0 the group lies in it when rcx + hi
        // does; below the first, rcx + lo must not go under the page either (unsigned compare).
        if (lo >= 0) a.AluImm(X64.Cmp, R.Rcx, 4096 - hi);
        else
        {
            a.Lea(R.R11, new Mem(R.Rcx, lo));
            a.AluImm(X64.Cmp, R.R11, 4096 - (hi - lo));
        }
        a.J(CC.A, alone);
        _host = false;
        Plain(i);
        WriteBack(i);
        _groupEnd = end;
        int left = _charge > 0 ? _n - _k - 1 : 0;
        ulong next = Pc + 4;
        var (fl, fl64, wmask, cur) = (_fl, _fl64, _wmask, _cur);
        ColdAct(() =>
        {
            // On two pages: the first alone, then the code at the next instruction.
            var (fl1, fl641, wmask1, cur1) = (_fl, _fl64, _wmask, _cur);
            (_fl, _fl64, _wmask, _cur) = (fl, fl64, wmask, cur);
            a.Bind(alone);
            Plain(i);
            WriteBack(i);
            if (left > 0) a.AluImm(X64.Add, S(L.Budget), left);
            ExitNext(next);
            (_fl, _fl64, _wmask, _cur) = (fl1, fl641, wmask1, cur1);
        });
    }

    /// <summary>An access after a group's first: its offset in the page the first found (rdx), from the base register.</summary>
    private void Member(Insn i)
    {
        var a = _a;
        if (i.Imm != 0 && i.Imm is >= int.MinValue and <= int.MaxValue) a.Lea(R.Rcx, new Mem(In(R.Rcx, i.Rn, true), (int)i.Imm));
        else
        {
            Ld(R.Rcx, i.Rn, true);
            if (i.Imm != 0) AluConst(X64.Add, R.Rcx, (ulong)i.Imm, true);
        }
        // In the page whatever the base holds (Spectre variant 1): the first's test put it there.
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
        _host = false;
        Plain(i);
        if (_k == _groupEnd) _groupEnd = -1;
    }

    private void StoreReg(int rt, Mem m, int size)
    {
        if (rt == 31)
        {
            _a.StoreImm(m, 0, size);
            return;
        }
        _a.Store(m, In(R.R11, rt), size);
    }

    private void WriteBack(Insn i)
    {
        if (i.Mode == Mode.Pre)
        {
            St(i.Rn, R.Rax, true);
        }
        else if (i.PostRm)
        {
            _a.Alu(X64.Add, R.Rax, In(R.Rcx, i.Rm));
            St(i.Rn, R.Rax, true);
        }
        else if (i.Mode == Mode.Post)
        {
            if (i.Imm is >= int.MinValue and <= int.MaxValue) _a.Lea(R.Rax, new Mem(R.Rax, (int)i.Imm));
            else AluConst(X64.Add, R.Rax, (ulong)i.Imm, true);
            St(i.Rn, R.Rax, true);
        }
    }

    /// <summary>A V register's load or store at rdx + offset (rcx the V registers): a load zeroes the register's bytes past those loaded.</summary>
    private void VAccess(int v, int offset, Insn i)
    {
        var a = _a;
        var reg = new Mem(R.Rcx, 16 * v);
        if (i.Load)
        {
            a.Load(R.R11, new Mem(R.Rdx, offset), Math.Min(1 << i.Size, 8));
            a.Store(reg, R.R11);
            if (i.Size == 4)
            {
                a.Load(R.R11, new Mem(R.Rdx, offset + 8));
                a.Store(reg with { Disp = 16 * v + 8 }, R.R11);
            }
            else
            {
                a.StoreImm(reg with { Disp = 16 * v + 8 }, 0);
            }
            return;
        }
        int size = Math.Min(1 << i.Size, 8);
        a.Load(R.R11, reg, size);
        a.Store(new Mem(R.Rdx, offset), R.R11, size);
        if (i.Size == 4)
        {
            a.Load(R.R11, reg with { Disp = 16 * v + 8 });
            a.Store(new Mem(R.Rdx, offset + 8), R.R11);
        }
    }

    /// <summary>LDXR and STXR with the translated code's own monitor (see the IL's): the store a lock cmpxchg.</summary>
    private void Exclusive(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        if (i.Load) _exK = _k;
        else _exitK = _exK;
        Ld(R.Rax, i.Rn, true);
        if (bytes > 1)
        {
            a.TestImm(R.Rax, bytes - 1, false);
            a.J(CC.NE, ExitHere());
        }
        if (i.Load)
        {
            Access(bytes, false);
            Fold();
            a.Load(R.Rcx, new Mem(R.Rdx), bytes);
            a.Store(S(L.ExAddr), R.Rax);
            a.Store(S(L.ExVal), R.Rcx);
            St(i.Rt, R.Rcx);
            return;
        }
        a.Alu(X64.Cmp, R.Rax, S(L.ExAddr));
        a.J(CC.NE, ExitHere());
        Access(bytes, true);
        Fold();
        Ld(R.R11, i.Rt);
        a.Load(R.Rax, S(L.ExVal));
        a.LockCmpxchg(new Mem(R.Rdx), R.R11, bytes);
        a.MovImmKeepFlags(R.Rcx, 0);
        a.Set(CC.NE, R.Rcx);
        St(i.Rs, R.Rcx);
        a.StoreImm(S(L.ExAddr), -1);
        _exitK = _exK = -1;
    }

    /// <summary>
    /// CAS and the LSE atomics: a lock cmpxchg (a loop for the read-modify-write ones), so they stay
    /// atomic against other host threads that share the memory. A misaligned address goes to kwemu.
    /// </summary>
    private void Atomic(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        Ld(R.Rax, i.Rn, true);
        if (bytes > 1)
        {
            a.TestImm(R.Rax, bytes - 1, false);
            a.J(CC.NE, ExitHere());
        }
        Access(bytes, true);
        Fold();
        var m = new Mem(R.Rdx);
        if (i.Excl == 3)
        {
            // rax = the compare value (Rs's low bytes, zero-extended); it ends up the old value.
            Ld(R.Rax, i.Rs, false, bytes == 8);
            ZeroExtend(R.Rax, bytes);
            a.LockCmpxchg(m, In(R.R11, i.Rt), bytes);
            ZeroExtend(R.Rax, bytes);
            St(i.Rs, R.Rax);
            return;
        }
        // rax = the old value, rcx = the new one; again until no other thread changed it between.
        a.Load(R.Rax, m, bytes);
        var src = In(R.R11, i.Rs);
        bool signed = i.Mode2 is 4 or 5;
        if (bytes < 4 && i.Mode2 is >= 4 and <= 7)
        {
            // Compared as 32 bits: the operand's low bytes extended (and, in the loop, the old value's).
            if (bytes == 1) { if (signed) a.Movsx8(R.R11, src, false); else a.Movzx8(R.R11, src); }
            else if (signed) a.Movsx16(R.R11, src, false);
            else a.Movzx16(R.R11, src);
            src = R.R11;
        }
        int again = a.NewLabel();
        a.Bind(again);
        switch (i.Mode2)
        {
            case 0:
                a.Mov(R.Rcx, src);
                a.Alu(X64.Add, R.Rcx, R.Rax);
                break;
            case 1:
                a.Mov(R.Rcx, src);
                a.Not(R.Rcx);
                a.Alu(X64.And, R.Rcx, R.Rax);
                break;
            case 2:
                a.Mov(R.Rcx, src);
                a.Alu(X64.Xor, R.Rcx, R.Rax);
                break;
            case 3:
                a.Mov(R.Rcx, src);
                a.Alu(X64.Or, R.Rcx, R.Rax);
                break;
            case >= 4 and <= 7:
                // LDSMAX, LDSMIN, LDUMAX, LDUMIN: the operand where it is the greater (the less).
                if (signed && bytes == 1) a.Movsx8(R.Rcx, R.Rax, false);
                else if (signed && bytes == 2) a.Movsx16(R.Rcx, R.Rax, false);
                else if (bytes == 1) a.Movzx8(R.Rcx, R.Rax);
                else if (bytes == 2) a.Movzx16(R.Rcx, R.Rax);
                else a.Mov(R.Rcx, R.Rax);
                a.Alu(X64.Cmp, R.Rcx, src, bytes == 8);
                a.Cmov(i.Mode2 switch { 4 => CC.L, 5 => CC.G, 6 => CC.B, _ => CC.A }, R.Rcx, src);
                break;
            default:
                a.Mov(R.Rcx, src);
                break;
        }
        a.LockCmpxchg(m, R.Rcx, bytes);
        a.J(CC.NE, again);
        ZeroExtend(R.Rax, bytes);
        St(i.Rt, R.Rax);
    }

    /// <summary>
    /// An instruction <see cref="SimdFp"/> runs: the general registers it reads to the state, the
    /// call (kwemu runs it if that refuses), and the one it writes back.
    /// </summary>
    private void Helper(Insn i)
    {
        var a = _a;
        if ((i.HFlags & SimdFp.ReadsFlags) != 0) Materialize();
        for (int r = 0; r < 31; r++)
            if ((i.XRead >> r & 1) != 0 && Mapped(r)) a.Store(XMem(r), _map[r]);
        int exit = ExitHere();
        a.MovImm(R.R11, (ulong)i.Hop << 32 | i.W);
        a.CallTo(_code.HelperStub);
        a.Test(R.Rax, R.Rax, false);
        a.J(CC.NE, exit);
        if (i.XWrite >= 0 && Mapped(i.XWrite)) a.Load(_map[i.XWrite], XMem(i.XWrite));
        if ((i.HFlags & SimdFp.WritesFlags) != 0) _fl = Flags.Mat;
    }

    private void ZeroExtend(R r, int bytes)
    {
        if (bytes == 1) _a.Movzx8(r, r);
        else if (bytes == 2) _a.Movzx16(r, r);
    }
}
