// The AES, polynomial multiply, SHA-1, SHA-256, SHA-512 and CRC32 instructions on random values, with the
// destination apart from and equal to the sources. Each result is folded into one hash, which the
// interpreter (kwemu), the block JIT's native code and its helpers must all print. Built with:
//   clang --target=aarch64-linux-gnu -march=armv8.2-a+crypto+sha3+crc -O2 -ffreestanding \
//     -nostdlib -static -fno-stack-protector -fuse-ld=lld crypto.c -o crypto && llvm-strip crypto
#include <arm_neon.h>
typedef unsigned long u64;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x2545f4914f6cdd1dULL;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 h = 1469598103934665603ULL;
static void mix(uint8x16_t v){ h = (h ^ vgetq_lane_u64(vreinterpretq_u64_u8(v),0)) * 1099511628211ULL; h = (h ^ vgetq_lane_u64(vreinterpretq_u64_u8(v),1)) * 1099511628211ULL; }
static uint8x16_t rv(void){ return vreinterpretq_u8_u64(vcombine_u64(vcreate_u64(rnd()), vcreate_u64(rnd()))); }
#define OP2(INS) do { uint8x16_t d = a; asm volatile(INS : "+w"(d) : "w"(b)); mix(d); } while (0)
#define SAME(INS) do { uint8x16_t d = a; asm volatile(INS : "+w"(d)); mix(d); } while (0)
#define OP3(INS) do { uint8x16_t d = a; asm volatile(INS : "+w"(d) : "w"(b), "w"(c)); mix(d); } while (0)
#define CRC(INS) do { unsigned r; asm volatile(INS : "=r"(r) : "r"((unsigned)x), "r"(y)); h = (h ^ r) * 1099511628211ULL; } while (0)
void _start(void)
{
  for (int i = 0; i < 20000; i++)
  {
    uint8x16_t a = rv(), b = rv(), c = rv();
    OP2("aese %0.16b, %1.16b"); OP2("aesd %0.16b, %1.16b"); OP2("aesmc %0.16b, %1.16b"); OP2("aesimc %0.16b, %1.16b");
    SAME("aese %0.16b, %0.16b"); SAME("aesmc %0.16b, %0.16b"); SAME("aesimc %0.16b, %0.16b"); SAME("aesd %0.16b, %0.16b");
    OP2("aese %0.16b, %1.16b\n aesmc %0.16b, %0.16b"); OP2("aesd %0.16b, %1.16b\n aesimc %0.16b, %0.16b");
    OP3("pmull %0.1q, %1.1d, %2.1d"); OP3("pmull2 %0.1q, %1.2d, %2.2d"); OP3("pmull %0.8h, %1.8b, %2.8b"); SAME("pmull2 %0.1q, %0.2d, %0.2d");
    OP3("sha1c %q0, %s1, %2.4s"); OP3("sha1p %q0, %s1, %2.4s"); OP3("sha1m %q0, %s1, %2.4s"); OP3("sha1su0 %0.4s, %1.4s, %2.4s");
    OP2("sha1su1 %0.4s, %1.4s"); OP2("sha1h %s0, %s1"); SAME("sha1c %q0, %s0, %0.4s"); SAME("sha1su0 %0.4s, %0.4s, %0.4s");
    OP3("sha256h %q0, %q1, %2.4s"); OP3("sha256h2 %q0, %q1, %2.4s"); OP3("sha256su1 %0.4s, %1.4s, %2.4s"); OP2("sha256su0 %0.4s, %1.4s");
    SAME("sha256h %q0, %q0, %0.4s"); SAME("sha256h2 %q0, %q0, %0.4s"); SAME("sha256su1 %0.4s, %0.4s, %0.4s");
    OP3("sha512h %q0, %q1, %2.2d"); OP3("sha512h2 %q0, %q1, %2.2d"); OP3("sha512su1 %0.2d, %1.2d, %2.2d"); OP2("sha512su0 %0.2d, %1.2d"); OP3("rax1 %0.2d, %1.2d, %2.2d");
    SAME("sha512h %q0, %q0, %0.2d"); SAME("sha512h2 %q0, %q0, %0.2d"); SAME("sha512su1 %0.2d, %0.2d, %0.2d"); SAME("rax1 %0.2d, %0.2d, %0.2d");
    u64 x = rnd(), y = rnd();
    CRC("crc32b %w0, %w1, %w2"); CRC("crc32h %w0, %w1, %w2"); CRC("crc32w %w0, %w1, %w2"); CRC("crc32x %w0, %w1, %x2");
    CRC("crc32cb %w0, %w1, %w2"); CRC("crc32ch %w0, %w1, %w2"); CRC("crc32cw %w0, %w1, %w2"); CRC("crc32cx %w0, %w1, %x2");
    CRC("crc32w %w0, wzr, %w2"); CRC("crc32x %w0, %w1, xzr"); CRC("crc32cx %w0, wzr, %x2");
  }
  char s[17]; for (int k = 0; k < 16; k++) s[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; s[16] = '\n';
  sys(64, 1, (long)s, 17); sys(93, 0, 0, 0);
}
