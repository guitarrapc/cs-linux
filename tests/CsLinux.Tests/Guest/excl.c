// An exclusive pair split by a branch (ldaxr; cmp; b.ne; stlxr), as a compare-and-swap loop is,
// on pages that can be read but not yet written: fresh anonymous pages (the zero page until the
// first store) and, after a fork, copy-on-write pages. The store exclusive must reach the fault
// that makes the page writable, also once the load exclusive runs translated. Prints a hash.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld excl.c -o excl && llvm-strip excl
typedef unsigned long u64; typedef unsigned int u32;
static long sys6(long n, long a, long b, long c, long d, long e, long f){
  register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c;
  register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f;
  asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
#define sys(n,a,b,c) sys6(n,a,b,c,0,0,0)
static __attribute__((noinline)) u64 cas(volatile u64 *p, u64 old, u64 new){
  u64 v; u32 st;
  asm volatile("1: ldaxr %0, [%2]\n cmp %0, %3\n b.ne 2f\n stlxr %w1, %4, [%2]\n cbnz %w1, 1b\n 2:"
    : "=&r"(v), "=&r"(st) : "r"(p), "r"(old), "r"(new) : "cc", "memory");
  return v;
}
static volatile u64 shared[512 * 8];
static void hex(u64 h){ char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n'; sys(64, 1, (long)buf, 17); }
void _start(void){
  u64 h = 1;
  // Warm: the same word many times, so that the pair is translated.
  for (u64 i = 0; i < 2000000; i++) h = h*31 + cas(&shared[0], i, i + 1);
  // Fresh pages: each one read-only (the zero page) when the load exclusive reads it.
  enum { Pages = 2048 };
  volatile u64 *m = (volatile u64 *)sys6(222, 0, Pages * 4096L, 3, 0x22, -1, 0); // mmap rw, private|anonymous
  for (u64 p = 0; p < Pages; p++) h = h*31 + cas(&m[p * 512], 0, p + 7) + m[p * 512];
  // Copy-on-write after a fork, in the child and in the parent.
  for (int r = 0; r < 4; r++) {
    long pid = sys6(220, 17, 0, 0, 0, 0, 0); // clone(SIGCHLD) = fork
    u64 g = h;
    for (u64 p = 0; p < 8; p++) g = g*31 + cas(&shared[p * 512], shared[p * 512], g);
    for (u64 p = 0; p < Pages; p += 64) g = g*31 + cas(&m[p * 512], m[p * 512], p);
    if (pid == 0) { sys(93, (int)(g & 0x7f), 0, 0); for(;;); }
    int status = 0; sys6(260, pid, (long)&status, 0, 0, 0, 0); // wait4
    h = h*31 + g + (u64)(status >> 8 & 0xff);
  }
  hex(h); sys(93, 0, 0, 0); for(;;);
}
