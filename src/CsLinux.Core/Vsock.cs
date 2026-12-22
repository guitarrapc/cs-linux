using System.Buffers.Binary;

namespace CsLinux;

/// <summary>Why a vsock connection failed.</summary>
public sealed class VsockException(string message) : IOException(message)
{
    internal static VsockException Refused() => new("vsock: connection refused");
    internal static VsockException Reset() => new("vsock: connection reset");
    internal static VsockException Closed() => new("vsock: closed");
    internal static VsockException PeerClosedReceive() => new("vsock: peer closed its receiving side");

    /// <summary>The guest answered a connection request with a reset: nothing listens on the port.</summary>
    public bool IsRefused => Message == "vsock: connection refused";
    /// <summary>The host side, or the machine, was closed.</summary>
    public bool IsClosed => Message == "vsock: closed";
}

/// <summary>
/// The host's end of AF_VSOCK, as the kernel's driver sees it: stream connections over
/// virtio-vsock packets (a 44-byte header, then the payload), with credit flow control,
/// shutdown and reset. It knows nothing about the kernel: it is given the guest's packets and a
/// function that queues a packet for the guest. The host is CID 2.
/// </summary>
/// <remarks>A port of go-linux's internal/vsock.</remarks>
internal sealed class VsockHost(Action<byte[]> deliver)
{
    public const ulong HostCid = 2;
    public const int HeaderSize = 44;

    internal const ushort TypeStream = 1;
    internal const ushort OpRequest = 1, OpResponse = 2, OpReset = 3, OpShutdown = 4, OpReadWrite = 5, OpCreditUpdate = 6, OpCreditRequest = 7;
    internal const uint ShutdownReceive = 1, ShutdownSend = 2;
    /// <summary>Bytes of a connection the host buffers for its reader: the credit the guest is given.</summary>
    internal const int ReceiveWindow = 256 << 10;
    private const int DefaultMaxPayload = 4096, MaxPayloadLimit = 64 << 10;
    internal const uint FirstHostPort = 49152;
    /// <summary>How long the guest gets to answer a full shutdown with a reset (Linux's VSOCK_CLOSE_TIMEOUT).</summary>
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(8);

    private readonly object _lock = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>The connections by <see cref="Key"/>: a ulong, not a tuple, so that an app under the JIT has the dictionary's code precompiled.</summary>
    private readonly Dictionary<ulong, VsockConnection> _conns = [];
    private readonly Dictionary<uint, Action<VsockConnection>> _listeners = [];
    private ulong _guestCid;
    private int _maxPayload = DefaultMaxPayload;
    private uint _nextPort = FirstHostPort;
    private bool _closed;

    internal Action<byte[]> Deliver => deliver;

    /// <summary>Where the guest's packets come from when its engine is another process; null when the guest hands them over itself.</summary>
    internal Sandbox.MessagePump? Pump { get; set; }

    /// <summary>Takes a guest's packet from <see cref="Pump"/> for a thread that waits on a connection; other messages are the reader thread's.</summary>
    internal bool TakePacket(uint op, ReadOnlySpan<byte> body)
    {
        if (op != Sandbox.EngineWire.GuestPacket || body.Length > Sandbox.EngineWire.MaxPacket) return false;
        HandlePacket(body);
        return true;
    }

    /// <summary>Whether a packet handled since the last call was for a thread that waits on its connection without reading <see cref="Pump"/>. Only the thread that reads the pump uses it.</summary>
    internal bool TakeWokeBlocked()
    {
        bool woke = WokeBlocked;
        WokeBlocked = false;
        return woke;
    }

    internal bool WokeBlocked;

    internal Sandbox.MessagePump.Handler PacketTaker => field ??= TakePacket;

    /// <summary>What the kernel's driver announced at its start, and the port the host connects from next, for a snapshot.</summary>
    public (bool Ready, ulong GuestCid, int MaxPacket, uint NextPort) Announced()
    {
        lock (_lock) return (_ready.Task.IsCompleted && !_closed, _guestCid, _maxPayload + HeaderSize, _nextPort);
    }

    /// <summary>
    /// Has a restored machine's host connect from the port the saved one's would have: the guest may still
    /// hold connections of the saved machine, and what it then sends as it closes them must not reach a new
    /// connection of the same ports. 0 (a snapshot that does not say) leaves the first port.
    /// </summary>
    public void ContinuePorts(uint next)
    {
        lock (_lock) _nextPort = Math.Max(next, FirstHostPort);
    }

    /// <summary>Records what the kernel's driver announced at its start.</summary>
    public void GuestReady(ulong guestCid, int maxPacket)
    {
        lock (_lock)
        {
            _guestCid = guestCid;
            if (maxPacket - HeaderSize is > 0 and var payload) _maxPayload = Math.Min(payload, MaxPayloadLimit);
        }
        _ready.TrySetResult();
    }

    /// <summary>Resets every connection and refuses new ones.</summary>
    public void Close()
    {
        VsockConnection[] conns;
        lock (_lock)
        {
            conns = [.. _conns.Values];
            _conns.Clear();
            _listeners.Clear();
            _closed = true;
        }
        _ready.TrySetResult();
        foreach (var c in conns) c.Fail(VsockException.Closed());
    }

    /// <summary>Connects to a port the guest listens on, once the kernel's driver is up.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    public async Task<VsockConnection> DialAsync(uint guestPort, CancellationToken ct)
    {
        await _ready.Task.WaitAsync(ct).ConfigureAwait(false);
        VsockConnection c;
        lock (_lock)
        {
            if (_closed) throw VsockException.Closed();
            uint hostPort;
            do
            {
                hostPort = _nextPort;
                _nextPort = _nextPort == uint.MaxValue ? FirstHostPort : _nextPort + 1;
            } while (_conns.ContainsKey(Key(hostPort, guestPort)));
            c = new VsockConnection(this, hostPort, guestPort, _guestCid, _maxPayload, connected: false, 0, 0);
            _conns[Key(hostPort, guestPort)] = c;
        }
        c.SendRequest();
        try
        {
            await c.Established.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            c.Reset();
            throw;
        }
        return c;
    }

    /// <summary>Takes the guest's connections to a host port; accept runs on the thread pool.</summary>
    public IDisposable Listen(uint port, Action<VsockConnection> accept)
    {
        lock (_lock)
        {
            if (_closed) throw VsockException.Closed();
            if (!_listeners.TryAdd(port, accept)) throw new InvalidOperationException($"vsock: port {port} in use");
        }
        return new Unlisten(this, port);
    }

    private sealed class Unlisten(VsockHost host, uint port) : IDisposable
    {
        public void Dispose()
        {
            lock (host._lock) host._listeners.Remove(port);
        }
    }

    private static ulong Key(uint hostPort, uint guestPort) => (ulong)hostPort << 32 | guestPort;

    internal void Forget(VsockConnection c)
    {
        lock (_lock)
        {
            if (_conns.TryGetValue(Key(c.HostPort, c.GuestPort), out var known) && known == c)
                _conns.Remove(Key(c.HostPort, c.GuestPort));
        }
    }

    /// <summary>Takes one packet the guest sent. It does not block and does not keep the buffer.</summary>
    public void HandlePacket(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < HeaderSize) return;
        var h = Header.Decode(pkt);
        var payload = pkt[HeaderSize..];
        if (h.Length > (uint)payload.Length) return;
        payload = payload[..(int)h.Length];

        VsockConnection? c;
        Action<VsockConnection>? accept = null;
        ulong guestCid;
        lock (_lock)
        {
            ulong key = Key(h.DstPort, h.SrcPort);
            _conns.TryGetValue(key, out c);
            guestCid = _guestCid;
            if (c is null && h.Type == TypeStream && h.Op == OpRequest && _listeners.TryGetValue(h.DstPort, out accept))
            {
                // The guest connects to a port the host listens on.
                c = new VsockConnection(this, h.DstPort, h.SrcPort, h.SrcCid, _maxPayload, connected: true, h.BufAlloc, h.FwdCnt);
                _conns[key] = c;
            }
        }
        if (accept is not null)
        {
            c!.SendResponse();
            ThreadPool.QueueUserWorkItem(_ => accept(c));
            return;
        }
        if (c is null || h.Type != TypeStream)
        {
            // Nothing here has that connection: a reset tells the guest, unless its packet was one.
            if (h.Op != OpReset)
            {
                deliver(Encode(new Header
                {
                    SrcCid = HostCid, DstCid = guestCid, SrcPort = h.DstPort, DstPort = h.SrcPort,
                    Type = h.Type, Op = OpReset,
                }, []));
            }
            return;
        }
        if (c.Handle(h, payload)) Forget(c);
    }

    internal struct Header
    {
        public ulong SrcCid, DstCid;
        public uint SrcPort, DstPort, Length;
        public ushort Type, Op;
        public uint Flags, BufAlloc, FwdCnt;

        public static Header Decode(ReadOnlySpan<byte> p) => new()
        {
            SrcCid = BinaryPrimitives.ReadUInt64LittleEndian(p),
            DstCid = BinaryPrimitives.ReadUInt64LittleEndian(p[8..]),
            SrcPort = BinaryPrimitives.ReadUInt32LittleEndian(p[16..]),
            DstPort = BinaryPrimitives.ReadUInt32LittleEndian(p[20..]),
            Length = BinaryPrimitives.ReadUInt32LittleEndian(p[24..]),
            Type = BinaryPrimitives.ReadUInt16LittleEndian(p[28..]),
            Op = BinaryPrimitives.ReadUInt16LittleEndian(p[30..]),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(p[32..]),
            BufAlloc = BinaryPrimitives.ReadUInt32LittleEndian(p[36..]),
            FwdCnt = BinaryPrimitives.ReadUInt32LittleEndian(p[40..]),
        };
    }

    internal static byte[] Encode(in Header h, ReadOnlySpan<byte> payload)
    {
        var p = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(p, h.SrcCid);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(8), h.DstCid);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16), h.SrcPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(20), h.DstPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), (uint)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(28), h.Type);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(30), h.Op);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), h.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), h.BufAlloc);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(40), h.FwdCnt);
        payload.CopyTo(p.AsSpan(HeaderSize));
        return p;
    }
}

/// <summary>
/// One stream connection with the guest. Reading and writing may happen on different threads.
/// Disposing it closes both directions.
/// </summary>
public sealed class VsockConnection : Stream
{
    private static readonly TimeSpan CreditRetry = TimeSpan.FromMilliseconds(500);

    private readonly VsockHost _host;
    private readonly ulong _guestCid;
    private readonly int _maxPayload;
    private readonly object _lock = new();
    private readonly TaskCompletionSource _established = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _error; // why the connection ended; null while it lives
    private bool _connected;
    /// <summary>Wakes async readers and writers, as Monitor.PulseAll wakes the others.</summary>
    private AsyncSignal _changed;
    /// <summary>Counts the changes, for a waiter that reads <see cref="VsockHost.Pump"/> meanwhile, without the lock.</summary>
    private uint _changes;
    private readonly Func<uint> _changesNow;
    /// <summary>Threads in Monitor.Wait although there is a pump.</summary>
    private int _blocked;

    // Receiving: what the guest sent and Read has not taken.
    private readonly Queue<byte[]> _rx = new();
    private int _rxOffset, _rxBytes;
    private uint _fwdCnt, _fwdCntSent;
    private bool _peerSendDone;

    // Sending: the guest's credit.
    private uint _txCnt, _peerBufAlloc, _peerFwdCnt;
    private bool _peerRecvDone, _sendDone, _closed;
    /// <summary>Runs from a full shutdown until the guest answers it.</summary>
    private Timer? _unanswered;

    internal VsockConnection(VsockHost host, uint hostPort, uint guestPort, ulong guestCid, int maxPayload, bool connected, uint bufAlloc, uint fwdCnt)
    {
        _host = host;
        _changesNow = () => Volatile.Read(ref _changes);
        HostPort = hostPort;
        GuestPort = guestPort;
        _guestCid = guestCid;
        _maxPayload = maxPayload;
        _peerBufAlloc = bufAlloc;
        _peerFwdCnt = fwdCnt;
        if (connected)
        {
            _connected = true;
            _established.SetResult();
        }
    }

    public uint HostPort { get; }
    public uint GuestPort { get; }
    internal Task Established => _established.Task;

    internal void SendRequest()
    {
        lock (_lock) Send(VsockHost.OpRequest, 0, []);
    }

    internal void SendResponse()
    {
        lock (_lock) Send(VsockHost.OpResponse, 0, []);
    }

    /// <summary>Queues one packet of the connection for the guest. The lock is held.</summary>
    private void Send(ushort op, uint flags, ReadOnlySpan<byte> payload)
    {
        _fwdCntSent = _fwdCnt;
        _host.Deliver(VsockHost.Encode(new VsockHost.Header
        {
            SrcCid = VsockHost.HostCid, DstCid = _guestCid, SrcPort = HostPort, DstPort = GuestPort,
            Type = VsockHost.TypeStream, Op = op, Flags = flags,
            BufAlloc = VsockHost.ReceiveWindow, FwdCnt = _fwdCnt,
        }, payload));
    }

    /// <summary>Ends the connection with an error and wakes every waiter. The first reason is kept.</summary>
    internal void Fail(Exception e)
    {
        lock (_lock) FailLocked(e);
    }

    private void FailLocked(Exception e)
    {
        _error ??= e;
        _unanswered?.Dispose();
        if (!_connected)
        {
            _connected = true;
            _established.TrySetException(_error);
        }
        Changed();
    }

    /// <summary>Wakes every waiter. The lock is held.</summary>
    private void Changed()
    {
        Volatile.Write(ref _changes, _changes + 1);
        Monitor.PulseAll(_lock);
        _changed.Set();
        _host.Pump?.Wake();
    }

    /// <summary>
    /// Waits for a change or the time. The lock is held, once, and left meanwhile. With an engine
    /// in a process of its own, this thread reads what the engine sends while no other does.
    /// </summary>
    private void WaitForChange(TimeSpan timeout)
    {
        if (_host.Pump is not { } pump)
        {
            Monitor.Wait(_lock, timeout);
            return;
        }
        uint seen = _changes;
        long start = Environment.TickCount64;
        var left = timeout;
        while (true)
        {
            bool waited;
            Monitor.Exit(_lock);
            try
            {
                waited = pump.WaitFor(_changesNow, seen, _host.PacketTaker, left < TimeSpan.Zero ? -1 : left.Ticks * 100);
            }
            finally
            {
                Monitor.Enter(_lock);
            }
            if (_changes != seen) return;
            if (timeout >= TimeSpan.Zero)
            {
                left = timeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - start);
                if (left <= TimeSpan.Zero) return;
            }
            if (waited) continue;
            _blocked++;
            Monitor.Wait(_lock, left);
            _blocked--;
            return;
        }
    }

    /// <summary>Takes one packet of the connection; returns whether the connection is over.</summary>
    internal bool Handle(in VsockHost.Header h, ReadOnlySpan<byte> payload)
    {
        lock (_lock)
        {
            if (_blocked > 0) _host.WokeBlocked = true;
            _peerBufAlloc = h.BufAlloc;
            _peerFwdCnt = h.FwdCnt;
            switch (h.Op)
            {
                case VsockHost.OpResponse:
                    if (!_connected)
                    {
                        _connected = true;
                        _established.TrySetResult();
                    }
                    break;
                case VsockHost.OpReset:
                    FailLocked(_connected ? VsockException.Reset() : VsockException.Refused());
                    return true;
                case VsockHost.OpReadWrite:
                    // The guest keeps to the credit it was given: more is a protocol error.
                    if (_rxBytes + payload.Length > VsockHost.ReceiveWindow)
                    {
                        Send(VsockHost.OpReset, 0, []);
                        FailLocked(VsockException.Reset());
                        return true;
                    }
                    if (payload.Length > 0)
                    {
                        _rx.Enqueue(payload.ToArray());
                        _rxBytes += payload.Length;
                    }
                    break;
                case VsockHost.OpShutdown:
                    if ((h.Flags & VsockHost.ShutdownSend) != 0) _peerSendDone = true;
                    if ((h.Flags & VsockHost.ShutdownReceive) != 0) _peerRecvDone = true;
                    if (_peerSendDone && _peerRecvDone)
                    {
                        // The guest closed its socket: the reset completes the close on its side.
                        // What it sent stays readable here.
                        Send(VsockHost.OpReset, 0, []);
                        FailLocked(new EndOfStreamException());
                        return true;
                    }
                    break;
                case VsockHost.OpCreditRequest:
                    Send(VsockHost.OpCreditUpdate, 0, []);
                    break;
            }
            Changed();
            return false;
        }
    }

    /// <summary>Reads what the guest sent; 0 once the guest stopped sending and all was read.</summary>
    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        lock (_lock)
        {
            int n;
            while (!TryRead(buffer, out n)) WaitForChange(Timeout.InfiniteTimeSpan);
            return n;
        }
    }

    /// <summary>Reads what the guest sent without holding a thread while nothing arrived.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreValueTaskBuilder<>))]
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (TryRead(buffer.Span, out int n)) return n;
                changed = _changed.Next();
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Takes what the guest sent, or the end; false when the reader has to wait. The lock is held.</summary>
    private bool TryRead(Span<byte> buffer, out int n)
    {
        n = 0;
        if (_rxBytes == 0)
        {
            if (_closed) throw VsockException.Closed();
            if (_error is EndOfStreamException || _peerSendDone) return true;
            if (_error is not null) throw _error;
            return false;
        }
        while (n < buffer.Length && _rx.Count > 0)
        {
            var head = _rx.Peek();
            int take = Math.Min(head.Length - _rxOffset, buffer.Length - n);
            head.AsSpan(_rxOffset, take).CopyTo(buffer[n..]);
            n += take;
            _rxOffset += take;
            if (_rxOffset == head.Length)
            {
                _rx.Dequeue();
                _rxOffset = 0;
            }
        }
        _rxBytes -= n;
        _fwdCnt += (uint)n;
        // Tell the guest about the room once a quarter of the window was taken since it
        // last heard, so a stream costs few updates.
        if (_error is null && _fwdCnt - _fwdCntSent >= VsockHost.ReceiveWindow / 4)
            Send(VsockHost.OpCreditUpdate, 0, []);
        return true;
    }

    /// <summary>Sends bytes to the guest, waiting for its credit as needed.</summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        lock (_lock)
        {
            while (!buffer.IsEmpty)
            {
                int n = TrySend(buffer);
                if (n == 0)
                {
                    WaitForChange(CreditRetry);
                    continue;
                }
                buffer = buffer[n..];
            }
        }
    }

    /// <summary>Sends bytes to the guest without holding a thread while it waits for the guest's credit.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreValueTaskBuilder))]
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        while (!buffer.IsEmpty)
        {
            Task changed;
            lock (_lock)
            {
                while (!buffer.IsEmpty)
                {
                    int n = TrySend(buffer.Span);
                    if (n == 0) break;
                    buffer = buffer[n..];
                }
                if (buffer.IsEmpty) return;
                changed = _changed.Next();
            }
            // As Write: the credit request goes again until a packet of the guest arrives.
            await Task.WhenAny(changed, Task.Delay(CreditRetry, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Sends as much of <paramref name="buffer"/> as the guest's credit allows in one packet;
    /// 0 when it has none, after asking it for its counters again. The lock is held.
    /// </summary>
    private int TrySend(ReadOnlySpan<byte> buffer)
    {
        if (_closed || _sendDone) throw VsockException.Closed();
        if (_error is EndOfStreamException || _peerRecvDone) throw VsockException.PeerClosedReceive();
        if (_error is not null) throw _error;
        int credit = (int)(_peerBufAlloc - (_txCnt - _peerFwdCnt));
        if (credit <= 0)
        {
            Send(VsockHost.OpCreditRequest, 0, []);
            return 0;
        }
        int n = Math.Min(Math.Min(buffer.Length, _maxPayload), credit);
        _txCnt += (uint)n;
        Send(VsockHost.OpReadWrite, 0, buffer[..n]);
        return n;
    }

    /// <summary>Tells the guest the host sends no more: its reader sees end of file.</summary>
    public void CloseWrite()
    {
        lock (_lock)
        {
            if (_closed || _sendDone) return;
            _sendDone = true;
            if (_error is null) Send(VsockHost.OpShutdown, VsockHost.ShutdownSend, []);
            Changed();
        }
    }

    /// <summary>Ends the connection at once: the guest's reads and writes fail with a reset.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_error is null)
            {
                Send(VsockHost.OpReset, 0, []);
                FailLocked(VsockException.Closed());
            }
            _closed = true;
        }
        _host.Forget(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        bool alive;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            alive = _error is null;
            if (alive)
            {
                // The guest answers a full shutdown with a reset; one that does not is reset by the timer.
                // FailLocked ends the timer: left to run out, it would keep a disposed machine in memory.
                _unanswered = new Timer(static c => ((VsockConnection)c!).Unanswered(), this, VsockHost.CloseTimeout, Timeout.InfiniteTimeSpan);
                Send(VsockHost.OpShutdown, VsockHost.ShutdownReceive | VsockHost.ShutdownSend, []);
            }
            Changed();
        }
        if (!alive) _host.Forget(this);
    }

    /// <summary>The guest did not answer a full shutdown in time.</summary>
    private void Unanswered()
    {
        lock (_lock)
        {
            if (_error is null)
            {
                Send(VsockHost.OpReset, 0, []);
                FailLocked(VsockException.Closed());
            }
        }
        _host.Forget(this);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override string ToString() => $"vsock host:{HostPort} <-> guest:{GuestPort}";
}
