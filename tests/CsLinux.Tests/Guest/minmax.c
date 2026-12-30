// LDSMAX, LDSMIN, LDUMAX, LDUMIN (LSE) of every size with garbage above the operand, the flags kept
// across them, and the half-precision conversions (FCVT, FCVTL, FCVTN) of every kind of value,
// folded into one hash: the interpreter and the block JIT must print the same. Built with:
//   clang --target=aarch64-linux-gnu -march=armv8.1-a -O2 -ffreestanding \
//     -nostdlib -static -fno-stack-protector -fuse-ld=lld minmax.c -o minmax && llvm-strip minmax
#include <arm_neon.h>
typedef unsigned long u64;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x2545f4914f6cdd1dULL;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 h = 1469598103934665603ULL;
static void mix(u64 v){ h = (h ^ v) * 1099511628211ULL; }
static void mixv(uint8x16_t v){ mix(vgetq_lane_u64(vreinterpretq_u64_u8(v),0)); mix(vgetq_lane_u64(vreinterpretq_u64_u8(v),1)); }
// Values near each other and near the signs' borders, garbage above.
static u64 val(int bits){ u64 r = rnd(), v; switch (r & 7) { case 0: v = 0; break; case 1: v = 1UL << (bits - 1); break; case 2: v = (1UL << (bits - 1)) - 1; break; case 3: v = -1UL; break; default: v = r >> 3; } if (bits < 64) v = (v & ((1UL << bits) - 1)) | rnd() << bits; return v; }
static volatile u64 cell;
#define AT(INS, W, BITS) do { u64 old, f, s = val(BITS); cell = val(BITS); asm volatile("cmp %3, %4\n" INS " %" W "2, %" W "0, [%5]\n mrs %1, nzcv\n" : "=&r"(old), "=&r"(f) : "r"(s), "r"(a), "r"(b), "r"(&cell) : "cc", "memory"); mix(old); mix(f); mix(cell); } while (0)
#define SIZES(OP) AT(OP "alb", "w", 8); AT(OP "ah", "w", 16); AT(OP "l", "w", 32); AT(OP "al", "x", 64)
static float32x4_t fv(void){ union { unsigned u[4]; float32x4_t v; } x; for (int k = 0; k < 4; k++) { u64 r = rnd(); unsigned e = (r & 7) == 0 ? 255 : (r & 7) == 1 ? 0 : 127 - 28 + (r >> 8) % 48; unsigned m = r >> 20 & 0x7fffff; if (r >> 4 & 1) m &= 0x7ff000; x.u[k] = (unsigned)(r >> 63) << 31 | e << 23 | m; } return x.v; }
static double dv(void){ union { u64 u; double d; } x; u64 r = rnd(), e = (r & 7) == 0 ? 2047 : (r & 7) == 1 ? 0 : 1023 - 28 + (r >> 8) % 48, m = rnd() >> 12; if (r >> 4 & 1) m &= 0xffe0000000000UL; if (r >> 5 & 1) m &= ~0UL << 40; x.u = (r >> 63) << 63 | e << 52 | m; return x.d; }
#define CV(INS, OUT, IN, V) do { uint8x16_t d = vreinterpretq_u8_u64(vdupq_n_u64(rnd())); asm volatile(INS : "+w"(d) : "w"(V)); mixv(d); } while (0)
void _start(void)
{
  for (int i = 0; i < 20000; i++)
  {
    u64 a = rnd() & 3, b = rnd() & 3;
    SIZES("ldsmax"); SIZES("ldsmin"); SIZES("ldumax"); SIZES("ldumin");
    float32x4_t f = fv(); double d = dv(); uint64x2_t hv = vcombine_u64(vcreate_u64(rnd()), vcreate_u64(rnd()));
    CV("fcvtl %0.4s, %1.4h", , , hv); CV("fcvtl2 %0.4s, %1.8h", , , hv); CV("fcvtn %0.4h, %1.4s", , , f); CV("fcvtn2 %0.8h, %1.4s", , , f);
    CV("fcvt %s0, %h1", , , hv); CV("fcvt %d0, %h1", , , hv); CV("fcvt %h0, %s1", , , f); CV("fcvt %h0, %d1", , , d);
  }
  char s[17]; for (int k = 0; k < 16; k++) s[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; s[16] = '\n';
  sys(64, 1, (long)s, 17); sys(93, 0, 0, 0);
}
