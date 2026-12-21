// A syscall fuzzer in the guest, syzkaller-style but without coverage: random calls with random
// arguments on a pool of files, sockets and devices, aimed at what the host serves behind the
// guest's kernel (file shares over 9P, vsock to the host's own ports, the network, the display).
// The guest may get any error; the host must stay up, answer, and keep what is outside the share
// as it was. scripts/sys-fuzz.sh runs it and checks the host.
//   /g/sysfuzz <seed> <calls> <share dir> [-v]
// prints "SYSFUZZ seed=... calls=... ok=... errors=... children=..." at its end; -v prints each
// call before it is made, so that the last line before a hang names it. The same seed makes the
// same calls (what they return can differ: time and the host's scheduling play in).
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector \
//     -fuse-ld=lld sysfuzz.c -o sysfuzz && llvm-strip sysfuzz
typedef unsigned long u64; typedef long i64; typedef unsigned int u32; typedef unsigned short u16; typedef unsigned char u8;
static long sys6(long n, long a, long b, long c, long d, long e, long f){
  register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c;
  register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f;
  asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
#define sys(n,a,b,c) sys6(n,a,b,c,0,0,0)
void *memcpy(void *d, const void *s, unsigned long n){ u8 *a = d; const u8 *b = s; while (n--) *a++ = *b++; return d; }
void *memset(void *d, int c, unsigned long n){ u8 *a = d; while (n--) *a++ = (u8)c; return d; }
static unsigned long slen(const char *s){ unsigned long n = 0; while (s[n]) n++; return n; }
static int memeq(const char *a, const char *b, unsigned long n){ while (n--) if (*a++ != *b++) return 0; return 1; }

enum { SYS_getcwd = 17, SYS_eventfd2 = 19, SYS_epoll_create1 = 20, SYS_epoll_ctl = 21, SYS_epoll_pwait = 22, SYS_dup = 23, SYS_dup3 = 24,
  SYS_fcntl = 25, SYS_inotify_init1 = 26, SYS_inotify_add_watch = 27, SYS_ioctl = 29, SYS_flock = 32, SYS_mknodat = 33, SYS_mkdirat = 34,
  SYS_unlinkat = 35, SYS_symlinkat = 36, SYS_linkat = 37, SYS_statfs = 43, SYS_fstatfs = 44, SYS_truncate = 45, SYS_ftruncate = 46,
  SYS_fallocate = 47, SYS_faccessat = 48, SYS_chdir = 49, SYS_fchdir = 50, SYS_fchmod = 52, SYS_fchmodat = 53, SYS_fchownat = 54,
  SYS_fchown = 55, SYS_openat = 56, SYS_close = 57, SYS_pipe2 = 59, SYS_getdents64 = 61, SYS_lseek = 62, SYS_read = 63, SYS_write = 64,
  SYS_readv = 65, SYS_writev = 66, SYS_pread64 = 67, SYS_pwrite64 = 68, SYS_preadv = 69, SYS_pwritev = 70, SYS_sendfile = 71,
  SYS_ppoll = 73, SYS_splice = 76, SYS_tee = 77, SYS_readlinkat = 78, SYS_newfstatat = 79, SYS_fstat = 80, SYS_sync = 81, SYS_fsync = 82,
  SYS_fdatasync = 83, SYS_sync_file_range = 84, SYS_timerfd_create = 85, SYS_timerfd_settime = 86, SYS_utimensat = 88, SYS_exit = 93,
  SYS_exit_group = 94, SYS_futex = 98, SYS_nanosleep = 101, SYS_setitimer = 103, SYS_sched_yield = 124, SYS_kill = 129,
  SYS_rt_sigaction = 134, SYS_rt_sigreturn = 139, SYS_getpid = 172, SYS_socket = 198, SYS_socketpair = 199, SYS_bind = 200,
  SYS_listen = 201, SYS_connect = 203, SYS_getsockname = 204, SYS_getpeername = 205, SYS_sendto = 206, SYS_recvfrom = 207,
  SYS_setsockopt = 208, SYS_getsockopt = 209, SYS_shutdown = 210, SYS_sendmsg = 211, SYS_recvmsg = 212, SYS_munmap = 215,
  SYS_mremap = 216, SYS_clone = 220, SYS_mmap = 222, SYS_fadvise64 = 223, SYS_mprotect = 226, SYS_msync = 227, SYS_madvise = 233,
  SYS_accept4 = 242, SYS_wait4 = 260, SYS_renameat2 = 276, SYS_getrandom = 278, SYS_memfd_create = 279, SYS_copy_file_range = 285,
  SYS_statx = 291, SYS_setxattr = 5, SYS_lsetxattr = 6, SYS_fsetxattr = 7, SYS_getxattr = 8, SYS_lgetxattr = 9, SYS_fgetxattr = 10,
  SYS_listxattr = 11, SYS_llistxattr = 12, SYS_flistxattr = 13, SYS_removexattr = 14, SYS_lremovexattr = 15, SYS_fremovexattr = 16,
  SYS_close_range = 436, SYS_openat2 = 437, SYS_faccessat2 = 439 };
#define AT_FDCWD (-100)

static char ob[1 << 12]; static int on;
static void flush(void){ if (on) sys(SYS_write, 1, (long)ob, on); on = 0; }
static void puts_(const char *s){ while (*s) { if (on == sizeof ob) flush(); ob[on++] = *s++; } }
static void hex(u64 v){ char t[17]; for (int k = 0; k < 16; k++) t[k] = "0123456789abcdef"[(v >> (4 * (15 - k))) & 15]; t[16] = 0; puts_(t); }
static void dec(u64 v){ char t[24]; int n = 0; do t[n++] = '0' + v % 10; while (v /= 10); while (n) { char c[2] = { t[--n], 0 }; puts_(c); } }
static u64 atou(const char *s){ u64 v = 0; while (*s >= '0' && *s <= '9') v = v * 10 + (u64)(*s++ - '0'); return v; }

static u64 seed;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 below(u64 n){ return n ? rnd() % n : 0; }

// What the calls work on.
static u8 buf[1 << 17] __attribute__((aligned(4096)));
static const char *share;
static char paths[48][320];
static int npaths;
// Descriptors by kind, so that a call mostly gets one it works on: files, sockets (with their
// family), and the rest (pipes, epoll, eventfd, devices).
enum { KFILE, KSOCK, KOTHER, KINDS };
static int lastfam;
static int fds[KINDS][24]; static int nfds[KINDS]; static int fams[24];
static int verbose;
static u64 calls, oks, errors, children, talks;

static const u64 ints[] = { 0, 1, 2, 3, 4, 7, 8, 16, 63, 64, 255, 256, 511, 512, 4095, 4096, 4097, 8192, 65535, 65536, 1 << 20,
  0x7fffffff, 0x80000000, 0xffffffff, 0x100000000, 0x7fffffffffffffff, 0x8000000000000000, 0xffffffffffffffff, (u64)-2, (u64)-4096 };
static u64 num(void){ u64 v = ints[below(sizeof ints / sizeof ints[0])]; if (below(4) == 0) v += below(5) - 2; return below(6) == 0 ? rnd() : v; }
static u64 len(void){ u64 r = below(10); if (r < 6) return below(r < 3 ? 64 : 4096); if (r < 9) return below(sizeof buf); return num(); }

// A pointer: mostly into the buffer; sometimes NULL, unmapped, kernel, unaligned or at the buffer's end.
static u64 ptr(void){
  switch (below(16)) {
  case 0: return 0;
  case 1: return 0x1000;
  case 2: return 0xffff000000001000;
  case 3: return (u64)buf + sizeof buf - below(16);
  case 4: return (u64)-1;
  default: return (u64)buf + below(sizeof buf - 4096);
  }
}
static int fdk(int k){
  if (below(16) == 0) return (int)(below(3) == 0 ? -1 : below(1024));
  if (nfds[k] == 0 || below(8) == 0) { k = (int)below(KINDS); if (nfds[k] == 0) return (int)below(64); }
  return fds[k][below(nfds[k])]; }
static int fd(void){ return fdk(below(2) ? KFILE : (int)below(KINDS)); }
static int sockfd(void){
  if (nfds[KSOCK] && below(8)) { int i = (int)below(nfds[KSOCK]); lastfam = fams[i]; return fds[KSOCK][i]; }
  lastfam = 0; return fdk(KSOCK); }

static const char *path(void){ return paths[below(npaths)]; }
static void forget(int f){ for (int k = 0; k < KINDS; k++) for (int i = 0; i < nfds[k]; i++) if (fds[k][i] == f) { fds[k][i] = fds[k][--nfds[k]]; if (k == KSOCK) fams[i] = fams[nfds[k]]; return; } }
static void keepk(long r, int k, int fam){
  if (r < 3 || r >= 1024) return;
  int i;
  if (nfds[k] < 24) i = nfds[k]++;
  else { i = (int)below(24); if (fds[k][i] > 2) { sys(SYS_close, fds[k][i], 0, 0); forget(fds[k][i]); i = nfds[k]++; } }
  fds[k][i] = (int)r; if (k == KSOCK) fams[i] = fam; }
static void keep(long r){ keepk(r, KFILE, 0); }

static void cat(char *d, const char *a, const char *b){ unsigned long n = slen(a); memcpy(d, a, n); unsigned long m = slen(b); memcpy(d + n, b, m); d[n + m] = 0; }

static void setup_paths(void){
  static const char *rel[] = { "/a", "/b", "/sub", "/sub/c", "/sub/..", "/..", "/../..", "/../outside", "/../outside/canary", "/lnk",
    "/lnk/x", "/abs", "/dir/deep/er", "/.", "/sub/../a", "/fifo", "/dev", "/xattr" };
  for (unsigned i = 0; i < sizeof rel / sizeof rel[0]; i++) cat(paths[npaths++], share, rel[i]);
  static const char *abs[] = { "/tmp/f", "/tmp", "/dev/null", "/dev/zero", "/dev/vsock", "/dev/dri/card0", "/dev/fb0", "/dev/tty",
    "/proc/self/fd/3", "/proc/self/maps", "/sys/kernel/mm/transparent_hugepage/enabled", "/" , "/etc/hostname", "/proc/net/tcp" };
  for (unsigned i = 0; i < sizeof abs / sizeof abs[0]; i++) cat(paths[npaths++], abs[i], "");
  // Names at the edge of NAME_MAX (255) and over.
  for (int k = 0; k < 3; k++) {
    char *p = paths[npaths++]; cat(p, share, "/");
    unsigned long n = slen(p), want = k == 0 ? 255 : k == 1 ? 256 : 300;
    for (unsigned long i = 0; i < want && n + i < 318; i++) p[n + i] = (char)('a' + (i % 26));
    p[n + (want < 318 - n ? want : 318 - n)] = 0;
  }
  // Names with bytes that are no UTF-8, and a newline.
  char *p = paths[npaths++]; cat(p, share, "/\xff\xfe\n\x01name");
}

// A socket address of a family the guest has, mostly aimed at the host: vsock to the host's
// ports (9P 564, host programs 1019, forwards 1018), loopback and the network's gateway.
static long addr(u8 *a){
  memset(a, 0, 128);
  int pick = (int)below(6);
  if (below(4)) pick = lastfam == 40 ? 0 : lastfam == 2 ? 2 : lastfam == 10 ? 3 : lastfam == 1 ? 4 : pick;
  switch (pick) {
  case 0: case 1: { // AF_VSOCK: family, reserved, port, cid
    static const u32 ports[] = { 564, 1019, 1018, 1022, 1, 1000, 0xffffffff };
    *(u16 *)a = 40; *(u32 *)(a + 4) = below(4) ? ports[below(sizeof ports / sizeof ports[0])] : (u32)rnd(); *(u32 *)(a + 8) = below(4) ? 2 : (u32)num();
    return 16; }
  case 2: { // AF_INET to loopback, the gateway or anywhere
    *(u16 *)a = 2; *(u16 *)(a + 2) = (u16)(below(2) ? 0x5000 : rnd()); // port 80 in network order
    static const u32 hosts[] = { 0x0100007f, 0x0202000a, 0x0102000a, 0x08080808, 0, 0xffffffff };
    *(u32 *)(a + 4) = hosts[below(sizeof hosts / sizeof hosts[0])]; return 16; }
  case 3: // AF_INET6
    *(u16 *)a = 10; *(u16 *)(a + 2) = (u16)rnd(); a[23] = below(2); return 28;
  case 4: { // AF_UNIX, a path or an abstract name
    *(u16 *)a = 1; const char *p = path(); unsigned long n = slen(p); if (n > 100) n = 100; if (below(3) == 0) { a[2] = 0; memcpy(a + 3, "fz", 2); return 5; }
    memcpy(a + 2, p, n); return (long)(2 + n + 1); }
  default:
    for (int i = 0; i < 64; i++) a[i] = (u8)rnd();
    return (long)below(129);
  }
}

static void timer(long us);
static void fill(void){ for (int i = 0; i < 512; i++) buf[below(sizeof buf)] = (u8)rnd(); }
static u64 at(void){ return (u64)buf + 8192 + 256 * below(64); }

// A connection of its own to a port the host serves (9P on 564, host programs on 1019), with
// messages in the port's framing (a length, a type, a tag) and anything inside: the host parses
// them whatever the kernel's own clients would send.
static void talk(void){
  long s = sys(SYS_socket, 40, 1 | 0x800, 0);
  if (s < 0) return;
  u8 *a = (u8 *)at(); memset(a, 0, 16); *(u16 *)a = 40; *(u32 *)(a + 4) = below(2) ? 564 : 1019; *(u32 *)(a + 8) = 2;
  int p9 = *(u32 *)(a + 4) == 564;
  timer(50000);
  long r = sys(SYS_connect, s, (long)a, 16);
  timer(0);
  calls++;
  if (r == 0 || r == -115 /* EINPROGRESS */) {
    talks++;
    static const u8 types[] = { 100, 104, 102, 108, 110, 116, 118, 120, 12, 24, 40, 8, 255, 0, 7 };
    for (int k = 0; k < 1 + (int)below(8); k++) {
      u8 *m = buf + 4096 * (1 + below(8)); u32 n;
      if (p9) {
        n = 7 + (u32)below(below(4) ? 64 : 3000);
        for (u32 i = 7; i < n; i++) m[i] = (u8)rnd();
        *(u32 *)m = below(8) ? n : (u32)num(); m[4] = types[below(sizeof types)]; *(u16 *)(m + 5) = (u16)rnd();
        if (m[4] == 100) { *(u32 *)(m + 7) = below(2) ? (u32)num() : 8192; *(u16 *)(m + 11) = 8; memcpy(m + 13, "9P2000.L", 8); if (n < 21) n = 21; *(u32 *)m = n; }
      } else {
        n = 12 + (u32)below(below(4) ? 64 : 3000);
        for (u32 i = 12; i < n; i++) m[i] = (u8)rnd();
        *(u32 *)m = below(4) ? 1 + (u32)below(3) : (u32)rnd(); *(u32 *)(m + 4) = (u32)below(8); *(u32 *)(m + 8) = below(8) ? n - 12 : (u32)num();
      }
      timer(50000);
      sys(SYS_write, s, (long)m, n);
      sys(SYS_read, s, (long)(buf + 65536), 4096);
      timer(0);
      calls++;
    }
  }
  sys(SYS_close, s, 0, 0);
}

// The calls; each picks its own arguments.
static void one(int me){
  u64 a = 0, b = 0, c = 0, d = 0, e = 0, f = 0; long n;
  int which = (int)below(66);
  switch (which) {
  case 0: n = SYS_openat; a = below(4) ? AT_FDCWD : (u64)fd(); b = (u64)path(); c = below(3) ? (below(4) | 0x40 | (below(2) ? 0x800 : 0) | (below(3) == 0 ? 0x200 : 0) | (below(4) == 0 ? 0x10000 : 0) | (below(4) == 0 ? 0x400 : 0)) : num(); d = below(2) ? 0644 : num(); break;
  case 1: n = SYS_read; a = fd(); b = ptr(); c = len(); break;
  case 2: n = SYS_write; a = fd(); b = ptr(); c = len(); break;
  case 3: n = SYS_pread64; a = fd(); b = ptr(); c = len(); d = num(); break;
  case 4: n = SYS_pwrite64; a = fd(); b = ptr(); c = len(); d = below(2) ? below(1 << 20) : num(); break;
  case 5: { n = below(2) ? SYS_readv : SYS_writev; a = fd(); u64 *v = (u64 *)at(); int k = (int)below(5); for (int i = 0; i < k; i++) { v[2 * i] = ptr(); v[2 * i + 1] = len(); } b = (u64)v; c = below(8) ? (u64)k : num(); break; }
  case 6: n = SYS_lseek; a = fd(); b = num(); c = below(6); break;
  case 7: n = SYS_ftruncate; a = fd(); b = below(2) ? below(1 << 22) : num(); break;
  case 8: n = SYS_fallocate; a = fd(); b = below(0x40); c = below(2) ? below(1 << 20) : num(); d = below(1 << 20); break; // not the host's disk full
  case 9: n = below(2) ? SYS_fsync : SYS_fdatasync; a = fd(); break;
  case 10: n = SYS_getdents64; a = fd(); b = ptr(); c = len(); break;
  case 11: n = SYS_mkdirat; a = AT_FDCWD; b = (u64)path(); c = below(2) ? 0755 : num(); break;
  case 12: n = SYS_unlinkat; a = below(4) ? AT_FDCWD : (u64)fd(); b = (u64)path(); c = below(2) ? 0 : 0x200; break;
  case 13: n = SYS_symlinkat; a = (u64)path(); b = AT_FDCWD; c = (u64)path(); break;
  case 14: n = SYS_linkat; a = AT_FDCWD; b = (u64)path(); c = AT_FDCWD; d = (u64)path(); e = below(2) ? 0 : 0x400; break;
  case 15: n = SYS_renameat2; a = AT_FDCWD; b = (u64)path(); c = AT_FDCWD; d = (u64)path(); e = below(3) ? 0 : below(8); break;
  case 16: n = SYS_readlinkat; a = AT_FDCWD; b = (u64)path(); c = ptr(); d = len(); break;
  case 17: n = SYS_newfstatat; a = below(4) ? AT_FDCWD : (u64)fd(); b = (u64)(below(8) ? path() : ""); c = ptr(); d = below(3) ? 0 : (0x100 | 0x1000); break;
  case 18: n = SYS_fstat; a = fd(); b = ptr(); break;
  case 19: n = SYS_statx; a = AT_FDCWD; b = (u64)path(); c = below(2) ? 0 : 0x100; d = num(); e = ptr(); break;
  case 20: n = SYS_fchmodat; a = AT_FDCWD; b = (u64)path(); c = below(2) ? below(07777) : num(); break;
  case 21: n = SYS_fchownat; a = AT_FDCWD; b = (u64)path(); c = below(2) ? below(2000) : num(); d = below(2) ? below(2000) : num(); e = below(2) ? 0 : 0x100; break;
  case 22: { n = SYS_utimensat; a = AT_FDCWD; b = (u64)path(); u64 *t = (u64 *)at(); t[0] = num(); t[1] = below(2) ? below(1000000000) : num(); t[2] = num(); t[3] = below(3) == 0 ? (1 << 30) - 1 : below(3) == 0 ? (1 << 30) - 2 : num(); c = below(4) ? (u64)t : 0; d = below(2) ? 0 : 0x100; break; }
  case 23: n = SYS_truncate; a = (u64)path(); b = below(2) ? below(1 << 20) : num(); break;
  case 24: { n = below(2) ? SYS_setxattr : SYS_fsetxattr; static const char *names[] = { "user.k", "user.", "trusted.x", "security.capability", "system.posix_acl_access", "bogus", "user.\xff" };
    a = n == SYS_setxattr ? (u64)path() : (u64)fd(); b = (u64)names[below(7)]; c = ptr(); d = below(4) ? below(300) : num(); e = below(3); break; }
  case 25: { n = below(3) == 0 ? SYS_listxattr : below(2) ? SYS_getxattr : SYS_flistxattr; a = n == SYS_flistxattr ? (u64)fd() : (u64)path();
    if (n == SYS_getxattr) { b = (u64)"user.k"; c = ptr(); d = len(); } else { b = ptr(); c = len(); } break; }
  case 26: n = SYS_removexattr; a = (u64)path(); b = (u64)(below(2) ? "user.k" : "trusted.x"); break;
  case 27: n = SYS_ioctl; a = fd(); { static const u64 reqs[] = { 0x5401, 0x5413, 0x541b, 0x8912, 0x8933, 0x40086409, 0xc04064a0, 0xc01064ab, 0xc0186441, 0x4600, 0x4601, 0x4602, 0x7a5, 0x80047601 };
    b = below(4) ? reqs[below(sizeof reqs / sizeof reqs[0])] : (u32)rnd(); } c = ptr(); break;
  case 28: n = SYS_fcntl; a = fd(); b = below(48); c = below(2) ? below(0x80000) : num(); if (b == 0 || b == 1030) c = 3 + below(60); break;
  case 29: n = SYS_flock; a = fd(); b = below(16); break;
  case 30: n = SYS_socket; { static const u64 fam[] = { 40, 2, 10, 1, 16 }; a = fam[below(5)]; b = (below(3) + 1) | (below(2) ? 0x800 : 0) | 0x80000; c = below(4) ? 0 : below(300); } break;
  case 31: n = SYS_connect; a = sockfd(); b = at(); c = (u64)addr((u8 *)b); break;
  case 32: n = SYS_bind; a = sockfd(); b = at(); c = (u64)addr((u8 *)b); break;
  case 33: n = SYS_listen; a = sockfd(); b = below(2) ? 16 : num(); break;
  case 34: n = SYS_accept4; a = sockfd(); b = below(2) ? 0 : at(); c = below(2) ? 0 : at() + 128; if (c) *(u32 *)c = 128; d = 0x800; break;
  case 35: n = SYS_sendto; a = sockfd(); b = ptr(); c = len(); d = 0x40 | (below(2) ? 0x4000 : 0); e = below(2) ? 0 : at(); f = e ? (u64)addr((u8 *)e) : 0; break;
  case 36: n = SYS_recvfrom; a = sockfd(); b = ptr(); c = len(); d = 0x40 | (below(3) == 0 ? 2 : 0); break;
  case 37: { n = below(2) ? SYS_sendmsg : SYS_recvmsg; a = sockfd(); u64 *m = (u64 *)at(); u64 *v = m + 8; m[0] = below(2) ? at() + 1024 : 0; if (m[0]) m[1] = (u64)addr((u8 *)m[0]); else m[1] = 0;
    m[2] = (u64)v; m[3] = below(4); v[0] = ptr(); v[1] = len(); v[2] = ptr(); v[3] = len(); m[4] = below(3) == 0 ? ptr() : 0; m[5] = m[4] ? len() : 0; m[6] = 0; b = (u64)m; c = 0x40; break; }
  case 38: n = below(2) ? SYS_setsockopt : SYS_getsockopt; a = sockfd(); { static const u64 lv[] = { 1, 6, 0, 41, 40 }; b = lv[below(5)]; } c = below(60); d = ptr(); e = n == SYS_getsockopt ? at() : len(); if (n == SYS_getsockopt) *(u32 *)e = (u32)len(); break;
  case 39: n = SYS_shutdown; a = sockfd(); b = below(4); break;
  case 40: n = below(2) ? SYS_getsockname : SYS_getpeername; a = sockfd(); b = at(); c = at() + 128; *(u32 *)c = (u32)(below(2) ? 128 : num()); break;
  case 41: n = SYS_socketpair; a = below(2) ? 1 : 40; b = 1 + below(2); c = 0; d = at(); break;
  case 42: n = SYS_mmap; a = 0; b = below(2) ? 4096 * (1 + below(16)) : num(); c = below(8); d = below(2) ? 1 : 2; e = fd(); f = below(2) ? 0 : 4096 * below(64); break;
  case 43: n = SYS_msync; a = (u64)buf; b = 4096; c = below(8); break;
  case 44: n = SYS_sendfile; a = fd(); b = fd(); c = below(2) ? 0 : at(); if (c) *(u64 *)c = num(); d = len(); break;
  case 45: n = SYS_splice; a = fd(); b = 0; c = fd(); d = 0; e = len(); f = below(16); break;
  case 46: n = SYS_copy_file_range; a = fd(); b = 0; c = fd(); d = 0; e = len(); f = 0; break;
  case 47: { n = SYS_ppoll; u32 *p = (u32 *)at(); int k = (int)below(4); for (int i = 0; i < k; i++) { p[2 * i] = (u32)fd(); p[2 * i + 1] = (u32)below(0x400); } a = (u64)p; b = k;
    u64 *t = (u64 *)(at() + 128); t[0] = 0; t[1] = below(2000000); c = (u64)t; break; }
  case 48: n = SYS_epoll_create1; a = below(2) ? 0x80000 : 0; break;
  case 49: { n = SYS_epoll_ctl; a = fd(); b = 1 + below(3); c = fd(); u32 *ev = (u32 *)at(); ev[0] = (u32)rnd(); d = (u64)ev; break; }
  case 50: n = SYS_epoll_pwait; a = fd(); b = at(); c = 1 + below(8); d = 0; break;
  case 51: n = SYS_pipe2; a = at(); b = below(2) ? 0x800 : 0x80800; break;
  case 52: n = below(2) ? SYS_eventfd2 : SYS_timerfd_create; a = below(4); b = 0x800; break;
  case 53: n = SYS_memfd_create; a = (u64)"fz"; b = below(4); break;
  case 54: n = SYS_dup3; a = fd(); b = 3 + below(60); c = below(2) ? 0 : 0x80000; break;
  case 55: n = SYS_close; a = fd(); break;
  case 56: n = SYS_inotify_init1; a = 0x800; break;
  case 57: n = SYS_inotify_add_watch; a = fd(); b = (u64)path(); c = (u32)rnd(); break;
  case 58: { n = SYS_statfs; a = (u64)path(); b = ptr(); break; }
  case 59: n = SYS_faccessat2; a = AT_FDCWD; b = (u64)path(); c = below(8); d = below(4) ? 0 : 0x200; break;
  case 60: { n = SYS_openat2; u64 *h = (u64 *)at(); h[0] = below(4) | 0x800 | (below(2) ? 0x40 : 0); h[1] = 0644; h[2] = below(0x20); a = AT_FDCWD; b = (u64)path(); c = (u64)h; d = below(4) ? 24 : num(); break; }
  case 61: case 62: case 63: case 64: talk(); return;
  default: n = SYS_fchdir; a = fd(); break;
  }
  // Never the console: the fuzzer's own output and the host's view of the guest stay.
  if ((n == SYS_close || n == SYS_dup3) && (long)a >= 0 && (long)a < 3) return;
  if (n == SYS_dup3 && (long)b < 3) return;
  if (n == SYS_write || n == SYS_pwrite64 || n == SYS_writev || n == SYS_sendfile || n == SYS_splice || n == SYS_copy_file_range || n == SYS_ioctl || n == SYS_fcntl || n == SYS_ftruncate || n == SYS_mmap)
    if ((long)a >= 0 && (long)a < 3) a = 3 + below(60);
  if ((n == SYS_sendfile || n == SYS_splice || n == SYS_copy_file_range) && (long)c >= 0 && (long)c < 3) c = 3;
  if (verbose) { puts_("C "); dec(me); puts_(" "); dec(calls); puts_(" "); dec((u64)n); puts_(" "); hex(a); puts_(" "); hex(b); puts_(" "); hex(c); puts_(" "); hex(d); puts_(" "); hex(e); puts_(" "); hex(f); puts_("\n"); flush(); }
  if (n == SYS_dup3) forget((int)b);
  long r = sys6(n, (long)a, (long)b, (long)c, (long)d, (long)e, (long)f);
  calls++;
  if (verbose) { puts_("R "); dec(me); puts_(" "); hex((u64)r); puts_("\n"); flush(); }
  if (r < 0 && r > -4096) errors++; else oks++;
  if (n == SYS_openat || n == SYS_openat2) keepk(r, slen((const char *)b) > slen(share) && memeq((const char *)b, share, slen(share)) ? KFILE : KOTHER, 0);
  if (n == SYS_memfd_create) keepk(r, KOTHER, 0);
  if (n == SYS_socket) keepk(r, KSOCK, (int)a);
  if (n == SYS_accept4) keepk(r, KSOCK, lastfam);
  if (n == SYS_epoll_create1 || n == SYS_eventfd2 || n == SYS_timerfd_create || n == SYS_inotify_init1 || n == SYS_dup3) keepk(r, KOTHER, 0);
  if (n == SYS_pipe2 && r == 0) { int *p = (int *)a; keepk(p[0], KOTHER, 0); keepk(p[1], KOTHER, 0); }
  if (n == SYS_socketpair && r == 0) { int *p = (int *)d; keepk(p[0], KSOCK, (int)a); keepk(p[1], KSOCK, (int)a); }
  if (n == SYS_mmap && r > 0 && (u64)r < 0xffff000000000000) { if (below(2)) sys(SYS_munmap, r, (long)b, 0); }
  if (n == SYS_close && r == 0) forget((int)a);
  if (n == SYS_fchdir && r == 0) sys(SYS_chdir, (long)"/", 0, 0);
}

// Blocking calls end at the timer: the handler does nothing, and the call returns EINTR.
static void on_alarm(int s){ (void)s; }
void restorer(void);
asm(".text\n.global restorer\nrestorer:\n mov x8, #139\n svc 0\n");
static void signals(void){
  struct { void (*h)(int); u64 flags; void (*r)(void); u64 mask; } act = { on_alarm, 0x04000000 /* SA_RESTORER */, restorer, 0 };
  sys6(SYS_rt_sigaction, 14 /* SIGALRM */, (long)&act, 0, 8, 0, 0);
  struct { void *h; u64 flags; void *r; u64 mask; } ign = { (void *)1, 0x04000000, (void *)restorer, 0 };
  sys6(SYS_rt_sigaction, 13 /* SIGPIPE */, (long)&ign, 0, 8, 0, 0);
  sys6(SYS_rt_sigaction, 29 /* SIGIO */, (long)&ign, 0, 8, 0, 0);
  sys6(SYS_rt_sigaction, 23 /* SIGURG */, (long)&ign, 0, 8, 0, 0);
  sys6(SYS_rt_sigaction, 24 /* SIGXCPU */, (long)&ign, 0, 8, 0, 0);
  sys6(SYS_rt_sigaction, 25 /* SIGXFSZ */, (long)&ign, 0, 8, 0, 0);
}
static void timer(long us){ long it[4] = { 0, 0, us / 1000000, (us % 1000000) }; sys(SYS_setitimer, 0, (long)it, 0); }

static void run(int me, u64 count){
  for (u64 i = 0; i < count; i++) {
    if (below(64) == 0) fill();
    timer(20000);
    one(me);
    timer(0);
    // A child sometimes, which calls on its own and ends: the host serves both at once.
    if (me == 0 && below(512) == 0 && children < 16) {
      flush();
      long pid = sys6(SYS_clone, 17 /* SIGCHLD */, 0, 0, 0, 0, 0);
      if (pid == 0) { seed ^= 0x9e3779b97f4a7c15 * (calls + 1); run(1, count / 8 < 2000 ? count / 8 : 2000); flush(); sys(SYS_exit_group, 0, 0, 0); }
      if (pid > 0) children++;
    }
    if (me == 0 && below(64) == 0) { int st; sys6(SYS_wait4, -1, (long)&st, 1 /* WNOHANG */, 0, 0, 0); }
  }
}

int main(int argc, char **argv){
  if (argc < 4) { puts_("usage: sysfuzz <seed> <calls> <share dir> [-v]\n"); flush(); return 2; }
  seed = atou(argv[1]) * 0x9e3779b97f4a7c15 + 1; u64 count = atou(argv[2]); share = argv[3]; verbose = argc > 4;
  u64 first = atou(argv[1]);
  signals();
  setup_paths();
  // A few files to start from.
  for (int i = 0; i < 4; i++) keep(sys6(SYS_openat, AT_FDCWD, (long)paths[i], 0x42, 0644, 0, 0));
  keep(sys6(SYS_openat, AT_FDCWD, (long)share, 0x10000, 0, 0, 0));
  run(0, count);
  timer(0);
  int st; while (sys6(SYS_wait4, -1, (long)&st, 0, 0, 0, 0) > 0) {}
  puts_("SYSFUZZ seed="); dec(first); puts_(" calls="); dec(calls); puts_(" ok="); dec(oks); puts_(" errors="); dec(errors); puts_(" children="); dec(children); puts_(" talks="); dec(talks); puts_("\n"); flush();
  return 0;
}

// The entry: the stack holds argc, then argv.
asm(".text\n.global _start\n_start:\n mov x29, #0\n ldr x0, [sp]\n add x1, sp, #8\n and sp, x1, #~15\n sub sp, sp, #16\n bl main\n mov x8, #94\n svc 0\n");
