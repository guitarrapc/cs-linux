// The process that runs the guest's EL0 code for DirectCpu (arm64 Linux; no libc). DirectCpu starts
// one as the "zygote", which forks one more for each guest address space it is asked for. Such a
// process has only this program, its mailbox and the guest's pages mapped. The guest's code runs in
// it unchanged: seccomp turns each of its system calls into SIGSYS, its page faults are SIGSEGV,
// and the handler hands both to DirectCpu, which edits the signal frame and lists mappings to make.
//
// The guest's code can jump into this program, and write to the mailbox. What it gains by that:
// - seccomp allows few system calls, each at one instruction and with checked arguments. A mapping
//   can only be of the guest's memory, never over this program or its mailbox, and the code after
//   the call ends the process unless DirectCpu's list, read-only here, has that mapping.
// - DirectCpu takes the guest for stopped only by a number in a file (the "attest" words) that
//   just one instruction here can write. The code after it waits for DirectCpu and then does what
//   the list says before anything else runs, with registers and read-only memory alone. So a page
//   taken from the guest while it is stopped is gone before its code goes on.
// - A signal frame is in the mailbox, so who writes one decides where the process goes on. No signal
//   is handled before the system call rules are on (space()): an engine that a guest has taken over
//   gets no more from such a process than the guest's code does.
// So the guest's code gets no page that its page tables do not give it, and keeps none that they
// took. The process has two files open: the guest's memory and the attest words.
//
// Build: scripts/build-direct-stub.sh (the result, stub.elf, is embedded in CsLinux.Core).
// argv: the fds of the guest's memory, the mailboxes and the attest words, 1 when no other process may
// look into these (an engine's, MachineSandbox.Process), and the id of the process that starts it.
// DirectCpu.cs has the same layouts.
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

enum { NR_dup3 = 24, NR_fcntl = 25, NR_close = 57, NR_pwrite = 68, NR_exit_group = 94, NR_futex = 98, NR_sigaltstack = 132, NR_sigaction = 134, NR_sigprocmask = 135, NR_sigreturn = 139,
       NR_prctl = 167, NR_getpid = 172, NR_getppid = 173, NR_munmap = 215, NR_clone = 220, NR_mmap = 222, NR_mprotect = 226, NR_close_range = 436 };
// The files' numbers here.
#define RAM_FD 100
#define ATTEST_FD 101
#define MAIL_FD 102
#define ATTEST (MAIL + SLOT) // the attest words, read-only (for the futex)
#define ATTEST_SIZE 8192ul

struct op { u64 va, off, len, prot; }; // prot 0: unmap; len 0: unmap everything
struct mail {
  u32 turn;       // the zygote's mailbox: 0: the zygote's, 1: DirectCpu's
  u32 pad0;
  u32 stub_waits; // it is in FUTEX_WAIT (or about to be)
  u32 sig;        // why the guest stopped; for the zygote's mailbox, the slot asked for
  u64 frame;      // the signal frame's ucontext
  u32 failed;     // the error of the last list
  u32 pid, error; // the zygote's answer
  u32 pad;
  u64 tpidr;
};
#define M ((struct mail *)MAIL)
// Read-only here: only DirectCpu writes it. The attest word gets the number when the guest
// stops: it is stopped until DirectCpu writes the next one.
struct list { u32 number, pad; u64 n; u32 again, pad1, spin, attest, host_waits, pad2[7]; struct op ops[]; };
#define L ((const struct list *)(MAIL + OPS))

static inline long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d,
                x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
  return x0;
}
static __attribute__((noreturn)) void die(int code) { for (;;) sys(NR_exit_group, code, 0, 0, 0, 0, 0); }

// The handler's system calls. seccomp knows each by the address after its SVC (at_*).
//
// stop_call: tells DirectCpu that the guest is stopped, waits for its turn to end, and does what
// the list says. Whoever comes to the first SVC, by whatever way, goes through all of it: from there
// on it relies on no register it was given, and on no memory that the guest can write.
asm(".text\n"
    ".macro list r\n movz \\r, #0x1000\n movk \\r, #0x10, lsl #16\n movk \\r, #0x5a5a, lsl #32\n .endm\n"
    "restorer: mov x8, #139\n svc #0\nat_sigreturn: udf #0\n"
    "stop_call:\n"
    " list x16\n mov x0, #101\n mov x1, x16\n mov x2, #4\n ldr w3, [x16, #28]\n mov x8, #68\n dmb ish\n svc #0\nat_stop:\n"
    " dmb ish\n list x16\n sub x17, x16, #0x1000\n"
    " ldr w9, [x16, #32]\n cbz w9, 1f\n"
    // DirectCpu sleeps on the attest word.
    " add x0, x17, #0x10, lsl #12\n ldr w9, [x16, #28]\n add x0, x0, x9\n mov x1, #1\n mov x2, #1\n mov x3, #0\n mov x4, #0\n mov x5, #0\n mov x8, #98\n svc #0\nat_wake:\n"
    // Until the number is not the attest word's any more. Both are read each time: they are read-only
    // here, and a register may be the guest's.
    "1: ldr w10, [x16, #24]\n"
    "2: ldr w9, [x16, #28]\n add x12, x17, #0x10, lsl #12\n ldr w11, [x12, x9]\n ldar w12, [x16]\n cmp w12, w11\n b.ne 6f\n cbz w10, 4f\n sub w10, w10, #1\n isb\n b 2b\n"
    "4: mov w9, #1\n str w9, [x17, #8]\n dmb ish\n mov x0, x16\n mov x1, #0\n mov w2, w11\n mov x3, #0\n mov x4, #0\n mov x5, #0\n mov x8, #98\n svc #0\nat_wait:\n b 2b\n"
    // The list: x13 the index, x14 the entry, x15 not 0 in the first half of "unmap everything".
    "6: str wzr, [x17, #8]\n mov x13, #0\n"
    "10: ldr x9, [x16, #8]\n cmp x13, x9\n b.hs 20f\n"
    " add x14, x16, x13, lsl #5\n add x14, x14, #64\n mov x15, #0\n"
    " ldp x0, x5, [x14]\n ldp x1, x2, [x14, #16]\n cbz x1, 12f\n cbz x2, 11f\n"
    " mov x3, #0x11\n mov x4, #100\n mov x8, #222\n svc #0\nat_map:\n"
    " tbnz x0, #63, 30f\n"
    // The registers are what the kernel was given, wherever its caller came from.
    " list x16\n sub x17, x16, #0x1000\n ldr x9, [x16, #8]\n cmp x13, x9\n b.hs 40f\n"
    " add x14, x16, x13, lsl #5\n add x14, x14, #64\n ldp x9, x10, [x14]\n ldp x11, x12, [x14, #16]\n"
    " cmp x0, x9\n ccmp x5, x10, #0, eq\n ccmp x1, x11, #0, eq\n ccmp x2, x12, #0, eq\n b.ne 40f\n"
    " tbz x2, #2, 19f\n"
    // Code: the instruction cache may hold what the page had before.
    " mrs x9, ctr_el0\n add x11, x0, x1\n tbnz x9, #28, 15f\n ubfx x10, x9, #16, #4\n mov x12, #4\n lsl x10, x12, x10\n mov x12, x0\n"
    "14: dc cvau, x12\n add x12, x12, x10\n cmp x12, x11\n b.lo 14b\n"
    "15: dsb ish\n tbnz x9, #29, 17f\n and x10, x9, #15\n mov x12, #4\n lsl x10, x12, x10\n mov x12, x0\n"
    "16: ic ivau, x12\n add x12, x12, x10\n cmp x12, x11\n b.lo 16b\n"
    "17: dsb ish\n isb\n b 19f\n"
    "12: mov x15, #1\n mov x0, #0\n movz x1, #0x5a5a, lsl #32\n"
    "11: mov x8, #215\n svc #0\nat_unmap:\n"
    " tbnz x0, #63, 30f\n cbz x15, 19f\n mov x15, #0\n movz x0, #0x20, lsl #16\n movk x0, #0x5a5a, lsl #32\n movz x1, #0xffe0, lsl #16\n movk x1, #0xa5a5, lsl #32\n b 11b\n"
    "19: add x13, x13, #1\n b 10b\n"
    "20: str wzr, [x17, #24]\n ldr w9, [x16, #16]\n cbnz w9, stop_call\n ret\n"
    "30: list x17\n sub x17, x17, #0x1000\n neg w0, w0\n str w0, [x17, #24]\n b stop_call\n"
    "40: udf #0\n b 40b\n");
extern const char restorer[], at_sigreturn[], at_stop[], at_wake[], at_wait[], at_map[], at_unmap[];
void stop_call(void);

// The zygote gives the turn to DirectCpu and waits to get it back.
static void hand(struct mail *m) {
  __atomic_store_n(&m->turn, 1, __ATOMIC_SEQ_CST);
  __atomic_store_n(&m->stub_waits, 1, __ATOMIC_SEQ_CST);
  while (__atomic_load_n(&m->turn, __ATOMIC_SEQ_CST) != 0) sys(NR_futex, (long)&m->turn, 0, 1, 0, 0, 0);
  __atomic_store_n(&m->stub_waits, 0, __ATOMIC_RELAXED);
}

static void on_signal(int sig, void *info, void *frame) {
  struct mail *m = M;
  u64 t;
  asm volatile("mrs %0, tpidr_el0" : "=r"(t));
  m->tpidr = t;
  m->sig = sig;
  m->frame = (u64)frame;
  stop_call();
  t = m->tpidr;
  asm volatile("msr tpidr_el0, %0" :: "r"(t));
}

struct filter { u16 code; u8 jt, jf; u32 k; };
struct prog { struct filter f[200]; u32 n; };
static void st(struct prog *p, u16 code, u32 k) { p->f[p->n++] = (struct filter){ code, 0, 0, k }; }
static void load(struct prog *p, u32 off) { st(p, 0x20, off); }
static void ret(struct prog *p, u32 what) { st(p, 0x06, what); }
#define TRAP 0x00030000
#define ALLOW 0x7fff0000
// Refuses the call unless the loaded word is k (or is not k).
static void want(struct prog *p, u32 k) { p->f[p->n++] = (struct filter){ 0x15, 1, 0, k }; ret(p, TRAP); }
static void refuse(struct prog *p, u32 k) { p->f[p->n++] = (struct filter){ 0x15, 0, 1, k }; ret(p, TRAP); }
#define ARG(i) (16 + 8 * (i))
static void want64(struct prog *p, u32 arg, u64 v) { load(p, ARG(arg)); want(p, (u32)v); load(p, ARG(arg) + 4); want(p, v >> 32); }
// A range that starts outside the program's 4 GiB and the 4 GiB before, of less than 4 GiB: it cannot reach the program.
static void range(struct prog *p) {
  load(p, ARG(0) + 4); refuse(p, BASE >> 32); refuse(p, (BASE >> 32) - 1);
  load(p, ARG(1) + 4); want(p, 0);
}
// The rules of the call at one address: up to end(), skipped for another address.
static u32 at(struct prog *p, const char *ip, u32 nr) {
  load(p, 8);
  p->f[p->n++] = (struct filter){ 0x15, 0, 0, (u32)(u64)ip };
  u32 skip = p->n - 1;
  load(p, 0); want(p, nr);
  return skip;
}
static void end(struct prog *p, u32 skip) { ret(p, ALLOW); p->f[skip].jf = p->n - skip - 1; }
static void rules(struct prog *p, u32 attest) {
  p->n = 0;
  load(p, 4); p->f[p->n++] = (struct filter){ 0x15, 1, 0, 0xc00000b7 /* AUDIT_ARCH_AARCH64 */ }; ret(p, 0x80000000 /* killed */);
  load(p, 12); want(p, BASE >> 32);
  u32 s = at(p, at_sigreturn, NR_sigreturn); end(p, s);
  s = at(p, at_stop, NR_pwrite); want64(p, 0, ATTEST_FD); want64(p, 1, MAIL + OPS); want64(p, 2, 4); want64(p, 3, attest); end(p, s);
  s = at(p, at_wake, NR_futex); want64(p, 0, ATTEST + attest); want64(p, 1, 1); end(p, s);
  s = at(p, at_wait, NR_futex); want64(p, 0, MAIL + OPS); want64(p, 1, 0); end(p, s);
  s = at(p, at_map, NR_mmap); range(p); want64(p, 3, 0x11 /* MAP_SHARED | MAP_FIXED */); load(p, ARG(4)); want(p, RAM_FD); end(p, s);
  s = at(p, at_unmap, NR_munmap);
  // Everything below the program, everything above it, or a range that cannot reach it.
  load(p, ARG(1) + 4);
  u32 down = p->n; p->f[p->n++] = (struct filter){ 0x15, 0, 0, BASE >> 32 };
  want64(p, 0, 0); load(p, ARG(1)); want(p, (u32)BASE); ret(p, ALLOW);
  p->f[down].jf = p->n - down - 1;
  u32 up = p->n; p->f[p->n++] = (struct filter){ 0x15, 0, 0, (TOP - END) >> 32 };
  want64(p, 0, END); load(p, ARG(1)); want(p, (u32)(TOP - END)); ret(p, ALLOW);
  p->f[up].jf = p->n - up - 1;
  range(p); end(p, s);
  ret(p, TRAP);
}

// The kernel's stack goes with everything else that is not the program's: a stack of its own.
static u8 stack[32768] __attribute__((aligned(16)));

// A signal frame of this process's own, as the kernel makes them (arm64): siginfo, ucontext, one record.
static struct {
  u8 info[128];
  u64 flags, link;
  struct { u64 sp; int flags; u64 size; } stack;
  u64 mask;
  u8 pad[120];
  u64 pad1, fault, x[31], sp, pc, pstate, pad2; // (the context and its records are at multiples of 16)
  struct { u32 magic, size, fpsr, fpcr; u8 v[512]; } fpsimd;
  u8 end[4096 - 528];
} first __attribute__((aligned(16)));
_Static_assert(__builtin_offsetof(__typeof__(first), fault) == 128 + 176 && __builtin_offsetof(__typeof__(first), fpsimd) == 128 + 464, "the kernel's layout");
static int zygote;

static __attribute__((noreturn)) void space(u32 slot) {
  if (sys(NR_mmap, MAIL, SLOT, 3, 0x11, MAIL_FD, slot * SLOT) != (long)MAIL) die(10);
  if (sys(NR_mmap, ATTEST, ATTEST_SIZE, 1, 0x11, ATTEST_FD, 0) != (long)ATTEST) die(18);
  if (sys(NR_close, MAIL_FD, 0, 0, 0, 0, 0)) die(16);
  if (sys(NR_mprotect, MAIL + OPS, ALTSTACK - OPS, 1 /* PROT_READ */, 0, 0, 0)) die(17);
  sys(NR_prctl, 1 /* PR_SET_PDEATHSIG */, 9, 0, 0, 0, 0);
  if (sys(NR_getppid, 0, 0, 0, 0, 0, 0) != zygote) die(19); // it had ended before that
  // The guest is not told of pointer authentication: its hint-space instructions do nothing.
  sys(NR_prctl, 60 /* PR_PAC_SET_ENABLED_KEYS */, 15, 0, 0, 0, 0);
  // The counter the guest sees is its CPU's (kwemu's): reads trap. Linux 6.12 and later.
  if (sys(NR_prctl, 26 /* PR_SET_TSC */, 2 /* PR_TSC_SIGSEGV */, 0, 0, 0, 0)) die(11);
  struct { u64 sp; int flags; u64 size; } ss = { MAIL + ALTSTACK, 0, SLOT - ALTSTACK };
  if (sys(NR_sigaltstack, (long)&ss, 0, 0, 0, 0, 0)) die(12);
  // SA_SIGINFO | SA_ONSTACK | SA_RESTORER, every signal held while the handler runs. They are held now
  // too (start()): a frame before the rules below are on would let its writer make any system call.
  struct { void *h; u64 flags; const void *r; u64 mask; } sa = { on_signal, 4 | 0x08000000 | 0x04000000, restorer, ~0ul };
  static const u8 sigs[] = { 4 /* ILL */, 5 /* TRAP */, 7 /* BUS */, 8 /* FPE */, 11 /* SEGV */, 23 /* URG */, 31 /* SYS */ };
  for (u32 i = 0; i < sizeof sigs; i++) if (sys(NR_sigaction, sigs[i], (long)&sa, 0, 8, 0, 0)) die(13);
  static struct prog p;
  rules(&p, L->attest);
  struct { u16 n; struct filter *f; } prog = { p.n, p.f };
  if (sys(NR_prctl, 38 /* PR_SET_NO_NEW_PRIVS */, 1, 0, 0, 0, 0)) die(14);
  if (sys(NR_prctl, 22 /* PR_SET_SECCOMP */, 2, (long)&prog, 0, 0, 0)) die(15);
  // The first stop: DirectCpu gets a signal frame to put the guest's registers in.
  // The signals are let in by the return from one that never was: the rules have a call for no other way.
  extern const char stop_first[];
  first.stack.sp = ss.sp;
  first.stack.size = ss.size;
  first.sp = (u64)(stack + sizeof stack);
  first.pc = (u64)stop_first;
  first.fpsimd.magic = 0x46508001;
  first.fpsimd.size = 528;
  asm volatile("mov sp, %0\n b restorer\nstop_first: udf #0" :: "r"(&first) : "memory");
  __builtin_unreachable();
}

static __attribute__((noreturn, used)) void start(int ram, int mail, int attest, int closed, int parent) {
  struct mail *m = M;
  // No file of cslinux's but the three it gave: not its standard streams either.
  // First to numbers that are none of those they get.
  ram = sys(NR_fcntl, ram, 0 /* F_DUPFD */, MAIL_FD + 1, 0, 0, 0);
  mail = sys(NR_fcntl, mail, 0, MAIL_FD + 1, 0, 0, 0);
  attest = sys(NR_fcntl, attest, 0, MAIL_FD + 1, 0, 0, 0);
  if (sys(NR_dup3, ram, RAM_FD, 0, 0, 0, 0) < 0 || sys(NR_dup3, mail, MAIL_FD, 0, 0, 0, 0) < 0 || sys(NR_dup3, attest, ATTEST_FD, 0, 0, 0, 0) < 0) die(23);
  if (sys(NR_close_range, 0, RAM_FD - 1, 0, 0, 0, 0) || sys(NR_close_range, MAIL_FD + 1, ~0u, 0, 0, 0, 0)) die(22);
  if (sys(NR_mmap, MAIL, SLOT, 3, 0x11, MAIL_FD, 0) != (long)MAIL) die(20);
  // A host with fewer address bits has no such range.
  if (sys(NR_munmap, 0, BASE, 0, 0, 0, 0) || sys(NR_munmap, END, TOP - END, 0, 0, 0, 0)) die(21);
  sys(NR_prctl, 1, 9, 0, 0, 0, 0);
  if (sys(NR_getppid, 0, 0, 0, 0, 0, 0) != parent) die(25); // it had ended before that
  zygote = sys(NR_getpid, 0, 0, 0, 0, 0, 0);
  if (closed && sys(NR_prctl, 4 /* PR_SET_DUMPABLE */, 0, 0, 0, 0, 0)) die(24);
  // It handles no signal, and nor do its processes until they are ready (space()).
  u64 mask = ~0ul;
  sys(NR_sigprocmask, 2 /* SIG_SETMASK */, (long)&mask, 0, 8, 0, 0);
  struct { u64 h, flags, r, mask; } ign = { 1 /* SIG_IGN: no zombies */, 0, 0, 0 };
  sys(NR_sigaction, 17, (long)&ign, 0, 8, 0, 0);
  for (;;) {
    hand(m);
    u32 slot = m->sig;
    long pid = sys(NR_clone, 17 /* SIGCHLD */, 0, 0, 0, 0, 0);
    if (pid == 0) space(slot);
    m->pid = pid < 0 ? 0 : (u32)pid;
    m->error = pid < 0 ? (u32)-pid : 0;
  }
}

static __attribute__((used)) int number(const char *s) { int n = 0; while (*s) n = n * 10 + (*s++ - '0'); return n; }
__attribute__((used)) static void args(u64 *sp) {
  int r = number((const char *)sp[2]), l = number((const char *)sp[3]), a = number((const char *)sp[4]), c = number((const char *)sp[5]), p = number((const char *)sp[6]);
  register long x0 asm("x0") = r, x1 asm("x1") = l, x2 asm("x2") = a, x3 asm("x3") = c, x4 asm("x4") = p;
  asm volatile("mov sp, %5\n b start" :: "r"(x0), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(stack + sizeof stack));
  __builtin_unreachable();
}
asm(".text\n.globl _start\n_start: mov x0, sp\n b args");
