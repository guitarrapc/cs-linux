// A loop around MOVZ Xd, #0xdead, whose value is stored and read back: what the tests of the
// block JIT's own checks run with CSLINUX_BBJIT_INJECT=movz-dead, which makes the translator get that
// one instruction wrong (scripts/jit-safety-test.sh). Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector \
//     -fuse-ld=lld inject.c -o inject && llvm-strip inject
typedef unsigned long u64;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static volatile u64 sink[64];
void _start(void){
  u64 h = 0;
  for (u64 i = 0; i < 5000; i++) {
    u64 v;
    asm volatile("movz %0, #0xdead" : "=r"(v));
    sink[i & 63] = v + i;
    h = h * 31 + sink[(i * 7) & 63];
  }
  char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n';
  sys(64, 1, (long)buf, 17); sys(93, 0, 0, 0); for(;;);
}
