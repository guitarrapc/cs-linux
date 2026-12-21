// Measures what running translated code inside a KVM guest would change: the cost of a guest
// memory access done directly (the guest's own page tables, 4 KiB pages) against the same
// access through a software TLB on the host, and the round trip of a VM exit.
#define _GNU_SOURCE
#include <fcntl.h>
#include <linux/kvm.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include "guest.h"
uint64_t direct(void *base, uint64_t iters, uint64_t mask);
uint64_t soft(void *base, uint64_t iters, uint64_t mask, void *tlb);
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
#define DATAPHYS 0x2000000ull

int main(int argc, char **argv)
{
    uint64_t iters = argc > 1 ? strtoull(argv[1], 0, 0) : 200000000ull;
    uint64_t exits = argc > 2 ? strtoull(argv[2], 0, 0) : 200000;
    uint64_t data = (argc > 3 ? strtoull(argv[3], 0, 0) : 16) << 20; // MiB, at most 16 (one TLB set a page)
    uint64_t mask = data - 1, mem_size = DATAPHYS + (16u << 20);
    uint8_t *arr = mmap(0, data, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    memset(arr, 1, data);
    uint64_t *tlb = calloc(4096 * 2, 8);
    for (uint64_t p = 0; p < data / 4096; p++)
    {
        uint64_t va = 0x40000000 + p * 4096, set = (va >> 12) & 4095;
        tlb[set * 2] = va >> 12;
        tlb[set * 2 + 1] = (uint64_t)(arr + p * 4096);
    }
    for (int r = 0; r < 2; r++)
    {
        double t = now();
        uint64_t s = direct(arr, iters, mask);
        double d = now() - t;
        printf("host direct:   %.3f ns/iter (2 accesses) %lx\n", d * 1e9 / iters, s & 1);
        t = now();
        s = soft(arr, iters, mask, tlb);
        d = now() - t;
        printf("host soft TLB: %.3f ns/iter (2 accesses) %lx\n", d * 1e9 / iters, s & 1);
    }
    int kvm = open("/dev/kvm", O_RDWR | O_CLOEXEC);
    if (kvm < 0) { perror("/dev/kvm"); return 1; }
    int vm = ioctl(kvm, KVM_CREATE_VM, 0);
    uint8_t *mem = mmap(0, mem_size, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    struct kvm_userspace_memory_region reg = { .slot = 0, .guest_phys_addr = 0, .memory_size = mem_size, .userspace_addr = (uint64_t)mem };
    if (ioctl(vm, KVM_SET_USER_MEMORY_REGION, &reg) < 0) { perror("region"); return 1; }
    memcpy(mem + 0x100000, guest_bin, guest_bin_len);
    uint64_t *pml4 = (void *)(mem + 0x1000), *pdpt = (void *)(mem + 0x2000), *pd = (void *)(mem + 0x3000), *pd2 = (void *)(mem + 0x4000);
    pml4[0] = 0x2000 | 3;
    pdpt[0] = 0x3000 | 3;
    pdpt[1] = 0x4000 | 3;
    for (int i = 0; i < 512; i++) pd[i] = ((uint64_t)i << 21) | 0x83;
    for (int t = 0; t < 8; t++)
    {
        uint64_t *pt = (void *)(mem + 0x10000 + t * 0x1000);
        pd2[t] = (0x10000 + t * 0x1000) | 3;
        for (int i = 0; i < 512; i++) pt[i] = (DATAPHYS + ((uint64_t)t << 21) + ((uint64_t)i << 12)) | 3;
    }
    memset(mem + DATAPHYS, 1, 16u << 20);
    *(uint64_t *)(mem + 0x500) = iters;
    *(uint64_t *)(mem + 0x508) = mask;
    *(uint64_t *)(mem + 0x518) = exits;
    int vcpu = ioctl(vm, KVM_CREATE_VCPU, 0);
    int sz = ioctl(kvm, KVM_GET_VCPU_MMAP_SIZE, 0);
    struct kvm_run *run = mmap(0, sz, PROT_READ | PROT_WRITE, MAP_SHARED, vcpu, 0);
    struct kvm_cpuid2 *cpuid = calloc(1, sizeof(*cpuid) + 100 * sizeof(struct kvm_cpuid_entry2));
    cpuid->nent = 100;
    if (ioctl(kvm, KVM_GET_SUPPORTED_CPUID, cpuid) == 0) ioctl(vcpu, KVM_SET_CPUID2, cpuid);
    struct kvm_sregs sr;
    ioctl(vcpu, KVM_GET_SREGS, &sr);
    struct kvm_segment cs = { .base = 0, .limit = 0xffffffff, .selector = 8, .present = 1, .type = 11, .dpl = 0, .db = 0, .s = 1, .l = 1, .g = 1 };
    struct kvm_segment ds = cs;
    ds.type = 3;
    ds.selector = 16;
    ds.l = 0;
    sr.cs = cs;
    sr.ds = sr.es = sr.fs = sr.gs = sr.ss = ds;
    sr.cr3 = 0x1000;
    sr.cr4 = 0x20 | 0x200 | 0x400;
    sr.cr0 = 0x80000001 | 0x10 | 0x2;
    sr.efer = 0x500;
    if (ioctl(vcpu, KVM_SET_SREGS, &sr) < 0) { perror("sregs"); return 1; }
    struct kvm_regs rg = { 0 };
    rg.rip = 0x100000;
    rg.rflags = 2;
    ioctl(vcpu, KVM_SET_REGS, &rg);
    double t = now();
    if (ioctl(vcpu, KVM_RUN, 0) < 0) { perror("run"); return 1; }
    double d = now() - t;
    if (run->exit_reason != KVM_EXIT_IO || run->io.port != 0x10) { printf("unexpected exit %d\n", run->exit_reason); return 1; }
    printf("guest direct (in VM, 4 KiB pages): %.3f ns/iter %lx\n", d * 1e9 / iters, (*(uint64_t *)(mem + 0x510)) & 1);
    t = now();
    uint64_t n = 0;
    for (;;)
    {
        if (ioctl(vcpu, KVM_RUN, 0) < 0) { perror("run"); return 1; }
        if (run->exit_reason == KVM_EXIT_HLT) break;
        if (run->exit_reason != KVM_EXIT_IO) { printf("exit %d\n", run->exit_reason); return 1; }
        n++;
    }
    d = now() - t;
    printf("exit round trip (out -> KVM_RUN): %.3f us over %lu exits\n", d * 1e6 / n, n);
    return 0;
}
