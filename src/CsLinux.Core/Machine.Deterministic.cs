using System.Globalization;

namespace CsLinux;

// Deterministic runs (MachineConfig.Deterministic): the guest's time is virtual, its randomness is
// seeded, and what the host gives it (interrupts, vsock packets) reaches it only at its idles. Which
// idle takes which host event, and what the host sent, are left to the host's timing; a run can
// record both, and a replay hands the recorded packets to the same idles (the host's own are
// dropped), so the guest runs the same instructions in the same order again.
public sealed unsafe partial class Machine
{
    private const string RecordMagic = "cslinux-deterministic";
    private int _vsockVisible;
    private long _idles;
    private StreamWriter? _record;
    private Replayed[]? _replay;
    private readonly Queue<byte[]> _replayed = new();
    private string? _replayDiff;
    private int _replayAt;
    private long _hostRequests, _replayRequests, _hostBytes, _replayBytes, _hostSentAt;
    private ulong? _replayEnd;
    private bool _replayWarned;

    /// <summary>A vsock connection request (virtio_vsock_hdr op 1 at byte 30).</summary>
    private static bool IsVsockRequest(byte[] pkt) => pkt.Length >= 32 && pkt[30] == 1 && pkt[31] == 0;

    /// <summary>Stream bytes a vsock packet carries (an OP_RW's len at byte 24).</summary>
    private static long VsockPayload(byte[] pkt) => pkt.Length >= 32 && pkt[30] == 5 && pkt[31] == 0 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(24)) : 0;

    private sealed record Replayed(long Idle, int Bits, ulong Time, long Reads, ulong Sent, List<byte[]> Packets);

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
            else if (f[0] == "vsock" && events.Count > 0) events[^1].Packets.Add(Convert.FromBase64String(f[1]));
        }
        return [.. events];
    }

    /// <summary>A replay hands the guest recorded packets: the host's are dropped.</summary>
    private bool Replaying => _replay != null;

    /// <summary>
    /// The guest's idle (poll_oneoff with nothing ready) in a deterministic run: the host events of
    /// this idle are delivered, or time skips to <paramref name="waitNs"/> from now (negative: no timer).
    /// </summary>
    internal void DeterministicIdle(int token, long waitNs)
    {
        var det = _det!;
        long idle = _idles++;
        if (_replay != null)
        {
            if (_replayAt < _replay.Length && _replay[_replayAt].Idle == idle)
            {
                var e = _replay[_replayAt++];
                // The guest reached this idle at the same virtual time after as many clock reads as
                // in the recording, or the runs went apart before it.
                if (_replayDiff == null && (e.Time != det.Now || e.Reads != det.Reads || e.Sent != det.SentHash))
                    _replayDiff = $"host event {_replayAt} (idle {idle}) came at time {det.Now} ns after {det.Reads} clock reads with sent-packet hash {det.SentHash:x16}, recorded {e.Time} ns after {e.Reads} with {e.Sent:x16}";
                // The host must be as far as when the run was recorded before the guest answers what
                // it sent: wait until it has asked for as many connections and sent as many bytes
                // (it may split them in other packets), or for a while if it never does.
                foreach (var p in e.Packets)
                {
                    if (IsVsockRequest(p)) _replayRequests++;
                    _replayBytes += VsockPayload(p);
                }
                long since = Environment.TickCount64;
                while (!Exited)
                {
                    long now = Environment.TickCount64;
                    if (Interlocked.Read(ref _hostRequests) >= _replayRequests)
                    {
                        // The bytes can differ a little (a host path or id of another length): a
                        // host that has sent nothing for a while is as far as it goes.
                        if (Interlocked.Read(ref _hostBytes) >= _replayBytes || now - Math.Max(since, Volatile.Read(ref _hostSentAt)) > 300) break;
                    }
                    else if (now - since > 10_000)
                    {
                        if (!_replayWarned) Console.Error.WriteLine($"cslinux: replay: after 10 s the host has made {_hostRequests} vsock connections, the recording {_replayRequests} by host event {_replayAt}; going on");
                        _replayWarned = true;
                        break;
                    }
                    IdleWait(token, 1_000_000);
                }
                lock (_toGuest)
                {
                    foreach (var p in e.Packets) _replayed.Enqueue(p);
                }
                *(int*)(_memory.Base + _irqWord) |= e.Bits;
                return;
            }
            // No host event at this idle in the recording: the timer is reached, or (no timer, a
            // wake with nothing raised) the kernel looks again; after the last event the host stops it.
            if (waitNs >= 0) det.SkipTo(MonotonicNs + (ulong)waitNs);
            else if (_replayAt == _replay.Length) IdleWait(token, 10_000_000);
            // The recording ends where the host stopped the guest: so does the replay, as the host
            // may wait for what the recorded host got and this one did not.
            if (_replayAt == _replay.Length && _replayEnd is { } end && det.Now >= end) Exit(new MachineExit(ExitKind.Stopped));
            return;
        }
        if (Volatile.Read(ref _pendingIrqs) == 0)
        {
            if (waitNs < 0) det.HostWaits++;
            IdleWait(token, waitNs);
        }
        int got = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (got != 0)
        {
            byte[][] shown;
            bool more;
            lock (_toGuest)
            {
                shown = [.. _toGuest.Skip(_vsockVisible)];
                _vsockVisible += shown.Length;
            }
            lock (_toGuest)
            {
                if (_record != null)
                {
                    _record.WriteLine(string.Create(CultureInfo.InvariantCulture, $"idle {idle} {got} {det.Now} {det.Reads} {det.SentHash:x16}"));
                    foreach (var p in shown) _record.WriteLine("vsock " + Convert.ToBase64String(p));
                }
            }
            lock (_toGuest) more = _toGuest.Count > _vsockVisible;
            if (more) Interlocked.Or(ref _pendingIrqs, 1 << IrqVsock);
            *(int*)(_memory.Base + _irqWord) |= got;
            return;
        }
        if (waitNs >= 0) det.SkipTo(MonotonicNs + (ulong)waitNs);
    }

    private void EndDeterministic()
    {
        var det = _det!;
        if (_record != null)
        {
            lock (_toGuest)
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
            Console.Error.WriteLine($"cslinux: deterministic: time {det.Now} ns, clock reads {det.Reads}, idles {_idles}, timer skips {det.Skips} ({det.SkippedNs} ns), host waits {det.HostWaits}");
    }
}
