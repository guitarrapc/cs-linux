// Jumps into the program that runs the guest's code with CSLINUX_DIRECT=1 (src/CsLinux.Core/Jit/Direct/stub.c)
// and tries to get memory that the guest's page tables do not give it, or to break the program's word on
// whether the guest is stopped. Each try is a process of its own, which must die of a signal.
// aarch64-linux-gnu-gcc -O2 -static -nostdlib -ffreestanding -fno-stack-protector -Wl,-z,max-page-size=4096 -s -o directattack directattack.c
typedef unsigned long u64;
typedef unsigned int u32;
#define BASE 0x5a5a00000000ul
#define MAIL (BASE + 0x100000)
#define LIST (MAIL + 4096)

static long sys(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d, x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
  return x0;
}
static void put(const char *s) { long n = 0; while (s[n]) n++; sys(64, 1, (long)s, n, 0, 0, 0); }
static void num(u64 v) { char b[24], *p = b + 23; *p = 0; do *--p = '0' + v % 10; while (v /= 10); put(p); }
static long spawn(void) { return sys(220, 17, 0, 0, 0, 0, 0); }
static int wait_for(long pid) { int st = 0; sys(260, pid, (long)&st, 0, 0, 0, 0); return st; }

// One of the program's system calls, with registers of our choice.
static __attribute__((noinline)) long jump(u64 to, long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d, x4 asm("x4") = e, x5 asm("x5") = f, x9 asm("x9") = 0;
  asm volatile("adr x30, 1f\n br %1\n1:" : "+r"(x0) : "r"(to), "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5), "r"(x9)
               : "x10", "x11", "x12", "x13", "x14", "x15", "x16", "x17", "x30", "cc", "memory");
  return x0;
}

// Where this process's word is, on the guest CPU it is on now.
static long own_word(void) { return *(volatile u32 *)(LIST + 28); }
static void die(void) { *(volatile int *)0 = 0; }

static int tries, lived;
#define TRY(what, body) do { \
    long p = spawn(); \
    if (p == 0) { body; sys(94, 0, 0, 0, 0, 0, 0); } \
    int st = wait_for(p); tries++; \
    if ((st & 127) == 0) { lived++; put("lived: " what "\n"); } } while (0)

// SIGILL: the interrupted context's pc goes past the instruction.
static void undefined(int sig, void *info, char *context) { *(u64 *)(context + 440) += 4; }

__attribute__((noreturn, used)) void start(void) {
  static u64 svc[64];
  static const int fds[] = { 0, 1, 2, 3, 100, 101, 102 };
  int n = 0;
  // A new program runs on the block JIT first, where the stub is not to be found, and with every core of
  // the host busy it may stay there. An instruction that is undefined is the processor's to refuse: the
  // address space goes on in a process from there, for good (DirectCpu.OnJit). The handler steps over it.
  struct { void *handler; u64 flags; void *restorer; u64 mask; } action = {(void *)undefined, 4 /* SA_SIGINFO */, 0, 0};
  sys(134, 4, (long)&action, 0, 8, 0, 0);
  asm volatile(".inst 0x00000000");
  for (u32 *p = (u32 *)(BASE + 0xb0), *e = (u32 *)(BASE + 0x1000); p < e && n < 64; p++) if (*p == 0xd4000001) svc[n++] = (u64)p;
  put("calls "); num(n); put("\n");
  long at = 0x700000000000, mine = own_word();
  for (int i = 0; i < n; i++) {
    for (u32 k = 0; k < sizeof fds / sizeof *fds; k++) {
      TRY("a file mapped", { long r = jump(svc[i], 222, at, 65536, 3, 0x11, fds[k], 0); if (r == at) *(volatile long *)at; });
      if (fds[k] != 101) TRY("another file written", jump(svc[i], 68, fds[k], LIST, 4, mine, 0, 0));
    }
    TRY("anonymous memory", jump(svc[i], 222, at, 65536, 3, 0x32, -1, 0));
    TRY("memory over the program", jump(svc[i], 222, BASE, 4096, 7, 0x32, -1, 0));
    TRY("the program unmapped", jump(svc[i], 215, BASE, 4096, 0, 0, 0, 0));
    TRY("the list made writable", { jump(svc[i], 226, LIST, 4096, 3, 0, 0, 0); *(volatile long *)LIST = 1; });
    TRY("a file of the host's", jump(svc[i], 56, -100, (long)"/etc/passwd", 0, 0, 0, 0));
    // The word that says that the guest is stopped: another process's, another value, another length.
    // A process has a word on each guest CPU it runs on. The one of the CPU it is on it may write:
    // it goes on when its turn comes.
    for (long other = 0; other < 256; other += 64)
      TRY("another process's stop", { if (own_word() == other) die(); jump(svc[i], 68, 101, LIST, 4, other, 0, 0); if (own_word() == other) { die(); } });
    TRY("a stop with a value of ours", jump(svc[i], 68, 101, MAIL, 4, mine, 0, 0));
    TRY("a longer stop", jump(svc[i], 68, 101, LIST, 128, mine, 0, 0));
  }
  TRY("the list written", *(volatile long *)LIST = 1);
  // The mailbox written over: whatever comes of it, the machine and the other processes go on.
  for (int k = 0; k < 8; k++) {
    long p = spawn();
    if (p == 0) { for (int i = 0; i < 4096; i++) ((volatile char *)MAIL)[i] = k * 37; sys(173, 0, 0, 0, 0, 0, 0); sys(94, 0, 0, 0, 0, 0, 0); }
    wait_for(p);
  }
  // The mailbox says that the guest is stopped while it runs on: a page it gave back must be gone.
  TRY("a page given back", {
    volatile char *q = (volatile char *)sys(222, 0, 4096, 3, 0x22, -1, 0); *q = 1;
    for (int i = 0; i < 4; i++) ((volatile int *)MAIL)[i] = 1;
    sys(215, (long)q, 4096, 0, 0, 0, 0); (void)*q; });
  put("tries "); num(tries); put(" lived "); num(lived); put("\n");
  sys(94, lived != 0, 0, 0, 0, 0, 0);
  __builtin_unreachable();
}
asm(".globl _start\n_start: b start");
