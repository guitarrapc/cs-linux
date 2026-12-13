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
        if (!cfg.Enabled) return;
        var backend = new EgressBackend(new NetRules(cfg.Allow, cfg.Deny), cfg.Permit);
        _net = new NetStack(backend, DeliverFrames);
    }

    /// <summary>Queues frames for the guest and raises the interrupt when the queue was empty; any thread may call it.</summary>
    private void DeliverFrames(List<byte[]> frames)
    {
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
