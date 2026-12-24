// Jumps to addresses no program has (bits 48 to 63 set in every way that matters to a translator's
// tables, alone or with all the bits below): each is a SIGSEGV or SIGBUS of the program, whose
// handler goes on after the jump. Prints "badpc ok N".
// aarch64-linux-gnu-gcc -O2 -static -nostdlib -ffreestanding -fno-stack-protector -Wl,-z,max-page-size=4096 -s -o badpc badpc.c
typedef unsigned long u64;
static long sys4(long n, long a, long b, long c, long d) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3) : "memory");
  return x0;
}
static volatile u64 faults;
// The interrupted context: the pc becomes the return address (x30) the jump's BLR left.
static void handler(int sig, void *info, char *context) {
  faults++;
  *(u64 *)(context + 440) = *(u64 *)(context + 424);
}
__attribute__((noinline)) static void jump(u64 pc) {
  asm volatile("blr %0" : : "r"(pc) : "x30", "memory");
}
void _start(void) {
  struct { void *handler; u64 flags; void *restorer; u64 mask; } action = {(void *)handler, 4 /* SA_SIGINFO */, 0, 0};
  sys4(134, 11, (long)&action, 0, 8);
  sys4(134, 7, (long)&action, 0, 8);
  u64 want = 0;
  for (int round = 0; round < 20; round++)
    for (u64 k = 0; k < 2048; k++) {
      jump(k << 48);
      jump(~(k << 48));
      jump(~(k << 48) & ~3UL);
      want += 3;
    }
  char line[32] = "badpc ok ";
  int n = 9;
  if (faults != want) line[6] = 'n';
  char digits[20];
  int d = 0;
  for (u64 v = faults; v || !d; v /= 10) digits[d++] = '0' + v % 10;
  while (d) line[n++] = digits[--d];
  line[n++] = '\n';
  sys4(64, 1, (long)line, n, 0);
  sys4(94, 0, 0, 0, 0);
}
