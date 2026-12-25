// Data addresses with a tag in the top byte (TBI0, bit 55 clear), as Android's allocator hands
// them out: loads and stores of every kind go to the untagged address, whatever tag the page was
// seen with before; a page mapped anew, given back or made code is not seen through an old tag; and system
// calls take tagged pointers once prctl(PR_SET_TAGGED_ADDR_CTRL) asked for it, and only then.
// Prints "tbidata ok N", or what failed.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.2-a -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld tbidata.c -o tbidata && llvm-strip tbidata
typedef unsigned long u64; typedef unsigned int u32; typedef unsigned char u8;
static long sys6(long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d, x4 asm("x4") = e, x5 asm("x5") = f;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
  return x0;
}
#define MMAP(at, prot) sys6(222, (long)(at), 4096, prot, 0x32 /* PRIVATE|FIXED|ANONYMOUS */, -1, 0)
static void say(const char *s, u64 n) {
  char b[64]; int k = 0, m = 0; char t[24];
  while (*s) b[k++] = *s++;
  do t[m++] = '0' + n % 10; while (n /= 10);
  while (m) b[k++] = t[--m];
  b[k++] = '\n';
  sys6(64, 1, (long)b, k, 0, 0, 0);
}
static void fail(const char *what, u64 i) { say(what, i); sys6(93, 1, 0, 0, 0, 0, 0); }
#define TAG(p, t) ((void *)((u64)(p) | (u64)((t) & 0xff) << 56))
static u8 area[4096 * 48] __attribute__((aligned(4096)));

// Every width, pairs, vectors, exclusives and atomics, through three tags of one address.
__attribute__((noinline)) static u64 mix(u64 *a, u64 *b, u64 *c, u64 v) {
  u64 r = 0, x, y; u32 w;
  asm volatile("str %1, [%0]" : : "r"(a), "r"(v) : "memory");
  asm volatile("ldr %0, [%1]" : "=r"(x) : "r"(b) : "memory"); r += x ^ v;
  asm volatile("strb %w1, [%0, #8]" : : "r"(b), "r"(v) : "memory");
  asm volatile("ldrb %w0, [%1, #8]" : "=r"(x) : "r"(c) : "memory"); r += x ^ (v & 255);
  asm volatile("stp %1, %2, [%0, #16]" : : "r"(c), "r"(v + 1), "r"(v + 2) : "memory");
  asm volatile("ldp %0, %1, [%2, #16]" : "=&r"(x), "=&r"(y) : "r"(a) : "memory"); r += (x ^ (v + 1)) + (y ^ (v + 2));
  asm volatile("ldr q0, [%0, #16]\n str q0, [%1, #32]" : : "r"(b), "r"(a) : "v0", "memory");
  asm volatile("ldur %0, [%1, #36]" : "=r"(x) : "r"(c) : "memory"); r += x ^ ((v + 1) >> 32 | (v + 2) << 32);
  asm volatile("1: ldaxr %0, [%2]\n add %0, %0, #5\n stlxr %w1, %0, [%2]\n cbnz %w1, 1b" : "=&r"(x), "=&r"(w) : "r"(b) : "memory");
  asm volatile("ldar %0, [%1]" : "=r"(x) : "r"(c) : "memory"); r += x ^ (v + 5);
  asm volatile(".arch armv8.2-a\n ldadd %2, %0, [%1]" : "=&r"(x) : "r"(a), "r"(7L) : "memory");
  asm volatile("ldr %0, [%1]" : "=r"(x) : "r"(b) : "memory"); r += x ^ (v + 12);
  // Writeback keeps the tag.
  asm volatile("mov %0, %2\n ldr %1, [%0], #8" : "=&r"(y), "=&r"(x) : "r"(c) : "memory"); r += y ^ ((u64)c + 8);
  return r;
}

#define GIVE_BACK "mov x8, #233\n and x0, x0, #0xffffffffffffff\n mov x1, #4096\n mov x2, #4 /* MADV_DONTNEED */\n svc 0\n"
// Writes and reads a page through one base in a loop, gives it back and reads on, in one stretch of code.
__attribute__((noinline)) static u64 given_back(u8 *p) {
  u64 r, x;
  asm volatile("mov x19, %2\n mov x20, #60\n"
               "1: stp x20, x20, [x19]\n str x20, [x19, #24]\n ldr %1, [x19, #8]\n subs x20, x20, #1\n b.ne 1b\n"
               "mov x0, x19\n" GIVE_BACK
               "ldr %0, [x19]\n mov x20, #30\n"
               "2: ldr %1, [x19, #24]\n orr %0, %0, %1\n ldr %1, [x19, #8]\n orr %0, %0, %1\n subs x20, x20, #1\n b.ne 2b"
               : "=&r"(r), "=&r"(x) : "r"(p) : "x0", "x1", "x2", "x8", "x19", "x20", "memory", "cc");
  return r;
}
__attribute__((noinline)) static u64 stack_given_back(u8 *p) {
  u64 r, x;
  asm volatile("mov x21, sp\n mov sp, %2\n mov x20, #60\n"
               "1: str x20, [sp, #8]\n ldr %1, [sp, #8]\n str x20, [sp, #32]\n subs x20, x20, #1\n b.ne 1b\n"
               "mov x0, sp\n" GIVE_BACK
               "ldr %0, [sp, #8]\n ldr %1, [sp, #32]\n orr %0, %0, %1\n mov sp, x21"
               : "=&r"(r), "=&r"(x) : "r"(p) : "x0", "x1", "x2", "x8", "x20", "x21", "memory", "cc");
  return r;
}

void _start(void) {
  u64 n = 0;
  for (u64 i = 0; i < 6000; i++) {
    u8 *p = area + (i % 32) * 4096 + (i * 72 & 0xf80);
    u64 r = mix((u64 *)TAG(p, i), (u64 *)TAG(p, i * 7 + 3), (u64 *)TAG(p, i & 1 ? 0 : i >> 3), i * 0x9e3779b97f4a7c15UL);
    if (r) fail("access ", i);
    n++;
    // An access that crosses a page, at a tag.
    u64 *q = (u64 *)TAG(area + (i % 31) * 4096 + 4092, i * 3), x;
    asm volatile("str %1, [%0]\n ldr %0, [%0]" : "+r"(q) : "r"(i) : "memory");
    x = (u64)q;
    if (x != i) fail("crossing ", i);
    n++;
  }
  // A page mapped anew reads as zeros through the tags that saw the old one.
  u8 *page = area + 36 * 4096;
  for (u64 i = 0; i < 400; i++) {
    for (u64 t = 0; t < 4; t++) *(volatile u64 *)TAG(page + 64, i + t * 31) = i + 1;
    if (MMAP(page, 3) != (long)page) fail("mmap ", i);
    for (u64 t = 0; t < 4; t++) if (*(volatile u64 *)TAG(page + 64, i + t * 31) != 0) fail("stale ", i);
    n++;
  }
  // Pages given back: the kernel flushes just their range, and the reads after it are zeros through
  // the tags that wrote them, a base register's and the stack pointer's too.
  if (sys6(222, (long)page, 7 * 4096, 3, 0x32, -1, 0) != (long)page) fail("mmap of 7 ", 0);
  for (u64 i = 0; i < 3200; i++) {
    u8 *p = page + i % 7 * 4096;
    for (u64 t = 0; t < 3; t++) *(volatile u64 *)TAG(p + 64, i + t * 31) = i + 1;
    if (given_back(TAG(p, i | 1))) fail("given back ", i);
    for (u64 t = 0; t < 3; t++) if (*(volatile u64 *)TAG(p + 64, i + t * 31) != 0) fail("given back, a tag ", i);
    if (stack_given_back(TAG(p, i | 1))) fail("given back stack ", i);
    n++;
  }
  // Code written and flushed through tagged pointers is what runs.
  u32 *code = (u32 *)(area + 45 * 4096);
  if (MMAP(code, 7) != (long)code) fail("mmap code ", 0);
  for (u64 i = 0; i < 400; i++) {
    u32 *w = TAG(code, i);
    w[0] = 0xd2800000u | (u32)i << 5; // mov x0, #i
    w[1] = 0xd65f03c0u;               // ret
    asm volatile("dc cvau, %0\n dsb ish\n ic ivau, %0\n dsb ish\n isb" : : "r"(w) : "memory");
    for (int k = 0; k < 12; k++) if (((u64(*)(void))code)() != i) fail("code ", i);
    n++;
  }
  // System calls: EFAULT for a tagged pointer until the task asks for the tagged address ABI.
  int fd[2]; char *msg = TAG("x", 0x35), got = 0;
  if (sys6(59, (long)fd, 0, 0, 0, 0, 0)) fail("pipe2 ", 0);
  if (sys6(64, fd[1], (long)msg, 1, 0, 0, 0) != -14) fail("untold write ", 0);
  if (sys6(167, 56, 0, 0, 0, 0, 0) != 0) fail("get ", 0);
  if (sys6(167, 55, 1, 0, 0, 0, 0)) fail("set ", 0);
  if (sys6(167, 56, 0, 0, 0, 0, 0) != 1) fail("get ", 1);
  if (sys6(64, fd[1], (long)msg, 1, 0, 0, 0) != 1) fail("write ", 0);
  if (sys6(63, fd[0], (long)TAG(&got, 0x51), 1, 0, 0, 0) != 1 || got != 'x') fail("read ", 0);
  // Bit 55 set is no user address, whatever is above it.
  if (sys6(64, fd[1], (long)((u64)msg | 1UL << 55), 1, 0, 0, 0) != -14) fail("kernel half ", 0);
  // A futex word is the same one under every tag: a wait with another value returns at once.
  static u32 word = 1;
  if (sys6(98, (long)TAG(&word, 9), 0x80, 2, 0, 0, 0) != -11) fail("futex ", 0);
  say("tbidata ok ", n + 8);
  sys6(93, 0, 0, 0, 0, 0, 0);
}
