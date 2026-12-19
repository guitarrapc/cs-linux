using System.Buffers.Binary;
using System.Net;

namespace CsLinux.Net;

internal sealed partial class NetStack
{
    private const byte FlagFin = 1, FlagSyn = 2, FlagRst = 4, FlagPsh = 8, FlagAck = 16;

    /// <summary>Bytes from the guest that wait for the remote before the guest's window closes.</summary>
    private const int ReceiveBuffer = 256 << 10;
    /// <summary>The send ring grows from 64 KiB to 2 MiB while the guest is behind.</summary>
    internal const int SendRingMin = 1 << 16, SendRingMax = 1 << 21;
    /// <summary>A reader paused at <see cref="SendRingMax"/> resumes at this watermark.</summary>
    private const int SendBufferLow = SendRingMax / 2;
    private const int ReadBufSize = 64 << 10;

    private const int RetransmitTimeoutMs = 1000, MaxRetransmitTimeoutMs = 8000, MaxRetries = 8;
    /// <summary>The guest's TCP connections, so that it cannot use up the host's sockets; one more is reset.</summary>
    private const int MaxConnections = 1024;
    /// <summary>The segment size the guest is told to send.</summary>
    internal const int OwnMss = 1460;

    private enum TcpState : byte { Connecting, SynReceived, Established, Closed }

    /// <summary>Sequence numbers wrap: they are compared by their signed difference.</summary>
    private static int SeqDiff(uint a, uint b) => (int)(a - b);

    /// <summary>A ring buffer whose capacity doubles up to <see cref="SendRingMax"/>; released once drained.</summary>
    internal sealed class SendRing
    {
        private byte[]? _buf;
        private int _head;
        public int Size;

        /// <summary>The buffer's length (0: released) and where its bytes start, for the tests.</summary>
        internal int Capacity => _buf?.Length ?? 0;
        internal int Head => _head;

        internal void Grow(int need)
        {
            int cap = _buf?.Length ?? 0;
            int newCap = cap == 0 ? SendRingMin : cap;
            while (newCap - Size < need && newCap < SendRingMax) newCap *= 2;
            if (newCap == cap) return;
            var nbuf = new byte[newCap];
            if (Size > 0) CopyAt(nbuf.AsSpan(0, Size), 0);
            _buf = nbuf;
            _head = 0;
        }

        public void Release()
        {
            _buf = null;
            _head = Size = 0;
        }

        /// <summary>Appends as much of <paramref name="p"/> as fits and returns how much.</summary>
        public int Write(ReadOnlySpan<byte> p)
        {
            if (p.IsEmpty) return 0;
            if (_buf == null || _buf.Length - Size < p.Length) Grow(p.Length);
            int free = _buf!.Length - Size;
            if (free <= 0) return 0;
            int n = Math.Min(p.Length, free);
            int mask = _buf.Length - 1;
            int tail = (_head + Size) & mask;
            int first = Math.Min(n, _buf.Length - tail);
            p[..first].CopyTo(_buf.AsSpan(tail));
            if (first < n) p[first..n].CopyTo(_buf);
            Size += n;
            return n;
        }

        public void Discard(int n)
        {
            Size -= n;
            _head = Size == 0 ? 0 : (_head + n) & (_buf!.Length - 1);
        }

        public void CopyAt(Span<byte> dst, int off)
        {
            int mask = _buf!.Length - 1;
            int pos = (_head + off) & mask;
            int n = Math.Min(dst.Length, _buf.Length - pos);
            _buf.AsSpan(pos, n).CopyTo(dst);
            if (n < dst.Length) _buf.AsSpan(0, dst.Length - n).CopyTo(dst[n..]);
        }
    }

    /// <summary>Wakes one waiter; extra wakes are dropped (the waiter checks its condition again).</summary>
    private static void Signal(SemaphoreSlim s)
    {
        try
        {
            if (s.CurrentCount == 0) s.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void TcpInput(ReadOnlySpan<byte> seg, uint dst)
    {
        if (seg.Length < 20) return;
        int headerLen = (seg[12] >> 4) * 4;
        if (headerLen < 20 || headerLen > seg.Length) return;
        ushort srcPort = BinaryPrimitives.ReadUInt16BigEndian(seg);
        ushort dstPort = BinaryPrimitives.ReadUInt16BigEndian(seg[2..]);
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(seg[4..]);
        uint ack = BinaryPrimitives.ReadUInt32BigEndian(seg[8..]);
        byte flags = seg[13];
        ushort window = BinaryPrimitives.ReadUInt16BigEndian(seg[14..]);
        var payload = seg[headerLen..];
        var key = new FlowKey(srcPort, dst, dstPort);
        _tcp.TryGetValue(key, out var c);

        if ((flags & (FlagSyn | FlagAck)) == FlagSyn)
        {
            if (c != null && c.Irs == seq)
            {
                c.Input(flags, seq, ack, window, payload);
                return;
            }
            c?.Close();
            int mss = 536;
            byte wscale = 0;
            bool scaled = false;
            for (int i = 20; i < headerLen;)
            {
                byte kind = seg[i];
                if (kind == 0) break;
                if (kind == 1)
                {
                    i++;
                    continue;
                }
                if (i + 1 >= headerLen) break;
                int size = seg[i + 1];
                if (kind == 2 && i + 4 <= headerLen) mss = BinaryPrimitives.ReadUInt16BigEndian(seg[(i + 2)..]);
                if (kind == 3 && i + 3 <= headerLen)
                {
                    wscale = Math.Min(seg[i + 2], (byte)14);
                    scaled = true;
                }
                i += Math.Max(2, size);
            }
            c = new TcpConn(this, key, seq, (uint)Random.Shared.NextInt64(0, 1L << 32), Math.Min(Math.Max(mss, 64), OwnMss), wscale, scaled ? (byte)4 : (byte)0, window);
            var addr = Remote(dst);
            if (addr == null || _tcp.Count >= MaxConnections)
            {
                SendTcp(key, 0, c.RcvNxt, FlagRst | FlagAck, 0, [], null, 0, 0);
                return;
            }
            _tcp[key] = c;
            var to = new IPEndPoint(addr, dstPort);
            var conn = c;
            Task.Run(() => conn.DialAsync(to));
            return;
        }
        if (c != null)
        {
            c.Input(flags, seq, ack, window, payload);
            return;
        }
        if ((flags & FlagRst) != 0) return;
        // No such connection: reset.
        if ((flags & FlagAck) != 0)
        {
            SendTcp(key, ack, 0, FlagRst, 0, [], null, 0, 0);
            return;
        }
        uint next = seq + (uint)payload.Length;
        if ((flags & FlagFin) != 0) next++;
        SendTcp(key, 0, next, FlagRst | FlagAck, 0, [], null, 0, 0);
    }

    /// <summary>Sends the guest one segment, with <paramref name="size"/> bytes of the ring from <paramref name="off"/>. _mu is held.</summary>
    private void SendTcp(FlowKey key, uint seq, uint ack, byte flags, ushort window, ReadOnlySpan<byte> opts, SendRing? ring, int off, int size)
    {
        int headerLen = 20 + opts.Length;
        var f = Frame(_guestMac, key.IP, GuestIP, ProtoTcp, headerLen + size);
        var p = f.AsSpan(34);
        BinaryPrimitives.WriteUInt16BigEndian(p, key.Port);
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], key.GuestPort);
        BinaryPrimitives.WriteUInt32BigEndian(p[4..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(p[8..], (flags & FlagAck) != 0 ? ack : 0);
        p[12] = (byte)(headerLen / 4 << 4);
        p[13] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(p[14..], window);
        opts.CopyTo(p[20..]);
        if (size > 0) ring!.CopyAt(p.Slice(headerLen, size), off);
        BinaryPrimitives.WriteUInt16BigEndian(p[16..], TransportSum(p, key.IP, GuestIP, ProtoTcp));
        Emit(f);
    }

    /// <summary>One connection of the guest, terminated here and carried on by the backend. Guarded by the stack's _mu.</summary>
    private sealed class TcpConn
    {
        private readonly NetStack _s;
        private readonly FlowKey _key;
        private TcpState _state = TcpState.Connecting;
        /// <summary>Wakes the remote reader (room in the send ring) and the remote writer (bytes from the guest).</summary>
        private readonly SemaphoreSlim _readSignal = new(0, 1), _writeSignal = new(0, 1);
        private readonly CancellationTokenSource _cts;
        private INetConn? _conn;

        // Receiving from the guest.
        public readonly uint Irs;
        public uint RcvNxt;
        private readonly byte _rcvWS;
        private int _lastWnd;
        private List<byte[]> _toHost = [];
        /// <summary>Bytes in _toHost and being written.</summary>
        private int _buffered;
        private bool _guestFin;

        // Sending to the guest: the ring holds the bytes from _sndUna on, in flight then unsent.
        private readonly uint _iss;
        private uint _sndUna, _sndNxt;
        /// <summary>The right edge of the guest's window.</summary>
        private uint _sndWL;
        internal uint SndWL => _sndWL;
        internal SendRing SendQueue => _sendq;
        private readonly byte _sndWS;
        private readonly int _mss;
        private readonly SendRing _sendq = new();
        private bool _remoteEof, _finSent;

        private int _rto = RetransmitTimeoutMs;
        private int _retries;
        private Timer? _timer;
        private bool _timerActive;
        private long _timerDeadline;

        public TcpConn(NetStack s, FlowKey key, uint irs, uint iss, int mss, byte sndWS, byte rcvWS, ushort window)
        {
            _s = s;
            _key = key;
            Irs = irs;
            RcvNxt = irs + 1;
            _iss = _sndUna = _sndNxt = iss;
            _mss = mss;
            _sndWS = sndWS;
            _rcvWS = rcvWS;
            _sndWL = iss + 1 + window;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(s._cts.Token);
        }

        /// <summary>Connects to the remote, then answers the guest's SYN.</summary>
        public async Task DialAsync(IPEndPoint to)
        {
            INetConn? conn = null;
            try
            {
                conn = await _s._backend.DialTcpAsync(to, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            lock (_s._mu)
            {
                if (_state != TcpState.Connecting)
                {
                    conn?.Dispose();
                    return;
                }
                if (conn == null)
                {
                    // Refused, unreachable or denied: the guest's connect fails.
                    _s.SendTcp(_key, 0, RcvNxt, FlagRst | FlagAck, 0, [], null, 0, 0);
                    Close();
                    return;
                }
                _conn = conn;
                _state = TcpState.SynReceived;
                SynAck();
            }
            _ = Task.Run(ReadRemoteAsync);
            _ = Task.Run(WriteRemoteAsync);
        }

        private ushort Window() => (ushort)Math.Min(Math.Max(0, ReceiveBuffer - _buffered) >> _rcvWS, 0xffff);

        /// <summary>Sends one segment with <paramref name="size"/> bytes of the ring from <paramref name="seq"/> on.</summary>
        private void Send(byte flags, uint seq, int size, ReadOnlySpan<byte> opts)
        {
            ushort wnd = Window();
            _lastWnd = wnd << _rcvWS;
            int off = size > 0 ? SeqDiff(seq, _sndUna) : 0;
            _s.SendTcp(_key, seq, RcvNxt, flags, wnd, opts, _sendq, off, size);
        }

        private void Ack() => Send(FlagAck, _sndNxt, 0, []);

        private void SynAck()
        {
            Span<byte> opts = [2, 4, OwnMss >> 8, OwnMss & 0xff, 1, 3, 3, _rcvWS];
            Send(FlagSyn | FlagAck, _iss, 0, _sndWS != 0 || _rcvWS != 0 ? opts : opts[..4]);
            _sndNxt = _iss + 1;
            ArmTimer();
        }

        /// <summary>Bytes of the ring that were sent and are not acknowledged.</summary>
        private int InFlight() => SeqDiff(_sndNxt, _sndUna) - (_finSent ? 1 : 0);

        /// <summary>Sends what the guest's window allows, then FIN if it is due.</summary>
        private void Flush()
        {
            if (_state != TcpState.Established) return;
            _s._batching++;
            bool sent = false;
            try
            {
                while (true)
                {
                    int unsent = _sendq.Size - InFlight();
                    int room = SeqDiff(_sndWL, _sndNxt);
                    if (unsent <= 0 || room <= 0 || _finSent) break;
                    int n = Math.Min(Math.Min(unsent, room), _mss);
                    byte flags = FlagAck;
                    if (n == unsent || n == room) flags |= FlagPsh;
                    Send(flags, _sndNxt, n, []);
                    _sndNxt += (uint)n;
                    sent = true;
                }
                if (_remoteEof && !_finSent && InFlight() == _sendq.Size)
                {
                    Send(FlagFin | FlagAck, _sndNxt, 0, []);
                    _sndNxt++;
                    _finSent = true;
                    sent = true;
                }
            }
            finally
            {
                _s._batching--;
                _s.FlushOutput();
            }
            if (sent || (_sendq.Size > 0 && SeqDiff(_sndWL, _sndNxt) <= 0)) ArmTimer();
        }

        private void ArmTimer()
        {
            if (!_timerActive) RestartTimer();
        }

        /// <summary>Starts or restarts the retransmission timer from now (RFC 6298 section 5.3).</summary>
        private void RestartTimer()
        {
            _timerActive = true;
            _timerDeadline = Environment.TickCount64 + _rto;
            _timer ??= new Timer(_ =>
            {
                lock (_s._mu)
                {
                    if (!_timerActive || Environment.TickCount64 < _timerDeadline) return;
                    _timerActive = false;
                    OnTimer();
                }
            });
            _timer.Change(_rto, Timeout.Infinite);
        }

        private void ClearTimer()
        {
            if (!_timerActive) return;
            _timerActive = false;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private void OnTimer()
        {
            if (_state == TcpState.Closed) return;
            if (++_retries > MaxRetries)
            {
                // The guest does not answer.
                Send(FlagRst | FlagAck, _sndNxt, 0, []);
                Close();
                return;
            }
            _rto = Math.Min(_rto * 2, MaxRetransmitTimeoutMs);
            if (_state == TcpState.SynReceived)
            {
                _sndNxt = _iss;
                SynAck();
            }
            else if (SeqDiff(_sndNxt, _sndUna) > 0)
            {
                // Go back N: happens only when the guest dropped frames, under memory pressure.
                _sndNxt = _sndUna;
                _finSent = false;
                Flush();
            }
            else if (_sendq.Size > 0)
            {
                // A zero window probe: a segment outside the window makes the guest acknowledge.
                Send(FlagAck, _sndUna - 1, 0, []);
                ArmTimer();
            }
        }

        /// <summary>Forgets the connection and ends its tasks; sends nothing.</summary>
        public void Close()
        {
            if (_state == TcpState.Closed) return;
            _state = TcpState.Closed;
            ClearTimer();
            _timer?.Dispose();
            if (_s._tcp.TryGetValue(_key, out var c) && c == this) _s._tcp.Remove(_key);
            _cts.Cancel();
            _conn?.Dispose();
            _sendq.Release();
            Signal(_readSignal);
            Signal(_writeSignal);
        }

        /// <summary>Ends the connection for both sides.</summary>
        private void Reset()
        {
            if (_state == TcpState.Closed) return;
            Send(FlagRst | FlagAck, _sndNxt, 0, []);
            Close();
        }

        /// <summary>Takes one segment of the guest.</summary>
        public void Input(byte flags, uint seq, uint ack, ushort window, ReadOnlySpan<byte> payload)
        {
            if ((flags & FlagRst) != 0)
            {
                Close();
                return;
            }
            if ((flags & FlagSyn) != 0)
            {
                // A SYN again: answered again once there is an answer.
                if (_state == TcpState.SynReceived)
                {
                    _sndNxt = _iss;
                    ClearTimer();
                    SynAck();
                }
                return;
            }
            if ((flags & FlagAck) == 0 || _state == TcpState.Connecting) return;

            if (SeqDiff(_sndUna, ack) < 0 && SeqDiff(ack, _sndNxt) <= 0)
            {
                int n = SeqDiff(ack, _sndUna);
                if (_state == TcpState.SynReceived)
                {
                    _state = TcpState.Established;
                    n--;
                }
                if (_finSent && ack == _sndNxt) n--;
                if (n > 0)
                {
                    _sendq.Discard(n);
                    if (_sendq.Size == 0) _sendq.Release();
                    if (_sendq.Size <= SendBufferLow) Signal(_readSignal);
                }
                _sndUna = ack;
                _retries = 0;
                _rto = RetransmitTimeoutMs;
                if (_sndUna != _sndNxt) RestartTimer();
                else ClearTimer();
            }
            if (_state == TcpState.SynReceived)
            {
                // An ACK of anything but the SYN-ACK is answered with a reset at its number
                // (RFC 9293 3.10.7.4); the handshake stays where it was.
                Send(FlagRst, ack, 0, []);
                return;
            }
            if (SeqDiff(_sndUna, ack) <= 0 && SeqDiff(ack, _sndNxt) <= 0) _sndWL = ack + ((uint)window << _sndWS);
            if (_sndUna == _sndNxt) _retries = 0; // a window probe was answered

            // Data and FIN, in order only: anything else gets the same acknowledgment again.
            bool fin = (flags & FlagFin) != 0;
            bool needAck = false;
            if (payload.Length > 0 || fin)
            {
                int skip = SeqDiff(RcvNxt, seq);
                int size = payload.Length + (fin ? 1 : 0);
                if (skip < 0 || skip >= size)
                {
                    Ack();
                    return;
                }
                var data = payload[Math.Min(skip, payload.Length)..];
                if (data.Length > 0 && !_guestFin)
                {
                    _toHost.Add(data.ToArray());
                    _buffered += data.Length;
                    RcvNxt += (uint)data.Length;
                }
                if (fin && !_guestFin)
                {
                    _guestFin = true;
                    RcvNxt++;
                }
                Signal(_writeSignal);
                needAck = true;
            }
            uint before = _sndNxt;
            Flush();
            if (needAck && _sndNxt == before) Ack();
            Finish();
        }

        /// <summary>Forgets a connection both sides have ended, once everything was acknowledged and written.</summary>
        private void Finish()
        {
            if (_guestFin && _finSent && _sndUna == _sndNxt && _buffered == 0) Close();
        }

        /// <summary>Queues what the remote sends for the guest, waiting while the guest is behind.</summary>
        private async Task ReadRemoteAsync()
        {
            var buf = new byte[ReadBufSize];
            while (true)
            {
                int n = 0;
                Exception? err = null;
                try
                {
                    n = await _conn!.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    err = e;
                }
                int off = 0;
                while (true)
                {
                    lock (_s._mu)
                    {
                        if (_state == TcpState.Closed) return;
                        while (off < n && _sendq.Size < SendRingMax)
                        {
                            off += _sendq.Write(buf.AsSpan(off, n - off));
                            Flush();
                        }
                        if (off == n)
                        {
                            if (err != null)
                            {
                                Reset();
                                return;
                            }
                            if (n == 0)
                            {
                                // The remote finished sending: the guest reads what came and then the end.
                                _remoteEof = true;
                                Flush();
                                return;
                            }
                            if (_sendq.Size < SendRingMax) break;
                        }
                    }
                    await _readSignal.WaitAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>Writes the guest's bytes to the remote, and opens the guest's window again as they go.</summary>
        private async Task WriteRemoteAsync()
        {
            while (true)
            {
                List<byte[]>? batch = null;
                bool shutdown = false;
                lock (_s._mu)
                {
                    if (_state == TcpState.Closed) return;
                    if (_toHost.Count > 0)
                    {
                        batch = _toHost;
                        _toHost = [];
                    }
                    else if (_guestFin)
                    {
                        shutdown = true;
                    }
                }
                if (shutdown)
                {
                    // The guest finished sending; the reading goes on until the remote ends too.
                    try
                    {
                        _conn!.ShutdownWrite();
                    }
                    catch (Exception)
                    {
                        // The connection ends as the remote ends it, which the reading sees.
                    }
                    return;
                }
                if (batch == null)
                {
                    await _writeSignal.WaitAsync().ConfigureAwait(false);
                    continue;
                }
                int written = 0;
                bool failed = false;
                foreach (var b in batch)
                {
                    try
                    {
                        await _conn!.WriteAsync(b, _cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        failed = true;
                        break;
                    }
                    written += b.Length;
                }
                lock (_s._mu)
                {
                    if (_state == TcpState.Closed) return;
                    if (failed)
                    {
                        Reset();
                        return;
                    }
                    _buffered -= written;
                    if (_state == TcpState.Established && _lastWnd < ReceiveBuffer / 2) Ack();
                    Finish();
                }
            }
        }
    }
}
