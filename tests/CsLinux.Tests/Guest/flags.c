// Every flag-setting integer instruction (ADDS/SUBS/CMN/CMP/TST/ANDS/BICS/ADCS/SBCS/NEGS/CCMP/CCMN,
// 32 and 64 bits, immediate, shifted and extended forms) followed by every reader of the flags
// (CSEL, CSINC, CSINV, CSNEG, B.cond, also right after the setter, MRS NZCV) under all 16 conditions, on operands with the
// edge values (0, -1, sign bits, syscall error codes ...), folded into one hash: the interpreter
// and the block JIT must print the same. -DTRACE prints each value instead. Built (no libc) with:
//   clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector \
//     -fuse-ld=lld flags.c -o flags && llvm-strip flags
typedef unsigned long u64; typedef unsigned int u32;
static long sys(long n, long a, long b, long c){ register long x8 asm("x8")=n; register long x0 asm("x0")=a; register long x1 asm("x1")=b; register long x2 asm("x2")=c; asm volatile("svc 0":"+r"(x0):"r"(x8),"r"(x1),"r"(x2):"memory"); return x0; }
static u64 seed = 0x9e3779b97f4a7c15ULL;
static u64 rnd(void){ seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; }
static u64 h = 1469598103934665603ULL;
static char tb[1<<16]; static int tn;
static void flush(void){ sys(64,1,(long)tb,tn); tn=0; }
static void mixl(u64 v, int id){ h = (h ^ v) * 1099511628211ULL; h ^= (u64)id << 40;
#ifdef TRACE
  if (tn > (1<<16) - 64) flush();
  for (int k = 0; k < 4; k++) tb[tn++] = "0123456789abcdef"[(id >> (12 - 4*k)) & 15]; tb[tn++] = ' ';
  for (int k = 0; k < 16; k++) tb[tn++] = "0123456789abcdef"[(v >> (60 - 4*k)) & 15]; tb[tn++] = '\n';
#else
  (void)id;
#endif
}
// Operands: the edges of both widths and of syscall results (-4095..-1), else random.
static u64 val(void){
  static const u64 edge[] = { 0, 1, 2, 0x7fffffff, 0x80000000, 0x80000001, 0xffffffff, 0xfffff000, 0xfffff001,
    0x100000000ULL, 0x7fffffffffffffffULL, 0x8000000000000000ULL, 0xffffffffffffffffULL, 0xfffffffffffff000ULL,
    0xfffffffffffff001ULL, 0xffffffffffffffeaULL, 0xffffffea, 0x1000, 0xfff, 0xff, 0x80, 0x8000 };
  u64 r = rnd();
  switch (r & 7) {
    case 0: case 1: case 2: return edge[(r >> 8) % (sizeof edge / sizeof edge[0])];
    case 3: return (u64)-(long)((r >> 8) % 4096);
    case 4: return (u32)-(int)((r >> 8) % 4096);
    case 5: return (r >> 8) & 0xffff;
    default: return rnd();
  }
}
#define C1(S, R) { u64 o; asm volatile(S "\n" R : "=&r"(o) : "r"(a), "r"(b) : "cc", "x0", "x8"); mixl(o, __COUNTER__); }
// The readers of the flags under one condition.
#define READ(S, c) \
  C1(S, "csel %x0, %x1, %x2, " #c) \
  C1(S, "csinc %w0, %w1, %w2, " #c) \
  C1(S, "csinv %x0, %x2, %x1, " #c) \
  C1(S, "csneg %w0, wzr, %w1, " #c) \
  C1(S, "csneg %x0, %x2, %x1, " #c) \
  C1(S, "csinc %w0, wzr, wzr, " #c) \
  C1(S, "mov %w0, #0\n b." #c " 1f\n mov %w0, #1\n1:") \
  C1(S "\n b." #c " 1f", "mov %w0, #1\n b 2f\n1: mov %w0, #2\n2:")
#define CONDS(S) READ(S, eq) READ(S, ne) READ(S, cs) READ(S, cc) READ(S, mi) READ(S, pl) READ(S, vs) READ(S, vc) \
  READ(S, hi) READ(S, ls) READ(S, ge) READ(S, lt) READ(S, gt) READ(S, le) READ(S, al) READ(S, nv) \
  C1(S, "mrs %0, nzcv")
// Each setter in a function of its own (the readers above, its result too).
#define SET(name, S) __attribute__((noinline)) static void name(u64 a, u64 b){ CONDS(S) \
  { u64 o = a; asm volatile(S "\n mrs %0, nzcv" : "+r"(o) : "r"(a), "r"(b) : "cc", "x0", "x8"); mixl(o, __COUNTER__); } }
SET(cmp_w, "cmp %w1, %w2")
SET(cmp_x, "cmp %x1, %x2")
SET(cmn_w, "cmn %w1, %w2")
SET(cmn_x, "cmn %x1, %x2")
SET(cmp_wi, "cmp %w1, #1")
SET(cmp_xi, "cmp %x1, #4095")
SET(cmn_wi12, "cmn %w1, #0x1, lsl #12")
SET(cmn_xi12, "cmn %x1, #0x1, lsl #12")
SET(cmp_wi12, "cmp %w1, #0x1, lsl #12")
SET(cmp_w0, "cmp %w1, #0")
SET(cmp_x0, "cmp %x1, #0")
SET(adds_w, "adds %w0, %w1, %w2")
SET(adds_x, "adds %x0, %x1, %x2")
SET(subs_w, "subs %w0, %w1, %w2")
SET(subs_x, "subs %x0, %x1, %x2")
SET(adds_wlsl, "adds %w0, %w1, %w2, lsl #3")
SET(subs_xasr, "subs %x0, %x1, %x2, asr #7")
SET(cmp_xlsr, "cmp %x1, %x2, lsr #33")
SET(adds_xuxtw, "adds %x0, %x1, %w2, uxtw")
SET(cmp_xsxtw, "cmp %x1, %w2, sxtw #2")
SET(cmn_wsxtb, "cmn %w1, %w2, sxtb")
SET(subs_wuxth, "subs %w0, %w1, %w2, uxth #1")
SET(negs_w, "negs %w0, %w1")
SET(negs_x, "negs %x0, %x1")
SET(tst_w, "tst %w1, %w2")
SET(tst_x, "tst %x1, %x2")
SET(tst_wi, "tst %w1, #0x80000000")
SET(tst_xi, "tst %x1, #0xff00")
SET(ands_w, "ands %w0, %w1, %w2")
SET(ands_x, "ands %x0, %x1, %x2, ror #9")
SET(bics_w, "bics %w0, %w1, %w2")
SET(bics_x, "bics %x0, %x1, %x2")
SET(adcs_w, "cmp %x1, %x2\n adcs %w0, %w1, %w2")
SET(adcs_x, "cmp %x2, %x1\n adcs %x0, %x1, %x2")
SET(sbcs_w, "cmp %w1, %w2\n sbcs %w0, %w1, %w2")
SET(sbcs_x, "cmn %x1, %x2\n sbcs %x0, %x1, %x2")
SET(ngcs_x, "cmp %x2, %x1\n ngcs %x0, %x1")
SET(ccmp_w, "cmp %w1, %w2\n ccmp %w1, #5, #4, ne")
SET(ccmp_x, "cmp %x2, #0\n ccmp %x1, %x2, #9, ge")
SET(ccmn_x, "tst %x1, %x2\n ccmn %x1, %x2, #2, hi")
SET(ccmp_wls, "cmn %w1, #0x1, lsl #12\n ccmp %w2, %w1, #0, ls")
// The flags carried over a block's end (a syscall) and over a taken branch.
SET(cmp_svc, "cmp %x1, %x2\n mov x8, #172\n svc #0")
SET(cmn_svc, "cmn %w1, #0x1, lsl #12\n mov x8, #172\n svc #0")
SET(adds_br, "adds %w0, %w1, %w2\n b 2f\n nop\n2:")
SET(msr_nzcv, "and %x0, %x2, #0xf0000000\n msr nzcv, %x0")
void _start(void){
  for (int i = 0; i < 160; i++) {
    u64 a = val(), b = val();
    cmp_w(a, b); cmp_x(a, b); cmn_w(a, b); cmn_x(a, b); cmp_wi(a, b); cmp_xi(a, b); cmn_wi12(a, b); cmn_xi12(a, b);
    cmp_wi12(a, b); cmp_w0(a, b); cmp_x0(a, b); adds_w(a, b); adds_x(a, b); subs_w(a, b); subs_x(a, b);
    adds_wlsl(a, b); subs_xasr(a, b); cmp_xlsr(a, b); adds_xuxtw(a, b); cmp_xsxtw(a, b); cmn_wsxtb(a, b);
    subs_wuxth(a, b); negs_w(a, b); negs_x(a, b); tst_w(a, b); tst_x(a, b); tst_wi(a, b); tst_xi(a, b);
    ands_w(a, b); ands_x(a, b); bics_w(a, b); bics_x(a, b); adcs_w(a, b); adcs_x(a, b); sbcs_w(a, b);
    sbcs_x(a, b); ngcs_x(a, b); ccmp_w(a, b); ccmp_x(a, b); ccmn_x(a, b); ccmp_wls(a, b);
    if ((i & 7) == 0) { cmp_svc(a, b); cmn_svc(a, b); }
    adds_br(a, b); msr_nzcv(a, b);
  }
#ifdef TRACE
  flush();
#endif
  char buf[17]; for (int k = 0; k < 16; k++) buf[k] = "0123456789abcdef"[(h >> (60 - 4*k)) & 15]; buf[16] = '\n';
  sys(64, 1, (long)buf, 17); sys(93, 0, 0, 0); for(;;);
}
