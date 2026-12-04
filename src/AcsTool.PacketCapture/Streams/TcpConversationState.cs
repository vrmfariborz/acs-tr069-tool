using System.Net;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Streams;

/// <summary>Mutable conversation state owned by <see cref="TcpStreamTracker"/>.</summary>
internal sealed class Conversation
{
    public int StreamId;
    public TcpStreamKey Key;
    public readonly IPEndPoint[] Endpoints = new IPEndPoint[2]; // [0] = first segment's source, [1] = its destination
    public int ClientIndex;
    public bool RolesFromSyn;
    public readonly DirectionState[] Directions = [new(), new()];
    public LinkedListNode<Conversation>? LruNode;

    public long FirstFrame;
    public long LastFrame;
    public long FrameCount;
    public long FirstTicks;
    public long LastTicks;
    public bool HasTimestamps;

    public long BytesC2S;
    public long BytesS2C;
    public int Retransmissions;
    public int OutOfOrder;
    public int ZeroWindows;
    public int Gaps;
    public bool SawFin;
    public bool SawRst;
    public bool SawSyn;
    public bool SawSynAck;
    public bool HandshakeComplete;
    public bool SawDataAfterSyn;
    public bool SynUnanswered;
    public bool PortNumbersReused;
    public long SynFrame;
    public long SynTicks;
    public bool SynHasTimestamp;
    public TcpConversationState State;
    public readonly List<RequestStart> RequestStarts = [];
    public int DroppedRequestStarts;

    /// <summary>Index (0/1) of the endpoint <paramref name="address"/>:<paramref name="port"/>.</summary>
    public int DirectionOf(IPAddress address, ushort port) =>
        Endpoints[0].Port == port && Endpoints[0].Address.Equals(address) ? 0 : 1;

    public void SetClient(int index) => ClientIndex = index;

    public bool HasRequestStartAt(uint relativeSequence)
    {
        foreach (var r in RequestStarts)
        {
            if (r.Sequence == relativeSequence)
            {
                return true;
            }
        }
        return false;
    }

    public TcpConversationState ComputeState()
    {
        if (SawRst)
        {
            return TcpConversationState.Reset;
        }
        var fins = (Directions[0].FinSeen ? 1 : 0) + (Directions[1].FinSeen ? 1 : 0);
        if (fins == 2)
        {
            return TcpConversationState.Closed;
        }
        if (fins == 1)
        {
            return TcpConversationState.FinWait;
        }
        if (!SawSyn && !SawSynAck)
        {
            return TcpConversationState.Partial;
        }
        if (SawSynAck && (HandshakeComplete || SawDataAfterSyn))
        {
            return TcpConversationState.Established;
        }
        return TcpConversationState.SynSent;
    }

    public TcpConversation Snapshot() => new()
    {
        StreamId = StreamId,
        Key = Key,
        Client = Endpoints[ClientIndex],
        Server = Endpoints[1 - ClientIndex],
        RolesFromSyn = RolesFromSyn,
        FirstFrame = FirstFrame,
        LastFrame = LastFrame,
        FrameCount = FrameCount,
        FirstTicks = FirstTicks,
        LastTicks = LastTicks,
        HasTimestamps = HasTimestamps,
        BytesClientToServer = BytesC2S,
        BytesServerToClient = BytesS2C,
        State = State,
        Retransmissions = Retransmissions,
        OutOfOrder = OutOfOrder,
        ZeroWindows = ZeroWindows,
        Gaps = Gaps,
        SynUnanswered = SynUnanswered,
        PortNumbersReused = PortNumbersReused,
        RequestStarts = RequestStarts.ToArray(),
        DroppedRequestStarts = DroppedRequestStarts,
    };
}

/// <summary>
/// Per-direction sequence state: relative-sequence base and the received sequence ranges (merged, at most
/// <see cref="TcpStreamTracker.MaxSeenRanges"/>), used for retransmission and out-of-order detection.
/// Ranges are stored as offsets relative to <see cref="Origin"/> with 64-bit unwrapped arithmetic, so 32-bit wrap is handled.
/// </summary>
internal sealed class DirectionState
{
    public bool BaseSet;
    public uint Base;
    public bool FinSeen;

    private bool _originSet;
    private uint _origin;
    private bool _contigSet;
    private long _contigNext;  // next expected sequence offset (contiguous prefix from the first segment seen)
    private long _maxNext;     // highest sequence offset + length seen
    private readonly List<(long Start, long End)> _ranges = [];

    public readonly record struct Analysis(bool Retransmission, bool OutOfOrder, bool Gap);

    /// <summary>
    /// Sequence offset of <paramref name="seq"/> from the origin as a signed 32-bit difference (Wireshark's GT_SEQ/LT_SEQ
    /// convention). Exact while the tracked window stays within 2 GiB of the origin.
    /// </summary>
    private long Offset(uint seq) => unchecked((int)(seq - _origin));

    public int RangeCount => _ranges.Count;

    public Analysis Analyse(uint seq, long seqLen, bool control)
    {
        if (!_originSet)
        {
            _origin = seq;
            _originSet = true;
        }
        var start = Offset(seq);
        var end = start + seqLen;

        if (!_contigSet)
        {
            _contigSet = true;
            _contigNext = start;
            _maxNext = start;
        }

        var covered = IsCovered(start, end);
        // Bytes of [start, end) already received (sum of overlaps with merged ranges).
        long coveredBytes = 0;
        foreach (var (rs, re) in _ranges)
        {
            var lo = Math.Max(rs, start);
            var hi = Math.Min(re, end);
            if (hi > lo)
            {
                coveredBytes += hi - lo;
            }
        }
        var retransmission = false;
        var outOfOrder = false;
        var gap = false;
        if (covered)
        {
            // Keep-alive: 0 or 1 byte starting one before the next expected sequence number is not a retransmission.
            // SYN/FIN segments are never keep-alives, so a repeated SYN is a retransmission.
            var keepAlive = !control && seqLen <= 1 && start == _contigNext - 1;
            retransmission = !keepAlive;
        }
        else if (coveredBytes == 0 && start >= _maxNext)
        {
            // Entirely new data at or past the highest sequence seen.
            gap = start > _contigNext;
        }
        else
        {
            // New data below the highest sequence seen (fills a hole), or a partial overlap that extends a seen range:
            // out-of-order. With holes, "highest seen" is an approximation of Wireshark's nextseq.
            outOfOrder = true;
        }

        AddRange(start, end);
        _maxNext = Math.Max(_maxNext, end);
        AdvanceContiguous();
        return new Analysis(retransmission, outOfOrder, gap);
    }

    private bool IsCovered(long start, long end)
    {
        foreach (var (s, e) in _ranges)
        {
            if (s <= start && end <= e)
            {
                return true;
            }
        }
        return false;
    }

    private void AddRange(long start, long end)
    {
        // Insert merged.
        var i = 0;
        while (i < _ranges.Count && _ranges[i].End < start)
        {
            i++;
        }
        var newStart = start;
        var newEnd = end;
        var j = i;
        while (j < _ranges.Count && _ranges[j].Start <= newEnd)
        {
            newStart = Math.Min(newStart, _ranges[j].Start);
            newEnd = Math.Max(newEnd, _ranges[j].End);
            j++;
        }
        _ranges.RemoveRange(i, j - i);
        _ranges.Insert(i, (newStart, newEnd));

        if (_ranges.Count > TcpStreamTracker.MaxSeenRanges)
        {
            // Too many holes: merge the two ranges separated by the smallest hole (bounded memory; may hide a small gap).
            var best = 0;
            var bestHole = long.MaxValue;
            for (var k = 0; k + 1 < _ranges.Count; k++)
            {
                var hole = _ranges[k + 1].Start - _ranges[k].End;
                if (hole < bestHole)
                {
                    bestHole = hole;
                    best = k;
                }
            }
            _ranges[best] = (_ranges[best].Start, Math.Max(_ranges[best].End, _ranges[best + 1].End));
            _ranges.RemoveAt(best + 1);
        }
    }

    private void AdvanceContiguous()
    {
        foreach (var (s, e) in _ranges)
        {
            if (s <= _contigNext && e > _contigNext)
            {
                _contigNext = e;
            }
        }
    }
}
