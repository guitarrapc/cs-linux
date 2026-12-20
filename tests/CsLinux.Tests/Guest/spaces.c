// Code at one virtual address that differs between address spaces, while the CPU switches between
// them: two processes each write their own function at the same address and call it on both
// sides of a pipe round trip (back in an address space, its pages may be taken on from its last
// turn), one maps it again with new code now and then; then children in turn (whose pages and
// page tables the next one may get again) each write theirs there and call it across a round
// trip before they exit. Every value returned folded into one hash: stale code returns another.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld spaces.c -o spaces && llvm-strip spaces
typedef unsigned long u64;
static long sys6(long n, long a, long b, long c, long d, long e, long f){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
#define sys(n,a,b,c) sys6(n,a,b,c,0,0,0)
#define AT 0x200000000UL
static u64 h = 1469598103934665603ULL;
static void mix(u64 v){ h = (h ^ v) * 1099511628211ULL; }

// Maps AT again and writes `movz w0, #v; ret` there, then makes it visible to fetches.
static void put(unsigned v){
  sys(215, AT, 4096, 0);
  sys6(222, AT, 4096, 7, 0x32, -1, 0); // PROT_READ|WRITE|EXEC, MAP_PRIVATE|ANONYMOUS|FIXED
  unsigned *p = (unsigned *)AT;
  p[0] = 0x52800000u | (v & 0xffff) << 5;
  p[1] = 0xd65f03c0u;
  asm volatile("dc cvau, %0\n dsb ish\n ic ivau, %0\n dsb ish\n isb" :: "r"(p) : "memory");
}

static u64 calls(int n){
  unsigned (*f)(void) = (unsigned (*)(void))AT;
  u64 s = 0;
  for (int i = 0; i < n; i++) s += f();
  return s;
}

static void hex(u64 v){
  char b[17];
  for (int i = 15; i >= 0; i--, v >>= 4) b[i] = "0123456789abcdef"[v & 15];
  b[16] = '\n';
  sys(64, 1, (long)b, 17);
}

void _start(void){
  int p1[2], p2[2];
  char c = 0;
  sys(59, (long)p1, 0, 0);
  sys(59, (long)p2, 0, 0);
  long pid = sys6(220, 17, 0, 0, 0, 0, 0); // SIGCHLD
  int me = pid == 0 ? 1 : 2;
  put(100 * me);
  for (int k = 0; k < 400; k++){
    if (k % 50 == 49) put(100 * me + k);
    mix(calls(20));
    if (pid == 0){ sys(63, p1[0], (long)&c, 1); mix(calls(20)); sys(64, p2[1], (long)&c, 1); }
    else { sys(64, p1[1], (long)&c, 1); sys(63, p2[0], (long)&c, 1); mix(calls(20)); }
  }
  if (pid == 0){
    sys(64, p2[1], (long)&h, 8);
    sys(93, 0, 0, 0);
  }
  u64 other;
  sys6(260, -1, 0, 0, 0, 0, 0);
  sys(63, p2[0], (long)&other, 8);
  mix(other);
  // Children in turn at the same address, each with its own code.
  for (int k = 0; k < 40; k++){
    long q = sys6(220, 17, 0, 0, 0, 0, 0);
    if (q == 0){
      put(1000 + k);
      u64 s = calls(50);
      sys(64, p1[1], (long)&c, 1);
      sys(63, p2[0], (long)&c, 1);
      s += calls(50);
      sys(64, p1[1], (long)&s, 8);
      sys(93, 0, 0, 0);
    }
    sys(63, p1[0], (long)&c, 1);
    mix(calls(10));
    sys(64, p2[1], (long)&c, 1);
    u64 s;
    sys(63, p1[0], (long)&s, 8);
    mix(s);
    sys6(260, -1, 0, 0, 0, 0, 0);
  }
  hex(h);
  sys(93, 0, 0, 0);
}
