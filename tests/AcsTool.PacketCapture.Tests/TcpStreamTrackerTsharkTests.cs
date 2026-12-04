using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;
using AcsTool.PacketCapture.Streams;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>
/// PT1.4: the tracker against tshark 4.4.19 on a synthetic scapy capture (handshake/data/FIN, port reuse after FIN and after
/// RST, unanswered SYN retransmitted after 3 s, out-of-order + retransmission, data after FIN, mid-stream start, SYN-ACK first,
/// zero window). Reference: <c>tshark -r pt14-streams.pcap -o tcp.relative_sequence_numbers:TRUE -T fields -e tcp.stream
/// -e _ws.col.Info</c>.
/// </summary>
public class TcpStreamTrackerTsharkTests
{
    // frame: stream, Info (tshark, relative seq)
    private static readonly (int Stream, string Info)[] Tshark =
    [
        (0, "40000 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (0, "7547 → 40000 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0"),
        (0, "40000 → 7547 [ACK] Seq=1 Ack=1 Win=8192 Len=0"),
        (0, "POST /acs HTTP/1.1 "),
        (0, "7547 → 40000 [ACK] Seq=1 Ack=23 Win=8192 Len=0"),
        (0, "40000 → 7547 [FIN, ACK] Seq=23 Ack=1 Win=8192 Len=0"),
        (0, "7547 → 40000 [FIN, ACK] Seq=1 Ack=24 Win=8192 Len=0"),
        (0, "40000 → 7547 [ACK] Seq=24 Ack=2 Win=8192 Len=0"),
        (1, "40000 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (1, "7547 → 40000 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0"),
        (2, "40001 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (2, "40001 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (3, "40002 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (3, "7547 → 40002 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0"),
        (3, "40002 → 7547 [ACK] Seq=1 Ack=1 Win=8192 Len=0"),
        (3, "40002 → 7547 [PSH, ACK] Seq=101 Ack=1 Win=8192 Len=100"),
        (3, "40002 → 7547 [PSH, ACK] Seq=1 Ack=1 Win=8192 Len=100"),
        (3, "40002 → 7547 [PSH, ACK] Seq=1 Ack=1 Win=8192 Len=100"),
        (4, "40003 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (4, "7547 → 40003 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0"),
        (4, "40003 → 7547 [FIN, ACK] Seq=1 Ack=1 Win=8192 Len=0"),
        (4, "40003 → 7547 [PSH, ACK] Seq=2 Ack=1 Win=8192 Len=1"),
        (5, "40004 → 7547 [PSH, ACK] Seq=1 Ack=1 Win=8192 Len=5"),
        (5, "7547 → 40004 [ACK] Seq=1 Ack=6 Win=8192 Len=0"),
        (6, "7547 → 40005 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0"),
        (6, "40005 → 7547 [ACK] Seq=1 Ack=1 Win=8192 Len=0"),
        (7, "40006 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (7, "7547 → 40006 [RST, ACK] Seq=1 Ack=1 Win=8192 Len=0"),
        (8, "40006 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (9, "40007 → 7547 [SYN] Seq=0 Win=8192 Len=0"),
        (9, "7547 → 40007 [SYN, ACK] Seq=0 Ack=1 Win=0 Len=0"),
    ];

    private static List<(CaptureFileFrame Frame, LinkKind Link, TcpSegmentResult Result)> Run()
    {
        var content = CaptureFileReader.ReadAll(Fixtures.PathOf("pcap/pt14-streams.pcap"));
        var tracker = new TcpStreamTracker();
        var list = new List<(CaptureFileFrame, LinkKind, TcpSegmentResult)>();
        long n = 0;
        foreach (var f in content.Frames)
        {
            var link = content.Interfaces.First(i => i.Id == f.InterfaceId).Link;
            list.Add((f, link, tracker.Track(f, ++n, link)));
        }
        return list;
    }

    [Fact]
    public void StreamIds_AndRelativeSequenceNumbers_MatchTshark()
    {
        var run = Run();
        Assert.Equal(Tshark.Length, run.Count);
        for (var i = 0; i < run.Count; i++)
        {
            var (frame, link, r) = run[i];
            Assert.Equal(Tshark[i].Stream, r.Summary.StreamId);
            var info = InfoFormatter.Format(frame.Data, link, r.RelativeBases);
            // PT1.3 drops the HTTP version: "POST /acs HTTP/1.1 " → "POST /acs". tshark's "[TCP …]" analysis prefixes are
            // checked separately as hints (AnalysisHints_MatchTsharkWhereComparable) and removed from the reference strings.
            var expected = Tshark[i].Info.Replace("POST /acs HTTP/1.1 ", "POST /acs", StringComparison.Ordinal);
            Assert.Equal(expected, info);
        }
    }

    [Fact]
    public void AnalysisHints_MatchTsharkWhereComparable()
    {
        var run = Run();
        TcpSegmentResult R(int frame) => run[frame - 1].Result;

        Assert.True(R(9).Summary.Hints.HasFlag(FrameHints.PortNumbersReused));
        Assert.True(R(29).Summary.Hints.HasFlag(FrameHints.PortNumbersReused));
        Assert.False(R(1).Summary.Hints.HasFlag(FrameHints.PortNumbersReused));
        Assert.True(R(12).Summary.Hints.HasFlag(FrameHints.Retransmission));
        Assert.True(R(12).Summary.Hints.HasFlag(FrameHints.SynUnanswered)); // 5 s − 2 s ≥ 3 s
        Assert.True(R(17).Summary.Hints.HasFlag(FrameHints.OutOfOrder));
        Assert.True(R(18).Summary.Hints.HasFlag(FrameHints.Retransmission));
        Assert.True(R(22).Summary.Hints.HasFlag(FrameHints.DataAfterFin));
        Assert.True(R(31).Summary.Hints.HasFlag(FrameHints.ZeroWindow));
        Assert.Equal(TcpConversationState.Closed, R(8).State);
        Assert.Equal(TcpConversationState.Reset, R(28).State);
        Assert.Equal(TcpConversationState.Partial, R(23).State);
    }
}
