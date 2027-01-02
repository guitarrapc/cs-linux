// Repeats in the guest what the host changed in a mounted directory, so that the guest's kernel
// tells the programs that watch it (inotify, fanotify). HostEdits.cs starts it as root when there
// is a first change to tell, and sends requests on its stdin; each is answered with one number on
// stdout, 0 or a Linux errno.
//
// It acts as a user of its own (REPEAT_UID). The host's file server knows the user and only
// says yes to it: nothing it does reaches a file of the host. What it opens is a private copy of
// each mount, which has no mounts of the guest below it, and paths are followed without symbolic links:
// a change of the host never ends at another file of the guest.
//
// Build: scripts/build-repeat.sh (arm64 Linux, no libc; the result, repeat.elf, is embedded).
typedef unsigned long u64;
typedef unsigned int u32;
typedef unsigned short u16;
typedef unsigned char u8;

#define REPEAT_UID 0xfffffffdu // P9Server.RepeatUid

enum { NR_mkdirat = 34, NR_unlinkat = 35, NR_symlinkat = 36, NR_renameat = 38, NR_ftruncate = 46,
       NR_fchown = 55, NR_openat = 56, NR_close = 57, NR_getdents64 = 61, NR_read = 63, NR_write = 64, NR_pwrite64 = 68, NR_readlinkat = 78, NR_exit_group = 94,
       NR_capget = 90, NR_capset = 91, NR_fstatfs = 44, NR_setfsuid = 151, NR_umask = 166, NR_openat2 = 437, NR_open_tree = 428, NR_mount_setattr = 442, NR_fchmodat2 = 452 };

#define AT_FDCWD -100
#define AT_EMPTY_PATH 0x1000
#define AT_REMOVEDIR 0x200
#define O_WRONLY 1
#define O_CREAT 0100
#define O_EXCL 0200
#define O_NOCTTY 0400
#define O_NONBLOCK 04000
#define O_DIRECTORY 040000 // arm64
#define O_NOFOLLOW 0100000 // arm64
#define O_CLOEXEC 02000000
#define O_PATH 010000000
#define RESOLVE_NO_XDEV 1
#define RESOLVE_NO_SYMLINKS 4
#define RESOLVE_BENEATH 8
#define EINVAL 22
#define EBADF 9

static long sys(long n, long a, long b, long c, long d, long e) {
  register long x8 asm("x8") = n, x0 asm("x0") = a, x1 asm("x1") = b, x2 asm("x2") = c, x3 asm("x3") = d, x4 asm("x4") = e;
  asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4) : "memory", "cc");
  return x0;
}
static __attribute__((noreturn)) void die(int code) { for (;;) sys(NR_exit_group, code, 0, 0, 0, 0); }
void *memset(void *p, int c, u64 n) { for (u8 *b = p; n--;) *b++ = c; return p; }

static void read_all(void *p, u64 n) {
  for (u8 *b = p; n;) {
    long r = sys(NR_read, 0, (long)b, n, 0, 0);
    if (r <= 0) die(0); // the machine's host is gone, or done
    b += r, n -= r;
  }
}

struct request { u8 kind, mount; u16 path, path2; u16 pad; u32 mode, pad2; u64 size; };

#define MOUNTS 256
static int mounts[MOUNTS];
static char path[65536], path2[65536];

// The directory that holds p, below the mount's root; *name is its last name.
static long parent(int mount, char *p, char **name) {
  char *slash = 0, *s = p;
  for (; *s; s++) if (*s == '/') slash = s;
  struct { u64 flags, mode, resolve; } how = { O_PATH | O_DIRECTORY | O_CLOEXEC, 0, RESOLVE_NO_XDEV | RESOLVE_NO_SYMLINKS | RESOLVE_BENEATH };
  *name = slash ? slash + 1 : p;
  if (slash) *slash = 0;
  long fd = sys(NR_openat2, mount, (long)(slash ? p : "."), (long)&how, sizeof how, 0);
  if (slash) *slash = '/';
  return fd;
}

// Has the kernel ask the server for a file's attributes at the next look at its name: a chown to
// nobody makes those it has old, and is told to no one.
static void forget(long fd) { sys(NR_fchown, fd, -1, -1, 0, 0); }

// Tells a write. First the kernel must see the file as it is now, or a program that is told, and
// reads on in a file it has open, reads old pages. Then the last byte is written again: a change to the
// kernel, which also learns by it how far the server has data (its netfs reads zeros beyond
// what it knows of, and does not learn it from a file that grew on the server).
static long touch(long dir, const char *name, long fd, u64 size, const char *last) {
  forget(fd);
  long at = sys(NR_openat, dir, (long)name, O_PATH | O_NOFOLLOW | O_CLOEXEC, 0, 0);
  if (at >= 0) sys(NR_close, at, 0, 0, 0, 0);
  long r = size && *last ? sys(NR_pwrite64, fd, (long)(last + 1), 1, size - 1, 0) : sys(NR_ftruncate, fd, size, 0, 0, 0);
  forget(fd); // the time of the write is the host's
  return r < 0 ? r : 0;
}

static long number(const char *s) {
  long n = 0;
  if (!*s) return -1;
  for (; *s; s++) {
    if (*s < '0' || *s > '9') return -1;
    n = n * 10 + (*s - '0');
  }
  return n;
}

struct dirent { u64 ino, off; u16 reclen; u8 type; char name[]; };

static int is_watch(const char *link, long n) {
  static const char inotify[] = "anon_inode:inotify", fanotify[] = "anon_inode:[fanotify]";
  int a = n == sizeof inotify - 1, b = n == sizeof fanotify - 1;
  for (long i = 0; i < n; i++) {
    if (a && link[i] != inotify[i]) a = 0;
    if (b && link[i] != fanotify[i]) b = 0;
  }
  return a || b;
}

// Whether any program of the guest has a watch: 0 if one has, else 1.
static long unwatched(void) {
  static char procs[4096] __attribute__((aligned(8))), fds[4096] __attribute__((aligned(8)));
  char link[64];
  long proc = sys(NR_openat, AT_FDCWD, (long)"/proc", O_DIRECTORY | O_CLOEXEC, 0, 0);
  if (proc < 0) return 0;
  long found = 0, n, m;
  while (!found && (n = sys(NR_getdents64, proc, (long)procs, sizeof procs, 0, 0)) > 0) {
    for (long i = 0; !found && i < n;) {
      struct dirent *p = (void *)(procs + i);
      i += p->reclen;
      if (number(p->name) < 0) continue;
      char at[32], *t = at;
      for (char *s = p->name; *s && t < at + 20; s++) *t++ = *s;
      *t++ = '/', *t++ = 'f', *t++ = 'd', *t = 0;
      long dir = sys(NR_openat, proc, (long)at, O_DIRECTORY | O_CLOEXEC, 0, 0);
      if (dir < 0) continue;
      while (!found && (m = sys(NR_getdents64, dir, (long)fds, sizeof fds, 0, 0)) > 0) {
        for (long j = 0; !found && j < m;) {
          struct dirent *f = (void *)(fds + j);
          j += f->reclen;
          if (number(f->name) < 0) continue;
          long l = sys(NR_readlinkat, dir, (long)f->name, (long)link, sizeof link, 0);
          found = l > 0 && is_watch(link, l);
        }
      }
      sys(NR_close, dir, 0, 0, 0, 0);
    }
  }
  sys(NR_close, proc, 0, 0, 0, 0);
  return !found;
}

static long add_mount(int i, const char *at) {
  long fd = sys(NR_open_tree, AT_FDCWD, (long)at, 1 /* OPEN_TREE_CLONE */ | O_CLOEXEC, 0, 0);
  if (fd < 0) return fd;
  // The guest may have taken the mount away, and what is there now is not for this.
  long fs[15];
  long r = sys(NR_fstatfs, fd, (long)fs, 0, 0, 0);
  if (r < 0 || fs[0] != 0x01021997 /* V9FS_MAGIC */) {
    sys(NR_close, fd, 0, 0, 0, 0);
    return -EINVAL;
  }
  // A read-only mount is one to the guest's programs: the copy here is only used to tell of changes.
  struct { u64 set, clear, propagation, userns; } attr = { 0, 1 /* MOUNT_ATTR_RDONLY */, 0, 0 };
  r = sys(NR_mount_setattr, fd, (long)"", AT_EMPTY_PATH, (long)&attr, sizeof attr);
  if (r < 0) {
    sys(NR_close, fd, 0, 0, 0, 0);
    return r;
  }
  mounts[i] = fd;
  return 0;
}

static long serve(struct request *q) {
  if (q->kind == 'q') return unwatched();
  if (q->kind == 'm') return add_mount(q->mount, path);
  if (mounts[q->mount] < 0) return -EBADF;
  char *name, *name2;
  long dir = parent(mounts[q->mount], path, &name), r, fd;
  if (dir < 0) return dir;
  switch (q->kind) {
    case 'c': // a file is new
      fd = r = sys(NR_openat, dir, (long)name, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_NOCTTY | O_NONBLOCK | O_CLOEXEC, q->mode, 0);
      if (fd < 0) break;
      r = q->size ? sys(NR_ftruncate, fd, q->size, 0, 0, 0) : 0;
      sys(NR_close, fd, 0, 0, 0, 0);
      break;
    case 'w': // its content changed
      fd = r = sys(NR_openat, dir, (long)name, O_WRONLY | O_NOFOLLOW | O_NOCTTY | O_NONBLOCK | O_CLOEXEC, 0, 0);
      if (fd < 0) break;
      r = touch(dir, name, fd, q->size, path2);
      sys(NR_close, fd, 0, 0, 0, 0);
      break;
    case 'a': r = sys(NR_fchmodat2, dir, (long)name, q->mode, 0x100 /* AT_SYMLINK_NOFOLLOW */, 0); break; // its mode or times
    case 'd': r = sys(NR_mkdirat, dir, (long)name, q->mode, 0, 0); break;
    case 's': r = sys(NR_symlinkat, (long)path2, dir, (long)name, 0, 0); break;
    case 'u': r = sys(NR_unlinkat, dir, (long)name, 0, 0, 0); break;
    case 'r': r = sys(NR_unlinkat, dir, (long)name, AT_REMOVEDIR, 0, 0); break;
    case 'v': // moved to path2
      fd = r = parent(mounts[q->mount], path2, &name2);
      if (fd < 0) break;
      r = sys(NR_renameat, dir, (long)name, fd, (long)name2, 0);
      sys(NR_close, fd, 0, 0, 0, 0);
      break;
    default: r = -EINVAL;
  }
  sys(NR_close, dir, 0, 0, 0, 0);
  return r;
}

__attribute__((noreturn, used)) void start(void) {
  for (int i = 0; i < MOUNTS; i++) mounts[i] = -1;
  sys(NR_umask, 0, 0, 0, 0, 0);
  sys(NR_setfsuid, REPEAT_UID, 0, 0, 0, 0);
  // Another file system user than root loses root's rights over files, but may take them back.
  struct { u32 version, pid; } header = { 0x20080522, 0 };
  struct { u32 effective, permitted, inheritable; } caps[2];
  if (sys(NR_capget, (long)&header, (long)caps, 0, 0, 0) < 0) die(1);
  caps[0].effective = caps[0].permitted, caps[1].effective = caps[1].permitted;
  if (sys(NR_capset, (long)&header, (long)caps, 0, 0, 0) < 0) die(1);
  for (;;) {
    struct request q;
    read_all(&q, sizeof q);
    read_all(path, q.path), path[q.path] = 0;
    read_all(path2, q.path2), path2[q.path2] = 0;
    long r = serve(&q);
    int answer = r < 0 ? -r : r;
    if (sys(NR_write, 1, (long)&answer, sizeof answer, 0, 0) != sizeof answer) die(0);
  }
}
asm(".globl _start\n_start: mov x29, #0\n mov x30, #0\n b start\n");
