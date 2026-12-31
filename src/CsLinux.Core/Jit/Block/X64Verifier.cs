using System.Runtime.CompilerServices;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Checks the x64 machine code <see cref="NativeEmitter"/> made for a region before it is copied
/// in, as <see cref="Arm64Verifier"/> does for arm64: it decodes the bytes itself and runs a forward
/// dataflow over them; code that fails is never run, and kwemu runs the region instead.
/// </summary>
/// <remarks>
/// <para>The rules (the arm64 ones, in x64 terms):</para>
/// <list type="bullet">
/// <item>Only the instructions the emitter's assembler writes decode (ALU, moves, shifts,
/// multiplies and divides, bit and byte ops, setcc/cmov, lock cmpxchg, a few SSE2 moves and
/// compares, BMI2's rorx between registers, jumps): no rip-relative access (a LEA of the code's start excepted), no push, pop,
/// ret, call or jump through a register, no system instructions, nothing undecoded; but for
/// the host stack's two forms (<see cref="Idiom"/>), a guest call's and a return's.</item>
/// <item>Jumps to labels land on instruction starts in the code; jumps and calls to absolute
/// addresses go only to the runtime's stubs (exit, stale, miss, helper, flags), the exit with the
/// next pc in rax not a secret, the miss stub with the address in rax and the tag in rdx not
/// secrets (it finds the TLB set from rax itself); an indirect jump only through a link slot's or
/// a jump cache entry's code field.</item>
/// <item>rsp is never named outside those forms; r15 (the state) is never written.</item>
/// <item>Memory is reached only through the state (stores to the guest registers, the budget, the flags'
/// operands, TPIDR, NZCV, the exit reason, the exclusive monitor, the trace counters and the
/// base registers' page lines), a TLB entry (r15 plus a TLB set index), a guest page's host
/// address from the TLB, a page line or the miss stub plus an offset of at most 12 bits (added, or
/// as the index of the access) plus a
/// displacement under 64 bytes (stores only through a write entry), the V register file, and link
/// slots and jump cache entries (code fields only from code pointers, cell fields from cells).</item>
/// <item>No secret (a host address, the host's flags after comparing one, what the host left in a
/// scratch or XMM register) reaches a guest register, guest memory, the state's guest-visible
/// fields or the next pc.</item>
/// </list>
/// <para>It does not prove the translation right, nor that a divide's operands were checked (the
/// emitter tests for zero and overflow before it divides).</para>
/// </remarks>
internal sealed class X64Verifier
{
    private enum K : long
    {
        Secret,
        Public,
        Const,
        /// <summary>Public, less than 2^A.</summary>
        Bits,
        /// <summary>Public, x &lt;&lt; 5 with x less than 2^A (a TLB set or jump cache index).</summary>
        Index,
        State,
        /// <summary>A guest page's host address (or one at most a page from it); A 1 if writable.</summary>
        Page,
        /// <summary>A host address in a guest page; A 1 if writable.</summary>
        Host,
        VRegs,
        JumpEntry,
        Cell,
        CodePtr,
        /// <summary>A secret whose low byte is public (after setcc into it).</summary>
        LowByte,
        /// <summary>A link slot in this CPU's slots: A its byte offset in them.</summary>
        SlotPtr,
    }

    private readonly struct V(K kind, long a = 0)
    {
        public readonly K Kind = kind;
        public readonly long A = a;

        public bool Equals(V o) => Kind == o.Kind && A == o.A;
    }

    private static readonly V Secret = new(K.Secret), Public = new(K.Public);

    private const int Rax = 0, Rcx = 1, Rdx = 2, Rsp = 4, R11 = 11, R15 = 15;

    /// <summary>The registers whose kinds change (the scratch ones); the guest's are always guest data.</summary>
    private static readonly int[] Tracked = [Rax, Rcx, Rdx, R11];

    private static readonly bool[] s_guest = MakeGuest();

    private static bool[] MakeGuest()
    {
        var g = new bool[16];
        foreach (var r in NativeCode.Map)
            if (r != R.Rsp) g[(int)r] = true;
        return g;
    }

    private readonly long _slots, _slotsEnd;
    private long _jump, _exit, _stale, _flagsStub, _helper, _missR, _missW, _lookups;

    // The current state: the registers, which XMM registers hold guest data, and whether the host
    // flags were set from guest data only.
    private readonly V[] _r = new V[16];
    private uint _xpub;
    private bool _fpub;
    private string? _why;

    // Per leader: the tracked registers, XMM and flags.
    private V[] _states = [];
    private uint[] _xpubs = [];
    private bool[] _fpubs = [], _reach = [];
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
    private int[] _start = [], _leaderOf = [], _leaderIndex = [];
    private D[] _insns = new D[256];
    private int _next;

    /// <summary>The runtime's stubs code may jump or call to.</summary>
    public readonly record struct Stubs(long Exit, long Stale, long Flags, long Helper, long MissRead, long MissWrite, long Lookups = 0);

    public X64Verifier(long slots, long slotsEnd, long zeroCell = 0)
    {
        _slots = slots;
        _slotsEnd = slotsEnd;
        _zeroCell = zeroCell;
    }

    /// <summary>The zero word unlinked direct links read as their target's cell (<see cref="NativeCode.Link"/>).</summary>
    private readonly long _zeroCell;

    /// <summary>
    /// Null if the code keeps the rules, else why not (with the byte offset). abs: the jumps and
    /// calls to absolute addresses, {offset of the rel32, target}. fails: the exits of the calls to
    /// look-up stubs that do not return without a page, {offset of the rel32, offset of the exit}, in order:
    /// each such call has one, checked as a jump from the call, and nothing else has.
    /// </summary>
    public string? Verify(ReadOnlySpan<byte> code, ReadOnlySpan<(int At, long Target)> abs, in Stubs stubs, long jump, ReadOnlySpan<(int At, int Exit)> fails = default)
    {
        (_jump, _exit, _stale, _flagsStub, _helper, _missR, _missW, _lookups) = (jump, stubs.Exit, stubs.Stale, stubs.Flags, stubs.Helper, stubs.MissRead, stubs.MissWrite, stubs.Lookups);
        int n = code.Length;
        if (n == 0) return "empty";
        // Decode once: the instruction starts, and the leaders.
        if (_leaderOf.Length < n + 1) _leaderOf = new int[Math.Max(n + 1, 2 * _leaderOf.Length)];
        var isStart = _leaderOf.AsSpan(0, n + 1);
        isStart.Clear();
        int ni = 0, absAt = 0, matched = 0, jumps = 0, failAt = 0;
        for (int at = 0; at < n;)
        {
            if (ni == _insns.Length) Array.Resize(ref _insns, Math.Max(256, 2 * ni));
            ref var d = ref _insns[ni];
            if (!Decode(code, at, abs, ref absAt, ref d)) return $"{at}: undecoded ({Hex(code, at)})";
            d.Fail = -1;
            if (d.Op == 0xe8 && LookupForm(d.Abs, out _, out _, out bool exits) && exits)
            {
                if (failAt == fails.Length || fails[failAt].At != at + d.Len - 4) return $"{at}: look-up call without its exit";
                d.Fail = fails[failAt++].Exit;
                if (d.Fail < 0) return $"{at}: look-up call without its exit";
                jumps++;
            }
            isStart[at] = 1;
            ni++;
            at += d.Len;
            if (at > n) return $"{d.At}: runs off the end";
            if (d.Target >= 0) jumps++;
            else if (d.Op is 0xe8 or 0xe9 or (>= 0x180 and <= 0x18f)) matched++;
        }
        var insns = _insns.AsSpan(0, ni);
        // Every absolute fix-up is a jump's or call's rel32 (none patches other bytes on the copy).
        if (matched != abs.Length) return "absolute fix-up not on a jump";
        if (failAt != fails.Length) return "exit of no look-up call";
        // Jump targets: instruction starts, made leaders (2).
        if (jumps > 0)
            foreach (ref readonly var d in insns)
            {
                int to = d.Target >= 0 ? d.Target : d.Fail;
                if (to < 0) continue;
                if (to >= n || isStart[to] == 0) return $"{d.At}: jump into no instruction";
                isStart[to] = 2;
            }
        if (CheckIdioms(insns, isStart) is { } bad) return bad;
        // Leaders: the first instruction, jump targets, and those after jumps; numbered in order,
        // each target's byte then holding 2 + its number.
        if (_leaderIndex.Length < ni) _leaderIndex = new int[Math.Max(ni, 2 * _leaderIndex.Length)];
        var leaderIndex = _leaderIndex.AsSpan(0, ni);
        int count = 0;
        bool after = true;
        for (int i = 0; i < ni; i++)
        {
            ref readonly var d = ref insns[i];
            if (after || isStart[d.At] == 2)
            {
                if (count == _start.Length)
                {
                    int m = Math.Max(64, 2 * count);
                    Array.Resize(ref _start, m);
                    (_reach, _xpubs, _fpubs) = (new bool[m], new uint[m], new bool[m]);
                    Array.Resize(ref _states, m * Tracked.Length);
                }
                _start[count] = i;
                isStart[d.At] = 2 + count;
                leaderIndex[i] = count++;
            }
            else
            {
                leaderIndex[i] = -1;
            }
            after = d.Target >= 0 || d.Ends;
        }
        _reach.AsSpan(0, count).Clear();
        if (_queued.Length < (count + 63) >> 6) _queued = new ulong[Math.Max((count + 63) >> 6, 2 * _queued.Length)];
        _queued.AsSpan(0, (count + 63) >> 6).Clear();
        EntryState();
        _next = 0;
        Merge(0);
        for (int next = 0; ;)
        {
            next = NextQueued(_queued, next, count);
            if (next == count) break;
            int b = next;
            _queued[b >> 6] &= ~(1UL << b);
            var st = _states.AsSpan(b * Tracked.Length, Tracked.Length);
            for (int j = 0; j < Tracked.Length; j++) _r[Tracked[j]] = st[j];
            _xpub = _xpubs[b];
            _fpub = _fpubs[b];
            _next = next;
            for (int i = _start[b]; ; i++)
            {
                if (i >= ni) return $"{n}: runs off the end";
                if (i != _start[b] && leaderIndex[i] >= 0)
                {
                    Merge(leaderIndex[i]);
                    break;
                }
                ref readonly var d = ref insns[i];
                if (!(d.Idiom == Idiom.None ? Step(d, code) : StepIdiom(d))) return $"{d.At}: {_why} ({Hex(code, d.At)})";
                if (d.Fail >= 0)
                {
                    // No page: on at the exit, with the page and the offset lost.
                    var (page, offset) = (_r[Rdx], _r[Rcx]);
                    _r[Rdx] = _r[Rcx] = Secret;
                    Merge(isStart[d.Fail] - 2);
                    (_r[Rdx], _r[Rcx]) = (page, offset);
                }
                if (d.Target >= 0)
                {
                    Merge(isStart[d.Target] - 2);
                    if (d.Idiom == Idiom.Call)
                    {
                        // What follows the call runs once a return comes to it, from code anywhere:
                        // as at an entry.
                        EntryState();
                        Merge(leaderIndex[i + 1]);
                    }
                    if (!d.Falls) break;
                }
                else if (d.Ends)
                {
                    break;
                }
            }
            next = _next;
        }
        return null;
    }

    /// <summary>The state at an entry: guest registers hold guest data, r15 the state; the rest anything.</summary>
    private void EntryState()
    {
        for (int r = 0; r < 16; r++) _r[r] = s_guest[r] ? Public : Secret;
        _r[R15] = new V(K.State);
        _xpub = 0;
        _fpub = false;
    }

    /// <summary>
    /// Marks the instructions of the forms that use the host stack (<see cref="Idiom"/>), or says
    /// why one does not keep to them. With these the only ways rsp moves, a frame is pushed only
    /// by a call (and only while rsp is above the limit the entry set), and the code after a call
    /// is reached only by a return: the host stack holds, from the entry's bottom frame (whose
    /// return goes to the exit) up, frames of a constant and a return to code after a checked
    /// call. A return goes to one of those.
    /// </summary>
    private static string? CheckIdioms(Span<D> insns, Span<int> isStart)
    {
        // Jump targets are marked 2 in isStart here: none may land inside a form.
        for (int i = 0; i < insns.Length; i++)
        {
            ref var d = ref insns[i];
            if (d.Idiom != Idiom.None) continue;
            if (d.Op == 0x3b && d.W && !d.P66 && !d.F3 && !d.Lock && d.IsMem && d.Index < 0 && !d.Rip)
            {
                if (d.Reg == Rsp && d.Base == R15 && d.Disp == L.HostLimit
                    && Is(insns, i + 1, 0x186) && insns[i + 1].Target >= 0 && Inside(insns, isStart, i + 1)
                    && Inside(insns, isStart, i + 2) && insns[i + 2].Target < 0 && !insns[i + 2].Ends
                    && Is(insns, i + 3, 0x51) && Inside(insns, isStart, i + 3)
                    && Is(insns, i + 4, 0xe8) && insns[i + 4].Target >= 0 && Inside(insns, isStart, i + 4)
                    && Is(insns, i + 5, 0x8d) && IsPop(insns[i + 5]) && Inside(insns, isStart, i + 5))
                {
                    (d.Idiom, insns[i + 1].Idiom, insns[i + 2].Idiom, insns[i + 3].Idiom, insns[i + 4].Idiom, insns[i + 5].Idiom) =
                        (Idiom.Limit, Idiom.DeepJump, Idiom.SetRet, Idiom.Push, Idiom.Call, Idiom.Pop);
                    i += 5;
                    continue;
                }
                if (d.Reg == Rax && d.Base == Rsp && d.Disp == 8
                    && Is(insns, i + 1, 0x185) && insns[i + 1].Target >= 0 && Inside(insns, isStart, i + 1)
                    && Is(insns, i + 2, 0xc3) && Inside(insns, isStart, i + 2))
                {
                    (d.Idiom, insns[i + 1].Idiom, insns[i + 2].Idiom) = (Idiom.RetCheck, Idiom.RetJump, Idiom.Ret);
                    i += 2;
                    continue;
                }
            }
            if (d.Op is 0x51 or 0xc3 || d.Op == 0xe8 && d.Target >= 0) return $"{d.At}: host stack outside a call or return";
        }
        return null;

        static bool Inside(Span<D> insns, Span<int> isStart, int i) => i < insns.Length && isStart[insns[i].At] != 2;
        // No prefix (66 would make a push, call or return move rsp by 2).
        static bool Is(Span<D> insns, int i, int op) => i < insns.Length && insns[i].Op == op && insns[i].Idiom == Idiom.None && !insns[i].P66 && !insns[i].F3 && !insns[i].Lock;
        static bool IsPop(in D p) => p.W && p.Reg == Rsp && p.IsMem && p.Base == Rsp && p.Index < 0 && p.Disp == 8 && !p.Rip;
    }

    /// <summary>An instruction of a form that uses the host stack (<see cref="CheckIdioms"/>).</summary>
    private bool StepIdiom(in D d)
    {
        switch (d.Idiom)
        {
            case Idiom.Limit:
                // Host addresses compared: the flags secret (the jump on them is the form's).
                _fpub = false;
                return true;
            case Idiom.DeepJump or Idiom.RetJump or Idiom.Call or Idiom.Pop:
                return true;
            case Idiom.SetRet:
                // Whatever sets rcx, as it may anywhere; then the push wants a constant.
                // (MovImm's forms: mov ecx/rcx, imm, or mov rcx, sign-extended imm32.)
                return d.Op is >= 0xb8 and <= 0xbf && d.Reg == Rcx || d.Op == 0xc7 && !d.IsMem && d.Rm == Rcx && (d.Reg & 7) == 0
                    ? Step(d, default)
                    : Fail("not a return address set");
            case Idiom.Push:
                return _r[Rcx].Kind == K.Const && !IsSecret(_r[Rcx]) || Fail("pushes no constant");
            case Idiom.RetCheck:
                // The return pc against the frame's constant (or the bottom frame's).
                if (IsSecret(_r[Rax])) return Fail("secret return pc");
                _fpub = true;
                return true;
            case Idiom.Ret:
                // A return to the bottom frame goes to the exit, with the pc in rax.
                return !IsSecret(_r[Rax]) || Fail("secret return pc");
        }
        return Fail("idiom");
    }

    /// <summary>Whether an address is a TLB look-up stub's (<see cref="NativeCode.LookupStub"/>), and which.</summary>
    private bool LookupForm(long at, out bool write, out bool inRcx, out bool exits)
    {
        long o = at - _lookups, k = o / NativeCode.LookupStride;
        (write, inRcx, exits) = ((k & 1) != 0, (k & 2) != 0, (k & 4) != 0);
        return _lookups != 0 && o >= 0 && k < NativeCode.LookupForms * NativeCode.LookupSizes.Length && o % NativeCode.LookupStride == 0;
    }

    private static string Hex(ReadOnlySpan<byte> code, int at) => Convert.ToHexString(code.Slice(at, Math.Min(8, code.Length - at)));

    private void Merge(int b)
    {
        var s = _states.AsSpan(b * Tracked.Length, Tracked.Length);
        bool changed = false;
        if (!_reach[b])
        {
            _reach[b] = true;
            for (int j = 0; j < Tracked.Length; j++) s[j] = _r[Tracked[j]];
            _xpubs[b] = _xpub;
            _fpubs[b] = _fpub;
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
            uint xp = _xpubs[b] & _xpub;
            if (xp != _xpubs[b])
            {
                _xpubs[b] = xp;
                changed = true;
            }
            if (_fpubs[b] && !_fpub)
            {
                _fpubs[b] = false;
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
        K.Public or K.Bits or K.Index => false,
        K.Const => v.A >= _slots && v.A < _slotsEnd || InJump(v.A) || v.A == _zeroCell && _zeroCell != 0,
        _ => true,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool InJump(long a) => a >= _jump && a < _jump + (32L << L.JumpBits);

    private V Join(V a, V b)
    {
        if (a.Equals(b)) return a;
        // A page or host address writable on one path and not on another: read only.
        if (a.Kind == b.Kind && a.Kind is K.Host or K.Page) return new V(a.Kind, Math.Min(a.A, b.A));
        if (IsSecret(a) || IsSecret(b)) return Secret;
        if (a.Kind is K.Bits or K.Const && b.Kind is K.Bits or K.Const)
        {
            int bits = Math.Max(a.Kind == K.Bits ? (int)a.A : BitLength((ulong)a.A), b.Kind == K.Bits ? (int)b.A : BitLength((ulong)b.A));
            if (bits < 64) return new V(K.Bits, bits);
        }
        return Public;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Fail(string why)
    {
        _why = why;
        return false;
    }

    // ---- decoding ----------------------------------------------------------------------

    /// <summary>A decoded instruction.</summary>
    private struct D
    {
        public int At, Len;
        /// <summary>The opcode: one byte, 0x100 | the byte after 0f, 0x200 | the byte after 0f 38.</summary>
        public int Op;
        public bool W, P66, F3, F2, Lock, Rex;
        public bool ModRM, IsMem, Rip;
        /// <summary>ModRM's reg (with REX.R), or the register of an opcode+register form.</summary>
        public int Reg;
        /// <summary>The register r/m names (with REX.B) when it is not memory.</summary>
        public int Rm;
        /// <summary>VEX.vvvv's register (the FMA3 forms).</summary>
        public int Vex;
        public int Base, Index, Scale;
        public long Disp, Imm;
        /// <summary>A jump's target in the code, else -1; an absolute target (Abs) otherwise.</summary>
        public int Target;
        public long Abs;
        /// <summary>Where a call to a look-up stub goes instead of returning if there is no page, else -1.</summary>
        public int Fail;
        public bool Falls, Ends;
        /// <summary>Its part in a guest call or return on the host stack (<see cref="Idiom"/>), else None.</summary>
        public Idiom Idiom;
    }

    /// <summary>
    /// The instructions of the two forms that use the host stack (NativeEmitter.CallOut and a
    /// return), which nothing else may: a call,
    /// <c>cmp rsp, [r15+HostLimit]; jbe deep; (rcx = a constant); push rcx; call out; lea rsp, [rsp+8]</c>,
    /// and a return, <c>cmp rax, [rsp+8]; jne other; ret</c>, none of whose instructions but the
    /// first is a jump target.
    /// </summary>
    private enum Idiom : byte { None, Limit, DeepJump, SetRet, Push, Call, Pop, RetCheck, RetJump, Ret }

    private static bool Decode(ReadOnlySpan<byte> c, int at, ReadOnlySpan<(int At, long Target)> abs, ref int absAt, ref D d)
    {
        d = default;
        d.At = at;
        d.Target = -1;
        d.Falls = true;
        d.Index = -1;
        int p = at, n = c.Length;
        for (; p < n; p++)
        {
            byte b = c[p];
            if (b == 0x66) d.P66 = true;
            else if (b == 0xf3) d.F3 = true;
            else if (b == 0xf2) d.F2 = true;
            else if (b == 0xf0) d.Lock = true;
            else break;
        }
        if (p >= n) return false;
        if (c[p] == 0xc4)
        {
            // VEX: only rorx r, r, imm8 (VEX.LZ.F2.0F3A.W0/W1 F0 /r ib, register form) and FMA3's
            // vf[n]madd/sub231ps/pd/ss/sd between XMM registers (VEX.128.66.0F38.W0/W1 B8-BF /r).
            if (d.P66 || d.F3 || d.F2 || d.Lock || p + 5 > n) return false;
            int b1 = c[p + 1], b2 = c[p + 2];
            if ((b1 & 0x5f) == 0x42 && (b2 & 7) == 1 && c[p + 3] is >= 0xb8 and <= 0xbf && c[p + 4] >> 6 == 3)
            {
                d.Op = 0x200 | c[p + 3];
                d.ModRM = true;
                d.Reg = (c[p + 4] >> 3 & 7) | ((b1 & 0x80) == 0 ? 8 : 0);
                d.Rm = (c[p + 4] & 7) | ((b1 & 0x20) == 0 ? 8 : 0);
                d.Vex = ~(b2 >> 3) & 15;
                d.Len = p + 5 - at;
                return true;
            }
            if (p + 6 > n) return false;
            if ((b1 & 0x1f) != 3 || (b1 & 0x40) == 0 || (b2 & 0x7f) != 0x7b || c[p + 3] != 0xf0) return false;
            int m = c[p + 4];
            if (m >> 6 != 3) return false;
            d.Op = 0x3f0;
            d.W = (b2 & 0x80) != 0;
            d.ModRM = true;
            d.Reg = (m >> 3 & 7) | ((b1 & 0x80) == 0 ? 8 : 0);
            d.Rm = (m & 7) | ((b1 & 0x20) == 0 ? 8 : 0);
            d.Imm = c[p + 5];
            d.Len = p + 6 - at;
            return true;
        }
        int rex = 0;
        if ((c[p] & 0xf0) == 0x40)
        {
            rex = c[p++];
            d.Rex = true;
            d.W = (rex & 8) != 0;
            if (p >= n) return false;
        }
        int op = c[p++];
        if (op == 0x0f)
        {
            if (p >= n) return false;
            op = 0x100 | c[p++];
            if (op == 0x138)
            {
                if (p >= n) return false;
                op = 0x200 | c[p++];
            }
            else if (op == 0x13a)
            {
                if (p >= n) return false;
                op = 0x300 | c[p++];
            }
        }
        d.Op = op;
        bool modrm;
        int imm = 0; // bytes
        switch (op)
        {
            case 0x01 or 0x03 or 0x09 or 0x0b or 0x11 or 0x13 or 0x19 or 0x1b or 0x21 or 0x23 or 0x29 or 0x2b or 0x31 or 0x33 or 0x39 or 0x3b:
            case 0x63 or 0x85 or 0x88 or 0x89 or 0x8b or 0x8d or 0xd1 or 0xd3 or 0xff:
                modrm = true;
                break;
            case 0x81:
                modrm = true;
                imm = d.P66 ? 2 : 4;
                break;
            case 0x83 or 0xc1 or 0xc6:
                modrm = true;
                imm = 1;
                break;
            case 0xc7:
                modrm = true;
                imm = d.P66 ? 2 : 4;
                break;
            case 0xf7:
                modrm = true;
                break;
            case >= 0xb8 and <= 0xbf:
                modrm = false;
                d.Reg = (op & 7) | ((rex & 1) << 3);
                imm = d.W ? 8 : 4;
                break;
            case 0x99 or 0xf5:
            case 0x90 when !d.Rex && !d.P66 && !d.F3:
                modrm = false;
                break;
            case 0x51 or 0xc3 when !d.Rex:
                // push rcx, ret: only in the host stack's forms (CheckIdioms).
                modrm = false;
                break;
            case 0xe8 or 0xe9:
                modrm = false;
                imm = 4;
                break;
            case >= 0x180 and <= 0x18f:
                modrm = false;
                imm = 4;
                break;
            case >= 0x1c8 and <= 0x1cf:
                modrm = false;
                d.Reg = (op & 7) | ((rex & 1) << 3);
                break;
            case 0x11f or (>= 0x140 and <= 0x14f) or (>= 0x190 and <= 0x19f) or 0x1af or 0x1b0 or 0x1b1 or 0x1b6 or 0x1b7 or 0x1be or 0x1bf or 0x1bd:
            case 0x16f or 0x17f or 0x1ef or 0x174 or 0x175 or 0x176 or 0x229:
                modrm = true;
                break;
            case 0x1ac or 0x1ba:
                modrm = true;
                imm = 1;
                break;
            case var o when IsSseOp(o):
                modrm = true;
                imm = o is 0x170 or 0x171 or 0x172 or 0x173 or 0x30f or 0x344 or 0x3cc or 0x1c2 or 0x1c6 or (>= 0x308 and <= 0x30b) ? 1 : 0;
                break;
            case 0x1ae:
                modrm = true;
                break;
            default:
                return false;
        }
        if (modrm)
        {
            if (p >= n) return false;
            int m = c[p++];
            int mod = m >> 6, reg = (m >> 3) & 7, rm = m & 7;
            d.ModRM = true;
            d.Reg = reg | ((rex & 4) << 1);
            if (mod == 3)
            {
                d.Rm = rm | ((rex & 1) << 3);
            }
            else
            {
                d.IsMem = true;
                d.Scale = 1;
                if (rm == 4)
                {
                    if (p >= n) return false;
                    int sib = c[p++];
                    d.Scale = 1 << (sib >> 6);
                    int idx = ((sib >> 3) & 7) | ((rex & 2) << 2);
                    d.Index = idx == 4 ? -1 : idx;
                    int bs = sib & 7;
                    if (bs == 5 && mod == 0) return false; // no base: refused
                    d.Base = bs | ((rex & 1) << 3);
                }
                else if (rm == 5 && mod == 0)
                {
                    d.Rip = true;
                    d.Base = -1;
                }
                else
                {
                    d.Base = rm | ((rex & 1) << 3);
                }
                if (mod == 1)
                {
                    if (p >= n) return false;
                    d.Disp = (sbyte)c[p++];
                }
                else if (mod == 2 || d.Rip)
                {
                    if (p + 4 > n) return false;
                    d.Disp = BitConverter.ToInt32(c.Slice(p, 4));
                    p += 4;
                }
                // r15 points L.Bias bytes into the state (X64.ModRM): offsets from the state's start.
                if (d.Base == R15) d.Disp += L.Bias;
            }
        }
        if (op == 0xf7 && (d.Reg & 7) == 0) imm = d.P66 ? 2 : 4;
        if (p + imm > n) return false;
        d.Imm = imm switch
        {
            1 => (sbyte)c[p],
            2 => BitConverter.ToInt16(c.Slice(p, 2)),
            4 => BitConverter.ToInt32(c.Slice(p, 4)),
            8 => BitConverter.ToInt64(c.Slice(p, 8)),
            _ => 0,
        };
        if (op is >= 0xb8 and <= 0xbf && imm == 4) d.Imm = (long)(uint)d.Imm;
        int immAt = p;
        p += imm;
        d.Len = p - at;
        // Jumps and calls: to a label (rel32 from the end), or to an absolute address (patched on copy).
        if (op is 0xe8 or 0xe9 or (>= 0x180 and <= 0x18f))
        {
            // The absolute ones come in the order of the code.
            while (absAt < abs.Length && abs[absAt].At < immAt) absAt++;
            int k = absAt < abs.Length && abs[absAt].At == immAt ? absAt : -1;
            if (k >= 0) d.Abs = abs[k].Target;
            else d.Target = p + (int)d.Imm;
            // A call to a label (a guest call's, CheckIdioms): what follows is reached by a return only.
            if (op == 0xe8 && k < 0) d.Falls = false;
            if (op == 0xe9)
            {
                d.Falls = false;
                if (k >= 0) d.Ends = true;
            }
        }
        if (op == 0xff && (d.Reg & 7) == 4) d.Ends = true;
        if (op == 0xc3)
        {
            d.Falls = false;
            d.Ends = true;
        }
        return true;
    }

    // ---- registers -------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Read(int r, out V v)
    {
        v = default;
        if (r == Rsp) return Fail("rsp");
        v = _r[r];
        return true;
    }

    /// <summary>Register r = v, of size bytes (4 zero-extends, 1 and 2 keep the rest); byteHigh: ah..bh.</summary>
    private bool Write(int r, V v, int size)
    {
        if (r == Rsp) return Fail("writes rsp");
        if (r == R15) return Fail("writes the state register");
        if (size == 4)
        {
            v = v.Kind switch
            {
                K.Const => new V(K.Const, (long)(uint)v.A),
                K.Bits or K.Index => v.A < 32 || v.Kind == K.Index && v.A + 5 < 32 ? v : new V(K.Bits, 32),
                K.Public => new V(K.Bits, 32),
                _ => Secret,
            };
        }
        else if (size < 4)
        {
            var old = _r[r];
            v = IsSecret(v) ? Secret : !IsSecret(old) ? Public : size == 1 ? new V(K.LowByte) : Secret;
        }
        if (s_guest[r])
        {
            if (IsSecret(v)) return Fail("secret into a guest register");
            v = Public;
        }
        _r[r] = v;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private V Generic(V a, V b) => IsSecret(a) || IsSecret(b) ? Secret : Public;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetFlags(V a, V b) => _fpub = !IsSecret(a) && !IsSecret(b);

    private V FlagsValue => _fpub ? Public : Secret;

    // ---- memory --------------------------------------------------------------------------

    /// <summary>The kind of what a load of size bytes from the operand gives, if it may.</summary>
    private bool Load(in D d, int size, out V v)
    {
        v = Public;
        if (!Address(d, out var b, out long off, out bool tlb)) return false;
        if (tlb)
        {
            if (size != 8) return Fail("TLB load size");
            switch (off - L.Tlb)
            {
                case 0 or 16: return true;
                case 8: v = new V(K.Page, 0); return true;
                case 24: v = new V(K.Page, 1); return true;
                default: return Fail("TLB load offset");
            }
        }
        bool ok = LoadKind(b, off, size, out v);
        if (ok && size != 8 && v.Kind != K.Public) v = Secret;
        return ok;
    }

    private bool LoadKind(V b, long off, int size, out V v)
    {
        v = Public;
        switch (b.Kind)
        {
            case K.State:
                if (off < 0 || off + size > L.Size) return Fail("state load out of range");
                if (off >= L.X && off + size <= L.X + 256 || off >= L.Entries && off + size <= L.Entries + 64) return true;
                if (off >= L.Pages)
                {
                    long line = (off - L.Pages) / 16;
                    if ((off - L.Pages) % 16 == 8)
                    {
                        if (size != 8) return Fail("page line load size");
                        v = new V(K.Page, line >= 32 ? 1 : 0);
                    }
                    return true;
                }
                if (off == L.StackPage)
                {
                    v = new V(K.Page, 1);
                    return size == 8 || Fail("page line load size");
                }
                if (off == L.VRegs && size == 8)
                {
                    v = new V(K.VRegs);
                    return true;
                }
                if (off is L.Nzcv or L.Tpidr or L.Budget or L.Reason or L.Epoch or L.FlagKind or L.FlagA or L.FlagB or L.ExAddr or L.ExVal or L.Gen or L.LinkGen or L.StackVa or L.Counter)
                    return true;
                if (off >= L.Tlb) return Fail("TLB load without a set index");
                v = Secret;
                return true;
            case K.Host:
                return off >= 0 && off + size <= 64 || Fail("guest memory displacement");
            case K.VRegs:
                // FPCR and FPSR are the words 20 and 16 bytes before (SimdFp).
                return off >= 0 && off + size <= 512 || off is -20 or -16 && size == 4 || Fail("V register file load out of range");
            case K.Cell:
                return off == 0 && size == 8 || Fail("cell load");
            case K.Const when b.A == _zeroCell && _zeroCell != 0:
                // A direct link's cell (NativeCode.Link writes only cells there).
                return off == 0 && size == 8 || Fail("cell load");
            case K.JumpEntry:
                return JumpLoad(off, size, out v);
            case K.Const when InJump(b.A):
                if ((b.A - _jump) % 32 != 0) return Fail("jump cache entry alignment");
                return JumpLoad(off, size, out v);
            case K.Const when b.A >= _slots && b.A < _slotsEnd:
                if ((b.A & 15) != 0 || off < 0 || off + size > 48 || b.A + off + size > _slotsEnd || size != 8) return Fail("link slot load");
                v = (off % 24) switch { 0 => new V(K.CodePtr), 8 => new V(K.Cell), _ => Public };
                return true;
            case K.SlotPtr:
                if (off < 0 || off + size > 48 || b.A + off + size > L.SlotBytes || size != 8) return Fail("link slot load");
                v = (off % 24) switch { 0 => new V(K.CodePtr), 8 => new V(K.Cell), _ => Public };
                return true;
            default:
                return Fail("load through a " + b.Kind + " base");
        }
    }

    private bool JumpLoad(long off, int size, out V v)
    {
        v = Public;
        if (size != 8) return Fail("jump cache load size");
        switch (off)
        {
            case 0: return true;
            case 8: v = new V(K.CodePtr); return true;
            case 16: v = new V(K.Cell); return true;
            default: return Fail("jump cache load offset");
        }
    }

    /// <summary>Whether a store of size bytes of value to the operand may be.</summary>
    private bool Store(in D d, int size, V value)
    {
        if (!Address(d, out var b, out long off, out bool tlb)) return false;
        if (tlb) return Fail("store to the TLB");
        switch (b.Kind)
        {
            case K.State:
                if (off < 0 || off + size > L.Size) return Fail("state store out of range");
                if (off >= L.Pages || off is L.StackVa or L.StackPage)
                {
                    long rel = off - L.Pages;
                    bool page = off == L.StackPage || off >= L.Pages && rel % 16 == 8;
                    if (!page) return !IsSecret(value) || Fail("secret into a page line");
                    int w = off == L.StackPage || rel / 16 >= 32 ? 1 : 0;
                    return value.Kind == K.Page && value.A >= w && size == 8 || Fail("page line not a page");
                }
                if (IsSecret(value)) return Fail("secret into the state");
                if (off >= L.X && off + size <= L.X + 256 || off >= L.Entries && off + size <= L.Entries + 64) return true;
                return off is L.Nzcv or L.Tpidr or L.Budget or L.Reason or L.FlagKind or L.FlagA or L.FlagB or L.ExAddr or L.ExVal
                    || off == L.LinkSite && size == 4 && value.Kind == K.Const || Fail("state store out of range");
            case K.Host:
                if (b.A == 0) return Fail("store through a read entry");
                if (IsSecret(value)) return Fail("secret into guest memory");
                return off >= 0 && off + size <= 64 || Fail("guest memory displacement");
            case K.VRegs:
                if (IsSecret(value)) return Fail("secret into a V register");
                // FPSR (QC) too.
                return off >= 0 && off + size <= 512 || off == -16 && size == 4 || Fail("V register file store out of range");
            case K.Const when b.A >= _slots && b.A < _slotsEnd:
            case K.SlotPtr:
                bool own = b.Kind == K.SlotPtr;
                if ((b.A & 15) != 0 || off < 0 || off + size > 48 || (own ? b.A + off + size > L.SlotBytes : b.A + off + size > _slotsEnd) || size != 8) return Fail("link slot store");
                return (off % 24) switch
                {
                    0 => value.Kind == K.CodePtr || Fail("link slot code not a code pointer"),
                    8 => value.Kind == K.Cell || Fail("link slot cell not a cell"),
                    _ => !IsSecret(value) || Fail("secret into a link slot"),
                };
            default:
                return Fail("store through a " + b.Kind + " base");
        }
    }

    /// <summary>The operand's base and displacement; tlb: r15 plus a TLB set index.</summary>
    private bool Address(in D d, out V b, out long off, out bool tlb)
    {
        b = default;
        off = d.Disp;
        tlb = false;
        if (d.Rip) return Fail("rip-relative access");
        if (!Read(d.Base, out b)) return false;
        if (d.Index >= 0)
        {
            if (!Read(d.Index, out var x)) return false;
            if (d.Scale == 1 && b.Kind == K.Page && x.Kind is K.Bits or K.Const && (x.Kind == K.Bits ? x.A : BitLength((ulong)x.A)) <= 12)
            {
                // A guest page's host address plus an offset of at most 12 bits: a host address
                // in a guest page, as the add of the two would give.
                b = new V(K.Host, b.A);
                return true;
            }
            if (b.Kind == K.Page) return Fail("page plus more than an offset");
            if (b.Kind != K.State || x.Kind != K.Index || x.A > L.TlbBits || d.Scale != 1) return Fail("indexed access");
            tlb = true;
        }
        return true;
    }

    // ---- instructions ------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Size(in D d) => d.W ? 8 : d.P66 ? 2 : 4;

    /// <summary>The r/m operand's value (a register, or a load).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RmValue(in D d, int size, out V v) => d.IsMem ? Load(d, size, out v) : Read(d.Rm, out v);

    private bool RmWrite(in D d, int size, V v) => d.IsMem ? Store(d, size, v) : Write(d.Rm, v, size);

    /// <summary>An 8-bit register operand without REX: 4-7 are ah..bh, the second bytes of rax..rbx.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Byte(in D d, int r) => !d.Rex && r is >= 4 and < 8 ? r - 4 : r;

    private bool Step(in D d, ReadOnlySpan<byte> code)
    {
        int size = Size(d);
        int op = d.Op;
        if (d.Lock && op is not (0x1b0 or 0x1b1)) return Fail("lock prefix");
        if (d.F2 && !IsScalarFp(op) && op is not (0x12a or 0x12c)) return Fail("F2 prefix");
        switch (op)
        {
            case 0x01 or 0x09 or 0x11 or 0x19 or 0x21 or 0x29 or 0x31 or 0x39:
            {
                // op r/m, reg
                if (!Read(d.Reg, out var src) || !RmValue(d, size, out var dst)) return false;
                return Alu(d, op >> 3, dst, src, size, toReg: false);
            }
            case 0x03 or 0x0b or 0x13 or 0x1b or 0x23 or 0x2b or 0x33 or 0x3b:
            {
                // op reg, r/m
                if (!Read(d.Reg, out var dst) || !RmValue(d, size, out var src)) return false;
                return Alu(d, op >> 3, dst, src, size, toReg: true);
            }
            case 0x81 or 0x83:
            {
                if (!RmValue(d, size, out var dst)) return false;
                return Alu(d, d.Reg & 7, dst, new V(K.Const, d.Imm), size, toReg: false);
            }
            case 0x85:
            {
                if (!Read(d.Reg, out var a) || !RmValue(d, size, out var b)) return false;
                SetFlags(a, b);
                return true;
            }
            case 0x63:
            {
                if (!RmValue(d, 4, out var s)) return false;
                return Write(d.Reg, Generic(s, Public), 8);
            }
            case 0x88:
            {
                if (!Read(Byte(d, d.Reg), out var s)) return false;
                return d.IsMem ? Store(d, 1, s) : Write(Byte(d, d.Rm), s, 1);
            }
            case 0x89:
            {
                if (!Read(d.Reg, out var s)) return false;
                return RmWrite(d, size, s);
            }
            case 0x8b:
            {
                if (!RmValue(d, size, out var s)) return false;
                return Write(d.Reg, s, size);
            }
            case 0x8d:
            {
                if (!d.IsMem) return Fail("lea of a register");
                if (d.Rip)
                {
                    // lea r, [rip - here]: the code's start (for the stale stub).
                    return d.At + d.Len + d.Disp == 0 ? Write(d.Reg, Secret, size) : Fail("lea of rip other than the start");
                }
                if (!Read(d.Base, out var b)) return false;
                var x = new V(K.Const, 0);
                if (d.Index >= 0 && !Read(d.Index, out x)) return false;
                if (b.Kind == K.State && d.Disp >= L.XJump)
                {
                    // This CPU's jump cache and link slots, past the state (NativeCode.Shared).
                    long o = d.Disp;
                    if (size != 8 || d.Scale != 1) return Fail("lea of the CPU's tables");
                    if (o < L.Slots && (o - L.XJump) % 32 == 0
                        && (d.Index < 0 && o < L.Slots || x.Kind == K.Index && x.A <= L.JumpBits && o == L.XJump))
                        return Write(d.Reg, new V(K.JumpEntry), size);
                    if (d.Index < 0 && o >= L.Slots && (o - L.Slots) % 16 == 0 && o - L.Slots + 48 <= L.SlotBytes)
                        return Write(d.Reg, new V(K.SlotPtr, o - L.Slots), size);
                    return Fail("lea of the CPU's tables");
                }
                V r = b.Kind == K.Const && x.Kind == K.Const ? new V(K.Const, b.A + x.A * d.Scale + d.Disp) : Generic(b, x);
                return Write(d.Reg, r, size);
            }
            case 0xc6:
                return d.IsMem ? Store(d, 1, Public) : Write(d.Rm, Public, 1);
            case 0xc7:
            {
                if ((d.Reg & 7) != 0) return Fail("c7");
                var v = new V(K.Const, size == 8 ? d.Imm : (long)(uint)d.Imm);
                return RmWrite(d, size, v);
            }
            case >= 0xb8 and <= 0xbf:
                return Write(d.Reg, new V(K.Const, d.Imm), size);
            case 0xc1 or 0xd1 or 0xd3:
                return Shift(d, size);
            case 0xf7:
                return Group3(d, size);
            case 0x99:
                return Write(Rdx, Generic(_r[Rax], Public), size);
            case 0xf5:
                return true; // cmc: the flags stay what they were made from
            case 0x3f0:
            {
                // rorx: the bits of src rotated, the flags kept.
                if (!Read(d.Rm, out var src)) return false;
                return Write(d.Reg, IsSecret(src) ? Secret : Public, size);
            }
            case 0x1ae:
                return !d.IsMem && !d.Rex && d.Reg == 6 && d.Rm == 0 || Fail("0f ae other than mfence");
            case 0xe9 or (>= 0x180 and <= 0x18f):
                if (d.Target >= 0) return true;
                if (d.Abs == _exit) return !IsSecret(_r[Rax]) || Fail("exit with a secret pc");
                if (d.Abs == _stale && op == 0xe9) return true;
                return Fail("jump to an address not a stub");
            case 0xe8:
                if (d.Abs == _missR || d.Abs == _missW)
                {
                    // The stub takes its set from rax and compares rdx with a tag: both public.
                    if (IsSecret(_r[Rax]) || IsSecret(_r[Rdx])) return Fail("miss stub with a secret address");
                    // The second way and the fill: rax kept, rdx the page's host address (or 0),
                    // rcx the offset in it.
                    _r[R11] = Secret;
                    _r[Rcx] = new V(K.Bits, 12);
                    _r[Rdx] = new V(K.Page, d.Abs == _missW ? 1 : 0);
                }
                else if (LookupForm(d.Abs, out bool write, out bool inRcx, out _))
                {
                    // A TLB look-up stub (NativeCode.LookupStub): the address in rax, or in rcx
                    // (then copied to rax); gives what the miss stub gives.
                    var addr = inRcx ? _r[Rcx] : _r[Rax];
                    if (IsSecret(addr)) return Fail("look-up stub with a secret address");
                    _r[Rax] = addr;
                    _r[R11] = Secret;
                    _r[Rcx] = new V(K.Bits, 12);
                    _r[Rdx] = new V(K.Page, write ? 1 : 0);
                }
                else if (d.Abs == _helper)
                {
                    _r[Rcx] = _r[Rdx] = _r[R11] = Secret;
                    _r[Rax] = Public;
                }
                else if (d.Abs == _flagsStub)
                {
                    _r[Rax] = _r[Rcx] = _r[Rdx] = Secret;
                }
                else
                {
                    return Fail("call to an address not a stub");
                }
                _xpub = 0;
                _fpub = false;
                return true;
            case 0xff:
            {
                if ((d.Reg & 7) != 4) return Fail("call or push through r/m");
                if (!d.IsMem) return Fail("jump through a register");
                if (!Load(d, 8, out var t)) return false;
                return t.Kind == K.CodePtr || Fail("jump through memory not a code pointer");
            }
            case 0x11f:
                return d.At == 0 || Fail("nop not at the entry");
            case 0x90:
                // nop: a shared arena's link sites aligned (NativeEmitter, X64.AlignRel32).
                return true;
            case >= 0x140 and <= 0x14f:
            {
                if (d.IsMem) return Fail("cmov from memory");
                if (!Read(d.Reg, out var a) || !Read(d.Rm, out var b)) return false;
                return Write(d.Reg, Generic(Generic(a, b), FlagsValue), size);
            }
            case >= 0x190 and <= 0x19f:
                return d.IsMem ? Store(d, 1, FlagsValue) : Write(Byte(d, d.Rm), FlagsValue, 1);
            case 0x1ac:
            {
                if (d.IsMem) return Fail("shrd to memory");
                if (!Read(d.Reg, out var a) || !Read(d.Rm, out var b)) return false;
                SetFlags(a, b);
                return Write(d.Rm, Generic(a, b), size);
            }
            case 0x1af or 0x1bd:
            {
                if (op == 0x1bd && !d.F3) return Fail("bsr");
                if (!Read(d.Reg, out var a) || !RmValue(d, size, out var b)) return false;
                SetFlags(a, b);
                return Write(d.Reg, Generic(a, b), size);
            }
            case 0x1b0 or 0x1b1:
            {
                // lock cmpxchg [guest memory], reg: rax the compare value and then the old one.
                if (!d.Lock || !d.IsMem) return Fail("cmpxchg not locked to memory");
                int sz = op == 0x1b0 ? 1 : size;
                if (!Read(op == 0x1b0 ? Byte(d, d.Reg) : d.Reg, out var src)) return false;
                if (!Read(d.Base, out var b)) return false;
                if (b.Kind != K.Host || d.Index >= 0) return Fail("cmpxchg not on guest memory");
                if (!Store(d, sz, src)) return false;
                if (IsSecret(_r[Rax])) return Fail("cmpxchg with a secret");
                _fpub = true;
                return Write(Rax, Public, sz < 4 ? sz : sz);
            }
            case 0x1b6 or 0x1b7 or 0x1be or 0x1bf:
            {
                int sz = op is 0x1b6 or 0x1be ? 1 : 2;
                V s;
                if (d.IsMem)
                {
                    if (!Load(d, sz, out s)) return false;
                }
                else if (!Read(sz == 1 ? Byte(d, d.Rm) : d.Rm, out s))
                {
                    return false;
                }
                V r = s.Kind == K.LowByte && sz == 1 ? new V(K.Bits, 8) : IsSecret(s) ? Secret : op is 0x1b6 or 0x1b7 ? new V(K.Bits, 8 * sz) : Public;
                return Write(d.Reg, r, size);
            }
            case 0x1ba:
            {
                if ((d.Reg & 7) != 4) return Fail("bt group");
                if (!RmValue(d, size, out var a)) return false;
                SetFlags(a, Public);
                return true;
            }
            case >= 0x1c8 and <= 0x1cf:
                return Write(d.Reg, Generic(_r[d.Reg], Public), size);
            case 0x16f or 0x17f or 0x1ef or 0x174 or 0x175 or 0x176 or 0x229:
            case >= 0x2b8 and <= 0x2bf:
                return Sse(d);
            case var o when IsSseOp(o):
                return Sse(d);
            default:
                return Fail("instruction not allowed");
        }
    }

    /// <summary>The ALU group: dst op= src (cmp: flags only).</summary>
    private bool Alu(in D d, int alu, V dst, V src, int size, bool toReg)
    {
        int target = toReg ? d.Reg : d.Rm;
        bool mem = !toReg && d.IsMem;
        if (alu is 2 or 3) src = Generic(src, FlagsValue); // adc, sbb
        SetFlags(dst, src);
        // cmp r, r: equal whatever r holds, so the flags tell nothing about it (the translator's
        // "always" condition, AL/NV, after a region's start where rax is still the host's).
        if (d.Op is 0x39 or 0x3b && !d.IsMem && d.Reg == d.Rm) _fpub = true;
        if (alu == 7) return true; // cmp
        V r = Generic(dst, src);
        long imm = src.A;
        switch (alu)
        {
            case 0:
                if (dst.Kind == K.Const && src.Kind == K.Const) r = new V(K.Const, dst.A + src.A);
                else if (dst.Kind == K.Page && src.Kind == K.Bits && src.A <= 12) r = new V(K.Host, dst.A);
                else if (dst.Kind == K.Const && dst.A == _jump && src.Kind == K.Index && src.A <= L.JumpBits
                    || src.Kind == K.Const && src.A == _jump && dst.Kind == K.Index && dst.A <= L.JumpBits) r = new V(K.JumpEntry);
                break;
            case 5:
                if (dst.Kind == K.Host && src.Kind == K.Bits && src.A <= 12) r = new V(K.Page, dst.A);
                else if (dst.Kind == K.Const && src.Kind == K.Const) r = new V(K.Const, dst.A - src.A);
                break;
            case 4:
                if (src.Kind == K.Const && !IsSecret(dst))
                {
                    long mask = size == 8 ? imm : (long)(uint)imm;
                    if (mask == (L.TlbSets - 1) << 5) r = new V(K.Index, L.TlbBits);
                    else if (mask >= 0) r = new V(K.Bits, BitLength((ulong)mask));
                }
                break;
            case 6:
                if (!toReg && !mem && d.Op == 0x31 && d.Reg == d.Rm) r = new V(K.Const, 0); // xor r, r
                break;
        }
        if (mem)
        {
            // Read-modify-write: the store's rules (the load's were checked).
            return Store(d, size, r);
        }
        return Write(target, r, size);
    }

    private bool Shift(in D d, int size)
    {
        if (d.IsMem) return Fail("shift of memory");
        if (!Read(d.Rm, out var v)) return false;
        int kind = d.Reg & 7;
        if (d.Op == 0xd3)
        {
            if (!Read(Rcx, out var c)) return false;
            SetFlags(v, c);
            return Write(d.Rm, Generic(v, c), size);
        }
        int amount = d.Op == 0xd1 ? 1 : (int)(d.Imm & (size == 8 ? 63 : 31));
        SetFlags(v, Public);
        V r = Generic(v, Public);
        int width = size == 8 ? 64 : 32;
        if (!IsSecret(v))
        {
            if (kind == 5) r = v.Kind == K.Const ? new V(K.Const, (long)((size == 8 ? (ulong)v.A : (uint)v.A) >> amount)) : new V(K.Bits, width - amount);
            else if (kind == 4 && amount == 5 && v.Kind == K.Bits && v.A + 5 <= width) r = new V(K.Index, v.A);
        }
        return Write(d.Rm, r, size);
    }

    private bool Group3(in D d, int size)
    {
        int kind = d.Reg & 7;
        if (!RmValue(d, size, out var v)) return false;
        switch (kind)
        {
            case 0: // test
                SetFlags(v, Public);
                return true;
            case 2 or 3: // not, neg
                if (kind == 3) SetFlags(v, Public);
                return RmWrite(d, size, Generic(v, Public));
            default:
            {
                // mul, imul, div, idiv: rdx:rax.
                if (d.IsMem) return Fail("multiply or divide by memory");
                var r = Generic(Generic(v, _r[Rax]), kind >= 6 ? _r[Rdx] : Public);
                SetFlags(r, Public);
                return Write(Rax, r, size) && Write(Rdx, r, size);
            }
        }
    }

    /// <summary>
    /// The SSE integer operations between XMM registers NativeEmitter's AdvSIMD code uses (66
    /// prefix): unpacks, shuffles, shifts by an immediate, compares, min/max, adds and subtracts,
    /// logic, psadbw, pshufb, pmovzx/sx, palignr; and movq between XMM and general registers.
    /// </summary>
    /// <summary>sqrtss/sd, addss/sd, mulss/sd, subss/sd, divss/sd, minss/sd, maxss/sd, cvtss2sd/cvtsd2ss (F3 or F2).</summary>
    private static bool IsScalarFp(int op) => op is 0x151 or 0x158 or 0x159 or 0x15a or 0x15c or 0x15d or 0x15e or 0x15f;

    /// <summary>
    /// Packed singles (no prefix) or doubles (66): sqrt, add, mul, sub, min, div, max, cmpps/pd, shufps;
    /// cvtdq2ps (no prefix) and cvttps2dq (F3).
    /// </summary>
    private static bool IsPackedFp(int op) => op is 0x151 or 0x158 or 0x159 or 0x15b or 0x15c or 0x15d or 0x15e or 0x15f or 0x1c2 or 0x1c6;

    private static bool IsSseOp(int op) => IsScalarFp(op) || IsPackedFp(op) || op is 0x12a or 0x12c or 0x12e or 0x150 or (>= 0x160 and <= 0x16e) or (>= 0x170 and <= 0x173) or 0x17e
        or 0x1d3 or 0x1d4 or 0x1d5 or 0x1d7 or (>= 0x1d8 and <= 0x1df) or 0x1e4 or (>= 0x1e8 and <= 0x1ee) or 0x1f3 or 0x1f5 or 0x1f6 or (>= 0x1f8 and <= 0x1fe)
        or 0x200 or 0x202 or 0x204 or (>= 0x21c and <= 0x21e) or 0x220 or 0x223 or 0x225 or 0x230 or 0x233 or 0x22b or 0x235 or 0x237 or (>= 0x238 and <= 0x240)
        or (>= 0x2cb and <= 0x2cd) or (>= 0x2db and <= 0x2df) or (>= 0x308 and <= 0x30b) or 0x30f or 0x344 or 0x3cc;

    private void SetXpub(int x, bool pub) => _xpub = (_xpub & ~(1u << x)) | (pub ? 1u << x : 0);

    private bool XPub(int x) => (_xpub >> x & 1) != 0;

    /// <summary>The SSE2 moves and compares: XMM registers only from and to the V register file.</summary>
    private bool Sse(in D d)
    {
        int x = d.Reg;
        switch (d.Op)
        {
            case 0x12e:
                // ucomisd (66) / ucomiss: flags from two XMM registers.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock || d.F2 || d.F3) return Fail("SSE prefix");
                _fpub = XPub(x) && XPub(d.Rm);
                return true;
            case 0x12a:
            {
                // cvtsi2sd / cvtsi2ss xmm, r: a general register's value into the low element.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock || d.P66 || d.F2 == d.F3) return Fail("SSE prefix");
                if (!Read(d.Rm, out var g)) return false;
                SetXpub(x, XPub(x) && !IsSecret(g));
                return true;
            }
            case >= 0x2b8 and <= 0x2bf:
                // FMA3 (its VEX form alone is decoded): guest data with guest data.
                SetXpub(x, XPub(x) && XPub(d.Vex) && XPub(d.Rm));
                return true;
            case 0x2cb or 0x2cc or 0x2cd or 0x3cc:
                // sha256rnds2 (xmm0 implicit), sha256msg1, sha256msg2, sha1rnds4: no prefix.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock || d.P66 || d.F2 || d.F3) return Fail("SSE prefix");
                SetXpub(x, XPub(x) && XPub(d.Rm) && (d.Op != 0x2cb || XPub(0)));
                return true;
            case 0x150:
                // movmskps / movmskpd (66) r32, xmm: the element signs, to a general register.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock || d.F2 || d.F3) return Fail("SSE prefix");
                return Write(d.Reg, XPub(d.Rm) ? Public : Secret, 4);
            case var o when IsPackedFp(o) && !d.F2 && (o == 0x15b ? !d.P66 : !d.F3):
                // Packed floating point between XMM registers: guest data with guest data.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock) return Fail("SSE prefix");
                // The conversions read r/m alone.
                SetXpub(x, (o is 0x15b or 0x151 || XPub(x)) && XPub(d.Rm));
                return true;
            case 0x12c:
                // cvttsd2si / cvttss2si r, xmm: the low element, to a general register.
                if (d.IsMem) return Fail("SSE operand in memory");
                if (d.Lock || d.P66 || d.F2 == d.F3) return Fail("SSE prefix");
                return Write(d.Reg, XPub(d.Rm) ? Public : Secret, d.W ? 8 : 4);
            case 0x17e when d.F3 && d.IsMem:
            {
                // movq xmm, m64: a scalar operand's low half, the rest zero.
                if (d.Lock || d.P66 || d.F2) return Fail("SSE prefix");
                if (!Load(d, 8, out var v)) return false;
                if (IsSecret(v)) return Fail("secret into an XMM register");
                SetXpub(x, true);
                return true;
            }
        }
        if (d.Op != 0x16f && d.Op != 0x17f && IsSseOp(d.Op) || d.Op == 0x16f && d.P66)
        {
            if (d.IsMem) return Fail("SSE operand in memory");
            if (IsScalarFp(d.Op))
            {
                // Floating point on the low element: guest data with guest data.
                if (d.Lock || d.P66 || d.F2 == d.F3) return Fail("SSE prefix");
                SetXpub(x, XPub(x) && XPub(d.Rm));
                return true;
            }
            if (d.Lock || d.F2 || d.F3 && d.Op != 0x17e || !d.P66 && !(d.F3 && d.Op == 0x17e)) return Fail("SSE prefix");
            switch (d.Op)
            {
                case 0x16e:
                    // movd/movq xmm, r: guest data in, as the general register's.
                    if (!Read(d.Rm, out var g)) return false;
                    SetXpub(x, !IsSecret(g));
                    return true;
                case 0x1d7:
                    // pmovmskb r32, xmm: the byte signs, to a general register.
                    return Write(d.Reg, XPub(d.Rm) ? Public : Secret, 4);
                case 0x17e when d.P66:
                    // movd/movq r, xmm.
                    return Write(d.Rm, XPub(x) ? Public : Secret, d.W ? 8 : 4);
                case 0x17e:
                    // movq xmm, xmm (F3): the low half.
                    SetXpub(x, XPub(d.Rm));
                    return true;
                case 0x171 or 0x172 or 0x173:
                    // Shifts by an immediate: of the register in r/m.
                    return true;
                case 0x170 or 0x16f or (>= 0x21c and <= 0x21e) or (>= 0x220 and <= 0x235) or 0x308 or 0x309 or 0x2db:
                    // pshufd, movdqa, pabsb/w/d, pmovzx/sx, roundps/pd, aesimc: from r/m alone.
                    SetXpub(x, XPub(d.Rm));
                    return true;
                case 0x1ef or 0x1f8 or 0x1f9 or 0x1fa or 0x1fb or 0x1df or 0x1d8 or 0x1d9 or 0x1e8 or 0x1e9 or 0x174 or 0x175 or 0x176 or 0x229 when d.Rm == x:
                    // A register with itself: a constant (zero or all ones).
                    SetXpub(x, true);
                    return true;
                default:
                    SetXpub(x, XPub(x) && XPub(d.Rm));
                    return true;
            }
        }
        switch (d.Op)
        {
            case 0x16f when d.F3:
                if (d.IsMem)
                {
                    if (!Load(d, 16, out var v)) return false;
                    if (IsSecret(v)) return Fail("secret into an XMM register");
                    _xpub |= 1u << x;
                }
                else
                {
                    _xpub = (_xpub & ~(1u << x)) | ((_xpub >> d.Rm & 1) << x);
                }
                return true;
            case 0x17f when d.F3:
                if (!d.IsMem) return Fail("movdqu between registers");
                return Store(d, 16, (_xpub >> x & 1) != 0 ? Public : Secret);
            case 0x1ef or 0x174 or 0x175 or 0x176 or 0x229 when d.P66:
            {
                if (d.IsMem) return Fail("SSE operand in memory");
                // With itself: pxor gives zero, pcmpeq all ones (constants).
                bool pub = d.Rm == x && d.Op is 0x1ef or 0x174 or 0x175 or 0x176 or 0x229 || ((_xpub >> x) & (_xpub >> d.Rm) & 1) != 0;
                _xpub = (_xpub & ~(1u << x)) | (pub ? 1u << x : 0);
                return true;
            }
            default:
                return Fail("SSE instruction not allowed");
        }
    }
}
