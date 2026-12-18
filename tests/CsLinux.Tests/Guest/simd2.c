// AdvSIMD forms .NET's Vector128 and AdvSimd code paths use (found with FeatherQR's QR encoder
// and decoder): UDOT/SDOT (vector and by element), UADDLP/SADDLP/UADALP/SADALP, ABS, REV16/REV32,
// USHL/SSHL by a register (shift counts around the element size), vector FADD/FSUB/FMUL/FDIV/
// FADDP/FMIN/FMAX/FMINNM/FMAXNM/FCMEQ/FCMGE/FCMGT, FRINT*, FCVTZS/FCVTZU/SCVTF, and scalar
// FRINT*, FCVT and FMIN/FMAX(NM), CMHI/CMHS/CMGT/CMGE .2D, PMULL .8H, UMULL/SMULL/UMLAL/SMLSL
// (bytes, halfwords), scalar SCVTF/UCVTF from a V register, SHA512* and RAX1, with NaNs, infinities, zeros of both signs and values out of
// range. Each result is folded into one hash: the interpreter and the block JIT must print the
// same (FPSR's cumulative bits are not compared). -DTRACE prints each value instead. Built with:
//   clang --target=aarch64-linux-gnu -march=armv8.2-a+dotprod+aes+sha3 -O2 -ffreestanding \
//     -nostdlib -static -fno-stack-protector -fuse-ld=lld simd2.c -o simd2 && llvm-strip simd2
#include <arm_neon.h>
typedef unsigned long u64; typedef unsigned int u32;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x2545f4914f6cdd1dULL;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 h = 1469598103934665603ULL;
static char tb[1<<16]; static int tn;
static void flush(void){ sys(64,1,(long)tb,tn); tn=0; }
static void mixl(u64 v, int id){ h = (h ^ v) * 1099511628211ULL;
#ifdef TRACE
  if (tn > (1<<16) - 64) flush();
  for (int k = 0; k < 4; k++) tb[tn++] = "0123456789abcdef"[(id >> (12 - 4*k)) & 15]; tb[tn++] = ' ';
  for (int k = 0; k < 16; k++) tb[tn++] = "0123456789abcdef"[(v >> (60 - 4*k)) & 15]; tb[tn++] = '\n';
#endif
}
static void mixvl(uint8x16_t v, int id){ mixl(vgetq_lane_u64(vreinterpretq_u64_u8(v),0), id); mixl(vgetq_lane_u64(vreinterpretq_u64_u8(v),1), id); }
static uint8x16_t rv(void){ return vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(rnd()), vcreate_u64(rnd()))); }
// Shift counts: mostly near the element size (both signs), sometimes anything.
static uint8x16_t rs(int bits){ u64 lo = 0, hi = 0; for (int k = 0; k < 8; k++) { u64 r = rnd(); int s = (r & 7) == 0 ? (int)(signed char)(r >> 8) : (int)((r >> 8) % (2 * bits + 5)) - bits - 2; lo |= (u64)(unsigned char)s << 8 * k; r = rnd(); s = (r & 7) == 0 ? (int)(signed char)(r >> 8) : (int)((r >> 8) % (2 * bits + 5)) - bits - 2; hi |= (u64)(unsigned char)s << 8 * k; } return vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(lo), vcreate_u64(hi))); }
static double rd(void){ u64 r = rnd(); union{u64 u; double d;} x; switch (r & 15) { case 0: return 0.0; case 1: return -0.0; case 2: return 1.0/0.0; case 3: return -1.0/0.0;
  case 4: x.u = 0x7ff0000000000001ULL | (r & 0x8000000000000000ULL); return x.d; case 5: x.u = 0x7ff8000000000123ULL | (r & 0x8000000000000000ULL); return x.d;
  case 6: return (double)(long)(r >> 40) / 4.0; case 7: x.u = r >> 12; return x.d; case 8: return (double)((r >> 8) & 0xff) + 0.5; case 9: return -(double)((r >> 8) & 0xffff) - 0.5;
  default: x.u = (r & 0x800fffffffffffffULL) | ((u64)(1023 - 40 + ((r >> 52) & 127)) << 52); return x.d; } }
static float rf(void){ u64 r = rnd(); union{u32 u; float f;} x; switch (r & 15) { case 0: return 0.0f; case 1: return -0.0f; case 2: return 1.0f/0.0f; case 3: return -1.0f/0.0f;
  case 4: x.u = 0x7f800001u | (u32)(r >> 32 & 0x80000000u); return x.f; case 5: x.u = 0x7fc00123u | (u32)(r >> 32 & 0x80000000u); return x.f;
  case 6: return (float)(int)(r >> 44) / 4.0f; case 7: x.u = (u32)(r >> 41); return x.f; case 8: return (float)((r >> 8) & 0xff) + 0.5f; case 9: return 3e9f * (float)((r >> 8) & 3);
  default: x.u = (u32)(r & 0x807fffffu) | (u32)(127 - 20 + ((r >> 40) & 63)) << 23; return x.f; } }
// Mostly ordinary values (so that the SSE path runs), sometimes a special one.
static float rfo(void){ u64 r = rnd(); if ((r & 7) == 0) return rf(); union{u32 u; float f;} x; x.u = (u32)(r >> 8 & 0x807fffffu) | (u32)(127 - 10 + ((r >> 40) & 31)) << 23; return x.f; }
static double rdo(void){ u64 r = rnd(); if ((r & 7) == 0) return rd(); union{u64 u; double d;} x; x.u = (r & 0x800fffffffffffffULL) | ((u64)(1023 - 30 + ((r >> 52) & 63)) << 52); return x.d; }
static uint8x16_t rvf(int special){ float f[4]; for (int k = 0; k < 4; k++) f[k] = special ? rf() : rfo(); return vreinterpretq_u8_f32(vld1q_f32(f)); }
static uint8x16_t rvd(int special){ double d[2]; for (int k = 0; k < 2; k++) d[k] = special ? rd() : rdo(); return vreinterpretq_u8_f64(vld1q_f64(d)); }

#define V2(ins, x, y) do { uint8x16_t r_; asm volatile(ins : "=&w"(r_) : "w"(x), "w"(y)); mixvl(r_, __COUNTER__); } while (0)
#define V1(ins, x) do { uint8x16_t r_; asm volatile(ins : "=&w"(r_) : "w"(x)); mixvl(r_, __COUNTER__); } while (0)
#define VA(ins, d, x, y) do { uint8x16_t r_ = (d); asm volatile(ins : "+w"(r_) : "w"(x), "w"(y)); mixvl(r_, __COUNTER__); } while (0)
#define VA1(ins, d, x) do { uint8x16_t r_ = (d); asm volatile(ins : "+w"(r_) : "w"(x)); mixvl(r_, __COUNTER__); } while (0)

__attribute__((noinline)) static void ints(void){
  uint8x16_t a = rv(), b = rv(), c = rv();
  VA("udot %0.4s, %1.16b, %2.16b", c, a, b); VA("sdot %0.4s, %1.16b, %2.16b", c, a, b); VA("udot %0.2s, %1.8b, %2.8b", c, a, b); VA("sdot %0.2s, %1.8b, %2.8b", a, b, c);
  VA("udot %0.4s, %1.16b, %2.4b[0]", c, a, b); VA("sdot %0.4s, %1.16b, %2.4b[3]", c, a, b); VA("udot %0.2s, %1.8b, %2.4b[2]", c, b, a); VA("sdot %0.2s, %1.8b, %2.4b[1]", b, c, a);
  VA1("uadalp %0.8h, %1.16b", c, a); VA1("sadalp %0.8h, %1.16b", c, a); VA1("uadalp %0.4s, %1.8h", c, b); VA1("sadalp %0.4s, %1.8h", c, b); VA1("uadalp %0.2d, %1.4s", c, a); VA1("sadalp %0.2d, %1.4s", c, a);
  VA1("uadalp %0.4h, %1.8b", c, a); VA1("sadalp %0.2s, %1.4h", c, b); VA1("uadalp %0.1d, %1.2s", c, b);
  V1("uaddlp %0.8h, %1.16b", a); V1("saddlp %0.8h, %1.16b", b); V1("uaddlp %0.4s, %1.8h", a); V1("saddlp %0.4s, %1.8h", b); V1("uaddlp %0.2d, %1.4s", a); V1("saddlp %0.2d, %1.4s", b);
  V1("saddlp %0.4h, %1.8b", a); V1("uaddlp %0.2s, %1.4h", b); V1("saddlp %0.1d, %1.2s", c);
  V1("abs %0.16b, %1.16b", a); V1("abs %0.8h, %1.8h", b); V1("abs %0.4s, %1.4s", c); V1("abs %0.2d, %1.2d", a); V1("abs %0.8b, %1.8b", b); V1("abs %0.4h, %1.4h", c); V1("abs %0.2s, %1.2s", a);
  uint8x16_t m = vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(0x8000000000000000ULL), vcreate_u64(0x7f80ff0080000001ULL))); V1("abs %0.2d, %1.2d", m); V1("abs %0.16b, %1.16b", m); V1("abs %0.4s, %1.4s", m);
  V1("rev32 %0.16b, %1.16b", a); V1("rev32 %0.8h, %1.8h", b); V1("rev32 %0.8b, %1.8b", c); V1("rev16 %0.16b, %1.16b", a); V1("rev16 %0.8b, %1.8b", b);
  uint8x16_t s8 = rs(8), s16 = rs(16), s64 = rs(64);
  V2("ushl %0.16b, %1.16b, %2.16b", a, s8); V2("sshl %0.16b, %1.16b, %2.16b", b, s8); V2("ushl %0.8b, %1.8b, %2.8b", c, s8); V2("sshl %0.8b, %1.8b, %2.8b", a, s8);
  V2("ushl %0.16b, %1.16b, %2.16b", a, b); V2("sshl %0.16b, %1.16b, %2.16b", c, b);
  V2("ushl %0.2d, %1.2d, %2.2d", a, s64); V2("ushl %0.2d, %1.2d, %2.2d", b, c); V2("sshl %0.2d, %1.2d, %2.2d", c, s64);
  V2("ushl %0.8h, %1.8h, %2.8h", a, s16); V2("sshl %0.8h, %1.8h, %2.8h", b, s16); V2("ushl %0.4s, %1.4s, %2.4s", c, rs(32));
  V2("ushl %0.4h, %1.4h, %2.4h", b, s16); V2("ushl %0.8h, %1.8h, %2.8h", c, a);
  uint8x16_t e = vextq_u8(a, b, 8), f = vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(0x8000000000000000ULL), vcreate_u64(0x7fffffffffffffffULL)));
  V2("cmhi %0.2d, %1.2d, %2.2d", a, b); V2("cmhs %0.2d, %1.2d, %2.2d", a, e); V2("cmgt %0.2d, %1.2d, %2.2d", b, e); V2("cmge %0.2d, %1.2d, %2.2d", c, a);
  V2("cmhi %0.2d, %1.2d, %2.2d", a, a); V2("cmhs %0.2d, %1.2d, %2.2d", b, b); V2("cmgt %0.2d, %1.2d, %2.2d", f, a); V2("cmge %0.2d, %1.2d, %2.2d", f, vextq_u8(f, f, 8)); V2("cmhi %0.2d, %1.2d, %2.2d", f, vextq_u8(f, f, 8));
  V2("pmull %0.8h, %1.8b, %2.8b", a, b); V2("pmull2 %0.8h, %1.16b, %2.16b", a, c); V2("pmull %0.8h, %1.8b, %2.8b", f, f);
  V2("umull %0.8h, %1.8b, %2.8b", a, b); V2("smull %0.8h, %1.8b, %2.8b", a, b); V2("umull2 %0.4s, %1.8h, %2.8h", b, c); V2("smull2 %0.4s, %1.8h, %2.8h", c, f);
  VA("umlal %0.8h, %1.8b, %2.8b", c, a, b); VA("smlal2 %0.8h, %1.16b, %2.16b", c, a, b); VA("umlsl %0.4s, %1.4h, %2.4h", a, b, c); VA("smlsl2 %0.4s, %1.8h, %2.8h", b, f, c);
  { union{float f; u32 u;} s; union{double d; u64 u;} r;
    asm volatile("ucvtf %s0, %s1" : "=w"(s.f) : "w"(a)); mixl(s.u, __COUNTER__); asm volatile("scvtf %s0, %s1" : "=w"(s.f) : "w"(b)); mixl(s.u, __COUNTER__);
    asm volatile("ucvtf %s0, %s1" : "=w"(s.f) : "w"(f)); mixl(s.u, __COUNTER__); asm volatile("scvtf %s0, %s1" : "=w"(s.f) : "w"(f)); mixl(s.u, __COUNTER__);
    asm volatile("scvtf %d0, %d1" : "=w"(r.d) : "w"(c)); mixl(r.u, __COUNTER__); asm volatile("scvtf %d0, %d1" : "=w"(r.d) : "w"(f)); mixl(r.u, __COUNTER__);
    asm volatile("ucvtf %d0, %d1" : "=w"(r.d) : "w"(c)); mixl(r.u, __COUNTER__); }
  // SHA-512 and RAX1 (the arm64 back end runs them itself when the host has FEAT_SHA512 and FEAT_SHA3).
  VA("sha512h %q0, %q1, %2.2d", c, a, b); VA("sha512h2 %q0, %q1, %2.2d", a, b, c); VA1("sha512su0 %0.2d, %1.2d", b, c); VA("sha512su1 %0.2d, %1.2d, %2.2d", c, a, b);
  V2("rax1 %0.2d, %1.2d, %2.2d", a, b);
}

__attribute__((noinline)) static void fps(int special){
  uint8x16_t a = rvf(special), b = rvf(special), c = rvf(special), d = rvd(special), e = rvd(special);
  V2("fadd %0.4s, %1.4s, %2.4s", a, b); V2("fsub %0.4s, %1.4s, %2.4s", a, c); V2("fmul %0.4s, %1.4s, %2.4s", b, c); V2("fdiv %0.4s, %1.4s, %2.4s", a, b);
  V2("fadd %0.2s, %1.2s, %2.2s", a, b); V2("fmul %0.2s, %1.2s, %2.2s", c, a); V2("fdiv %0.2s, %1.2s, %2.2s", c, b);
  V2("fadd %0.2d, %1.2d, %2.2d", d, e); V2("fsub %0.2d, %1.2d, %2.2d", e, d); V2("fmul %0.2d, %1.2d, %2.2d", d, e); V2("fdiv %0.2d, %1.2d, %2.2d", d, e);
  V2("faddp %0.4s, %1.4s, %2.4s", a, b); V2("faddp %0.2s, %1.2s, %2.2s", b, c); V2("faddp %0.2d, %1.2d, %2.2d", d, e);
  V2("fmin %0.4s, %1.4s, %2.4s", a, b); V2("fmax %0.4s, %1.4s, %2.4s", a, b); V2("fminnm %0.4s, %1.4s, %2.4s", b, c); V2("fmaxnm %0.2s, %1.2s, %2.2s", c, a);
  V2("fmin %0.2d, %1.2d, %2.2d", d, e); V2("fmax %0.2d, %1.2d, %2.2d", e, d); V2("fminnm %0.2d, %1.2d, %2.2d", d, e); V2("fmaxnm %0.2d, %1.2d, %2.2d", d, e);
  uint8x16_t z = vreinterpretq_u8_u32(vcombine_u32(vcreate_u32(0x0000000080000000ULL), vcreate_u32(0x8000000000000000ULL)));
  V2("fmin %0.4s, %1.4s, %2.4s", z, vextq_u8(z, z, 4)); V2("fmax %0.4s, %1.4s, %2.4s", z, vextq_u8(z, z, 4)); V2("fmin %0.2d, %1.2d, %2.2d", z, vextq_u8(z, z, 8)); V2("fmax %0.2d, %1.2d, %2.2d", vextq_u8(z, z, 8), z);
  V2("fcmeq %0.4s, %1.4s, %2.4s", a, b); V2("fcmge %0.4s, %1.4s, %2.4s", a, c); V2("fcmgt %0.4s, %1.4s, %2.4s", b, c); V2("fcmge %0.2d, %1.2d, %2.2d", d, e); V2("fcmgt %0.2s, %1.2s, %2.2s", c, a);
  V2("fcmeq %0.4s, %1.4s, %2.4s", a, a); V2("fcmge %0.4s, %1.4s, %2.4s", z, vextq_u8(z, z, 4));
  V1("frintn %0.4s, %1.4s", a); V1("frintm %0.4s, %1.4s", b); V1("frintp %0.4s, %1.4s", c); V1("frintz %0.4s, %1.4s", a); V1("frinti %0.4s, %1.4s", b);
  V1("frintn %0.2d, %1.2d", d); V1("frintm %0.2d, %1.2d", e); V1("frintp %0.2d, %1.2d", d); V1("frintz %0.2d, %1.2d", e); V1("frintn %0.2s, %1.2s", c);
  V1("frinta %0.4s, %1.4s", a); V1("frintx %0.2d, %1.2d", d);
  V1("fcvtzs %0.4s, %1.4s", a); V1("fcvtzu %0.4s, %1.4s", b); V1("fcvtzs %0.2s, %1.2s", c); V1("fcvtzu %0.2s, %1.2s", a); V1("fcvtzs %0.2d, %1.2d", d);
  { uint8x16_t r = rv(); V1("scvtf %0.4s, %1.4s", r); V1("scvtf %0.2s, %1.2s", r); V1("ucvtf %0.4s, %1.4s", r); }
  { float fv[4] = { 1.5f, -0.75f, 2147483520.0f, 4294967040.0f }; uint8x16_t r = vreinterpretq_u8_f32(vld1q_f32(fv)); V1("fcvtzs %0.4s, %1.4s", r); V1("fcvtzu %0.4s, %1.4s", r); }
  // Scalar.
  double x = special ? rd() : rdo(), y = special ? rd() : rdo(); float f = special ? rf() : rfo(), g = special ? rf() : rfo();
  union{double d; u64 u;} r; union{float f; u32 u;} s;
#define SD(ins, ...) do { asm volatile(ins : "=w"(r.d) : __VA_ARGS__); mixl(r.u, __COUNTER__); } while (0)
#define SF(ins, ...) do { asm volatile(ins : "=w"(s.f) : __VA_ARGS__); mixl(s.u, __COUNTER__); } while (0)
  SD("frintn %d0, %d1", "w"(x)); SD("frintm %d0, %d1", "w"(x)); SD("frintp %d0, %d1", "w"(y)); SD("frintz %d0, %d1", "w"(y)); SD("frinti %d0, %d1", "w"(x)); SD("frinta %d0, %d1", "w"(x));
  SF("frintn %s0, %s1", "w"(f)); SF("frintm %s0, %s1", "w"(g)); SF("frintp %s0, %s1", "w"(f)); SF("frintz %s0, %s1", "w"(g)); SF("frinti %s0, %s1", "w"(f));
  SD("fcvt %d0, %s1", "w"(f)); SF("fcvt %s0, %d1", "w"(x)); SD("fcvt %d0, %s1", "w"(g)); SF("fcvt %s0, %d1", "w"(y));
  SD("fmin %d0, %d1, %d2", "w"(x), "w"(y)); SD("fmax %d0, %d1, %d2", "w"(x), "w"(y)); SD("fminnm %d0, %d1, %d2", "w"(y), "w"(x)); SD("fmaxnm %d0, %d1, %d2", "w"(x), "w"(y));
  SF("fmin %s0, %s1, %s2", "w"(f), "w"(g)); SF("fmax %s0, %s1, %s2", "w"(g), "w"(f)); SF("fminnm %s0, %s1, %s2", "w"(f), "w"(g)); SF("fmaxnm %s0, %s1, %s2", "w"(f), "w"(g));
  SD("fmin %d0, %d1, %d2", "w"(0.0), "w"(-0.0)); SD("fmax %d0, %d1, %d2", "w"(-0.0), "w"(0.0)); SF("fmin %s0, %s1, %s2", "w"(-0.0f), "w"(0.0f)); SF("fmax %s0, %s1, %s2", "w"(0.0f), "w"(-0.0f));
}

void _start(void){
  for (int i = 0; i < 400; i++) { ints(); fps(0); fps(1); }
#ifdef TRACE
  flush();
#endif
  char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n';
  sys(64, 1, (long)buf, 17); sys(93, 0, 0, 0); for(;;);
}
