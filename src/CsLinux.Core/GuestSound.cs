namespace CsLinux;

/// <summary>The format of the sound a guest program plays.</summary>
/// <param name="Rate">Frames per second (8000 to 48000).</param>
/// <param name="Channels">1 or 2 (interleaved: left, right).</param>
/// <param name="Bits">8 (unsigned) or 16 (signed, little endian).</param>
public readonly record struct SoundFormat(int Rate, int Channels, int Bits)
{
    /// <summary>Bytes per frame.</summary>
    public int FrameBytes => Channels * Bits / 8;
}

/// <summary>
/// The guest's sound card: the host side of unkernel's kwsnd (ALSA card 0, <c>hw:0,0</c>, and
/// <c>/dev/dsp</c>), playback only. The machine has it when <see cref="MachineConfig.Sound"/> is
/// set; see <see cref="Machine.Sound"/>.
/// </summary>
/// <remarks>
/// While a stream runs, the kernel hands over the frames its clock says are due every 2 to 10 ms,
/// and <see cref="Played"/> gets them, on the kernel's thread: copy them and return at once. A
/// sink that plays on another clock (an audio device) absorbs the drift between the two.
/// </remarks>
public sealed unsafe class GuestSound
{
    private static readonly string[] Events = ["close", "open", "prepare", "start", "stop"];
    private const int FormatU8 = 1, FormatS16 = 2;

    private readonly Machine _machine;
    private SoundFormat? _format;
    private volatile bool _playing;

    internal GuestSound(Machine machine) => _machine = machine;

    /// <summary>The stream's format once a program has set it; null while no stream is prepared.</summary>
    public SoundFormat? Format => _format;

    /// <summary>A stream is running.</summary>
    public bool Playing => _playing;

    /// <summary>
    /// Sound the guest played, in order, in the stream's format; the span is valid only during
    /// the call. Called on the kernel's thread.
    /// </summary>
    public event Action<SoundFormat, ReadOnlySpan<byte>>? Played;

    /// <summary>The stream changed: "open", "prepare", "start", "stop", "drain" or "close".</summary>
    public event Action<string>? StateChanged;

    // ------------------------------------------------------------------ the kernel's side

    internal void Event(int ev, int rate, int channels, int format)
    {
        if ((uint)ev >= (uint)Events.Length) return;
        string name = Events[ev];
        switch (name)
        {
            case "prepare":
                int bits = format == FormatU8 ? 8 : format == FormatS16 ? 16 : 0;
                if (bits == 0 || channels is < 1 or > 2 || rate <= 0) return;
                _format = new SoundFormat(rate, channels, bits);
                break;
            case "start":
                _playing = true;
                break;
            case "stop":
                _playing = false;
                if (rate == 1) name = "drain";
                break;
            case "close":
                _playing = false;
                _format = null;
                break;
        }
        try
        {
            StateChanged?.Invoke(name);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>wasm_driver_sound_write: frames due now; returns the frames the sink still has queued (0: unknown).</summary>
    internal long Write(ulong buf, long bytes)
    {
        if (_format is not { } f || bytes <= 0 || bytes > int.MaxValue || !_machine.Memory.TryCheck(buf, (uint)bytes)) return 0;
        int n = (int)bytes / f.FrameBytes * f.FrameBytes;
        try
        {
            Played?.Invoke(f, new ReadOnlySpan<byte>(_machine.Memory.Base + buf, n));
        }
        catch (Exception)
        {
        }
        return 0;
    }
}
