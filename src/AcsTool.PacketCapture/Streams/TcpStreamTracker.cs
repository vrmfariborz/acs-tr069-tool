using System.Net;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Streams;

/// <summary>What the stream tracker decided for one frame (PT1.4).</summary>
/// <param name="Summary">The frame summary with <see cref="FrameSummary.StreamId"/>, <see cref="FrameSummary.Direction"/> and stream hints filled in.</param>
/// <param name="RelativeBases">Relative sequence/acknowledgment bases for this segment (null when the frame is not TCP or its TCP header is unusable).</param>
/// <param name="IsRequestStart">True when this segment is a new request-start segment (client→server payload starting with an HTTP method token, not a retransmission).</param>
/// <param name="State">Conversation state after this frame (Partial when there is no conversation).</param>
public readonly record struct TcpSegmentResult(
    FrameSummary Summary,
    TcpRelativeBases? RelativeBases,
    bool IsRequestStart,
    TcpConversationState State);

/// <summary>
/// TCP stream tracker (PT1.4, design §6.1 and §10.1): assigns Wireshark-like <c>tcp.stream</c> ids (a SYN or SYN-ACK on a 4-tuple
/// whose current stream saw a FIN/RST, or whose sequence number differs from that direction's base, starts a new stream),
/// client/server roles, direction, per-direction byte counts, conversation state, analysis hints (retransmission, out-of-order,
/// zero window, RST, "SYN unanswered ≥ 3 s", "data after FIN"), request-start segments and relative-sequence bases.
/// <para>
/// Bounded (deferred PT1.3 n4): at most <see cref="MaxConversations"/> conversations are kept; the least recently used
/// conversation is evicted. Per direction at most <see cref="MaxSeenRanges"/> received sequence ranges are kept, and per
/// conversation at most <see cref="MaxRequestStarts"/> request starts.
/// </para>
/// <para>Never throws for any frame content. Not thread-safe: call it from the single ingest thread in arrival order.</para>
/// </summary>
public sealed class TcpStreamTracker
{
    public const int DefaultMaxConversations = 65_536;

    /// <summary>Received sequence ranges kept per direction for retransmission / out-of-order detection.</summary>
    public const int MaxSeenRanges = 32;

    public const int MaxRequestStarts = 1_024;

    /// <summary>"SYN unanswered" threshold.</summary>
    public static readonly TimeSpan SynUnansweredThreshold = TimeSpan.FromSeconds(3);

    private static readonly string[] Methods =
        ["GET", "POST", "PUT", "DELETE", "HEAD", "OPTIONS", "PATCH", "CONNECT", "TRACE"];

    private readonly int _maxConversations;
    private readonly Dictionary<TcpStreamKey, Conversation> _current = [];
    private readonly Dictionary<int, Conversation> _byId = [];
    private readonly LinkedList<Conversation> _lru = []; // first = most recently used
    private int _nextStreamId;
    private long _evicted;

    public TcpStreamTracker(int maxConversations = DefaultMaxConversations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConversations, 1);
        _maxConversations = maxConversations;
    }

    public int MaxConversations => _maxConversations;

    /// <summary>Conversations currently kept.</summary>
    public int ConversationCount => _byId.Count;

    /// <summary>Conversations evicted so far because the cap was reached.</summary>
    public long EvictedConversations => _evicted;

    /// <summary>Tracks one captured frame (link type from the frame's summary).</summary>
    public TcpSegmentResult Track(CapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Track(frame.Number, frame.TimestampTicksUtc, frame.HasTimestamp, frame.Data, frame.Summary.Link);
    }

    /// <summary>Tracks one live frame; <paramref name="link"/> is <see cref="ICaptureSession.LinkType"/>.</summary>
    public TcpSegmentResult Track(in RawFrame frame, long number, LinkKind link) =>
        Track(number, frame.TimestampTicksUtc, true, frame.Data.Span, link);

    /// <summary>Tracks one file frame; <paramref name="link"/> is the frame interface's <see cref="CaptureFileInterface.Link"/>.</summary>
    public TcpSegmentResult Track(CaptureFileFrame frame, long number, LinkKind link)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Track(number, frame.TimestampTicksUtc, frame.HasTimestamp, frame.Data, link);
    }

    /// <summary>Tracks one frame. Never throws for any frame content.</summary>
    public TcpSegmentResult Track(long number, long timestampTicksUtc, bool hasTimestamp, ReadOnlySpan<byte> frame, LinkKind link)
    {
        try
        {
            return TrackCore(number, timestampTicksUtc, hasTimestamp, frame, link);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Defensive: the tracker must never kill the ingest thread. Fall back to the plain decoder summary (StreamId -1).
            FrameSummary s;
            try
            {
                s = FrameDecoder.Summarize(frame, link);
            }
            catch (Exception inner) when (inner is not OutOfMemoryException)
            {
                s = default;
            }
            return new TcpSegmentResult(s with { StreamId = -1, Direction = StreamDirection.Unknown }, null, false, TcpConversationState.Partial);
        }
    }

    /// <summary>Test hook: number of received sequence ranges kept for a conversation direction.</summary>
    internal int SeenRangeCountForTest(int streamId, bool fromClient)
    {
        if (!_byId.TryGetValue(streamId, out var c))
        {
            return 0;
        }
        var index = fromClient ? c.ClientIndex : 1 - c.ClientIndex;
        return c.Directions[index].RangeCount;
    }

    /// <summary>Snapshot of a kept conversation, or null when unknown or evicted.</summary>
    public TcpConversation? GetConversation(int streamId) => _byId.TryGetValue(streamId, out var c) ? c.Snapshot() : null;

    /// <summary>Snapshots of all kept conversations, ordered by stream id.</summary>
    public IReadOnlyList<TcpConversation> GetConversations()
    {
        var list = new List<TcpConversation>(_byId.Count);
        foreach (var c in _byId.Values)
        {
            list.Add(c.Snapshot());
        }
        list.Sort((x, y) => x.StreamId.CompareTo(y.StreamId));
        return list;
    }

    private TcpSegmentResult TrackCore(long number, long ticks, bool hasTimestamp, ReadOnlySpan<byte> frame, LinkKind link)
    {
        var p = new FrameParser(frame, link);
        var summary = p.ToSummary();
        var t = p.Transport;
        if (t.Kind != TransportKind.Tcp || summary.Src is null || summary.Dst is null
            || (summary.Hints.HasFlag(FrameHints.Fragmented) && p.Ip.FragmentOffset != 0)
            || t.HeaderLength < 14)
        {
            // Not TCP, a non-first IP fragment, or a TCP header cut before the flags (fewer than 14 bytes): no stream.
            return new TcpSegmentResult(summary with { StreamId = -1, Direction = StreamDirection.Unknown }, null, false, TcpConversationState.Partial);
        }

        var src = summary.Src;
        var dst = summary.Dst;
        var key = TcpStreamKey.Create(src, t.SrcPort, dst, t.DstPort);
        var flags = t.Flags;
        var syn = flags.HasFlag(TcpFlags.Syn);
        var ack = flags.HasFlag(TcpFlags.Ack);
        var fin = flags.HasFlag(TcpFlags.Fin);
        var rst = flags.HasFlag(TcpFlags.Rst);
        var payloadLength = t.BogusDataOffset ? 0 : Math.Max(0, t.PayloadLength);

        var hints = summary.Hints;
        _current.TryGetValue(key, out var conv);
        var reused = false;
        if (conv is not null && syn)
        {
            var dir = conv.DirectionOf(src, t.SrcPort);
            var d = conv.Directions[dir];
            if (d.BaseSet && (d.Base != t.Seq || conv.SawFin || conv.SawRst))
            {
                // Wireshark: a SYN/SYN-ACK whose seq differs from that direction's base, or after a FIN/RST, starts a new stream.
                conv = null;
                reused = true;
            }
        }
        if (conv is null)
        {
            conv = CreateConversation(key, src, t.SrcPort, dst, t.DstPort, number, ticks, hasTimestamp);
        }
        Touch(conv);
        if (reused)
        {
            conv.PortNumbersReused = true;
            hints |= FrameHints.PortNumbersReused;
        }

        // Roles: SYN sender = client; SYN-ACK sender = server; otherwise keep / lower-port heuristic.
        var fromSource = conv.DirectionOf(src, t.SrcPort);
        if (!conv.RolesFromSyn)
        {
            if (syn && !ack)
            {
                conv.SetClient(fromSource);
                conv.RolesFromSyn = true;
            }
            else if (syn && ack)
            {
                conv.SetClient(1 - fromSource);
                conv.RolesFromSyn = true;
            }
        }
        var sourceIsClient = fromSource == conv.ClientIndex;
        var direction = sourceIsClient ? StreamDirection.ClientToServer : StreamDirection.ServerToClient;
        var fwd = conv.Directions[fromSource];
        var rev = conv.Directions[1 - fromSource];

        // Relative-sequence bases (Wireshark's first-segment rule).
        if (!fwd.BaseSet)
        {
            fwd.Base = TcpRelativeBases.BaseForFirstSegment(t.Seq, syn);
            fwd.BaseSet = true;
        }
        if (ack && !rev.BaseSet)
        {
            rev.Base = unchecked(t.Ack - 1);
            rev.BaseSet = true;
        }
        var bases = new TcpRelativeBases(fwd.Base, rev.BaseSet ? rev.Base : 0);

        // Sequence analysis in this direction.
        var seqLen = (long)payloadLength + (syn ? 1 : 0) + (fin ? 1 : 0);
        var retransmission = false;
        if (seqLen > 0)
        {
            var analysis = fwd.Analyse(t.Seq, seqLen, syn || fin);
            retransmission = analysis.Retransmission;
            if (analysis.Gap)
            {
                conv.Gaps++;
            }
            if (retransmission)
            {
                hints |= FrameHints.Retransmission;
                conv.Retransmissions++;
            }
            else if (analysis.OutOfOrder)
            {
                hints |= FrameHints.OutOfOrder;
                conv.OutOfOrder++;
            }
        }
        if (fwd.FinSeen && payloadLength > 0)
        {
            hints |= FrameHints.DataAfterFin;
        }
        if (fin)
        {
            fwd.FinSeen = true;
            conv.SawFin = true;
        }
        if (rst)
        {
            conv.SawRst = true;
        }
        if (summary.Hints.HasFlag(FrameHints.ZeroWindow))
        {
            conv.ZeroWindows++;
        }

        // Handshake / state.
        if (syn && !ack)
        {
            if (!conv.SawSyn)
            {
                conv.SawSyn = true;
                conv.SynTicks = ticks;
                conv.SynHasTimestamp = hasTimestamp;
                conv.SynFrame = number;
            }
        }
        if (syn && ack)
        {
            conv.SawSynAck = true;
        }
        if (!syn && ack && conv.SawSynAck && sourceIsClient)
        {
            conv.HandshakeComplete = true;
        }
        if (payloadLength > 0 && (conv.SawSyn || conv.SawSynAck))
        {
            conv.SawDataAfterSyn = true;
        }

        // SYN unanswered: a SYN without a SYN-ACK and ≥ 3 s on this later timestamped frame.
        if (conv.SawSyn && !conv.SawSynAck && !conv.SawRst && conv.SynHasTimestamp && hasTimestamp
            && ticks >= conv.SynTicks && ticks - conv.SynTicks >= SynUnansweredThreshold.Ticks && number != conv.SynFrame)
        {
            conv.SynUnanswered = true;
            hints |= FrameHints.SynUnanswered;
        }

        // Counters.
        conv.LastFrame = number;
        conv.FrameCount++;
        if (hasTimestamp)
        {
            conv.LastTicks = ticks;
            conv.HasTimestamps = true;
        }
        if (sourceIsClient)
        {
            conv.BytesC2S += payloadLength;
        }
        else
        {
            conv.BytesS2C += payloadLength;
        }

        // Request starts.
        var requestStart = false;
        if (sourceIsClient && payloadLength > 0 && !retransmission
            && StartsWithMethodToken(frame, t.PayloadOffset, payloadLength)
            && !conv.HasRequestStartAt(bases.RelativeSequence(t.Seq)))
        {
            var rel = bases.RelativeSequence(t.Seq);
            if (conv.RequestStarts.Count < MaxRequestStarts)
            {
                conv.RequestStarts.Add(new RequestStart(number, rel));
                requestStart = true;
            }
            else
            {
                conv.DroppedRequestStarts++;
            }
        }

        conv.State = conv.ComputeState();
        var result = summary with { StreamId = conv.StreamId, Direction = direction, Hints = hints };
        return new TcpSegmentResult(result, bases, requestStart, conv.State);
    }

    private Conversation CreateConversation(TcpStreamKey key, IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, long number, long ticks, bool hasTimestamp)
    {
        var conv = new Conversation
        {
            StreamId = _nextStreamId++,
            Key = key,
            FirstFrame = number,
            LastFrame = number,
            FirstTicks = ticks,
            LastTicks = ticks,
            HasTimestamps = hasTimestamp,
        };
        conv.Endpoints[0] = new IPEndPoint(src, srcPort);
        conv.Endpoints[1] = new IPEndPoint(dst, dstPort);
        // Lower-port heuristic: the lower port is the server; equal ports → the lower endpoint (canonical order) is the server.
        var cmp = TcpStreamKey.CompareEndpoints(src, srcPort, dst, dstPort);
        if (srcPort != dstPort)
        {
            conv.ClientIndex = srcPort > dstPort ? 0 : 1;
        }
        else
        {
            conv.ClientIndex = cmp > 0 ? 0 : 1;
        }
        conv.LruNode = _lru.AddFirst(conv);
        _byId[conv.StreamId] = conv;
        _current[key] = conv;
        EvictIfNeeded();
        return conv;
    }

    private void Touch(Conversation conv)
    {
        if (conv.LruNode is { } node && node.List is not null && _lru.First != node)
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private void EvictIfNeeded()
    {
        while (_byId.Count > _maxConversations && _lru.Last is { } last)
        {
            var victim = last.Value;
            _lru.RemoveLast();
            victim.LruNode = null;
            _byId.Remove(victim.StreamId);
            if (_current.TryGetValue(victim.Key, out var cur) && ReferenceEquals(cur, victim))
            {
                _current.Remove(victim.Key);
            }
            _evicted++;
        }
    }

    private static bool StartsWithMethodToken(ReadOnlySpan<byte> frame, int offset, int length)
    {
        if (offset < 0 || length <= 0 || offset + length > frame.Length)
        {
            return false;
        }
        var payload = frame.Slice(offset, length);
        foreach (var m in Methods)
        {
            if (payload.Length > m.Length && payload[m.Length] == (byte)' ')
            {
                var match = true;
                for (var i = 0; i < m.Length; i++)
                {
                    if (payload[i] != (byte)m[i])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    return true;
                }
            }
        }
        return false;
    }
}
