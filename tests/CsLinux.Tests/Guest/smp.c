// Several processes on several CPUs, sharing one page: exclusive-load/store and LSE counters,
// store-release/load-acquire message passing, and code that one process rewrites (IC IVAU) while
// another runs it. Prints the counters and the number of wrong observations (0 0). Built (no libc):
//   clang --target=aarch64-linux-gnu -march=armv8.1-a -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld smp.c -o smp && llvm-strip smp
typedef unsigned long u64; typedef unsigned int u32;
static long sys(long n, long a, long b, long c, long d, long e, long f){
  register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c;
  register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f;
  asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
#define N 50000
#define M 2000
#define V 40
struct shared { u64 excl, lse; u32 flag, ver, ack, calls, bad_mp, bad_code; u64 data; };
static void excl_inc(u64 *p){ u64 t; u32 s; asm volatile("1: ldxr %0, [%2]\n add %0, %0, #1\n stxr %w1, %0, [%2]\n cbnz %w1, 1b" : "=&r"(t), "=&r"(s) : "r"(p) : "memory"); }
static void lse_inc(u64 *p){ u64 one = 1, old; asm volatile("ldadd %1, %0, [%2]" : "=r"(old) : "r"(one), "r"(p) : "memory"); }
static u32 ldar(u32 *p){ u32 v; asm volatile("ldar %w0, [%1]" : "=r"(v) : "r"(p) : "memory"); return v; }
static void stlr(u32 *p, u32 v){ asm volatile("stlr %w0, [%1]" :: "r"(v), "r"(p) : "memory"); }
static void put(char *b, int *k, u64 v){ char t[20]; int n = 0; do t[n++] = '0' + v % 10; while (v /= 10); while (n) b[(*k)++] = t[--n]; b[(*k)++] = ' '; }
static void yield(void){ sys(124, 0, 0, 0, 0, 0, 0); }
static long fork(void){ return sys(220, 17, 0, 0, 0, 0, 0); }
void _start(void){
  struct shared *s = (struct shared *)sys(222, 0, 4096, 3, 0x21, -1, 0);      // MAP_SHARED|MAP_ANONYMOUS
  u32 *code = (u32 *)sys(222, 0, 4096, 7, 0x21, -1, 0);                       // read, write, exec
  code[0] = 0x52800000; code[1] = 0xd65f03c0;                                // mov w0, #0; ret
  asm volatile("dc cvau, %0\n dsb ish\n ic ivau, %0\n dsb ish\n isb" :: "r"(code) : "memory");
  for (int c = 0; c < 4; c++) if (fork() == 0) {
    for (int i = 0; i < N; i++) { excl_inc(&s->excl); lse_inc(&s->lse); }
    if (c == 0) for (u32 k = 1; k <= M; k++) { s->data = k * 3; stlr(&s->flag, k); while (ldar(&s->flag) == k) yield(); }
    if (c == 1) for (u32 k = 1; k <= M; k++) { while (ldar(&s->flag) != k) yield(); if (s->data != k * 3) s->bad_mp++; stlr(&s->flag, 0); }
    if (c == 2) for (u32 v = 1; v <= V; v++) {
      while (ldar(&s->ack) != v - 1 || ldar(&s->calls) < 200) yield();
      code[0] = 0x52800000 | v << 5;                                         // mov w0, #v
      asm volatile("dc cvau, %0\n dsb ish\n ic ivau, %0\n dsb ish" :: "r"(code) : "memory");
      stlr(&s->ver, v);
    }
    if (c == 3) for (;;) {
      u32 v = ldar(&s->ver); asm volatile("isb" ::: "memory");
      u32 r = ((u32 (*)(void))code)();
      if (r < v) s->bad_code++;
      if (r == v) { stlr(&s->calls, v == ldar(&s->ack) ? ldar(&s->calls) + 1 : 1); stlr(&s->ack, v); }
      if (v == V && r == V) break;
      if (r == v) yield();
    }
    sys(94, 0, 0, 0, 0, 0, 0);
  }
  for (int c = 0; c < 4; c++) sys(260, -1, 0, 0, 0, 0, 0);
  char b[100]; int k = 0;
  put(b, &k, s->excl); put(b, &k, s->lse); put(b, &k, s->bad_mp); put(b, &k, s->bad_code); b[k - 1] = '\n';
  sys(64, 1, (long)b, k, 0, 0, 0); sys(94, 0, 0, 0, 0, 0, 0); for(;;);
}
