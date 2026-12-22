using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Sandbox;

/// <summary>
/// One side's end of the control socket, read by one thread at a time: the side's own reader thread
/// (<see cref="Run"/>), or a thread that waits for something a message brings
/// (<see cref="WaitFor"/>): the engine's idle kernel, or the 9P server waiting for its next
/// request. A thread that reads for itself is woken by the message, not by another thread the
/// message woke first, which on a short exchange (a 9P request and its answer) is half the time.
/// </summary>
/// <remarks>
/// The reader thread keeps out of the way of a thread that comes back to wait within
/// <see cref="GraceMs"/>, and sleeps while one waits for long. What a waiting thread may not
/// handle (its handler says so) it leaves unread to the reader thread, as it does the stream's end.
/// </remarks>
internal sealed unsafe partial class MessagePump : IDisposable
{
    /// <summary>Handles one message; false leaves it to the reader thread.</summary>
    public delegate bool Handler(uint op, ReadOnlySpan<byte> body);

    /// <summary>How long the reader thread leaves the socket to a thread that waited on it before.</summary>
    private const int GraceMs = 1;

    /// <summary>
    /// How long a wait looks at the socket again and again before it sleeps: a sleeping processor
    /// takes about as long to wake, more in a virtual machine.
    /// </summary>
    private const int SpinUs = 100;
    /// <summary>A message that came within this time says that more come so soon.</summary>
    private const int SoonUs = 2 * SpinUs;
    /// <summary>How many waits in a row may end later than that before waits only sleep.</summary>
    private const int SpinTries = 8;

    private readonly int _fd, _graceMs;
    private readonly SafeFileHandle _wake;
    private readonly MessageReader _reader;
    private readonly object _lock = new();

    /// <summary>Whether a thread reads the socket now: at first the thread that starts the side. Taken and left under the lock.</summary>
    private bool _taken = true;
    /// <summary>The reader thread is to read next: a message waits that only it may handle.</summary>
    private bool _handOver;
    /// <summary>The reader thread sleeps until it is called.</summary>
    private bool _parked;
    /// <summary>Counts the times a waiting thread took the socket.</summary>
    private uint _turns;
    private Exception? _failure;
    /// <summary>The waits that may still spin: none while messages are rare, so an idle or a computing guest costs nothing.</summary>
    private int _spins;
    /// <summary>1 while a waiting thread is in, or about to enter, its wait.</summary>
    private int _waiting;

    /// <summary>Makes a descriptor of its own: in the engine, before its filter is installed. A test may set the grace.</summary>
    public MessagePump(int fd, int graceMs = GraceMs)
    {
        _graceMs = graceMs;
        const int EFD_CLOEXEC = 0x80000, EFD_NONBLOCK = 0x800;
        _fd = fd;
        _reader = new MessageReader(fd);
        int wake = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK);
        if (wake < 0) throw new SandboxException($"eventfd failed (errno {Marshal.GetLastPInvokeError()})");
        _wake = new SafeFileHandle(wake, ownsHandle: true);
    }

    /// <summary>The messages, for a side that reads some itself before <see cref="Run"/>.</summary>
    public MessageReader Reader => _reader;

    /// <summary>
    /// The reader thread's loop, until the stream's end or an exception. <paramref name="take"/>
    /// returns whether the message woke a thread that would rather have read it itself.
    /// </summary>
    public void Run(Handler take)
    {
        // Once the loop ends the socket stays taken: nothing is read after the end, nor waited for on it.
        // Leaving the socket to a thread that does not come delays what comes next, so each time that
        // was in vain more of the chances after it are let pass.
        int skip = 0, vain = 0;
        while (true)
        {
            while (_reader.Next(out uint op, out var body))
                if (take(op, body) && !_reader.HasMessage && --skip < 0) goto leave;
            return;
        leave:
            lock (_lock)
            {
                _taken = false;
                uint seen = _turns, first = seen;
                while (true)
                {
                    if (!_handOver) Monitor.Wait(_lock, _graceMs);
                    if (!_taken && (_handOver || _turns == seen)) break;
                    if (_taken && _turns == seen)
                    {
                        // The same wait as a while ago: a long one.
                        _parked = true;
                        while (_taken) Monitor.Wait(_lock);
                        _parked = false;
                    }
                    seen = _turns;
                }
                vain = _turns == first ? Math.Min(vain + 1, 10) : 0;
                skip = (1 << vain) - 1;
                _taken = true;
                _handOver = false;
                if (_failure is { } e) throw new InvalidDataException(e.Message, e);
            }
        }
    }

    /// <summary>
    /// Reads and handles messages on this thread until one was handled,
    /// <paramref name="changes"/> no longer gives <paramref name="seen"/> (a <see cref="Wake"/> has it
    /// asked again), or the time has passed (negative: none). False, at once, when another thread reads: the
    /// caller waits its own way. It may return early; the caller looks again at what it waits for.
    /// </summary>
    public bool WaitFor(Func<uint> changes, uint seen, Handler take, long timeoutNs)
    {
        lock (_lock)
        {
            if (_taken || _handOver) return false;
            _taken = true;
            _turns++;
        }
        bool handOver = false;
        try
        {
            if (!_reader.HasMessage)
            {
                // Full fences on both sides: a waker sees the wait, or the wait sees what it did.
                Interlocked.Exchange(ref _waiting, 1);
                bool readable = changes() == seen && PollSoon(timeoutNs);
                Volatile.Write(ref _waiting, 0);
                if (!readable) return true;
            }
            // Everything that came, or it would wait for the next thread to read.
            do
            {
                if (!_reader.Next(out uint op, out var body))
                {
                    handOver = true;
                    break;
                }
                if (!take(op, body))
                {
                    _reader.Unread(body.Length);
                    handOver = true;
                    break;
                }
            }
            while (_reader.HasMessage);
        }
        catch (Exception e)
        {
            // The reader thread ends the machine with it; this one is somebody else's.
            _failure = e;
            handOver = true;
        }
        finally
        {
            lock (_lock)
            {
                _taken = false;
                _handOver = handOver;
                if (handOver || _parked) Monitor.PulseAll(_lock);
            }
        }
        return true;
    }

    /// <summary>Ends a wait in <see cref="WaitFor"/>, whose caller then finds what this thread changed before.</summary>
    public void Wake()
    {
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _waiting) == 0) return;
        ulong one = 1;
        try
        {
            write(_wake, &one, sizeof(ulong));
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>As <see cref="Poll"/>, awake for the first <see cref="SpinUs"/> while messages come one soon after the other.</summary>
    private bool PollSoon(long timeoutNs)
    {
        long start = Stopwatch.GetTimestamp();
        bool readable = false;
        if (_spins > 0 && Environment.ProcessorCount > 1)
        {
            long spinNs = timeoutNs < 0 ? SpinUs * 1000 : Math.Min(timeoutNs, SpinUs * 1000);
            do
            {
                readable = Poll(0, out bool woken);
                if (woken) return readable;
            }
            while (!readable && Stopwatch.GetElapsedTime(start).Ticks * 100 < spinNs);
            if (timeoutNs >= 0) timeoutNs = Math.Max(0, timeoutNs - spinNs);
        }
        if (!readable) readable = Poll(timeoutNs, out _);
        if (readable && Stopwatch.GetElapsedTime(start).Ticks * 100 < SoonUs * 1000) _spins = SpinTries;
        else if (_spins > 0) _spins--;
        return readable;
    }

    /// <summary>Waits for the socket or a wake; whether the socket has something (its end too).</summary>
    private bool Poll(long timeoutNs, out bool woken)
    {
        woken = false;
        const short POLLIN = 1;
        var fds = stackalloc PollFd[2];
        fds[0] = new PollFd { Fd = _fd, Events = POLLIN, Returned = 0 };
        fds[1] = new PollFd { Fd = (int)_wake.DangerousGetHandle(), Events = POLLIN, Returned = 0 };
        var time = new TimeSpec { Seconds = (nint)(timeoutNs / 1_000_000_000), Nanoseconds = (nint)(timeoutNs % 1_000_000_000) };
        // An interrupted wait is an early return, with nothing to read.
        if (ppoll(fds, 2, timeoutNs < 0 ? null : &time, null) <= 0) return false;
        if (fds[1].Returned != 0)
        {
            woken = true;
            ulong count;
            read(_wake, &count, sizeof(ulong));
        }
        return fds[0].Returned != 0;
    }

    /// <summary>Only once no thread waits here any more.</summary>
    public void Dispose() => _wake.Dispose();

    private struct PollFd
    {
        public int Fd;
        public short Events, Returned;
    }

    private struct TimeSpec
    {
        public nint Seconds, Nanoseconds;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int eventfd(uint initial, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ppoll(PollFd* fds, nuint count, TimeSpec* timeout, void* mask);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(SafeFileHandle fd, void* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint write(SafeFileHandle fd, void* buffer, nuint count);
}
