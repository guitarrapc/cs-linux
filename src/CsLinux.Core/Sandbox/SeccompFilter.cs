using System.Runtime.InteropServices;

namespace CsLinux.Sandbox;

/// <summary>
/// The system calls an engine process may make once it has started (<see cref="MachineConfig.Sandbox"/>):
/// memory, its own threads, clocks, randomness, and reading and writing the descriptors it already
/// has. Nothing that opens, names, creates or reaches anything else is on the list, so what a guest
/// that has taken the engine over can still do is compute, and speak the protocol of
/// <see cref="EngineWire"/> to the process that started it.
/// </summary>
/// <remarks>
/// Installed with SECCOMP_FILTER_FLAG_TSYNC: every thread of the process has the filter, the
/// runtime's own included, and a filter cannot be taken off. A call that is not on the list fails
/// with EPERM, except clone3, whose arguments a filter cannot read: ENOSYS makes the C library use
/// clone, whose flags are checked to be those of a thread of this process.
/// </remarks>
internal static unsafe class SeccompFilter
{
    private const uint RetAllow = 0x7fff0000, RetErrno = 0x00050000, RetKillProcess = 0x80000000;
    private const uint EPERM = 1, ENOSYS = 38;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Insn
    {
        public ushort Code;
        public byte Jt, Jf;
        public uint K;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Prog
    {
        public ushort Length;
        public Insn* Filter;
    }

    /// <summary>What a call's argument must be: its value, or its bits under a mask.</summary>
    internal readonly record struct Arg(int Index, ulong Mask, ulong Value);

    /// <summary>A system call by its number on x64 and arm64 (-1: the architecture has none), with what its arguments must be.</summary>
    internal readonly record struct Rule(string Name, int X64, int Arm64, params Arg[] Args);

    private const ulong All = ulong.MaxValue, Low = 0xffffffff;
    private const ulong CloneVm = 0x100, CloneSighand = 0x800, CloneThread = 0x10000;
    /// <summary>CLONE_NEWTIME (in the signal's bits), NEWNS, NEWCGROUP, NEWUTS, NEWIPC, NEWUSER, NEWPID, NEWNET, PTRACE, VFORK, IO.</summary>
    private const ulong CloneNever = 0xff | 0x20000 | 0x2000000 | 0x4000000 | 0x8000000 | 0x10000000 | 0x20000000 | 0x40000000 | 0x2000 | 0x4000 | 0x80000000;

    /// <param name="signals">The engine has processes that run the guest's code (<see cref="Jit.Direct.Zygote"/>).</param>
    internal static Rule[] Rules(int pid, bool signals = false) =>
    [
        // The most used first: a filter is run from its start at every call.
        new("futex", 202, 98),
        new("sched_yield", 24, 124),
        new("read", 0, 63),
        new("write", 1, 64),
        new("clock_nanosleep", 230, 115),
        new("clock_gettime", 228, 113),
        new("sched_setaffinity", 203, 122),
        new("madvise", 28, 233),
        new("mprotect", 10, 226),
        new("mmap", 9, 222),
        new("munmap", 11, 215),
        new("mremap", 25, 216),
        new("brk", 12, 214),
        new("mlock", 149, 228),
        new("munlock", 150, 229),
        new("memfd_create", 319, 279),
        new("ftruncate", 77, 46),
        new("membarrier", 324, 283),
        new("get_mempolicy", 239, 236),
        new("close", 3, 57),
        new("lseek", 8, 62),
        new("pread64", 17, 67),
        new("poll", 7, -1),
        new("ppoll", 271, 73),
        new("getrandom", 318, 278),
        new("clone", 56, 220, new Arg(0, CloneVm | CloneSighand | CloneThread | CloneNever, CloneVm | CloneSighand | CloneThread)),
        new("set_robust_list", 273, 99),
        new("rseq", 334, 293),
        new("exit", 60, 93),
        new("exit_group", 231, 94),
        new("gettid", 186, 178),
        new("getpid", 39, 172),
        new("sched_getaffinity", 204, 123),
        new("sched_getcpu", 309, 168),
        new("sched_getscheduler", 145, 120),
        new("sched_getparam", 143, 121),
        new("sched_get_priority_max", 146, 125),
        new("sched_get_priority_min", 147, 126),
        // A pipe joins only this process with itself.
        new("pipe2", 293, 59),
        new("rt_sigaction", 13, 134),
        new("rt_sigprocmask", 14, 135),
        new("rt_sigreturn", 15, 139),
        new("sigaltstack", 131, 132),
        // A signal to a thread of this process only (the runtime suspends its threads so).
        new("tgkill", 234, 131, new Arg(0, Low, (uint)pid)),
        new("restart_syscall", 219, 128),
        new("nanosleep", 35, 101),
        new("clock_getres", 229, 114),
        new("gettimeofday", 96, 169),
        new("sysinfo", 99, 179),
        new("getrusage", 98, 165),
        // Its own limits, to read.
        new("prlimit64", 302, 261, new Arg(0, Low, 0), new Arg(2, All, 0)),
        // The name of a thread, and of a mapping.
        new("prctl", 157, 167, new Arg(0, Low, 15)),
        new("prctl", 157, 167, new Arg(0, Low, 0x53564d41)),
        .. signals ? Signals : [],
    ];

    /// <summary>
    /// Whether a process is there, SIGKILL and SIGURG, by a descriptor. The filter cannot tell whose it is:
    /// Landlock can, and lets a signal go to processes under the same rules only (from its version 6).
    /// </summary>
    private static Rule[] Signals =>
    [
        new("pidfd_open", 434, 434, new Arg(1, Low, 0)),
        .. new uint[] { 0, 9, 23 }.Select(s => new Rule("pidfd_send_signal", 424, 424, new Arg(1, Low, s), new Arg(2, All, 0), new Arg(3, Low, 0))),
    ];

    /// <summary>The filter's program for this architecture.</summary>
    internal static Insn[] Build(Architecture arch, int pid, bool signals = false)
    {
        bool x64 = arch == Architecture.X64;
        uint audit = arch switch
        {
            Architecture.X64 => 0xC000003E,
            Architecture.Arm64 => 0xC00000B7,
            _ => throw new PlatformNotSupportedException($"no system call filter for {arch}"),
        };
        const ushort Load = 0x20, JumpEq = 0x15, JumpGe = 0x35, And = 0x54, Return = 0x06;
        const uint Nr = 0, Arch = 4, Args = 16;
        var p = new List<Insn>();
        void Op(ushort code, uint k, int jt = 0, int jf = 0) => p.Add(new Insn { Code = code, Jt = checked((byte)jt), Jf = checked((byte)jf), K = k });

        // A call by another architecture's table (int 0x80, x32) has other numbers: nothing makes one.
        Op(Load, Arch);
        Op(JumpEq, audit, 1);
        Op(Return, RetKillProcess);
        Op(Load, Nr);
        if (x64)
        {
            Op(JumpGe, 0x40000000, 0, 1);
            Op(Return, RetKillProcess);
        }
        Op(JumpEq, 435, 0, 1); // clone3
        Op(Return, RetErrno | ENOSYS);
        foreach (var r in Rules(pid, signals))
        {
            int nr = x64 ? r.X64 : r.Arm64;
            if (nr < 0) continue;
            if (r.Args.Length == 0)
            {
                Op(JumpEq, (uint)nr, 0, 1);
                Op(Return, RetAllow);
                continue;
            }
            // Each argument's halves: load, mask, compare; a difference goes on to the next rule,
            // which needs the number loaded again.
            int body = r.Args.Length * 6;
            Op(JumpEq, (uint)nr, 0, body + 2);
            int left = body;
            foreach (var a in r.Args)
            {
                for (int half = 0; half < 2; half++)
                {
                    Op(Load, Args + (uint)a.Index * 8 + (uint)half * 4);
                    Op(And, (uint)(a.Mask >> (32 * half)));
                    left -= 3;
                    // Past the rest of the checks and the return.
                    Op(JumpEq, (uint)((a.Value & a.Mask) >> (32 * half)), 0, left + 1);
                }
            }
            Op(Return, RetAllow);
            Op(Load, Nr);
        }
        Op(Return, RetErrno | EPERM);
        return [.. p];
    }

    /// <summary>Puts every thread of this process under the filter, for good.</summary>
    /// <exception cref="SandboxException">The kernel refused it.</exception>
    public static void Install(bool signals = false)
    {
        const int PR_SET_DUMPABLE = 4, PR_SET_NO_NEW_PRIVS = 38;
        const uint SECCOMP_SET_MODE_FILTER = 1, TSYNC = 1;
        // Not dumpable: no other process of the user can read the guest's memory through /proc or ptrace.
        if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0) throw new SandboxException($"prctl(PR_SET_DUMPABLE) failed (errno {Marshal.GetLastPInvokeError()})");
        if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) throw new SandboxException($"prctl(PR_SET_NO_NEW_PRIVS) failed (errno {Marshal.GetLastPInvokeError()})");
        var program = Build(RuntimeInformation.ProcessArchitecture, Environment.ProcessId, signals);
        long nr = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 317 : 277;
        fixed (Insn* f = program)
        {
            var prog = new Prog { Length = checked((ushort)program.Length), Filter = f };
            long r = syscall(nr, SECCOMP_SET_MODE_FILTER, TSYNC, &prog);
            if (r < 0) throw new SandboxException($"this kernel or container has no seccomp filters (errno {Marshal.GetLastPInvokeError()})");
            // With TSYNC a positive answer is the thread that could not be put under it.
            if (r > 0) throw new SandboxException($"seccomp could not bind thread {r} of the engine");
        }
    }

    /// <summary>What this system lacks of the engine process's wall (Linux, Landlock, seccomp filters), asked without making one; null when it has all.</summary>
    public static string? Missing()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return "it needs Linux on x64 or arm64";
        const uint SECCOMP_GET_ACTION_AVAIL = 2;
        if (LandlockVersion() < 1) return "this kernel or container has no Landlock";
        uint action = RetErrno;
        long nr = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 317 : 277;
        return syscall(nr, SECCOMP_GET_ACTION_AVAIL, 0, (Prog*)&action) == 0 ? null : "this kernel or container has no seccomp filters";
    }

    /// <summary>The version of the kernel's Landlock, or less than 1: asked with no ruleset, the call answers with it.</summary>
    public static long LandlockVersion() => landlock_version(444 /* landlock_create_ruleset */, 0, 0, 1);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long landlock_version(long nr, nint attributes, nuint size, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint a, nuint b, nuint c, nuint d);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long nr, uint op, uint flags, Prog* args);
}
