// Loads and stores one after another through one base register (the block JIT's groups, which
// look up the first access's page only): pairs, words, bytes, sign-extending loads, negative
// offsets, write-back on the first, a load of the base register last; at every offset across a
// page end (a group on two pages runs its first access alone), each case run many times so that
// it runs translated. The loaded values and the buffer folded into one hash.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld group.c -o group && llvm-strip group
typedef unsigned long u64;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static unsigned char buf[3 * 4096] __attribute__((aligned(4096)));
static u64 h = 1469598103934665603ULL;
static void mix(u64 v){ h = (h ^ v) * 1099511628211ULL; }

__attribute__((noinline)) static void stores(unsigned char *p, u64 v){
  asm volatile(
    " add x9, %1, #1\n add x10, %1, #2\n add x11, %1, #3\n"
    " stp %1, x9, [%0]\n str x10, [%0, #16]\n stp w11, w9, [%0, #24]\n strh w10, [%0, #32]\n"
    " strb w11, [%0, #34]\n str x9, [%0, #-8]\n stur x10, [%0, #35]\n str xzr, [%0, #48]\n"
    :: "r"(p), "r"(v) : "x9", "x10", "x11", "memory"); }

__attribute__((noinline)) static void loads(unsigned char *p){
  u64 a, b, c, d, e, f, g, k;
  asm volatile(
    " ldp %0, %1, [%8]\n ldr %2, [%8, #16]\n ldpsw %3, %4, [%8, #24]\n ldrsh %5, [%8, #32]\n"
    " ldrb %w6, [%8, #34]\n ldur %7, [%8, #-8]\n"
    : "=&r"(a), "=&r"(b), "=&r"(c), "=&r"(d), "=&r"(e), "=&r"(f), "=&r"(g), "=&r"(k) : "r"(p) : "memory");
  mix(a); mix(b); mix(c); mix(d); mix(e); mix(f); mix(g); mix(k); }

// Write-back on the first: pre-index, then post-index, the base read back.
__attribute__((noinline)) static void writeback(unsigned char *p, u64 v){
  unsigned char *q = p + 64; u64 a, b, c;
  asm volatile(
    " stp %4, %4, [%3, #-16]!\n str %4, [%3, #16]\n str %4, [%3, #-24]\n"
    " ldp %0, %1, [%3], #24\n ldr %2, [%3, #-8]\n"
    : "=&r"(a), "=&r"(b), "=&r"(c), "+r"(q) : "r"(v) : "memory");
  mix(a); mix(b); mix(c); mix((u64)(q - p)); }

// The last load writes the base register.
__attribute__((noinline)) static void lastbase(unsigned char *p){
  u64 a, r;
  asm volatile(" ldr %0, [%2, #8]\n ldr %1, [%2]\n ldr %2, [%2, #16]\n" : "=&r"(a), "=&r"(r), "+r"(p) :: "memory");
  mix(a); mix(r); mix((u64)p); }

void _start(void){
  for (int i = 0; i < (int)sizeof buf; i++) buf[i] = (unsigned char)(i * 7 + 3);
  for (int rep = 0; rep < 40; rep++)
    for (int o = 4096 - 72; o <= 4096 + 16; o++) {
      unsigned char *p = buf + o;
      stores(p, (u64)rep << 32 | (u64)o);
      loads(p);
      writeback(p, (u64)o * 0x9E3779B97F4A7C15ULL);
      // The base register's own value lands where the last load reads it.
      *(u64 *)((u64)(p + 16) & ~7UL) = (u64)(buf + 4096);
      lastbase((unsigned char *)((u64)p & ~7UL));
    }
  for (int i = 0; i < (int)sizeof buf; i++) mix(buf[i]);
  char b[17]; for (int k=0;k<16;k++) b[k]="0123456789abcdef"[(h>>(60-4*k))&15]; b[16]='\n'; sys(64,1,(long)b,17); sys(93,0,0,0); for(;;); }
