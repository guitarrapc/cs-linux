// LSE atomics (CAS, LDADD, LDCLR, LDEOR, LDSET, SWP) of every size, folded into one hash: the
// interpreter and the block JIT must print the same. Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.1-a -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld atomics.c -o atomics && llvm-strip atomics
typedef unsigned long u64; typedef unsigned int u32; typedef unsigned short u16; typedef unsigned char u8;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static volatile u8 b8; static volatile u16 b16; static volatile u32 b32; static volatile u64 b64;
#define OPS(T, v) \
  h = h*31 + __atomic_fetch_add(&v, (T)(i*7+1), __ATOMIC_SEQ_CST); \
  h = h*31 + __atomic_fetch_and(&v, (T)~(i*3), __ATOMIC_ACQUIRE); \
  h = h*31 + __atomic_fetch_xor(&v, (T)(i*0x9e3779b97f4a7c15UL), __ATOMIC_RELEASE); \
  h = h*31 + __atomic_fetch_or(&v, (T)(i<<3), __ATOMIC_RELAXED); \
  h = h*31 + __atomic_exchange_n(&v, (T)(h ^ i), __ATOMIC_SEQ_CST); \
  { T e = (T)(i & 1 ? v : v + 1); h = h*31 + __atomic_compare_exchange_n(&v, &e, (T)(h + i), 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST); h = h*31 + e; } \
  h = h*31 + v;
void _start(void){
  u64 h = 1;
  for (u64 i = 0; i < 3000; i++) { OPS(u8, b8) OPS(u16, b16) OPS(u32, b32) OPS(u64, b64) }
  char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n';
  sys(64, 1, (long)buf, 17); sys(93, 0, 0, 0); for(;;);
}
