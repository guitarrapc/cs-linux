// Whether the host has 5-level paging (LA57) and KVM offers it to a guest.
#include <fcntl.h>
#include <linux/kvm.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/ioctl.h>

int main(void)
{
    int kvm = open("/dev/kvm", O_RDWR);
    if (kvm < 0) { perror("/dev/kvm"); return 1; }
    int n = 256;
    struct kvm_cpuid2 *c = calloc(1, sizeof *c + n * sizeof(struct kvm_cpuid_entry2));
    c->nent = n;
    if (ioctl(kvm, KVM_GET_SUPPORTED_CPUID, c) < 0) { perror("GET_SUPPORTED_CPUID"); return 1; }
    for (unsigned i = 0; i < c->nent; i++)
    {
        struct kvm_cpuid_entry2 *e = &c->entries[i];
        if (e->function == 7 && e->index == 0) printf("kvm la57 %d\n", (e->ecx >> 16) & 1);
        if (e->function == 0x80000008) printf("kvm va bits %d pa bits %d\n", (e->eax >> 8) & 0xff, e->eax & 0xff);
    }
    return 0;
}
