// Feasibility test, arm64 Linux only: guest user code run unmodified in a process of its own that has
// only the guest's pages, its system calls caught by seccomp (SIGSYS) and its page faults by SIGSEGV,
// each handed to the parent, which stands for the guest kernel. No hypervisor. Prints costs.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/futex.h>
#include <linux/seccomp.h>
#include <sched.h>
#include <signal.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

typedef uint64_t u64;
typedef uint32_t u32;
enum { HANDLER_ONLY, SPIN, FUTEX };
struct mail {
  _Atomic u32 turn;  // 0: the guest runs, 1: the parent's
  u32 kind;          // 1 system call, 2 fault, 3 done
  u32 mode, nmaps;
  _Atomic u32 ready; u32 pad;
  u64 addr, ret, regs[34];
  struct { u64 va, off, len; u32 prot; } maps[64];
};
static struct mail *mb;
static int ramfd;

#define STUB __attribute__((section("stub"), noinline, used))
extern char __start_stub[], __stop_stub[];

STUB static long sys6(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d,
                x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
  return x0;
}
STUB __attribute__((naked)) static void restorer(void) { asm("mov x8, 139\n svc 0"); }

STUB static void hand(struct mail *m) {
  atomic_store_explicit(&m->turn, 1, memory_order_release);
  if (m->mode == FUTEX) sys6(SYS_futex, (long)&m->turn, FUTEX_WAKE, 1, 0, 0, 0);
  while (atomic_load_explicit(&m->turn, memory_order_acquire) != 0)
    if (m->mode == FUTEX) sys6(SYS_futex, (long)&m->turn, FUTEX_WAIT, 1, 0, 0, 0);
    else asm("isb");
}
STUB static void on_signal(int sig, siginfo_t *si, void *ctx) {
  ucontext_t *uc = ctx;
  struct mail *m = mb;
  u32 kind = sig == SIGSYS ? 1 : 2;
  if (kind == 1 && uc->uc_mcontext.regs[8] == 1000) kind = 3;
  if (kind == 1 && m->mode == HANDLER_ONLY) { uc->uc_mcontext.regs[0] = 42; return; }
  m->kind = kind;
  m->addr = uc->uc_mcontext.fault_address;
  for (int i = 0; i < 31; i++) { m->regs[i] = uc->uc_mcontext.regs[i]; asm("" ::: "memory"); }
  m->regs[31] = uc->uc_mcontext.sp; m->regs[32] = uc->uc_mcontext.pc;
  hand(m);
  for (u32 i = 0; i < m->nmaps; i++)
    sys6(SYS_mmap, m->maps[i].va, m->maps[i].len, m->maps[i].prot, MAP_SHARED | MAP_FIXED, ramfd, m->maps[i].off);
  if (kind == 1) uc->uc_mcontext.regs[0] = m->ret;
  uc->uc_mcontext.pc = m->regs[32];
}

// Guest code, position independent, copied into the guest's page.
#define GUEST __attribute__((section("guestcode"), noinline, used))
extern char __start_guestcode[], __stop_guestcode[];
GUEST static u64 g_loop(u64 *p, u64 mask, u64 n) {
  u64 x = 1, s = 0;
  for (u64 i = 0; i < n; i++) { x = x * 6364136223846793005ull + 1442695040888963407ull; u64 k = (x >> 30) & mask; s += p[k]; p[k ^ 1] = s; }
  return s;
}
GUEST static void g_svc(u64 n) {
  for (u64 i = 0; i < n; i++) { register long x8 asm("x8") = 172, x0 asm("x0"); asm volatile("svc 0" : "=r"(x0) : "r"(x8) : "memory"); }
}
GUEST static void g_touch(volatile char *p, u64 n) { for (u64 i = 0; i < n; i++) p[i * 4096] = 1; }
GUEST static u64 g_chase(u64 *p, u64 n) { u64 k = 0; for (u64 i = 0; i < n; i++) k = p[k * 512]; return k; }
GUEST __attribute__((noreturn)) static void g_main(u64 what, u64 a, u64 b, u64 c) {
  if (what == 0) g_loop((u64 *)a, b, c);
  else if (what == 1) g_svc(a);
  else if (what == 2) g_touch((volatile char *)a, b);
  else g_chase((u64 *)a, b);
  register long x8 asm("x8") = 1000; asm volatile("svc 0" :: "r"(x8)); __builtin_unreachable();
}

static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
static void die(const char *s) { perror(s); exit(1); }
static void pin(int cpu) { cpu_set_t s; CPU_ZERO(&s); if (cpu < 0) for (int i = 0; i < 4; i++) CPU_SET(i, &s); else CPU_SET(cpu, &s); sched_setaffinity(0, sizeof s, &s); }

#define RAM (1ull << 30)
#define CODE_VA 0xaaaaaaaa0000ull
#define STACK_VA 0xfffffff00000ull
static u64 data_va = 0xffff80000000ull;
static int scatter, around = 1;
static u64 faults;

static u64 page_off(u64 i) { return 0x200000 + (scatter ? ((i * 7919) % 131071) : i) * 4096; }

static double run(int mode, int child_cpu, int parent_cpu, u64 premap, u64 what, u64 a, u64 b, u64 c) {
  memset(mb, 0, offsetof(struct mail, maps)); mb->mode = mode; faults = 0;
  atomic_store(&mb->turn, 1);
  pid_t pid = fork();
  if (pid < 0) die("fork");
  if (pid == 0) {
    pin(child_cpu);
    char *alt = mmap(0, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    stack_t ss = { .ss_sp = alt, .ss_size = 65536 }; sigaltstack(&ss, 0);
    struct { void *h; u64 flags; void *r; u64 mask; } sa = { on_signal, SA_SIGINFO | SA_ONSTACK | SA_NODEFER | 0x04000000, restorer, 0 };
    if (syscall(SYS_rt_sigaction, SIGSYS, &sa, 0, 8) || syscall(SYS_rt_sigaction, SIGSEGV, &sa, 0, 8)) die("sigaction");
    if (mmap((void *)CODE_VA, 65536, PROT_READ | PROT_EXEC, MAP_SHARED | MAP_FIXED, ramfd, 0) == MAP_FAILED) die("map code");
    if (mmap((void *)STACK_VA, 65536, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, ramfd, 65536) == MAP_FAILED) die("map stack");
    if (premap == 1) { if (mmap((void *)data_va, 256 << 20, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, ramfd, 0x200000) == MAP_FAILED) die("map data"); }
    else if (premap > 1) for (u64 i = 0; i < premap; i++)
      if (mmap((void *)(data_va + i * 4096), 4096, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED, ramfd, page_off(i)) == MAP_FAILED) { fprintf(stderr, "map %llu: %s\n", (unsigned long long)i, strerror(errno)); break; }
    u64 lo = (u64)__start_stub, hi = (u64)__stop_stub + 4;
    struct sock_filter f[] = {
      BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, instruction_pointer) + 4),
      BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, lo >> 32, 0, 3),
      BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, instruction_pointer)),
      BPF_JUMP(BPF_JMP | BPF_JGE | BPF_K, (u32)lo, 0, 1),
      BPF_JUMP(BPF_JMP | BPF_JGT | BPF_K, (u32)hi, 0, 1),
      BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_TRAP),
      BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW) };
    struct sock_fprog p = { sizeof f / sizeof *f, f };
    prctl(PR_SET_PDEATHSIG, SIGKILL);
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) || prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &p)) die("seccomp");
    u64 entry = CODE_VA + ((u64)g_main - (u64)__start_guestcode), sp = STACK_VA + 65536;
    register u64 x0 asm("x0") = what, x1 asm("x1") = a, x2 asm("x2") = b, x3 asm("x3") = c;
    atomic_store(&mb->turn, 0); atomic_store(&mb->ready, 1);
    asm volatile("mov sp, %0\n br %1" :: "r"(sp), "r"(entry), "r"(x0), "r"(x1), "r"(x2), "r"(x3)); __builtin_unreachable();
  }
  pin(parent_cpu);
  while (!atomic_load(&mb->ready)) { int st; if (waitpid(pid, &st, WNOHANG) == pid) { printf("(child gone: %x) ", st); return 0; } usleep(50); }
  double t0 = now();
  for (;;) {
    u64 spins = 0;
    while (atomic_load_explicit(&mb->turn, memory_order_acquire) != 1) {
      if (mode == FUTEX) { struct timespec ts = { 1, 0 }; syscall(SYS_futex, &mb->turn, FUTEX_WAIT, 0, &ts, 0, 0); }
      else asm("isb");
      if ((mode == FUTEX || (++spins & 0xffffff) == 0)) { int st; if (waitpid(pid, &st, WNOHANG) == pid) { printf("(child gone: %x) ", st); return 0; } }
    }
    if (mb->kind == 3) break;
    mb->nmaps = 0;
    if (mb->kind == 1) mb->ret = 42;
    else {
      faults++;
      u64 i = (mb->addr - data_va) / 4096;
      if (mb->addr < data_va || mb->addr >= data_va + (512ull << 20)) { printf("(fault at %llx pc %llx) ", (unsigned long long)mb->addr, (unsigned long long)mb->regs[32]); break; }
      for (int k = 0; k < around; k++) {
        u64 off = page_off(i + k), n = mb->nmaps;
        if (n && mb->maps[n - 1].off + mb->maps[n - 1].len == off) { mb->maps[n - 1].len += 4096; continue; }
        mb->maps[n].va = data_va + (i + k) * 4096; mb->maps[n].off = off; mb->maps[n].len = 4096; mb->maps[n].prot = PROT_READ | PROT_WRITE; mb->nmaps++;
      }
    }
    atomic_store_explicit(&mb->turn, 0, memory_order_release);
    if (mode == FUTEX) syscall(SYS_futex, &mb->turn, FUTEX_WAKE, 1, 0, 0, 0);
  }
  double t = now() - t0;
  kill(pid, SIGKILL); waitpid(pid, 0, 0); pin(-1);
  return t;
}

int main(void) {
  setvbuf(stdout, 0, _IONBF, 0);
  ramfd = memfd_create("ram", 0); if (ftruncate(ramfd, RAM)) die("ftruncate");
  char *ram = mmap(0, RAM, PROT_READ | PROT_WRITE, MAP_SHARED, ramfd, 0);
  memset(ram, 0, 0x200000 + (560ull << 20));
  memcpy(ram, __start_guestcode, __stop_guestcode - __start_guestcode); __builtin___clear_cache(ram, ram + 65536);
  mb = mmap(0, 65536, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
  for (int sh = 47; sh <= 48; sh++) { u64 top = (1ull << sh) - 65536; void *p = mmap((void *)top, 65536, PROT_READ, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0); printf("map at %llx: %s\n", (unsigned long long)top, p == (void *)top ? "ok" : strerror(errno)); if (p != MAP_FAILED) munmap(p, 65536); }

  u64 n = 100000000;
  for (u64 kb = 256; kb <= 65536; kb *= 16) {
    double t = now(); volatile u64 s = g_loop((u64 *)(ram + 0x200000), kb * 128 - 1, n); (void)s; double host = now() - t;
    double in = run(SPIN, 1, 2, 1, 0, data_va, kb * 128 - 1, n);
    printf("loop, %llu KiB: host %.3f s, stub %.3f s (one mapping)\n", (unsigned long long)kb, host, in);
  }
  scatter = 1;
  { double in = run(SPIN, 1, 2, 16384, 0, data_va, 65536 * 128 - 1, n); printf("loop, 64 MiB in 16384 scattered mappings: stub %.3f s\n", in); }
  u64 c = 300000;
  printf("system call: handler only %.0f ns\n", run(HANDLER_ONLY, 1, 2, 1, 1, c, 0, 0) / c * 1e9);
  printf("system call: to the parent, spinning, two cores %.0f ns\n", run(SPIN, 1, 2, 1, 1, c, 0, 0) / c * 1e9);
  printf("system call: to the parent, futex, two cores %.0f ns\n", run(FUTEX, 1, 2, 1, 1, c / 3, 0, 0) / (c / 3) * 1e9);
  printf("system call: to the parent, futex, one core %.0f ns\n", run(FUTEX, 1, 1, 1, 1, c / 3, 0, 0) / (c / 3) * 1e9);
  for (scatter = 0; scatter < 2; scatter++) for (around = 1; around <= 16; around *= 16) {
    u64 pages = 60000;
    double t = run(SPIN, 1, 2, 0, 2, data_va, pages, 0); printf("touch %llu pages, %s, %d a fault: spin %.0f ns a page, %.0f ns a fault (%llu)\n", (unsigned long long)pages, scatter ? "scattered" : "contiguous", around, t / pages * 1e9, t / faults * 1e9, (unsigned long long)faults);
    t = run(FUTEX, 1, 1, 0, 2, data_va, pages, 0); printf("   futex, one core: %.0f ns a page, %.0f ns a fault\n", t / pages * 1e9, t / faults * 1e9);
  }
  { double t = now(); for (int i = 0; i < 200; i++) { pid_t p = fork(); if (!p) _exit(0); waitpid(p, 0, 0); } printf("fork+exit+wait of this process %.0f us\n", (now() - t) / 200 * 1e6); }
  return 0;
}
