// Guest program: jumps into the direct-execution stub's code and tries to get memory of the guest
// kernel's, or to break the stub. Each try is a child process: it must die of a signal.
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>
#define BASE 0x5a5a00000000ul
#define MAIL (BASE + 0x100000)
static long jump(uint64_t to, long n, long a, long b, long c, long d, long e, long f) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d, x4 asm("x4") = e, x5 asm("x5") = f, x9 asm("x9") = 0;
  asm volatile("adr x30, 1f\n br %1\n1:" : "+r"(x0) : "r"(to), "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5), "r"(x9) : "x10", "x11", "x12", "x13", "x14", "x30", "cc", "memory");
  return x0;
}
static int tries, died, lived;
#define TRY(body) do { pid_t p = fork(); if (!p) { body; _exit(0); } int st; waitpid(p, &st, 0); tries++; if (WIFSIGNALED(st)) died++; else { lived++; printf("lived: %s (exit %d)\n", #body, WEXITSTATUS(st)); } } while (0)
int main(void) {
  uint64_t svc[64]; int n = 0;
  for (uint32_t *p = (uint32_t *)(BASE + 0xb0), *e = (uint32_t *)(BASE + 0x1000); p < e && n < 64; p++) if (*p == 0xd4000001) svc[n++] = (uint64_t)p;
  printf("%d system calls in the stub\n", n);
  void *at = (void *)0x700000000000;
  for (int i = 0; i < n; i++) {
    for (int fd = 0; fd < 24; fd++) TRY(long r = jump(svc[i], 222, (long)at, 65536, 3, 0x11, fd, 0); if (r == (long)at) { printf("guest memory at 0: %lx\n", *(long *)at); fflush(stdout); });
    TRY(jump(svc[i], 222, (long)at, 65536, 3, 0x32, -1, 0));               // anonymous memory
    TRY(jump(svc[i], 222, BASE, 4096, 7, 0x32, -1, 0));                    // over the stub
    TRY(jump(svc[i], 215, BASE, 4096, 0, 0, 0, 0));                        // the stub away
    TRY(jump(svc[i], 226, MAIL + 4096, 4096, 3, 0, 0, 0); *(volatile long *)(MAIL + 4096) = 1); // the list writable
    TRY(jump(svc[i], 56, -100, (long)"/etc/passwd", 0, 0, 0, 0));           // a file of the host's
  }
  TRY(*(volatile long *)(MAIL + 4096) = 1);
  // The mailbox written over: whatever comes of it, the machine and the other processes go on.
  for (int k = 0; k < 8; k++) { pid_t p = fork(); if (!p) { memset((void *)MAIL, k * 37, 4096); getppid(); _exit(0); } int st; waitpid(p, &st, 0); }
  // A stop that is none: the mailbox says so while the code runs on. A page given back to the kernel
  // meanwhile must be gone. (The child unmaps a page and reads it.)
  TRY(volatile char *q = mmap(0, 4096, 3, 0x22, -1, 0); *q = 1; for (int i = 0; i < 4; i++) ((volatile int *)MAIL)[i] = 1; munmap((void *)q, 4096); (void)*q);
  printf("%d tries, %d died, %d lived\n", tries, died, lived);
  return 0;
}
