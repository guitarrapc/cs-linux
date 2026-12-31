using System.Buffers.Binary;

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

    /// <summary>
    /// Every DHCP reply has the UDP checksum 0, as one transaction ID in 65536 makes it: the reply's
    /// flags, which the client does not read, are what the checksum is without them.
    /// </summary>
    internal bool ZeroDhcpSums { get; init; }

    private static void ZeroSum(byte[] reply)
    {
        var p = new byte[8 + reply.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, 67);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), 68);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(4), (ushort)p.Length);
        reply.CopyTo(p, 8);
        p.AsSpan(8 + 10, 2).Clear();
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10), TransportSum(p, GatewayIP, Broadcast, ProtoUdp));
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
