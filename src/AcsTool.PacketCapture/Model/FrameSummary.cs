using System.Net;
using System.Net.Sockets;
using AcsTool.PacketCapture.Backend;

namespace AcsTool.PacketCapture.Model;

/// <summary>Transport protocol of a frame (design §6.1). <see cref="Icmp"/> covers ICMPv4 and ICMPv6.</summary>
public enum TransportKind
{
    Other,
    Tcp,
    Udp,
    Icmp,
}

/// <summary>TCP header flags (low 9 bits of the data-offset/flags word).</summary>
[Flags]
public enum TcpFlags : ushort
{
    None = 0,
    Fin = 0x001,
    Syn = 0x002,
    Rst = 0x004,
    Psh = 0x008,
    Ack = 0x010,
    Urg = 0x020,
    Ece = 0x040,
    Cwr = 0x080,
    Ns = 0x100,
}

/// <summary>Direction of a TCP segment relative to the conversation's client (the SYN sender). Set by the stream tracker (PT1.4).</summary>
public enum StreamDirection
{
    Unknown,
    ClientToServer,
    ServerToClient,
}

/// <summary>Per-frame hints. The decoder sets <see cref="Malformed"/>, <see cref="Rst"/>, <see cref="ZeroWindow"/>, <see cref="Fragmented"/>; the rest come from the stream tracker.</summary>
[Flags]
public enum FrameHints
{
    None = 0,
    Malformed = 1 << 0,
    Retransmission = 1 << 1,
    ZeroWindow = 1 << 2,
    Rst = 1 << 3,
    BadChecksum = 1 << 4,

    /// <summary>IPv4 fragment (MF set or non-zero offset) or IPv6 Fragment header.</summary>
    Fragmented = 1 << 5,

    /// <summary>The captured bytes end before the length declared by IP/UDP/TCP (snap length or cut frame).</summary>
    Truncated = 1 << 6,

    /// <summary>PT1.4: the segment starts past the next expected sequence number (gap), or arrives late and fills a gap.</summary>
    OutOfOrder = 1 << 7,

    /// <summary>PT1.4: a SYN without a SYN-ACK, and this timestamped frame of the conversation is ≥ 3 s after that SYN.</summary>
    SynUnanswered = 1 << 8,

    /// <summary>PT1.4: payload in a direction that already sent a FIN.</summary>
    DataAfterFin = 1 << 9,

    /// <summary>PT1.4: a SYN/SYN-ACK starts a new stream on a 4-tuple that had an earlier stream (Wireshark "Port numbers reused").</summary>
    PortNumbersReused = 1 << 10,
}

/// <summary>
/// Light per-frame summary computed once on the ingest thread (design §6.1). <see cref="PayloadLength"/> is the transport
/// payload length (TCP segment length / UDP payload / ICMP body) within the captured bytes. <see cref="StreamId"/> is -1 and
/// <see cref="Direction"/> is <see cref="StreamDirection.Unknown"/> until the TCP stream tracker (PT1.4) assigns them.
/// </summary>
public readonly record struct FrameSummary(
    LinkKind Link,
    AddressFamily Family,
    IPAddress? Src,
    IPAddress? Dst,
    ushort SrcPort,
    ushort DstPort,
    TransportKind Transport,
    TcpFlags Flags,
    uint Seq,
    uint Ack,
    ushort Window,
    int PayloadLength,
    int StreamId,
    StreamDirection Direction,
    FrameHints Hints);
