// A differential fuzzer of the block JIT's translators, in the guest: kwemu is the reference.
// Each case is 1-12 random instructions (integer data processing, flags, AdvSIMD/FP of any
// encoding, loads, stores and LSE atomics on a scratch buffer through x28) followed by RET,
// written into an executable page. The case runs 12 times from the same random registers, V
// registers, NZCV, FPCR and buffer: the first runs go through kwemu and the later ones through the
// translation once its block is hot (CSLINUX_BBJIT_DETERMINISTIC=1 translates at the threshold, on
// the guest's thread). Each run must leave the same registers, NZCV, FPSR's flags and buffer as the
// first; an instruction that is undefined or faults ends the case at its RET (SIGILL/SIGSEGV), in
// every run alike. A case that differs is printed with its words and inputs, enough to replay it.
// The seed and the count come from the arguments, so a failure reproduces from its seed:
//   /g/fuzz <seed> <cases> [-v|-r]    (prints FUZZ seed=... cases=... hash=... mismatches=...)
// The hash covers every run's result, so the interpreter and the JIT print the same.
// Built (no libc) with:
//   clang --target=aarch64-linux-gnu -march=armv8.2-a+crypto -O2 -ffreestanding -nostdlib -static \
//     -fno-stack-protector -fuse-ld=lld fuzz.c -o fuzz && llvm-strip fuzz
typedef unsigned long u64; typedef unsigned int u32; typedef unsigned char u8;
static long sys6(long n, long a, long b, long c, long d, long e, long f){
  register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c;
  register long x3 asm("x3")=d; register long x4 asm("x4")=e; register long x5 asm("x5")=f;
  asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2),"r"(x3),"r"(x4),"r"(x5):"memory"); return x0; }
#define sys(n,a,b,c) sys6(n,a,b,c,0,0,0)
void *memcpy(void *d, const void *s, unsigned long n){ u8 *a = d; const u8 *b = s; while (n--) *a++ = *b++; return d; }
void *memset(void *d, int c, unsigned long n){ u8 *a = d; while (n--) *a++ = (u8)c; return d; }
static char ob[1 << 14]; static int on;
static void flush(void){ sys(64, 1, (long)ob, on); on = 0; }
static void puts_(const char *s){ while (*s) { if (on == sizeof ob) flush(); ob[on++] = *s++; } }
static void hex(u64 v, int digits){ char t[17]; for (int k = 0; k < digits; k++) t[k] = "0123456789abcdef"[(v >> (4 * (digits - 1 - k))) & 15]; t[digits] = 0; puts_(t); }
static void dec(u64 v){ char t[24]; int n = 0; do t[n++] = '0' + v % 10; while (v /= 10); while (n) { char c[2] = { t[--n], 0 }; puts_(c); } }
static u64 atou(const char *s){ u64 v = 0; while (*s >= '0' && *s <= '9') v = v * 10 + (u64)(*s++ - '0'); return v; }

static u64 seed;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }

// The state enter() loads and stores: x0-x28, NZCV, FPCR, FPSR, then V0-V31.
struct st { u64 x[29], nzcv, fpcr, fpsr; u64 v[32][2]; };
void enter(struct st *s, void *code);
asm(".text\n.global enter\nenter:\n"
    " stp x29, x30, [sp, #-176]!\n stp x19, x20, [sp, #16]\n stp x21, x22, [sp, #32]\n stp x23, x24, [sp, #48]\n"
    " stp x25, x26, [sp, #64]\n stp x27, x28, [sp, #80]\n str x0, [sp, #96]\n"
    " stp d8, d9, [sp, #112]\n stp d10, d11, [sp, #128]\n stp d12, d13, [sp, #144]\n stp d14, d15, [sp, #160]\n"
    " mov x29, x1\n ldr x2, [x0, #232]\n msr nzcv, x2\n ldr x2, [x0, #240]\n msr fpcr, x2\n msr fpsr, xzr\n"
    " add x2, x0, #256\n"
    " ldp q0, q1, [x2, #0]\n ldp q2, q3, [x2, #32]\n ldp q4, q5, [x2, #64]\n ldp q6, q7, [x2, #96]\n"
    " ldp q8, q9, [x2, #128]\n ldp q10, q11, [x2, #160]\n ldp q12, q13, [x2, #192]\n ldp q14, q15, [x2, #224]\n"
    " ldp q16, q17, [x2, #256]\n ldp q18, q19, [x2, #288]\n ldp q20, q21, [x2, #320]\n ldp q22, q23, [x2, #352]\n"
    " ldp q24, q25, [x2, #384]\n ldp q26, q27, [x2, #416]\n ldp q28, q29, [x2, #448]\n ldp q30, q31, [x2, #480]\n"
    " ldp x2, x3, [x0, #16]\n ldp x4, x5, [x0, #32]\n ldp x6, x7, [x0, #48]\n ldp x8, x9, [x0, #64]\n"
    " ldp x10, x11, [x0, #80]\n ldp x12, x13, [x0, #96]\n ldp x14, x15, [x0, #112]\n ldp x16, x17, [x0, #128]\n"
    " ldp x18, x19, [x0, #144]\n ldp x20, x21, [x0, #160]\n ldp x22, x23, [x0, #176]\n ldp x24, x25, [x0, #192]\n"
    " ldp x26, x27, [x0, #208]\n ldr x28, [x0, #224]\n ldp x0, x1, [x0]\n"
    " blr x29\n"
    " str x0, [sp, #104]\n ldr x29, [sp, #96]\n ldr x0, [sp, #104]\n"
    " stp x0, x1, [x29]\n stp x2, x3, [x29, #16]\n stp x4, x5, [x29, #32]\n stp x6, x7, [x29, #48]\n"
    " stp x8, x9, [x29, #64]\n stp x10, x11, [x29, #80]\n stp x12, x13, [x29, #96]\n stp x14, x15, [x29, #112]\n"
    " stp x16, x17, [x29, #128]\n stp x18, x19, [x29, #144]\n stp x20, x21, [x29, #160]\n stp x22, x23, [x29, #176]\n"
    " stp x24, x25, [x29, #192]\n stp x26, x27, [x29, #208]\n str x28, [x29, #224]\n"
    " mrs x0, nzcv\n str x0, [x29, #232]\n mrs x0, fpsr\n str x0, [x29, #248]\n add x0, x29, #256\n"
    " stp q0, q1, [x0, #0]\n stp q2, q3, [x0, #32]\n stp q4, q5, [x0, #64]\n stp q6, q7, [x0, #96]\n"
    " stp q8, q9, [x0, #128]\n stp q10, q11, [x0, #160]\n stp q12, q13, [x0, #192]\n stp q14, q15, [x0, #224]\n"
    " stp q16, q17, [x0, #256]\n stp q18, q19, [x0, #288]\n stp q20, q21, [x0, #320]\n stp q22, q23, [x0, #352]\n"
    " stp q24, q25, [x0, #384]\n stp q26, q27, [x0, #416]\n stp q28, q29, [x0, #448]\n stp q30, q31, [x0, #480]\n"
    " msr fpcr, xzr\n"
    " ldp d8, d9, [sp, #112]\n ldp d10, d11, [sp, #128]\n ldp d12, d13, [sp, #144]\n ldp d14, d15, [sp, #160]\n"
    " ldp x19, x20, [sp, #16]\n ldp x21, x22, [sp, #32]\n ldp x23, x24, [sp, #48]\n ldp x25, x26, [sp, #64]\n"
    " ldp x27, x28, [sp, #80]\n ldp x29, x30, [sp], #176\n ret\n");

#define RUNS 12
// FPSR's QC and cumulative exception flags.
#define FPSR_BITS 0x0800009fu
#define BUF 16384
static u32 *code; static u8 *buf; static u64 code_end; static int faults;
static u8 buf0[BUF];

// An undefined or faulting instruction: the case goes on at its RET, as in every run.
static void handler(int sig, void *info, void *uc){ (void)sig; (void)info; *(u64 *)((u8 *)uc + 176 + 264) = code_end; faults++; }
__attribute__((naked)) static void restorer(void){ asm volatile("mov x8, #139\n svc 0"); }

static u32 probe[16];
static void sync_code(int n){
  code_end = (u64)&code[n - 1];
  asm volatile("dc cvau, %0\n dsb ish\n ic ivau, %0\n dsb ish\n isb" :: "r"((u64)code) : "memory");
}

static u32 rd(u32 w){ return (w & ~31u) | (u32)(rnd() % 28); }
static u32 base28(u32 w){ return (w & ~(31u << 5)) | (28u << 5); }

// The last move wide's register and width (sf), while a MOVK into it may follow: one constant
// built in pieces, as compilers emit it (64 if none).
static u32 wide = 64;

static u32 gen(void){
  u64 r = rnd(); u32 w = (u32)r, k = (u32)(r >> 32) % 100;
  if (wide < 64 && (r >> 40 & 1)) {
    u32 sf = wide >> 5, hw = (w >> 21 & 3) & (sf ? 3 : 1);
    return (sf << 31) | 0x72800000u | (hw << 21) | (w & (0xffffu << 5)) | (wide & 31); }       // MOVK
  wide = 64;
  if (k < 12) return rd((w & ~(0x3fu << 23)) | (0x22u << 23));                          // add/sub immediate
  if (k < 18) return rd((w & ~(0x3fu << 23)) | (0x24u << 23));                          // logical immediate
  if (k == 21) return rd(0xd29bd5a0);                                                   // MOVZ #0xdead (CSLINUX_BBJIT_INJECT's)
  if (k < 22) { u32 x = rd((w & ~(0x3fu << 23)) | (0x25u << 23));                     // move wide
                wide = (x & 31) | (x >> 31) << 5; return x; }
  if (k < 27) return rd((w & ~(0x3fu << 23)) | ((0x26u | (w >> 31 & 1) * 0) << 23));     // bitfield
  if (k < 29) return rd((w & ~(0x3fu << 23)) | (0x27u << 23));                          // extract
  if (k < 34) return rd((w & ~(0x1fu << 24)) | (0x0au << 24));                          // logical shifted
  if (k < 40) return rd((w & ~(0x1fu << 24)) | (0x0bu << 24));                          // add/sub shifted, extended
  if (k < 48) { static const u32 g[] = { 0x10, 0x12, 0x14, 0x16, 0x1b, 0x1b };            // adc, ccmp, csel, dp1/dp2, dp3
                u32 o = g[(w >> 3) % 6]; u32 m = o == 0x1b ? 0x1fu << 24 : 0xffu << 21;
                return rd((w & ~m) | (o == 0x1b ? 0x1bu << 24 : (0xd0u | (o & 0xf)) << 21)); }
  if (k < 82) return rd((w & ~(0x7u << 25)) | (0x7u << 25));                            // AdvSIMD and FP
  // Loads and stores on the buffer.
  u32 rt = (u32)(rnd() % 28), size = w >> 30, v = w >> 26 & 1, opc = w >> 22 & 3;
  switch (k % 4) {
    case 0: return (size << 30) | 0x39000000u | (v << 26) | (opc << 22) | ((w >> 8 & 0xff) << 10) | (28u << 5) | rt;      // unsigned offset
    case 1: return (size << 30) | 0x38000000u | (v << 26) | (opc << 22) | ((w >> 8 & 0xff) << 12) | (28u << 5) | rt;      // unscaled
    case 2: return ((w >> 30) << 30) | 0x29000000u | (v << 26) | ((w >> 22 & 1) << 22) | ((w >> 9 & 0x3f) << 15)
                 | ((u32)(rnd() % 28) << 10) | (28u << 5) | rt;                                                           // pair, signed offset
    default: return (size << 30) | 0x38200000u | ((w >> 23 & 3) << 22) | ((u32)(rnd() % 31) << 16) | ((w >> 15 & 1) << 15)
                 | ((w >> 12 & 7) << 12) | (28u << 5) | rt;                                                               // LSE atomics
  }
}

static u64 val(void){
  static const u64 edge[] = { 0, 1, 0x7fffffff, 0x80000000, 0xffffffff, 0x7fffffffffffffffUL, 0x8000000000000000UL,
    0xffffffffffffffffUL, 0x3ff0000000000000UL, 0x7ff0000000000000UL, 0x7ff8000000000000UL, 0x3f800000, 0x7f800000, 0x80 };
  u64 r = rnd();
  return (r & 3) == 0 ? edge[(r >> 8) % (sizeof edge / sizeof edge[0])] : rnd();
}

static u64 fnv = 1469598103934665603UL;
static u64 cfnv;
static void mix(u64 v){ fnv = (fnv ^ v) * 1099511628211UL; cfnv = (cfnv ^ v) * 1099511628211UL; }

static void show(const char *what, u64 cs, int n, const struct st *in){
  puts_(what); puts_(" case "); dec(cs); puts_(" words");
  for (int i = 0; i < n; i++) { puts_(" "); hex(code[i], 8); }
  puts_("\n  in: nzcv "); hex(in->nzcv, 8); puts_(" fpcr "); hex(in->fpcr, 8);
  for (int r = 0; r < 28; r++) { puts_(r % 4 ? " " : "\n  "); puts_("x"); dec(r); puts_("="); hex(in->x[r], 16); }
  for (int v = 0; v < 32; v++) { puts_(v % 2 ? " " : "\n  "); puts_("v"); dec(v); puts_("="); hex(in->v[v][1], 16); hex(in->v[v][0], 16); }
  puts_("\n");
}

static int same(const struct st *a, const struct st *b){
  for (int r = 0; r < 28; r++) if (a->x[r] != b->x[r]) return 0;
  if (a->nzcv != b->nzcv || ((a->fpsr ^ b->fpsr) & FPSR_BITS)) return 0;
  for (int v = 0; v < 32; v++) if (a->v[v][0] != b->v[v][0] || a->v[v][1] != b->v[v][1]) return 0;
  return 1;
}

static void diff(const struct st *a, const struct st *b){
  for (int r = 0; r < 28; r++) if (a->x[r] != b->x[r]) { puts_("  x"); dec(r); puts_(": "); hex(a->x[r], 16); puts_(" first "); hex(b->x[r], 16); puts_("\n"); }
  if (a->nzcv != b->nzcv) { puts_("  nzcv: "); hex(a->nzcv, 8); puts_(" first "); hex(b->nzcv, 8); puts_("\n"); }
  if ((a->fpsr ^ b->fpsr) & FPSR_BITS) { puts_("  fpsr: "); hex(a->fpsr, 8); puts_(" first "); hex(b->fpsr, 8); puts_("\n"); }
  for (int v = 0; v < 32; v++) if (a->v[v][0] != b->v[v][0] || a->v[v][1] != b->v[v][1]) { puts_("  v"); dec(v); puts_(": "); hex(a->v[v][1], 16); hex(a->v[v][0], 16); puts_(" first "); hex(b->v[v][1], 16); hex(b->v[v][0], 16); puts_("\n"); }
}

static int bufsame(const u8 *a, const u8 *b){ for (int i = 0; i < BUF; i++) if (a[i] != b[i]) return 0; return 1; }

void start(u64 *sp){
  long argc = (long)sp[0]; char **argv = (char **)(sp + 1);
  u64 s0 = argc > 1 ? atou(argv[1]) : 1, cases = argc > 2 ? atou(argv[2]) : 1000;
  int verbose = argc > 3;
  // -r: one instruction a case, not drawn again when it faults, and a line a case (its word, the
  // faults of its first run and a hash of that run's result): the same cases wherever it runs, to
  // compare two runs case by case (kwemu, a translator, a real CPU).
  int raw = verbose && argv[3][0] == '-' && argv[3][1] == 'r';
  if (raw) verbose = 0;
  struct { void *h; u64 flags; void *restorer; u64 mask; } sa = { (void *)handler, 0x4 | 0x04000000 | 0x40000000, (void *)restorer, 0 };
  int sigs[] = { 4, 7, 8, 11 };
  for (int k = 0; k < 4; k++) sys6(134, sigs[k], (long)&sa, 0, 8, 0, 0);
  code = (u32 *)sys6(222, 0, 4096, 7, 0x22, -1, 0);
  buf = (u8 *)sys6(222, 0, BUF, 3, 0x22, -1, 0);
  if ((long)code < 0 || (long)buf < 0) { puts_("mmap failed\n"); flush(); sys(94, 2, 0, 0); }
  static struct st in, first, out; static u8 firstbuf[BUF];
  u64 mismatches = 0, total_faults = 0;
  for (u64 cs = 0; cs < cases; cs++) {
    seed = (s0 * 0x9e3779b97f4a7c15UL) ^ (cs + 1) * 0xbf58476d1ce4e5b9UL; if (!seed) seed = 1;
    for (int i = 0; i < 4; i++) rnd();
    int n = 1 + (int)(rnd() % 12);
    if (raw) n = 1;
    cfnv = 1469598103934665603UL;
    for (int r = 0; r < 28; r++) in.x[r] = val();
    in.x[28] = (u64)buf + 4096;
    in.nzcv = (rnd() & 0xf) << 28;
    // FPCR: the default mostly; else a rounding mode, flush-to-zero or default NaN (kwemu's path).
    in.fpcr = rnd() % 4 ? 0 : (u64)((rnd() & 3) << 22 | (rnd() & 1) << 24 | (rnd() & 1) << 25);
    for (int v = 0; v < 32; v++) { in.v[v][0] = val(); in.v[v][1] = val(); }
    for (int i = 0; i < BUF; i += 8) *(u64 *)(buf0 + i) = rnd();
    // Each instruction tried alone first (on kwemu: a new page each time): one that is undefined
    // or faults is drawn again (a few tries), so that most cases run to their end.
    for (int i = 0; i < n; i++) {
      for (int t = 0; t < (raw ? 1 : 8); t++) {
        code[0] = gen(); code[1] = 0xd65f03c0;
        sync_code(2);
        out = in; memcpy(buf, buf0, BUF); faults = 0;
        enter(&out, code);
        if (!faults) break;
      }
      probe[i] = code[0];
    }
    for (int i = 0; i < n; i++) code[i] = probe[i];
    code[n] = 0xd65f03c0; // ret
    sync_code(n + 1);
    int bad = 0;
    for (int run = 0; run < RUNS; run++) {
      out = in;
      memcpy(buf, buf0, BUF);
      faults = 0;
      enter(&out, code);
      total_faults += faults;
      if (run == 0) {
        if (raw) { puts_("R "); dec(cs); puts_(" "); hex(code[0], 8); puts_(" f="); dec(faults); }
        first = out; memcpy(firstbuf, buf, BUF);
        for (int r = 0; r < 28; r++) mix(out.x[r]);
        mix(out.nzcv); mix(out.fpsr & FPSR_BITS);
        for (int v = 0; v < 32; v++) { mix(out.v[v][0]); mix(out.v[v][1]); }
        for (int i = 0; i < BUF; i += 8) mix(*(u64 *)(buf + i));
        if (raw) { puts_(" h="); hex(cfnv, 16); puts_("\n"); }
        continue;
      }
      if (!bad && (!same(&out, &first) || !bufsame(buf, firstbuf))) {
        bad = 1; mismatches++;
        show("MISMATCH", cs, n, &in);
        puts_("  run "); dec(run); puts_(" differs from run 0:\n");
        diff(&out, &first);
        for (int i = 0; i < BUF; i += 8) if (*(u64 *)(buf + i) != *(u64 *)(firstbuf + i)) { puts_("  buf+"); hex(i, 4); puts_(": "); hex(*(u64 *)(buf + i), 16); puts_(" first "); hex(*(u64 *)(firstbuf + i), 16); puts_("\n"); }
      }
    }
    if (verbose && !bad) show("ok", cs, n, &in);
  }
  puts_("FUZZ seed="); dec(s0); puts_(" cases="); dec(cases); puts_(" faults="); dec(total_faults);
  puts_(" mismatches="); dec(mismatches); puts_(" hash="); hex(fnv, 16); puts_("\n");
  flush();
  sys(94, mismatches != 0, 0, 0);
}
asm(".text\n.global _start\n_start:\n mov x0, sp\n bl start\n");
