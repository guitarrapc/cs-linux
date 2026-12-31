// FPSR's cumulative exception flags, operation by operation: each floating-point instruction runs
// with the flags clear on every pair (or triple) of a set of awkward operands, and the hash covers
// the flags and the results. The expected hash is kwemu's and that of an Arm processor.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.3-a+crypto -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld fpsr.c -o fpsr && llvm-strip fpsr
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

// The flags, without underflow where a result is the least normal number: x64 tells underflow after
// rounding and Arm before, so that a result rounded up to it underflows only on Arm (and on kwemu).
static u64 flags(u64 f, v2 o){
  u64 h[2] = { o.a, o.b };
  for (int k = 0; k < 2; k++)
    if (h[k] << 1 == 1UL << 53 || (u32)h[k] << 1 == 1u << 24 || (u32)(h[k] >> 32) << 1 == 1u << 24) f &= ~8UL;
  return f & 0x0800009f;
}

static const u64 D[] = {
  0, 1UL << 63, 0x3ff0000000000000, 0xbff0000000000000, 0x4008000000000000, 0x3fd5555555555555,
  0x3ff0000000000001, 0x0010000000000000, 0x000fffffffffffff, 1, 0x8000000000000003, 0x2000000000000001,
  0x1ff8000000000003, 0x7fefffffffffffff, 0xffe0000000000000, 0x7ff0000000000000, 0xfff0000000000000,
  0x7ff8000000000123, 0x7ff0000000000123, 0x4330000000000001, 0x41dfffffffc00000, 0xc1e0000000200000,
  0x43e0000000000000, 0xbfe0000000000000, 0x3810000000000000, 0x380ffffffe000000, 0x36a0000000000001,
  0x47efffffe0000000, 0x47efffffefffffff, 0x3f10000000000001, 0x40effc0000000000, 0x40effe0000000000 };
static const u32 S[] = {
  0, 1u << 31, 0x3f800000, 0xbf800000, 0x40400000, 0x3eaaaaab, 0x3f800001, 0x00800000, 0x007fffff, 1, 0x80000003,
  0x20000001, 0x1ff80003, 0x7f7fffff, 0xff000000, 0x7f800000, 0xff800000, 0x7fc00123, 0x7f800123, 0x4b000001,
  0x4effffff, 0xcf000001, 0x5f000000, 0xbf000000, 0x33800000, 0x33000001, 0x38800000, 0x387fffff, 0x477fe000,
  0x477ff000, 0x4f800000, 0x5f800000 };
#define N 32
static const u64 I[] = { 0, 1, ~0UL, 0x7fffffff, 0x80000000, 0x1000001, 0x1000000, 0x20000000000001, 0x40000000000000,
  0x7fffffffffffffff, 0x8000000000000000, 0x8000000000000001, 0xfffffffffffffbff, 0xfffffffffffffc00, 0x7ffffffffffffdff, 0xffffff7f00ffffff };

// The operation starts and ends a block, so that it is translated apart from the system register moves.
#define CLEAR " msr fpsr, xzr\n b 91f\n .p2align 4\n91:\n "
#define READ "\n b 92f\n .p2align 4\n92:\n mrs %x[f], fpsr"
#define DONE(name) do { all = (all ^ one) * 1099511628211UL; if (verbose) put(name, one); } while (0)

#define TWO(op, r, T, set, arrange) do { one = 1; for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) { \
  register v2 *z asm("x9") = &out; u64 f; T n = set[i], m = set[j]; \
  asm volatile("ldr " #r "1, %[n]\n ldr " #r "2, %[m]\n" arrange CLEAR op READ "\n str q0, [x9]\n" \
    :[f]"=&r"(f),"=m"(out):[n]"m"(n),[m]"m"(m),"r"(z):"v0","v1","v2","v3","cc"); mix(flags(f, out)); mix(out.a); mix(out.b); } DONE(op); } while (0)
// A signaling NaN in the elements a scalar or 64-bit form leaves alone.
#define NAN "mvni v3.4s, #0x40, lsl #16\n "
#define NANS NAN "mov v1.s[1], v3.s[1]\n mov v2.s[1], v3.s[1]\n mov v1.d[1], v3.d[1]\n mov v2.d[1], v3.d[1]\n"
#define NAND NAN "mov v1.d[1], v3.d[1]\n mov v2.d[1], v3.d[1]\n"
#define NAN1S "mvni v0.4s, #0x40, lsl #16\n mov v0.s[0], v1.s[0]\n mov v1.16b, v0.16b\n movi v0.2d, #0\n"
#define NAN1D "mvni v0.4s, #0x40, lsl #16\n mov v0.d[0], v1.d[0]\n mov v1.16b, v0.16b\n movi v0.2d, #0\n"
#define SD(op) TWO(op " d0, d1, d2", d, u64, D, NAND); TWO(op " s0, s1, s2", s, u32, S, NANS)
// Two lanes, the other way round in the upper one.
#define VEC(op) TWO(op " v0.2d, v1.2d, v2.2d", d, u64, D, "zip1 v3.2d, v1.2d, v2.2d\n zip1 v2.2d, v2.2d, v1.2d\n mov v1.16b, v3.16b\n"); \
  TWO(op " v0.4s, v1.4s, v2.4s", s, u32, S, "zip1 v3.4s, v1.4s, v2.4s\n zip1 v2.4s, v2.4s, v1.4s\n mov v1.16b, v3.16b\n"); \
  TWO(op " v0.2s, v1.2s, v2.2s", s, u32, S, "zip1 v3.4s, v1.4s, v2.4s\n zip1 v2.4s, v2.4s, v1.4s\n mov v1.16b, v3.16b\n" NAND)
#define CMP(op, z) do { one = 2; for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) { u64 f, c; \
  asm volatile("fmov d1, %[n]\n fmov d2, %[m]\n msr nzcv, xzr\n" CLEAR op z READ "\n mrs %[c], nzcv":[f]"=&r"(f),[c]"=r"(c):[n]"r"(z[0] == ' ' && z[1] == 'd' ? D[i] : S[i]),[m]"r"(z[1] == 'd' ? D[j] : S[j]):"v1","v2","cc"); \
  mix(f & 0x9f); mix(c); } DONE(op z); } while (0)
#define ONE(op, r, T, set) do { one = 3; for (int rep = 0; rep < 20; rep++) for (int i = 0; i < N; i++) { u64 f; T n = set[i]; register v2 *z asm("x9") = &out; \
  asm volatile("ldr " #r "1, %[n]\n movi v0.2d, #0\n" CLEAR op READ "\n str q0, [x9]\n":[f]"=&r"(f),"=m"(out):[n]"m"(n),"r"(z):"v0","v1","v2","v3","x10","cc"); mix(flags(f, out)); mix(out.a); mix(out.b); } DONE(op); } while (0)
#define ONESD(op) ONE(NAN1D CLEAR op " d0, d1", d, u64, D); ONE(NAN1S CLEAR op " s0, s1", s, u32, S)
#define ONEV(op) ONE("dup v1.2d, v1.d[0]\n" CLEAR op " v0.2d, v1.2d", d, u64, D); ONE("dup v1.4s, v1.s[0]\n" CLEAR op " v0.4s, v1.4s", s, u32, S); ONE("dup v1.2s, v1.s[0]\n" NAN1D CLEAR op " v0.2s, v1.2s", s, u32, S)
#define TOINT(op, tail) do { one = 4; for (int rep = 0; rep < 20; rep++) for (int i = 0; i < N; i++) { u64 f, x; \
  asm volatile("fmov d1, %[n]\n" CLEAR op " %x[x], d1" tail READ:[f]"=&r"(f),[x]"=&r"(x):[n]"r"(D[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile("fmov d1, %[n]\n" CLEAR op " %w[x], d1" tail READ:[f]"=&r"(f),[x]"=&r"(x):[n]"r"(D[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile("fmov d1, %[n]\n" CLEAR op " %x[x], s1" tail READ:[f]"=&r"(f),[x]"=&r"(x):[n]"r"((u64)S[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile("fmov d1, %[n]\n" CLEAR op " %w[x], s1" tail READ:[f]"=&r"(f),[x]"=&r"(x):[n]"r"((u64)S[i]):"v1"); mix(f & 0x9f); mix(x); } DONE(op tail); } while (0)
#define FROMINT(op, tail) do { one = 5; for (int rep = 0; rep < 40; rep++) for (int i = 0; i < 16; i++) { u64 f, x; \
  asm volatile(CLEAR op " d1, %x[n]" tail READ "\n fmov %[x], d1":[f]"=&r"(f),[x]"=&r"(x):[n]"r"(I[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile(CLEAR op " d1, %w[n]" tail READ "\n fmov %[x], d1":[f]"=&r"(f),[x]"=&r"(x):[n]"r"(I[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile(CLEAR op " s1, %x[n]" tail READ "\n fmov %[x], d1":[f]"=&r"(f),[x]"=&r"(x):[n]"r"(I[i]):"v1"); mix(f & 0x9f); mix(x); \
  asm volatile(CLEAR op " s1, %w[n]" tail READ "\n fmov %[x], d1":[f]"=&r"(f),[x]"=&r"(x):[n]"r"(I[i]):"v1"); mix(f & 0x9f); mix(x); } DONE(op tail); } while (0)
#define THREE(op, r, T, set) do { one = 6; for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < N; k++) { u64 f; T n = set[i], m = set[j], a = set[k]; register v2 *z asm("x9") = &out; \
  asm volatile("ldr " #r "1, %[n]\n ldr " #r "2, %[m]\n ldr " #r "3, %[a]\n movi v0.2d, #0\n" CLEAR op READ "\n str q0, [x9]\n" \
    :[f]"=&r"(f),"=m"(out):[n]"m"(n),[m]"m"(m),[a]"m"(a),"r"(z):"v0","v1","v2","v3"); mix(flags(f, out)); mix(out.a); mix(out.b); } DONE(op); } while (0)
#define FMA3(op) THREE(NAND "ldr d3, %[a]\n" CLEAR op " d0, d1, d2, d3", d, u64, D); THREE(NANS "ldr s3, %[a]\n mov v3.s[1], v1.s[1]\n" CLEAR op " s0, s1, s2, s3", s, u32, S)
#define FMAV(op) THREE("mov v0.16b, v3.16b\n " op " v0.2d, v1.2d, v2.2d", d, u64, D); THREE("mov v0.16b, v3.16b\n " op " v0.4s, v1.4s, v2.4s", s, u32, S)
#define V0D "movi v0.2d, #0\n fmov d0, #1.5\n"
#define V0S "movi v0.2d, #0\n fmov v0.2s, #1.5\n"
#define ELEM(op) TWO(op " d0, d1, v2.d[0]", d, u64, D, V0D "mov v1.d[1], v2.d[1]\n"); TWO(op " s0, s1, v2.s[3]", s, u32, S, V0S "dup v2.4s, v2.s[0]\n"); \
  TWO(op " v0.4s, v1.4s, v2.s[0]", s, u32, S, V0S "dup v1.4s, v1.s[0]\n"); TWO(op " v0.2s, v1.2s, v2.s[1]", s, u32, S, V0S "zip1 v2.4s, v1.4s, v2.4s\n"); \
  TWO(op " v0.2d, v1.2d, v2.d[1]", d, u64, D, V0D "zip1 v2.2d, v1.2d, v2.2d\n dup v1.2d, v1.d[0]\n"); \
  TWO(op " v0.2s, v1.2s, v2.2s", s, u32, S, V0S "zip1 v2.4s, v1.4s, v2.4s\n")

void start(u64 *sp){
  int verbose = sp[0] > 1; static v2 out;
  SD("fadd"); SD("fsub"); SD("fmul"); SD("fdiv"); SD("fnmul"); SD("fmax"); SD("fmin"); SD("fmaxnm"); SD("fminnm");
  SD("fmulx"); SD("fabd"); SD("frecps"); SD("frsqrts"); SD("fcmeq"); SD("fcmge"); SD("fcmgt"); SD("facge"); SD("facgt");
  VEC("fadd"); VEC("fsub"); VEC("fmul"); VEC("fdiv"); VEC("fmax"); VEC("fmin"); VEC("fmaxnm"); VEC("fminnm"); VEC("fmulx");
  VEC("fabd"); VEC("frecps"); VEC("frsqrts"); VEC("fcmeq"); VEC("fcmge"); VEC("fcmgt"); VEC("facge"); VEC("facgt");
  VEC("faddp"); VEC("fmaxp"); VEC("fminp"); VEC("fmaxnmp"); VEC("fminnmp");
  CMP("fcmp", " d1, d2"); CMP("fcmpe", " d1, d2"); CMP("fcmp", " s1, s2"); CMP("fcmpe", " s1, s2");
  CMP("fcmp", " d1, #0.0"); CMP("fcmpe", " d1, #0.0"); CMP("fcmp", " s1, #0.0"); CMP("fcmpe", " s1, #0.0");
  CMP("fccmp", " d1, d2, #5, eq"); CMP("fccmpe", " d1, d2, #5, ne"); CMP("fccmpe", " s1, s2, #3, eq"); CMP("fccmp", " s1, s2, #3, ne");
  CMP("fcsel d1, d1, d2, eq\n fcmpe", " d1, d2");
  ONESD("fsqrt"); ONESD("fabs"); ONESD("fneg"); ONESD("frintn"); ONESD("frintp"); ONESD("frintm"); ONESD("frintz"); ONESD("frinta");
  ONESD("frintx"); ONESD("frinti"); ONESD("frecpe"); ONESD("frsqrte"); ONESD("frecpx");
  ONEV("fsqrt"); ONEV("frintn"); ONEV("frintp"); ONEV("frintm"); ONEV("frintz"); ONEV("frinta"); ONEV("frintx"); ONEV("frinti");
  ONEV("frecpe"); ONEV("frsqrte");
  ONEV("fcvtzs"); ONEV("fcvtzu"); ONEV("fcvtns"); ONEV("fcvtnu"); ONEV("fcvtps"); ONEV("fcvtpu"); ONEV("fcvtms"); ONEV("fcvtmu"); ONEV("fcvtas"); ONEV("fcvtau");
  ONEV("scvtf"); ONEV("ucvtf"); ONESD("scvtf"); ONESD("ucvtf"); ONESD("fcvtzs"); ONESD("fcvtzu");
  ONE("fcvtzs v0.2d, v1.2d, #7", d, u64, D); ONE("scvtf v0.4s, v1.4s, #3", s, u32, S);
  ONE("fcvt s0, d1", d, u64, D); ONE("fcvt d0, s1", s, u32, S); ONE("fcvt h0, d1", d, u64, D); ONE("fcvt h0, s1", s, u32, S);
  ONE("fcvt d0, h1", s, u32, S); ONE("fcvt s0, h1", s, u32, S); ONE("fcvtxn s0, d1", d, u64, D);
  ONE("dup v1.2d, v1.d[0]\n" CLEAR "fcvtn v0.2s, v1.2d", d, u64, D); ONE("fcvtl v0.2d, v1.2s", s, u32, S);
  ONE("dup v1.4s, v1.s[0]\n" CLEAR "fcvtn v0.4h, v1.4s", s, u32, S); ONE("fcvtl v0.4s, v1.4h", s, u32, S);
  ONE("dup v1.2d, v1.d[0]\n" CLEAR "fcvtxn2 v0.4s, v1.2d", d, u64, D);
  ONE("dup v1.4s, v1.s[0]\n" CLEAR "fmaxv s0, v1.4s", s, u32, S);
  ONE("fjcvtzs w10, d1\n fmov d0, x10", d, u64, D);
  ONEV("fcmeq v2.2d, v1.2d, #0.0\n fcmgt v3.2d, v1.2d, #0.0\n fabs");
  TOINT("fcvtzs", ""); TOINT("fcvtzu", ""); TOINT("fcvtns", ""); TOINT("fcvtnu", ""); TOINT("fcvtps", ""); TOINT("fcvtpu", "");
  TOINT("fcvtms", ""); TOINT("fcvtmu", ""); TOINT("fcvtas", ""); TOINT("fcvtau", ""); TOINT("fcvtzs", ", #5"); TOINT("fcvtzu", ", #9");
  FROMINT("scvtf", ""); FROMINT("ucvtf", ""); FROMINT("scvtf", ", #4"); FROMINT("ucvtf", ", #11");
  FMA3("fmadd"); FMA3("fmsub"); FMA3("fnmadd"); FMA3("fnmsub"); FMAV("fmla"); FMAV("fmls");
  ELEM("fmul"); ELEM("fmulx"); ELEM("fmla"); ELEM("fmls");
  put(0, all);
  sys(94, 0, 0, 0);
}
asm(".text\n.global _start\n_start:\n mov x0, sp\n bl start\n");
