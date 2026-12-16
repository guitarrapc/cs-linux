// Branch targets with a tag in the top byte (TBI0, bit 55 clear): BR, BLR and RET go to the
// untagged address (OCaml 5 tags return addresses with bit 60). Prints "tbi ok N".
typedef unsigned long u64;
static long sys3(long n, long a, long b, long c) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
  return x0;
}
__attribute__((noinline)) static u64 callee(u64 v) { return v * 3 + 1; }
void _start(void) {
  u64 n = 0;
  for (int i = 0; i < 2000; i++) {
    u64 r;
    // BR to a tagged label.
    asm volatile("adr x9, 1f\n orr x9, x9, #(1 << 60)\n br x9\n mov %0, #0\n b 2f\n1: mov %0, #1\n2:" : "=r"(r) : : "x9");
    n += r;
    // BLR to a tagged function.
    u64 f = (u64)&callee | (u64)(i & 0x7f) << 56, v;
    asm volatile("mov x0, %1\n blr %2\n mov %0, x0" : "=r"(v) : "r"((u64)i), "r"(f) : "x0", "x1", "x2", "x3", "x4", "x5", "x6", "x7", "x8", "x9", "x10", "x11", "x12", "x13", "x14", "x15", "x16", "x17", "x30", "memory");
    n += v == (u64)i * 3 + 1;
    // RET through a tagged x30.
    asm volatile("adr x30, 3f\n orr x30, x30, #(0x7 << 57)\n ret\n mov %0, #0\n b 4f\n3: mov %0, #1\n4:" : "=r"(r) : : "x30");
    n += r;
  }
  char buf[32] = "tbi ok ";
  int k = 7; char t[24]; int m = 0;
  do t[m++] = '0' + n % 10; while (n /= 10);
  while (m) buf[k++] = t[--m];
  buf[k++] = '\n';
  sys3(64, 1, (long)buf, k);
  sys3(93, 0, 0, 0);
}
