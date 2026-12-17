// AdvSIMD, floating point (NaNs, infinities, subnormals, rounding), AES, SHA-1, SHA-256, PMULL
// and CRC32 results folded into one hash: the interpreter and the block JIT must print the same.
// -DTRACE prints each value instead. Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.2-a+crypto+crc+aes+sha2 -O2 -ffreestanding \
//     -nostdlib -static -fno-stack-protector -fuse-ld=lld -fno-math-errno simd.c -o simd && llvm-strip simd
#include <arm_neon.h>
#include <arm_acle.h>
typedef unsigned long u64; typedef unsigned int u32;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x123456789abcdefULL;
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
#define mix(v) mixl((v), __COUNTER__)
static void mixvl(uint8x16_t v, int id){ mixl(vgetq_lane_u64(vreinterpretq_u64_u8(v),0), id); mixl(vgetq_lane_u64(vreinterpretq_u64_u8(v),1), id); }
#define mixv(v) mixvl((v), __COUNTER__)
#define MV(x) mixv(vreinterpretq_u8_##x)
static double rd(void){ u64 r = rnd(); switch (r & 15) { case 0: return 0.0; case 1: return -0.0; case 2: return 1.0/0.0; case 3: return -1.0/0.0; case 4: { union{u64 u; double d;} x; x.u = 0x7ff0000000000001ULL | (r & 0x8000000000000000ULL); return x.d; } case 5: { union{u64 u; double d;} x; x.u = 0x7ff8000000000123ULL; return x.d; } case 6: return (double)(long)(r >> 8) ; case 7: { union{u64 u; double d;} x; x.u = r >> 12; return x.d; } default: { union{u64 u; double d;} x; x.u = (r & 0x800fffffffffffffULL) | ((u64)(1023 - 40 + ((r >> 52) & 63)) << 52); return x.d; } } }
static float rf(void){ return (float)rd(); }
static uint8x16_t rv(void){ return vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(rnd()), vcreate_u64(rnd()))); }
__attribute__((noinline)) static void fp(void){
  double a = rd(), b = rd(), c = rd(); float fa = rf(), fb = rf(), fc = rf();
  union{double d; u64 u;} r; union{float f; u32 u;} s;
#define D(e) r.d = (e); mix(r.u);
#define F(e) s.f = (e); mix(s.u);
  D(a+b) D(a-b) D(a*b) D(a/b) D(__builtin_fma(a,b,c)) D(__builtin_fma(-a,b,c)) D(-__builtin_fma(a,b,c)) D(__builtin_sqrt(a))
  D(__builtin_fmax(a,b)) D(__builtin_fmin(a,b)) D(__builtin_floor(a)) D(__builtin_ceil(a)) D(__builtin_trunc(a)) D(__builtin_round(a)) D(__builtin_rint(a)) D(-(a*b)) D(__builtin_fabs(a)) D((double)fa)
  F(fa+fb) F(fa*fb) F(fa/fb) F(__builtin_fmaf(fa,fb,fc)) F(__builtin_sqrtf(fa)) F((float)a) F(__builtin_floorf(fa)) F(__builtin_roundf(fa))
  mix(a < b); mix(a == b); mix(a >= b); mix(fa > fb); mix(a != a); mix(a < b ? 1 : 2); r.d = a < b ? a : c; mix(r.u);
  mix((u64)(long)a); mix((u64)(unsigned long)a); mix((u64)(int)a); mix((u64)(unsigned)a); mix((u64)(long)fa); mix((u64)(unsigned)fa);
  long li = (long)rnd(); unsigned long lu = rnd(); D((double)li) D((double)lu) F((float)li) F((float)lu) D((double)(int)li) F((float)(unsigned)lu)
  mix((u64)__builtin_lround(a)); mix((u64)__builtin_llrint(a));
  D(vget_lane_f64(vrndn_f64(vdup_n_f64(a)),0)) D(vget_lane_f64(vrnda_f64(vdup_n_f64(a)),0)) D(vget_lane_f64(vrndp_f64(vdup_n_f64(a)),0))
  mix(vcvtnd_s64_f64(a)); mix(vcvtpd_s64_f64(a)); mix(vcvtmd_u64_f64(a)); mix(vcvtad_s64_f64(a)); mix(vcvtd_n_s64_f64(a, 10)); D(vcvtd_n_f64_s64(li, 20))
}
__attribute__((noinline)) static void vec(void){
  uint8x16_t a = rv(), b = rv(), c = rv(); uint8x8_t a8 = vget_low_u8(a), b8 = vget_low_u8(b);
  int sh = (int)(rnd() & 15);
  mixv(vaddq_u8(a,b)); MV(u16(vsubq_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)))); MV(u32(vmulq_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b))));
  mixv(vmaxq_u8(a,b)); MV(u32(vminq_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(s16(vmaxq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b)))); MV(s32(vminq_s32(vreinterpretq_s32_u8(a),vreinterpretq_s32_u8(b))));
  MV(u32(vpmaxq_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(u32(vpminq_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(s16(vpminq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b)))); mixv(vpmaxq_u8(a,b)); MV(u64(vpaddq_u64(vreinterpretq_u64_u8(a),vreinterpretq_u64_u8(b))));
  mixv(vcgtq_u8(a,b)); MV(u32(vcgtq_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(u16(vcgeq_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)))); MV(u16(vtstq_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)))); mixv((vcgtq_s8(vreinterpretq_s8_u8(a),vreinterpretq_s8_u8(b)))); MV(u64(vcgtq_s64(vreinterpretq_s64_u8(a),vreinterpretq_s64_u8(b))));
  mixv(vqsubq_u8(a,b)); mixv(vqaddq_u8(a,b)); MV(s16(vqaddq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b)))); MV(s64(vqsubq_s64(vreinterpretq_s64_u8(a),vreinterpretq_s64_u8(b))));
  mixv(vabdq_u8(a,b)); MV(s16(vabdq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b)))); mixv(vhaddq_u8(a,b)); mixv(vrhaddq_u8(a,b)); MV(s8(vhsubq_s8(vreinterpretq_s8_u8(a),vreinterpretq_s8_u8(b))));
  MV(s8(vshlq_s8(vreinterpretq_s8_u8(a),vreinterpretq_s8_u8(b)))); mixv(vshlq_u8(a,vreinterpretq_s8_u8(b))); MV(u64(vshlq_u64(vreinterpretq_u64_u8(a),vreinterpretq_s64_u8(b)))); MV(s32(vrshlq_s32(vreinterpretq_s32_u8(a),vreinterpretq_s32_u8(b)))); mixv(vqshlq_u8(a,vreinterpretq_s8_u8(b)));
  MV(u16(vmlaq_u16(vreinterpretq_u16_u8(c),vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)))); MV(u32(vmlsq_u32(vreinterpretq_u32_u8(c),vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(s16(vqdmulhq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b)))); MV(s32(vqrdmulhq_s32(vreinterpretq_s32_u8(a),vreinterpretq_s32_u8(b)))); MV(p8(vmulq_p8(vreinterpretq_p8_u8(a),vreinterpretq_p8_u8(b))));
  mixv(vcntq_u8(a)); mix(vaddv_u8(vcnt_u8(a8))); mix(vaddvq_u32(vreinterpretq_u32_u8(a))); mix(vaddvq_u16(vreinterpretq_u16_u8(a))); mix(vmaxvq_u8(a)); mix(vminvq_s16(vreinterpretq_s16_u8(a))); mix(vmaxv_u16(vreinterpret_u16_u8(a8))); mix(vaddlvq_u8(a)); mix(vaddlvq_s16(vreinterpretq_s16_u8(a)));
  mixv(vrev64q_u8(a)); MV(u16(vrev32q_u16(vreinterpretq_u16_u8(a)))); MV(u32(vrev64q_u32(vreinterpretq_u32_u8(a)))); mixv(vrev16q_u8(a)); mixv(vmvnq_u8(a)); mixv(vrbitq_u8(a)); MV(u16(vclzq_u16(vreinterpretq_u16_u8(a)))); MV(s32(vclsq_s32(vreinterpretq_s32_u8(a))));
  MV(s16(vnegq_s16(vreinterpretq_s16_u8(a)))); MV(s64(vabsq_s64(vreinterpretq_s64_u8(a)))); MV(s8(vqabsq_s8(vreinterpretq_s8_u8(a)))); mixv((vceqzq_s8(vreinterpretq_s8_u8(a)))); MV(u16(vcltzq_s16(vreinterpretq_s16_u8(a)))); MV(u32(vcgezq_s32(vreinterpretq_s32_u8(a))));
  MV(u64(vcgtzq_s64(vreinterpretq_s64_u8(a)))); mixv((vclezq_s8(vreinterpretq_s8_u8(b)))); mixv(vceqq_u8(a, vreinterpretq_u8_u64(vdupq_n_u64(vgetq_lane_u64(vreinterpretq_u64_u8(a),1))))); MV(s8(vabsq_s8(vreinterpretq_s8_u8(a)))); MV(s16(vcombine_s16(vabs_s16(vreinterpret_s16_u8(a8)), vreinterpret_s16_u32(vcltz_s32(vreinterpret_s32_u8(b8)))))); MV(u16(vcgtzq_s16(vreinterpretq_s16_u8(c)))); MV(u32(vclezq_s32(vreinterpretq_s32_u8(c))));
  MV(u16(vpaddlq_u8(a))); MV(s32(vpaddlq_s16(vreinterpretq_s16_u8(a)))); MV(u32(vpadalq_u16(vreinterpretq_u32_u8(c),vreinterpretq_u16_u8(a))));
  mixv(vcombine_u8(vmovn_u16(vreinterpretq_u16_u8(a)), vqmovn_u16(vreinterpretq_u16_u8(b)))); mixv(vcombine_u8(vqmovun_s16(vreinterpretq_s16_u8(a)), vshrn_n_u16(vreinterpretq_u16_u8(b), 4))); MV(s16(vcombine_s16(vqmovn_s32(vreinterpretq_s32_u8(a)), vrshrn_n_s32(vreinterpretq_s32_u8(b), 7))));
  mixv(vmovn_high_u16(a8, vreinterpretq_u16_u8(b))); mixv(vqshrun_high_n_s16(b8, vreinterpretq_s16_u8(a), 3)); mixv(vcombine_u8(vqrshrn_n_u16(vreinterpretq_u16_u8(a), 5), b8));
  MV(u16(vmovl_u8(a8))); MV(u16(vmovl_high_u8(a))); MV(s32(vshll_n_s16(vreinterpret_s16_u8(a8), 3))); MV(u64(vmovl_high_u32(vreinterpretq_u32_u8(a)))); MV(u16(vshll_n_u8(a8, 8)));
  mixv(vzip1q_u8(a,b)); mixv(vzip2q_u8(a,b)); MV(u32(vuzp1q_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); mixv(vuzp2q_u8(a,b)); MV(u32(vtrn1q_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b)))); MV(u16(vtrn2q_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)))); mixv((vcombine_u8(vzip1_u8(a8,b8), vuzp2_u8(a8,b8))));
  mixv(vextq_u8(a,b,3)); mixv(vextq_u8(a,b,8)); mixv(vcombine_u8(vext_u8(a8,b8,5), a8));
  mixv(vqtbl1q_u8(a, vandq_u8(b, vdupq_n_u8(31)))); uint8x16x2_t t2 = {{a,c}}; mixv(vqtbl2q_u8(t2, vandq_u8(b, vdupq_n_u8(63)))); uint8x16x4_t t4 = {{a,b,c,a}}; mixv(vqtbx4q_u8(c, t4, b)); mixv(vcombine_u8(vqtbl1_u8(a, b8), a8));
  mixv(vshrq_n_u8(a,3)); MV(s8(vshrq_n_s8(vreinterpretq_s8_u8(a),4))); MV(u64(vshlq_n_u64(vreinterpretq_u64_u8(a),3))); MV(u64(vshrq_n_u64(vreinterpretq_u64_u8(a),3))); MV(u16(vshlq_n_u16(vreinterpretq_u16_u8(a),8))); MV(u32(vsraq_n_u32(vreinterpretq_u32_u8(c),vreinterpretq_u32_u8(a),5))); MV(s16(vrshrq_n_s16(vreinterpretq_s16_u8(a),3)));
  mixv(vsliq_n_u8(a,b,3)); MV(u32(vsriq_n_u32(vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b),9))); mixv(vqshlq_n_u8(a,2)); MV(u16(vqshluq_n_s16(vreinterpretq_s16_u8(a),4))); MV(u64(vshrq_n_u64(vreinterpretq_u64_u8(a),64))); MV(s64(vshrq_n_s64(vreinterpretq_s64_u8(a),64)));
  MV(u16(vaddl_u8(a8,b8))); MV(u16(vaddw_u8(vreinterpretq_u16_u8(c),a8))); MV(s32(vsubl_s16(vreinterpret_s16_u8(a8),vreinterpret_s16_u8(b8)))); MV(u16(vmull_u8(a8,b8))); MV(s64(vmull_high_s32(vreinterpretq_s32_u8(a),vreinterpretq_s32_u8(b)))); MV(u16(vmlal_u8(vreinterpretq_u16_u8(c),a8,b8))); MV(u16(vabdl_u8(a8,b8))); MV(s32(vqdmull_s16(vreinterpret_s16_u8(a8),vreinterpret_s16_u8(b8))));
  MV(p16(vmull_p8(vreinterpret_p8_u8(a8),vreinterpret_p8_u8(b8)))); mixv(vcombine_u8(vaddhn_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b)), vraddhn_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(c))));
  MV(u16(vmulq_laneq_u16(vreinterpretq_u16_u8(a),vreinterpretq_u16_u8(b),5))); MV(u32(vmlaq_laneq_u32(vreinterpretq_u32_u8(c),vreinterpretq_u32_u8(a),vreinterpretq_u32_u8(b),3))); MV(s32(vmull_laneq_s16(vreinterpret_s16_u8(a8),vreinterpretq_s16_u8(b),6))); MV(s16(vqdmulhq_laneq_s16(vreinterpretq_s16_u8(a),vreinterpretq_s16_u8(b),2)));
  mixv(vdupq_laneq_u8(a, 9)); MV(u32(vdupq_laneq_u32(vreinterpretq_u32_u8(a), 3))); MV(u64(vdupq_laneq_u64(vreinterpretq_u64_u8(a), 1))); MV(u32(vcopyq_laneq_u32(vreinterpretq_u32_u8(a),1,vreinterpretq_u32_u8(b),3))); mix((u64)(long)vgetq_lane_s8(vreinterpretq_s8_u8(a), 7)); mix((u64)(long)vgetq_lane_s16(vreinterpretq_s16_u8(a), 3));
  mixv((vshlq_u8(a, vdupq_n_s8((signed char)sh - 8))));
  // floating point vectors
  float32x4_t fa = vreinterpretq_f32_u8(a), fb = vreinterpretq_f32_u8(b), fc = vreinterpretq_f32_u8(c);
  float rr[4] = { rf(), rf(), rf(), rf() }; float32x4_t fr = vld1q_f32(rr); double dd[2] = { rd(), rd() }; float64x2_t dr = vld1q_f64(dd), dr2 = vreinterpretq_f64_u8(b);
  MV(f32(vaddq_f32(fr,fa))); MV(f32(vmulq_f32(fr,fb))); MV(f32(vdivq_f32(fr,fc))); MV(f32(vfmaq_f32(fc,fr,fa))); MV(f32(vfmsq_f32(fc,fr,fa))); MV(f32(vmaxq_f32(fr,fa))); MV(f32(vminnmq_f32(fr,fa))); MV(f32(vabdq_f32(fr,fa))); MV(f32(vpaddq_f32(fr,fa)));
  MV(f64(vaddq_f64(dr,dr2))); MV(f64(vsubq_f64(dr,dr2))); MV(f64(vmulq_f64(dr,dr2))); MV(f64(vdivq_f64(dr,dr2))); MV(f64(vfmaq_f64(dr2,dr,dr))); MV(f64(vmaxnmq_f64(dr,dr2))); MV(f64(vpmaxq_f64(dr,dr2))); MV(f64(vsqrtq_f64(dr))); MV(f64(vrndaq_f64(dr))); MV(f64(vrndmq_f64(dr))); MV(f64(vabsq_f64(dr))); MV(f64(vnegq_f64(dr)));
  MV(u32(vcgtq_f32(fr,fa))); MV(u64(vceqq_f64(dr,dr2))); MV(u32(vcageq_f32(fr,fb))); MV(u32(vcltzq_f32(fr))); MV(u64(vclezq_f64(dr))); MV(u32(vcgezq_f32(fr)));
  MV(s32(vcvtq_s32_f32(fr))); MV(u32(vcvtq_u32_f32(fr))); MV(s64(vcvtnq_s64_f64(dr))); MV(f32(vcvtq_f32_s32(vreinterpretq_s32_u8(a)))); MV(f64(vcvtq_f64_u64(vreinterpretq_u64_u8(a)))); MV(f64(vcvt_f64_f32(vget_low_f32(fr)))); MV(f32(vcvt_high_f32_f64(vget_low_f32(fr), dr))); MV(f32(vcvtq_n_f32_s32(vreinterpretq_s32_u8(a), 12))); MV(s32(vcvtq_n_s32_f32(fr, 4)));
  MV(f32(vmulq_laneq_f32(fr, fa, 2))); MV(f64(vfmaq_laneq_f64(dr2, dr, dr, 1))); MV(f32(vrecpsq_f32(fr,fa))); MV(f32(vrsqrtsq_f32(fr,fa))); MV(f64(vmulxq_f64(dr,dr2)));
  mix(vmaxvq_f32(fr) == vmaxvq_f32(fr)); { float m = vmaxnmvq_f32(fr); union{float f; u32 u;} q; q.f = m; mix(q.u); q.f = vminvq_f32(fr); mix(q.u); }
  { double x = vpaddd_f64(dr); union{double f; u64 u;} q; q.f = x; mix(q.u); q.f = vpmaxnmqd_f64(dr); mix(q.u); }
  // scalar SIMD
  mix(vaddd_u64(rnd(), rnd())); mix(vcgtd_s64(rnd(), rnd())); mix(vshld_n_u64(rnd(), 7)); mix(vshrd_n_u64(rnd(), 9)); mix(vqaddd_s64(rnd(), rnd())); mix(vqsubb_u8((unsigned char)rnd(), (unsigned char)rnd())); mix(vqmovnd_u64(rnd())); mix(vabsd_s64(rnd())); mix(vnegd_s64(rnd()));
}
__attribute__((noinline)) static void crypto(void){
  uint8x16_t a = rv(), k = rv();
  mixv(vaeseq_u8(a,k)); mixv(vaesdq_u8(a,k)); mixv(vaesmcq_u8(a)); mixv(vaesimcq_u8(a));
  // SHA-512 and RAX1 (as words: the build's -march has no sha3).
  { uint8x16_t d = rv(), n = rv(), m = rv();
    asm volatile("mov v20.16b, %0.16b\n mov v21.16b, %1.16b\n mov v22.16b, %2.16b\n"
      ".inst 0xce768ab4\n .inst 0xce7682b4\n .inst 0xce7686b5\n .inst 0xcec082b6\n .inst 0xce768e94\n"
      "mov %0.16b, v20.16b\n mov %1.16b, v21.16b\n mov %2.16b, v22.16b" : "+w"(d), "+w"(n), "+w"(m) :: "v20", "v21", "v22", "v23");
    mixv(d); mixv(n); mixv(m); }
  uint32x4_t x = vreinterpretq_u32_u8(a), y = vreinterpretq_u32_u8(k), z = vreinterpretq_u32_u8(rv()); u32 e = (u32)rnd();
  MV(u32(vsha1cq_u32(x,e,y))); MV(u32(vsha1pq_u32(x,e,y))); MV(u32(vsha1mq_u32(x,e,y))); mix(vsha1h_u32(e)); MV(u32(vsha1su0q_u32(x,y,z))); MV(u32(vsha1su1q_u32(x,y)));
  MV(u32(vsha256hq_u32(x,y,z))); MV(u32(vsha256h2q_u32(x,y,z))); MV(u32(vsha256su0q_u32(x,y))); MV(u32(vsha256su1q_u32(x,y,z)));
  MV(p128(vmull_p64(rnd(), rnd()))); 
  u64 v = rnd(); u32 c = (u32)rnd(); mix(__crc32b(c,(unsigned char)v)); mix(__crc32h(c,(unsigned short)v)); mix(__crc32w(c,(u32)v)); mix(__crc32d(c,v)); mix(__crc32cb(c,(unsigned char)v)); mix(__crc32cd(c,v));
}
__attribute__((noinline)) static void vec2(void){
  // The integer forms the x64 code runs as SSE (NativeEmitter.Simd), in each size and both widths.
  uint8x16_t a = rv(), b = rv(), c = rv(); uint8x8_t a8 = vget_low_u8(a), b8 = vget_low_u8(b), c8 = vget_high_u8(c);
  uint8x16_t ix = vandq_u8(b, vdupq_n_u8(0x3f)); uint8x8_t ix8 = vget_low_u8(vandq_u8(c, vdupq_n_u8(0x1f)));
  uint8x16x3_t t3 = { { a, b, c } }; uint8x8x4_t t4 = { { a8, b8, c8, a8 } }; uint8x16x2_t t2 = { { c, a } };
  mixv(vqtbl3q_u8(t3, ix)); mixv(vcombine_u8(vtbl4_u8(t4, ix8), vqtbx1_u8(b8, a, ix8))); mixv(vqtbx2q_u8(a, t2, ix)); mixv(vqtbl1q_u8(a, ix));
  mixv(vcombine_u8(vext_u8(a8, b8, 7), vext_u8(b8, a8, 1))); mixv(vextq_u8(b, c, 4)); mixv(vextq_u8(c, a, 15));
  MV(u16(vcombine_u16(vzip1_u16(vreinterpret_u16_u8(a8), vreinterpret_u16_u8(b8)), vzip2_u16(vreinterpret_u16_u8(a8), vreinterpret_u16_u8(b8)))));
  MV(u32(vcombine_u32(vzip2_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(c8)), vuzp1_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(c8)))));
  mixv(vcombine_u8(vzip2_u8(a8, b8), vuzp1_u8(a8, b8))); MV(u64(vzip1q_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(b)))); MV(u64(vzip2q_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(c))));
  MV(u16(vuzp2q_u16(vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(b)))); MV(u32(vuzp2q_u32(vreinterpretq_u32_u8(c), vreinterpretq_u32_u8(b)))); MV(u64(vuzp1q_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(c)))); MV(u16(vzip1q_u16(vreinterpretq_u16_u8(c), vreinterpretq_u16_u8(a)))); MV(u32(vzip2q_u32(vreinterpretq_u32_u8(b), vreinterpretq_u32_u8(a))));
  mix(vaddvq_u8(a)); mix(vaddv_u16(vreinterpret_u16_u8(b8))); mix(vaddvq_u16(vreinterpretq_u16_u8(c))); mix(vaddvq_u32(vreinterpretq_u32_u8(b))); mix(vaddv_u8(c8));
  mixv(vcombine_u8(vpmax_u8(a8, b8), vpmin_u8(b8, c8))); MV(s16(vcombine_s16(vpmin_s16(vreinterpret_s16_u8(a8), vreinterpret_s16_u8(b8)), vpmax_s16(vreinterpret_s16_u8(c8), vreinterpret_s16_u8(a8)))));
  MV(u32(vcombine_u32(vpadd_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(b8)), vpmax_u32(vreinterpret_u32_u8(c8), vreinterpret_u32_u8(a8))))); mixv(vpaddq_u8(a, b)); MV(s8(vpmaxq_s8(vreinterpretq_s8_u8(a), vreinterpretq_s8_u8(c)))); MV(u16(vpaddq_u16(vreinterpretq_u16_u8(c), vreinterpretq_u16_u8(b)))); MV(s32(vpminq_s32(vreinterpretq_s32_u8(a), vreinterpretq_s32_u8(b)))); mixv(vpminq_u8(c, a));
  mixv(vcgeq_u8(a, b)); MV(u16(vcgtq_u16(vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(c)))); MV(u16(vcgeq_s16(vreinterpretq_s16_u8(a), vreinterpretq_s16_u8(b)))); MV(u32(vcombine_u32(vcge_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(b8)), vclt_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(c8)))));
  mixv(vtstq_u8(a, b)); MV(u32(vcombine_u32(vtst_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(b8)), vcgt_s32(vreinterpret_s32_u8(a8), vreinterpret_s32_u8(b8))))); MV(u64(vtstq_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(c)))); MV(u64(vcgeq_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(b))));
  MV(s8(vmaxq_s8(vreinterpretq_s8_u8(a), vreinterpretq_s8_u8(b)))); MV(u16(vminq_u16(vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(c)))); MV(u32(vcombine_u32(vmax_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(b8)), vmin_u32(vreinterpret_u32_u8(c8), vreinterpret_u32_u8(b8))))); MV(s16(vminq_s16(vreinterpretq_s16_u8(c), vreinterpretq_s16_u8(b)))); mixv(vminq_u8(a, c)); MV(s8(vminq_s8(vreinterpretq_s8_u8(c), vreinterpretq_s8_u8(b))));
  MV(u16(vdupq_laneq_u16(vreinterpretq_u16_u8(a), 5))); mixv(vcombine_u8(vdup_laneq_u8(b, 13), vdup_laneq_u8(c, 2))); MV(s32(vdupq_laneq_s32(vreinterpretq_s32_u8(c), 3)));
  mixv(vcopyq_laneq_u8(a, 3, b, 9)); MV(u16(vcopyq_laneq_u16(vreinterpretq_u16_u8(a), 7, vreinterpretq_u16_u8(c), 2))); MV(u64(vcopyq_laneq_u64(vreinterpretq_u64_u8(b), 1, vreinterpretq_u64_u8(a), 0)));
  MV(u16(vcombine_u16(vmovn_u32(vreinterpretq_u32_u8(a)), vreinterpret_u16_u32(vmovn_u64(vreinterpretq_u64_u8(b)))))); MV(u16(vmovn_high_u32(vreinterpret_u16_u8(c8), vreinterpretq_u32_u8(a))));
  MV(u32(vshll_n_u16(vreinterpret_u16_u8(a8), 3))); mixv(vreinterpretq_u8_u16(vshll_high_n_u8(b, 7))); MV(s32(vmovl_s16(vreinterpret_s16_u8(c8)))); MV(s64(vmovl_high_s32(vreinterpretq_s32_u8(a)))); MV(u64(vmovl_u32(vreinterpret_u32_u8(b8))));
  MV(s16(vshrq_n_s16(vreinterpretq_s16_u8(a), 15))); MV(u32(vshrq_n_u32(vreinterpretq_u32_u8(b), 32))); MV(s32(vshrq_n_s32(vreinterpretq_s32_u8(c), 32))); MV(u16(vcombine_u16(vshr_n_u16(vreinterpret_u16_u8(a8), 9), vshr_n_u16(vreinterpret_u16_u8(b8), 1)))); MV(s32(vshrq_n_s32(vreinterpretq_s32_u8(a), 3)));
  MV(u32(vcombine_u32(vshl_n_u32(vreinterpret_u32_u8(a8), 31), vshl_n_u32(vreinterpret_u32_u8(c8), 5)))); MV(s64(vshlq_n_s64(vreinterpretq_s64_u8(b), 17))); MV(u16(vshlq_n_u16(vreinterpretq_u16_u8(c), 1)));
  MV(s8(vnegq_s8(vreinterpretq_s8_u8(a)))); MV(s32(vcombine_s32(vneg_s32(vreinterpret_s32_u8(b8)), vneg_s32(vreinterpret_s32_u8(c8))))); MV(s64(vnegq_s64(vreinterpretq_s64_u8(c))));
  MV(u16(vcombine_u16(vrev64_u16(vreinterpret_u16_u8(a8)), vrev64_u16(vreinterpret_u16_u8(c8))))); MV(u16(vrev64q_u16(vreinterpretq_u16_u8(b))));
  MV(u64(vaddq_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(b)))); mixv(vcombine_u8(vsub_u8(a8, c8), vadd_u8(b8, c8))); MV(u32(vsubq_u32(vreinterpretq_u32_u8(c), vreinterpretq_u32_u8(a))));
  MV(s8(vqaddq_s8(vreinterpretq_s8_u8(a), vreinterpretq_s8_u8(b)))); MV(u16(vcombine_u16(vqsub_u16(vreinterpret_u16_u8(a8), vreinterpret_u16_u8(b8)), vqadd_u16(vreinterpret_u16_u8(c8), vreinterpret_u16_u8(a8))))); MV(s16(vqsubq_s16(vreinterpretq_s16_u8(c), vreinterpretq_s16_u8(a))));
}
// FPSR.QC after one saturating instruction, read right after it (the guest kernel need not keep FPSR across a task switch).
#define QC(ins, ...) do { uint8x16_t r_; u64 f_; asm volatile("msr fpsr, xzr\n " ins "\n mrs %1, fpsr" : "=&w"(r_), "=r"(f_) : __VA_ARGS__); mixv(r_); mixl(f_ >> 27 & 1, __COUNTER__); } while (0)
__attribute__((noinline)) static void vec3(void){
  // More SSE forms: byte shifts, accumulate, narrowing (saturating: FPSR.QC), widening, TRN, max/min across, MUL/MLA, NOT.
  uint8x16_t a = rv(), b = rv(), c = rv(); uint8x8_t a8 = vget_low_u8(a), b8 = vget_low_u8(b), c8 = vget_high_u8(c);
  int8x16_t sa = vreinterpretq_s8_u8(a);
  MV(s8(vshrq_n_s8(sa, 4))); MV(s8(vshrq_n_s8(sa, 7))); MV(s8(vshrq_n_s8(sa, 8))); mixv(vshrq_n_u8(a, 2)); mixv(vshrq_n_u8(b, 8)); mixv(vshlq_n_u8(c, 6)); mixv(vcombine_u8(vshl_n_u8(a8, 1), vshr_n_u8(b8, 5)));
  mixv(vsraq_n_u8(a, b, 3)); MV(s8(vsraq_n_s8(sa, vreinterpretq_s8_u8(c), 8))); MV(u32(vsraq_n_u32(vreinterpretq_u32_u8(a), vreinterpretq_u32_u8(b), 19))); MV(s16(vsraq_n_s16(vreinterpretq_s16_u8(c), vreinterpretq_s16_u8(a), 16))); MV(u64(vsraq_n_u64(vreinterpretq_u64_u8(b), vreinterpretq_u64_u8(c), 64)));
  mixv(vcombine_u8(vshrn_n_u16(vreinterpretq_u16_u8(a), 4), vshrn_n_u16(vreinterpretq_u16_u8(b), 8))); MV(u16(vshrn_high_n_u32(vreinterpret_u16_u8(c8), vreinterpretq_u32_u8(a), 13))); MV(u32(vcombine_u32(vshrn_n_u64(vreinterpretq_u64_u8(b), 32), vshrn_n_u64(vreinterpretq_u64_u8(c), 1))));
  mixv(vcombine_u8(vqmovun_s16(vreinterpretq_s16_u8(a)), vqmovn_u16(vreinterpretq_u16_u8(b))));
  mixv(vqmovun_high_s16(c8, vshrq_n_s16(vreinterpretq_s16_u8(b), 7)));
  MV(s8(vcombine_s8(vqmovn_s16(vreinterpretq_s16_u8(c)), vqmovn_s16(vshrq_n_s16(vreinterpretq_s16_u8(a), 8)))));
  MV(u16(vcombine_u16(vqmovun_s32(vreinterpretq_s32_u8(a)), vqmovn_s32(vreinterpretq_s32_u8(b))))); MV(u16(vqmovn_high_u32(vreinterpret_u16_u8(a8), vreinterpretq_u32_u8(c))));
  uint16x4_t n5 = vqmovn_u32(vshrq_n_u32(vreinterpretq_u32_u8(c), 15)); MV(u16(vcombine_u16(n5, n5)));
  MV(s8(vqaddq_s8(sa, vreinterpretq_s8_u8(b)))); MV(u16(vqsubq_u16(vreinterpretq_u16_u8(a), vshrq_n_u16(vreinterpretq_u16_u8(a), 1))));
  MV(u16(vaddl_u8(a8, b8))); MV(s16(vaddl_high_s8(sa, vreinterpretq_s8_u8(c)))); MV(u32(vaddw_u16(vreinterpretq_u32_u8(a), vreinterpret_u16_u8(c8)))); MV(s64(vaddw_high_s32(vreinterpretq_s64_u8(b), vreinterpretq_s32_u8(a))));
  MV(s32(vsubl_s16(vreinterpret_s16_u8(a8), vreinterpret_s16_u8(b8)))); MV(u16(vsubw_high_u8(vreinterpretq_u16_u8(c), a))); MV(u64(vsubl_high_u32(vreinterpretq_u32_u8(b), vreinterpretq_u32_u8(c))));
  mixv(vtrn1q_u8(a, b)); mixv(vtrn2q_u8(b, c)); MV(u16(vtrn1q_u16(vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(c)))); MV(u32(vtrn2q_u32(vreinterpretq_u32_u8(c), vreinterpretq_u32_u8(a)))); MV(u64(vtrn1q_u64(vreinterpretq_u64_u8(a), vreinterpretq_u64_u8(b))));
  mixv(vcombine_u8(vtrn2_u8(a8, b8), vtrn1_u8(c8, a8))); MV(u16(vcombine_u16(vtrn2_u16(vreinterpret_u16_u8(a8), vreinterpret_u16_u8(c8)), vtrn1_u16(vreinterpret_u16_u8(b8), vreinterpret_u16_u8(a8))))); MV(u32(vcombine_u32(vtrn2_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(b8)), vtrn1_u32(vreinterpret_u32_u8(c8), vreinterpret_u32_u8(b8)))));
  mix(vmaxvq_u8(a)); mix(vminv_u8(b8)); mix(vmaxvq_s16(vreinterpretq_s16_u8(c))); mix(vminv_u16(vreinterpret_u16_u8(a8))); mix(vmaxvq_u32(vreinterpretq_u32_u8(b))); mix(vminvq_s32(vreinterpretq_s32_u8(a))); mix(vmaxv_s8(vreinterpret_s8_u8(c8))); mix(vminvq_s8(sa));
  MV(u16(vmulq_u16(vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(b)))); MV(u32(vcombine_u32(vmul_u32(vreinterpret_u32_u8(a8), vreinterpret_u32_u8(c8)), vmls_u32(vreinterpret_u32_u8(b8), vreinterpret_u32_u8(a8), vreinterpret_u32_u8(c8)))));
  MV(u32(vmlaq_u32(vreinterpretq_u32_u8(c), vreinterpretq_u32_u8(a), vreinterpretq_u32_u8(b)))); MV(s16(vmlsq_s16(vreinterpretq_s16_u8(a), vreinterpretq_s16_u8(b), vreinterpretq_s16_u8(c))));
  mixv(vmvnq_u8(a)); mixv(vcombine_u8(vmvn_u8(b8), c8));
  uint8x16_t h = vshrq_n_u8(a, 1);
  QC("sqadd %0.16b, %2.16b, %3.16b", "w"(a), "w"(b)); QC("sqadd %0.16b, %2.16b, %3.16b", "w"(h), "w"(h)); QC("uqadd %0.8b, %2.8b, %3.8b", "w"(a), "w"(c));
  QC("sqsub %0.8h, %2.8h, %3.8h", "w"(c), "w"(a)); QC("uqsub %0.4h, %2.4h, %3.4h", "w"(b), "w"(a)); QC("uqsub %0.16b, %2.16b, %3.16b", "w"(a), "w"(h));
  QC("sqxtun %0.8b, %2.8h", "w"(a)); QC("sqxtun %0.8b, %2.8h", "w"(vshrq_n_u16(vreinterpretq_u16_u8(a), 9))); QC("uqxtn %0.4h, %2.4s", "w"(b)); QC("sqxtn %0.8b, %2.8h", "w"(vreinterpretq_u8_s16(vshrq_n_s16(vreinterpretq_s16_u8(c), 8))));
  QC("mov %0.16b, %2.16b\n sqxtn2 %0.16b, %3.8h", "w"(a), "w"(c)); QC("mov %0.16b, %2.16b\n uqxtn2 %0.8h, %3.4s", "w"(b), "w"(vshrq_n_u32(vreinterpretq_u32_u8(a), 17)));
}
static unsigned char lbuf[4096 + 256] __attribute__((aligned(4096)));
__attribute__((noinline)) static void ldst(void){
  // LD1/ST1 (multiple structures): 1-4 registers, 64- and 128-bit, no offset and post-indexed (immediate and register),
  // register numbers wrapping past v31, and accesses across a page boundary.
  for (int k = 0; k < 256; k++) lbuf[4096 - 128 + k] = (unsigned char)rnd();
  for (int base = 4096 - 128; base <= 4096 + 64; base += 24) {
    unsigned char *p = lbuf + base, *q = p; long step = 8 + (rnd() & 7);
    uint8x16_t r[4];
    asm volatile("ld1 {v0.16b}, [%0]\n mov %1.16b, v0.16b" : "+r"(q), "=w"(r[0]) :: "v0", "memory"); mixv(r[0]);
    asm volatile("ld1 {v1.8b, v2.8b}, [%0], #16\n mov %1.16b, v1.16b\n mov %2.16b, v2.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]) :: "v1", "v2", "memory"); mixv(r[0]); mixv(r[1]); mixl((u64)(q - p), 1);
    asm volatile("ld1 {v30.4s, v31.4s, v0.4s}, [%0], %4\n mov %1.16b, v30.16b\n mov %2.16b, v31.16b\n mov %3.16b, v0.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]), "=w"(r[2]) : "r"(step) : "v30", "v31", "v0", "memory"); mixv(r[0]); mixv(r[1]); mixv(r[2]); mixl((u64)(q - p), 2);
    q = p;
    asm volatile("ld1 {v4.2d, v5.2d, v6.2d, v7.2d}, [%0], #64\n mov %1.16b, v4.16b\n mov %2.16b, v5.16b\n mov %3.16b, v6.16b\n mov %4.16b, v7.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]), "=w"(r[2]), "=w"(r[3]) :: "v4", "v5", "v6", "v7", "memory"); mixv(r[0]); mixv(r[1]); mixv(r[2]); mixv(r[3]); mixl((u64)(q - p), 3);
    asm volatile("ld1 {v29.8b, v30.8b, v31.8b, v0.8b}, [%0]\n mov %1.16b, v29.16b\n mov %2.16b, v0.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]) :: "v29", "v30", "v31", "v0", "memory"); mixv(r[0]); mixv(r[1]);
    // Stores of what the loads gave, back somewhere else.
    uint8x16_t a = rv(), b = rv(), c = rv(), d = rv(); q = p;
    asm volatile("mov v16.16b, %1.16b\n mov v17.16b, %2.16b\n mov v18.16b, %3.16b\n mov v19.16b, %4.16b\n st1 {v16.16b, v17.16b, v18.16b, v19.16b}, [%0], #64" : "+r"(q) : "w"(a), "w"(b), "w"(c), "w"(d) : "v16", "v17", "v18", "v19", "memory"); mixl((u64)(q - p), 4);
    q = p + 8;
    asm volatile("mov v31.16b, %1.16b\n mov v0.16b, %2.16b\n st1 {v31.8b, v0.8b}, [%0], %3" : "+r"(q) : "w"(c), "w"(a), "r"(step) : "v31", "v0", "memory"); mixl((u64)(q - p), 5);
    asm volatile("mov v20.16b, %1.16b\n mov v21.16b, %2.16b\n mov v22.16b, %3.16b\n st1 {v20.2s, v21.2s, v22.2s}, [%0]" : "+r"(q) : "w"(d), "w"(b), "w"(a) : "v20", "v21", "v22", "memory");
    asm volatile("mov v3.16b, %1.16b\n st1 {v3.16b}, [%0], #16" : "+r"(q) : "w"(b) : "v3", "memory"); mixl((u64)(q - p), 6);
    for (int k = 0; k < 96; k += 8) { u64 v; __builtin_memcpy(&v, p + k, 8); mixl(v, 7); }
    // Interleaving and single-structure forms.
    uint8x16x2_t l2 = vld2q_u8(p); mixv(l2.val[0]); mixv(l2.val[1]);
    uint16x4x3_t l3 = vld3_u16((uint16_t *)p); MV(u16(vcombine_u16(l3.val[0], l3.val[1]))); MV(u16(vcombine_u16(l3.val[2], l3.val[0])));
    uint32x4x4_t l4 = vld4q_u32((uint32_t *)p); for (int k = 0; k < 4; k++) MV(u32(l4.val[k]));
    uint16x8x4_t h4 = vld4q_u16((uint16_t *)(p + 2)); for (int k = 0; k < 4; k++) MV(u16(h4.val[k]));
    uint64x2x2_t d2 = vld2q_u64((uint64_t *)(p + 8)); MV(u64(d2.val[0])); MV(u64(d2.val[1]));
    uint8x8x4_t b4 = vld4_u8(p + 3); mixv(vcombine_u8(b4.val[0], b4.val[3])); mixv(vcombine_u8(b4.val[1], b4.val[2]));
    MV(u32(vld1q_lane_u32((uint32_t *)(p + 4), vreinterpretq_u32_u8(a), 2))); mixv(vld1q_lane_u8(p + 7, b, 14)); MV(u64(vld1q_lane_u64((uint64_t *)(p + 16), vreinterpretq_u64_u8(c), 1)));
    MV(u16(vld1q_dup_u16((uint16_t *)(p + 6)))); MV(u32(vcombine_u32(vld1_dup_u32((uint32_t *)(p + 12)), vld1_dup_u32((uint32_t *)p)))); MV(u64(vld1q_dup_u64((uint64_t *)(p + 40))));
    uint32x4x4_t r4 = vld4q_dup_u32((uint32_t *)(p + 20)); for (int k = 0; k < 4; k++) MV(u32(r4.val[k]));
    uint8x8x2_t r2 = vld2_dup_u8(p + 9); mixv(vcombine_u8(r2.val[0], r2.val[1]));
    uint16x8x3_t s3 = { { vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(b), vreinterpretq_u16_u8(c) } };
    uint16x8x3_t g3 = vld3q_lane_u16((uint16_t *)(p + 30), s3, 5); for (int k = 0; k < 3; k++) MV(u16(g3.val[k]));
    unsigned char *o = p + 100;
    uint8x16x3_t w3 = { { c, a, d } }; vst3q_u8(o, w3);
    uint16x4x2_t w2 = { { vget_low_u16(vreinterpretq_u16_u8(b)), vget_high_u16(vreinterpretq_u16_u8(d)) } }; vst2_u16((uint16_t *)(o + 48), w2);
    uint32x4x4_t w4 = { { vreinterpretq_u32_u8(a), vreinterpretq_u32_u8(b), vreinterpretq_u32_u8(c), vreinterpretq_u32_u8(d) } }; vst4q_u32((uint32_t *)(o + 56), w4);
    vst1q_lane_u32((uint32_t *)(o + 3), vreinterpretq_u32_u8(d), 3); vst1_lane_u8(o + 1, vget_low_u8(c), 6); { uint16x8x4_t w8 = { { vreinterpretq_u16_u8(a), vreinterpretq_u16_u8(b), vreinterpretq_u16_u8(c), vreinterpretq_u16_u8(d) } }; vst4q_lane_u16((uint16_t *)(o + 21), w8, 7); }
    for (int k = 0; k < 128; k += 8) { u64 v; __builtin_memcpy(&v, o + k, 8); mixl(v, 8); }
    q = p;
    asm volatile("ld4 {v4.8h, v5.8h, v6.8h, v7.8h}, [%0], %5\n mov %1.16b, v4.16b\n mov %2.16b, v5.16b\n mov %3.16b, v6.16b\n mov %4.16b, v7.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]), "=w"(r[2]), "=w"(r[3]) : "r"(step) : "v4", "v5", "v6", "v7", "memory"); for (int k = 0; k < 4; k++) mixv(r[k]); mixl((u64)(q - p), 9);
    asm volatile("ld3r {v30.8b, v31.8b, v0.8b}, [%0], #3\n mov %1.16b, v30.16b\n mov %2.16b, v31.16b\n mov %3.16b, v0.16b" : "+r"(q), "=w"(r[0]), "=w"(r[1]), "=w"(r[2]) :: "v30", "v31", "v0", "memory"); for (int k = 0; k < 3; k++) mixv(r[k]); mixl((u64)(q - p), 10);
    asm volatile("mov v8.16b, %1.16b\n mov v9.16b, %2.16b\n ld2 {v8.s, v9.s}[3], [%0], #8\n mov %1.16b, v8.16b\n mov %2.16b, v9.16b" : "+r"(q), "+w"(r[0]), "+w"(r[1]) :: "v8", "v9", "memory"); mixv(r[0]); mixv(r[1]); mixl((u64)(q - p), 11);
    asm volatile("mov v10.16b, %1.16b\n st1 {v10.d}[1], [%0], %2" : "+r"(q) : "w"(c), "r"(step) : "v10", "memory"); mixl((u64)(q - p), 12);
    for (int k = 0; k < 96; k += 8) { u64 v; __builtin_memcpy(&v, p + k, 8); mixl(v, 13); }
  }
}
__attribute__((noinline)) static void newer(void){
  // FJCVTZS (with its Z flag), SDOT/UDOT (vector) and LDAPR, as words.
  static const double js[] = { 0.0, -0.0, 1.5, -1.5, 2147483647.0, 2147483648.0, -2147483648.0, -2147483649.0, 4294967296.5, 3e9, -3e9, 1e20, -1e20, 1e300, 5e-324,
    __builtin_inf(), -__builtin_inf(), __builtin_nan("") };
  for (int k = 0; k < (int)(sizeof js / sizeof js[0]) + 4; k++) {
    double v = k < (int)(sizeof js / sizeof js[0]) ? js[k] : rd(); u64 r, f;
    asm volatile("fmov d16, %d2\n .inst 0x1e7e0200\n mrs %1, nzcv\n mov %w0, w0" : "=r"(r), "=r"(f) : "w"(v) : "x0", "v16", "cc");
    mixl(r, 1); mixl(f, 2);
  }
  uint8x16_t a = rv(), b = rv(), d = rv(), e = rv(), g = rv();
  asm volatile("mov v1.16b, %3.16b\n mov v2.16b, %4.16b\n mov v0.16b, %0.16b\n mov v3.16b, %1.16b\n mov v4.16b, %2.16b\n"
    ".inst 0x4e829420\n .inst 0x6e829423\n .inst 0x0e829424\n mov %0.16b, v0.16b\n mov %1.16b, v3.16b\n mov %2.16b, v4.16b"
    : "+w"(d), "+w"(e), "+w"(g) : "w"(a), "w"(b) : "v0", "v1", "v2", "v3", "v4");
  mixv(d); mixv(e); mixv(g);
  u64 cell[2] = { rnd(), rnd() }, x, y;
  asm volatile("mov x9, %2\n .inst 0xf8bfc12a\n .inst 0xb8bfc12b\n mov %0, x10\n mov %1, x11" : "=r"(x), "=r"(y) : "r"(cell) : "x9", "x10", "x11", "memory");
  mixl(x, 3); mixl(y, 4);
}
void _start(void){
  for (int i = 0; i < 400; i++) { fp(); vec(); vec2(); vec3(); ldst(); newer(); crypto(); }
#ifdef TRACE
  flush();
#endif
  char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n';
  sys(64, 1, (long)buf, 17); sys(93, 0, 0, 0); for(;;);
}
