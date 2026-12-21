// EL1 stub of HvCpu (as Hypervisor.framework runs it; HvStub.Write makes the KVM version, see HvStub.cs). TPIDR_EL1 = the control page; SP_EL1 = the guest's struct kw_regs (EL1 VA).
// Control page: +0 regs, +8 flags (bit 0: TLBI VMALLE1, bit 1: IC IALLU, bit 2: TTBR0_EL1 from +48), +16 slice ticks, +24 kind, +32 ESR, +40 FAR, +48 TTBR0_EL1, +56 the doorbell (KVM: the stub leaves with a store there).
.text
.balign 2048
vectors:
// current EL with SP_EL0: 0x000..0x180
.rept 4
  hvc #1
  b .
.balign 128
.endr
// current EL with SP_ELx: 0x200..0x380
.rept 4
  hvc #1
  b .
.balign 128
.endr
// lower EL AArch64: sync 0x400, irq 0x480, fiq 0x500, serror 0x580
  stp x0, x1, [sp]
  mov x0, #1
  b save
.balign 128
  stp x0, x1, [sp]
  mov x0, #2
  b save
.balign 128
  stp x0, x1, [sp]
  mov x0, #3
  b save
.balign 128
  stp x0, x1, [sp]
  mov x0, #4
  b save
.balign 128
// lower EL AArch32: 0x600..0x780
.rept 4
  hvc #1
  b .
.balign 128
.endr
// 0x800
enter:
  mrs x2, tpidr_el1
  ldr x1, [x2, #8]
  cbz x1, 1f
  str xzr, [x2, #8]
  tbz x1, #2, 5f
  ldr x3, [x2, #48]
  msr ttbr0_el1, x3
  isb
5:
  tbz x1, #0, 3f
  tlbi vmalle1is
3:
  tbz x1, #1, 4f
  ic ialluis
4:
  dsb ish
  isb
1:
  ldr x1, [x2, #16]
  cbz x1, 2f
  mrs x3, cntvct_el0
  add x1, x1, x3
  msr cntv_cval_el0, x1
  mov x1, #1
  msr cntv_ctl_el0, x1
2:
  ldr x1, [x2]
  mov sp, x1
  ldr x1, [sp, #256]
  msr elr_el1, x1
  ldr w1, [sp, #264]
  and w1, w1, #0xf0000000
  msr spsr_el1, x1
  ldr w1, [sp, #268]
  msr fpcr, x1
  ldr w1, [sp, #272]
  msr fpsr, x1
  ldr x1, [sp, #280]
  msr tpidr_el0, x1
  ldp x30, x1, [sp, #240]
  msr sp_el0, x1
  add x1, sp, #288
  ldp q0, q1, [x1, #0]
  ldp q2, q3, [x1, #32]
  ldp q4, q5, [x1, #64]
  ldp q6, q7, [x1, #96]
  ldp q8, q9, [x1, #128]
  ldp q10, q11, [x1, #160]
  ldp q12, q13, [x1, #192]
  ldp q14, q15, [x1, #224]
  ldp q16, q17, [x1, #256]
  ldp q18, q19, [x1, #288]
  ldp q20, q21, [x1, #320]
  ldp q22, q23, [x1, #352]
  ldp q24, q25, [x1, #384]
  ldp q26, q27, [x1, #416]
  ldp q28, q29, [x1, #448]
  ldp q30, q31, [x1, #480]
  ldp x2, x3, [sp, #16]
  ldp x4, x5, [sp, #32]
  ldp x6, x7, [sp, #48]
  ldp x8, x9, [sp, #64]
  ldp x10, x11, [sp, #80]
  ldp x12, x13, [sp, #96]
  ldp x14, x15, [sp, #112]
  ldp x16, x17, [sp, #128]
  ldp x18, x19, [sp, #144]
  ldp x20, x21, [sp, #160]
  ldp x22, x23, [sp, #176]
  ldp x24, x25, [sp, #192]
  ldp x26, x27, [sp, #208]
  ldp x28, x29, [sp, #224]
  ldp x0, x1, [sp]
  eret
save:
  stp x2, x3, [sp, #16]
  stp x4, x5, [sp, #32]
  stp x6, x7, [sp, #48]
  stp x8, x9, [sp, #64]
  stp x10, x11, [sp, #80]
  stp x12, x13, [sp, #96]
  stp x14, x15, [sp, #112]
  stp x16, x17, [sp, #128]
  stp x18, x19, [sp, #144]
  stp x20, x21, [sp, #160]
  stp x22, x23, [sp, #176]
  stp x24, x25, [sp, #192]
  stp x26, x27, [sp, #208]
  stp x28, x29, [sp, #224]
  mrs x1, sp_el0
  stp x30, x1, [sp, #240]
  mrs x1, elr_el1
  str x1, [sp, #256]
  mrs x1, spsr_el1
  and w1, w1, #0xf0000000
  str w1, [sp, #264]
  mrs x1, fpcr
  str w1, [sp, #268]
  mrs x1, fpsr
  str w1, [sp, #272]
  mrs x1, tpidr_el0
  str x1, [sp, #280]
  add x1, sp, #288
  stp q0, q1, [x1, #0]
  stp q2, q3, [x1, #32]
  stp q4, q5, [x1, #64]
  stp q6, q7, [x1, #96]
  stp q8, q9, [x1, #128]
  stp q10, q11, [x1, #160]
  stp q12, q13, [x1, #192]
  stp q14, q15, [x1, #224]
  stp q16, q17, [x1, #256]
  stp q18, q19, [x1, #288]
  stp q20, q21, [x1, #320]
  stp q22, q23, [x1, #352]
  stp q24, q25, [x1, #384]
  stp q26, q27, [x1, #416]
  stp q28, q29, [x1, #448]
  stp q30, q31, [x1, #480]
  msr cntv_ctl_el0, xzr
  mrs x2, tpidr_el1
  str x0, [x2, #24]
  mrs x1, esr_el1
  str x1, [x2, #32]
  mrs x1, far_el1
  str x1, [x2, #40]
  dsb ish
  isb
  hvc #0
  b enter
