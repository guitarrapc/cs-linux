namespace CsLinux.Jit.Block;

/// <summary>
/// The check of native code before it runs (<see cref="Arm64Verifier"/>, <see cref="X64Verifier"/>):
/// whether it is on (CSLINUX_BBJIT_CHECK=0 turns it off) and what it did, for the trace.
/// </summary>
internal static class CodeCheck
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_CHECK") != "0";

    /// <summary>Regions checked, refused, and the time it took.</summary>
    public static int Checked, Refused;

    public static long Ticks;

    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_TRACE") == "1";

    /// <summary>Counts a check that took from start (a timestamp) on; false (with a trace line) if why is not null.</summary>
    public static bool Done(long start, string? why, string arch, ulong pc)
    {
        Interlocked.Add(ref Ticks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
        Interlocked.Increment(ref Checked);
        if (why == null) return true;
        Interlocked.Increment(ref Refused);
        if (s_trace) Console.Error.WriteLine($"bbjit: {arch} code refused at {pc:x}: {why}");
        return false;
    }
}
