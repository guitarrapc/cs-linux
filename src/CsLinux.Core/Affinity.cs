using System.Runtime.InteropServices;

namespace CsLinux;

/// <summary>
/// Hands a kernel task to the CPU of the thread that switches to it (Linux). Waking a thread on
/// another, idle CPU takes tens of microseconds (more in a virtual machine); woken on the CPU its
/// switcher is about to leave, it runs at once. The woken thread may move again once it runs
/// (<see cref="Release"/>), so machines do not stay on one CPU together.
/// </summary>
internal static unsafe partial class Affinity
{
    private const int MaskBytes = 128;

    /// <summary>The CPUs the process may run on, as it started.</summary>
    private static readonly byte[] s_all = new byte[MaskBytes];

    public static readonly bool Enabled = Init();

    private static bool Init()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("CSLINUX_FOLLOW_CPU") == "0") return false;
        try
        {
            fixed (byte* p = s_all) return sched_getaffinity(0, MaskBytes, p) == 0 && sched_getcpu() >= 0 && gettid() > 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>The calling thread's id, for <see cref="Follow"/>.</summary>
    public static int ThreadId() => Enabled ? gettid() : 0;

    /// <summary>Has thread tid run only on the calling thread's CPU; false if it could not.</summary>
    public static bool Follow(int tid)
    {
        if (tid <= 0) return false;
        int cpu = sched_getcpu();
        if ((uint)cpu >= MaskBytes * 8 || (s_all[cpu >> 3] & (1 << (cpu & 7))) == 0) return false;
        byte* mask = stackalloc byte[MaskBytes];
        new Span<byte>(mask, MaskBytes).Clear();
        mask[cpu >> 3] = (byte)(1 << (cpu & 7));
        return sched_setaffinity(tid, MaskBytes, mask) == 0;
    }

    /// <summary>Lets the calling thread run on any of the process's CPUs again.</summary>
    public static void Release()
    {
        fixed (byte* p = s_all) sched_setaffinity(0, MaskBytes, p);
    }

    [LibraryImport("libc")]
    private static partial int sched_getaffinity(int pid, nint size, byte* mask);

    [LibraryImport("libc")]
    private static partial int sched_setaffinity(int pid, nint size, byte* mask);

    [LibraryImport("libc")]
    private static partial int sched_getcpu();

    [LibraryImport("libc")]
    private static partial int gettid();
}
