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
/// Translated code runs with the state in r15, the instruction budget in r14, the guest registers
/// of <see cref="Map"/> in host registers and the others in the state, and rax, rcx, rdx and r11
/// free; a region keeps the guest registers it uses most in those of <see cref="Pool"/> (if any)
/// while it runs (loaded on entry, stored on every way out). The entry stub
/// saves the host's callee-saved registers, loads the mapped ones and the budget and jumps to the
/// code; the exit stub stores them and returns rax (the guest pc to go on at) to the dispatcher. The code is copied in once and
/// never written again until the arena is emptied (with every translation).
/// </remarks>
internal sealed unsafe class NativeCode : IDisposable
{
    private static readonly R[] s_hosts = [R.R12, R.R10, R.Rbx, R.Rbp, R.R13, R.Rsi, R.Rdi, R.R8, R.R9];

    /// <summary>
    /// The guest registers kept in a host register everywhere (sp, the link register, the first
    /// argument/result registers, the first callee-saved ones and the frame pointer): code passes
    /// them across regions so often that storing and reloading pooled ones at each handoff cost more
    /// than a pool gave. A loop borrows the host register of one it names little instead.
    /// </summary>
    private static readonly int[] s_fixed = [31, 30, 0, 1, 2, 3, 19, 20, 29];

    /// <summary>The host register of each guest register (31: sp) kept in one everywhere, else none (Rsp).</summary>
    public static readonly R[] Map = MakeMap();

    /// <summary>The host registers each region gives to the guest registers it uses most (loaded on entry, stored on exit).</summary>
    public static readonly R[] Pool = MakePool();

    private static R[] MakePool() => s_hosts[s_fixed.Length..];

    /// <summary>The instruction budget while translated code runs (the state's from the entry stub, to it in the exit stub).</summary>
    public const R Budget = R.R14;

    private static R[] MakeMap()
    {
        var map = new R[32];
        Array.Fill(map, R.Rsp);
        for (int i = 0; i < s_fixed.Length; i++) map[s_fixed[i]] = s_hosts[i];
        return map;
    }

    /// <summary>Whether this host runs the code: Linux or Windows on x64 with LZCNT.</summary>
    public static bool Supported => (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        && RuntimeInformation.ProcessArchitecture == Architecture.X64 && HasLzcnt
        && Environment.GetEnvironmentVariable("CSLINUX_BBJIT_NATIVE") != "0";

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

    private const nuint ArenaSize = 512 << 20;
    /// <summary>Windows: the arena is reserved whole and committed in steps of this many bytes as code fills it.</summary>
    private const int CommitStep = 16 << 20;
    private readonly byte* _arena;
    private int _used, _stubsEnd, _committed;
    /// <summary>The links of the code's exits: {target code, link generation} each (data, apart from the code).</summary>
    private readonly ulong* _slots = (ulong*)NativeMemory.AllocZeroed(SlotCount * 16);
    private int _slotsUsed;
    private const int SlotCount = 1 << 22;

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

    public NativeCode(long miss, long helper)
    {
        if (s_win64)
        {
            _arena = (byte*)VirtualAlloc(0, ArenaSize, MemReserve, PageNoAccess);
            if (_arena == null) throw new InvalidOperationException("bbjit: VirtualAlloc of executable memory failed");
            Commit(CommitStep);
        }
        else
        {
            _arena = (byte*)Mmap(0, ArenaSize, 7, 0x22, -1, 0);
            if ((nint)_arena == -1) throw new InvalidOperationException("bbjit: mmap of executable memory failed");
            _committed = (int)ArenaSize;
        }
        Miss = miss;
        // The stubs, at the arena's start. Win64 keeps rsi and rdi too (which hold guest registers here):
        // eight registers and 8 bytes leave rsp aligned as six and 8 do on System V.
        var saved = s_win64
            ? (ReadOnlySpan<R>)[R.Rbx, R.Rbp, R.Rsi, R.Rdi, R.R12, R.R13, R.R14, R.R15]
            : (ReadOnlySpan<R>)[R.Rbx, R.Rbp, R.R12, R.R13, R.R14, R.R15];
        var a = new X64();
        foreach (var r in saved) a.Push(r);
        a.AluImm(X64.Sub, R.Rsp, 8);
        a.Mov(R.R15, s_win64 ? R.Rcx : R.Rdi);
        a.Mov(R.R11, s_win64 ? R.Rdx : R.Rsi);
        for (int g = 0; g < 32; g++)
            if (Map[g] != R.Rsp) a.Load(Map[g], new Mem(R.R15, L.X + 8 * g));
        a.Load(Budget, new Mem(R.R15, L.Budget));
        a.JmpReg(R.R11);
        int exit = a.Length;
        a.Store(new Mem(R.R15, L.Budget), Budget);
        for (int g = 0; g < 32; g++)
            if (Map[g] != R.Rsp) a.Store(new Mem(R.R15, L.X + 8 * g), Map[g]);
        a.AluImm(X64.Add, R.Rsp, 8);
        for (int k = saved.Length - 1; k >= 0; k--) a.Pop(saved[k]);
        a.Ret();
        int flags = a.Length;
        EmitFlagsStub(a);
        Span<int> missAt = stackalloc int[2];
        for (int w = 0; w < 2; w++)
        {
            missAt[w] = a.Length;
            EmitMissStub(a, w == 1, miss);
        }
        int helperAt = a.Length;
        EmitHelperStub(a, helper);
        a.CopyTo(_arena);
        Entry = (nint)_arena;
        Exit = (long)_arena + exit;
        Flags = (long)_arena + flags;
        for (int w = 0; w < 2; w++) MissStub[w] = (long)_arena + missAt[w];
        HelperStub = (long)_arena + helperAt;
        _used = _stubsEnd = (a.Length + 63) & ~63;
    }

    private static readonly string? s_dump = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_DUMP");

    /// <summary>Copies code in; 0 if the arena is full (empty it with <see cref="Clear"/>).</summary>
    public nint Add(X64 code, ulong pc = 0)
    {
        if (_used + code.Length > (int)ArenaSize) return 0;
        if (_used + code.Length > _committed) Commit(_used + code.Length);
        byte* at = _arena + _used;
        code.CopyTo(at);
        if (s_dump != null)
        {
            // Profiling: {address, length, guest pc, code} records.
            using var f = new FileStream(s_dump, FileMode.Append);
            Span<byte> head = stackalloc byte[20];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(head, (ulong)at);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(head[8..], code.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(head[12..], pc);
            f.Write(head);
            f.Write(new ReadOnlySpan<byte>(at, code.Length));
        }
        _used = (_used + code.Length + 15) & ~15;
        return (nint)at;
    }

    /// <summary>Drops every translation's code (none may be running).</summary>
    /// <summary>The assembler the emitter writes each translation with, reused (one thread translates).</summary>
    public X64 Assembler { get; } = new();

    /// <summary>Bytes of the arena in use (the stubs and the code).</summary>
    public int Used => _used;

    public void Clear() => (_used, _slotsUsed) = (_stubsEnd, 0);

    public bool Full => _used > (int)ArenaSize - (1 << 20) || _slotsUsed > SlotCount - 4096;

    /// <summary>A new link for an exit (unlinked), or 0 if there are none left (until <see cref="Clear"/>).</summary>
    public long NewSlot(int n = 1)
    {
        if (_slotsUsed + n > SlotCount) return 0;
        ulong* slot = _slots + 2 * _slotsUsed;
        _slotsUsed += n;
        new Span<ulong>(slot, 2 * n).Clear();
        return (long)slot;
    }

    /// <summary>Windows: commits the arena up to at least <paramref name="end"/> bytes (executable and writable).</summary>
    private void Commit(int end)
    {
        int to = (int)Math.Min((long)ArenaSize, ((long)end + CommitStep - 1) / CommitStep * CommitStep);
        if (VirtualAlloc((nint)(_arena + _committed), (nuint)(to - _committed), MemCommit, PageExecuteReadWrite) == 0)
            throw new InvalidOperationException("bbjit: VirtualAlloc could not commit executable memory");
        _committed = to;
    }

    public void Dispose()
    {
        if (_arena != null)
        {
            if (s_win64) VirtualFree((nint)_arena, 0, MemRelease);
            else Munmap((nint)_arena, ArenaSize);
        }
        NativeMemory.Free(_slots);
    }

    /// <summary>
    /// A TLB miss: the second way, else the managed fill (the caller-saved host registers that hold
    /// guest ones saved around it). Shared by every access, so that translated code keeps only a call.
    /// </summary>
    private static void EmitMissStub(X64 a, bool write, long miss)
    {
        int h = write ? 16 : 0;
        var slow = a.NewLabel();
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Tlb2 + h, R.Rcx));
        a.J(CC.NE, slow);
        a.Load(R.Rdx, new Mem(R.R15, L.Tlb2 + h + 8, R.Rcx));
        a.Alu(X64.Add, R.Rdx, R.Rax);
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
            a.Mov(R.Rcx, R.R15);
        }
        else
        {
            a.Mov(R.Rdi, R.R15);
            a.Mov(R.Rsi, R.Rax);
            a.Mov(R.Rdx, R.R11, false);
        }
        a.MovImm(R.R11, (ulong)miss);
        a.CallReg(R.R11);
        a.Mov(R.Rdx, R.Rax);
        a.AluImm(X64.Add, R.Rsp, frame);
        foreach (var r in (ReadOnlySpan<R>)[R.R10, R.R9, R.R8, R.Rdi, R.Rsi, R.Rax]) a.Pop(r);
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
            a.Mov(R.Rcx, R.R15);
        }
        else
        {
            a.Mov(R.Rdi, R.R15);
            a.Mov(R.Rsi, R.R11, false);
            a.Mov(R.Rdx, R.R11);
            a.Shift(X64.Shr, R.Rdx, 32);
        }
        a.MovImm(R.R11, (ulong)helper);
        a.CallReg(R.R11);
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

    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    private const uint PageNoAccess = 0x01, PageExecuteReadWrite = 0x40;

    [DllImport("kernel32", EntryPoint = "VirtualAlloc")]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32", EntryPoint = "VirtualFree")]
    private static extern int VirtualFree(nint address, nuint size, uint freeType);
}
