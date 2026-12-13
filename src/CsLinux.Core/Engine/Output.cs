using System.Buffers.Binary;

namespace CsLinux.Engine;

/// <summary>
/// What a program wrote, kept for those who read it as it comes (attach, logs that follow) and
/// those who ask later (logs).
/// </summary>
internal sealed class Output
{
    /// <summary>The streams of a container's output, as the API numbers them.</summary>
    public const byte Stdout = 1, Stderr = 2;

    /// <summary>How much of the output is kept; the oldest goes first.</summary>
    private const int MaxLog = 16 << 20;

    private readonly record struct Chunk(byte Stream, byte[] Data, int Run);

    private readonly object _lock = new();
    // The pieces kept, first the one numbered _dropped.
    private readonly List<Chunk> _chunks = [];
    private int _dropped, _size;
    // The run that writes now, or wrote last; a restart's is the next. _ended: it has written all.
    private int _run;
    private bool _ended;
    private TaskCompletionSource _more = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        _more.TrySetResult();
        _more = NewSignal();
    }

    public void Write(byte stream, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        lock (_lock)
        {
            _chunks.Add(new Chunk(stream, data.ToArray(), _run));
            _size += data.Length;
            while (_size > MaxLog && _chunks.Count > 1)
            {
                _size -= _chunks[0].Data.Length;
                _chunks.RemoveAt(0);
                _dropped++;
            }
            Wake();
        }
    }

    /// <summary>Copies a program's stream into the output, to its end.</summary>
    public async Task PumpAsync(Stream from, byte stream)
    {
        var buf = new byte[16384];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buf).ConfigureAwait(false)) > 0) Write(stream, buf.AsSpan(0, n));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Has the output go on after its end, for the program of a restart.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            _run++;
            _ended = false;
        }
    }

    /// <summary>Says that the program has written all it will.</summary>
    public void End()
    {
        lock (_lock)
        {
            _ended = true;
            Wake();
        }
    }

    /// <summary>Where the output is now: the number of its next piece.</summary>
    public int Position
    {
        get
        {
            lock (_lock) return _dropped + _chunks.Count;
        }
    }

    /// <summary>
    /// Writes the pieces from the one numbered <paramref name="from"/> on, each framed unless
    /// <paramref name="raw"/> (on a terminal there is one stream, as it is). With
    /// <paramref name="follow"/> it goes on as pieces come, until the output's end (of the run it
    /// began in) or <paramref name="stop"/>; without, it ends with what there is.
    /// </summary>
    public async Task CopyToAsync(Stream w, int from, bool follow, bool raw, bool stdout, bool stderr, CancellationToken stop)
    {
        int run;
        lock (_lock) run = _run;
        try
        {
            while (true)
            {
                Chunk[] pending;
                bool over;
                Task? more = null;
                lock (_lock)
                {
                    from = Math.Max(from, _dropped);
                    pending = _chunks.Skip(from - _dropped).ToArray();
                    over = _ended || _run != run;
                    if (pending.Length == 0 && follow && !over) more = _more.Task;
                }
                if (more != null)
                {
                    await more.WaitAsync(stop).ConfigureAwait(false);
                    continue;
                }
                foreach (var c in pending)
                {
                    if (follow && c.Run > run)
                    {
                        w.Flush();
                        return;
                    }
                    if ((c.Stream == Stdout && !stdout) || (c.Stream == Stderr && !stderr)) continue;
                    WriteChunk(w, c.Stream, c.Data, raw);
                }
                from += pending.Length;
                w.Flush();
                if (pending.Length == 0 && (over || !follow)) return;
                if (stop.IsCancellationRequested) return;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Writes one piece of output: as it is, or behind the header of the API's multiplexed stream
    /// (u8 stream, three zero bytes, u32 length, big-endian).
    /// </summary>
    public static void WriteChunk(Stream w, byte stream, ReadOnlySpan<byte> data, bool raw)
    {
        if (!raw)
        {
            Span<byte> header = stackalloc byte[8];
            header.Clear();
            header[0] = stream;
            BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)data.Length);
            w.Write(header);
        }
        w.Write(data);
    }

    public const string RawStream = "application/vnd.docker.raw-stream";
    public const string MultiplexedStream = "application/vnd.docker.multiplexed-stream";

    public static string StreamType(bool raw) => raw ? RawStream : MultiplexedStream;
}

/// <summary>
/// A program's input that a client may write before the program starts (an attach before the
/// start): what is written waits in the pipe, and the program's run reads it.
/// </summary>
internal sealed class InputPipe
{
    private readonly System.Threading.Channels.Channel<byte[]> _data = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > 0) _data.Writer.TryWrite(data.ToArray());
    }

    /// <summary>The input has ended.</summary>
    public void Complete() => _data.Writer.TryComplete();

    /// <summary>Copies the input to the program, and ends its input with it.</summary>
    public async Task PumpAsync(GuestProcess program)
    {
        try
        {
            await foreach (var data in _data.Reader.ReadAllAsync().ConfigureAwait(false)) program.WriteStdin(data);
            program.CloseStdin();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
