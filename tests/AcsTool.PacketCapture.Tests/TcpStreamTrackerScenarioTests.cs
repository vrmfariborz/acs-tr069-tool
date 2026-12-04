using System.Net;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Model;
using AcsTool.PacketCapture.Streams;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.4 scripted scenarios from the acceptance list.</summary>
public class TcpStreamTrackerScenarioTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;

    private sealed class Script
    {
        private long _number;

        public Script(int maxConversations = TcpStreamTracker.DefaultMaxConversations) => Tracker = new TcpStreamTracker(maxConversations);

        public TcpStreamTracker Tracker { get; }

        public TcpSegmentResult Send(
            string flags, uint seq, uint ack = 0, string payload = "", bool fromClient = true,
            ushort clientPort = 40000, long timeMs = 0, ushort window = 8192)
        {
            var b = new PacketBuilder
            {
                Source = IPAddress.Parse(fromClient ? "192.0.2.1" : "192.0.2.2"),
                Destination = IPAddress.Parse(fromClient ? "192.0.2.2" : "192.0.2.1"),
                SourcePort = fromClient ? clientPort : (ushort)7547,
                DestinationPort = fromClient ? (ushort)7547 : clientPort,
                Seq = seq,
                Ack = ack,
                Window = window,
            };
            var frame = b.WithTcp(flags).WithPayload(payload).Build();
            return Tracker.Track(++_number, timeMs * Ms, true, frame, LinkKind.Ethernet);
        }
    }

    private static bool Hint(TcpSegmentResult r, FrameHints h) => r.Summary.Hints.HasFlag(h);

    [Fact]
    public void RstMidStream_StateReset_RstHint()
    {
        var s = new Script();
        s.Send("SYN", 100);
        s.Send("SYN,ACK", 900, 101, fromClient: false);
        s.Send("ACK", 101, 901);
        s.Send("PSH,ACK", 101, 901, "POST / HTTP/1.1\r\n\r\n");
        var rst = s.Send("RST,ACK", 901, 120, fromClient: false);

        Assert.Equal(0, rst.Summary.StreamId);
        Assert.Equal(TcpConversationState.Reset, rst.State);
        Assert.True(Hint(rst, FrameHints.Rst));
    }

    [Fact]
    public void RetransmittedRequest_IsRetransmission_AndNotANewRequestStart()
    {
        var s = new Script();
        s.Send("SYN", 100);
        s.Send("SYN,ACK", 900, 101, fromClient: false);
        s.Send("ACK", 101, 901);
        var req = s.Send("PSH,ACK", 101, 901, "POST /acs HTTP/1.1\r\n\r\n");
        var again = s.Send("PSH,ACK", 101, 901, "POST /acs HTTP/1.1\r\n\r\n");

        Assert.True(req.IsRequestStart);
        Assert.False(again.IsRequestStart);
        Assert.True(Hint(again, FrameHints.Retransmission));
        Assert.False(Hint(again, FrameHints.OutOfOrder));
        var c = s.Tracker.GetConversation(0)!;
        Assert.Single(c.RequestStarts);
        Assert.Equal(4, c.RequestStarts[0].FrameNumber);
        Assert.Equal(1u, c.RequestStarts[0].Sequence);
        Assert.Equal(1, c.Retransmissions);
    }

    [Fact]
    public void SynRetransmittedAfterThreeSeconds_SynUnanswered()
    {
        var s = new Script();
        var syn = s.Send("SYN", 100, timeMs: 0);
        var early = s.Send("SYN", 100, timeMs: 1_000);
        var late = s.Send("SYN", 100, timeMs: 3_000);

        Assert.False(Hint(syn, FrameHints.SynUnanswered));
        Assert.False(Hint(early, FrameHints.SynUnanswered));
        Assert.True(Hint(late, FrameHints.SynUnanswered));
        Assert.True(Hint(late, FrameHints.Retransmission));
        Assert.Equal(0, late.Summary.StreamId);
        Assert.Equal(TcpConversationState.SynSent, late.State);
        Assert.True(s.Tracker.GetConversation(0)!.SynUnanswered);
    }

    [Fact]
    public void SynAnsweredBySynAck_NotUnanswered()
    {
        var s = new Script();
        s.Send("SYN", 100, timeMs: 0);
        s.Send("SYN,ACK", 900, 101, fromClient: false, timeMs: 10);
        var later = s.Send("ACK", 101, 901, timeMs: 10_000);

        Assert.False(Hint(later, FrameHints.SynUnanswered));
        Assert.False(s.Tracker.GetConversation(0)!.SynUnanswered);
    }

    [Fact]
    public void PortReuse_SynAfterFin_NewStreamId()
    {
        var s = new Script();
        s.Send("SYN", 1000);
        s.Send("SYN,ACK", 5000, 1001, fromClient: false);
        s.Send("ACK", 1001, 5001);
        s.Send("FIN,ACK", 1001, 5001);
        s.Send("FIN,ACK", 5001, 1002, fromClient: false);
        s.Send("ACK", 1002, 5002);
        var syn2 = s.Send("SYN", 9000);
        var synAck2 = s.Send("SYN,ACK", 7000, 9001, fromClient: false);

        Assert.Equal(1, syn2.Summary.StreamId);
        Assert.Equal(1, synAck2.Summary.StreamId);
        Assert.True(Hint(syn2, FrameHints.PortNumbersReused));
        Assert.Equal(StreamDirection.ClientToServer, syn2.Summary.Direction);
        Assert.Equal(TcpConversationState.SynSent, syn2.State);
        Assert.Equal(TcpConversationState.Closed, s.Tracker.GetConversation(0)!.State);
        Assert.Equal(2, s.Tracker.ConversationCount);
        Assert.True(s.Tracker.GetConversation(1)!.PortNumbersReused);
        Assert.False(s.Tracker.GetConversation(0)!.PortNumbersReused);
    }

    [Fact]
    public void PortReuse_SynAfterRst_NewStreamId_EvenWithSameSeq()
    {
        var s = new Script();
        s.Send("SYN", 1000);
        s.Send("RST,ACK", 0, 1001, fromClient: false);
        var syn2 = s.Send("SYN", 1000);

        Assert.Equal(1, syn2.Summary.StreamId);
        Assert.Equal(StreamDirection.ClientToServer, syn2.Summary.Direction);
    }

    [Fact]
    public void RetransmittedSyn_BeforeClose_SameStream()
    {
        var s = new Script();
        s.Send("SYN", 1000);
        var again = s.Send("SYN", 1000);

        Assert.Equal(0, again.Summary.StreamId);
        Assert.True(Hint(again, FrameHints.Retransmission));
    }

    [Fact]
    public void SequenceWrap_RelativeNumbersFollowWireshark()
    {
        var s = new Script();
        const uint syn = 0xFFFFF000;
        var r1 = s.Send("SYN", syn);
        var r2 = s.Send("SYN,ACK", 0x00001388, unchecked(syn + 1), fromClient: false);
        var r3 = s.Send("ACK", unchecked(syn + 1), 0x00001389);
        var r4 = s.Send("PSH,ACK", unchecked(syn + 1), 0x00001389, new string('x', 5000));

        Assert.Equal(0u, r1.RelativeBases!.Value.RelativeSequence(syn));
        Assert.Equal(0u, r2.RelativeBases!.Value.RelativeSequence(0x00001388));
        Assert.Equal(1u, r2.RelativeBases!.Value.RelativeAcknowledgment(unchecked(syn + 1)));
        Assert.Equal(1u, r3.RelativeBases!.Value.RelativeSequence(unchecked(syn + 1)));
        Assert.Equal(1u, r4.RelativeBases!.Value.RelativeSequence(unchecked(syn + 1)));
        Assert.Equal(5001u, r4.RelativeBases!.Value.RelativeSequence(unchecked(syn + 1 + 5000)));
    }

    [Fact]
    public void KeepAliveWithThreeRequests_ThreeRequestStarts()
    {
        var s = new Script();
        s.Send("SYN", 100);
        s.Send("SYN,ACK", 900, 101, fromClient: false);
        s.Send("ACK", 101, 901);
        uint cseq = 101;
        uint sseq = 901;
        var starts = new List<bool>();
        const string req = "POST /acs HTTP/1.1\r\nContent-Length: 0\r\n\r\n";
        const string resp = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
        for (var i = 0; i < 3; i++)
        {
            starts.Add(s.Send("PSH,ACK", cseq, sseq, req).IsRequestStart);
            cseq += (uint)req.Length;
            starts.Add(s.Send("PSH,ACK", sseq, cseq, resp, fromClient: false).IsRequestStart);
            sseq += (uint)resp.Length;
        }

        Assert.Equal([true, false, true, false, true, false], starts);
        Assert.Equal(3, s.Tracker.GetConversation(0)!.RequestStarts.Count);
        Assert.Equal(1, s.Tracker.ConversationCount);
    }

    [Fact]
    public void OutOfOrder_GapThenFill()
    {
        var s = new Script();
        s.Send("SYN", 0);
        s.Send("SYN,ACK", 0, 1, fromClient: false);
        s.Send("ACK", 1, 1);
        var ahead = s.Send("PSH,ACK", 101, 1, new string('B', 100));
        var fill = s.Send("PSH,ACK", 1, 1, new string('A', 100));
        var dup = s.Send("PSH,ACK", 1, 1, new string('A', 100));

        Assert.False(Hint(ahead, FrameHints.OutOfOrder));
        Assert.False(Hint(ahead, FrameHints.Retransmission));
        Assert.True(Hint(fill, FrameHints.OutOfOrder));
        Assert.True(Hint(dup, FrameHints.Retransmission));
        Assert.Equal(1, s.Tracker.GetConversation(0)!.Gaps);
    }

    [Fact]
    public void DataAfterFin_Hint()
    {
        var s = new Script();
        s.Send("SYN", 0);
        s.Send("SYN,ACK", 0, 1, fromClient: false);
        var fin = s.Send("FIN,ACK", 1, 1);
        var data = s.Send("PSH,ACK", 2, 1, "X");
        var otherDir = s.Send("PSH,ACK", 1, 2, "Y", fromClient: false);

        Assert.False(Hint(fin, FrameHints.DataAfterFin));
        Assert.True(Hint(data, FrameHints.DataAfterFin));
        Assert.False(Hint(otherDir, FrameHints.DataAfterFin));
    }

    [Fact]
    public void ZeroWindow_CountedOnConversation()
    {
        var s = new Script();
        s.Send("SYN", 0);
        var zw = s.Send("SYN,ACK", 0, 1, fromClient: false, window: 0);

        Assert.True(Hint(zw, FrameHints.ZeroWindow));
        Assert.Equal(1, s.Tracker.GetConversation(0)!.ZeroWindows);
    }

    [Fact]
    public void MidStreamWithoutSyn_Partial_LowerPortIsServer()
    {
        var s = new Script();
        var r = s.Send("PSH,ACK", 50, 50, "hello");
        var r2 = s.Send("ACK", 50, 55, fromClient: false);

        Assert.Equal(0, r.Summary.StreamId);
        Assert.Equal(TcpConversationState.Partial, r.State);
        Assert.Equal(StreamDirection.ClientToServer, r.Summary.Direction);
        Assert.Equal(StreamDirection.ServerToClient, r2.Summary.Direction);
        Assert.Equal(1u, r.RelativeBases!.Value.RelativeSequence(50));
        Assert.Equal(1u, r.RelativeBases!.Value.RelativeAcknowledgment(50));
        Assert.False(s.Tracker.GetConversation(0)!.RolesFromSyn);
    }

    [Fact]
    public void MidStreamFirstSegmentFromServer_DirectionServerToClient()
    {
        var s = new Script();
        var r = s.Send("PSH,ACK", 50, 50, "HTTP/1.1 200 OK\r\n\r\n", fromClient: false);

        Assert.Equal(StreamDirection.ServerToClient, r.Summary.Direction);
        Assert.False(r.IsRequestStart);
    }

    [Fact]
    public void SynAckFirst_ServerIsSynAckSender_RelativeAckOne()
    {
        var s = new Script();
        var r = s.Send("SYN,ACK", 900, 700, fromClient: false);
        var r2 = s.Send("ACK", 700, 901);

        Assert.Equal(StreamDirection.ServerToClient, r.Summary.Direction);
        Assert.Equal(0u, r.RelativeBases!.Value.RelativeSequence(900));
        Assert.Equal(1u, r.RelativeBases!.Value.RelativeAcknowledgment(700));
        Assert.Equal(StreamDirection.ClientToServer, r2.Summary.Direction);
        Assert.Equal(TcpConversationState.Established, r2.State);
    }

    [Fact]
    public void NonTcp_AndTruncatedTcpBeforeFlags_NoStream()
    {
        var tracker = new TcpStreamTracker();
        var udp = new PacketBuilder { Transport = Transport.Udp }.Build();
        var r = tracker.Track(1, 0, true, udp, LinkKind.Ethernet);
        Assert.Equal(-1, r.Summary.StreamId);
        Assert.Equal(StreamDirection.Unknown, r.Summary.Direction);
        Assert.Null(r.RelativeBases);

        var full = new PacketBuilder().WithTcp("SYN").Build();
        for (var n = 0; n < 14; n++)
        {
            var cut = tracker.Track(2 + n, 0, true, full.AsSpan(0, 34 + n), LinkKind.Ethernet);
            Assert.Equal(-1, cut.Summary.StreamId);
        }
        var fourteen = tracker.Track(100, 0, true, full.AsSpan(0, 34 + 14), LinkKind.Ethernet);
        Assert.Equal(0, fourteen.Summary.StreamId);
    }

    [Fact]
    public void IPv6_TrackedSeparatelyFromIPv4()
    {
        var tracker = new TcpStreamTracker();
        var v4 = new PacketBuilder().WithTcp("SYN").Build();
        var v6 = new PacketBuilder().IPv6Addresses().WithTcp("SYN").Build();
        var r4 = tracker.Track(1, 0, true, v4, LinkKind.Ethernet);
        var r6 = tracker.Track(2, 0, true, v6, LinkKind.Ethernet);

        Assert.Equal(0, r4.Summary.StreamId);
        Assert.Equal(1, r6.Summary.StreamId);
    }
}
