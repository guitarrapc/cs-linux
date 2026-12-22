// The first program of an engine process (MachineConfig.Sandbox): puts the process under Landlock
// and no_new_privs, then executes the engine. Landlock binds the thread that asks for it and what
// that thread starts, so it has to be in place before the .NET runtime starts its threads, which
// managed code cannot be. The seccomp filter, which can bind all threads, comes later, from the
// engine itself, once the runtime has loaded what it needs (SeccompFilter.cs).
//
// No libc, so that it is a few KiB and starts at once. Built by build-launcher.sh.
//
//   launcher <own fd> [<path the engine may read>...] -- <program> [args...]
//
// Exit codes: 201 no Landlock, 202 a step of it failed, 203 the program could not be executed.

typedef unsigned long u64;
typedef unsigned int u32;
typedef int s32;

#if defined(__x86_64__)
enum { SYS_write = 1, SYS_close = 3, SYS_execve = 59, SYS_exit_group = 231, SYS_prctl = 157, SYS_openat = 257, SYS_prlimit64 = 302, SYS_fstat = 5 };
static long sys(long n, long a, long b, long c, long d, long e)
{
    long r;
    register long r10 __asm__("r10") = d;
    register long r8 __asm__("r8") = e;
    __asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8) : "rcx", "r11", "memory");
    return r;
}
__asm__(".globl _start\n_start: mov %rsp, %rdi\nand $-16, %rsp\ncall run\n");
#elif defined(__aarch64__)
enum { SYS_write = 64, SYS_close = 57, SYS_execve = 221, SYS_exit_group = 94, SYS_prctl = 167, SYS_openat = 56, SYS_prlimit64 = 261, SYS_fstat = 80 };
static long sys(long n, long a, long b, long c, long d, long e)
{
    register long x8 __asm__("x8") = n;
    register long x0 __asm__("x0") = a;
    register long x1 __asm__("x1") = b;
    register long x2 __asm__("x2") = c;
    register long x3 __asm__("x3") = d;
    register long x4 __asm__("x4") = e;
    __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4) : "memory");
    return x0;
}
__asm__(".globl _start\n_start: mov x0, sp\nbl run\n");
#else
#error "no launcher for this architecture"
#endif
enum { SYS_landlock_create_ruleset = 444, SYS_landlock_add_rule = 445, SYS_landlock_restrict_self = 446 };

enum { O_PATH = 010000000, O_CLOEXEC = 02000000, AT_FDCWD = -100, PR_SET_NO_NEW_PRIVS = 38, RLIMIT_CORE = 4 };

struct ruleset { u64 fs, net, scoped; };
struct __attribute__((packed)) path_rule { u64 access; s32 fd; };

static void die(int code, const char *what)
{
    const char *p = what;
    while (*p) p++;
    sys(SYS_write, 2, (long)what, p - what, 0, 0);
    sys(SYS_write, 2, (long)"\n", 1, 0, 0);
    for (;;) sys(SYS_exit_group, code, 0, 0, 0, 0);
}

__attribute__((used, noreturn)) void run(long *sp)
{
    long argc = sp[0];
    char **argv = (char **)(sp + 1), **envp = argv + argc + 1;
    long i = 1;
    if (argc < 4) die(202, "launcher: arguments");

    // Its own file, which the engine has no use for.
    long own = 0;
    for (char *p = argv[i++]; *p >= '0' && *p <= '9'; p++) own = own * 10 + (*p - '0');
    if (own > 2) sys(SYS_close, own, 0, 0, 0, 0);

    long abi = sys(SYS_landlock_create_ruleset, 0, 0, 1 /* the version */, 0, 0);
    if (abi < 1) die(201, "this kernel has no Landlock, or it is turned off");

    // Every access the kernel knows is handled, and so denied unless a rule allows it.
    struct ruleset rs = { 0, 0, 0 };
    rs.fs = abi >= 5 ? 0xffff : abi >= 3 ? 0x7fff : abi == 2 ? 0x3fff : 0x1fff;
    if (abi >= 4) rs.net = 3;    // TCP bind and connect
    if (abi >= 6) rs.scoped = 3; // abstract UNIX sockets and signals of processes outside
    long rules = sys(SYS_landlock_create_ruleset, (long)&rs, abi >= 6 ? 24 : abi >= 4 ? 16 : 8, 0, 0, 0);
    if (rules < 0) die(202, "landlock_create_ruleset failed");

    for (; i < argc && !(argv[i][0] == '-' && argv[i][1] == '-' && !argv[i][2]); i++)
    {
        long fd = sys(SYS_openat, AT_FDCWD, (long)argv[i], O_PATH | O_CLOEXEC, 0, 0);
        if (fd < 0) continue; // not on this system: nothing to allow
        char st[256];
        if (sys(SYS_fstat, fd, (long)st, 0, 0, 0) < 0) die(202, "fstat failed");
#if defined(__x86_64__)
        u32 mode = *(u32 *)(st + 24);
#else
        u32 mode = *(u32 *)(st + 16);
#endif
        // execute, read a file, and for a directory list it
        struct path_rule rule = { (mode & 0170000) == 0040000 ? 1 | 4 | 8 : 1 | 4, (s32)fd };
        if (sys(SYS_landlock_add_rule, rules, 1, (long)&rule, 0, 0) < 0) die(202, "landlock_add_rule failed");
        sys(SYS_close, fd, 0, 0, 0, 0);
    }
    if (++i >= argc) die(202, "launcher: no program");

    // No core file of a process that holds a guest's memory.
    u64 none[2] = { 0, 0 };
    sys(SYS_prlimit64, 0, RLIMIT_CORE, (long)none, 0, 0);
    if (sys(SYS_prctl, PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) < 0) die(202, "no_new_privs failed");
    if (sys(SYS_landlock_restrict_self, rules, 0, 0, 0, 0) < 0) die(202, "landlock_restrict_self failed");
    sys(SYS_close, rules, 0, 0, 0, 0);
    sys(SYS_execve, (long)argv[i], (long)(argv + i), (long)envp, 0, 0);
    die(203, "the engine's program could not be executed");
    __builtin_unreachable();
}
