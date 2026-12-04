using System.Net;
using System.Net.Sockets;

namespace AcsTool.PacketCapture.Model;

/// <summary>
/// Canonical TCP 4-tuple (design §6.1): the lower endpoint (address family, address bytes, port) comes first, so both
/// directions of a connection map to the same key. IPv4 and IPv6 endpoints are never equal.
/// </summary>
public readonly record struct TcpStreamKey
{
    private TcpStreamKey(IPAddress a, ushort portA, IPAddress b, ushort portB)
    {
        A = a;
        PortA = portA;
        B = b;
        PortB = portB;
    }

    public IPAddress A { get; }

    public ushort PortA { get; }

    public IPAddress B { get; }

    public ushort PortB { get; }

    /// <summary>Builds the canonical key for a segment from <paramref name="src"/>:<paramref name="srcPort"/>.</summary>
    public static TcpStreamKey Create(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort)
    {
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(dst);
        return CompareEndpoints(src, srcPort, dst, dstPort) <= 0
            ? new TcpStreamKey(src, srcPort, dst, dstPort)
            : new TcpStreamKey(dst, dstPort, src, srcPort);
    }

    /// <summary>Total order on endpoints: family, then address bytes (big-endian), then port.</summary>
    public static int CompareEndpoints(IPAddress a, ushort portA, IPAddress b, ushort portB)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var fa = a.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 0;
        var fb = b.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 0;
        if (fa != fb)
        {
            return fa - fb;
        }
        Span<byte> ba = stackalloc byte[16];
        Span<byte> bb = stackalloc byte[16];
        a.TryWriteBytes(ba, out var la);
        b.TryWriteBytes(bb, out var lb);
        var c = ba[..la].SequenceCompareTo(bb[..lb]);
        return c != 0 ? c : portA.CompareTo(portB);
    }
}
