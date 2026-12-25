// Instructions the emulators call undefined: UDF, which every processor refuses, and SQRDMLAH
// (FEAT_RDM, which the guest is not told of), which most processors have. Counts the SIGILLs after
// UDF, after SQRDMLAH at once, and after it again once the program has run a while: "undef 1 2 3"
// on the emulators; "undef 1 1 1" where the processor runs the guest's code and has the instruction
// (CSLINUX_DIRECT=1), also while the program is still on the block JIT there.
// aarch64-linux-gnu-gcc -O2 -static -nostdlib -ffreestanding -fno-stack-protector -Wl,-z,max-page-size=4096 -s -o undef undef.c
typedef unsigned long u64;
static long sys4(long n, long a, long b, long c, long d) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3) : "memory");
  return x0;
}
static volatile u64 ills;
// The interrupted context: the pc goes past the instruction.
static void handler(int sig, void *info, char *context) {
  ills++;
  *(u64 *)(context + 440) += 4;
}
__attribute__((noinline)) static void udf(void) { asm volatile(".inst 0x00000000"); }
__attribute__((noinline)) static void rdm(void) { asm volatile(".inst 0x2e428420" : : : "v0"); } // sqrdmlah v0.4h, v1.4h, v2.4h
void _start(void) {
  struct { void *handler; u64 flags; void *restorer; u64 mask; } action = {(void *)handler, 4 /* SA_SIGINFO */, 0, 0};
  sys4(134, 4, (long)&action, 0, 8);
  char line[16] = "undef ";
  int n = 6;
  udf();
  line[n++] = '0' + ills; line[n++] = ' ';
  rdm();
  line[n++] = '0' + ills; line[n++] = ' ';
  for (volatile u64 i = 0; i < 30000000; i++) ;
  rdm();
  line[n++] = '0' + ills; line[n++] = '\n';
  sys4(64, 1, (long)line, n, 0);
  sys4(94, 0, 0, 0, 0);
}
