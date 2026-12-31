using CsLinux.Net;

namespace CsLinux;

/// <summary>The kernel's network device: a frame pipe between the kernel's driver and the network stack.</summary>
public sealed partial class Machine
{
    private const int IrqNet = 2;
    /// <summary>
    /// Frames waiting for the guest. A guest that does not take its frames loses the ones beyond
    /// it, as on a real link; TCP sends them again.
    /// </summary>
    private const int MaxQueuedFrames = 4096;

    private NetStack? _net;
    private readonly Queue<byte[]> _netToGuest = new();

    internal NetStack? Net => _net;

    private void StartNetwork()
    {
        var cfg = _config.Network;
        // A restored machine has the device it was saved with, whatever the config says now: one
        // with nothing allowed reaches nothing through it.
        if (!(_restoredFrom?.Network ?? cfg.Enabled)) return;
        INetBackend backend = new EgressBackend(new NetRules(cfg.Allow, cfg.Deny), cfg.Permit, cfg.Connect, cfg.Proxy) { HostLookup = cfg.HostLookup, HostDial = cfg.HostDial };
        if (cfg.Join is { } network)
        {
            if (string.IsNullOrEmpty(cfg.Name)) throw new ArgumentException("a machine that joins a network needs a Name on it");
            network.Join(cfg.Name, [.. cfg.Aliases], cfg.Disconnected, this);
            backend = new MachineNetwork.Backend(network, cfg.Name, backend);
        }
        _net = new NetStack(backend, DeliverFrames) { ZeroDhcpSums = cfg.ZeroDhcpSums };
    }

    /// <summary>Queues frames for the guest and raises the interrupt when the queue was empty; any thread may call it.</summary>
    private void DeliverFrames(List<byte[]> frames)
    {
        // A deterministic guest gets them at its next idle.
        if (_det != null)
        {
            foreach (var f in frames) Hold(HostChannel.Net, f);
            return;
        }
        ReleaseFrames(frames);
    }

    private void ReleaseFrames(List<byte[]> frames)
    {
        if (_engine != null)
        {
            _engine.SendFrames(frames);
            return;
        }
        bool wasEmpty;
        lock (_netToGuest)
        {
            wasEmpty = _netToGuest.Count == 0;
            foreach (var f in frames)
            {
                if (_netToGuest.Count >= MaxQueuedFrames) break;
                _netToGuest.Enqueue(f);
            }
        }
        if (wasEmpty) RaiseIrqs(1 << IrqNet);
    }

    /// <summary>The length of the next frame for the guest, or 0.</summary>
    internal int PeekFrameLength()
    {
        lock (_netToGuest) return _netToGuest.TryPeek(out var f) ? f.Length : 0;
    }

    internal byte[]? TakeFrame()
    {
        lock (_netToGuest) return _netToGuest.TryDequeue(out var f) ? f : null;
    }
}
