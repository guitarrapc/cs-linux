using System.Globalization;

namespace CsLinux;

// Deterministic runs (MachineConfig.Deterministic): the guest's time is virtual, its randomness is
// seeded, and what the host gives it (interrupts, vsock packets, network frames, console and
// display input) reaches it only at its idles. Which idle takes which host event, and what the host
// sent, are left to the host's timing; a run can record both, and a replay hands the recorded items
// to the same idles (the host's own are dropped), so the guest runs the same instructions in the
// same order again.
public sealed unsafe partial class Machine
{
    private const string RecordMagic = "cslinux-deterministic";
    private long _idles;
    private StreamWriter? _record;
    private Replayed[]? _replay;
    private string? _replayDiff;
    private int _replayAt;
    private long _hostRequests, _replayRequests, _hostBytes, _replayBytes, _hostSentAt;
    private bool _replayWarned;
    private ulong? _replayEnd;
    private readonly List<(HostChannel Channel, byte[] Data)> _held = [];

    /// <summary>What the host hands a deterministic guest, held until its idle.</summary>
    internal enum HostChannel { Vsock, Net, Stdin, Input }

    private sealed record Replayed(long Idle, int Bits, ulong Time, long Reads, ulong Sent, List<(HostChannel Channel, byte[] Data)> Items);

    /// <summary>A vsock connection request (virtio_vsock_hdr op 1 at byte 30).</summary>
    private static bool IsVsockRequest(byte[] pkt) => pkt.Length >= 32 && pkt[30] == 1 && pkt[31] == 0;

    /// <summary>Stream bytes a vsock packet carries (an OP_RW's len at byte 24).</summary>
    private static long VsockPayload(byte[] pkt) => pkt.Length >= 32 && pkt[30] == 5 && pkt[31] == 0 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(24)) : 0;

    /// <summary>Bytes of an item the host's progress is measured in (vsock stream bytes, network frames).</summary>
    private static long HostProgress(HostChannel channel, byte[] data) => channel switch
    {
        HostChannel.Vsock => VsockPayload(data),
        HostChannel.Net => data.Length,
        _ => 0,
    };

    private void StartDeterministic()
    {
        string? record = Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC_RECORD") ?? _config.DeterministicRecord;
        string? replay = Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC_REPLAY") ?? _config.DeterministicReplay;
        if (replay != null) _replay = ReadRecording(replay);
        if (record != null)
        {
            _record = new StreamWriter(File.Create(record)) { AutoFlush = false };
            _record.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{RecordMagic} 1 seed {_det!.Seed} step {_det.StepNs}"));
        }
    }

    private Replayed[] ReadRecording(string path)
    {
        var events = new List<Replayed>();
        _replayEnd = null;
        bool first = true;
        foreach (string line in File.ReadLines(path))
        {
            string[] f = line.Split(' ');
            if (first)
            {
                first = false;
                if (f.Length < 6 || f[0] != RecordMagic || f[1] != "1") throw new InvalidDataException($"{path} is not a cslinux recording");
                if (ulong.Parse(f[3], CultureInfo.InvariantCulture) != _det!.Seed || ulong.Parse(f[5], CultureInfo.InvariantCulture) != _det.StepNs)
                    Console.Error.WriteLine($"cslinux: replay: {path} was recorded with seed {f[3]} step {f[5]}, this run has seed {_det!.Seed} step {_det.StepNs}");
                continue;
            }
            if (f[0] == "idle")
                events.Add(new Replayed(long.Parse(f[1], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture),
                    ulong.Parse(f[3], CultureInfo.InvariantCulture), long.Parse(f[4], CultureInfo.InvariantCulture), ulong.Parse(f[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture), []));
            else if (f[0] == "end") _replayEnd = ulong.Parse(f[1], CultureInfo.InvariantCulture);
            else if (events.Count > 0 && f.Length == 2 && Enum.TryParse<HostChannel>(f[0], ignoreCase: true, out var ch))
                events[^1].Items.Add((ch, Convert.FromBase64String(f[1])));
        }
        return [.. events];
    }

    /// <summary>
    /// In a deterministic run, keeps what the host gives the guest for the guest's next idle (or,
    /// in a replay, drops it: the guest gets the recorded items) and returns true.
    /// </summary>
    internal bool Hold(HostChannel channel, byte[] data)
    {
        if (_det == null) return false;
        if (_replay != null)
        {
            if (channel == HostChannel.Vsock && IsVsockRequest(data)) Interlocked.Increment(ref _hostRequests);
            Interlocked.Add(ref _hostBytes, HostProgress(channel, data));
            Volatile.Write(ref _hostSentAt, Environment.TickCount64);
        }
        else lock (_held) _held.Add((channel, data));
        WakeIdle();
        return true;
    }

    /// <summary>Hands the guest an item held for its idle, as the host would have at once.</summary>
    private void Release(HostChannel channel, byte[] data)
    {
        switch (channel)
        {
            case HostChannel.Vsock: ReleaseVsock(data); break;
            case HostChannel.Net: ReleaseFrames([data]); break;
            case HostChannel.Stdin: ReleaseInput(data); break;
            case HostChannel.Input: _display?.Release(data); break;
        }
    }

    /// <summary>
    /// CPU 0's idle (poll_oneoff with nothing ready) in a deterministic run: on one CPU, the machine
    /// is idle (<see cref="MachineIdle"/>); with more, CPU 0 waits on its word of interrupts until
    /// every CPU waits (<see cref="DeterministicSmp"/>).
    /// </summary>
    internal void DeterministicIdle(int token, long waitNs)
    {
        if (_detSmp != null)
        {
            _detSmp.CpuIdle(waitNs);
            return;
        }
        MachineIdle(waitNs < 0 ? ulong.MaxValue : MonotonicNs + (ulong)waitNs, ns => IdleWait(token, ns));
    }

    /// <summary>
    /// The whole machine is idle until <paramref name="deadline"/> (virtual ns; MaxValue: none): the
    /// host events of this idle go to CPU 0 (true), or time skips to the deadline (false).
    /// <paramref name="realWait"/> waits for the host up to the nanoseconds it is given (negative: no limit).
    /// </summary>
    internal bool MachineIdle(ulong deadline, Action<long> realWait)
    {
        var det = _det!;
        long idle = _idles++;
        long waitNs = deadline == ulong.MaxValue ? -1 : (long)Math.Min(deadline - Math.Min(deadline, MonotonicNs), long.MaxValue);
        int* word = (int*)(_memory.Base + _irqWord);
        if (_replay != null)
        {
            if (_replayAt < _replay.Length && _replay[_replayAt].Idle == idle)
            {
                var e = _replay[_replayAt++];
                // The guest reached this idle at the same virtual time after as many clock reads as
                // in the recording, having sent the same, or the runs went apart before it.
                if (_replayDiff == null && (e.Time != det.Now || e.Reads != det.Reads || e.Sent != det.SentHash))
                    _replayDiff = $"host event {_replayAt} (idle {idle}) came at time {det.Now} ns after {det.Reads} clock reads with sent-packet hash {det.SentHash:x16}, recorded {e.Time} ns after {e.Reads} with {e.Sent:x16}";
                WaitForHost(realWait, e);
                foreach (var (ch, data) in e.Items) Release(ch, data);
                // Exactly the recorded interrupts: those the releases and the host raised are dropped.
                Interlocked.Exchange(ref _pendingIrqs, 0);
                Interlocked.Or(ref *word, e.Bits);
                return true;
            }
            // No host event at this idle in the recording: the timer is reached, or (no timer, a
            // wake with nothing raised) the kernel looks again.
            if (deadline != ulong.MaxValue) det.SkipTo(deadline);
            else if (_replayAt == _replay.Length) realWait(10_000_000);
            // The recording ends where the host stopped the guest: so does the replay, as the host
            // may wait for what the recorded host got and this one did not.
            if (_replayAt == _replay.Length && _replayEnd is { } end && det.Now >= end) Exit(new MachineExit(ExitKind.Stopped));
            return false;
        }
        bool any;
        lock (_held) any = _held.Count > 0;
        if (!any && Volatile.Read(ref _pendingIrqs) == 0)
        {
            if (waitNs < 0) det.HostWaits++;
            realWait(waitNs);
        }
        (HostChannel, byte[])[] items;
        lock (_held)
        {
            items = [.. _held];
            _held.Clear();
        }
        foreach (var (ch, data) in items) Release(ch, data);
        int got = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (got != 0 || items.Length > 0)
        {
            lock (_held)
            {
                if (_record != null)
                {
                    _record.WriteLine(string.Create(CultureInfo.InvariantCulture, $"idle {idle} {got} {det.Now} {det.Reads} {det.SentHash:x16}"));
                    foreach (var (ch, data) in items) _record.WriteLine(ch.ToString().ToLowerInvariant() + " " + Convert.ToBase64String(data));
                }
            }
            Interlocked.Or(ref *word, got);
            return true;
        }
        if (deadline != ulong.MaxValue) det.SkipTo(deadline);
        return false;
    }

    /// <summary>
    /// Before the guest answers what the host sent in the recording, this host must be as far:
    /// as many vsock connections asked for, and as many bytes sent (it may split them otherwise,
    /// or send a few bytes less, as a path of another length) or quiet for a while.
    /// </summary>
    private void WaitForHost(Action<long> realWait, Replayed e)
    {
        foreach (var (ch, data) in e.Items)
        {
            if (ch == HostChannel.Vsock && IsVsockRequest(data)) _replayRequests++;
            _replayBytes += HostProgress(ch, data);
        }
        long since = Environment.TickCount64;
        while (!Exited)
        {
            long now = Environment.TickCount64;
            if (Interlocked.Read(ref _hostRequests) >= _replayRequests)
            {
                if (Interlocked.Read(ref _hostBytes) >= _replayBytes || now - Math.Max(since, Volatile.Read(ref _hostSentAt)) > 300) return;
            }
            else if (now - since > 10_000)
            {
                if (!_replayWarned) Console.Error.WriteLine($"cslinux: replay: after 10 s the host has made {_hostRequests} vsock connections, the recording {_replayRequests} by host event {_replayAt}; going on");
                _replayWarned = true;
                return;
            }
            realWait(1_000_000);
        }
    }

    private void EndDeterministic()
    {
        var det = _det!;
        lock (_held)
        {
            if (_record != null)
            {
                _record.WriteLine(string.Create(CultureInfo.InvariantCulture, $"end {det.Now} {det.Reads}"));
                _record.Dispose();
                _record = null;
            }
        }
        if (_replay != null)
        {
            // What the guest does after the last host event (until the host stops it) is not compared.
            Console.Error.WriteLine(_replayDiff != null ? $"cslinux: replay: the run differs from the recording: {_replayDiff}"
                : _replayAt < _replay.Length ? $"cslinux: replay: the run stopped at host event {_replayAt} of {_replay.Length}, the same as the recording up to there"
                : $"cslinux: replay: same run as the recording ({_replay.Length} host events at the same virtual times, clock reads and guest output)");
        }
        if (Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC_TRACE") == "1")
            Console.Error.WriteLine($"cslinux: deterministic: time {det.Now} ns, clock reads {det.Reads}, idles {_idles}, timer skips {det.Skips} ({det.SkippedNs} ns), host waits {det.HostWaits}" + (_detSmp != null ? $", baton passes {_detSmp.Passes}" : ""));
    }
}
