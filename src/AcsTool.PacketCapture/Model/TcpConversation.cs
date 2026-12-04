using System.Net;

namespace AcsTool.PacketCapture.Model;

/// <summary>State of a TCP conversation (design §6.1).</summary>
public enum TcpConversationState
{
    /// <summary>A SYN (without ACK) was seen; no SYN-ACK yet.</summary>
    SynSent,

    /// <summary>Handshake completed (SYN-ACK and the ACK of the handshake) or data seen on a connection that started with a SYN.</summary>
    Established,

    /// <summary>A FIN was seen in one direction.</summary>
    FinWait,

    /// <summary>FINs were seen in both directions.</summary>
    Closed,

    /// <summary>An RST was seen.</summary>
    Reset,

    /// <summary>The capture started mid-stream: no SYN was seen for this conversation.</summary>
    Partial,
}

/// <summary>
/// A client→server TCP segment whose payload starts with an HTTP method token (design §6.3 item 2). <see cref="Sequence"/> is
/// the segment's relative sequence number; retransmissions of a recorded request start are not recorded again.
/// </summary>
public readonly record struct RequestStart(long FrameNumber, uint Sequence);

/// <summary>
/// Immutable snapshot of one TCP conversation (one stream id), design §6.1. Handed to readers by
/// <c>TcpStreamTracker.GetConversation</c>/<c>GetConversations</c>; counters stay valid after frames are evicted from the store.
/// </summary>
public sealed class TcpConversation
{
    public required int StreamId { get; init; }

    public required TcpStreamKey Key { get; init; }

    /// <summary>The SYN sender; without a SYN, the endpoint with the higher port (lower port = server heuristic).</summary>
    public required IPEndPoint Client { get; init; }

    public required IPEndPoint Server { get; init; }

    /// <summary>True when <see cref="Client"/>/<see cref="Server"/> come from a SYN or SYN-ACK, false when from the port heuristic.</summary>
    public bool RolesFromSyn { get; init; }

    public long FirstFrame { get; init; }

    public long LastFrame { get; init; }

    public long FrameCount { get; init; }

    /// <summary>Timestamp of the first/last frame (UTC ticks); meaningful only when <see cref="HasTimestamps"/>.</summary>
    public long FirstTicks { get; init; }

    public long LastTicks { get; init; }

    public bool HasTimestamps { get; init; }

    /// <summary>TCP payload bytes captured in the client→server direction (retransmissions included).</summary>
    public long BytesClientToServer { get; init; }

    public long BytesServerToClient { get; init; }

    public TcpConversationState State { get; init; }

    public int Retransmissions { get; init; }

    public int OutOfOrder { get; init; }

    public int ZeroWindows { get; init; }

    /// <summary>Sequence gaps seen in either direction (segments that started past the next expected sequence number).</summary>
    public int Gaps { get; init; }

    /// <summary>A SYN was seen without a SYN-ACK and ≥ 3 s passed on a later timestamped frame of this conversation.</summary>
    public bool SynUnanswered { get; init; }

    public IReadOnlyList<RequestStart> RequestStarts { get; init; } = [];

    /// <summary>This stream started with a SYN/SYN-ACK on a 4-tuple that had an earlier stream (Wireshark "Port numbers reused").</summary>
    public bool PortNumbersReused { get; init; }

    /// <summary>Request starts dropped because the per-conversation cap was reached.</summary>
    public int DroppedRequestStarts { get; init; }
}
