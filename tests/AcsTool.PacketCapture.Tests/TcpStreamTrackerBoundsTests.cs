using System.Net;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Model;
using AcsTool.PacketCapture.Streams;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.4: bounded tracker state (deferred PT1.3 n4), hostile input, and relative bases vs tshark.</summary>
public class TcpStreamTrackerBoundsTests
{
    private static byte[] Tcp(string src, ushort sp, string dst, ushort dp, string flags, uint seq, uint ack = 0, string payload = "")
    {
        var b = new PacketBuilder
        {
            Source = IPAddress.Parse(src),
            Destination = IPAddress.Parse(dst),
            SourcePort = sp,
            DestinationPort = dp,
            Seq = seq,
            Ack = ack,
        };
        return b.WithTcp(flags).WithPayload(payload).Build();
    }

    [Fact]
    public void FloodOfManyFlows_ConversationCountNeverExceedsCap_LruEvicted()
    {
        const int cap = 1_000;
        var tracker = new TcpStreamTracker(cap);
        const int flows = 50_000;
        for (var i = 0; i < flows; i++)
        {
            var port = (ushort)(1024 + (i % 60_000));
            var src = $"10.{(i >> 16) & 0xFF}.{(i >> 8) & 0xFF}.{i & 0xFF}";
            var frame = Tcp(src, port, "192.0.2.2", 7547, "SYN", (uint)i);
            var r = tracker.Track(i + 1, i, true, frame, LinkKind.Ethernet);
            Assert.Equal(i, r.Summary.StreamId);
            Assert.True(tracker.ConversationCount <= cap);
        }

        Assert.Equal(cap, tracker.ConversationCount);
        Assert.Equal(flows - cap, tracker.EvictedConversations);
        Assert.Null(tracker.GetConversation(0));
        Assert.NotNull(tracker.GetConversation(flows - 1));
        Assert.Equal(cap, tracker.GetConversations().Count);
    }

    [Fact]
    public void FloodOfManyFlows_BothDirections_AndPortReuse_Bounded()
    {
        const int cap = 500;
        var tracker = new TcpStreamTracker(cap);
        long n = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var port = (ushort)(2000 + (i % 50_000));
            tracker.Track(++n, n, true, Tcp("192.0.2.1", port, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
            tracker.Track(++n, n, true, Tcp("192.0.2.2", 7547, "192.0.2.1", port, "RST,ACK", 0, 2), LinkKind.Ethernet);
            // Same tuple, new SYN after RST → new stream id on the same key.
            tracker.Track(++n, n, true, Tcp("192.0.2.1", port, "192.0.2.2", 7547, "SYN", 5), LinkKind.Ethernet);
            Assert.True(tracker.ConversationCount <= cap);
        }
        Assert.Equal(cap, tracker.ConversationCount);
    }

    [Fact]
    public void EvictedFlowSeenAgain_GetsNewStreamId()
    {
        var tracker = new TcpStreamTracker(2);
        var a = tracker.Track(1, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
        tracker.Track(2, 0, true, Tcp("192.0.2.1", 40001, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
        tracker.Track(3, 0, true, Tcp("192.0.2.1", 40002, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
        var again = tracker.Track(4, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "ACK", 2, 2), LinkKind.Ethernet);

        Assert.Equal(0, a.Summary.StreamId);
        Assert.Equal(3, again.Summary.StreamId);
        Assert.Equal(2, tracker.ConversationCount);
    }

    [Fact]
    public void RecentlyUsedConversation_SurvivesEviction()
    {
        var tracker = new TcpStreamTracker(2);
        tracker.Track(1, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
        tracker.Track(2, 0, true, Tcp("192.0.2.1", 40001, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet);
        tracker.Track(3, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "ACK", 2, 1), LinkKind.Ethernet); // touch stream 0
        tracker.Track(4, 0, true, Tcp("192.0.2.1", 40002, "192.0.2.2", 7547, "SYN", 1), LinkKind.Ethernet); // evicts stream 1

        Assert.NotNull(tracker.GetConversation(0));
        Assert.Null(tracker.GetConversation(1));
        Assert.NotNull(tracker.GetConversation(2));
    }

    [Fact]
    public void ManyHolesInOneDirection_SeenRangesBounded_NoThrow()
    {
        var tracker = new TcpStreamTracker();
        tracker.Track(1, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "SYN", 0), LinkKind.Ethernet);
        for (var i = 0; i < 5_000; i++)
        {
            var seq = 1u + ((uint)i * 1_000);
            var r = tracker.Track(2 + i, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "PSH,ACK", seq, 1, "0123456789"), LinkKind.Ethernet);
            Assert.Equal(0, r.Summary.StreamId);
        }
        Assert.True(tracker.SeenRangeCountForTest(0, fromClient: true) <= TcpStreamTracker.MaxSeenRanges);
    }

    [Fact]
    public void ManyRequestStarts_Capped()
    {
        var tracker = new TcpStreamTracker();
        tracker.Track(1, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "SYN", 0), LinkKind.Ethernet);
        const string req = "GET / HTTP/1.1\r\n\r\n";
        for (var i = 0; i < TcpStreamTracker.MaxRequestStarts + 10; i++)
        {
            tracker.Track(2 + i, 0, true, Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "PSH,ACK", 1u + ((uint)i * (uint)req.Length), 1, req), LinkKind.Ethernet);
        }
        var c = tracker.GetConversation(0)!;
        Assert.Equal(TcpStreamTracker.MaxRequestStarts, c.RequestStarts.Count);
        Assert.Equal(10, c.DroppedRequestStarts);
    }

    [Fact]
    public void HostileRandomFrames_NeverThrow()
    {
        var tracker = new TcpStreamTracker(64);
        var rng = new Random(1234);
        var links = new[] { LinkKind.Ethernet, LinkKind.Null, LinkKind.Loop, LinkKind.Raw, LinkKind.LinuxSll, LinkKind.LinuxSll2 };
        for (var i = 0; i < 20_000; i++)
        {
            var data = new byte[rng.Next(0, 120)];
            rng.NextBytes(data);
            var r = tracker.Track(i + 1, rng.NextInt64(0, long.MaxValue), rng.Next(2) == 0, data, links[i % links.Length]);
            Assert.True(r.Summary.StreamId >= -1);
        }
        Assert.True(tracker.ConversationCount <= 64);
    }

    [Fact]
    public void HostileMutatedTcpFrames_NeverThrow()
    {
        var tracker = new TcpStreamTracker(16);
        var rng = new Random(99);
        var baseFrame = Tcp("192.0.2.1", 40000, "192.0.2.2", 7547, "SYN", 0xFFFFFFF0);
        for (var i = 0; i < 20_000; i++)
        {
            var data = (byte[])baseFrame.Clone();
            for (var k = 0; k < 3; k++)
            {
                data[rng.Next(data.Length)] = (byte)rng.Next(256);
            }
            var cut = rng.Next(0, data.Length + 1);
            tracker.Track(i + 1, i * 1000, true, data.AsSpan(0, cut), LinkKind.Ethernet);
        }
        Assert.True(tracker.ConversationCount <= 16);
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpStreamTracker(0));
    }
}
