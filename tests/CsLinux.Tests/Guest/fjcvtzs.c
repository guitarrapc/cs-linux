// FJCVTZS (JavaScript's ToInt32) on integers, halves, random bits, large and special values
// (-0, infinities, NaN, 2^31, 2^63): the result and NZCV folded into one hash.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.3-a -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld fjcvtzs.c -o fjcvtzs && llvm-strip fjcvtzs
typedef unsigned long u64;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x9abcdef12345678ULL;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 h = 1469598103934665603ULL;
static void mix(u64 v){ h = (h ^ v) * 1099511628211ULL; }
__attribute__((noinline)) static void one(double d){ unsigned r; u64 f;
  asm volatile("fjcvtzs %w0, %d2\n mrs %1, nzcv" : "=r"(r), "=r"(f) : "w"(d)); mix(r); mix(f); }
void _start(void){
  for (int i = 0; i < 400000; i++) { u64 r = rnd(); union{u64 u; double d;} x; double d;
    switch (r & 7) {
      case 0: d = (double)(long)(rnd() >> (r >> 3 & 63)) * ((r >> 9 & 1) ? -1 : 1); break;
      case 1: d = (double)(long)(rnd() >> 33) + 0.5 * ((r >> 9 & 1) ? -1 : 1); break;
      case 2: x.u = rnd(); d = x.d; break;
      case 3: x.u = (rnd() & 0x800fffffffffffffULL) | ((u64)(1023 + (r >> 3 & 127)) << 52); d = x.d; break;
      case 4: { double s[] = {0.0, -0.0, 1.0/0.0, -1.0/0.0, 2147483647.0, -2147483648.0, 2147483648.0, -2147483649.0, 4294967296.0, 9223372036854775807.0, -9223372036854775808.0, 1e300, 0.9999, -0.9999}; d = s[(r >> 3) % 14]; break; }
      default: x.u = (rnd() & 0x800fffffffffffffULL) | ((u64)(1023 - 8 + (r >> 3 & 63)) << 52); d = x.d; break; }
    one(d); }
  char b[17]; for (int k=0;k<16;k++) b[k]="0123456789abcdef"[(h>>(60-4*k))&15]; b[16]='\n'; sys(64,1,(long)b,17); sys(93,0,0,0); for(;;); }
