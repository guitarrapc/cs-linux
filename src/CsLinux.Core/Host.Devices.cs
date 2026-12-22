using System.Buffers.Binary;
using KernelModule = LinuxWasm2Cs.Kernel;

namespace CsLinux;

/// <summary>Device hooks: block devices, the display and its input, and the devices this host does not provide.</summary>
internal sealed unsafe partial class Host
{
    // ------------------------------------------------------------------ block devices (kwblk)

    private const int SectorSize = 512;
    private const int OpRead = 0, OpWrite = 1, OpFlush = 2;
    private const int ReqDev = 0, ReqOp = 4, ReqSector = 8, ReqBytes = 16, ReqSegs = 24, ReqSegList = 32, SegSize = 16;

    private bool InGuest(ulong addr, ulong n)
    {
        ulong size = machine.Memory.Size;
        return addr <= size && n <= size - addr;
    }

    public int wasm_driver_block_info(KernelModule m, int dev, long info)
    {
        if (dev < 0 || dev >= machine.Disks.Count) return Enodev;
        if (!InGuest((ulong)info, 16)) return Eio;
        var disk = machine.Disks[dev];
        var o = Bytes((ulong)info, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(o, (ulong)disk.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(o[8..], disk.ReadOnly ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(o[12..], SectorSize);
        return 0;
    }

    /// <summary>Requests complete synchronously: nothing is left to reap.</summary>
    public long wasm_driver_block_reap(KernelModule m) => 0;

    public int wasm_driver_block_submit(KernelModule m, long reqPtr)
    {
        if (!InGuest((ulong)reqPtr, ReqSegList)) return Eio;
        var req = Bytes((ulong)reqPtr, ReqSegList);
        uint dev = BinaryPrimitives.ReadUInt32LittleEndian(req[ReqDev..]);
        uint op = BinaryPrimitives.ReadUInt32LittleEndian(req[ReqOp..]);
        ulong sector = BinaryPrimitives.ReadUInt64LittleEndian(req[ReqSector..]);
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(req[ReqBytes..]);
        uint segs = BinaryPrimitives.ReadUInt32LittleEndian(req[ReqSegs..]);
        if (dev >= (uint)machine.Disks.Count) return Enodev;
        var disk = machine.Disks[(int)dev];
        if (op == OpFlush)
        {
            if (!disk.ReadOnly) lock (disk) disk.Stream.Flush();
            return 0;
        }
        if (op != OpRead && op != OpWrite) return Eopnotsupp;
        if (op == OpWrite && disk.ReadOnly) return Erofs;
        ulong size = (ulong)disk.Size;
        if (sector > size / SectorSize || length > size - sector * SectorSize) return Eio;
        if (!InGuest((ulong)reqPtr + ReqSegList, (ulong)segs * SegSize)) return Eio;
        long offset = (long)(sector * SectorSize);
        try
        {
            lock (disk)
            {
                for (uint i = 0; i < segs; i++)
                {
                    var seg = Bytes((ulong)reqPtr + ReqSegList + i * SegSize, SegSize);
                    ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(seg);
                    ulong n = BinaryPrimitives.ReadUInt64LittleEndian(seg[8..]);
                    if (!InGuest(addr, n)) return Eio;
                    var buf = Bytes(addr, n);
                    disk.Stream.Position = offset;
                    if (op == OpRead) disk.Stream.ReadExactly(buf);
                    else disk.Stream.Write(buf);
                    offset += (long)n;
                }
            }
        }
        catch (IOException)
        {
            return Eio;
        }
        return 0;
    }

    // ------------------------------------------------------------------ display (kwfb) and input (kwinput)

    public long wasm_driver_fb_init(KernelModule m) => machine.Display is null ? Enodev : 0;
    public int wasm_driver_fb_mode(KernelModule m) => machine.Display?.FbMode() ?? Absent<int>(nameof(wasm_driver_fb_mode));

    /// <summary>The framebuffer's pixels (0 at the last close) and mode; returns its physical size in mm (0: unknown).</summary>
    public int wasm_driver_fb_attach(KernelModule m, long pixels, int width, int height, int stride, int format) =>
        machine.Display?.FbAttach((ulong)pixels, (uint)width, (uint)height, (uint)stride, (uint)format) ?? Absent<int>(nameof(wasm_driver_fb_attach));

    public long wasm_driver_input_init(KernelModule m) => machine.Display is null ? Enodev : 0;
    public long wasm_driver_input_read(KernelModule m, long buf, long max) => machine.Display?.InputRead((ulong)buf, max) ?? Absent<long>(nameof(wasm_driver_input_read));

    public void wasm_driver_input_state(KernelModule m, int mask)
    {
        if (machine.Display is not { } d) Absent<int>(nameof(wasm_driver_input_state));
        else d.InputState(mask);
    }

    // ------------------------------------------------------------------ absent devices

    // ------------------------------------------------------------------ virtio (kwvirtio): virtio-gpu

    public int wasm_driver_virtio_init(KernelModule m, int index) => machine.Virtio?.Init(index) ?? 0;
    public long wasm_driver_virtio_features(KernelModule m, int dev) => machine.Virtio?.DeviceFeatures(dev) ?? 0;
    public int wasm_driver_virtio_set_features(KernelModule m, int dev, long features) => machine.Virtio?.SetFeatures(dev, features) ?? Enodev;
    public void wasm_driver_virtio_config(KernelModule m, int dev, int offset, long buf, int len, int write) => machine.Virtio?.Config(dev, offset, buf, len, write != 0);
    public void wasm_driver_virtio_status(KernelModule m, int dev, int status) => machine.Virtio?.SetStatus(dev, status);
    public int wasm_driver_virtio_queue_max(KernelModule m, int dev, int index) => machine.Virtio?.QueueMax(dev, index) ?? 0;
    public int wasm_driver_virtio_queue_set(KernelModule m, int dev, int index, int num, long desc, long avail, long used) =>
        machine.Virtio?.QueueSet(dev, index, num, desc, avail, used) ?? -2;
    public int wasm_driver_virtio_interrupt(KernelModule m, int dev) => machine.Virtio?.Interrupt(dev) ?? 0;
    public void wasm_driver_virtio_notify(KernelModule m, int dev, int index) => machine.Virtio?.Notify(dev, index);

    public int wasm_driver_serial_init(KernelModule m) => Enodev;
    public void wasm_driver_serial_set_signals(KernelModule m, int p0, int p1) => Absent<int>(nameof(wasm_driver_serial_set_signals));
    public int wasm_driver_serial_status(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_serial_status));
    public int wasm_driver_serial_read(KernelModule m, int p0, long p1, int p2) => Absent<int>(nameof(wasm_driver_serial_read));
    public int wasm_driver_serial_write(KernelModule m, int p0, long p1, int p2) => Absent<int>(nameof(wasm_driver_serial_write));
    public int wasm_driver_serial_open(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_serial_open));
    public void wasm_driver_serial_close(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_serial_close));
    public void wasm_driver_serial_config(KernelModule m, int p0, int p1, int p2) => Absent<int>(nameof(wasm_driver_serial_config));

    // ------------------------------------------------------------------ shared memory (kwshm)

    public int wasm_driver_shm_init(KernelModule m, int reqSize) => machine.Shm?.Init((uint)reqSize) ?? Enodev;
    public int wasm_driver_shm_request(KernelModule m, long buf, int max) => (int)(machine.Shm?.TakeRequest((ulong)buf, (uint)max) ?? 0);

    public void wasm_driver_shm_reply(KernelModule m, int tag, int result) => machine.Shm?.Answer((uint)tag, result);
    public void wasm_driver_shm_detach(KernelModule m, int id) => machine.Shm?.Detach((uint)id);

    public void wasm_driver_shm_attach(KernelModule m, int id, int flags, int gen, long size, long pages, int npages) =>
        machine.Shm?.Attach((uint)id, (uint)flags, (uint)gen, (ulong)size, (ulong)pages, (uint)npages);

    // ------------------------------------------------------------------ network (Ethernet frames)

    /// <summary>The driver's probe: the device's hardware address goes to <paramref name="mac"/>; a negative answer means no device.</summary>
    public long wasm_driver_net_init(KernelModule m, long mac)
    {
        if (!machine.HasNetwork || !InGuest((ulong)mac, 6)) return -1;
        CsLinux.Net.NetStack.GuestMac.CopyTo(Bytes((ulong)mac, 6));
        return 0;
    }

    /// <summary>The length of the next frame for the guest, or 0 when none waits.</summary>
    public long wasm_driver_net_rx_len(KernelModule m) => machine.PeekFrameLength();

    /// <summary>Hands the next frame to the guest: at most <paramref name="max"/> bytes go to <paramref name="buf"/> (none when it is 0); returns its length.</summary>
    public long wasm_driver_net_recv(KernelModule m, long buf, long max)
    {
        var frame = machine.TakeFrame();
        if (frame == null) return 0;
        if (buf != 0)
        {
            ulong n = Math.Min((ulong)frame.Length, (ulong)max);
            if (InGuest((ulong)buf, n)) frame.AsSpan(0, (int)n).CopyTo(Bytes((ulong)buf, n));
        }
        return frame.Length;
    }

    /// <summary>Takes one frame from the guest.</summary>
    public long wasm_driver_net_send(KernelModule m, long buf, long size)
    {
        if (config.EnginePort is { } port)
        {
            if (size is > 0 and <= Sandbox.EngineWire.MaxFrame && InGuest((ulong)buf, (ulong)size)) port.Send(Sandbox.EngineWire.GuestFrame, Bytes((ulong)buf, (ulong)size));
        }
        else if (machine.Net is { } net && size > 0 && InGuest((ulong)buf, (ulong)size))
        {
            machine.Det?.Sent(Bytes((ulong)buf, (ulong)size));
            net.Input(Bytes((ulong)buf, (ulong)size));
        }
        return size;
    }

    public int wasm_driver_usb_init(KernelModule m) => Enodev;
    public int wasm_driver_usb_port(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_usb_port));
    public void wasm_driver_usb_cancel(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_usb_cancel));
    public int wasm_driver_usb_port_op(KernelModule m, int p0, int p1) => Absent<int>(nameof(wasm_driver_usb_port_op));
    public int wasm_driver_usb_reap(KernelModule m, long p0, int p1) => Absent<int>(nameof(wasm_driver_usb_reap));
    public int wasm_driver_usb_changed(KernelModule m) => Absent<int>(nameof(wasm_driver_usb_changed));
    public int wasm_driver_usb_submit(KernelModule m, long p0) => Absent<int>(nameof(wasm_driver_usb_submit));

    public long wasm_driver_camera_init(KernelModule m) => Enodev;
    public long wasm_driver_camera_frame(KernelModule m, long p0, long p1, long p2, long p3) => Absent<long>(nameof(wasm_driver_camera_frame));
    public void wasm_driver_camera_stream(KernelModule m, int p0, int p1, int p2, int p3, int p4, int p5, int p6) => Absent<int>(nameof(wasm_driver_camera_stream));

    public int wasm_driver_bt_init(KernelModule m) => Enodev;
    public int wasm_driver_bt_status(KernelModule m) => Absent<int>(nameof(wasm_driver_bt_status));
    public int wasm_driver_bt_info(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_bt_info));
    public int wasm_driver_bt_rx_len(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_bt_rx_len));
    public int wasm_driver_bt_recv(KernelModule m, int p0, long p1, int p2) => Absent<int>(nameof(wasm_driver_bt_recv));
    public int wasm_driver_bt_open(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_bt_open));
    public void wasm_driver_bt_close(KernelModule m, int p0) => Absent<int>(nameof(wasm_driver_bt_close));
    public int wasm_driver_bt_send(KernelModule m, int p0, long p1, int p2) => Absent<int>(nameof(wasm_driver_bt_send));

    // ------------------------------------------------------------------ sound (kwsnd), playback only

    /// <summary>The card's probe: the host's preferred rate (0: none); no capture bit, so no capture substream.</summary>
    public long wasm_driver_sound_init(KernelModule m) => machine.Sound is null ? Enodev : 0;
    public void wasm_driver_sound_capture_event(KernelModule m, int p0, int p1, int p2, int p3) => Absent<int>(nameof(wasm_driver_sound_capture_event));

    public void wasm_driver_sound_event(KernelModule m, int ev, int rate, int channels, int format)
    {
        if (machine.Sound is not { } s) Absent<int>(nameof(wasm_driver_sound_event));
        else s.Event(ev, rate, channels, format);
    }

    public long wasm_driver_sound_read(KernelModule m, long p0, long p1) => Absent<long>(nameof(wasm_driver_sound_read));
    public long wasm_driver_sound_write(KernelModule m, long buf, long bytes) => machine.Sound?.Write((ulong)buf, bytes) ?? Absent<long>(nameof(wasm_driver_sound_write));

    /// <summary>vsock: the driver's probe, with the guest's CID and the largest packet it takes.</summary>
    public int wasm_driver_vsock_init(KernelModule m, int guestCid, int maxPacket)
    {
        machine.Vsock.GuestReady((uint)guestCid, (int)(uint)maxPacket);
        config.EnginePort?.Send(Sandbox.EngineWire.Message(Sandbox.EngineWire.GuestReady, w =>
        {
            w.Write((ulong)(uint)guestCid);
            w.Write(maxPacket);
        }));
        return 0;
    }

    /// <summary>Takes one packet from the guest: header and payload are copied before the call returns.</summary>
    public int wasm_driver_vsock_send(KernelModule m, long hdr, long data, int length)
    {
        if (!machine.Memory.TryCheck((ulong)hdr, VsockHost.HeaderSize) || !machine.Memory.TryCheck((ulong)data, (uint)length)) return Eio;
        if (config.EnginePort is { } port)
        {
            if ((uint)length > Sandbox.EngineWire.MaxPacket - VsockHost.HeaderSize) return Eio;
            port.Send(Sandbox.EngineWire.GuestPacket, new ReadOnlySpan<byte>(Mem + hdr, VsockHost.HeaderSize), new ReadOnlySpan<byte>(Mem + data, length));
            return 0;
        }
        var pkt = new byte[VsockHost.HeaderSize + length];
        new ReadOnlySpan<byte>(Mem + hdr, VsockHost.HeaderSize).CopyTo(pkt);
        new ReadOnlySpan<byte>(Mem + data, length).CopyTo(pkt.AsSpan(VsockHost.HeaderSize));
        machine.Det?.Sent(pkt);
        machine.Vsock.HandlePacket(pkt);
        return 0;
    }

    /// <summary>The length of the next packet for the guest, or 0 when none waits.</summary>
    public int wasm_driver_vsock_rx_len(KernelModule m) => machine.PeekVsockPacket()?.Length ?? 0;

    /// <summary>Hands the next packet to the guest: at most max bytes of it are copied, and its length is returned.</summary>
    public int wasm_driver_vsock_recv(KernelModule m, long buf, int max)
    {
        var pkt = machine.TakeVsockPacket();
        if (pkt is null) return 0;
        int n = Math.Min(pkt.Length, (int)(uint)max);
        if (!machine.Memory.TryCheck((ulong)buf, (uint)n)) return Eio;
        pkt.AsSpan(0, n).CopyTo(new Span<byte>(Mem + buf, n));
        return pkt.Length;
    }

    /// <summary>Whether a connection survives a snapshot restore: none does.</summary>
    public int wasm_driver_vsock_keep(KernelModule m, int p0, int p1) => 0;
}
