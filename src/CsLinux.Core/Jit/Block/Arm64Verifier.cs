using System.Runtime.CompilerServices;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Checks the machine code <see cref="Arm64Emitter"/> made for a region before it can run, on its
/// own (it decodes the words, not the emitter's intent): code that fails is never added to the
/// arena, and kwemu runs the region instead.
/// </summary>
/// <remarks>
/// <para>
/// A forward dataflow over the words gives each host register a kind: guest data (public), a
/// constant, a value of known width, the budget, the state, a TLB slot, a guest page's host
/// address, a host address in such a page, the V register file, a jump cache entry, a code
/// pointer, or secret (anything else, such as what the host left in a scratch register). The
/// rules it proves:
/// </para>
/// <list type="bullet">
/// <item>Every instruction is one of a known list: data processing, SIMD and floating point
/// without memory access, the loads and stores below, branches inside the code, BR and BLR,
/// MRS/MSR NZCV and CLREX. No ADR, no literal loads, no system instructions, no SVC.</item>
/// <item>x18, x29 and x30 are never named, sp is never used, but in the guest call form
/// (<see cref="HostCall"/>: a BL to a frame push, the pop after it, a RET right after loading the
/// top frame's return); x28 (the state) is never written,
/// x27 (the budget) only by adding to or subtracting from itself.</item>
/// <item>Loads and stores go only to: the state (stores only to the guest registers, TPIDR,
/// the exit reason and the exclusive monitor), a TLB entry (loads), a guest page's host address
/// from the TLB (or the miss stub) plus an offset of at most 12 bits plus a displacement of less
/// than 64 bytes (stores only through a write entry), the V register file, link slots and jump
/// cache entries (code fields only from code pointers).</item>
/// <item>BR only to a code pointer read from a link slot, a jump cache entry or the exit stub
/// (with the next pc in x17 public); BLR only to the miss and helper stubs.</item>
/// <item>Secrets never reach the guest: not a guest register, the flags, a V register, guest
/// memory or the next pc.</item>
/// </list>
/// <para>
/// It does not prove the translation right (the differential tests do that); it bounds what any
/// translation can touch.
/// </para>
/// </remarks>
internal sealed class Arm64Verifier
{
    private enum K : long
    {
        Secret,
        Public,
        /// <summary>A constant: A.</summary>
        Const,
        /// <summary>Public, less than 2^A.</summary>
        Bits,
        Budget,
        State,
        /// <summary>The state plus a TLB set times its size.</summary>
        TlbSlot,
        /// <summary>A guest page's host address from a TLB entry; A 1 if a write entry's.</summary>
        Page,
        /// <summary>A host address in a guest page (or at most 64 bytes past it); A 1 if writable.</summary>
        Host,
        /// <summary>The V register file plus A.</summary>
        VRegs,
        JumpEntry,
        /// <summary>A block's validity cell.</summary>
        Cell,
        CodePtr,
        /// <summary>A stub's address: A its state slot.</summary>
        Stub,
        /// <summary>The state plus <see cref="L.XJump"/>: this CPU's jump cache (a shared arena's code).</summary>
        XJumpBase,
        /// <summary>This CPU's link slot A bytes past <see cref="L.Slots"/> (a shared arena's code).</summary>
        SlotPtr,
    }

    private readonly struct V(K kind, long a = 0) : IEquatable<V>
    {
        public readonly K Kind = kind;
        public readonly long A = a;

        public bool Equals(V o) => Kind == o.Kind && A == o.A;
    }

    private static readonly V Secret = new(K.Secret), Public = new(K.Public);

    // Registers 0-30 (31: the zero register reads as 0), and which V registers hold guest data.
    private const int Regs = 31;
    private const int StateSize = Regs + 1;

    private readonly long _slots, _slotsEnd;
    private long _jump;
    private V[] _states = [];
    private int[] _leader = new int[4096];
    private readonly V[] _r = new V[StateSize];
    private uint _vpub;
    private string? _why;

    /// <param name="slots">The link slots (<see cref="NativeCode.NewSlot"/>): their start and end.</param>
    /// <param name="zeroCell">The word unmade direct links read as their target's cell (NativeCode.ZeroCell; 0: none).</param>
    public Arm64Verifier(long slots, long slotsEnd, long zeroCell = 0)
    {
        _slots = slots;
        _slotsEnd = slotsEnd;
        _zeroCell = zeroCell;
    }

    /// <summary>A direct link's cell as the code is checked (NativeCode.Link writes only a cell over it).</summary>
    private readonly long _zeroCell;

    private long JumpEnd => _jump + (32L << L.JumpBits);

    /// <summary>Null if the code keeps the rules, else why not (with the word's index); jump the jump cache.</summary>
    public string? Verify(ReadOnlySpan<uint> code, long jump)
    {
        _jump = jump;
        int n = code.Length;
        if (n == 0) return "empty";
        if (_leader.Length < n) _leader = new int[Math.Max(n, 2 * _leader.Length)];
        // Leaders (the first word, branch targets, the words after branches), numbered in order.
        var leader = _leader.AsSpan(0, n);
        leader.Clear();
        leader[0] = 1;
        if (_flow.Length < n) _flow = new int[Math.Max(n, 2 * _flow.Length)];
        // Per word: -1 on to the next, -2 no further (BR), else 2 * target + 1 if it also falls through.
        var flow = _flow.AsSpan(0, n);
        for (int k = 0; k < n; k++)
        {
            uint w = code[k];
            // The guest call form's words, only where the form has them.
            if (w == HostCall.Push && (k == 0 || !NoFall(code[k - 1]))) return $"{k}: frame push not at a call's target";
            if (w == HostCall.Pop && (k == 0 || !IsBl(code[k - 1]))) return $"{k}: frame pop not after a call";
            if (w == HostCall.Ret && (k == 0 || code[k - 1] != HostCall.LoadReturn)) return $"{k}: ret not after its return's load";
            if (w == HostCall.LoadReturn && (k + 1 >= n || code[k + 1] != HostCall.Ret)) return $"{k}: return load not before a ret";
            if (Target(w, k, out int t, out bool falls))
            {
                if (t < 0 || t >= n) return $"{k}: branch out of the code";
                if (IsBl(w) ? code[t] != HostCall.Push || k + 1 >= n || code[k + 1] != HostCall.Pop
                    : code[t] == HostCall.Push || code[t] == HostCall.Pop || code[t] == HostCall.Ret)
                    return $"{k}: branch breaks the call form";
                leader[t] = 1;
                if (k + 1 < n) leader[k + 1] = 1;
                flow[k] = 2 * t + (falls ? 1 : 0);
            }
            else if (Ends(w))
            {
                if (k + 1 < n) leader[k + 1] = 1;
                flow[k] = -2;
            }
            else
            {
                flow[k] = -1;
            }
        }
        int count = 0;
        for (int k = 0; k < n; k++) leader[k] = leader[k] != 0 ? count++ : -1;
        if (_index.Length < count)
        {
            int m = Math.Max(count, 2 * _index.Length);
            (_index, _reach, _vpubs, _states) = (new int[m], new bool[m], new uint[m], new V[m * Tracked.Length]);
        }
        for (int k = 0; k < n; k++)
            if (leader[k] >= 0) _index[leader[k]] = k;
        _reach.AsSpan(0, count).Clear();
        if (_queued.Length < (count + 63) >> 6) _queued = new ulong[Math.Max((count + 63) >> 6, 2 * _queued.Length)];
        _queued.AsSpan(0, (count + 63) >> 6).Clear();
        // The entry: guest registers in their host registers (always guest data: Write keeps
        // secrets out), the budget and the state (only ever themselves); the scratch registers anything.
        _r.AsSpan().Fill(Public);
        _r[Arm64Emitter.Budget] = new V(K.Budget);
        _r[Arm64Emitter.S] = new V(K.State);
        for (int r = 0; r < Regs; r++)
            if (Forbidden(r)) _r[r] = Secret;
        foreach (int r in Tracked) _r[r] = Secret;
        _vpub = 0;
        Merge(0);
        for (int next = 0; ;)
        {
            next = NextQueued(_queued, next, count);
            if (next == count) break;
            int b = next;
            _queued[b >> 6] &= ~(1UL << b);
            var st = _states.AsSpan(b * Tracked.Length, Tracked.Length);
            for (int j = 0; j < Tracked.Length; j++) _r[Tracked[j]] = st[j];
            _vpub = _vpubs[b];
            _next = next;
            for (int k = _index[b]; ; k++)
            {
                if (k >= n) return $"{n}: runs off the end";
                if (k != _index[b] && leader[k] >= 0)
                {
                    Merge(leader[k]);
                    break;
                }
                uint w = code[k];
                if (!Step(w)) return $"{k}: {_why} ({w:x8})";
                int f = flow[k];
                if (f == -1) continue;
                if (f == -2) break;
                if (IsBl(w))
                {
                    // What follows the call runs once a return comes to it, from code anywhere: as
                    // at an entry.
                    Span<V> saved = stackalloc V[Tracked.Length];
                    for (int j = 0; j < Tracked.Length; j++) saved[j] = _r[Tracked[j]];
                    uint vpub = _vpub;
                    foreach (int r in Tracked) _r[r] = Secret;
                    _vpub = 0;
                    Merge(leader[k + 1]);
                    for (int j = 0; j < Tracked.Length; j++) _r[Tracked[j]] = saved[j];
                    _vpub = vpub;
                }
                Merge(leader[f >> 1]);
                if ((f & 1) == 0) break;
            }
            next = _next;
        }
        return null;
    }

    /// <summary>The registers whose kinds change (the scratch ones); the others' never do.</summary>
    private static readonly int[] Tracked = [9, 10, 11, 16, 17];

    private int[] _index = [], _flow = [];
    private bool[] _reach = [];
    /// <summary>Leaders queued for another pass: a bit each.</summary>
    private ulong[] _queued = [];

    /// <summary>The first queued leader at or after from, or count if none.</summary>
    private static int NextQueued(ulong[] queued, int from, int count)
    {
        int w = from >> 6, words = (count + 63) >> 6;
        if (w >= words) return count;
        ulong m = queued[w] & (~0UL << (from & 63));
        while (m == 0)
        {
            if (++w == words) return count;
            m = queued[w];
        }
        return Math.Min((w << 6) + System.Numerics.BitOperations.TrailingZeroCount(m), count);
    }
    private uint[] _vpubs = [];
    private int _next;

    /// <summary>Joins the current state into leader b's; queues b if it changed.</summary>
    private void Merge(int b)
    {
        var s = _states.AsSpan(b * Tracked.Length, Tracked.Length);
        bool changed = false;
        if (!_reach[b])
        {
            _reach[b] = true;
            for (int j = 0; j < Tracked.Length; j++) s[j] = _r[Tracked[j]];
            _vpubs[b] = _vpub;
            changed = true;
        }
        else
        {
            for (int j = 0; j < Tracked.Length; j++)
            {
                var o = s[j];
                var c = _r[Tracked[j]];
                if (o.Equals(c)) continue;
                var x = Join(o, c);
                if (!x.Equals(o))
                {
                    s[j] = x;
                    changed = true;
                }
            }
            uint v = _vpubs[b] & _vpub;
            if (v != _vpubs[b])
            {
                _vpubs[b] = v;
                changed = true;
            }
        }
        if (changed)
        {
            _queued[b >> 6] |= 1UL << b;
            if (b < _next) _next = b;
        }
    }

    private static int BitLength(ulong v) => 64 - System.Numerics.BitOperations.LeadingZeroCount(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSecret(V v) => v.Kind switch
    {
        K.Public or K.Bits or K.Budget => false,
        K.Const => InSlots(v.A) || InJump(v.A) || _zeroCell != 0 && v.A == _zeroCell,
        _ => true,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool InSlots(long a) => a >= _slots && a < _slotsEnd;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool InJump(long a) => a >= _jump && a < JumpEnd;

    private V Join(V a, V b)
    {
        if (a.Equals(b)) return a;
        if (IsSecret(a) || IsSecret(b)) return Secret;
        int bits = 64;
        if (a.Kind is K.Bits or K.Const && b.Kind is K.Bits or K.Const)
            bits = Math.Max(a.Kind == K.Bits ? (int)a.A : BitLength((ulong)a.A), b.Kind == K.Bits ? (int)b.A : BitLength((ulong)b.A));
        return bits < 64 ? new V(K.Bits, bits) : Public;
    }

    /// <summary>The target of a branch to a label (B, B.cond, CBZ, CBNZ, TBZ, TBNZ), and whether it falls through.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Target(uint w, int k, out int t, out bool falls)
    {
        falls = true;
        if ((w & 0x7c000000) == 0x14000000)
        {
            // B, and BL (the call form's: the return comes back as at an entry).
            falls = false;
            t = k + (int)A64.Sext(w & 0x3ffffff, 26);
            return true;
        }
        if ((w & 0xff000010) == 0x54000000 || (w & 0x7e000000) == 0x34000000)
        {
            t = k + (int)A64.Sext(w >> 5 & 0x7ffff, 19);
            return true;
        }
        if ((w & 0x7e000000) == 0x36000000)
        {
            t = k + (int)A64.Sext(w >> 5 & 0x3fff, 14);
            return true;
        }
        t = 0;
        return false;
    }

    /// <summary>BR, B and the call form's RET: no fall through.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Ends(uint w) => (w & 0xfffffc1f) == 0xd61f0000 || (w & 0xfc000000) == 0x14000000 || w == HostCall.Ret;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBl(uint w) => (w & 0xfc000000) == 0x94000000;

    /// <summary>Control never runs on past w to the next word.</summary>
    private static bool NoFall(uint w) => Ends(w) || IsBl(w);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Fail(string why)
    {
        _why = why;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool FailReg(string why, int r) => Fail(why + "x" + r);

    // ---- registers -----------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Forbidden(int r) => r is 18 or 29 or 30;

    /// <summary>The value of register field r (31: zero, or sp where sp, which is refused).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Read(int r, bool sp, out V v)
    {
        v = default;
        if (r == 31)
        {
            if (sp) return Fail("sp");
            v = new V(K.Const, 0);
            return true;
        }
        if (Forbidden(r)) return FailReg("", r);
        v = _r[r];
        return true;
    }

    /// <summary>Register field r = v (31: discarded, or sp, which is refused).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Write(int r, bool sp, V v)
    {
        if (r == 31) return !sp || Fail("writes sp");
        if (Forbidden(r)) return FailReg("", r);
        if (r == Arm64Emitter.S) return Fail("writes the state register");
        if (r == Arm64Emitter.Budget && v.Kind != K.Budget) return Fail("writes the budget register");
        if (Guest(r))
        {
            if (IsSecret(v)) return FailReg("secret into guest register ", r);
            v = Public;
        }
        _r[r] = v;
        return true;
    }

    /// <summary>The host registers that hold guest ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Guest(int r) => r is <= 8 or (>= 12 and <= 15) or (>= 19 and <= 26);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private V Generic(V a, V b) => IsSecret(a) || IsSecret(b) ? Secret : Public;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Flags(V a, V b) => !IsSecret(a) && !IsSecret(b) || Fail("flags from a secret");

    // ---- instructions --------------------------------------------------------------

    private bool Step(uint w)
    {
        if (StepCallForm(w, out bool ok)) return ok;
        if ((w & 0x1c000000) == 0x14000000) return BranchSys(w);
        if ((w & 0x0a000000) == 0x08000000) return LoadStore(w);
        if ((w & 0x1c000000) == 0x10000000) return DpImm(w);
        if ((w & 0x0e000000) == 0x0a000000) return DpReg(w);
        if ((w & 0x0e000000) == 0x0e000000) return SimdFp(w);
        return Fail("unknown instruction class");
    }

    /// <summary>
    /// The guest call form (<see cref="HostCall"/>), the only words that name sp or x30. The host
    /// stack holds only frames {return pc, host return} pushed by a BL's target, whose return is
    /// the word after the BL (checked as an entry), above the entry's bottom frame: so a RET (only
    /// right after the top frame's return is loaded) lands on checked code or the exit.
    /// </summary>
    private bool StepCallForm(uint w, out bool ok)
    {
        ok = true;
        if (w == HostCall.LoadLimit || w == HostCall.Room) _r[10] = Secret;
        else if (w == HostCall.ReadSp) _r[11] = Secret;
        else if (w == HostCall.LoadPc) _r[9] = Public;
        else if (w == HostCall.Push || w == HostCall.Pop || w == HostCall.LoadReturn) { }
        else if (w == HostCall.Ret) ok = !IsSecret(_r[17]) || Fail("return with a secret pc");
        else if (IsBl(w)) ok = _r[9].Kind == K.Const && !IsSecret(_r[9]) || Fail("call without a constant return pc");
        else return false;
        return true;
    }

    private bool BranchSys(uint w)
    {
        int rt = (int)(w & 31);
        if ((w & 0xfc000000) == 0x14000000 || (w & 0xff000010) == 0x54000000) return true;
        if ((w & 0x7e000000) == 0x34000000 || (w & 0x7e000000) == 0x36000000) return Read(rt, false, out _);
        if ((w & 0xfffffc1f) == 0xd61f0000)
        {
            if (!Read((int)(w >> 5 & 31), false, out var t)) return false;
            if (t.Kind == K.CodePtr) return true;
            if (t.Kind == K.Stub && t.A is L.A64Exit or L.A64Stale) return !IsSecret(_r[17]) || Fail("exit with a secret pc");
            return Fail("br to something not code");
        }
        if ((w & 0xfffffc1f) == 0xd63f0000)
        {
            if (!Read((int)(w >> 5 & 31), false, out var t)) return false;
            if (t.Kind != K.Stub || t.A is L.A64Exit or L.A64Stale) return Fail("blr to something not a stub");
            // The stubs keep the guest's registers (and x17, NZCV); they may leave anything in x9-x11
            // and the V registers; x16 is the result.
            _r[9] = _r[10] = _r[11] = Secret;
            // The miss stubs: the page's host address (0: to kwemu) and the offset in it.
            if (t.A == L.A64Helper) _r[16] = Public;
            else (_r[16], _r[10]) = (new V(K.Page, t.A == L.A64MissW ? 1 : 0), new V(K.Bits, 12));
            _vpub = 0;
            return true;
        }
        if ((w & 0xffffffe0) == 0xd53b4200) return Write(rt, false, Public); // MRS NZCV
        if ((w & 0xffffffe0) == 0xd51b4200) return Read(rt, false, out var f) && Flags(f, Public); // MSR NZCV
        if ((w & 0xfffff0ff) == 0xd503305f) return true; // CLREX
        if ((w & 0xfffffcff) == 0xd50338bf && (w & 0x300) != 0) return true; // DMB ISH, ISHLD, ISHST
        if (w == Arm64Emitter.GuardNop) return true; // NOP: the entry a guard turns into a b
        return Fail("branch or system instruction not allowed");
    }

    private bool DpImm(uint w)
    {
        bool sf = (w >> 31) == 1;
        int rd = (int)(w & 31), rn = (int)(w >> 5 & 31);
        uint opc = w >> 29 & 3;
        switch (w >> 23 & 7)
        {
            case 2: // ADD/SUB immediate
            {
                bool s = (opc & 1) != 0, sub = (opc & 2) != 0;
                long imm = (long)(w >> 10 & 0xfff) << ((w >> 22 & 1) != 0 ? 12 : 0);
                if ((w >> 22 & 3) > 1) return Fail("add/sub shift");
                if (!Read(rn, true, out var a)) return false;
                if (s && !Flags(a, Public)) return false;
                if (sub) imm = -imm;
                V r;
                if (rd == Arm64Emitter.Budget && rn == Arm64Emitter.Budget && sf && !s) r = a;
                else if (a.Kind == K.VRegs && sf && !s) r = new V(K.VRegs, a.A + imm);
                else if (a.Kind == K.Const) r = new V(K.Const, sf ? a.A + imm : (long)(uint)(a.A + imm));
                else r = Generic(a, Public);
                return Write(rd, !s, r);
            }
            case 4: // logical immediate
            {
                if (!sf && (w >> 22 & 1) != 0) return Fail("logical immediate N");
                if (!Read(rn, false, out var a)) return false;
                if (opc == 3 && !Flags(a, Public)) return false;
                return Write(rd, opc != 3, Generic(a, Public));
            }
            case 5: // MOVN, MOVZ, MOVK
            {
                int hw = (int)(w >> 21 & 3);
                if (!sf && hw > 1 || opc == 1) return Fail("move wide");
                ulong imm = (ulong)(w >> 5 & 0xffff) << (16 * hw);
                V r;
                if (opc == 3)
                {
                    if (!Read(rd, false, out var old)) return false;
                    r = old.Kind == K.Const
                        ? new V(K.Const, (long)((ulong)old.A & ~(0xffffUL << (16 * hw)) | imm))
                        : Generic(old, Public);
                }
                else
                {
                    ulong v = opc == 0 ? ~imm : imm;
                    r = new V(K.Const, sf ? (long)v : (long)(uint)v);
                }
                if (r.Kind == K.Const && !sf) r = new V(K.Const, (long)(uint)r.A);
                return Write(rd, false, r);
            }
            case 6: // SBFM, BFM, UBFM
            {
                if (opc == 3 || sf != ((w >> 22 & 1) == 1)) return Fail("bitfield");
                if (!Read(rn, false, out var a)) return false;
                V r = Generic(a, Public);
                if (opc == 1)
                {
                    if (!Read(rd, false, out var old)) return false;
                    r = Generic(old, a);
                }
                else if (opc == 2 && sf && !IsSecret(a))
                {
                    int immr = (int)(w >> 16 & 63), imms = (int)(w >> 10 & 63);
                    if (a.Kind == K.Const && imms == 63) r = new V(K.Const, (long)((ulong)a.A >> immr));
                    else if (imms >= immr) r = new V(K.Bits, imms - immr + 1); // UBFX and LSR
                }
                return Write(rd, false, r);
            }
            case 7: // EXTR
            {
                if (!Read(rn, false, out var a) || !Read((int)(w >> 16 & 31), false, out var b)) return false;
                return Write(rd, false, Generic(a, b));
            }
            default:
                return Fail("ADR or tagged add");
        }
    }

    private bool DpReg(uint w)
    {
        bool sf = (w >> 31) == 1;
        int rd = (int)(w & 31), rn = (int)(w >> 5 & 31), rm = (int)(w >> 16 & 31);
        bool s = (w >> 29 & 1) != 0;
        if ((w >> 28 & 1) == 0)
        {
            if ((w >> 24 & 1) == 0)
            {
                // Logical, shifted register.
                if (!sf && (w >> 15 & 1) != 0) return Fail("shift amount");
                if (!Read(rn, false, out var a) || !Read(rm, false, out var b)) return false;
                bool flags = (w >> 29 & 3) == 3;
                if (flags && !Flags(a, b)) return false;
                // MOV: ORR rd, xzr, rm (64 bits) keeps the kind.
                if ((w & 0xffe0ffe0) == 0xaa0003e0) return Write(rd, false, b);
                return Write(rd, false, Generic(a, b));
            }
            if ((w >> 21 & 1) == 0)
            {
                // Add/sub, shifted register.
                if ((w >> 22 & 3) == 3 || !sf && (w >> 15 & 1) != 0) return Fail("shift");
                if (!Read(rn, false, out var a) || !Read(rm, false, out var b)) return false;
                if (s && !Flags(a, b)) return false;
                bool sub = (w >> 30 & 1) != 0;
                int shift = (int)(w >> 10 & 63), type = (int)(w >> 22 & 3);
                V r = Generic(a, b);
                if (!sub && sf && !s && type == 0)
                {
                    if (a.Kind == K.State && b.Kind == K.Bits && b.A <= L.TlbBits && shift == 5) r = new V(K.TlbSlot);
                    else if ((a.Kind == K.Const && a.A == _jump || a.Kind == K.XJumpBase) && b.Kind == K.Bits && b.A <= L.JumpBits && shift == 5) r = new V(K.JumpEntry);
                    else if (a.Kind == K.State && b.Kind == K.Const && shift == 0) r = Tables(b.A);
                    else if (a.Kind == K.Page && b.Kind == K.Bits && b.A <= 12 && shift == 0) r = new V(K.Host, a.A);
                    else if (a.Kind == K.Const && b.Kind == K.Const) r = new V(K.Const, a.A + (b.A << shift));
                }
                if (rd == Arm64Emitter.Budget && rn == Arm64Emitter.Budget && sf && !s && !IsSecret(b)) r = a;
                return Write(rd, false, r);
            }
            {
                // Add/sub, extended register.
                if ((w >> 22 & 3) != 0 || (w >> 10 & 7) > 4) return Fail("extend");
                if (!Read(rn, true, out var a) || !Read(rm, false, out var b)) return false;
                if (s && !Flags(a, b)) return false;
                return Write(rd, !s, Generic(a, b));
            }
        }
        switch (w >> 21 & 15)
        {
            case 0: // ADC, SBC
            {
                if ((w >> 10 & 63) != 0) return Fail("rmif/setf");
                if (!Read(rn, false, out var a) || !Read(rm, false, out var b)) return false;
                if (s && !Flags(a, b)) return false;
                return Write(rd, false, Generic(a, b));
            }
            case 2: // CCMN, CCMP
            {
                if ((w >> 10 & 1) != 0 || (w >> 4 & 1) != 0 || !s) return Fail("conditional compare");
                if (!Read(rn, false, out var a)) return false;
                var b = Public;
                if ((w >> 11 & 1) == 0 && !Read(rm, false, out b)) return false;
                return Flags(a, b);
            }
            case 4: // CSEL, CSINC, CSINV, CSNEG
            {
                if (s || (w >> 11 & 1) != 0) return Fail("conditional select");
                if (!Read(rn, false, out var a) || !Read(rm, false, out var b)) return false;
                return Write(rd, false, Generic(a, b));
            }
            case 6:
            {
                if (s) return Fail("data processing");
                uint op = w >> 10 & 63;
                if ((w >> 30 & 1) == 1)
                {
                    // One source: RBIT, REV16, REV32, REV, CLZ, CLS (no pointer authentication).
                    if (rm != 0 || op > 5) return Fail("data processing (1 source)");
                    if (!Read(rn, false, out var a1)) return false;
                    return Write(rd, false, Generic(a1, Public));
                }
                // Two sources: UDIV, SDIV, the shifts, CRC32.
                if (op is not (2 or 3 or (>= 8 and <= 11) or (>= 16 and <= 23))) return Fail("data processing (2 sources)");
                if (!Read(rn, false, out var a) || !Read(rm, false, out var b)) return false;
                return Write(rd, false, Generic(a, b));
            }
            default:
                if ((w >> 24 & 1) == 0) return Fail("data processing");
                {
                    // MADD, MSUB, SMADDL, SMSUBL, SMULH, UMADDL, UMSUBL, UMULH.
                    uint op31 = w >> 21 & 7;
                    if (s || (w >> 29 & 3) != 0 || op31 is 3 or 4 or 7) return Fail("data processing (3 sources)");
                    if (!Read(rn, false, out var a) || !Read(rm, false, out var b) || !Read((int)(w >> 10 & 31), false, out var c)) return false;
                    var r = Generic(Generic(a, b), c);
                    return Write(rd, false, r);
                }
        }
    }

    private bool SimdFp(uint w)
    {
        var i = A64.Decode(w);
        if (i.Op != Op.Simd || i.Sop == SimdOp.None || i.Sop == SimdOp.Helper && (!Arm64Emitter.NativeSimd || i.Hop == Hop.Crc || Arm64Emitter.HelperAlways(i)))
            return Fail("SIMD instruction not run natively");
        uint reads = Arm64Emitter.SimdShape(i, out bool rnX, out bool rdX, out bool flagsOnly, out _);
        if ((reads & ~_vpub) != 0) return Fail("reads a V register without guest data");
        V x = Public;
        if (rnX && !Read((int)(w >> 5 & 31), false, out x)) return false;
        if (IsSecret(x)) return Fail("secret into a V register");
        if (flagsOnly) return true;
        if (rdX) return Write((int)(w & 31), false, Public);
        _vpub |= 1u << (int)(w & 31);
        return true;
    }

    // ---- memory --------------------------------------------------------------------

    private bool LoadStore(uint w)
    {
        int rt = (int)(w & 31), rn = (int)(w >> 5 & 31);
        if ((w & 0x3b000000) == 0x39000000)
        {
            // Unsigned offset.
            int size = (int)(w >> 30);
            bool simd = (w >> 26 & 1) != 0;
            uint opc = w >> 22 & 3;
            int bytes;
            bool load;
            if (simd)
            {
                if (opc >= 2 && size != 0) return Fail("SIMD load/store size");
                bytes = opc >= 2 ? 16 : 1 << size;
                load = (opc & 1) != 0;
            }
            else
            {
                if (size == 3 && opc >= 2 || size == 2 && opc == 3) return Fail("prefetch or bad load");
                bytes = 1 << size;
                load = opc != 0;
            }
            long off = (long)(w >> 10 & 0xfff) * bytes;
            if (!Read(rn, true, out var b)) return false;
            if (load)
            {
                if (!Load(b, off, bytes, out var v)) return false;
                if (simd)
                {
                    if (IsSecret(v)) return Fail("secret into a V register");
                    _vpub |= 1u << rt;
                    return true;
                }
                return Write(rt, false, v);
            }
            V value;
            if (simd)
            {
                value = (_vpub >> rt & 1) != 0 ? Public : Secret;
            }
            else if (!Read(rt, false, out value))
            {
                return false;
            }
            return Store(b, off, bytes, value);
        }
        if ((w & 0x3b20fc00) == 0x38206800)
        {
            // Register offset, LSL 0: only a guest page's host address plus the offset in it.
            int size = (int)(w >> 30), rm = (int)(w >> 16 & 31);
            bool simd = (w >> 26 & 1) != 0;
            uint opc = w >> 22 & 3;
            int bytes;
            bool load;
            if (simd)
            {
                if (opc >= 2 && size != 0) return Fail("SIMD load/store size");
                bytes = opc >= 2 ? 16 : 1 << size;
                load = (opc & 1) != 0;
            }
            else
            {
                if (size == 3 && opc >= 2 || size == 2 && opc == 3) return Fail("prefetch or bad load");
                bytes = 1 << size;
                load = opc != 0;
            }
            if (!Read(rn, true, out var p) || !Read(rm, false, out var o)) return false;
            if (p.Kind != K.Page || o.Kind != K.Bits || o.A > 12) return Fail("register offset not a page plus an offset");
            var b = new V(K.Host, p.A);
            if (load)
            {
                if (!Load(b, 0, bytes, out var v)) return false;
                if (simd)
                {
                    if (IsSecret(v)) return Fail("secret into a V register");
                    _vpub |= 1u << rt;
                    return true;
                }
                return Write(rt, false, v);
            }
            V value;
            if (simd) value = (_vpub >> rt & 1) != 0 ? Public : Secret;
            else if (!Read(rt, false, out value)) return false;
            return Store(b, 0, bytes, value);
        }
        if ((w & 0xffc00000) == 0xa9000000 || (w & 0xffc00000) == 0xa9400000)
        {
            // STP, LDP (64 bits, signed offset).
            int rt2 = (int)(w >> 10 & 31);
            long off = A64.Sext(w >> 15 & 0x7f, 7) * 8;
            if (!Read(rn, true, out var b)) return false;
            if ((w >> 22 & 1) != 0)
            {
                if (rt == rt2) return Fail("ldp to one register");
                return Load(b, off, 16, out var v) && Write(rt, false, v) && Write(rt2, false, v);
            }
            if (!Read(rt, false, out var v1) || !Read(rt2, false, out var v2)) return false;
            return Store(b, off, 16, Generic(v1, v2));
        }
        if ((w & 0x3ffffc00) == 0x085ffc00)
        {
            // LDAXR.
            if (!Read(rn, true, out var b)) return false;
            if (b.Kind != K.Host) return Fail("exclusive load not from guest memory");
            return Write(rt, false, Public);
        }
        if ((w & 0x3fe0fc00) == 0x0800fc00)
        {
            // STLXR.
            int ws = (int)(w >> 16 & 31);
            if (ws == rt || ws == rn) return Fail("stlxr status register");
            if (!Read(rn, true, out var b) || !Read(rt, false, out var v)) return false;
            if (b.Kind != K.Host || b.A == 0) return Fail("exclusive store not to writable guest memory");
            if (IsSecret(v)) return Fail("secret into guest memory");
            return Write(ws, false, Public);
        }
        return Fail("load/store form not allowed");
    }

    /// <summary>The kind of what a load of bytes at base + off reads, if it may.</summary>
    private bool Load(V b, long off, int bytes, out V v)
    {
        if (!LoadKind(b, off, bytes, out v)) return false;
        // Part of a pointer is a secret too; only whole words keep their kind.
        if (bytes != 8 && v.Kind != K.Public) v = Secret;
        return true;
    }

    private bool LoadKind(V b, long off, int bytes, out V v)
    {
        v = Public;
        switch (b.Kind)
        {
            case K.State:
                if (off < 0 || off + bytes > L.Tlb) return Fail("state load out of range");
                if (off >= L.X && off + bytes <= L.X + 256 || off == L.Reason && bytes == 4) return true;
                if (bytes != 8) v = Secret;
                else v = off switch
                {
                    L.Nzcv or L.Tpidr or L.Budget or L.Reason or L.Epoch or L.ExAddr or L.ExVal or L.Gen or L.LinkGen or L.Counter => Public,
                    L.VRegs => new V(K.VRegs, 0),
                    L.A64Exit or L.A64Miss or L.A64MissW or L.A64Helper or L.A64Stale => new V(K.Stub, off),
                    _ => Secret,
                };
                return true;
            case K.TlbSlot:
                if (bytes != 8) return Fail("TLB load size");
                switch (off - L.Tlb)
                {
                    case 0 or 16: return true;
                    case 8: v = new V(K.Page, 0); return true;
                    case 24: v = new V(K.Page, 1); return true;
                    default: return Fail("TLB load offset");
                }
            case K.Host:
                return off >= 0 && off + bytes <= 64 || Fail("guest memory displacement");
            case K.VRegs:
            {
                long at = b.A + off;
                return at >= -20 && at + bytes <= 512 || Fail("V register file load out of range");
            }
            case K.Cell:
                return off == 0 && bytes == 8 || Fail("cell load");
            case K.Const when _zeroCell != 0 && b.A == _zeroCell:
                return off == 0 && bytes == 8 || Fail("cell load");
            case K.JumpEntry or K.XJumpBase:
                return JumpLoad(off, bytes, out v);
            case K.SlotPtr:
                if (off < 0 || off + bytes > 48 || b.A + off + bytes > L.SlotBytes || bytes != 8) return Fail("link slot load");
                if (off is 0 or 24) v = new V(K.CodePtr);
                else if (off is 8 or 32) v = new V(K.Cell);
                return true;
            case K.Const when InJump(b.A):
                if ((b.A - _jump) % 32 != 0) return Fail("jump cache entry alignment");
                return JumpLoad(off, bytes, out v);
            case K.Const when InSlots(b.A):
                if ((b.A & 15) != 0 || off < 0 || off + bytes > 48 || b.A + off + bytes > _slotsEnd || bytes != 8) return Fail("link slot load");
                if (off is 0 or 24) v = new V(K.CodePtr);
                else if (off is 8 or 32) v = new V(K.Cell);
                return true;
            default:
                return Fail($"load through a {b.Kind} base");
        }
    }

    /// <summary>The state plus o, past it: this CPU's jump cache or a link slot of it (a shared arena's code).</summary>
    private V Tables(long o)
    {
        if (o == L.XJump) return new V(K.XJumpBase);
        if (o > L.XJump && o < L.Slots && (o - L.XJump) % 32 == 0) return new V(K.JumpEntry);
        if (o >= L.Slots && (o - L.Slots) % 16 == 0 && o - L.Slots + 48 <= L.SlotBytes) return new V(K.SlotPtr, o - L.Slots);
        return Secret;
    }

    private bool JumpLoad(long off, int bytes, out V v)
    {
        v = Public;
        if (bytes != 8) return Fail("jump cache load size");
        switch (off)
        {
            case 0: return true;
            case 8: v = new V(K.CodePtr); return true;
            case 16: v = new V(K.Cell); return true;
            default: return Fail("jump cache load offset");
        }
    }

    /// <summary>Whether a store of bytes of value at base + off may be.</summary>
    private bool Store(V b, long off, int bytes, V value)
    {
        switch (b.Kind)
        {
            case K.State:
                if (IsSecret(value)) return Fail("secret into the state");
                if (off >= L.X && off + bytes <= L.X + 256) return true;
                return off is L.Tpidr or L.Reason or L.ExAddr or L.ExVal && bytes <= 8
                    || off == L.LinkSite && bytes == 4 && value.Kind == K.Const
                    || Fail("state store out of range");
            case K.Host:
                if (b.A == 0) return Fail("store through a read entry");
                if (IsSecret(value)) return Fail("secret into guest memory");
                return off >= 0 && off + bytes <= 64 || Fail("guest memory displacement");
            case K.VRegs:
            {
                if (IsSecret(value)) return Fail("secret into a V register");
                long at = b.A + off;
                return at >= 0 && at + bytes <= 512 || Fail("V register file store out of range");
            }
            case K.SlotPtr:
                if (off < 0 || off + bytes > 48 || b.A + off + bytes > L.SlotBytes || bytes != 8) return Fail("link slot store");
                if (off is 0 or 24) return value.Kind == K.CodePtr || Fail("link slot code not a code pointer");
                if (off is 8 or 32) return value.Kind == K.Cell || Fail("link slot cell not a cell");
                return !IsSecret(value) || Fail("secret into a link slot");
            case K.Const when InSlots(b.A):
                if ((b.A & 15) != 0 || off < 0 || off + bytes > 48 || b.A + off + bytes > _slotsEnd || bytes != 8) return Fail("link slot store");
                if (off is 0 or 24) return value.Kind == K.CodePtr || Fail("link slot code not a code pointer");
                if (off is 8 or 32) return value.Kind == K.Cell || Fail("link slot cell not a cell");
                return !IsSecret(value) || Fail("secret into a link slot");
            default:
                return Fail($"store through a {b.Kind} base");
        }
    }
}
