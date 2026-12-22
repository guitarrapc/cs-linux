// The process that runs the guest's EL0 code for DirectCpu (arm64 Linux; no libc). DirectCpu starts
// one as the "zygote", which forks one more for each guest address space it is asked for. Such a
// process has only this program, its mailbox and the guest's pages mapped. The guest's code runs in
// it unchanged: seccomp turns each of its system calls into SIGSYS, its page faults are SIGSEGV,
// and the handler hands both to DirectCpu, which edits the signal frame and lists mappings to make.
//
// Build: scripts/build-direct-stub.sh (the result, stub.elf, is embedded in CsLinux.Core).
// argv: the guest memory's fd, the mailboxes' fd. DirectCpu.cs has the same layout as struct mail.
typedef unsigned long u64;
typedef unsigned int u32;
typedef unsigned short u16;
typedef unsigned char u8;

#define BASE 0x5a5a00000000ul // the program (the linker's -Ttext-segment), then the mailbox
#define MAIL (BASE + 0x100000)
#define END (BASE + 0x200000)
#define TOP (1ul << 48)
#define SLOT 65536ul
#define OPS 4096ul
#define ALTSTACK 24576ul

enum { NR_close = 57, NR_exit_group = 94, NR_futex = 98, NR_sigaltstack = 132, NR_sigaction = 134,
       NR_sigreturn = 139, NR_prctl = 167, NR_munmap = 215, NR_clone = 220, NR_mmap = 222 };

struct op { u64 va, off, len, prot; }; // prot 0: unmap; len 0: unmap everything
struct mail {
  u32 turn;       // 0: this process's, 1: DirectCpu's
  u32 host_waits; // DirectCpu is in FUTEX_WAIT (or about to be)
  u32 stub_waits; // this process is
  u32 sig;        // why the guest stopped; for the zygote's mailbox, the slot asked for
  u64 frame;      // the signal frame's ucontext
  u32 nops, failed, again, spin;
  u64 tpidr;
  u32 pid, error;
};
#define M ((struct mail *)MAIL)

static int ram;

static inline long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d,
                x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
  return x0;
}
static __attribute__((noreturn)) void die(int code) { for (;;) sys(NR_exit_group, code, 0, 0, 0, 0, 0); }

asm(".text\nrestorer: mov x8, #139\n svc #0");
extern const char restorer[];

// Gives the turn to DirectCpu and waits to get it back.
static void hand(struct mail *m) {
  __atomic_store_n(&m->turn, 1, __ATOMIC_SEQ_CST);
  if (__atomic_load_n(&m->host_waits, __ATOMIC_SEQ_CST)) sys(NR_futex, (long)&m->turn, 1, 1, 0, 0, 0);
  for (u32 n = m->spin; n != 0; n--) {
    if (__atomic_load_n(&m->turn, __ATOMIC_ACQUIRE) == 0) return;
    asm volatile("isb");
  }
  __atomic_store_n(&m->stub_waits, 1, __ATOMIC_SEQ_CST);
  while (__atomic_load_n(&m->turn, __ATOMIC_SEQ_CST) != 0) sys(NR_futex, (long)&m->turn, 0, 1, 0, 0, 0);
  __atomic_store_n(&m->stub_waits, 0, __ATOMIC_RELAXED);
}

static long unmap_all(void) {
  long a = sys(NR_munmap, 0, BASE, 0, 0, 0, 0), b = sys(NR_munmap, END, TOP - END, 0, 0, 0, 0);
  return a ? a : b;
}

// The instruction cache may hold what a page newly mapped as code had before.
static void sync_code(u64 va, u64 len) {
  u64 ctr;
  asm volatile("mrs %0, ctr_el0" : "=r"(ctr));
  u64 d = 4ul << (ctr >> 16 & 15), i = 4ul << (ctr & 15);
  if (!(ctr >> 28 & 1)) for (u64 a = va; a < va + len; a += d) asm volatile("dc cvau, %0" :: "r"(a));
  asm volatile("dsb ish");
  if (!(ctr >> 29 & 1)) for (u64 a = va; a < va + len; a += i) asm volatile("ic ivau, %0" :: "r"(a));
  asm volatile("dsb ish\n isb");
}

static u32 apply(struct mail *m) {
  struct op *o = (struct op *)(MAIL + OPS);
  for (u32 i = 0, n = m->nops; i < n; i++, o++) {
    long r;
    if (o->len == 0) r = unmap_all();
    else if (o->prot == 0) r = sys(NR_munmap, o->va, o->len, 0, 0, 0, 0);
    else {
      r = sys(NR_mmap, o->va, o->len, o->prot, 0x11 /* MAP_SHARED | MAP_FIXED */, ram, o->off);
      if (r == (long)o->va) { r = 0; if (o->prot & 4) sync_code(o->va, o->len); }
      else if (r >= 0) r = -1;
    }
    if (r) return (u32)-r;
  }
  return 0;
}

static void on_signal(int sig, void *info, void *frame) {
  struct mail *m = M;
  u64 t;
  asm volatile("mrs %0, tpidr_el0" : "=r"(t));
  m->tpidr = t;
  m->sig = sig;
  m->frame = (u64)frame;
  do {
    hand(m);
    m->failed = apply(m);
  } while (m->failed || m->again);
  t = m->tpidr;
  asm volatile("msr tpidr_el0, %0" :: "r"(t));
}

struct filter { u16 code; u8 jt, jf; u32 k; };
#define ST(c, k) { c, 0, 0, k }
#define J(c, k, t, f) { c, t, f, k }

static __attribute__((noreturn)) void space(u32 slot, int mail) {
  if (sys(NR_mmap, MAIL, SLOT, 3, 0x11, mail, slot * SLOT) != (long)MAIL) die(10);
  sys(NR_close, mail, 0, 0, 0, 0, 0);
  sys(NR_prctl, 1 /* PR_SET_PDEATHSIG */, 9, 0, 0, 0, 0);
  // The guest is not told of pointer authentication: its hint-space instructions do nothing.
  sys(NR_prctl, 60 /* PR_PAC_SET_ENABLED_KEYS */, 15, 0, 0, 0, 0);
  // The counter the guest sees is its CPU's (kwemu's): reads trap. Linux 6.12 and later.
  if (sys(NR_prctl, 26 /* PR_SET_TSC */, 2 /* PR_TSC_SIGSEGV */, 0, 0, 0, 0)) die(11);
  struct { u64 sp; int flags; u64 size; } ss = { MAIL + ALTSTACK, 0, SLOT - ALTSTACK };
  if (sys(NR_sigaltstack, (long)&ss, 0, 0, 0, 0, 0)) die(12);
  // SA_SIGINFO | SA_ONSTACK | SA_RESTORER, every signal held while the handler runs.
  struct { void *h; u64 flags; const void *r; u64 mask; } sa = { on_signal, 4 | 0x08000000 | 0x04000000, restorer, ~0ul };
  static const u8 sigs[] = { 4 /* ILL */, 5 /* TRAP */, 7 /* BUS */, 8 /* FPE */, 11 /* SEGV */, 23 /* URG */, 31 /* SYS */ };
  for (u32 i = 0; i < sizeof sigs; i++) if (sys(NR_sigaction, sigs[i], (long)&sa, 0, 8, 0, 0)) die(13);
  // System calls only from this program's code, and only those the handler makes.
  const u32 hi = BASE >> 32, lo = (u32)BASE, end = (u32)MAIL;
  struct filter f[] = {
    ST(0x20, 4), J(0x15, 0xc00000b7, 1, 0), ST(0x06, 0x80000000), // AUDIT_ARCH_AARCH64, or killed
    ST(0x20, 12), J(0x15, hi, 0, 8),
    ST(0x20, 8), J(0x35, lo, 0, 6), J(0x35, end, 5, 0),
    ST(0x20, 0), J(0x15, NR_mmap, 4, 0), J(0x15, NR_munmap, 3, 0), J(0x15, NR_futex, 2, 0), J(0x15, NR_sigreturn, 1, 0),
    ST(0x06, 0x00030000), // SECCOMP_RET_TRAP
    ST(0x06, 0x7fff0000) }; // SECCOMP_RET_ALLOW
  struct { u16 n; struct filter *f; } prog = { sizeof f / sizeof *f, f };
  if (sys(NR_prctl, 38 /* PR_SET_NO_NEW_PRIVS */, 1, 0, 0, 0, 0)) die(14);
  if (sys(NR_prctl, 22 /* PR_SET_SECCOMP */, 2, (long)&prog, 0, 0, 0)) die(15);
  // The first stop: DirectCpu gets a signal frame to put the guest's registers in.
  asm volatile("udf #0");
  __builtin_unreachable();
}

static __attribute__((noreturn, used)) void start(int ram_fd, int mail) {
  ram = ram_fd;
  struct mail *m = M;
  if (sys(NR_mmap, MAIL, SLOT, 3, 0x11, mail, 0) != (long)MAIL) die(20);
  if (unmap_all()) die(21); // a host with fewer address bits
  sys(NR_prctl, 1, 9, 0, 0, 0, 0);
  struct { u64 h, flags, r, mask; } ign = { 1 /* SIG_IGN: no zombies */, 0, 0, 0 };
  sys(NR_sigaction, 17, (long)&ign, 0, 8, 0, 0);
  for (;;) {
    hand(m);
    u32 slot = m->sig;
    long pid = sys(NR_clone, 17 /* SIGCHLD */, 0, 0, 0, 0, 0);
    if (pid == 0) space(slot, mail);
    m->pid = pid < 0 ? 0 : (u32)pid;
    m->error = pid < 0 ? (u32)-pid : 0;
  }
}

// The kernel's stack goes with everything else that is not the program's: a stack of its own.
static u8 stack[32768] __attribute__((aligned(16)));
static __attribute__((used)) int number(const char *s) { int n = 0; while (*s) n = n * 10 + (*s++ - '0'); return n; }
__attribute__((used)) static void args(u64 *sp) {
  int r = number((const char *)sp[2]), l = number((const char *)sp[3]);
  register long x0 asm("x0") = r, x1 asm("x1") = l;
  asm volatile("mov sp, %2\n b start" :: "r"(x0), "r"(x1), "r"(stack + sizeof stack));
  __builtin_unreachable();
}
asm(".text\n.globl _start\n_start: mov x0, sp\n b args");
