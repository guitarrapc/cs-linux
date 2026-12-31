using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Executable memory for <see cref="NativeEmitter"/>'s code (x64 Linux and Windows), and the stubs that code
/// shares: the entry from the dispatcher, the exit back to it, and the one that makes NZCV of the
/// flags in the state.
/// </summary>
/// <remarks>
/// Translated code runs with the state in r15 (the instruction budget in it), the guest registers
/// of <see cref="Map"/> in host registers and the others in the state, and rax, rcx, rdx and r11
/// free; a region keeps the guest registers it uses most in those of <see cref="Pool"/> (if any)
/// while it runs (loaded on entry, stored on every way out). The entry stub
/// saves the host's callee-saved registers, loads the mapped ones and the budget and jumps to the
/// code; the exit stub stores them and returns rax (the guest pc to go on at) to the dispatcher. The code is copied in once and
/// never written again until the arena is emptied (with every translation).
/// </remarks>
internal sealed unsafe class NativeCode : IDisposable
{
    private static readonly R[] s_hosts = [R.R12, R.R10, R.Rbx, R.Rbp, R.R13, R.Rsi, R.Rdi, R.R8, R.R9, R.R14];

    /// <summary>
    /// The guest registers kept in a host register everywhere (sp, the link register, the first
    /// argument/result registers, the first callee-saved ones, the frame pointer, and x8, which
    /// .NET's code names most): code passes
    /// them across regions so often that storing and reloading pooled ones at each handoff cost more
    /// than a pool gave. A loop borrows the host register of one it names little instead.
    /// </summary>
    private static readonly int[] s_fixed = [31, 30, 0, 1, 2, 3, 19, 20, 29, 8];

    /// <summary>The host register of each guest register (31: sp) kept in one everywhere, else none (Rsp).</summary>
    public static readonly R[] Map = MakeMap();

    /// <summary>The host registers each region gives to the guest registers it uses most (loaded on entry, stored on exit).</summary>
    public static readonly R[] Pool = MakePool();

    private static R[] MakePool() => s_hosts[s_fixed.Length..];

    private static R[] MakeMap()
    {
        var map = new R[32];
        Array.Fill(map, R.Rsp);
        for (int i = 0; i < s_fixed.Length; i++) map[s_fixed[i]] = s_hosts[i];
        return map;
    }

    /// <summary>
    /// Whether this host runs the code: Linux or Windows on x64 with LZCNT, or Linux, Windows or macOS on arm64 (<see cref="Arm64Emitter"/>).
    /// On macOS only under NativeAOT: CoreCLR keeps its own JIT code in MAP_JIT memory too, so the
    /// arena's write toggle (pthread_jit_write_protect_np) takes the execute right from the very
    /// managed code that made the call, which faults on return. CoreCLR runs the IL back end there.
    /// And only where threads can switch MAP_JIT memory between writable and executable
    /// (<see cref="MacJitWriteProtectSupported"/>): macOS virtual machines, such as CI's runners,
    /// say they cannot, and there the arena would be writable and executable at once; the guest
    /// CPU interprets instead (go-linux's BasicBlockJIT keeps mprotect there).
    /// </summary>
    public static bool Supported => WhyNot() is null;

    /// <summary>Why this host does not run the code (<see cref="Supported"/>), or null where it does.</summary>
    public static HostFeatureLack? WhyNot()
    {
        if (IsArm64)
        {
            if (OperatingSystem.IsMacOS())
            {
                if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled) return s_macRuntime;
                if (!MacJitWriteProtectSupported) return s_macVm;
            }
            else if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return s_noBackEnd;
        }
        else if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) || RuntimeInformation.ProcessArchitecture != Architecture.X64) return s_noBackEnd;
        else if (!HasLzcnt) return s_noLzcnt;
        return Environment.GetEnvironmentVariable("CSLINUX_BBJIT_NATIVE") == "0" ? s_turnedOff : null;
    }

    private static readonly HostFeatureLack
        s_macRuntime = HostFeatureLack.Unavailable("machine code needs a NativeAOT build on macOS"),
        s_macVm = HostFeatureLack.Unavailable("this Mac cannot switch memory between writable and executable (a virtual machine?)"),
        s_noBackEnd = HostFeatureLack.NotImplemented($"cs-linux makes no machine code on {(OperatingSystem.IsMacOS() ? "macOS" : RuntimeInformation.OSDescription)} on {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}"),
        s_noLzcnt = HostFeatureLack.Unavailable("the processor has no LZCNT instruction"),
        s_turnedOff = HostFeatureLack.NeedsSetup("CSLINUX_BBJIT_NATIVE=0 turns machine code off", "unset CSLINUX_BBJIT_NATIVE");

    /// <summary>
    /// macOS: this machine's threads can switch MAP_JIT memory between writable and executable
    /// (pthread_jit_write_protect_supported_np). Asked once.
    /// </summary>
    private static bool MacJitWriteProtectSupported => s_macJitWriteProtect.Value;

    private static readonly Lazy<bool> s_macJitWriteProtect = new(() =>
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try { return PthreadJitWriteProtectSupported() != 0; }
        catch (EntryPointNotFoundException) { return false; }
    });

    /// <summary>The host is arm64: the code is <see cref="Arm64Emitter"/>'s.</summary>
    public static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>
    /// The CPU has LZCNT, which the emitted code uses. Asked of CPUID rather than
    /// <c>Lzcnt.X64.IsSupported</c>: a NativeAOT build targets a baseline without it and reports
    /// false whatever the CPU, while the emitted code only needs the CPU to have it.
    /// </summary>
    private static bool HasLzcnt
    {
        get
        {
            if (Lzcnt.X64.IsSupported) return true;
            if (!X86Base.IsSupported) return false;
            if ((uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax < 0x80000001) return false;
            return (X86Base.CpuId(unchecked((int)0x80000001), 0).Ecx & (1 << 5)) != 0; // ABM: LZCNT
        }
    }

    /// <summary>The host's calling convention is Win64 (arguments in rcx, rdx, r8; rsi and rdi callee-saved; 32 bytes of shadow space).</summary>
    private static readonly bool s_win64 = OperatingSystem.IsWindows();

    /// <summary>
    /// The arena's size by default (<see cref="MachineConfig.JitCodeBytes"/>): 1 GiB, so that `dotnet new` plus `dotnet build` (about 500 MB of code) fit
    /// without a reset that throws away every translation (arm64's 512 MB filled during the build).
    /// On arm64 a link whose target is more than 128 MiB away stays at the chain (<see cref="FarLinks"/>).
    /// </summary>
    public const long DefaultSize = 1L << 30;

    /// <summary>The least and the most: links reach across the arena in 32 bits.</summary>
    public const long MinSize = 64L << 20, MaxSize = 1L << 30;

    /// <summary>CSLINUX_BBJIT_ARENA_MB: a size (MiB) in place of every machine's, for tests of a full arena.</summary>
    private static readonly long s_size =
        long.TryParse(Environment.GetEnvironmentVariable("CSLINUX_BBJIT_ARENA_MB"), out long mb) && mb is >= MinSize >> 20 and <= MaxSize >> 20 ? mb << 20 : 0;

    /// <summary>The bytes of an arena for a machine that asks for this many.</summary>
    public static long SizeFor(long asked) => s_size != 0 ? s_size : asked;

    /// <summary>The arena's bytes.</summary>
    private readonly nuint ArenaSize;
    /// <summary>Windows: the arena is reserved whole and committed in steps of this many bytes as code fills it.</summary>
    private const int CommitStep = 16 << 20;
    /// <summary>The arena where code runs (read-execute) and where it is written (read-write).</summary>
    private readonly byte* _arena, _write;
    private int _used, _stubsEnd, _committed;

    /// <summary>
    /// x64: the cold parts of regions (<see cref="X64.Split"/>) fill the arena from here up, the hot
    /// parts (and the stubs) from the start; about 3 bytes of 8 are hot.
    /// </summary>
    private readonly int ColdStart;

    private int _coldUsed, _coldCommitted;
    /// <summary>The links of the code's exits: {target code, link generation} each (data, apart from the code).</summary>
    private readonly ulong* _slots = (ulong*)NativeMemory.AllocZeroed(SlotCount * 16);
    private int _slotsUsed;
    public const int SlotCount = 1 << 22;

    /// <summary>Entry: ulong (nint state, nint code).</summary>
    public nint Entry { get; }
    /// <summary>Where code jumps with rax the next pc (the reason in the state).</summary>
    public long Exit { get; }
    /// <summary>A call target: NZCV of the state's lazy flags into Nzcv (FlagKind 0); uses rax, rcx, rdx, r11.</summary>
    public long Flags { get; }
    /// <summary>The TLB miss call: nint (nint state, ulong va, int info).</summary>
    public long Miss { get; }
    /// <summary>
    /// The TLB miss stubs, for reads ([0]) and writes ([1]): called with rax the guest address, rcx
    /// and rdx as the inline look-up left them (the set's offset, the page's tag) and r11d the
    /// access's info; return rdx the host address, or 0 for an exit. Use rcx and r11.
    /// </summary>
    public long[] MissStub { get; } = new long[2];

    /// <summary>
    /// The <see cref="SimdFp"/> stub: called with r11 = group &lt;&lt; 32 | instruction word, the
    /// registers it reads in the state; returns eax 0, or 1 for kwemu to run it. Uses rcx, rdx, r11.
    /// </summary>
    public long HelperStub { get; }

    /// <summary>The code orders its memory accesses for other CPUs on the same memory (an SMP machine's): DMB, DSB, LDAR and STLR.</summary>
    public bool Smp { get; init; }

    /// <summary>
    /// The arena of every CPU of an SMP guest (CSLINUX_BBJIT_ARENA=cpu turns it off): its code names no
    /// CPU's tables, it reaches each one's jump cache and link slots past the state
    /// (<see cref="L.XJump"/>, <see cref="L.Slots"/>) and links directly only within a page.
    /// </summary>
    public bool Shared { get; init; }

    public NativeCode(long miss, long helper, long size = DefaultSize, long fail = 0)
    {
        ArenaSize = (nuint)size;
        _coldUsed = _coldCommitted = ColdStart = IsArm64 ? (int)ArenaSize : (int)(ArenaSize / 8 * 3);
        long slots = (long)_slots, slotsEnd = (long)(_slots + 2 * SlotCount), zero = (long)_zeroCell;
        _verifier = new(() => new Arm64Verifier(slots, slotsEnd, zero));
        _x64Check = new(() => new X64Verifier(slots, slotsEnd, zero));
        if (s_win64)
        {
            // A section of reserved pages, committed as code fills it.
            nint h = CreateFileMapping(-1, 0, PageExecuteReadWrite | SecReserve, (uint)((ulong)ArenaSize >> 32), (uint)ArenaSize, 0);
            if (h == 0) throw new InvalidOperationException($"bbjit: CreateFileMapping failed ({Marshal.GetLastPInvokeError()})");
            _write = (byte*)MapViewOfFile(h, FileMapWrite, 0, 0, ArenaSize);
            _arena = (byte*)MapViewOfFile(h, FileMapRead | FileMapExecute, 0, 0, ArenaSize);
            CloseHandle(h);
            if (_write == null || _arena == null) throw new InvalidOperationException($"bbjit: MapViewOfFile failed ({Marshal.GetLastPInvokeError()})");
            Commit(ref _committed, CommitStep);
        }
        else if (OperatingSystem.IsMacOS())
        {
            // One MAP_JIT mapping, writable or executable per thread (pthread_jit_write_protect_np).
            _arena = _write = (byte*)Mmap(0, ArenaSize, ProtRead | ProtWrite | ProtExec, MapPrivate | MacMapAnon | MacMapJit, -1, 0);
            if ((nint)_arena == -1) throw new InvalidOperationException($"bbjit: mmap of the code arena failed ({Marshal.GetLastPInvokeError()})");
            _committed = _coldCommitted = (int)ArenaSize;
        }
        else
        {
            // MFD_EXEC where the kernel knows it (vm.memfd_noexec may make memfds non-executable by default).
            int fd = MemfdCreate("cslinux-bbjit", MfdCloexec | MfdExec);
            if (fd < 0) fd = MemfdCreate("cslinux-bbjit", MfdCloexec);
            if (fd < 0) throw new InvalidOperationException($"bbjit: memfd_create failed ({Marshal.GetLastPInvokeError()})");
            try
            {
                if (Ftruncate(fd, (long)ArenaSize) != 0) throw new InvalidOperationException($"bbjit: ftruncate failed ({Marshal.GetLastPInvokeError()})");
                // Each view between guard pages (no access): code that runs off either end of the
                // arena, or a write that does, faults instead of reaching what lies next to it.
                _write = (byte*)MapGuarded(ProtRead | ProtWrite, fd);
                _arena = (byte*)MapGuarded(ProtRead | ProtExec, fd);
                if ((nint)_write == -1 || (nint)_arena == -1)
                    throw new InvalidOperationException($"bbjit: mmap of the code arena failed ({Marshal.GetLastPInvokeError()})");
            }
            finally
            {
                Close(fd);
            }
            _committed = _coldCommitted = (int)ArenaSize;
        }
        Miss = miss;
        if (IsArm64)
        {
            var arm = Arm;
            arm.Reset();
            int exitA = EmitArm64Entry(arm);
            int missR = arm.Count;
            EmitArm64Call(arm, miss, false, true);
            int missW = arm.Count;
            EmitArm64Call(arm, miss, true, true);
            int help = arm.Count;
            EmitArm64Call(arm, helper, false, false);
            int flush = arm.Count;
            EmitArm64Flush(arm);
            int isb = arm.Count;
            arm.Isb();
            arm.Ret();
            arm.Resolve();
            JitWritable(true);
            arm.CopyTo(_write);
            JitWritable(false);
            _flush = (nint)(_arena + 4 * flush);
            _isb = (nint)(_arena + 4 * isb);
            FlushCache(_write, _arena, arm.Length);
            Entry = (nint)_arena;
            Exit = (long)_arena + 4 * exitA;
            MissStub[0] = (long)_arena + 4 * missR;
            MissStub[1] = (long)_arena + 4 * missW;
            HelperStub = (long)_arena + 4 * help;
            _used = _stubsEnd = (arm.Length + 63) & ~63;
            return;
        }
        // The stubs, at the arena's start. Win64 keeps rsi and rdi too (which hold guest registers here):
        // eight registers and 8 bytes leave rsp aligned as six and 8 do on System V.
        var saved = s_win64
            ? (ReadOnlySpan<R>)[R.Rbx, R.Rbp, R.Rsi, R.Rdi, R.R12, R.R13, R.R14, R.R15]
            : (ReadOnlySpan<R>)[R.Rbx, R.Rbp, R.R12, R.R13, R.R14, R.R15];
        var a = new X64();
        foreach (var r in saved) a.Push(r);
        a.AluImm(X64.Sub, R.Rsp, 8);
        // r15 points StateLayout.Bias bytes into the state (X64.ModRM).
        a.Lea(R.R15, new Mem(s_win64 ? R.Rcx : R.Rdi, L.Bias));
        a.Mov(R.R11, s_win64 ? R.Rdx : R.Rsi);
        // The bottom frame of guest calls (NativeEmitter.CallOut): a return address no guest
        // return matches, and a host one that leaves.
        int body = a.NewLabel(), bottom = a.NewLabel();
        a.MovImm(R.Rax, ulong.MaxValue);
        a.Push(R.Rax);
        a.Call(body);
        a.Jmp(bottom);
        a.Bind(body);
        // The host's exception flags as the guest's FPSR has them (as the exit adds them, below):
        // from zero, C#'s first inexact result in a helper would have the stub load another MXCSR
        // than the host has, which takes it some 50 ns.
        a.Load(R.Rax, new Mem(R.R15, L.VRegs));
        a.Load(R.Rax, new Mem(R.Rax, -16), 4);
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rax, 1, false);
        a.AluImm(X64.And, R.Rcx, 0x1e, false);
        a.Lea(R.Rax, new Mem(R.Rax, 0x1f80, R.Rcx, 2), false);
        a.Store(new Mem(R.R15, L.HostFp), R.Rax, 4);
        a.Ldmxcsr(new Mem(R.R15, L.HostFp));
        a.Store(new Mem(R.R15, L.HostSp), R.Rsp);
        a.Lea(R.Rax, new Mem(R.Rsp, -16 * CallDepth));
        a.Store(new Mem(R.R15, L.HostLimit), R.Rax);
        for (int g = 0; g < 32; g++)
            if (Map[g] != R.Rsp) a.Load(Map[g], new Mem(R.R15, L.X + 8 * g));
        a.JmpReg(R.R11);
        int exit = a.Length;
        a.Bind(bottom);
        a.Load(R.Rsp, new Mem(R.R15, L.HostSp));
        a.AluImm(X64.Add, R.Rsp, 16);
        for (int g = 0; g < 32; g++)
            if (Map[g] != R.Rsp) a.Store(new Mem(R.R15, L.X + 8 * g), Map[g]);
        // MXCSR's invalid (0), division by zero (2), overflow, underflow and inexact (5) into
        // FPSR's (0, then 1-4; the word 16 bytes before the V registers): not its denormal operand
        // (1), which Arm flags only as it flushes one. rax is the next pc.
        var clean = a.NewLabel();
        a.Stmxcsr(new Mem(R.R15, L.HostFp));
        a.Load(R.Rcx, new Mem(R.R15, L.HostFp), 4);
        a.Mov(R.Rdx, R.Rcx, false);
        a.AluImm(X64.And, R.Rcx, 1, false);
        a.Shift(X64.Shr, R.Rdx, 1, false);
        a.AluImm(X64.And, R.Rdx, 0x1e, false);
        a.Alu(X64.Or, R.Rdx, R.Rcx, false);
        a.J(CC.E, clean);
        a.Load(R.Rcx, new Mem(R.R15, L.VRegs));
        a.Alu(X64.Or, new Mem(R.Rcx, -16), R.Rdx, false);
        a.Bind(clean);
        a.AluImm(X64.Add, R.Rsp, 8);
        for (int k = saved.Length - 1; k >= 0; k--) a.Pop(saved[k]);
        a.Ret();
        int flags = a.Length;
        EmitFlagsStub(a);
        Span<int> missAt = stackalloc int[2];
        Span<int> missLabel = stackalloc int[2];
        for (int w = 0; w < 2; w++)
        {
            missLabel[w] = a.NewLabel();
            a.Bind(missLabel[w]);
            missAt[w] = a.Length;
            EmitMissStub(a, w == 1, miss);
        }
        int failLabel = a.NewLabel();
        a.Bind(failLabel);
        EmitFailStub(a, fail);
        // The TLB look-ups translated code calls (NativeEmitter.Access): one per size, way to
        // fail, write and address register, LookupStride bytes apart.
        while ((a.Length & (LookupStride - 1)) != 0) a.Byte(0xcc);
        int lookupAt = a.Length;
        for (int k = 0; k < LookupSizes.Length; k++)
            for (int form = 0; form < LookupForms; form++)
                {
                    int at = a.Length, w = form & 1;
                    EmitLookupStub(a, w == 1, LookupSizes[k], (form & 2) != 0, missLabel[w], (form & 4) != 0 ? failLabel : -1);
                    if (a.Length - at > LookupStride) throw new InvalidOperationException("bbjit: TLB look-up stub too long");
                    while (a.Length - at < LookupStride) a.Byte(0xcc);
                }
        int helperAt = a.Length;
        EmitHelperStub(a, helper);
        // SERIALIZE (CPUID.7.0:EDX[14]) where the CPU has it: unlike CPUID it does not leave a
        // virtual machine for the hypervisor, which costs microseconds each time.
        int serializeAt = -1;
        if (X86Base.IsSupported && (X86Base.CpuId(7, 0).Edx & (1 << 14)) != 0)
        {
            serializeAt = a.Length;
            a.Byte(0x0f); a.Byte(0x01); a.Byte(0xe8);
            a.Ret();
        }
        a.CopyTo(_write, _arena);
        if (NativeEmitter.s_insnCount) NativeEmitter.s_stubs = ((long)_arena, a.Code.ToArray());
        if (serializeAt >= 0) _serialize = (nint)(_arena + serializeAt);
        Entry = (nint)_arena;
        Exit = (long)_arena + exit;
        Flags = (long)_arena + flags;
        for (int w = 0; w < 2; w++) MissStub[w] = (long)_arena + missAt[w];
        HelperStub = (long)_arena + helperAt;
        LookupStubs = (long)_arena + lookupAt;
        _used = _stubsEnd = (a.Length + 63) & ~63;
    }

    /// <summary>
    /// x64: the stub links stop at once the code they lead to no longer holds
    /// (<see cref="NativeEmitter.EmitStaleStub"/>), made with the jump cache's address and kept
    /// with the other stubs.
    /// </summary>
    public long StaleStub { get; private set; }

    public void AddStaleStub(long jump)
    {
        if (IsArm64)
        {
            AddArm64StaleStub(jump);
            return;
        }
        var a = Assembler;
        a.Reset();
        NativeEmitter.EmitStaleStub(a, Exit, jump, Shared);
        nint at = Add(a);
        StaleStub = at;
        _stubsEnd = _used;
    }

    /// <summary>
    /// arm64: where a guarded region's entry leads (Arm64Emitter's tail: x17 the pc, x16 the
    /// region's entry): the jump cache's code for the pc if it holds it and is not the guarded
    /// region itself, else the exit. NZCV is the guest's: compares are EOR and CBZ.
    /// </summary>
    private void AddArm64StaleStub(long jump)
    {
        var a = Arm;
        a.Reset();
        int exit = a.NewLabel();
        a.Lsr(9, 17, 2);
        a.MovImm(10, L.JumpHash);
        a.Mul(9, 9, 10);
        a.Lsr(9, 9, 64 - L.JumpBits);
        // A shared arena's: this CPU's jump cache, past the state (L.XJump).
        if (Shared)
        {
            a.MovImm(10, L.XJump);
            a.Add(10, 28, 10, 0);
        }
        else a.MovImm(10, (ulong)jump);
        a.Add(9, 10, 9, 5);
        a.Ldr(10, 28, L.Epoch);
        a.Eor(10, 10, 17);
        a.Ldr(11, 9, 0);
        a.Eor(10, 10, 11);
        a.Cbnz(10, exit);
        a.Ldr(10, 9, 16);
        a.Ldr(10, 10, 0);
        a.Ldr(11, 28, L.Gen);
        a.Eor(10, 10, 11);
        a.Cbnz(10, exit);
        a.Ldr(10, 9, 8);
        a.Eor(11, 10, 16);
        a.Cbz(11, exit);
        a.Br(10);
        a.Bind(exit);
        a.Ldr(9, 28, L.A64Exit);
        a.Br(9);
        a.Resolve();
        byte* at = _arena + _stubsEnd;
        JitWritable(true);
        a.CopyTo(_write + _stubsEnd);
        JitWritable(false);
        FlushCache(_write + _stubsEnd, at, a.Length);
        StaleStub = (long)at;
        _used = _stubsEnd = (_stubsEnd + a.Length + 63) & ~63;
    }

    /// <summary>A word that is always 0, which no flush generation is: the cell of links not made yet.</summary>
    private readonly ulong* _zeroCell = (ulong*)NativeMemory.AllocZeroed(64);

    public long ZeroCell => (long)_zeroCell;

    // ---- x64 direct links ---------------------------------------------------------------
    //
    // An x64 exit to a static pc outside its region is
    //
    //     mov rdx, cell        ; 10 bytes: the target page's cell (at first the zero word)
    //     mov rdx, [rdx]
    //     cmp rdx, [r15+Gen]
    //     jne unlinked
    //     jmp target           ; rel32: at first to unlinked
    //   unlinked:
    //     mov rax, pc ; mov dword [r15+LinkSite], number + 1 ; jmp exit
    //
    // and the dispatcher, once it has found the code for pc and is about to run it, points the
    // site at it (Link). The check passes the code (and the verifier its form) with the zero word,
    // and Link writes only the cell of a block the dispatcher has just found holding and that
    // block's entry, so the link stands where a {code, cell} slot did: while the target's page
    // holds, and up to the target's entry guard once it no longer does. Nothing else writes code.
    //
    // An exit into the region's own page is the jmp alone (its site has no mov): the region runs
    // only while that page's cell holds, since every way into translated code checks the cell of
    // the code it enters and cells change only while no translated code runs, so the target the
    // dispatcher found holding when it linked holds as long as the region does (or is guarded).

    private readonly List<(long Mov, long Jmp)> _sites = [];

    /// <summary>The next link site number (<see cref="ReserveSite"/>).</summary>
    private int _siteNext;

    /// <summary>
    /// A number for a link site of a region being made: the regions made at once (several workers)
    /// each take their own. A number whose region is never added stays unlinked.
    /// </summary>
    public int ReserveSite() => Interlocked.Increment(ref _siteNext) - 1;

    /// <summary>Link site numbers given out since the arena was last emptied (traces).</summary>
    public int SiteCount => Volatile.Read(ref _siteNext);

    /// <summary>Records a region's link sites, at its code's address, in the order their numbers were given.</summary>
    public void AddSites(X64 code, nint at, nint cold, List<(int Mov, int Jmp, int N)> sites)
    {
        lock (_sites)
            foreach (var (mov, jmp, n) in sites) PutSite(n, (mov < 0 ? 0 : code.RunAt(mov, at, cold), code.RunAt(jmp, at, cold)));
    }

    /// <summary>Records site n (under the sites' lock); the numbers before it that are not recorded yet read as none.</summary>
    private void PutSite(int n, (long Mov, long Jmp) site)
    {
        while (_sites.Count <= n) _sites.Add((0, 0));
        _sites[n] = site;
    }

    /// <summary>Records an arm64 region's link sites (words of their mov and b), once it is placed.</summary>
    public void AddSites(Arm64 code, List<(int Mov, int B, int N)> sites)
    {
        lock (_sites)
            // A link into the region's own page: no mov; the chain's address, negated, in its place.
            foreach (var (mov, b, n) in sites) PutSite(n, (mov < 0 ? -code.RunAt(code.Offset(-1 - mov)) : code.RunAt(mov), code.RunAt(b)));
    }

    /// <summary>Link sites written (traces).</summary>
    public long Links { get; private set; }

    /// <summary>x64 shared-arena link sites left unlinked: their rel32 does not lie in one aligned 8 bytes (traces).</summary>
    public long UnalignedLinks { get; private set; }

    /// <summary>arm64 links whose target is out of a b's reach (128 MiB): they stay at the chain through the jump cache.</summary>
    public long FarLinks { get; private set; }

    /// <summary>Points link site number n at code whose page's cell is cell (the code not running).</summary>
    public void Link(int n, ulong* cell, nint target)
    {
        long mov, jmp;
        // The native worker adds sites meanwhile (only the guest's thread empties the arena).
        lock (_sites)
        {
            if ((uint)n >= (uint)_sites.Count) return;
            (mov, jmp) = _sites[n];
        }
        // A number whose region was not added (refused, or not added yet).
        if (jmp == 0) return;
        if (IsArm64)
        {
            LinkArm64(mov, jmp, cell, target);
            return;
        }
        // A same-page site may be a jcc (0f 8x rel32) rather than a jmp (e9 rel32).
        int op = mov == 0 && *(_write + ((byte*)jmp - _arena)) == 0x0f ? 2 : 1;
        long rel = (long)target - (jmp + op + 4);
        if (rel != (int)rel) return;
        if (mov == 0)
        {
            // Into the region's own page (no cell).
            int* d0 = (int*)(_write + ((byte*)jmp - _arena) + op);
            if (*d0 == (int)rel) return;
            if (Shared)
            {
                // Other CPUs may be running this code: the rel32 in one store, or no link (the
                // site stays at its exit) where it does not lie in one aligned 8 bytes.
                int r32 = (int)rel;
                if (!PatchAtomic((byte*)d0, [(byte)r32, (byte)(r32 >> 8), (byte)(r32 >> 16), (byte)(r32 >> 24)]))
                {
                    UnalignedLinks++;
                    return;
                }
            }
            else *d0 = (int)rel;
            Links++;
            return;
        }
        ulong* imm = (ulong*)(_write + ((byte*)mov - _arena) + 2);
        int* disp = (int*)(_write + ((byte*)jmp - _arena) + 1);
        // Linked again after its page's cell moved on (the same values): code left as it is.
        if (*imm == (ulong)cell && *disp == (int)rel) return;
        *imm = (ulong)cell;
        *disp = (int)rel;
        Links++;
    }

    // An arm64 exit to a static pc outside its region is
    //
    //     movz/movk x16, cell  ; four words: the target page's cell (at first the zero word)
    //     ldr x10, [x16] ; ldr x9, [x28, Gen] ; eor x9, x9, x10
    //     cbnz x9, unlinked    ; unlinked: x17 = pc, [x28, LinkSite] = number + 1, out
    //     b chain              ; chain: through the jump cache
    //
    // and Link puts the cell in the mov and points the b at the code, if it reaches (else the b
    // stays at the chain, which finds the same code while its cell holds).
    private void LinkArm64(long mov, long b, ulong* cell, nint target)
    {
        if (mov < 0)
        {
            // Into the region's own page: the b only, at the code or (out of reach) at the chain.
            uint* bp = (uint*)(_write + ((byte*)b - _arena));
            long r = (long)target - b;
            if (r < -(1L << 27) || r >= 1L << 27)
            {
                r = -mov - b;
                FarLinks++;
            }
            uint word = 0x14000000u | (uint)(r >> 2) & 0x3ffffff;
            if (*bp == word) return;
            JitWritable(true);
            *bp = word;
            JitWritable(false);
            FlushCache((byte*)bp, (byte*)b, 4);
            Synchronize();
            Links++;
            return;
        }
        uint* m = (uint*)(_write + ((byte*)mov - _arena));
        uint* w = (uint*)(_write + ((byte*)b - _arena));
        long rel = (long)target - b;
        bool reach = rel >= -(1L << 27) && rel < 1L << 27;
        uint bw = reach ? 0x14000000u | (uint)(rel >> 2) & 0x3ffffff : *w;
        if (!reach) FarLinks++;
        ulong c = (ulong)cell;
        Span<uint> words = stackalloc uint[4];
        bool same = *w == bw;
        for (int hw = 0; hw < 4; hw++)
        {
            words[hw] = m[hw] & ~(0xffffu << 5) | ((uint)(c >> (16 * hw)) & 0xffff) << 5;
            same &= words[hw] == m[hw];
        }
        if (same) return;
        JitWritable(true);
        for (int hw = 0; hw < 4; hw++) m[hw] = words[hw];
        *w = bw;
        JitWritable(false);
        FlushCache((byte*)m, (byte*)mov, (int)(b + 4 - mov));
        Synchronize();
        Links++;
    }

    /// <summary>Points the cells of link slots made by <see cref="NewSlot"/> (n words of 16 bytes, {code, cell} or {code, cell, pc, code, cell, pc}) at the zero word.</summary>
    public void ZeroCells(long slot, int n)
    {
        ulong* p = (ulong*)slot;
        p[1] = (ulong)_zeroCell;
        if (n == 3) p[4] = (ulong)_zeroCell;
        if (!Shared) return;
        long off = slot - (long)_slots;
        lock (_addLock)
            foreach (nint c in _cpuSlots)
            {
                ulong* q = (ulong*)(c + off);
                q[1] = (ulong)_zeroCell;
                if (n == 3) q[4] = (ulong)_zeroCell;
            }
    }

    private readonly List<nint> _cpuSlots = [];

    /// <summary>Where a shared arena's link slot offsets start: <see cref="NewSlot"/>'s address minus it.</summary>
    public long SlotsBase => (long)_slots;

    /// <summary>
    /// Makes the link slots at c (<see cref="L.SlotBytes"/>, a CPU's: its code reaches them at
    /// <see cref="L.Slots"/>) this arena's for that CPU: as many as the arena's, none linked yet.
    /// </summary>
    public void CpuSlots(ulong* c)
    {
        lock (_addLock)
        {
            for (int i = 0; i < _slotsUsed; i++) (c[2 * i], c[2 * i + 1]) = (0, (ulong)_zeroCell);
            _cpuSlots.Add((nint)c);
        }
    }

    /// <summary>
    /// Unlinks the CPU's link slots at c (its <see cref="BlockCpu"/> reset: the cells they name may
    /// be given to other pages, and code is guarded in a shared arena only when its page changes).
    /// </summary>
    public void UnlinkCpuSlots(ulong* c)
    {
        lock (_addLock)
            for (int i = 0; i < _slotsUsed; i++) (c[2 * i], c[2 * i + 1]) = (0, (ulong)_zeroCell);
    }

    /// <summary>Stops writing the CPU's link slots at c (it moves to another arena); how many this arena used.</summary>
    public int DropCpuSlots(ulong* c)
    {
        lock (_addLock)
        {
            _cpuSlots.Remove((nint)c);
            return _slotsUsed;
        }
    }

    private static readonly string? s_dump = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_DUMP");

    /// <summary>The assembler <see cref="Arm64Emitter"/> writes each translation with, reused.</summary>
    public Arm64 Arm => t_arm ??= new();

    // The assemblers and checkers, one per thread that makes code (several workers may).
    [ThreadStatic] private static Arm64? t_arm;
    [ThreadStatic] private static X64? t_x64;

    /// <summary>The checker of arm64 regions (null if CSLINUX_BBJIT_CHECK=0 turns it off).</summary>
    public Arm64Verifier? Verifier => CodeCheck.Enabled ? _verifier.Value : null;

    /// <summary>The checker of x64 regions (null if CSLINUX_BBJIT_CHECK=0 turns it off).</summary>
    public X64Verifier? X64Check => CodeCheck.Enabled ? _x64Check.Value : null;

    /// <summary>The arena's checkers, whether or not the check is on: for tests.</summary>
    internal Arm64Verifier Arm64Checker => _verifier.Value;

    internal X64Verifier X64Checker => _x64Check.Value;

    private readonly ThreadLocal<Arm64Verifier> _verifier;
    private readonly ThreadLocal<X64Verifier> _x64Check;

    /// <summary>arm64: the stub that makes code written through the writable view visible to instruction fetch.</summary>
    private nint _flush, _isb, _serialize;

    /// <summary>
    /// Makes this thread see the code another thread added since it last ran any (cross-modifying
    /// code): ISB on arm64, a serializing CPUID on x64.
    /// </summary>
    public void Synchronize()
    {
        if (IsArm64) ((delegate* unmanaged<void>)_isb)();
        else if (_serialize != 0) ((delegate* unmanaged<void>)_serialize)();
        else if (X86Base.IsSupported) X86Base.CpuId(0, 0);
    }

    private void FlushCache(byte* write, byte* exec, int length)
    {
        if (OperatingSystem.IsWindows()) FlushInstructionCache(GetCurrentProcess(), (nint)exec, (nuint)length);
        else if (OperatingSystem.IsMacOS()) SysIcacheInvalidate((nint)exec, (nuint)length);
        else ((delegate* unmanaged<byte*, byte*, nint, void>)_flush)(write, exec, length);
    }

    /// <summary>
    /// Testing the crash handler only (CSLINUX_BBJIT_INJECT=crash): an undefined instruction at the
    /// arena's end, which no translation reaches, for the CPU to call.
    /// </summary>
    public nint FaultForTest()
    {
        int at = (int)ArenaSize - 64;
        JitWritable(true);
        if (IsArm64) *(uint*)(_write + at) = 0; // udf #0
        else { _write[at] = 0x0f; _write[at + 1] = 0x0b; } // ud2
        JitWritable(false);
        if (IsArm64) FlushCache(_write + at, _arena + at, 4);
        return (nint)(_arena + at);
    }

    /// <summary>Makes code written at p (outside the arena, mapped once) visible to instruction fetch.</summary>
    public void FlushForeign(byte* p, int length)
    {
        // x64 keeps instruction fetch coherent with stores.
        if (IsArm64) FlushCache(p, p, length);
    }

    /// <summary>macOS: makes the MAP_JIT arena writable (and not executable) for this thread, or back.</summary>
    private static void JitWritable(bool writable)
    {
        if (OperatingSystem.IsMacOS()) PthreadJitWriteProtect(writable ? 0 : 1);
    }

    // arm64: windows of WindowSize bytes from the stubs' end, hot code from a window's start, cold
    // code from WindowHot into it: a conditional branch (1 MiB) reaches across one.
    private const int WindowSize = 512 << 10, WindowHot = 192 << 10;
    private int _window = -1, _windowCold, _a64Bytes;

    /// <summary>Starts the next window; false if the arena has none.</summary>
    private bool NextWindow()
    {
        // Windows start at multiples of WindowSize; the first one's hot code after the stubs.
        int at = _window < 0 ? 0 : _window + WindowSize;
        if (at + WindowSize > (int)ArenaSize) return false;
        _window = at;
        _used = Math.Max(at, _stubsEnd);
        _windowCold = Math.Max(at + WindowHot, _used);
        if (at + WindowSize > _committed) Commit(ref _committed, at + WindowSize);
        return true;
    }

    /// <summary>
    /// Copies arm64 code in, its cold part (<see cref="Arm64.Split"/>) apart where its branches
    /// reach (else in one piece); 0 if the arena is full. The code's branches are resolved for
    /// where it goes.
    /// </summary>
    public nint Add(Arm64 code, ulong pc = 0)
    {
        lock (_addLock) return AddLocked(code, pc);
    }

    /// <summary>Held while code is placed in the arena or slots are taken (workers make code at once).</summary>
    private readonly object _addLock = new();

    private nint AddLocked(Arm64 code, ulong pc)
    {
        if (_window < 0 && !NextWindow()) return 0;
        int len = code.Length, split = code.Split;
        int hot = split < 0 ? len : 4 * split, rest = len - hot;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int windowEnd = _window + WindowSize;
            if (rest > 0 && _used + hot <= _window + WindowHot && _windowCold + rest <= windowEnd
                && code.Resolve((long)(_arena + _used), (long)(_arena + _windowCold)))
            {
                byte* at = _arena + _used, c = _arena + _windowCold;
                code.SetEntry((ulong)at);
                code.Placed((long)at, (long)c);
                JitWritable(true);
                code.CopyTo(_write + _used, 0, split);
                code.CopyTo(_write + _windowCold, split, len / 4 - split);
                JitWritable(false);
                FlushCache(_write + _used, at, hot);
                FlushCache(_write + _windowCold, c, rest);
                if (s_dump != null) { Dump(at, hot, pc); Dump(c, rest, pc); }
                _used = (_used + hot + 15) & ~15;
                _windowCold = (_windowCold + rest + 15) & ~15;
                _a64Bytes += len;
                return (nint)at;
            }
            // In one piece: in the hot part's room, else from the cold part's on.
            bool inHot = _used + len <= _window + WindowHot;
            int place = inHot ? _used : _windowCold + len <= windowEnd ? _windowCold : -1;
            if (place >= 0 && code.Resolve(0, 0))
            {
                byte* at = _arena + place;
                code.SetEntry((ulong)at);
                code.Placed((long)at, 0);
                JitWritable(true);
                code.CopyTo(_write + place, 0, len / 4);
                JitWritable(false);
                FlushCache(_write + place, at, len);
                if (s_dump != null) Dump(at, len, pc);
                if (inHot) _used = (_used + len + 15) & ~15;
                else _windowCold = (_windowCold + len + 15) & ~15;
                _a64Bytes += len;
                return (nint)at;
            }
            if (len > WindowSize - WindowHot || !NextWindow()) return 0;
        }
        return 0;
    }

    private void Dump(byte* at, int length, ulong pc)
    {
        // Profiling: {address, length, guest pc, code} records.
        using var f = new FileStream(s_dump!, FileMode.Append);
        Span<byte> head = stackalloc byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(head, (ulong)at);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(head[8..], length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(head[12..], pc);
        f.Write(head);
        f.Write(new ReadOnlySpan<byte>(_write + (at - _arena), length));
    }

    // ---- arm64 stubs ----------------------------------------------------------------

    /// <summary>
    /// The entry, ulong (nint state, nint code), at the start; returns the exit's index. The entry
    /// saves the callee-saved registers (with d8-d15: the code uses every V register), loads the
    /// guest's from the state, the budget and NZCV, and branches to the code; the exit (x17 the
    /// next pc) stores them and returns x17.
    /// </summary>
    /// <summary>FPSR's cumulative bits: QC (27), IDC (7), IXC, UFC, OFC, DZC and IOC (4-0).</summary>
    private const uint FpsrSticky = 1u << 27 | 0x9f;

    private static int EmitArm64Entry(Arm64 a)
    {
        const int S = Arm64Emitter.S, B = Arm64Emitter.Budget;
        a.StpPre(29, 30, 31, -16);
        a.AddImm(29, 31, 0);
        for (int r = 19; r < 29; r += 2) a.StpPre(r, r + 1, 31, -16);
        for (int r = 8; r < 16; r += 2) a.StpPre(r, r + 1, 31, -16, true);
        a.Mov(S, 0);
        a.Mov(16, 1);
        // The bottom frame of guest calls (Arm64Emitter.CallOut): a return pc no guest return
        // matches, and a host return that leaves.
        int body = a.NewLabel(), bottom = a.NewLabel();
        a.MovImm(9, ulong.MaxValue);
        a.Bl(body);
        a.B(bottom);
        a.Bind(body);
        a.StpPre(9, 30, 31, -16);
        a.AddImm(10, 31, 0);
        a.Str(10, S, L.HostSp);
        a.SubImm(10, 10, 16 * CallDepth);
        a.Str(10, S, L.HostLimit);
        for (int g = 0; g < 32; g++)
            if (Arm64Emitter.Map[g] >= 0) a.Ldr(Arm64Emitter.Map[g], S, L.X + 8 * g);
        a.Ldr(B, S, L.Budget);
        a.LdrW(9, S, L.Nzcv);
        a.MsrNzcv(9);
        // The host's FPSR from zero: what the guest's instructions run on the host set in it (QC
        // of a saturating one, the cumulative exception flags) the exit adds to the guest's FPSR.
        a.Emit(0xd51b443f); // msr fpsr, xzr
        a.Br(16);
        int exit = a.Count;
        a.Bind(bottom);
        // The frames of guest calls dropped.
        a.Ldr(10, S, L.HostSp);
        a.AddImm(31, 10, 16);
        a.Str(B, S, L.Budget);
        a.MrsNzcv(9);
        a.StrW(9, S, L.Nzcv);
        a.StrW(Arm64.Zr, S, L.FlagKind);
        for (int g = 0; g < 32; g++)
            if (Arm64Emitter.Map[g] >= 0) a.Str(Arm64Emitter.Map[g], S, L.X + 8 * g);
        // The host FPSR's sticky bits into the guest's FPSR (the word 16 bytes before the V
        // registers), which kwemu and the helper read and write: QC and IDC, IXC, UFC, OFC, DZC, IOC.
        int clean = a.NewLabel();
        a.Emit(0xd53b4429); // mrs x9, fpsr
        a.MovImm(10, FpsrSticky);
        a.And(9, 9, 10);
        a.Cbz(9, clean);
        a.Ldr(10, S, L.VRegs);
        a.SubImm(10, 10, 16);
        a.LdrW(11, 10, 0);
        a.Orr(11, 11, 9);
        a.StrW(11, 10, 0);
        a.Emit(0xd51b443f); // msr fpsr, xzr
        a.Bind(clean);
        a.Mov(0, 17);
        for (int r = 14; r >= 8; r -= 2) a.LdpPost(r, r + 1, 31, 16, true);
        for (int r = 27; r >= 19; r -= 2) a.LdpPost(r, r + 1, 31, 16);
        a.LdpPost(29, 30, 31, 16);
        a.Ret();
        return exit;
    }

    /// <summary>
    /// A call out of translated code (by BLR through the state): the TLB miss (x17 the guest
    /// address, x11 the page of its last byte, x9 the access's info; x16 the page's host address and x10 the offset in it, x16 0 for kwemu)
    /// or the <see cref="SimdFp"/> helper (x9 group &lt;&lt; 32 | word; x16 0, or 1 for kwemu).
    /// The guest's registers and NZCV are kept (NZCV through the state, where the helper reads and
    /// writes it); x9-x11, x16 and x30 are not.
    /// </summary>
    private static void EmitArm64Call(Arm64 a, long fn, bool write, bool miss)
    {
        const int S = Arm64Emitter.S;
        int slow = a.NewLabel();
        if (miss)
        {
            // The second way first.
            int h = write ? 16 : 0;
            a.Ubfx(16, 17, 12, L.TlbBits);
            a.Add(16, S, 16, 5);
            a.AddImm(16, 16, L.Tlb2 - L.Tlb);
            a.Ldr(10, 16, L.Tlb + h);
            a.Eor(10, 10, 11);
            a.Cbnz(10, slow);
            a.Ldr(16, 16, L.Tlb + h + 8);
            a.Ubfx(10, 17, 0, 12);
            a.Ret();
        }
        a.Bind(slow);
        ReadOnlySpan<(int, int)> pairs = [(0, 1), (2, 3), (4, 5), (6, 7), (8, 12), (13, 14), (15, 17), (30, 9)];
        foreach (var (r, r2) in pairs) a.StpPre(r, r2, 31, -16);
        a.MrsNzcv(10);
        a.StrW(10, S, L.Nzcv);
        a.StrW(Arm64.Zr, S, L.FlagKind);
        // C# sets the host's exception flags as it likes: not the guest's.
        a.Emit(0xd53b442a); // mrs x10, fpsr
        a.StrW(10, S, L.HostFpKept);
        a.Mov(0, S);
        if (miss)
        {
            a.Mov(1, 17);
            a.Mov(2, 9, false);
        }
        else
        {
            a.Mov(1, 9, false);
            a.Lsr(2, 9, 32);
        }
        a.MovImm(10, (ulong)fn);
        a.Blr(10);
        a.Mov(16, 0);
        a.LdrW(10, S, L.HostFpKept);
        a.Emit(0xd51b442a); // msr fpsr, x10
        a.LdrW(10, S, L.Nzcv);
        a.MsrNzcv(10);
        for (int k = pairs.Length - 1; k >= 0; k--) a.LdpPost(pairs[k].Item1, pairs[k].Item2, 31, 16);
        if (miss)
        {
            // The page and the offset apart, as the TLB has them (0 stays 0).
            a.Ubfx(10, 16, 0, 12);
            a.Sub(16, 16, 10);
        }
        a.Ret();
    }

    /// <summary>
    /// void (byte* write, byte* exec, nint length): cleans the data cache lines written through
    /// the writable view to the point of unification and invalidates the instruction cache lines
    /// of the executable one (line sizes from CTR_EL0).
    /// </summary>
    private static void EmitArm64Flush(Arm64 a)
    {
        a.MrsCtr(9);
        for (int pass = 0; pass < 2; pass++)
        {
            int start = pass == 0 ? 0 : 1, loop = a.NewLabel();
            // x10 = the line size in bytes: 4 << log2 of words.
            a.Ubfx(10, 9, pass == 0 ? 16 : 0, 4);
            a.MovImm(11, 4);
            a.Emit(0x9ac02000 | 10u << 16 | 11u << 5 | 10); // lslv x10, x11, x10
            a.SubImm(13, 10, 1);
            a.Bic(12, start, 13);
            a.Add(14, start, 2);
            a.Bind(loop);
            if (pass == 0) a.DcCvau(12);
            else a.IcIvau(12);
            a.Add(12, 12, 10);
            a.Emit(0xeb0e019f); // cmp x12, x14
            a.BCond(3, loop); // b.lo
            a.DsbIsh();
        }
        a.Isb();
        a.Ret();
    }

    /// <summary>Copies code in; 0 if the arena is full (empty it with <see cref="Clear"/>).</summary>
    public nint Add(X64 code, ulong pc = 0)
    {
        lock (_addLock) return AddLocked(code, pc);
    }

    private nint AddLocked(X64 code, ulong pc)
    {
        if (_used + code.Length > (int)ArenaSize) return 0;
        if (_used + code.Length > _committed) Commit(ref _committed, _used + code.Length);
        byte* at = _arena + _used;
        code.CopyTo(_write + _used, at);
        Record(at, code.Length, pc);
        _used = (_used + code.Length + 15) & ~15;
        return (nint)at;
    }

    /// <summary>Copies x64 code in, its cold part (if any) apart: where it starts, 0 if the arena is full.</summary>
    public nint Add(X64 code, ulong pc, out nint cold) => Add(code, pc, null, out cold);

    /// <summary>
    /// The same, with the exits of its look-up calls that do not return without a page: {the offset
    /// of the call's rel32, the offset of the exit}, in order, as the checker was given them.
    /// </summary>
    public nint Add(X64 code, ulong pc, List<(int At, int Exit)>? fails, out nint cold)
    {
        lock (_addLock)
        {
            nint at = AddLocked(code, pc, out cold);
            if (at == 0 || fails == null) return at;
            // The arena fills upwards and is emptied whole (Clear, under this lock too): the
            // calls of a region come after all recorded ones.
            foreach (var (call, exit) in fails)
                _fails.Add(((int)(code.RunAt(call + 4, at, cold) - (long)_arena), (int)(code.RunAt(exit, at, cold) - (long)_arena)));
            return at;
        }
    }

    private nint AddLocked(X64 code, ulong pc, out nint cold)
    {
        cold = 0;
        if (code.Split < 0) return AddLocked(code, pc);
        int hot = code.Split, rest = code.Length - hot;
        if (_used + hot > ColdStart || _coldUsed + rest > (int)ArenaSize) return 0;
        if (_used + hot > _committed) Commit(ref _committed, _used + hot);
        if (_coldUsed + rest > _coldCommitted) Commit(ref _coldCommitted, _coldUsed + rest);
        byte* at = _arena + _used, c = _arena + _coldUsed;
        code.CopyTo(_write + _used, at, _write + _coldUsed, c);
        Record(at, hot, pc);
        Record(c, rest, pc);
        _used = (_used + hot + 15) & ~15;
        _coldUsed = (_coldUsed + rest + 15) & ~15;
        cold = (nint)c;
        return (nint)at;
    }

    private void Record(byte* at, int length, ulong pc)
    {
        if (s_dump != null) Dump(at, length, pc);
    }

    /// <summary>Drops every translation's code (none may be running).</summary>
    /// <summary>Guest calls deep the host stack keeps (NativeEmitter.CallOut).</summary>
    public const int CallDepth = 64;

    /// <summary>The assembler the emitter writes each translation with, reused (one per thread that translates).</summary>
    public X64 Assembler => t_x64 ??= new();

    /// <summary>Bytes of the arena in use (the stubs and the code).</summary>
    public int Used => IsArm64 ? _stubsEnd + _a64Bytes : _used + (_coldUsed - ColdStart);

    public void Clear()
    {
        lock (_sites) _sites.Clear();
        _siteNext = 0;
        lock (_addLock)
        {
            _fails.Clear();
            (_used, _slotsUsed, _coldUsed, _window, _a64Bytes) = (_stubsEnd, 0, ColdStart, -1, 0);
        }
        Generation++;
    }

    /// <summary>How many times the arena was emptied: code from an earlier one is gone.</summary>
    public int Generation { get; private set; } = Interlocked.Increment(ref s_arenas) << 20;

    private static int s_arenas;

    /// <summary>Makes x64 code's entry no-op (<see cref="NativeEmitter.GuardNop"/>) a jump to stale.</summary>
    public void Guard(nint entry, nint stale)
    {
        if (IsArm64)
        {
            // b stale (Arm64Emitter: in the region's window, in reach).
            PutWord(entry, 0x14000000 | (uint)((stale - entry) / 4) & 0x3ffffff);
            return;
        }
        int rel = (int)(stale - (entry + NativeEmitter.GuardSize));
        Span<byte> jmp = [0xe9, (byte)rel, (byte)(rel >> 8), (byte)(rel >> 16), (byte)(rel >> 24)];
        // In one store: another CPU may be running the code (a shared arena), and one that saw
        // part of the jmp would run what the bytes make of the rest.
        byte* w = _write + ((byte*)entry - _arena);
        if (PatchAtomic(w, jmp)) return;
        UnalignedGuards++;
        jmp[1..].CopyTo(new Span<byte>(w + 1, 4));
        w[0] = 0xe9;
    }

    /// <summary>x64 guards written in two stores: their entry not 8-byte aligned (traces).</summary>
    public long UnalignedGuards { get; private set; }

    /// <summary>
    /// x64: writes bytes at w (the writable view) in one aligned 8-byte store, so that a CPU
    /// running the code (a shared arena's) fetches all of them or none; false where they do not
    /// lie in one aligned 8 bytes (nothing written). Code entries are 16-byte aligned, and the
    /// emitter aligns a shared arena's link sites' rel32 to 4 bytes.
    /// </summary>
    private static bool PatchAtomic(byte* w, ReadOnlySpan<byte> bytes)
    {
        int off = (int)((nint)w & 7);
        if (off + bytes.Length > 8) return false;
        long* q = (long*)(w - off);
        while (true)
        {
            long old = Volatile.Read(ref *q), now = old;
            for (int k = 0; k < bytes.Length; k++)
            {
                int sh = 8 * (off + k);
                now = now & ~(0xffL << sh) | (long)bytes[k] << sh;
            }
            // Compare-exchange: other threads patch other bytes of the same 8 (a site next to an entry).
            if (old == now || Interlocked.CompareExchange(ref *q, now, old) == old) return true;
        }
    }

    /// <summary>Gives x64 code's entry its no-op back.</summary>
    public void Unguard(nint entry)
    {
        if (IsArm64) PutWord(entry, Arm64Emitter.GuardNop);
        else if (!PatchAtomic(_write + ((byte*)entry - _arena), NativeEmitter.GuardNop))
            NativeEmitter.GuardNop.CopyTo(new Span<byte>(_write + ((byte*)entry - _arena), NativeEmitter.GuardSize));
    }

    /// <summary>arm64: writes the word of code at at, made visible to this thread (and, by the flush, to the others).</summary>
    private void PutWord(nint at, uint word)
    {
        byte* w = _write + ((byte*)at - _arena);
        JitWritable(true);
        *(uint*)w = word;
        JitWritable(false);
        FlushCache(w, (byte*)at, 4);
        Synchronize();
    }

    /// <summary>The arena's use (traces).</summary>
    public string FullWhy => $"hot {_used >> 20} MB cold {(_coldUsed - ColdStart) >> 20} MB window {_window >> 20} MB slots {_slotsUsed}";

    public bool Full => IsArm64
        ? _window + 2 * WindowSize > (int)ArenaSize - (1 << 20) || _slotsUsed > SlotCount - 4096
        : _used > ColdStart - (1 << 20) || _coldUsed > (int)ArenaSize - (1 << 20) || _slotsUsed > SlotCount - 4096;

    /// <summary>A new link for an exit (unlinked), or 0 if there are none left (until <see cref="Clear"/>).</summary>
    public long NewSlot(int n = 1)
    {
        ulong* slot;
        lock (_addLock)
        {
            if (_slotsUsed + n > SlotCount) return 0;
            slot = _slots + 2 * _slotsUsed;
            _slotsUsed += n;
        }
        new Span<ulong>(slot, 2 * n).Clear();
        return (long)slot;
    }

    /// <summary>Windows: commits the section up to at least <paramref name="end"/> bytes, in both views.</summary>
    private void Commit(ref int committed, int end)
    {
        int to = (int)Math.Min((long)ArenaSize, ((long)end + CommitStep - 1) / CommitStep * CommitStep);
        nuint n = (nuint)(to - committed);
        if (VirtualAlloc((nint)(_write + committed), n, MemCommit, PageReadWrite) == 0
            || VirtualAlloc((nint)(_arena + committed), n, MemCommit, PageExecuteRead) == 0)
            throw new InvalidOperationException($"bbjit: VirtualAlloc could not commit the code arena ({Marshal.GetLastPInvokeError()})");
        committed = to;
    }

    public void Dispose()
    {
        if (_arena != null)
        {
            if (s_win64)
            {
                UnmapViewOfFile((nint)_arena);
                UnmapViewOfFile((nint)_write);
            }
            else if (_write == _arena)
            {
                Munmap((nint)_arena, ArenaSize);
            }
            else
            {
                Munmap((nint)_arena - (nint)GuardSize, ArenaSize + 2 * GuardSize);
                Munmap((nint)_write - (nint)GuardSize, ArenaSize + 2 * GuardSize);
            }
        }
        NativeMemory.Free(_slots);
        NativeMemory.Free(_zeroCell);
        _verifier.Dispose();
        _x64Check.Dispose();
    }

    /// <summary>
    /// A TLB miss: the second way, else the managed fill (the caller-saved host registers that hold
    /// guest ones saved around it). Shared by every access, so that translated code keeps only a call.
    /// Takes rax the guest address and rdx the tag the first way compared (the page of the access's
    /// last byte); gives rdx the guest page's host address (0: none), rcx the offset in it, as a hit
    /// leaves them.
    /// </summary>
    /// <summary>The sizes of accesses that have look-up stubs (<see cref="LookupStub"/>).</summary>
    internal static ReadOnlySpan<int> LookupSizes => [1, 2, 4, 8, 16, 32, 64];

    /// <summary>The look-up stubs of a size: 1 writes, 2 takes the address in rcx, 4 goes to the call's failure exit instead of returning 0.</summary>
    internal const int LookupForms = 8;

    /// <summary>The bytes between look-up stubs.</summary>
    internal const int LookupStride = 128;

    /// <summary>x64: the first of the TLB look-up stubs (<see cref="LookupStub"/>).</summary>
    public long LookupStubs { get; private set; }

    /// <summary>
    /// x64: the stub that looks up an access of bytes (one of <see cref="LookupSizes"/>, else 0) at
    /// the guest address in rax (inRcx: in rcx, and rax is lost) as the inline sequence does, and
    /// on a miss goes on into the miss stub: rdx the guest page's host address (0: none), rcx the
    /// offset in it, r11 lost. Translated code then keeps a call instead of the whole sequence.
    /// exits: where there is no page, the stub does not return but goes on at the exit recorded for
    /// the call (<see cref="Add(X64, ulong, List{ValueTuple{int, int}}, out nint)"/>).
    /// </summary>
    public long LookupStub(int bytes, bool write, bool inRcx, bool exits = false)
    {
        int k = LookupSizes.IndexOf(bytes);
        return k < 0 || LookupStubs == 0 ? 0 : LookupStubs + LookupStride * (LookupForms * k + (exits ? 4 : 0) + (inRcx ? 2 : 0) + (write ? 1 : 0));
    }

    private static void EmitLookupStub(X64 a, bool write, int bytes, bool inRcx, int missLabel, int failLabel)
    {
        int h = write ? 16 : 0;
        var miss = a.NewLabel();
        if (inRcx) a.Mov(R.Rax, R.Rcx);
        if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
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
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
        a.Ret();
        a.Bind(miss);
        // The miss stub's inputs: rax the address, rdx the tag, r11 the size and whether it writes.
        a.MovImm(R.R11, (ulong)(bytes | (write ? 1 << 16 : 0)));
        if (failLabel < 0)
        {
            a.Jmp(missLabel);
            return;
        }
        // The miss stub expects rsp as a call from translated code leaves it.
        a.AluImm(X64.Sub, R.Rsp, 8);
        a.Call(missLabel);
        a.AluImm(X64.Add, R.Rsp, 8);
        a.Test(R.Rdx, R.Rdx);
        a.J(CC.E, failLabel);
        a.Ret();
    }

    /// <summary>
    /// A look-up found no page: on at the exit recorded for the call it returns to
    /// (<see cref="FailureExit"/>), the frame dropped. Keeps every register but rcx, rdx and r11.
    /// </summary>
    private static void EmitFailStub(X64 a, long fail)
    {
        // As the miss stub calls C#: the return address, six registers and 8 bytes.
        int frame = s_win64 ? 8 + 32 : 8;
        a.Load(R.Rdx, new Mem(R.Rsp));
        foreach (var r in (ReadOnlySpan<R>)[R.Rax, R.Rsi, R.Rdi, R.R8, R.R9, R.R10]) a.Push(r);
        a.AluImm(X64.Sub, R.Rsp, frame);
        if (s_win64)
        {
            a.Lea(R.Rcx, new Mem(R.R15, 0));
        }
        else
        {
            a.Lea(R.Rdi, new Mem(R.R15, 0));
            a.Mov(R.Rsi, R.Rdx);
        }
        a.Stmxcsr(new Mem(R.R15, L.HostFpKept));
        a.MovImm(R.R11, (ulong)fail);
        a.CallReg(R.R11);
        a.Ldmxcsr(new Mem(R.R15, L.HostFpKept));
        a.Mov(R.R11, R.Rax);
        a.AluImm(X64.Add, R.Rsp, frame);
        foreach (var r in (ReadOnlySpan<R>)[R.R10, R.R9, R.R8, R.Rdi, R.Rsi, R.Rax]) a.Pop(r);
        a.AluImm(X64.Add, R.Rsp, 8);
        a.JmpReg(R.R11);
    }

    /// <summary>
    /// x64: {the offset after a look-up call, the offset of its exit}, in the arena, by the first:
    /// what the checker saw of each region (under <see cref="_addLock"/>).
    /// </summary>
    private readonly List<(int Return, int Exit)> _fails = [];

    /// <summary>The exit of the look-up call that returns to a host address; 0 if none is recorded.</summary>
    public nint FailureExit(nint returns)
    {
        lock (_addLock)
        {
            int at = FailIndex((int)(returns - (nint)_arena));
            return at < _fails.Count && _arena + _fails[at].Return == (byte*)returns ? (nint)(_arena + _fails[at].Exit) : 0;
        }
    }

    /// <summary>The first recorded call that returns at an arena offset or after it.</summary>
    private int FailIndex(int offset)
    {
        int lo = 0, hi = _fails.Count;
        while (lo < hi)
        {
            int m = (lo + hi) >>> 1;
            if (_fails[m].Return < offset) lo = m + 1;
            else hi = m;
        }
        return lo;
    }

    private static void EmitMissStub(X64 a, bool write, long miss)
    {
        int h = write ? 16 : 0;
        var slow = a.NewLabel();
        // The set from the address, not from what the caller left in rcx: the stub's accesses
        // stay in the TLB whatever code calls it (as arm64's does).
        a.Mov(R.Rcx, R.Rax);
        a.Shift(X64.Shr, R.Rcx, 12 - 5);
        a.AluImm(X64.And, R.Rcx, (L.TlbSets - 1) << 5, false);
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Tlb2 + h, R.Rcx));
        a.J(CC.NE, slow);
        a.Load(R.Rdx, new Mem(R.R15, L.Tlb2 + h + 8, R.Rcx));
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
        a.Ret();
        a.Bind(slow);
        // Translated code runs with rsp 16-byte aligned: with the return address, six registers
        // and 8 bytes leave it aligned again at the call.
        // Win64 also wants 32 bytes of shadow space above the return address.
        int frame = s_win64 ? 8 + 32 : 8;
        foreach (var r in (ReadOnlySpan<R>)[R.Rax, R.Rsi, R.Rdi, R.R8, R.R9, R.R10]) a.Push(r);
        a.AluImm(X64.Sub, R.Rsp, frame);
        if (s_win64)
        {
            a.Mov(R.R8, R.R11, false);
            a.Mov(R.Rdx, R.Rax);
            a.Lea(R.Rcx, new Mem(R.R15, 0));
        }
        else
        {
            a.Lea(R.Rdi, new Mem(R.R15, 0));
            a.Mov(R.Rsi, R.Rax);
            a.Mov(R.Rdx, R.R11, false);
        }
        // C# sets the host's exception flags as it likes: not the guest's.
        a.Stmxcsr(new Mem(R.R15, L.HostFpKept));
        a.MovImm(R.R11, (ulong)miss);
        a.CallReg(R.R11);
        a.Ldmxcsr(new Mem(R.R15, L.HostFpKept));
        a.Mov(R.Rdx, R.Rax);
        a.AluImm(X64.Add, R.Rsp, frame);
        foreach (var r in (ReadOnlySpan<R>)[R.R10, R.R9, R.R8, R.Rdi, R.Rsi, R.Rax]) a.Pop(r);
        // The page and the offset in it apart, as the TLB's hits give them (0 stays 0).
        var none = a.NewLabel();
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
        a.Test(R.Rdx, R.Rdx);
        a.J(CC.E, none);
        a.Alu(X64.Sub, R.Rdx, R.Rcx);
        a.Bind(none);
        a.Ret();
    }

    private static void EmitHelperStub(X64 a, long helper)
    {
        // The return address and five registers leave rsp aligned at the call.
        foreach (var r in (ReadOnlySpan<R>)[R.Rsi, R.Rdi, R.R8, R.R9, R.R10]) a.Push(r);
        if (s_win64)
        {
            a.AluImm(X64.Sub, R.Rsp, 32);
            a.Mov(R.R8, R.R11);
            a.Shift(X64.Shr, R.R8, 32);
            a.Mov(R.Rdx, R.R11, false);
            a.Lea(R.Rcx, new Mem(R.R15, 0));
        }
        else
        {
            a.Lea(R.Rdi, new Mem(R.R15, 0));
            a.Mov(R.Rsi, R.R11, false);
            a.Mov(R.Rdx, R.R11);
            a.Shift(X64.Shr, R.Rdx, 32);
        }
        a.Stmxcsr(new Mem(R.R15, L.HostFpKept));
        a.MovImm(R.R11, (ulong)helper);
        a.CallReg(R.R11);
        a.Ldmxcsr(new Mem(R.R15, L.HostFpKept));
        if (s_win64) a.AluImm(X64.Add, R.Rsp, 32);
        foreach (var r in (ReadOnlySpan<R>)[R.R10, R.R9, R.R8, R.Rdi, R.Rsi]) a.Pop(r);
        a.Ret();
    }

    /// <summary>The flags stub: by FlagKind (1 + 2 * op + 32-bit), op 0 sub, 1 add, 2 logic.</summary>
    private static void EmitFlagsStub(X64 a)
    {
        var done = a.NewLabel();
        a.Load(R.Rax, new Mem(R.R15, L.FlagKind), 4);
        a.Test(R.Rax, R.Rax, false);
        a.J(CC.E, done);
        a.Load(R.Rcx, new Mem(R.R15, L.FlagA));
        a.Load(R.Rdx, new Mem(R.R15, L.FlagB));
        for (int kind = 1; kind <= 6; kind++)
        {
            var next = a.NewLabel();
            a.AluImm(X64.Cmp, R.Rax, kind, false);
            a.J(CC.NE, next);
            int op = (kind - 1) >> 1;
            bool w = (kind & 1) == 1;
            switch (op)
            {
                case 0: a.Alu(X64.Cmp, R.Rcx, R.Rdx, w); break;
                case 1: a.Alu(X64.Add, R.Rcx, R.Rdx, w); break;
                default: a.Test(R.Rcx, R.Rcx, w); break;
            }
            NzcvFromHost(a, op);
            a.Ret();
            a.Bind(next);
        }
        a.Bind(done);
        a.Ret();
    }

    /// <summary>
    /// Stores NZCV of the host flags as of a subtraction (op 0: C is not borrow), an addition (1) or
    /// a logical result (2: C and V clear) into the state's Nzcv, and FlagKind 0. Uses rcx and rdx.
    /// </summary>
    public static void NzcvFromHost(X64 a, int op)
    {
        // setcc into byte registers, put together with lea and movzx (neither touches the flags).
        // Not through memory: byte stores read back as a word miss store forwarding.
        a.Set(CC.S, R.Rcx);
        a.Set(CC.E, R.Rdx);
        a.Movzx8(R.Rcx, R.Rcx);
        a.Movzx8(R.Rdx, R.Rdx);
        a.Lea(R.Rcx, new Mem(R.Rdx, 0, R.Rcx, 2), false);
        if (op == 2)
        {
            a.Shift(X64.Shl, R.Rcx, 30, false);
        }
        else
        {
            a.Set(op == 0 ? CC.AE : CC.B, R.Rdx);
            a.Movzx8(R.Rdx, R.Rdx);
            a.Lea(R.Rcx, new Mem(R.Rdx, 0, R.Rcx, 2), false);
            a.Set(CC.O, R.Rdx);
            a.Movzx8(R.Rdx, R.Rdx);
            a.Lea(R.Rcx, new Mem(R.Rdx, 0, R.Rcx, 2), false);
            a.Shift(X64.Shl, R.Rcx, 28, false);
        }
        a.Store(new Mem(R.R15, L.Nzcv), R.Rcx, 4);
        a.StoreImm(new Mem(R.R15, L.FlagKind), 0, 4);
    }

    [DllImport("libc", EntryPoint = "mmap")]
    private static extern nint Mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [DllImport("libc", EntryPoint = "munmap")]
    private static extern int Munmap(nint addr, nuint length);

    /// <summary>Linux: the guard pages (no access) on each side of each view of the arena.</summary>
    private const nuint GuardSize = 64 << 10;

    /// <summary>Linux: the alignment of each view, so that the kernel can map the code with 2 MiB pages.</summary>
    private const nuint HugeSize = 2 << 20;

    private const int MadvHugepage = 14;

    [DllImport("libc", EntryPoint = "madvise")]
    private static extern int Madvise(nint addr, nuint length, int advice);

    /// <summary>Linux: a view of the memfd's ArenaSize bytes, with <see cref="GuardSize"/> bytes of no access on each side; -1 if refused.</summary>
    private nint MapGuarded(int prot, int fd)
    {
        // Reserve room to put the view on a 2 MiB boundary, then give back what lies outside the
        // guards. Aligned and advised, the view can get 2 MiB pages where the host lets shared
        // memory have them (transparent_hugepage/shmem_enabled advise or always): fewer iTLB
        // misses in translated code. Elsewhere the advice does nothing.
        nuint span = ArenaSize + 2 * GuardSize + HugeSize;
        nint r = Mmap(0, span, 0, MapPrivate | LinuxMapAnon | LinuxMapNoReserve, -1, 0);
        if (r == -1) return -1;
        nint at = (nint)(((ulong)r + GuardSize + (HugeSize - 1)) & ~(ulong)(HugeSize - 1));
        nint lo = at - (nint)GuardSize, hi = at + (nint)(ArenaSize + GuardSize);
        nint v = Mmap(at, ArenaSize, prot, MapShared | LinuxMapFixed, fd, 0);
        if (v == -1)
        {
            Munmap(r, span);
            return -1;
        }
        if (lo > r) Munmap(r, (nuint)(lo - r));
        if (r + (nint)span > hi) Munmap(hi, (nuint)(r + (nint)span - hi));
        Madvise(v, ArenaSize, MadvHugepage);
        return v;
    }

    /// <summary>Where the arena (the view code runs from) starts, and its size.</summary>
    public nint ArenaStart => (nint)_arena;
    public nuint ArenaBytes => ArenaSize;

    /// <summary>The arena where code runs: whether a host address is in it (a fault's, say).</summary>
    public bool InArena(nint pc) => (nuint)(pc - (nint)_arena) < ArenaSize;

    /// <summary>The offset in the arena of a host address in it.</summary>
    public long ArenaOffset(nint pc) => pc - (nint)_arena;

    private const int LinuxMapFixed = 0x10, LinuxMapAnon = 0x20, LinuxMapNoReserve = 0x4000;
    private const int ProtRead = 1, ProtWrite = 2, ProtExec = 4, MapShared = 1, MapPrivate = 2, MacMapAnon = 0x1000, MacMapJit = 0x800;

    [DllImport("libSystem.dylib", EntryPoint = "pthread_jit_write_protect_np")]
    private static extern void PthreadJitWriteProtect(int enabled);

    [DllImport("libSystem.dylib", EntryPoint = "pthread_jit_write_protect_supported_np")]
    private static extern int PthreadJitWriteProtectSupported();

    [DllImport("libSystem.dylib", EntryPoint = "sys_icache_invalidate")]
    private static extern void SysIcacheInvalidate(nint start, nuint length);

    [DllImport("kernel32", EntryPoint = "FlushInstructionCache")]
    private static extern int FlushInstructionCache(nint process, nint address, nuint size);

    [DllImport("kernel32", EntryPoint = "GetCurrentProcess")]
    private static extern nint GetCurrentProcess();
    private const uint MfdCloexec = 1, MfdExec = 0x10;

    [DllImport("libc", EntryPoint = "memfd_create", SetLastError = true)]
    private static extern int MemfdCreate([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);

    [DllImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
    private static extern int Ftruncate(int fd, long length);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    private const uint MemCommit = 0x1000;
    private const uint PageReadWrite = 0x04, PageExecuteRead = 0x20, PageExecuteReadWrite = 0x40, SecReserve = 0x4000000;
    private const uint FileMapWrite = 0x2, FileMapRead = 0x4, FileMapExecute = 0x20;

    [DllImport("kernel32", EntryPoint = "VirtualAlloc", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32", EntryPoint = "CreateFileMappingW", SetLastError = true)]
    private static extern nint CreateFileMapping(nint file, nint attributes, uint protect, uint sizeHigh, uint sizeLow, nint name);

    [DllImport("kernel32", EntryPoint = "MapViewOfFile", SetLastError = true)]
    private static extern nint MapViewOfFile(nint mapping, uint access, uint offsetHigh, uint offsetLow, nuint size);

    [DllImport("kernel32", EntryPoint = "UnmapViewOfFile")]
    private static extern int UnmapViewOfFile(nint address);

    [DllImport("kernel32", EntryPoint = "CloseHandle")]
    private static extern int CloseHandle(nint handle);
}
