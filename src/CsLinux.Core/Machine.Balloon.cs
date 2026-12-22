namespace CsLinux;

/// <summary>What free page reporting has given back so far (<see cref="Machine.FreePageReporting"/>).</summary>
/// <param name="Reports">Reports the guest's balloon driver sent: one for each round of its page reporting.</param>
/// <param name="ReportedBytes">Bytes of free guest memory they named.</param>
/// <param name="DiscardedBytes">Bytes of host memory given back to the operating system for them (whole host pages only).</param>
public readonly record struct FreePageReportingStatistics(long Reports, long ReportedBytes, long DiscardedBytes);

public sealed partial class Machine
{
    /// <summary>
    /// What the guest's free page reporting has given back to the operating system
    /// (<see cref="MachineConfig.FreePageReporting"/>), or null when the machine offers no balloon.
    /// Reports stays 0 with a kernel built without the <c>virtio_balloon</c> driver.
    /// </summary>
    public FreePageReportingStatistics? FreePageReporting => _engine != null ? (_config.FreePageReporting || _restoredFrom?.Balloon != null ? _engine.Stats().Reporting : null) : _balloon?.Statistics;

    /// <summary>The balloon's discard: gives the host pages of a reported run of free guest pages back.</summary>
    private ulong DiscardFree(ulong addr, ulong length)
    {
        ulong n = _memory.Discard(addr, length);
        // On macOS the discard maps fresh pages there: the virtual machine's mapping follows.
        if (n > 0) (_hv ?? _smp?.AnyHv)?.Remapped(addr, length);
        if (n > 0) _direct?.Discarded(addr, length);
        return n;
    }

    /// <summary>The balloon's state for a snapshot (null without one, or when no driver took it: a kernel without the driver).</summary>
    private MachineSnapshot.BalloonState? SaveBalloon()
    {
        if (_balloon is null || _virtio is null) return null;
        var t = _virtio.Save(_balloon);
        return t.Status == 0 ? null : new MachineSnapshot.BalloonState(t, _balloon.Actual);
    }

    /// <summary>On a restored machine: the snapshot's balloon state back in place.</summary>
    private void RestoreBalloon(MachineSnapshot s)
    {
        if (s.Balloon is not { } b || _balloon is null || _virtio is null) return;
        _virtio.Restore(_balloon, b.Transport);
        _balloon.Actual = b.Actual;
    }
}
