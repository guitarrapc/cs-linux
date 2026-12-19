namespace CsLinux.Net;

// What the tests (tests/CsLinux.Tests/NetStack*Tests.cs) look at inside the stack, as go-linux's
// internal/netstack tests look at its fields.
internal sealed partial class NetStack
{
    internal int TcpCount
    {
        get
        {
            lock (_mu) return _tcp.Count;
        }
    }

    internal int UdpCount
    {
        get
        {
            lock (_mu) return _udp.Count;
        }
    }

    internal int LookupsInFlight
    {
        get
        {
            lock (_mu) return _lookups;
        }
    }

    internal bool SweepDue
    {
        get
        {
            lock (_mu) return _udpSweep != null;
        }
    }

    internal bool HasFlow(ushort guestPort, uint ip, ushort port)
    {
        lock (_mu) return _udp.ContainsKey(new FlowKey(guestPort, ip, port));
    }

    /// <summary>Makes a flow's last datagram as long ago as <paramref name="ago"/>.</summary>
    internal void AgeFlow(ushort guestPort, uint ip, ushort port, TimeSpan ago)
    {
        lock (_mu) _udp[new FlowKey(guestPort, ip, port)].LastActive = Environment.TickCount64 - (long)ago.TotalMilliseconds;
    }

    /// <summary>A connection's right edge of the guest's window and its send ring's length and size (null: no such connection).</summary>
    internal (uint SndWL, int RingCapacity, int RingSize)? Connection(ushort guestPort, uint ip, ushort port)
    {
        lock (_mu)
            return _tcp.TryGetValue(new FlowKey(guestPort, ip, port), out var c) ? (c.SndWL, c.SendQueue.Capacity, c.SendQueue.Size) : null;
    }
}
