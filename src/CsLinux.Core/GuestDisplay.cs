using System.Buffers.Binary;

namespace CsLinux;

/// <summary>The size of the guest's display, in pixels (<see cref="MachineConfig.Display"/>).</summary>
public readonly record struct DisplaySize(int Width, int Height)
{
    /// <summary>The size the guest gets when none is given: 1024x768.</summary>
    public static DisplaySize Default => new(1024, 768);

    /// <summary>Parses "WIDTHxHEIGHT", such as "1280x720".</summary>
    public static DisplaySize Parse(string s)
    {
        int x = s.IndexOfAny(['x', 'X']);
        if (x <= 0 || !int.TryParse(s.AsSpan(0, x), out int w) || !int.TryParse(s.AsSpan(x + 1), out int h) || w < 64 || h < 64 || w > 4096 || h > 4096)
            throw new FormatException($"display size '{s}': want WIDTHxHEIGHT, each 64 to 4096");
        return new(w, h);
    }

    public override string ToString() => $"{Width}x{Height}";
}

/// <summary>The mode of the guest's framebuffer while a program has it open.</summary>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Stride">Bytes per row.</param>
/// <param name="HasAlpha">The pixels are ARGB8888 with straight alpha; otherwise XRGB8888 (opaque).</param>
public readonly record struct DisplayMode(int Width, int Height, int Stride, bool HasAlpha);

/// <summary>A picture that takes the display over from kwfb (the virtio-gpu scanout).</summary>
internal interface IScanout
{
    DisplayMode? Mode { get; }
    /// <summary>Copies the picture into rows of Width * 4 bytes (B, G, R, X); null when there is none.</summary>
    DisplayMode? Read(Span<byte> bgra);
}

/// <summary>Which of the guest's input devices some program has open.</summary>
[Flags]
public enum InputDevices
{
    None = 0,
    Keyboard = 1 << 0,
    /// <summary>The relative mouse (games).</summary>
    Mouse = 1 << 1,
    /// <summary>The absolute pointer, a tablet (desktops: X, Wayland compositors).</summary>
    Tablet = 1 << 2,
}

/// <summary>
/// The guest's display and its input devices: the host side of unkernel's kwfb (<c>/dev/fb0</c>)
/// and kwinput (evdev: a keyboard, a relative mouse and an absolute pointer). The machine has
/// them when <see cref="MachineConfig.Display"/> is set; see <see cref="Machine.Display"/>.
/// </summary>
/// <remarks>
/// The framebuffer is memory of the guest, there only while some program has <c>/dev/fb0</c>
/// open; <see cref="ReadFrame"/> copies it whenever the host likes (a frame read while a program
/// draws is torn: kwfb has no vsync). Input goes to the guest only while a program has the device
/// open (<see cref="OpenDevices"/>); until then, send keys to the console
/// (<see cref="Machine.Input"/>). Every method may be called from any thread.
/// </remarks>
public sealed unsafe class GuestDisplay
{
    // Linux input event types and codes (<linux/input-event-codes.h>).
    public const int EvSyn = 0, EvKey = 1, EvRel = 2, EvAbs = 3;
    public const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112;
    private const int SynReport = 0, RelX = 0, RelY = 1, RelWheel = 8, RelHWheel = 6, AbsX = 0, AbsY = 1;
    /// <summary>The tablet's coordinates run from 0 to this.</summary>
    private const int AbsMax = 32767;
    private const int DevKeyboard = 0, DevMouse = 1, DevTablet = 2;
    private const uint FourccXrgb8888 = 0x34325258, FourccArgb8888 = 0x34325241;
    private const int MaxQueued = 4096;
    internal const int IrqInput = 5;

    private readonly Machine _machine;
    private readonly DisplaySize _size;
    private readonly object _lock = new();
    // Events not yet read by the guest: device, type, code, value.
    private readonly Queue<(ushort Dev, ushort Type, ushort Code, int Value)> _queue = new();
    private readonly HashSet<int> _keys = [], _buttons = [], _tabletButtons = [];
    private int _absX = -1, _absY = -1;
    private int _open;
    private ulong _addr;
    private DisplayMode? _mode;
    private IScanout? _scanout;
    /// <summary>The guest's VNC server while the display shows it: its picture, and where input goes.</summary>
    private GuestVnc? _remote;
    private int _generation;

    internal GuestDisplay(Machine machine, DisplaySize size)
    {
        _machine = machine;
        _size = size;
    }

    /// <summary>The size offered to the guest: what a program gets when it first opens <c>/dev/fb0</c>.</summary>
    public DisplaySize Size => _size;

    /// <summary>
    /// The mode of what the display shows: the virtio-gpu scanout's while a KMS client has one,
    /// else the framebuffer's while a program has it open; null otherwise.
    /// </summary>
    public DisplayMode? Mode
    {
        get
        {
            IScanout? scanout;
            DisplayMode? mode;
            lock (_lock)
            {
                scanout = (IScanout?)_remote ?? _scanout;
                mode = _mode;
            }
            return scanout is not null ? scanout.Mode : mode;
        }
    }

    /// <summary>Changes each time the mode changes (an open, a close, a new mode).</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>A program opened the framebuffer or set its mode (the new mode), or the last one closed it (null).</summary>
    public event Action<DisplayMode?>? ModeChanged;

    /// <summary>The input devices changed: some program opened or closed one.</summary>
    public event Action<InputDevices>? InputChanged;

    /// <summary>The input devices some guest program has open.</summary>
    public InputDevices OpenDevices => Volatile.Read(ref _remote) is null ? (InputDevices)Volatile.Read(ref _open) : InputDevices.Keyboard | InputDevices.Tablet;

    /// <summary>
    /// Copies the frame into <paramref name="bgra"/> as rows of <c>Width * 4</c> bytes of
    /// little-endian XRGB or ARGB (B, G, R, A in memory; for XRGB the A byte is undefined).
    /// Returns the mode copied, or null while no program has the framebuffer open (or the buffer
    /// is too small for it).
    /// </summary>
    public DisplayMode? ReadFrame(Span<byte> bgra)
    {
        DisplayMode mode;
        ulong addr;
        IScanout? scanout;
        lock (_lock) scanout = (IScanout?)_remote ?? _scanout;
        if (scanout is not null) return scanout.Read(bgra);
        lock (_lock)
        {
            if (_mode is not { } m || _addr == 0) return null;
            mode = m;
            addr = _addr;
        }
        int row = mode.Width * 4;
        if (bgra.Length < row * mode.Height) return null;
        byte* src = _machine.Memory.Base + addr;
        if (mode.Stride == row)
            new ReadOnlySpan<byte>(src, row * mode.Height).CopyTo(bgra);
        else
            for (int y = 0; y < mode.Height; y++)
                new ReadOnlySpan<byte>(src + (long)y * mode.Stride, row).CopyTo(bgra.Slice(y * row, row));
        return mode;
    }

    /// <summary>
    /// Presses (<paramref name="down"/>) or releases a key, by Linux key code (KEY_A is 30).
    /// Returns whether the guest gets it: a press only while the keyboard is open, a release only
    /// of a key the guest saw pressed. Repeats of a held key are ignored.
    /// </summary>
    public bool Key(int code, bool down) => Press(_keys, DevKeyboard, InputDevices.Keyboard, code, down);

    /// <summary>Presses or releases a button of the relative mouse (<see cref="BtnLeft"/> and so on); like <see cref="Key"/>.</summary>
    public bool Button(int code, bool down) => Press(_buttons, DevMouse, InputDevices.Mouse, code, down);

    /// <summary>Presses or releases a button of the absolute pointer; like <see cref="Key"/>.</summary>
    public bool TabletButton(int code, bool down) => Press(_tabletButtons, DevTablet, InputDevices.Tablet, code, down);

    /// <summary>Moves the relative mouse by pixels; dropped while it is closed.</summary>
    public bool Move(int dx, int dy)
    {
        lock (_lock)
        {
            if ((_open & (int)InputDevices.Mouse) == 0 || _queue.Count >= MaxQueued) return false;
            if (dx != 0) Push(DevMouse, EvRel, RelX, dx);
            if (dy != 0) Push(DevMouse, EvRel, RelY, dy);
            if (dx != 0 || dy != 0) Sync(DevMouse);
        }
        return true;
    }

    /// <summary>
    /// Moves the absolute pointer to (x, y), from 0 to 1 across the picture from its left and
    /// top edges (clamped); dropped while the tablet is closed.
    /// </summary>
    public bool MoveTo(double x, double y)
    {
        if (Volatile.Read(ref _remote) is { } remote) return remote.MoveTo(x, y);
        int ax = Math.Clamp((int)Math.Floor(x * (AbsMax + 1)), 0, AbsMax);
        int ay = Math.Clamp((int)Math.Floor(y * (AbsMax + 1)), 0, AbsMax);
        lock (_lock)
        {
            if ((_open & (int)InputDevices.Tablet) == 0 || _queue.Count >= MaxQueued) return false;
            bool any = false;
            if (ax != _absX) { Push(DevTablet, EvAbs, AbsX, ax); any = true; }
            if (ay != _absY) { Push(DevTablet, EvAbs, AbsY, ay); any = true; }
            _absX = ax;
            _absY = ay;
            if (any) Sync(DevTablet);
        }
        return true;
    }

    /// <summary>
    /// Wheel clicks, on the absolute pointer while it is open and on the mouse otherwise: positive
    /// <paramref name="dy"/> is away from the user (up), positive <paramref name="dx"/> to the right.
    /// </summary>
    public bool Wheel(int dy, int dx = 0)
    {
        if (Volatile.Read(ref _remote) is { } remote) return remote.Wheel(dy, dx);
        lock (_lock)
        {
            int dev = (_open & (int)InputDevices.Tablet) != 0 ? DevTablet : (_open & (int)InputDevices.Mouse) != 0 ? DevMouse : -1;
            if (dev < 0) return false;
            if (dy != 0) Push(dev, EvRel, RelWheel, dy);
            if (dx != 0) Push(dev, EvRel, RelHWheel, dx);
            if (dx != 0 || dy != 0) Sync(dev);
        }
        return true;
    }

    /// <summary>Releases every key and button the guest saw pressed (the host window lost the focus).</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (_remote is not null) ReleaseRemoteLocked();
            ReleaseLocked(_keys, DevKeyboard);
            ReleaseLocked(_buttons, DevMouse);
            ReleaseLocked(_tabletButtons, DevTablet);
        }
    }

    private bool Press(HashSet<int> held, int dev, InputDevices device, int code, bool down)
    {
        if (code <= 0 || code > 0x2ff) return false;
        lock (_lock)
        {
            if (_remote is { } remote)
            {
                if (dev == DevMouse) return false;
                if (held.Contains(code) == down) return down;
                if (!(dev == DevKeyboard ? remote.Key(code, down) : remote.Button(code, down))) return false;
                return down ? held.Add(code) : held.Remove(code);
            }
            if (down)
            {
                if ((_open & (int)device) == 0) return false;
                if (!held.Add(code)) return true;
            }
            else if (!held.Remove(code)) return false;
            Push(dev, EvKey, code, down ? 1 : 0);
            Sync(dev);
        }
        return true;
    }

    private void ReleaseLocked(HashSet<int> held, int dev)
    {
        if (held.Count == 0) return;
        foreach (int code in held) Push(dev, EvKey, code, 0);
        held.Clear();
        Sync(dev);
    }

    private void Push(int dev, int type, int code, int value)
    {
        // A deterministic guest gets its input at its next idle (Machine.Hold).
        if (_machine.Det != null)
        {
            var e = new byte[12];
            BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)dev);
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(2), (ushort)type);
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(4), (ushort)code);
            BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(8), value);
            _machine.Hold(Machine.HostChannel.Input, e);
            return;
        }
        _queue.Enqueue(((ushort)dev, (ushort)type, (ushort)code, value));
    }

    /// <summary>Queues an input event that a deterministic run held for the guest's idle.</summary>
    internal void Release(ReadOnlySpan<byte> e)
    {
        lock (_lock)
            _queue.Enqueue((BinaryPrimitives.ReadUInt16LittleEndian(e), BinaryPrimitives.ReadUInt16LittleEndian(e[2..]), BinaryPrimitives.ReadUInt16LittleEndian(e[4..]), BinaryPrimitives.ReadInt32LittleEndian(e[8..])));
        _machine.RaiseIrqs(1 << IrqInput);
    }

    private void Sync(int dev)
    {
        Push(dev, EvSyn, SynReport, 0);
        if (_machine.Det == null) _machine.RaiseIrqs(1 << IrqInput);
    }

    // ------------------------------------------------------------------ the kernel's side

    /// <summary>Lets the virtio-gpu scanout have the display, or gives it back to kwfb (null).</summary>
    internal void SetScanout(IScanout? scanout)
    {
        lock (_lock)
        {
            // The same non-null scanout is set again when its mode changes (a resolution change
            // with the scanout kept): that is a new mode to signal. Only a repeated null, the
            // framebuffer still closed, is nothing new. Callers do not call this without a change.
            if (scanout is null && _scanout is null) return;
            _scanout = scanout;
            _generation++;
        }
        try
        {
            ModeChanged?.Invoke(Mode);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Gives the display to a VNC server of the guest, or back to what the guest's kernel shows (null).</summary>
    internal void SetRemote(GuestVnc? remote)
    {
        lock (_lock)
        {
            // What is held down is held in the devices it was pressed on.
            if (_remote is not null)
            {
                _keys.Clear();
                _tabletButtons.Clear();
            }
            else
            {
                ReleaseLocked(_keys, DevKeyboard);
                ReleaseLocked(_buttons, DevMouse);
                ReleaseLocked(_tabletButtons, DevTablet);
            }
            Volatile.Write(ref _remote, remote);
            _generation++;
        }
        RaiseChanged();
    }

    /// <summary>The VNC server's picture has another size.</summary>
    internal void RemoteResized(GuestVnc remote)
    {
        lock (_lock)
        {
            if (_remote != remote) return;
            _generation++;
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            ModeChanged?.Invoke(Mode);
            InputChanged?.Invoke(OpenDevices);
        }
        catch (Exception)
        {
        }
    }

    private void ReleaseRemoteLocked()
    {
        foreach (int code in _keys) _remote!.Key(code, false);
        foreach (int code in _tabletButtons) _remote!.Button(code, false);
        _keys.Clear();
        _tabletButtons.Clear();
    }

    /// <summary>wasm_driver_fb_mode: the size wanted at the first open, width &lt;&lt; 16 | height.</summary>
    internal int FbMode() => (_size.Width << 16) | _size.Height;

    /// <summary>wasm_driver_fb_attach: the framebuffer's pixels and mode, or 0 at the last close.</summary>
    internal int FbAttach(ulong pixels, uint width, uint height, uint stride, uint format)
    {
        DisplayMode? mode = null;
        if (pixels != 0)
        {
            ulong size = _machine.Memory.Size;
            if ((format != FourccXrgb8888 && format != FourccArgb8888) || width == 0 || height == 0 || stride < width * 4 || pixels % 4 != 0
                || pixels > size || (ulong)stride * height > size - pixels)
                return 0;
            mode = new DisplayMode((int)width, (int)height, (int)stride, format == FourccArgb8888);
        }
        lock (_lock)
        {
            _addr = mode is null ? 0 : pixels;
            _mode = mode;
            _generation++;
        }
        try
        {
            ModeChanged?.Invoke(mode);
        }
        catch (Exception)
        {
        }
        return 0;
    }

    /// <summary>wasm_driver_input_read: up to <paramref name="max"/> events of 12 bytes each to <paramref name="buf"/>.</summary>
    internal long InputRead(ulong buf, long max)
    {
        lock (_lock)
        {
            long n = Math.Min(max, _queue.Count);
            if (n <= 0 || !_machine.Memory.TryCheck(buf, (uint)(n * 12))) return 0;
            var o = new Span<byte>(_machine.Memory.Base + buf, (int)(n * 12));
            for (int i = 0; i < n; i++)
            {
                var (dev, type, code, value) = _queue.Dequeue();
                var e = o.Slice(i * 12, 12);
                BinaryPrimitives.WriteUInt16LittleEndian(e, dev);
                BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
                BinaryPrimitives.WriteUInt16LittleEndian(e[4..], code);
                BinaryPrimitives.WriteUInt16LittleEndian(e[6..], 0);
                BinaryPrimitives.WriteInt32LittleEndian(e[8..], value);
            }
            if (_queue.Count > 0) _machine.RaiseIrqs(1 << IrqInput);
            return n;
        }
    }

    /// <summary>wasm_driver_input_state: which devices are open now (bit 0 keyboard, 1 mouse, 2 tablet).</summary>
    internal void InputState(int mask)
    {
        lock (_lock)
        {
            int closed = _open & ~mask;
            _open = mask & 7;
            // A device closed with keys or buttons down: release them, so the kernel's key state
            // never sticks.
            // What a VNC server was given is not held in these devices.
            if (_remote is not null) closed = 0;
            if ((closed & (int)InputDevices.Keyboard) != 0) ReleaseLocked(_keys, DevKeyboard);
            if ((closed & (int)InputDevices.Mouse) != 0) ReleaseLocked(_buttons, DevMouse);
            if ((closed & (int)InputDevices.Tablet) != 0)
            {
                ReleaseLocked(_tabletButtons, DevTablet);
                _absX = _absY = -1;
            }
        }
        try
        {
            InputChanged?.Invoke(OpenDevices);
        }
        catch (Exception)
        {
        }
    }
}
