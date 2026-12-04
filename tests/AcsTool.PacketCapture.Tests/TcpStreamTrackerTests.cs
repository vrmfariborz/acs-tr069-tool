using System.Net;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Model;
using AcsTool.PacketCapture.Streams;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.4: <see cref="TcpStreamTracker"/> — stream ids, client/server roles, direction, relative-seq bases, state, hints, request starts, bounded state.</summary>
public class TcpStreamTrackerTests
{
    private const string Client = "192.0.2.1";
    private const string Server = "192.0.2.2";
    private const long Ms = TimeSpan.TicksPerMillisecond;

    /// <summary>Scripted TCP segment builder feeding one tracker in arrival order.</summary>
    private sealed class Script
    {
        private readonly TcpStreamTracker _tracker;
        private long _number;

        public Script(TcpStreamTracker? tracker = null) => _tracker = tracker ?? new TcpStreamTracker();

        public TcpStreamTracker Tracker => _tracker;

        public List<TcpSegmentResult> Results { get; } = [];

        public TcpSegmentResult Send(
            string flags, uint seq, uint ack = 0, string payload = "", bool fromClient = true,
            ushort clientPort = 40000, ushort serverPort = 7547, long timeMs = 0, ushort window = 8192, bool ipv6 = false)
        {
            var b = new PacketBuilder { SourcePort = fromClient ? clientPort : serverPort, DestinationPort = fromClient ? serverPort : clientPort };
            if (ipv6)
            {
                b.IPv6Addresses(fromClient ? "2001:db8::1" : "2001:db8::2", fromClient ? "2001:db8::2" : "2001:db8::1");
            }
            else
            {
                b.Source = IPAddress.Parse(fromClient ? Client : Server);
                b.Destination = IPAddress.Parse(fromClient ? Server : Client);
            }
            b.Seq = seq;
            b.Ack = ack;
            b.Window = window;
            var frame = b.WithTcp(flags).WithPayload(payload).Build();
            var r = _tracker.Track(++_number, timeMs * Ms, true, frame, LinkKind.Ethernet);
            Results.Add(r);
            return r;
        }
    }

    private static TcpConversation Conv(TcpStreamTracker t, int id) => t.GetConversation(id)!;

    [Fact]
    public void HandshakeDataFin_OneStream_ClientIsSynSender_ClosedAtSecondFin()
    {
        var s = new Script();
        var syn = s.Send("SYN", 1000);
        var synAck = s.Send("SYN,ACK", 5000, 1001, fromClient: false);
        var ack = s.Send("ACK", 1001, 5001);
        var data = s.Send("PSH,ACK", 1001, 5001, "POST /acs HTTP/1.1\r\n\r\n");
        var dataAck = s.Send("ACK", 5001, 1023, fromClient: false);
        var fin = s.Send("FIN,ACK", 1023, 5001);
        var finAck = s.Send("FIN,ACK", 5001, 1024, fromClient: false);

        Assert.All(s.Results, r => Assert.Equal(0, r.Summary.StreamId));
        Assert.Equal(StreamDirection.ClientToServer, syn.Summary.Direction);
        Assert.Equal(StreamDirection.ServerToClient, synAck.Summary.Direction);
        Assert.Equal(StreamDirection.ClientToServer, data.Summary.Direction);
        Assert.Equal(StreamDirection.ServerToClient, dataAck.Summary.Direction);
        Assert.Equal(TcpConversationState.SynSent, syn.State);
        Assert.Equal(TcpConversationState.SynSent, synAck.State);
        Assert.Equal(TcpConversationState.Established, ack.State);
        Assert.Equal(TcpConversationState.FinWait, fin.State);
        Assert.Equal(TcpConversationState.Closed, finAck.State);

        var c = Conv(s.Tracker, 0);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(Client), 40000), c.Client);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(Server), 7547), c.Server);
        Assert.Equal(22, c.BytesClientToServer);
        Assert.Equal(0, c.BytesServerToClient);
        Assert.Equal(1, c.FirstFrame);
        Assert.Equal(7, c.LastFrame);
        Assert.Equal(7, c.FrameCount);
        Assert.Single(c.RequestStarts);
        Assert.Equal(4, c.RequestStarts[0].FrameNumber);
    }
}
