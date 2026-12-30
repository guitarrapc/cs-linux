using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Translates a region of guest blocks (as <see cref="NativeEmitter"/> takes them) to AArch64
/// machine code that runs in <see cref="NativeCode"/> on an arm64 host.
/// </summary>
/// <remarks>
/// The guest is arm64 too, so most of its instructions run as they are, with their registers
/// renamed: those of <see cref="Map"/> live in host registers, the others are loaded into scratch
/// registers from the state before the instruction and stored after it. The guest's NZCV is the
/// host's while translated code runs (the entry stub loads it, the exit stub stores it, the calls
/// out keep it), so flag-setting instructions and conditions need nothing more. Loads and stores
/// form the guest address in x17, look the TLB up inline and access at x16, the guest page's
/// host address plus the offset in the page. SIMD and floating point run on the V registers loaded from struct kw_regs and stored
/// back, where the host has the features (<see cref="NativeSimd"/>), else through
/// <see cref="SimdFp"/>. Branches out go through links and the jump cache as in the x64 code.
/// Nothing here writes the host's flags: tests are CBZ/CBNZ on an exclusive or.
/// </remarks>
internal sealed class Arm64Emitter
{
    /// <summary>The state.</summary>
    public const int S = 28;
    /// <summary>The instruction budget.</summary>
    public const int Budget = 27;
    // Scratch: x9, x10, x11, x16 and x17 (x17 the guest address of an access and the next pc at exits).
    private const int T0 = 9, T1 = 10, T2 = 11, Ip0 = 16, Ip1 = 17;

    /// <summary>The host register of each guest register (31: sp), -1 for those kept in the state.</summary>
    public static readonly int[] Map = MakeMap();

    private static int[] MakeMap()
    {
        var map = new int[32];
        Array.Fill(map, -1);
        for (int g = 0; g <= 8; g++) map[g] = g;
        for (int g = 19; g <= 22; g++) map[g] = g;
        // .NET's code names its temporaries x9-x11 and x16 more often than x23-x26 (the SDK's
        // translated instructions: x11 827k, x9 757k, x10 427k, x16 336k against x23 213k, x24
        // 190k, x25 160k, x26 129k), so they get those host registers.
        map[9] = 23;
        map[10] = 24;
        map[11] = 25;
        map[16] = 26;
        map[28] = 15;
        map[29] = 12;
        map[30] = 13;
        map[31] = 14;
        return map;
    }

    /// <summary>The host registers that hold guest ones (saved around the calls out).</summary>
    public static readonly int[] Held = [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 13, 14, 15];

    /// <summary>
    /// The host runs the guest's SIMD and floating point instructions itself: it has every
    /// feature <see cref="SimdFp"/> implements (AES, PMULL, SHA1, SHA2, CRC32, dot product).
    /// </summary>
    public static readonly bool NativeSimd = HostHasSimd();

    /// <summary>The host has FJCVTZS (FEAT_JSCVT), which JavaScript engines use for ToInt32.</summary>
    public static readonly bool NativeJscvt = NativeSimd && HostHasJscvt();

    /// <summary>
    /// The host has SHA512H, SHA512H2, SHA512SU0, SHA512SU1 (FEAT_SHA512) and RAX1 (FEAT_SHA3), the
    /// group SimdFp's Hop.Sha512 takes. CSLINUX_BBJIT_SHA512=0 sends them to SimdFp.
    /// </summary>
    public static readonly bool NativeSha512 = NativeSimd && HostHasSha512() && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SHA512") != "0";

    /// <summary>
    /// A SIMD or floating point instruction SimdFp runs even when the host runs the rest: SHA-512
    /// and RAX1 without FEAT_SHA512 and FEAT_SHA3, FJCVTZS without FEAT_JSCVT.
    /// </summary>
    internal static bool HelperAlways(in Insn i) =>
        i.Hop == Hop.Sha512 && !NativeSha512 || !NativeJscvt && SimdFp.IsFjcvtzs(i.W);

    private static bool HostHasSha512()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return (GetAuxval(16) & (1UL << 17 | 1UL << 21)) == (1UL << 17 | 1UL << 21); // AT_HWCAP: SHA3, SHA512
            if (OperatingSystem.IsMacOS()) return Sysctl("hw.optional.arm.FEAT_SHA512") && Sysctl("hw.optional.arm.FEAT_SHA3");
        }
        catch (Exception)
        {
        }
        return false;
    }

    private static bool HostHasJscvt()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return (GetAuxval(16) & 1UL << 13) != 0; // AT_HWCAP: JSCVT
            if (OperatingSystem.IsWindows()) return IsProcessorFeaturePresent(44); // PF_ARM_V83_JSCVT_INSTRUCTIONS_AVAILABLE
            if (OperatingSystem.IsMacOS()) return Sysctl("hw.optional.arm.FEAT_JSCVT");
        }
        catch (Exception)
        {
        }
        return false;
    }

    private static bool HostHasSimd()
    {
        if (Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SIMD") == "helper") return false;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // AT_HWCAP: FP, ASIMD, AES, PMULL, SHA1, SHA2, CRC32, ASIMDDP.
                const ulong need = 1UL << 0 | 1UL << 1 | 1UL << 3 | 1UL << 4 | 1UL << 5 | 1UL << 6 | 1UL << 7 | 1UL << 20;
                return (GetAuxval(16) & need) == need;
            }
            if (OperatingSystem.IsWindows())
            {
                // PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE (AES, PMULL, SHA1, SHA2), PF_ARM_V8_CRC32_..., PF_ARM_V82_DP_...
                return IsProcessorFeaturePresent(30) && IsProcessorFeaturePresent(31) && IsProcessorFeaturePresent(43);
            }
            if (OperatingSystem.IsMacOS())
            {
                foreach (string name in (ReadOnlySpan<string>)["hw.optional.arm.FEAT_AES", "hw.optional.arm.FEAT_PMULL", "hw.optional.arm.FEAT_SHA1",
                    "hw.optional.arm.FEAT_SHA256", "hw.optional.armv8_crc32", "hw.optional.arm.FEAT_DotProd"])
                {
                    if (!Sysctl(name)) return false;
                }
                return true;
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    private static unsafe bool Sysctl(string name)
    {
        int value = 0;
        nuint size = sizeof(int);
        return SysctlByName(name, &value, &size, 0, 0) == 0 && value != 0;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getauxval")]
    private static extern ulong GetAuxval(ulong type);

    [System.Runtime.InteropServices.DllImport("kernel32", EntryPoint = "IsProcessorFeaturePresent")]
    private static extern bool IsProcessorFeaturePresent(int feature);

    [System.Runtime.InteropServices.DllImport("libSystem.dylib", EntryPoint = "sysctlbyname")]
    private static extern unsafe int SysctlByName([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string name, int* value, nuint* size, nint newValue, nuint newSize);

    private readonly Arm64 _a;
    private readonly NativeCode _code;
    private readonly long _jump;
    private readonly (ulong Pc, Insn[] Code)[] _blocks;
    private readonly int[] _starts;
    private readonly List<int> _returns;

    /// <summary>
    /// The cold paths, emitted after the hot code in order (one may add others). The common ones
    /// are plain records, not closures (see NativeEmitter's): the collections that so much
    /// allocation came to stopped the guest's thread too.
    /// </summary>
    private readonly List<ColdPath> _cold;

    private enum ColdKind : byte { Call, Budget, ToStub, KwemuExit, Link, Slot, Miss }

    /// <summary>A cold path (<see cref="_cold"/>): Call runs Act; the others' fields are what <see cref="EmitCold"/> says.</summary>
    private readonly record struct ColdPath(ColdKind Kind, int L1 = 0, int L2 = 0, int L3 = 0, int N = 0, ulong P = 0, bool Flag = false, Action? Act = null);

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
                a.AddImm(Budget, Budget, c.N);
                a.MovImm(T0, Exit.Budget);
                a.StrW(T0, S, L.Reason);
                a.MovImm(Ip1, c.P);
                a.B(_toExit);
                break;
            case ColdKind.ToStub:
                // An instruction's exit to kwemu (L1): its index (P) in x9, on to the block's (L2).
                a.Bind(c.L1);
                a.MovImm(T0, c.P);
                a.B(c.L2);
                break;
            case ColdKind.KwemuExit:
                // x9 the index of the instruction: its budget back, pc0 (P) + 4 * x9 next; N the block's n.
                a.Bind(c.L1);
                a.AddImm(Budget, Budget, c.N);
                a.Sub(Budget, Budget, T0);
                a.MovImm(T1, Exit.Kwemu);
                a.StrW(T1, S, L.Reason);
                a.MovImm(Ip1, c.P);
                a.Add(Ip1, Ip1, T0, 2);
                a.B(_toExit);
                break;
            case ColdKind.Link:
                // A direct link site not linked yet (L1: out with the pc P and the site N), and its
                // chain through the jump cache (L2; L3 the entry's index) where the code is out of reach.
                a.Bind(c.L1);
                a.MovImm(Ip1, c.P);
                a.MovImm(T0, (ulong)c.N + 1);
                a.StrW(T0, S, L.LinkSite);
                a.B(_toExit);
                a.Bind(c.L2);
                a.MovImm(Ip1, c.P);
                JumpAt(T2, c.L3);
                Chain(T2);
                break;
            case ColdKind.Slot:
                // A link slot that does not hold (L1): through the jump cache entry (L3) for P, linking the slot.
                a.Bind(c.L1);
                a.MovImm(Ip1, c.P);
                JumpAt(T2, c.L3);
                Link(T2, Ip0, dynamic: false);
                break;
            case ColdKind.Miss:
            {
                // The second way and the fill: a shared stub (x11 the page of the last byte), x16
                // the page's host address (0: to kwemu, L3) and x10 the offset, back to the hit (L2).
                // N: the size and whether it writes, and the address's register at bit 24; Flag: more than a byte.
                int addr = c.N >> 24;
                bool write = (c.N >> 16 & 1) != 0;
                a.Bind(c.L1);
                // The stub takes the address in x17.
                if (addr != Ip1) a.Mov(Ip1, addr);
                a.Lsr(T2, c.Flag ? T2 : Ip1, 12);
                a.MovImm(T0, (ulong)(c.N & 0xffffff));
                a.Ldr(T1, S, write ? L.A64MissW : L.A64Miss);
                a.Blr(T1);
                a.Cbz(Ip0, c.L3);
                a.B(c.L2);
                break;
            }
        }
    }

    [ThreadStatic] private static Scratch? t_scratch;

    /// <summary>A thread's emitter collections, used again for each region it emits.</summary>
    private sealed class Scratch
    {
        public readonly List<int> Returns = [];
        public readonly List<ColdPath> Cold = [];
        public readonly List<(int Mov, int B, int N)> Sites = [];
        public readonly List<(int Out, int Cold)> Outs = [];
        public int[] Starts = new int[32];

        public void Clear()
        {
            Returns.Clear();
            Cold.Clear();
            Sites.Clear();
            Outs.Clear();
        }
    }

    /// <summary>CSLINUX_BBJIT_SPLIT=0: a region's cold paths follow its hot code, not apart from it.</summary>
    private static readonly bool s_split = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_SPLIT") != "0";
    private readonly int _toExit;
    private int _bi, _k, _n, _kstub;
    private ulong _pc0;
    private Insn[] _insns = [];
    private int _exK = -1, _exitK = -1;

    private Arm64Emitter(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks)
    {
        _code = code;
        _jump = jump;
        _blocks = blocks;
        _a = code.Arm;
        _a.Reset();
        var sc = t_scratch ??= new Scratch();
        sc.Clear();
        (_returns, _cold, _sites, _outs) = (sc.Returns, sc.Cold, sc.Sites, sc.Outs);
        _toExit = _a.NewLabel();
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

    /// <summary>Whether the emitter translates every instruction of the blocks.</summary>
    public static bool Handles((ulong Pc, Insn[] Code)[] blocks, out uint refused)
    {
        foreach (var (_, code) in blocks)
            foreach (var i in code)
                if (i.Op == Op.Simd && i.Sop == SimdOp.None || i.Op == Op.Fallback)
                {
                    refused = i.W;
                    return false;
                }
        refused = 0;
        return true;
    }

    /// <summary>The region's code in the arena; 0 if the arena is full, the checker refuses it (or a branch is out of reach).</summary>
    /// <remarks>dry: checks the code and returns 1 if it passes, without adding it (CSLINUX_BBJIT_A64DRY on x64).</remarks>
    public static nint Emit(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks, bool dry = false) => Emit(code, jump, blocks, out _, dry);

    /// <summary>
    /// As <see cref="Emit(NativeCode, long, ValueTuple{ulong, Insn[]}[], bool)"/>; stale: where
    /// <see cref="NativeCode.Guard"/> points the region's entry no-op (<see cref="GuardNop"/>) at, so that
    /// links to code that no longer holds stop there.
    /// </summary>
    public static nint Emit(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks, out nint stale, bool dry = false)
    {
        stale = 0;
        var e = new Arm64Emitter(code, jump, blocks);
        e.EmitAll();
        if (!e._a.Resolve()) return 0;
        if (code.Verifier is { } v)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            // Code that fails never runs: kwemu runs the region instead.
            if (!CodeCheck.Done(start, v.Verify(e._a.Words, jump), "arm64", blocks[0].Pc)) return 0;
        }
        if (dry) return 1;
        nint at = code.Add(e._a, blocks[0].Pc);
        if (at != 0)
        {
            code.AddSites(e._a, e._sites);
            long s = e._a.RunAt(e._a.Offset(e._stale));
            // A guard is a b: in reach within the region's window.
            if (Math.Abs(s - at) < 1 << 27) stale = (nint)s;
        }
        return at;
    }

    /// <summary>
    /// Why the checker refuses the code the emitter makes of the region (null: it passes; "" when
    /// its branches do not reach, which Emit leaves to kwemu), made but not added: for tests.
    /// </summary>
    internal static string? Check(NativeCode code, long jump, (ulong Pc, Insn[] Code)[] blocks)
    {
        var e = new Arm64Emitter(code, jump, blocks);
        e.EmitAll();
        return e._a.Resolve() ? code.Arm64Checker.Verify(e._a.Words, jump) : "";
    }

    /// <summary>The no-op every region's code starts with, which a guard makes a b to its stale tail.</summary>
    public const uint GuardNop = 0xd503201f;

    private int _stale;

    /// <summary>The direct link sites of the region's exits (words of their mov and b).</summary>
    private readonly List<(int Mov, int B, int N)> _sites;

    /// <summary>CSLINUX_BBJIT_DIRECT=0: static exits link through {code, cell} slots, not directly.</summary>
    private static readonly bool s_direct = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_DIRECT") != "0";

    private void EmitAll()
    {
        var a = _a;
        a.Nop();
        Span<bool> check = _blocks.Length <= 256 ? stackalloc bool[_blocks.Length] : new bool[_blocks.Length];
        NativeEmitter.BudgetChecks(_blocks, _returns, check);
        for (_bi = 0; _bi < _blocks.Length; _bi++)
        {
            (_pc0, _insns) = _blocks[_bi];
            _n = _insns.Length;
            _exitK = _exK = -1;
            _kstub = -1;
            _groupEnd = -1;
            a.Bind(_starts[_bi]);
            int nob = a.NewLabel();
            ulong pc0 = _pc0;
            int n = _n;
            // The budget, without the flags (the guest's): negative is out. TBNZ reaches 32 KiB:
            // to a b to the cold path placed between blocks nearby (PlaceOuts).
            // Only where a way in the region may come back (NativeEmitter.BudgetChecks).
            a.SubImm(Budget, Budget, n);
            if (check[_bi])
            {
                int @out = a.NewLabel();
                if (_outs.Count == 0) _outsFrom = a.Count;
                a.Tbnz(Budget, 63, @out);
                _outs.Add((@out, nob));
                _cold.Add(new ColdPath(ColdKind.Budget, L1: nob, N: n, P: pc0));
            }
            bool ended = false;
            for (_k = 0; _k < _n; _k++) ended = Insn(_insns[_k]);
            if (!ended) ExitNext(_pc0 + 4 * (ulong)_n, end: true);
            PlaceOuts(_bi == _blocks.Length - 1);
        }
        // Apart from the hot code where it reaches (NativeCode.Add): the code that runs packs into fewer lines and pages.
        if (s_split) a.MarkCold();
        for (int i = 0; i < _cold.Count; i++) EmitCold(_cold[i]);
        a.Bind(_toExit);
        a.Ldr(T1, S, L.A64Exit);
        a.Br(T1);
        // The guard's tail: the stale stub, with the pc and the region's own entry.
        _stale = a.NewLabel();
        a.Bind(_stale);
        a.MovEntry(Ip0);
        a.MovImm(Ip1, _blocks[0].Pc);
        a.Ldr(T1, S, L.A64Stale);
        a.Br(T1);
    }

    /// <summary>The budget checks' branches not placed yet: {the TBNZ's label, the cold path}.</summary>
    private readonly List<(int Out, int Cold)> _outs;
    private int _outsFrom;

    /// <summary>
    /// Places the budget checks' b's to their cold paths where the code does not go on past (or,
    /// when the first check would soon be out of TBNZ's reach or this is the end, over a b).
    /// </summary>
    private void PlaceOuts(bool last)
    {
        var a = _a;
        if (_outs.Count == 0) return;
        bool closed = a.Closed;
        if (!closed && !last && a.Count - _outsFrom < 4096) return;
        int over = a.NewLabel();
        if (!closed) a.B(over);
        foreach (var (o, cold) in _outs)
        {
            a.Bind(o);
            a.B(cold);
        }
        _outs.Clear();
        if (!closed) a.Bind(over);
    }

    private ulong Pc => _pc0 + 4 * (ulong)_k;

    private static uint Bits(uint w, int hi, int lo) => A64.Bits(w, hi, lo);

    // ---- registers -----------------------------------------------------------------

    private static bool Mapped(int g) => Map[g] >= 0;

    /// <summary>The host register with guest register g to read (31: the zero register, or sp if sp), else scratch loaded.</summary>
    private int R(int g, int scratch, bool sp = false)
    {
        if (g == 31 && !sp) return Arm64.Zr;
        if (Mapped(g)) return Map[g];
        _a.Ldr(scratch, S, L.X + 8 * g);
        return scratch;
    }

    /// <summary>Guest register g = host register src (31: discarded, or sp if sp).</summary>
    private void Wr(int g, int src, bool sp = false)
    {
        if (g == 31 && !sp) return;
        if (Mapped(g)) _a.Mov(Map[g], src);
        else _a.Str(src, S, L.X + 8 * g);
    }

    /// <summary>Where to compute a result for guest register g: its host register, else scratch.</summary>
    private static int Dst(int g, int scratch, bool sp = false) => (g != 31 || sp) && Mapped(g) ? Map[g] : scratch;

    private readonly struct Field(int pos, bool sp, bool read, bool write)
    {
        public readonly int Pos = pos;
        public readonly bool Sp = sp, Read = read, Write = write;
    }

    private static readonly int[] s_scratch = [T0, T1, T2, Ip0];

    /// <summary>Emits w with the registers of its fields renamed (the ones in the state through scratch registers).</summary>
    private void ReEncode(uint w, params ReadOnlySpan<Field> fields)
    {
        var a = _a;
        Span<int> host = stackalloc int[32];
        host.Fill(-1);
        uint reads = 0, writes = 0;
        foreach (var f in fields)
        {
            int g = (int)(w >> f.Pos & 31);
            if (g == 31 && !f.Sp) continue;
            if (f.Read) reads |= 1u << g;
            if (f.Write) writes |= 1u << g;
        }
        int next = 0;
        uint o = w;
        foreach (var f in fields)
        {
            int g = (int)(w >> f.Pos & 31);
            int h;
            if (g == 31 && !f.Sp) h = Arm64.Zr;
            else if (Mapped(g)) h = Map[g];
            else
            {
                if (host[g] < 0)
                {
                    host[g] = s_scratch[next++];
                    if ((reads >> g & 1) != 0) a.Ldr(host[g], S, L.X + 8 * g);
                }
                h = host[g];
            }
            o = o & ~(31u << f.Pos) | (uint)h << f.Pos;
        }
        a.Emit(o);
        for (int g = 0; g < 31; g++)
            if (host[g] >= 0 && (writes >> g & 1) != 0) a.Str(host[g], S, L.X + 8 * g);
    }

    private static Field Rd(bool sp = false, bool read = false) => new(0, sp, read, true);

    private static Field Rn(bool sp = false) => new(5, sp, true, false);

    private static readonly Field RmF = new(16, false, true, false);

    private static readonly Field RaF = new(10, false, true, false);

    // ---- exits ---------------------------------------------------------------------

    /// <summary>The label of an exit to kwemu at the current instruction, with nothing of it done.</summary>
    private int ExitHere()
    {
        var a = _a;
        int label = a.NewLabel();
        int k = _exitK >= 0 ? _exitK : _k;
        if (_kstub < 0)
        {
            _kstub = a.NewLabel();
            _cold.Add(new ColdPath(ColdKind.KwemuExit, L1: _kstub, N: _n, P: _pc0));
        }
        _cold.Add(new ColdPath(ColdKind.ToStub, L1: label, L2: _kstub, P: (ulong)k));
        return label;
    }

    /// <summary>Continues at a static pc: a block of the region, or through a link or the jump cache.</summary>
    private void ExitNext(ulong pc, bool end = false)
    {
        var a = _a;
        int j = IndexOf(_blocks, pc);
        if (j >= 0)
        {
            if (!end || j != _bi + 1) a.B(_starts[j]);
            return;
        }
        int i = L.JumpIndex(pc);
        if (s_direct && NativeEmitter.SamePage && pc >> 12 == _blocks[0].Pc >> 12 && AllInPage(_blocks, pc))
        {
            // Into the region's own page: no cell to check (see NativeEmitter.ExitNext). Link
            // points the b at the code, or at the chain through the jump cache if out of reach.
            int toLink = a.NewLabel(), chain = a.NewLabel();
            int b = a.Count;
            a.B(toLink);
            int n = _code.ReserveSite();
            _sites.Add((-1 - chain, b, n));
            _cold.Add(new ColdPath(ColdKind.Link, L1: toLink, L2: chain, L3: i, N: n, P: pc));
            return;
        }
        if (s_direct && !_code.Shared)
        {
            // A direct link (NativeCode.Link): the dispatcher puts the cell of the code for pc in
            // the mov and points the b at that code (or leaves it at the chain through the jump
            // cache, if the code is out of the b's reach).
            int toLink = a.NewLabel(), chain = a.NewLabel();
            int mov = a.Count;
            a.MovFixed(Ip0, (ulong)_code.ZeroCell);
            a.Ldr(T1, Ip0, 0);
            a.Ldr(T0, S, L.Gen);
            a.Eor(T0, T0, T1);
            a.Cbnz(T0, toLink);
            int b = a.Count;
            a.B(chain);
            int n = _code.ReserveSite();
            _sites.Add((mov, b, n));
            _cold.Add(new ColdPath(ColdKind.Link, L1: toLink, L2: chain, L3: i, N: n, P: pc));
            return;
        }
        long slot = _code.NewSlot();
        if (slot == 0)
        {
            a.MovImm(Ip1, pc);
            JumpAt(T2, i);
            Chain(T2);
            return;
        }
        // Linked: the code the slot holds while the page it is in holds (its cell is this flush
        // generation's; code that no longer holds is guarded at its entry).
        _code.ZeroCells(slot, 1);
        int unlinked = a.NewLabel();
        SlotAt(Ip0, slot);
        a.Ldr(T1, Ip0, 8);
        a.Ldr(T1, T1, 0);
        a.Ldr(T0, S, L.Gen);
        a.Eor(T0, T0, T1);
        a.Cbnz(T0, unlinked);
        a.Ldr(T0, Ip0, 0);
        a.Br(T0);
        _cold.Add(new ColdPath(ColdKind.Slot, L1: unlinked, L3: i, P: pc));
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

    /// <summary>Goes to the code of the jump cache entry at e for the pc in x17, if it holds it; else out.</summary>
    private void Chain(int e)
    {
        Check(e);
        _a.Ldr(T0, e, 8);
        _a.Br(T0);
    }

    /// <summary>To the exit unless jump cache entry e holds the pc in x17 and its block is valid.</summary>
    private void Check(int e)
    {
        var a = _a;
        a.Ldr(T0, S, L.Epoch);
        a.Eor(T0, T0, Ip1);
        a.Ldr(T1, e, 0);
        a.Eor(T0, T0, T1);
        a.Cbnz(T0, _toExit);
        a.Ldr(T0, e, 16);
        a.Ldr(T0, T0, 0);
        a.Ldr(T1, S, L.Gen);
        a.Eor(T0, T0, T1);
        a.Cbnz(T0, _toExit);
    }

    /// <summary>Links the slot to the code of jump cache entry e for the pc in x17 and goes there, if it holds it; else out.</summary>
    private void Link(int e, int slot, bool dynamic)
    {
        var a = _a;
        Check(e);
        if (dynamic)
            for (int d = 0; d < 24; d += 8)
            {
                a.Ldr(T0, slot, d);
                a.Str(T0, slot, 24 + d);
            }
        a.Ldr(T0, e, 8);
        a.Str(T0, slot, 0);
        a.Ldr(T1, e, 16);
        a.Str(T1, slot, 8);
        if (dynamic) a.Str(Ip1, slot, 16);
        a.Br(T0);
    }

    /// <summary>Continues at the pc in x17: a return into the region, else through the links or the jump cache (or out).</summary>
    private void ExitDynamic(bool chain = true, bool ret = false)
    {
        var a = _a;
        if (!chain)
        {
            a.B(_toExit);
            return;
        }
        foreach (int j in _returns)
        {
            a.MovImm(T0, _blocks[j].Pc);
            a.Eor(T0, T0, Ip1);
            a.Cbz(T0, _starts[j]);
        }
        if (ret && HostCalls)
        {
            // The return the innermost call kept (CallOut) if it is to it: the host's ret, which
            // its return stack predicts.
            int notTop = a.NewLabel();
            a.Emit(HostCall.LoadPc);
            a.Eor(T0, T0, Ip1);
            a.Cbnz(T0, notTop);
            a.Emit(HostCall.LoadReturn);
            a.Ret();
            a.Bind(notTop);
        }
        long slot = _code.NewSlot(3);
        if (slot == 0)
        {
            Untag();
            JumpEntry(T2);
            Chain(T2);
            return;
        }
        // Two targets remembered, {code, cell, pc} each; a third one replaces the older.
        _code.ZeroCells(slot, 3);
        int second = a.NewLabel(), other = a.NewLabel();
        SlotAt(Ip0, slot);
        a.Ldr(T0, Ip0, 16);
        a.Eor(T0, T0, Ip1);
        a.Cbnz(T0, second);
        a.Ldr(T1, Ip0, 8);
        a.Ldr(T1, T1, 0);
        a.Ldr(T0, S, L.Gen);
        a.Eor(T0, T0, T1);
        a.Cbnz(T0, other);
        a.Ldr(T0, Ip0, 0);
        a.Br(T0);
        ColdAct(() =>
        {
            a.Bind(second);
            a.Ldr(T0, Ip0, 40);
            a.Eor(T0, T0, Ip1);
            a.Cbnz(T0, other);
            a.Ldr(T1, Ip0, 32);
            a.Ldr(T1, T1, 0);
            a.Ldr(T0, S, L.Gen);
            a.Eor(T0, T0, T1);
            a.Cbnz(T0, other);
            a.Ldr(T0, Ip0, 24);
            a.Br(T0);
            a.Bind(other);
            // A tagged target matches no slot (they hold untagged pcs) and is untagged here only.
            Untag();
            JumpEntry(T2);
            Link(T2, Ip0, dynamic: true);
        });
    }

    /// <summary>TBI: the top byte of the branch target in x17 is not part of it (A64.Untag). Uses T0.</summary>
    private void Untag()
    {
        _a.Sbfx(T0, Ip1, 0, 56);
        _a.And(Ip1, Ip1, T0);
    }

    /// <summary>
    /// CSLINUX_BBJIT_HOSTCALL=0: guest calls and returns are jumps only, not also host calls and
    /// returns (<see cref="CallOut"/>).
    /// </summary>
    public static readonly bool HostCalls = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_HOSTCALL") != "0";

    /// <summary>
    /// A guest call returning to ret, as a host one (as NativeEmitter's): a frame {ret, the host
    /// return} on the host stack, pushed by the code a BL goes to, so that a guest return to ret
    /// (ExitDynamic) is the host's RET, which the return stack predicts, to just after the BL,
    /// which pops the frame and goes on at ret. Not deeper than the stack keeps
    /// (<see cref="NativeCode.CallDepth"/>): there, a plain jump. NZCV is left alone (the depth
    /// test is a TBZ).
    /// </summary>
    /// <remarks>
    /// The entry pushes a bottom frame that returns to the exit, and the exit drops them all.
    /// A return goes to the top frame's code only if the guest's return pc is its ret.
    /// Arm64Verifier keeps the forms (<see cref="HostCall"/>).
    /// </remarks>
    private bool CallOut(ulong ret, Action @out)
    {
        if (!HostCalls) return false;
        var a = _a;
        int deep = a.NewLabel(), call = a.NewLabel(), go = a.NewLabel();
        a.Emit(HostCall.LoadLimit);
        a.Emit(HostCall.ReadSp);
        a.Emit(HostCall.Room);
        a.Tbz(T1, 63, go);
        a.B(deep);
        a.Bind(go);
        a.MovFixed(T0, ret);
        a.Bl(call);
        a.Emit(HostCall.Pop);
        ExitNext(ret, end: true);
        ColdAct(() =>
        {
            a.Bind(call);
            a.Emit(HostCall.Push);
            a.Bind(deep);
            @out();
        });
        return true;
    }

    /// <summary>r = the jump cache entry of the pc in x17 (uses x9).</summary>
    private void JumpEntry(int r)
    {
        var a = _a;
        a.Lsr(r, Ip1, 2);
        a.MovImm(T0, L.JumpHash);
        a.Mul(r, r, T0);
        a.Lsr(r, r, 64 - L.JumpBits);
        if (_code.Shared)
        {
            a.MovImm(T0, L.XJump);
            a.Add(T0, S, T0, 0);
        }
        else a.MovImm(T0, (ulong)_jump);
        a.Add(r, T0, r, 5);
    }

    /// <summary>r = the jump cache entry i: this CPU's, past the state, in a shared arena.</summary>
    private void JumpAt(int r, int i)
    {
        if (!_code.Shared)
        {
            _a.MovImm(r, (ulong)(_jump + 32L * i));
            return;
        }
        _a.MovImm(r, (ulong)(L.XJump + 32L * i));
        _a.Add(r, S, r, 0);
    }

    /// <summary>r = the link slot's address: this CPU's copy of it, past the state, in a shared arena.</summary>
    private void SlotAt(int r, long slot)
    {
        if (!_code.Shared)
        {
            _a.MovImm(r, (ulong)slot);
            return;
        }
        _a.MovImm(r, (ulong)(L.Slots + (slot - _code.SlotsBase)));
        _a.Add(r, S, r, 0);
    }

    // ---- instructions --------------------------------------------------------------

    /// <summary>Emits one instruction; true if it ended the block.</summary>
    private bool Insn(Insn i)
    {
        var a = _a;
        uint w = i.W;
        bool sf = Bits(w, 31, 31) == 1;
        int rd = (int)Bits(w, 4, 0);
        switch (i.Op)
        {
            case Op.Nop:
                // With other CPUs on the memory, DMB and DSB order the host's accesses as the guest's.
                if (_code.Smp && A64.Barrier(w) is int kind and > 0) a.Dmb(kind);
                return false;
            case Op.AddSubImm:
            {
                bool s = Bits(w, 29, 29) == 1;
                ReEncode(w, Rd(sp: !s), Rn(sp: true));
                return false;
            }
            case Op.LogicImm:
                ReEncode(w, Rd(sp: Bits(w, 30, 29) != 3), Rn());
                return false;
            case Op.MovWide:
                ReEncode(w, Rd(read: Bits(w, 30, 29) == 3));
                return false;
            case Op.Bitfield:
                ReEncode(w, Rd(read: Bits(w, 30, 29) == 1), Rn());
                return false;
            case Op.Extract:
            case Op.LogicReg:
            case Op.AddSubReg:
            case Op.AddSubCarry:
            case Op.CondSelect:
            case Op.DataProc2:
                ReEncode(w, Rd(), Rn(), RmF);
                return false;
            case Op.AddSubExt:
            {
                bool s = Bits(w, 29, 29) == 1;
                ReEncode(w, Rd(sp: !s), Rn(sp: true), RmF);
                return false;
            }
            case Op.CondCompare:
                if (Bits(w, 11, 11) == 0) ReEncode(w, Rn(), RmF);
                else ReEncode(w, Rn());
                return false;
            case Op.DataProc1:
                ReEncode(w, Rd(), Rn());
                return false;
            case Op.DataProc3:
                ReEncode(w, Rd(), Rn(), RmF, RaF);
                return false;
            case Op.Adr:
            {
                int d = Dst(rd, T0);
                a.MovImm(d, Bits(w, 31, 31) == 1 ? (Pc & ~0xfffUL) + (ulong)i.Off : Pc + (ulong)i.Off);
                if (d == T0) Wr(rd, T0);
                return false;
            }
            case Op.B:
                if (Bits(w, 31, 31) == 1)
                {
                    a.MovImm(Map[30], Pc + 4);
                    ulong target = Pc + (ulong)i.Off;
                    if (CallOut(Pc + 4, () => ExitNext(target))) return true;
                }
                ExitNext(Pc + (ulong)i.Off, end: true);
                return true;
            case Op.BCond:
            case Op.CB:
            case Op.TB:
                return CondBranch(i);
            case Op.BR:
            {
                // TBI: the top byte of a branch target is not part of it (A64.Untag), taken off
                // where a target is looked up (ExitDynamic's cold part).
                int t = R(i.Rn, Ip1);
                if (t != Ip1) a.Mov(Ip1, t);
                if (Bits(w, 24, 21) == 1)
                {
                    a.MovImm(Map[30], Pc + 4);
                    if (CallOut(Pc + 4, () => ExitDynamic())) return true;
                }
                ExitDynamic(ret: Bits(w, 24, 21) == 2);
                return true;
            }
            case Op.Svc:
                a.MovImm(T0, Exit.Syscall);
                a.StrW(T0, S, L.Reason);
                a.MovImm(Ip1, Pc + 4);
                ExitDynamic(chain: false);
                return true;
            case Op.Mrs:
            {
                int d = Dst(i.Rt, T0);
                switch (i.Sys)
                {
                    case 1: a.Ldr(d, S, L.Tpidr); break;
                    case 2: a.MrsNzcv(d); break;
                    case 4:
                        // FPCR: the word 20 bytes before the V registers (SimdFp).
                        a.Ldr(T1, S, L.VRegs);
                        a.SubImm(T1, T1, 20);
                        a.LdrW(d, T1, 0);
                        break;
                    case 5:
                        // CNTVCT_EL0: the counter word - the budget - what the block charged from here on.
                        a.Ldr(T1, S, L.Counter);
                        a.Sub(T1, T1, Budget);
                        a.SubImm(d, T1, _n - _k);
                        break;
                    default: a.MovImm(d, i.Const); break;
                }
                if (d == T0) Wr(i.Rt, T0);
                return false;
            }
            case Op.Msr:
            {
                int t = R(i.Rt, T0);
                if (i.Sys == 1) a.Str(t, S, L.Tpidr);
                else a.MsrNzcv(t);
                return false;
            }
            case Op.DcZva:
            {
                int t = R(i.Rt, T0);
                a.Lsr(Ip1, t, 6);
                a.Lsl(Ip1, Ip1, 6);
                Access(64, true);
                                for (int k = 0; k < 64; k += 16) a.Stp(Arm64.Zr, Arm64.Zr, Ip0, k);
                return false;
            }
            case Op.Simd:
                Simd(i);
                return false;
            case Op.LoadStore:
                if (i.Excl == 1) Exclusive(i);
                else if (i.Excl >= 3) Atomic(i);
                else if (i.Excl == 2 && _code.Smp)
                {
                    // LDAR and STLR as plain accesses between barriers: acquire (no later access
                    // before the load), release (no earlier access after the store), and a store
                    // release not passed by a later load acquire.
                    if (!i.Load) a.Dmb(3);
                    LoadStore(i);
                    a.Dmb(i.Load ? 1 : 3);
                }
                else LoadStore(i);
                return false;
            default:
                throw new InvalidOperationException("arm64: instruction kwemu runs: " + w.ToString("x8"));
        }
    }

    /// <summary>B.cond, CBZ, CBNZ, TBZ and TBNZ.</summary>
    private bool CondBranch(Insn i)
    {
        var a = _a;
        uint w = i.W;
        ulong target = Pc + (ulong)i.Off;
        if (i.Op == Op.BCond && Bits(w, 3, 1) == 7)
        {
            // AL and NV: always.
            if (_k < _n - 1)
            {
                a.AddImm(Budget, Budget, _n - _k - 1);
                ExitNext(target);
                return false;
            }
            ExitNext(target, end: true);
            return true;
        }
        int r = i.Op == Op.BCond ? -1 : R(i.Rt, T2);
        bool x = Bits(w, 31, 31) == 1;
        int bit = (int)(Bits(w, 31, 31) << 5 | Bits(w, 23, 19));
        // Branches to label when the condition is (taken) or is not.
        void Branch(bool taken, int label)
        {
            bool one = Bits(w, 24, 24) == 1; // CBNZ, TBNZ
            switch (i.Op)
            {
                case Op.BCond:
                    a.BCond((int)Bits(w, 3, 0) ^ (taken ? 0 : 1), label);
                    break;
                case Op.CB:
                    if (one == taken) a.Cbnz(r, label, x);
                    else a.Cbz(r, label, x);
                    break;
                default:
                    if (one == taken) a.Tbnz(r, bit, label);
                    else a.Tbz(r, bit, label);
                    break;
            }
        }
        int inRegion = IndexOf(_blocks, target);
        int notTaken = a.NewLabel();
        if (_k == _n - 1 && inRegion >= 0)
        {
            if (i.Op == Op.TB)
            {
                // TBZ reaches 32 KiB: over an unconditional branch.
                Branch(false, notTaken);
                a.B(_starts[inRegion]);
            }
            else
            {
                Branch(true, _starts[inRegion]);
            }
            a.Bind(notTaken);
            ExitNext(Pc + 4, end: true);
            return true;
        }
        Branch(false, notTaken);
        if (_k < _n - 1)
        {
            // In an exclusive sequence (Translate): taken, it leaves the block here.
            a.AddImm(Budget, Budget, _n - _k - 1);
            ExitNext(target);
            a.Bind(notTaken);
            return false;
        }
        ExitNext(target);
        a.Bind(notTaken);
        ExitNext(Pc + 4, end: true);
        return true;
    }

    // ---- memory --------------------------------------------------------------------

    /// <summary>
    /// x16 = the host address of the access of bytes at the guest address in x17, through the TLB
    /// (the page's host address plus the offset in it); or leaves the block for kwemu to run the
    /// instruction. Uses x9-x11. split: x16 the page's host address and x10 the offset in it, for
    /// a load or store at [x16, x10] (one instruction fewer).
    /// </summary>
    private void Access(int bytes, bool write, bool split = false, int addr = Ip1)
    {
        Tlb(bytes, write, ExitHere(), addr);
        if (!split) _a.Add(Ip0, Ip0, T1);
    }

    /// <summary>The register LoadStore's address is in (x17, or the base's host register).</summary>
    private int _addr = Ip1;

    /// <summary>CSLINUX_BBJIT_BASEADDR=0: a load or store at its base's address moves the base to x17 first.</summary>
    private static readonly bool s_baseAddr = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_BASEADDR") != "0";

    /// <summary>
    /// x16 = the page's host address and x10 the offset in it, through the TLB (write: the write
    /// entries), or to exit for kwemu. Uses x9-x11.
    /// </summary>
    private void Tlb(int bytes, bool write, int exit, int addr = Ip1)
    {
        var a = _a;
        int h = write ? 16 : 0;
        int miss = a.NewLabel(), hit = a.NewLabel();
        a.Ubfx(Ip0, addr, 12, L.TlbBits);
        a.Add(Ip0, S, Ip0, 5);
        a.Ldr(T1, Ip0, L.Tlb + h);
        // The tag against the page of the access's last byte.
        if (bytes > 1)
        {
            a.AddImm(T2, addr, bytes - 1);
            a.EorLsr(T1, T1, T2, 12);
        }
        else
        {
            a.EorLsr(T1, T1, addr, 12);
        }
        a.Cbnz(T1, miss);
        a.Ldr(Ip0, Ip0, L.Tlb + h + 8);
        a.Ubfx(T1, addr, 0, 12);
        // The miss stub returns the page and the offset apart, as a hit has them.
        a.Bind(hit);
        _cold.Add(new ColdPath(ColdKind.Miss, L1: miss, L2: hit, L3: exit, N: bytes | (write ? 1 << 16 : 0) | addr << 24, Flag: bytes > 1));
    }

    /// <summary>x17 = the base register (sp at 31).</summary>
    private void Base(int rn) => _a.Mov(Ip1, R(rn, Ip1, sp: true));

    /// <summary>x17 += a constant.</summary>
    private void AddConst(long imm)
    {
        if (imm == 0) return;
        if (imm is > -4096 and < 4096) _a.AddImm(Ip1, Ip1, (int)imm);
        else
        {
            _a.MovImm(T0, (ulong)imm);
            _a.Add(Ip1, Ip1, T0);
        }
    }

    private void LoadStore(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        if (_k <= _groupEnd)
        {
            Member(i);
            return;
        }
        // The address's register: x17, or the base's own host register where the address is the
        // base (no move; the miss path moves it to x17, a post-index write-back adds from it).
        int addr = Ip1;
        bool sameReg = i.Load && (i.Rt == i.Rn || i.Pair && i.Rt2 == i.Rn);
        switch (i.Mode)
        {
            case Mode.Literal:
                a.MovImm(Ip1, Pc + (ulong)i.Off);
                break;
            case Mode.Post:
                if (s_baseAddr && !sameReg && !i.PostRm && R(i.Rn, Ip1, sp: true) is var pb && pb != Ip1) addr = pb;
                else Base(i.Rn);
                break;
            case Mode.Reg:
            {
                int m = R(i.Rm, T0);
                int b = R(i.Rn, Ip1, sp: true);
                a.AddExt(Ip1, b, m, i.Option, i.Amount);
                break;
            }
            default:
                if (i.Imm is > -4096 and < 4096 and not 0)
                {
                    // One add from the base's register, not a move and an add.
                    _a.AddImm(Ip1, R(i.Rn, Ip1, sp: true), (int)i.Imm);
                    break;
                }
                if (s_baseAddr && i.Imm == 0 && R(i.Rn, Ip1, sp: true) is var b0 && b0 != Ip1)
                {
                    addr = b0;
                    break;
                }
                Base(i.Rn);
                AddConst(i.Imm);
                break;
        }
        bool split = i.Regs == 1 && i.Selem == 0;
        _addr = addr;
        if (Group(i, out int end, out int lo, out int hi))
        {
            First(i, end, lo, hi, addr);
            return;
        }
        Access(i.Regs * bytes, !i.Load, split, addr);
        if (i.Simd)
        {
            a.Ldr(T0, S, L.VRegs);
            const int v = 16;
            if (i.Selem != 0)
            {
                // Interleaved or single-lane: element by element through T2.
                int log = System.Numerics.BitOperations.Log2((uint)i.Esize);
                foreach (var (_, voff, moff) in A64.StructMoves(i))
                {
                    if (i.Load)
                    {
                        a.LdSt(log, 1, T2, Ip0, moff);
                        a.LdSt(log, 0, T2, T0, voff);
                    }
                    else
                    {
                        a.LdSt(log, 1, T2, T0, voff);
                        a.LdSt(log, 0, T2, Ip0, moff);
                    }
                }
                if (A64.ZeroUpper(i))
                    for (int k = 0; k < i.Regs; k++) a.LdSt(3, 0, Arm64.Zr, T0, 16 * i.Reg(k) + 8);
            }
            else if (!split)
            {
                for (int k = 0; k < i.Regs; k++)
                {
                    int r = i.Reg(k);
                    if (i.Load)
                    {
                        a.LdSt(i.Size, 1, v, Ip0, k * bytes, true);
                        a.StrQ(v, T0, 16 * r);
                    }
                    else
                    {
                        a.LdrQ(v, T0, 16 * r);
                        a.LdSt(i.Size, 0, v, Ip0, k * bytes, true);
                    }
                }
            }
            else if (i.Load)
            {
                a.LdStReg(i.Size, 1, v, Ip0, T1, true);
                a.StrQ(v, T0, 16 * i.Rt);
            }
            else
            {
                a.LdrQ(v, T0, 16 * i.Rt);
                a.LdStReg(i.Size, 0, v, Ip0, T1, true);
            }
            WriteBack(i);
            return;
        }
        int opc = !i.Load ? 0 : i.Sext == 0 ? 1 : i.Sext == 64 ? 2 : 3;
        if (i.Pair)
        {
                        if (i.Load)
            {
                int d1 = i.Rt == 31 ? Arm64.Zr : Dst(i.Rt, T2), d2 = i.Rt2 == 31 ? Arm64.Zr : Dst(i.Rt2, T1);
                a.LdSt(i.Size, opc, d1, Ip0, 0);
                a.LdSt(i.Size, opc, d2, Ip0, bytes);
                if (d1 == T2) Wr(i.Rt, T2);
                if (d2 == T1) Wr(i.Rt2, T1);
            }
            else
            {
                a.LdSt(i.Size, 0, R(i.Rt, T2), Ip0, 0);
                a.LdSt(i.Size, 0, R(i.Rt2, T1), Ip0, bytes);
            }
        }
        else if (i.Load)
        {
            int d = i.Rt == 31 ? Arm64.Zr : Dst(i.Rt, T2);
            if (split) a.LdStReg(i.Size, opc, d, Ip0, T1);
            else a.LdSt(i.Size, opc, d, Ip0, 0);
            if (d == T2) Wr(i.Rt, T2);
        }
        else if (split)
        {
            a.LdStReg(i.Size, 0, R(i.Rt, T2), Ip0, T1);
        }
        else
        {
            a.LdSt(i.Size, 0, R(i.Rt, T2), Ip0, 0);
        }
        WriteBack(i);
    }

    // ---- accesses that share a lookup ---------------------------------------------------

    /// <summary>
    /// The last instruction of the group of accesses being emitted (-1: none): loads, or stores,
    /// of general registers one after another in a block, through one base register that none of
    /// them writes but the last, within <see cref="A64.MaxGroupSpan"/> bytes. The first looks its own
    /// bytes up and tests that the group's all lie in the page it found (else it runs alone and
    /// the block is left after it, for the code at the next instruction); the others take their
    /// offsets in that page from the base register, with no look-up.
    /// </summary>
    private int _groupEnd = -1;

    /// <summary>Whether the access at _k starts a group (<see cref="A64.Group"/>).</summary>
    private bool Group(Insn i, out int end, out int lo, out int hi)
    {
        end = -1;
        lo = hi = 0;
        return _exK < 0 && A64.Group(_insns, _k, out end, out lo, out hi);
    }

    /// <summary>The group's first access (its address in x17): its own look-up, then the test that the group lies in its page.</summary>
    private void First(Insn i, int end, int lo, int hi, int addr)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        Tlb(i.Regs * bytes, !i.Load, ExitHere(), addr);
        // x16 the page, x10 the offset of the first's address in it: the group's bytes run from
        // offset + lo to offset + hi, at most 1 KiB past either end of the page.
        int alone = a.NewLabel();
        if (_outs.Count == 0) _outsFrom = a.Count;
        int o = a.NewLabel();
        a.AddImm(T2, T1, hi - 1);
        a.Tbnz(T2, 12, o);
        _outs.Add((o, alone));
        if (lo < 0)
        {
            o = a.NewLabel();
            a.SubImm(T2, T1, -lo);
            a.Tbnz(T2, 63, o);
            _outs.Add((o, alone));
        }
        Alone(i);
        WriteBack(i);
        _groupEnd = end;
        int left = _n - _k - 1;
        ulong next = Pc + 4;
        ColdAct(() =>
        {
            // On two pages: the first alone, then the code at the next instruction.
            a.Bind(alone);
            Alone(i);
            _addr = addr;
            WriteBack(i);
            a.AddImm(Budget, Budget, left);
            ExitNext(next);
        });
    }

    /// <summary>A plain access at the page in x16 plus the offset in x10, x16 kept (a pair through x9).</summary>
    private void Alone(Insn i)
    {
        var a = _a;
        int bytes = 1 << i.Size;
        int opc = !i.Load ? 0 : i.Sext == 0 ? 1 : i.Sext == 64 ? 2 : 3;
        if (i.Pair)
        {
            a.Add(T0, Ip0, T1);
            Pair(i, opc, bytes, T0);
        }
        else if (i.Load)
        {
            int d = i.Rt == 31 ? Arm64.Zr : Dst(i.Rt, T2);
            a.LdStReg(i.Size, opc, d, Ip0, T1);
            if (d == T2) Wr(i.Rt, T2);
        }
        else
        {
            a.LdStReg(i.Size, 0, R(i.Rt, T2), Ip0, T1);
        }
    }

    /// <summary>A pair at host address h (x10 and x11 its scratch registers).</summary>
    private void Pair(Insn i, int opc, int bytes, int h)
    {
        var a = _a;
        if (i.Load)
        {
            int d1 = i.Rt == 31 ? Arm64.Zr : Dst(i.Rt, T2), d2 = i.Rt2 == 31 ? Arm64.Zr : Dst(i.Rt2, T1);
            a.LdSt(i.Size, opc, d1, h, 0);
            a.LdSt(i.Size, opc, d2, h, bytes);
            if (d1 == T2) Wr(i.Rt, T2);
            if (d2 == T1) Wr(i.Rt2, T1);
        }
        else
        {
            a.LdSt(i.Size, 0, R(i.Rt, T2), h, 0);
            a.LdSt(i.Size, 0, R(i.Rt2, T1), h, bytes);
        }
    }

    /// <summary>An access after a group's first: its offset in the page the first found (x16), from the base register.</summary>
    private void Member(Insn i)
    {
        var a = _a;
        int b = R(i.Rn, Ip1, sp: true), at = Ip1;
        if (i.Imm is > -4096 and < 4096 and not 0) a.AddImm(Ip1, b, (int)i.Imm);
        else if (i.Imm == 0) at = b;
        else
        {
            if (b != Ip1) a.Mov(Ip1, b);
            AddConst(i.Imm);
        }
        // In the page whatever the base holds (Spectre variant 1): the first's test put it there.
        a.Ubfx(T1, at, 0, 12);
        Alone(i);
        if (_k == _groupEnd) _groupEnd = -1;
    }

    private void WriteBack(Insn i)
    {
        if (i.Mode == Mode.Pre)
        {
            Wr(i.Rn, Ip1, true);
        }
        else if (i.PostRm)
        {
            _a.Add(Ip1, Ip1, R(i.Rm, T0));
            Wr(i.Rn, Ip1, true);
        }
        else if (i.Mode == Mode.Post)
        {
            if (_addr != Ip1 && i.Imm is > -4096 and < 4096)
            {
                // The base's own register: added to in place.
                _a.AddImm(_addr, _addr, (int)i.Imm);
                return;
            }
            if (_addr != Ip1) _a.Mov(Ip1, _addr);
            AddConst(i.Imm);
            Wr(i.Rn, Ip1, true);
        }
    }

    /// <summary>x17 = the base; to kwemu if it is not aligned to bytes.</summary>
    private void Aligned(int rn, int size)
    {
        Base(rn);
        if (size > 0)
        {
            _a.Ubfx(T0, Ip1, 0, size);
            _a.Cbnz(T0, ExitHere());
        }
    }

    /// <summary>LDXR and STXR with the translated code's own monitor (as the x64 code's): the store a compare and swap.</summary>
    private void Exclusive(Insn i)
    {
        var a = _a;
        int size = i.Size;
        if (i.Load) _exK = _k;
        else _exitK = _exK;
        Aligned(i.Rn, size);
        if (i.Load)
        {
            Access(1 << size, false);
                        a.LdSt(size, 1, T0, Ip0, 0);
            a.Str(Ip1, S, L.ExAddr);
            a.Str(T0, S, L.ExVal);
            Wr(i.Rt, T0);
            return;
        }
        a.Ldr(T0, S, L.ExAddr);
        a.Eor(T0, T0, Ip1);
        a.Cbnz(T0, ExitHere());
        Access(1 << size, true);
                int src = R(i.Rt, T2);
        a.Ldr(T1, S, L.ExVal);
        int again = a.NewLabel(), fail = a.NewLabel(), done = a.NewLabel();
        a.Bind(again);
        a.Ldaxr(size, T0, Ip0);
        a.Eor(T0, T0, T1);
        a.Cbnz(T0, fail);
        a.Stlxr(size, T0, src, Ip0);
        a.Cbnz(T0, again, false);
        Wr(i.Rs, Arm64.Zr);
        a.B(done);
        a.Bind(fail);
        a.Clrex();
        a.MovImm(T0, 1);
        Wr(i.Rs, T0);
        a.Bind(done);
        a.MovImm(T0, ulong.MaxValue);
        a.Str(T0, S, L.ExAddr);
        _exitK = _exK = -1;
    }

    /// <summary>
    /// CAS and the LSE atomics, as exclusive loops (any host), with a barrier after the fully ordered
    /// forms on SMP (<see cref="FullBarrier"/>): a misaligned address goes to kwemu.
    /// </summary>
    private void Atomic(Insn i)
    {
        var a = _a;
        int size = i.Size;
        Aligned(i.Rn, size);
        Access(1 << size, true);
                int again = a.NewLabel();
        if (i.Excl == 3)
        {
            int cmp = R(i.Rs, T1);
            if (size < 3)
            {
                a.Ubfx(T1, cmp, 0, 8 << size);
                cmp = T1;
            }
            int nv = R(i.Rt, T2);
            int miss = a.NewLabel(), done = a.NewLabel();
            a.Bind(again);
            a.Ldaxr(size, T0, Ip0);
            a.Eor(Ip1, T0, cmp);
            a.Cbnz(Ip1, miss);
            a.Stlxr(size, Ip1, nv, Ip0);
            a.Cbnz(Ip1, again, false);
            a.B(done);
            a.Bind(miss);
            a.Clrex();
            a.Bind(done);
            FullBarrier(i);
            Wr(i.Rs, T0);
            return;
        }
        int s = R(i.Rs, T1);
        bool minMax = i.Mode2 is >= 4 and <= 7, signed = i.Mode2 is 4 or 5;
        if (minMax && size < 2)
        {
            // Compared as 64 bits: the operand's low bytes extended (and, in the loop, the old value's).
            if (signed) a.Sbfx(T1, s, 0, 8 << size);
            else a.Ubfx(T1, s, 0, 8 << size);
            s = T1;
        }
        a.Bind(again);
        a.Ldaxr(size, T0, Ip0);
        int val = Ip1;
        switch (i.Mode2)
        {
            case 0: a.Add(Ip1, T0, s); break;
            case 1: a.Bic(Ip1, T0, s); break;
            case 2: a.Eor(Ip1, T0, s); break;
            case 3: a.Orr(Ip1, T0, s); break;
            case >= 4 and <= 7:
            {
                // The host's NZCV is the guest's: kept in T2 around the comparison.
                int old = T0;
                if (signed && size < 2)
                {
                    a.Sbfx(Ip1, T0, 0, 8 << size);
                    old = Ip1;
                }
                a.MrsNzcv(T2);
                a.Cmp(old, s, size == 3 || size < 2);
                a.Csel(Ip1, old, s, i.Mode2 switch { 4 => 12, 5 => 11, 6 => 8, _ => 3 }); // gt, lt, hi, lo
                a.MsrNzcv(T2);
                break;
            }
            default: val = s; break;
        }
        a.Stlxr(size, T2, val, Ip0);
        a.Cbnz(T2, again, false);
        FullBarrier(i);
        Wr(i.Rt, T0);
    }

    /// <summary>
    /// With other CPUs on the memory, a DMB ISH after the loop of an acquire-and-release atomic
    /// (CASAL, LDADDAL, SWPAL, ...): the guest's atomic orders a later load after an earlier store, which
    /// LDAXR/STLXR alone does not (the load may pass the store in the loop's STLXR). Guests count on it:
    /// .NET's Interlocked and glibc's locks are such atomics with no barrier of their own.
    /// </summary>
    private void FullBarrier(Insn i)
    {
        if (_code.Smp && A64.FullyOrdered(i.W)) _a.Dmb(3);
    }

    // ---- SIMD and floating point --------------------------------------------------

    private void Simd(Insn i)
    {
        var a = _a;
        uint w = i.W;
        if (i.Sop == SimdOp.Helper)
        {
            if (i.Hop == Hop.Crc && NativeSimd)
            {
                ReEncode(w, Rd(), Rn(), RmF);
                return;
            }
            if (!NativeSimd || HelperAlways(i))
            {
                Helper(i);
                return;
            }
        }
        int rd = (int)(w & 31), rn = (int)Bits(w, 9, 5);
        uint load = SimdShape(i, out bool rnX, out bool rdX, out bool flagsOnly, out bool fpcr);
        if (fpcr)
        {
            // Floating point other than round to nearest, no flush to zero, no default NaN: kwemu.
            a.Ldr(T0, S, L.VRegs);
            a.SubImm(T1, T0, 20);
            a.LdrW(T1, T1, 0);
            a.Ubfx(T1, T1, 22, 5);
            a.Cbnz(T1, ExitHere(), false);
        }
        a.Ldr(T0, S, L.VRegs);
        for (int v = 0; v < 32; v++)
            if ((load >> v & 1) != 0) a.LdrQ(v, T0, 16 * v);
        uint o = w;
        int xd = -1;
        if (rnX) o = o & ~(31u << 5) | (uint)R(rn, T1) << 5;
        if (rdX)
        {
            xd = rd == 31 ? Arm64.Zr : Dst(rd, T2);
            o = o & ~31u | (uint)xd;
        }
        a.Emit(o);
        if (rdX)
        {
            if (xd == T2) Wr(rd, T2);
        }
        else if (!flagsOnly)
        {
            a.StrQ(rd, T0, 16 * rd);
        }
    }

    /// <summary>
    /// What a SIMD or floating point instruction the host runs reads: the V registers (more than it
    /// does is harmless; host Vn is guest Vn), whether its Rn or Rd field is a general register,
    /// whether it writes only the flags, and whether it depends on FPCR (kwemu runs it unless FPCR is
    /// the default). <see cref="Arm64Verifier"/> checks the code against the same.
    /// </summary>
    internal static uint SimdShape(in Insn i, out bool rnX, out bool rdX, out bool flagsOnly, out bool fpcr)
    {
        uint w = i.W;
        int rd = (int)(w & 31), rn = (int)Bits(w, 9, 5), rm = (int)Bits(w, 20, 16);
        rnX = rdX = flagsOnly = fpcr = false;
        switch (i.Sop)
        {
            case SimdOp.DupGen or SimdOp.InsGen or SimdOp.FmovTo:
                rnX = true;
                break;
            case SimdOp.Umov or SimdOp.FmovFrom:
                rdX = true;
                break;
            case SimdOp.Helper:
                switch (i.Hop)
                {
                    case Hop.Copy when Bits(w, 29, 29) == 0:
                    {
                        uint imm4 = Bits(w, 14, 11);
                        rnX = imm4 is 1 or 3;
                        rdX = imm4 is 5 or 7;
                        break;
                    }
                    case Hop.FpInt:
                        rnX = Bits(w, 18, 16) is 2 or 3 or 7;
                        rdX = !rnX;
                        break;
                    case Hop.FpFixed:
                        rnX = Bits(w, 18, 16) is 2 or 3;
                        rdX = !rnX;
                        break;
                    case Hop.FpCompare or Hop.FpCondCompare:
                        flagsOnly = true;
                        break;
                }
                fpcr = i.Hop is not (Hop.Copy or Hop.Permute or Hop.Ext or Hop.Table or Hop.Aes or Hop.Sha3 or Hop.Sha2 or Hop.Sha512);
                break;
        }
        uint load = 0;
        if (!rdX && !flagsOnly) load |= 1u << rd;
        if (!rnX)
        {
            load |= 1u << rn;
            if (i.Sop == SimdOp.Helper && i.Hop == Hop.Table)
                for (int k = 1; k < 4; k++) load |= 1u << ((rn + k) & 31);
        }
        if (!rdX && !rnX || i.Sop == SimdOp.Helper)
        {
            load |= 1u << rm | 1u << (rm & 15);
            if (i.Sop == SimdOp.Helper && i.Hop == Hop.FpDp3) load |= 1u << (int)Bits(w, 14, 10);
        }
        if (flagsOnly) load |= 1u << rd;
        return load;
    }

    /// <summary>An instruction <see cref="SimdFp"/> runs, through the helper stub (as the x64 code's).</summary>
    private void Helper(Insn i)
    {
        var a = _a;
        for (int r = 0; r < 31; r++)
            if ((i.XRead >> r & 1) != 0 && Mapped(r)) a.Str(Map[r], S, L.X + 8 * r);
        int exit = ExitHere();
        a.MovImm(T0, (ulong)i.Hop << 32 | i.W);
        a.Ldr(T1, S, L.A64Helper);
        a.Blr(T1);
        a.Cbnz(Ip0, exit, false);
        if (i.XWrite >= 0 && Mapped(i.XWrite)) a.Ldr(Map[i.XWrite], S, L.X + 8 * i.XWrite);
    }
}

/// <summary>
/// The words of the guest call form (<see cref="Arm64Emitter"/>'s CallOut and returns), the only
/// ones that name sp or x30 in translated code: Arm64Verifier allows them only as these.
/// </summary>
internal static class HostCall
{
    /// <summary>ldr x10, [x28, HostLimit]; add x11, sp, #0; sub x10, x11, x10 (then TBZ x10, #63).</summary>
    public static readonly uint LoadLimit = Word(a => a.Ldr(10, Arm64Emitter.S, StateLayout.HostLimit)),
        ReadSp = Word(a => a.AddImm(11, 31, 0)),
        Room = Word(a => a.Sub(10, 11, 10)),
        /// <summary>stp x9, x30, [sp, #-16]!: the frame {return pc, host return}, at a BL's target only.</summary>
        Push = Word(a => a.StpPre(9, 30, 31, -16)),
        /// <summary>add sp, sp, #16: just after a BL only.</summary>
        Pop = Word(a => a.AddImm(31, 31, 16)),
        /// <summary>ldr x9, [sp]: the top frame's return pc.</summary>
        LoadPc = Word(a => a.Ldr(9, 31, 0)),
        /// <summary>ldr x30, [sp, #8]: the top frame's host return, just before a RET only.</summary>
        LoadReturn = Word(a => a.Ldr(30, 31, 8));

    public const uint Ret = 0xd65f03c0;

    private static uint Word(Action<Arm64> f)
    {
        var a = new Arm64();
        f(a);
        return a.Words[0];
    }
}
