// Code that rewrites itself: each round writes a function with a loop into a fresh slot of an
// RWX mapping, calls it (short calls: some return before the block JIT has the loop's code
// ready), then rewrites the block the loop returns from with a plain store and calls it again
// (long), and then the B.cond after the loop's compare (long). The block JIT's region of the
// loop takes that block in, so the rewrite can come after the region was read and before its code
// first runs (a native worker reads it, unless CSLINUX_BBJIT_LATEREGION=0). Prints a hash of the
// results. Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector \
//     -fuse-ld=lld smc.c -o smc && llvm-strip smc
typedef unsigned long u64;
typedef unsigned int u32;
static long sys6(long n, long a, long b, long c, long d, long e, long f){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
static void flush(void *p, u64 n){
  for (u64 a = (u64)p & ~63UL; a < (u64)p + n; a += 64) asm volatile("dc cvau, %0" :: "r"(a) : "memory");
  asm volatile("dsb ish" ::: "memory");
  for (u64 a = (u64)p & ~63UL; a < (u64)p + n; a += 64) asm volatile("ic ivau, %0" :: "r"(a) : "memory");
  asm volatile("dsb ish\n isb" ::: "memory");
}
void _start(void){
  u32 *code = (u32 *)sys6(222, 0, 600 * 256, 7, 0x22, -1, 0); // mmap rwx, private anonymous
  u64 h = 0;
  // Each round's function is in a 256-byte slot of its own: its loop (L and the block after it)
  // in the first two 64-byte lines, the block it returns from in the third, which a region made
  // from the loop takes in once it has run twice, and which alone is written again (before the
  // last call): sometimes after the block JIT read it for the region, before the region's code
  // first runs.
  static const u64 ns[] = { 4, 5, 6, 8, 12, 40 };
  for (u64 round = 0; round < 600; round++) {
    u32 *f = code + round * 64;
    u32 k = (u32)(round * 37 % 4000) + 1, j = (u32)(round * 11 % 3000);
    for (int i = 0; i < 64; i++) f[i] = 0xd503201f; // nop
    f[0] = 0xaa1f03e1;             // mov x1, xzr
    f[1] = 0xaa0003e2;             // mov x2, x0
    f[14] = 0xf1000442;            // L: subs x2, x2, #1
    f[15] = 0x54000220;            // b.eq out (+17)
    f[16] = 0x91000021 | k << 10;  // add x1, x1, #k
    f[17] = 0x17fffffd;            // b L (-3)
    f[32] = 0x91000020 | j << 10;  // out: add x0, x1, #j
    f[33] = 0xd65f03c0;            // ret
    flush(f, 256);
    u64 (*fn)(u64) = (u64 (*)(u64))f;
    u64 n = ns[round % 6], r = fn(1) + fn(1) + fn(n);
    if (r != 3 * j + (n - 1) * k) { sys6(64, 1, (long)"bad\n", 4, 0, 0, 0); sys6(93, 1, 0, 0, 0, 0, 0); }
    h = h * 31 + r;
    j = j * 7 % 3000 + 1;
    f[32] = 0x91000020 | j << 10;
    // No cache maintenance for this one: the block JIT takes a plain store to code it made as
    // such (the kernel's own writes, another process's mapping), and the rewrite must not wait
    // for a flush to be seen.
    asm volatile("dsb ish\n isb" ::: "memory");
    r = fn(n * 4000);
    if (r != (n * 4000 - 1) * k + j) { sys6(64, 1, (long)"bad\n", 4, 0, 0, 0); sys6(93, 1, 0, 0, 0, 0, 0); }
    h = h * 31 + r;
    // And the B.cond right after the compare (which an interpreter may run with it as one form):
    // b.lo leaves the loop one round later.
    f[15] = 0x54000223;            // b.lo out (+17)
    asm volatile("dsb ish\n isb" ::: "memory");
    r = fn(n * 4000);
    if (r != n * 4000 * k + j) { sys6(64, 1, (long)"bad\n", 4, 0, 0, 0); sys6(93, 1, 0, 0, 0, 0, 0); }
    h = h * 31 + r;
  }
  char buf[17]; for (int i = 0; i < 16; i++) buf[i] = "0123456789abcdef"[(h >> (60 - 4*i)) & 15]; buf[16] = '\n';
  sys6(64, 1, (long)buf, 17, 0, 0, 0); sys6(93, 0, 0, 0, 0, 0, 0); for(;;);
}
