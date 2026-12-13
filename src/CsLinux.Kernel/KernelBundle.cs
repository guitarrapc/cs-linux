namespace CsLinux.Kernel;

/// <summary>What the kernel module carries besides its code: the base initramfs and command line.</summary>
public static class KernelBundle
{
    private static readonly Lazy<byte[]> s_initrd = new(() => Read("initrd.cpio"));
    private static readonly Lazy<string> s_cmdline = new(() => System.Text.Encoding.UTF8.GetString(Read("cmdline")).Trim('\0', '\n', ' '));

    /// <summary>The base initramfs (busybox and unkernel's init scripts), a cpio archive.</summary>
    public static byte[] Initrd => s_initrd.Value;

    /// <summary>
    /// The guest's end of host programs: go-linux's internal/hostprog/guest (MIT, Copyright (c)
    /// Masaaki Goshima), an arm64 Linux executable.
    /// </summary>
    public static byte[] HostProgramGuestEnd => Read("hostprog");

    /// <summary>The SHA-256 of the kernel's wasm: a snapshot's memory belongs to this build only.</summary>
    public static string KernelDigest => s_digest.Value;

    private static readonly Lazy<string> s_digest = new(() => System.Text.Encoding.ASCII.GetString(Read("kernel.sha256")).Trim());

    /// <summary>The kernel command line the module was built with.</summary>
    public static string Cmdline => s_cmdline.Value;

    private static byte[] Read(string name)
    {
        using var s = typeof(KernelBundle).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"embedded resource {name} is missing");
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return b;
    }
}
