using System.Runtime.InteropServices;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// What happens when translated code faults (Linux, x64 and arm64). The verifier keeps translated
/// code to the state, the TLB's guest pages and its own arena, so a fault in the arena is a bug in
/// the JIT, not in the guest. Without this the process just dies of the signal. With it, a handler
/// in front of the runtime's own one prints where the fault was, which regions the dispatcher last
/// entered, the guest registers and the host's, and writes the same to a crash file. Then it
/// lets the signal kill the process, which is a hard stop, not a guess at a state to go on from.
/// </summary>
/// <remarks>
/// The handler's first part is a few instructions of machine code in a page of its own. It looks
/// the fault's pc up in the arenas' table and, when the pc is in none of them, jumps to the
/// handler the runtime installed, with the same arguments. Only a fault in translated code reaches
/// managed code. That code only runs on a thread that went into the arena through an unmanaged
/// call, so the runtime lets it in. The report allocates nothing: it formats into a stack buffer
/// and writes with write(2). CSLINUX_BBJIT_CRASH=0 leaves the signals to the runtime.
/// </remarks>
internal static unsafe class JitCrash
{
    private const int Slots = 32, RingEntries = 64;

    /// <summary>Per arena: {start, size, state, ring}; size 0: free.</summary>
    private static readonly ulong* s_table = (ulong*)NativeMemory.AllocZeroed(Slots * 32);

    /// <summary>The runtime's handler for each signal (sa_sigaction), what the trampoline goes on to.</summary>
    private static readonly ulong* s_old = (ulong*)NativeMemory.AllocZeroed(32 * 8);

    private static readonly int[] s_signals = [4, 5, 7, 8, 11]; // SIGILL, SIGTRAP, SIGBUS, SIGFPE, SIGSEGV

    private static bool s_installed;
    private static readonly object s_lock = new();
    private static byte* s_path;

    private static readonly bool s_enabled = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_CRASH") != "0";

    /// <summary>A ring of the last regions the dispatcher entered: {guest pc, host code} each, and the next slot's number in [0].</summary>
    public static ulong* NewRing() => (ulong*)NativeMemory.AllocZeroed((RingEntries + 1) * 16);

    public static void Record(ulong* ring, ulong pc, nint code)
    {
        ulong i = ring[0]++ % RingEntries;
        ring[2 + 2 * i] = pc;
        ring[3 + 2 * i] = (ulong)code;
    }

    /// <summary>Adds an arena (with its CPU's state and ring) to what the handler knows; the slot, or -1.</summary>
    public static int Register(nint start, nuint size, byte* state, ulong* ring, NativeCode nc)
    {
        if (!s_enabled || !OperatingSystem.IsLinux()) return -1;
        lock (s_lock)
        {
            if (!s_installed && !Install(nc)) return -1;
            for (int k = 0; k < Slots; k++)
            {
                ulong* e = s_table + 4 * k;
                if (e[1] != 0) continue;
                (e[0], e[2], e[3]) = ((ulong)start, (ulong)state, (ulong)ring);
                Volatile.Write(ref e[1], size);
                return k;
            }
            return -1;
        }
    }

    public static void Unregister(int slot)
    {
        if (slot < 0) return;
        lock (s_lock) Volatile.Write(ref s_table[4 * slot + 1], 0UL);
    }

    private static bool Install(NativeCode nc)
    {
        s_installed = true;
        // The crash file's name, made now: the handler makes no string.
        string dir = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_BUNDLE_DIR") is { Length: > 0 } d ? d : Path.Combine(Path.GetTempPath(), "cslinux-bbjit");
        byte[] path = System.Text.Encoding.UTF8.GetBytes(Path.Combine(dir, $"crash-{Environment.ProcessId}.txt") + "\0");
        s_path = (byte*)NativeMemory.Alloc((nuint)path.Length);
        path.CopyTo(new Span<byte>(s_path, path.Length));
        byte[] dirBytes = System.Text.Encoding.UTF8.GetBytes(dir + "\0");
        s_dir = (byte*)NativeMemory.Alloc((nuint)dirBytes.Length);
        dirBytes.CopyTo(new Span<byte>(s_dir, dirBytes.Length));

        nint page = Mmap(0, 4096, 3, 0x22, -1, 0);
        if (page == -1) return false;
        int length = NativeCode.IsArm64 ? EmitArm64((byte*)page) : EmitX64((byte*)page);
        if (Mprotect(page, 4096, 5) != 0) return false;
        nc.FlushForeign((byte*)page, length);
        var act = stackalloc byte[SigactionSize];
        var old = stackalloc byte[SigactionSize];
        foreach (int sig in s_signals)
        {
            NativeMemory.Clear(old, SigactionSize);
            if (Sigaction(sig, null, old) != 0) continue;
            ulong handler = *(ulong*)old;
            int flags = *(int*)(old + 136);
            // Only in front of a handler that takes the same arguments; a signal the runtime left
            // to the default goes to a managed default (it never comes from managed code here).
            s_old[sig] = (flags & SaSiginfo) != 0 && handler > 1 ? handler : (ulong)(delegate* unmanaged<int, nint, nint, void>)&Default;
            new ReadOnlySpan<byte>(old, SigactionSize).CopyTo(new Span<byte>(act, SigactionSize));
            *(ulong*)act = (ulong)page;
            *(int*)(act + 136) = flags | SaSiginfo | SaOnstack;
            Sigaction(sig, act, null);
        }
        return true;
    }

    private static byte* s_dir;

    private static readonly string[] s_x64Names = ["r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "rdi", "rsi", "rbp", "rbx", "rdx", "rax", "rcx", "rsp", "rip", "eflags"];

    /// <summary>
    /// Testing only (CSLINUX_BBJIT_INJECT=nre): a NullReferenceException from a fault, caught, after
    /// the handler is in place, to show that faults outside the arena still reach the runtime's handler.
    /// </summary>
    public static void TestRuntimeFault()
    {
        try
        {
            Console.Error.WriteLine($"bbjit: inject nre: {ReadField(null!)}");
        }
        catch (NullReferenceException)
        {
            Console.Error.WriteLine("bbjit: inject nre: caught");
        }
    }

    private sealed class Holder
    {
        public int Field;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int ReadField(Holder h) => h.Field;

    /// <summary>The top of the stack the report runs on (256 KiB).</summary>
    private static readonly byte* s_stackTop = (byte*)NativeMemory.AlignedAlloc(256 << 10, 64) + (256 << 10);

    // glibc's struct sigaction (x86-64 and aarch64): handler, a 128-byte mask, int flags, restorer.
    private const int SigactionSize = 152, SaSiginfo = 4, SaOnstack = 0x08000000;

    /// <summary>The pc in a ucontext_t: x86-64 gregs[REG_RIP]; aarch64 uc_mcontext.pc.</summary>
    private static int PcOffset => NativeCode.IsArm64 ? 440 : 168;

    private static int EmitX64(byte* page)
    {
        var a = new X64();
        int loop = a.NewLabel(), hit = a.NewLabel();
        a.Load(R.Rax, new Mem(R.Rdx, PcOffset));
        a.MovImm(R.R8, (ulong)s_table);
        a.MovImm(R.Rcx, Slots);
        a.Bind(loop);
        a.Mov(R.R9, R.Rax);
        a.Alu(X64.Sub, R.R9, new Mem(R.R8));
        a.Alu(X64.Cmp, R.R9, new Mem(R.R8, 8));
        a.J(CC.B, hit);
        a.AluImm(X64.Add, R.R8, 32);
        a.AluImm(X64.Sub, R.Rcx, 1);
        a.J(CC.NE, loop);
        // Not translated code: the runtime's handler for this signal (rdi), arguments as they are.
        a.MovImm(R.R8, (ulong)s_old);
        a.Mov(R.Rax, R.Rdi, false); // the signal number, an int: zero-extended
        a.Load(R.Rax, new Mem(R.R8, 0, R.Rax, 8));
        a.JmpReg(R.Rax);
        // Translated code: the report, on a stack of its own (the signal stack is small), then back
        // to the kernel's return, which runs the instruction again under the default action.
        a.Bind(hit);
        a.Mov(R.Rbx, R.Rsp);
        a.MovImm(R.Rsp, (ulong)s_stackTop);
        a.MovImm(R.Rax, (ulong)(delegate* unmanaged<int, nint, nint, void>)&Crashed);
        a.CallReg(R.Rax);
        a.Mov(R.Rsp, R.Rbx);
        a.Ret();
        a.CopyTo(page, page);
        return a.Length;
    }

    private static int EmitArm64(byte* page)
    {
        var a = new Arm64();
        a.Reset();
        int loop = a.NewLabel(), hit = a.NewLabel();
        a.Ldr(9, 2, PcOffset);
        a.MovImm(10, (ulong)s_table);
        a.MovImm(11, Slots);
        a.Bind(loop);
        a.Ldr(12, 10, 0);
        a.Sub(12, 9, 12);
        a.Ldr(13, 10, 8);
        a.Emit(0xeb0d019f); // cmp x12, x13
        a.BCond(3, hit); // b.lo
        a.AddImm(10, 10, 32);
        a.SubImm(11, 11, 1);
        a.Cbnz(11, loop);
        a.MovImm(16, (ulong)s_old);
        a.Emit(0xf8605a10); // ldr x16, [x16, w0, uxtw #3]
        a.Br(16);
        a.Bind(hit);
        a.Emit(0x910003f3); // mov x19, sp
        a.Mov(20, 30);
        a.MovImm(16, (ulong)s_stackTop);
        a.Emit(0x9100021f); // mov sp, x16
        a.MovImm(16, (ulong)(delegate* unmanaged<int, nint, nint, void>)&Crashed);
        a.Blr(16);
        a.Emit(0x9100027f); // mov sp, x19
        a.Mov(30, 20);
        a.Ret();
        a.Resolve();
        a.CopyTo(page);
        return a.Length;
    }

    [UnmanagedCallersOnly]
    private static void Default(int sig, nint info, nint uc) => ToDefault(sig);

    private static void ToDefault(int sig)
    {
        // The default action, and back: the instruction faults again and the signal ends the process.
        var act = stackalloc byte[SigactionSize];
        NativeMemory.Clear(act, SigactionSize);
        Sigaction(sig, act, null);
    }

    [UnmanagedCallersOnly]
    private static void Crashed(int sig, nint info, nint uc)
    {
        ToDefault(sig);
        try
        {
            Report(sig, info, uc);
        }
        catch
        {
        }
    }

    private static void Report(int sig, nint info, nint uc)
    {
        ulong pc = *(ulong*)(uc + PcOffset), addr = *(ulong*)(info + 16);
        ulong* e = null;
        for (int k = 0; k < Slots; k++)
            if (pc - s_table[4 * k] < s_table[4 * k + 1]) e = s_table + 4 * k;
        var w = new Writer(stackalloc byte[4096]);
        w.S("cslinux: bbjit: signal "); w.D((ulong)sig); w.S(" in translated code at arena+0x"); w.X(e != null ? pc - e[0] : pc);
        w.S(" (pc 0x"); w.X(pc); w.S("), fault address 0x"); w.X(addr); w.S("\n");
        w.S("  this is a bug in the block JIT, not in the guest: please report it with this text;\n");
        w.S("  --jit=none runs the guest without it, CSLINUX_BBJIT_VERIFY=sample checks translations as they run\n");
        if (e != null)
        {
            ulong* ring = (ulong*)e[3];
            w.S("  regions the dispatcher entered last (newest first; links run on from them):\n");
            ulong n = ring[0];
            for (ulong k = 0; k < Math.Min(n, 16UL); k++)
            {
                ulong i = (n - 1 - k) % RingEntries;
                w.S("    guest pc 0x"); w.X(ring[2 + 2 * i]); w.S(" code arena+0x"); w.X(ring[3 + 2 * i] - e[0]); w.S("\n");
            }
            byte* s = (byte*)e[2];
            w.S("  guest registers in the state (those kept in host registers are older):\n   ");
            for (int r = 0; r < 32; r++)
            {
                if (r == 31) w.S(" sp=");
                else { w.S(" x"); w.D((ulong)r); w.S("="); }
                w.X(*(ulong*)(s + L.X + 8 * r));
                if (r % 4 == 3) w.S("\n   ");
            }
            w.S(" nzcv="); w.X(*(uint*)(s + L.Nzcv)); w.S("\n");
        }
        w.S("  host registers:\n   ");
        int count = NativeCode.IsArm64 ? 31 : 18;
        for (int r = 0; r < count; r++)
        {
            // x86-64 gregs: r8-r15, rdi, rsi, rbp, rbx, rdx, rax, rcx, rsp, rip, eflags; aarch64 x0-x30 (from 184).
            if (NativeCode.IsArm64) { w.S(" x"); w.D((ulong)r); }
            else { w.S(" "); w.S(s_x64Names[r]); }
            w.S("=");
            w.X(*(ulong*)(uc + (NativeCode.IsArm64 ? 184 : 40) + 8 * r));
            if (r % 4 == 3) w.S("\n   ");
        }
        w.S("\n");
        Write(2, w);
        Mkdir(s_dir, 0x1ff);
        int fd = Open(s_path, 0x241, 0x1a4); // O_WRONLY | O_CREAT | O_TRUNC, 0644
        if (fd >= 0)
        {
            Write(fd, w);
            Close(fd);
            var p = new Writer(stackalloc byte[512]);
            p.S("cslinux: bbjit: written to "); for (byte* c = s_path; *c != 0; c++) p.B(*c); p.S("\n");
            Write(2, p);
        }
    }

    private static void Write(int fd, Writer w)
    {
        fixed (byte* b = w.Buf) WriteFd(fd, b, (nuint)w.Len);
    }

    /// <summary>Formats into a buffer of the stack (nothing allocated in a signal handler).</summary>
    private ref struct Writer(Span<byte> buf)
    {
        public Span<byte> Buf = buf;
        public int Len;

        public void B(byte c)
        {
            if (Len < Buf.Length) Buf[Len++] = c;
        }

        public void S(string s)
        {
            foreach (char c in s) B((byte)c);
        }

        public void X(ulong v)
        {
            int k = 60;
            while (k > 0 && (v >> k & 15) == 0) k -= 4;
            for (; k >= 0; k -= 4) B((byte)"0123456789abcdef"[(int)(v >> k & 15)]);
        }

        public void D(ulong v)
        {
            Span<byte> t = stackalloc byte[20];
            int n = 0;
            do t[n++] = (byte)('0' + v % 10); while ((v /= 10) != 0);
            while (n > 0) B(t[--n]);
        }
    }

    [DllImport("libc", EntryPoint = "sigaction")]
    private static extern int Sigaction(int sig, byte* act, byte* old);

    [DllImport("libc", EntryPoint = "mmap")]
    private static extern nint Mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [DllImport("libc", EntryPoint = "mprotect")]
    private static extern int Mprotect(nint addr, nuint length, int prot);

    [DllImport("libc", EntryPoint = "write")]
    private static extern nint WriteFd(int fd, byte* buf, nuint count);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open(byte* path, int flags, int mode);

    [DllImport("libc", EntryPoint = "mkdir")]
    private static extern int Mkdir(byte* path, int mode);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);
}
