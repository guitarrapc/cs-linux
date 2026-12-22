// The process that runs the guest's EL0 code for DirectCpu (arm64 Linux; no libc). DirectCpu starts
// one as the "zygote", which forks one more for each guest address space it is asked for. Such a
// process has only this program, its mailbox and the guest's pages mapped. The guest's code runs in
// it unchanged: seccomp turns each of its system calls into SIGSYS, its page faults are SIGSEGV,
// and the handler hands both to DirectCpu, which edits the signal frame and lists mappings to make.
//
// The guest's code can jump into this program. What it can do there: seccomp allows four system
// calls, each at one instruction and with checked arguments. A mapping can only be of the guest's
// memory, never over this program or its mailbox, and the code after the call ends the process
// unless DirectCpu listed that mapping in its last turn (the list is read-only here). So the guest's
// code gets no page that its page tables do not give it. The process has no other file open.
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

enum { NR_close = 57, NR_exit_group = 94, NR_futex = 98, NR_sigaltstack = 132, NR_sigaction = 134, NR_sigreturn = 139,
       NR_prctl = 167, NR_munmap = 215, NR_clone = 220, NR_mmap = 222, NR_mprotect = 226, NR_close_range = 436 };
#define POPULATE 0x8000

struct op { u64 va, off, len, prot; }; // prot 0: unmap; len 0: unmap everything
struct mail {
  u32 turn;       // 0: this process's, 1: DirectCpu's
  u32 host_waits; // DirectCpu is in FUTEX_WAIT (or about to be)
  u32 stub_waits; // this process is
  u32 sig;        // why the guest stopped; for the zygote's mailbox, the slot asked for
  u64 frame;      // the signal frame's ucontext
  u32 populate, failed, again, spin;
  u64 tpidr;
  u32 pid, error;
};
#define M ((struct mail *)MAIL)
// Read-only here: only DirectCpu writes the list.
struct list { u64 n, pad[3]; struct op ops[]; };
#define L ((const struct list *)(MAIL + OPS))

static int ram;

static inline long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d,
                x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
  return x0;
}
static __attribute__((noreturn)) void die(int code) { for (;;) sys(NR_exit_group, code, 0, 0, 0, 0, 0); }

// The four system calls of the handler. seccomp knows each by the address after its SVC (at_*).
#define STR2(x) #x
#define STR(x) STR2(x)
asm(".text\n"
    "restorer: mov x8, #139\n svc #0\nat_sigreturn: udf #0\n"
    // futex_call(op): on the mailbox's first word, with the value 1.
    "futex_call: mov x1, x0\n movz x0, #0x10, lsl #16\n movk x0, #0x5a5a, lsl #32\n mov x2, #1\n mov x3, #0\n mov x4, #0\n mov x5, #0\n"
    " mov x8, #98\n svc #0\nat_futex: ret\n"
    "unmap_call: mov x8, #215\n svc #0\nat_unmap: ret\n"
    // map_call(va, len, prot, flags, fd, off, index): the registers after the call are what the
    // kernel was given, wherever its caller came from.
    "map_call: mov x9, x6\n mov x8, #222\n svc #0\nat_map:\n"
    " tbnz x0, #63, 1f\n"
    " mov x10, #0x1000\n movk x10, #0x10, lsl #16\n movk x10, #0x5a5a, lsl #32\n"
    " ldr x11, [x10]\n cmp x9, x11\n b.hs 2f\n"
    " add x10, x10, x9, lsl #5\n ldp x11, x12, [x10, #32]\n ldp x13, x14, [x10, #48]\n"
    " cmp x0, x11\n ccmp x5, x12, #0, eq\n ccmp x1, x13, #0, eq\n ccmp x2, x14, #0, eq\n b.ne 2f\n"
    "1: ret\n"
    "2: udf #0\n b 2b\n");
extern const char restorer[], at_sigreturn[], at_futex[], at_unmap[], at_map[];
long futex_call(long op);
long unmap_call(u64 va, u64 len);
long map_call(u64 va, u64 len, u64 prot, u64 flags, u64 fd, u64 off, u64 index);

// Gives the turn to DirectCpu and waits to get it back.
static void hand(struct mail *m) {
  __atomic_store_n(&m->turn, 1, __ATOMIC_SEQ_CST);
  if (__atomic_load_n(&m->host_waits, __ATOMIC_SEQ_CST)) futex_call(1);
  for (u32 n = m->spin; n != 0; n--) {
    if (__atomic_load_n(&m->turn, __ATOMIC_ACQUIRE) == 0) return;
    asm volatile("isb");
  }
  __atomic_store_n(&m->stub_waits, 1, __ATOMIC_SEQ_CST);
  while (__atomic_load_n(&m->turn, __ATOMIC_SEQ_CST) != 0) futex_call(0);
  __atomic_store_n(&m->stub_waits, 0, __ATOMIC_RELAXED);
}

static long unmap_all(void) {
  long a = unmap_call(0, BASE), b = unmap_call(END, TOP - END);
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
  const struct op *o = L->ops;
  for (u64 i = 0, n = L->n; i < n; i++, o++) {
    long r;
    if (o->len == 0) r = unmap_all();
    else if (o->prot == 0) r = unmap_call(o->va, o->len);
    else {
      r = map_call(o->va, o->len, o->prot, 0x11 /* MAP_SHARED | MAP_FIXED */ | (m->populate ? POPULATE : 0), ram, o->off, i);
      if (r >= 0) { r = 0; if (o->prot & 4) sync_code(o->va, o->len); }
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
struct prog { struct filter f[96]; u32 n; };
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
static void rules(struct prog *p) {
  p->n = 0;
  load(p, 4); p->f[p->n++] = (struct filter){ 0x15, 1, 0, 0xc00000b7 /* AUDIT_ARCH_AARCH64 */ }; ret(p, 0x80000000 /* killed */);
  load(p, 12); want(p, BASE >> 32);
  u32 s = at(p, at_sigreturn, NR_sigreturn); end(p, s);
  s = at(p, at_futex, NR_futex); want64(p, 0, MAIL); load(p, ARG(1)); p->f[p->n++] = (struct filter){ 0x25, 0, 1, 1 }; ret(p, TRAP); end(p, s);
  s = at(p, at_map, NR_mmap); range(p); load(p, ARG(3)); p->f[p->n++] = (struct filter){ 0x15, 2, 0, 0x11 }; want(p, 0x11 | POPULATE); load(p, ARG(4)); want(p, ram); end(p, s);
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

static __attribute__((noreturn)) void space(u32 slot, int mail) {
  if (sys(NR_mmap, MAIL, SLOT, 3, 0x11, mail, slot * SLOT) != (long)MAIL) die(10);
  if (sys(NR_close, mail, 0, 0, 0, 0, 0)) die(16);
  if (sys(NR_mprotect, MAIL + OPS, ALTSTACK - OPS, 1 /* PROT_READ */, 0, 0, 0)) die(17);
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
  static struct prog p;
  rules(&p);
  struct { u16 n; struct filter *f; } prog = { p.n, p.f };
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
  // No file of cslinux's but the two it gave: not its standard streams either.
  int lo = ram_fd < mail ? ram_fd : mail, hi = ram_fd < mail ? mail : ram_fd;
  if (lo > 0) sys(NR_close_range, 0, lo - 1, 0, 0, 0, 0);
  if (hi > lo + 1) sys(NR_close_range, lo + 1, hi - 1, 0, 0, 0, 0);
  if (sys(NR_close_range, hi + 1, ~0u, 0, 0, 0, 0)) die(22);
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
