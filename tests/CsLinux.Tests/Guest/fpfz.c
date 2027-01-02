// Scalar compares and conversions, and the vector ones, with FPCR.FZ set, under which a denormal
// operand is zero and only raises IDC: the results, NZCV and FPSR's flags of each operation on
// awkward operands as one hash, which is kwemu's. Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.3-a -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld fpfz.c -o fpfz && llvm-strip fpfz
typedef unsigned long u64; typedef unsigned int u32;
typedef struct { u64 a, b; } v2;
static long sys(long n, long a, long b, long c){
  register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c;
  asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static void put(const char *name, u64 v){
  char t[256]; int n = 0;
  for (int k = 60; k >= 0; k -= 4) t[n++] = "0123456789abcdef"[(v >> k) & 15];
  if (name) { t[n++] = ' '; while (*name) t[n++] = *name++; }
  t[n++] = '\n'; sys(64, 1, (long)t, n);
}
static u64 all = 1469598103934665603UL, one;
static inline void mix(u64 v){ one = (one ^ v) * 1099511628211UL; }
static const u64 D[] = { 0, 1UL << 63, 1, 0x8000000000000003, 0x000fffffffffffff, 0x800fffffffffffff, 0x0010000000000000,
  0x3ff0000000000000, 0xbff0000000000000, 0x3fe0000000000000, 0x4330000000000001, 0xc1e0000000200000, 0x7ff0000000000000, 0x7ff8000000000123 };
static const u64 S[] = { 0, 0x80000000, 1, 0x80000003, 0x007fffff, 0x807fffff, 0x00800000,
  0x3f800000, 0xbf800000, 0x3f000000, 0x4b000001, 0xcf000001, 0x7f800000, 0x7fc00123 };
#define N 14
// The operation starts and ends a block, so that it is translated apart from the system register moves.
#define RUN(op, set) do { one = 1; for (int t = 0; t < 20; t++) for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) { \
  v2 n = { set[i], set[i] }, m = { set[j], set[j] }, out; u64 x = 0, f, c; \
  asm volatile("ldr q1, %[n]\n ldr q2, %[m]\n movi v0.2d, #0\n msr fpcr, %[z]\n msr fpsr, xzr\n cmn xzr, xzr\n b 91f\n .p2align 4\n91:\n " \
    op "\n b 92f\n .p2align 4\n92:\n mrs %[c], nzcv\n mrs %[f], fpsr\n msr fpcr, xzr\n str q0, %[o]\n" \
    :[x]"+r"(x),[f]"=&r"(f),[c]"=&r"(c),[o]"=m"(out):[n]"m"(n),[m]"m"(m),[z]"r"(1UL << 24):"v0","v1","v2","cc"); \
  mix(x); mix(f & 0x0800009f); mix(c); mix(out.a); mix(out.b); } \
  all = (all ^ one) * 1099511628211UL; if (verbose) put(op, one); } while (0)
void run(long *sp){
  int verbose = sp[0] > 1;
  RUN("fcmp d1, d2", D); RUN("fcmpe d1, d2", D); RUN("fcmp d1, #0.0", D); RUN("fcmp s1, s2", S); RUN("fcmp s1, #0.0", S);
  RUN("fcvtzs %x[x], d1", D); RUN("fcvtzs %w[x], d1", D); RUN("fcvtzs %x[x], s1", S); RUN("fcvtzs %w[x], s1", S);
  RUN("fcvtzu %x[x], d1", D); RUN("fcvtms %x[x], d1", D); RUN("fjcvtzs %w[x], d1", D);
  RUN("fcvtzs v0.2d, v1.2d", D); RUN("fcvtzs v0.4s, v1.4s", S); RUN("fcmeq v0.2d, v1.2d, v2.2d", D); RUN("fcmgt v0.2s, v1.2s, v2.2s", S);
  RUN("fcvt s0, d1", D); RUN("fcvt d0, s1", S); RUN("frintz d0, d1", D); RUN("fabs d0, d1", D); RUN("fneg s0, s1", S);
  RUN("fadd d0, d1, d2", D); RUN("fmul s0, s1, s2", S); RUN("fsqrt d0, d1", D); RUN("fmadd s0, s1, s2, s1", S); RUN("fmax d0, d1, d2", D);
  put(0, all); sys(94, 0, 0, 0);
}
asm(".globl _start\n_start:\n mov x0, sp\n b run\n");
