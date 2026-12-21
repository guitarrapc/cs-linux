namespace CsLinux.Jit.Hv;

/// <summary>
/// The EL1 code of <see cref="HvCpu"/>'s virtual processor, assembled from HvStub.s (which says
/// what each part does). To change it, edit HvStub.s and assemble it again:
/// <c>llvm-mc -triple=aarch64 -filetype=obj HvStub.s -o s.o &amp;&amp; llvm-objcopy -O binary s.o s.bin</c>;
/// <see cref="Code"/> is the words from offset 0x800 (enter), the vectors are written by <see cref="Write"/>.
/// HvStub.s is the stub for Hypervisor.framework, which leaves with HVC; for KVM, whose HVCs are its
/// own, <see cref="Write"/> puts stores to the doorbell (an address of no memory) in their place.
/// </summary>
internal static unsafe class HvStub
{
    /// <summary>Offsets in the stub's page: the vectors (VBAR_EL1), the way into EL0, the register save.</summary>
    public const int Vectors = 0, Enter = 0x800, Save = 0x914;

    /// <summary>HVC #2, in the unused end of the last vector: the processor's first run checks EL1's view of the stub.</summary>
    public const int Probe = 0x7f8;

    /// <summary>
    /// Without HVC, the doorbell's addresses the stub stores to (from the doorbell's, which the
    /// control page holds at +56): leaving at +0, the probe at +16 (CNTFRQ_EL0, with x0 the
    /// address), an exception the stub does not expect at +8.
    /// </summary>
    public const int ProbeOffset = 16, UnexpectedOffset = 8;

    /// <summary>The words of enter and save, from offset 0x800.</summary>
    private static ReadOnlySpan<uint> Code =>
    [
        0xd538d082, 0xf9400441, 0xb4000181, 0xf900045f, 0x36100081, 0xf9401843, 0xd5182003, 0xd5033fdf,
        0x36000041, 0xd508831f, 0x36080041, 0xd508711f, 0xd5033b9f, 0xd5033fdf, 0xf9400841, 0xb40000c1,
        0xd53be043, 0x8b030021, 0xd51be341, 0xd2800021, 0xd51be321, 0xf9400041, 0x9100003f, 0xf94083e1,
        0xd5184021, 0xb9410be1, 0x12040c21, 0xd5184001, 0xb9410fe1, 0xd51b4401, 0xb94113e1, 0xd51b4421,
        0xf9408fe1, 0xd51bd041, 0xa94f07fe, 0xd5184101, 0x910483e1, 0xad400420, 0xad410c22, 0xad421424,
        0xad431c26, 0xad442428, 0xad452c2a, 0xad46342c, 0xad473c2e, 0xad484430, 0xad494c32, 0xad4a5434,
        0xad4b5c36, 0xad4c6438, 0xad4d6c3a, 0xad4e743c, 0xad4f7c3e, 0xa9410fe2, 0xa94217e4, 0xa9431fe6,
        0xa94427e8, 0xa9452fea, 0xa94637ec, 0xa9473fee, 0xa94847f0, 0xa9494ff2, 0xa94a57f4, 0xa94b5ff6,
        0xa94c67f8, 0xa94d6ffa, 0xa94e77fc, 0xa94007e0, 0xd69f03e0, 0xa9010fe2, 0xa90217e4, 0xa9031fe6,
        0xa90427e8, 0xa9052fea, 0xa90637ec, 0xa9073fee, 0xa90847f0, 0xa9094ff2, 0xa90a57f4, 0xa90b5ff6,
        0xa90c67f8, 0xa90d6ffa, 0xa90e77fc, 0xd5384101, 0xa90f07fe, 0xd5384021, 0xf90083e1, 0xd5384001,
        0x12040c21, 0xb9010be1, 0xd53b4401, 0xb9010fe1, 0xd53b4421, 0xb90113e1, 0xd53bd041, 0xf9008fe1,
        0x910483e1, 0xad000420, 0xad010c22, 0xad021424, 0xad031c26, 0xad042428, 0xad052c2a, 0xad06342c,
        0xad073c2e, 0xad084430, 0xad094c32, 0xad0a5434, 0xad0b5c36, 0xad0c6438, 0xad0d6c3a, 0xad0e743c,
        0xad0f7c3e, 0xd51be33f, 0xd538d082, 0xf9000c40, 0xd5385201, 0xf9001041, 0xd5386001, 0xf9001441,
        0xd5033b9f, 0xd5033fdf, 0xd4000002, 0x17ffff85
    ];

    /// <summary>Writes the stub at p (VBAR_EL1 there, 2 KiB aligned); it leaves with HVC or, not hvc, a store to the doorbell.</summary>
    public static void Write(byte* p, bool hvc)
    {
        uint* w = (uint*)p;
        for (int v = 0; v < 16; v++)
        {
            uint* e = w + v * 32;
            for (int k = 0; k < 32; k++) e[k] = 0xd503201f; // nop
            if (v is >= 8 and < 12)
            {
                // An exception from EL0 (AArch64): sync, IRQ, FIQ, SError are kinds 1 to 4.
                e[0] = 0xa90007e0; // stp x0, x1, [sp]
                e[1] = 0xd2800000 | (uint)(v - 7) << 5; // mov x0, #kind
                int from = v * 128 + 8;
                e[2] = 0x14000000 | (uint)((Save - from) / 4) & 0x03ffffff; // b save
            }
            else if (hvc)
            {
                e[0] = 0xd4000022; // hvc #1: an exception the stub does not expect
                e[1] = 0x14000000; // b .
            }
            else
            {
                e[0] = 0xd538d081; // mrs x1, tpidr_el1
                e[1] = 0xf9401c21; // ldr x1, [x1, #56]: the doorbell
                e[2] = 0xf9000421; // str x1, [x1, #8]: an exception the stub does not expect
                e[3] = 0x14000000; // b .
            }
        }
        if (hvc) w[Probe / 4] = 0xd4000042; // hvc #2
        else
        {
            w[Probe / 4] = 0xd53be001; // mrs x1, cntfrq_el0
            w[Probe / 4 + 1] = 0xf9000001; // str x1, [x0]: x0 is the doorbell's probe address
        }
        Code.CopyTo(new Span<uint>(p + Enter, Code.Length));
        if (!hvc)
        {
            // save ends with hvc #0 and b enter: instead, ldr x1, [x2, #56] (x2 is the control
            // page), str x0, [x1] (the doorbell), and b enter one word further.
            int end = Enter / 4 + Code.Length;
            if (w[end - 2] != 0xd4000002 || w[end - 1] != 0x17ffff85) throw new InvalidOperationException("hv: the stub does not end with hvc #0 and b enter");
            w[end - 2] = 0xf9401c41;
            w[end - 1] = 0xf9000020;
            w[end] = 0x14000000 | (uint)(Enter / 4 - end) & 0x03ffffff;
        }
        // save begins with stp x2, x3, [sp, #16]: the vectors' branches go there.
        if (Code[(Save - Enter) / 4] != 0xa9010fe2) throw new InvalidOperationException("hv: the stub's save is not at its offset");
    }
}
