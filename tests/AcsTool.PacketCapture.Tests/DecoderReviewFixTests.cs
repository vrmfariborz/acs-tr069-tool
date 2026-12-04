using System.Buffers.Binary;
using System.Text;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Model;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.3 review m3: tests that kill the surviving mutations (VLAN cap/types, IPv6 extension cap, UDP length &lt; 8,
/// IPv6 non-first fragment, Latin1 sanitising, request without Content-Length).</summary>
public class DecoderReviewFixTests
{
    private static byte[] EthernetWithVlanTags(ushort[] tpids)
    {
        var b = new PacketBuilder().WithTcp("SYN");
        foreach (var _ in tpids)
        {
            b.Vlans.Add(100);
        }
        var frame = b.Build();
        var o = 12;
        foreach (var tpid in tpids)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(o), tpid);
            o += 4;
        }
        return frame;
    }

    private static int CountLinkNodes(byte[] frame, string prefix) =>
        ProtocolTreeTests.Texts(ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet)).Count(t => t.StartsWith(prefix, StringComparison.Ordinal));

    [Theory]
    [InlineData(0x8100)]
    [InlineData(0x88A8)]
    [InlineData(0x9100)]
    public void SingleVlanTag_AnyTpid_IsDecoded(ushort tpid)
    {
        var frame = EthernetWithVlanTags([tpid]);

        Assert.Equal(TransportKind.Tcp, FrameDecoder.Summarize(frame, LinkKind.Ethernet).Transport);
        Assert.Equal(1, CountLinkNodes(frame, "802.1Q Virtual LAN"));
    }

    [Fact]
    public void TwoVlanTags_AreDecoded_ThreeTagsStopAfterTwo()
    {
        var two = EthernetWithVlanTags([0x88A8, 0x8100]);
        var three = EthernetWithVlanTags([0x88A8, 0x8100, 0x8100]);

        Assert.Equal(2, CountLinkNodes(two, "802.1Q Virtual LAN"));
        Assert.Equal(TransportKind.Tcp, FrameDecoder.Summarize(two, LinkKind.Ethernet).Transport);
        // Documented cap (n5): at most 2 tags; the third tag is left as payload, so no TCP is found.
        Assert.Equal(2, CountLinkNodes(three, "802.1Q Virtual LAN"));
        Assert.NotEqual(TransportKind.Tcp, FrameDecoder.Summarize(three, LinkKind.Ethernet).Transport);
    }

    private static byte[] IPv6WithHopByHopChain(int count)
    {
        var ext = new List<byte>();
        for (var i = 0; i < count; i++)
        {
            ext.AddRange([0, 0, 1, 4, 0, 0, 0, 0]); // next = Hop-by-Hop, len 8
        }
        ext[^8] = 6; // last extension points at TCP
        return new PacketBuilder { IPv6ExtensionHeaders = ext.ToArray(), IPv6NextHeader = 0 }.IPv6Addresses().WithTcp("SYN").Build();
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void IPv6ExtensionHeaderChain_StopsAfterEight(int count, bool findsTcp)
    {
        var frame = IPv6WithHopByHopChain(count);

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.Equal(findsTcp ? TransportKind.Tcp : TransportKind.Other, summary.Transport);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UdpLengthBelowEight_IsMalformed(bool v6)
    {
        var b = new PacketBuilder { Transport = Transport.Udp }.WithPayload(new byte[20]);
        if (v6)
        {
            b.IPv6Addresses();
        }
        var frame = b.Build();
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14 + (v6 ? 40 : 20) + 4), 7);

        Assert.True(FrameDecoder.Summarize(frame, LinkKind.Ethernet).Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void IPv6NonFirstFragment_DoesNotDecodeTransport()
    {
        // Fragment extension header: next = TCP (6), offset = 10 units (not first), M = 0.
        byte[] frag = [6, 0, 0x00, 0x50, 0, 0, 0, 1];
        var frame = new PacketBuilder { IPv6ExtensionHeaders = frag, IPv6NextHeader = 44 }.IPv6Addresses().WithTcp("SYN").Build();

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.NotEqual(TransportKind.Tcp, summary.Transport);
        Assert.True(summary.Hints.HasFlag(FrameHints.Fragmented));
    }

    [Fact]
    public void IPv6FirstFragment_DecodesTransport()
    {
        byte[] frag = [6, 0, 0x00, 0x01, 0, 0, 0, 1]; // offset 0, M = 1
        var frame = new PacketBuilder { IPv6ExtensionHeaders = frag, IPv6NextHeader = 44 }.IPv6Addresses().WithTcp("SYN").Build();

        Assert.Equal(TransportKind.Tcp, FrameDecoder.Summarize(frame, LinkKind.Ethernet).Transport);
    }

    [Fact]
    public void Latin1_ReplacesControlAndNonAsciiBytes()
    {
        var text = HttpSegment.Latin1([0x41, 0x1B, 0x00, 0x0A, 0x7F, 0x80, 0xFF, 0x20, 0x7E]);

        Assert.Equal("A...... ~", text);
        Assert.Equal("a.b", HttpSegment.SanitizeText("a\nb"));
        Assert.Equal("ok", HttpSegment.SanitizeText("ok"));
    }

    [Fact]
    public void RequestWithoutContentLengthOrChunked_HasCompleteEmptyBody_AndNoCwmpLabel()
    {
        var body = "<?xml version=\"1.0\"?><x/>";
        var http = $"POST /acs HTTP/1.1\r\nHost: acs\r\n\r\n{body}";
        var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(Encoding.UTF8.GetBytes(http)).Build();
        var h = HttpSegment.Parse(frame, 54, frame.Length - 54, InfoFormatter.MaxCwmpBodyBytes);

        Assert.True(h.IsHttp);
        Assert.True(h.BodyComplete); // n3: "complete" means "no body declared", not "no body follows in later segments"
        Assert.Equal(0, h.BodyLength);
        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    // TesterBot (info): a 1-byte Raw frame is "[Malformed Packet]" in tshark even when its version nibble is not 4/6.
    [Theory]
    [InlineData(0x45)]
    [InlineData(0x60)]
    [InlineData(0x00)]
    public void OneByteRawFrame_IsMalformed(byte b)
    {
        Assert.True(FrameDecoder.Summarize([b], LinkKind.Raw).Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void OtherLinkKind_IsNotFlaggedMalformed()
    {
        // Unsupported link type: the encapsulation is unknown, so it is shown as "Unknown" without a Malformed hint.
        var s = FrameDecoder.Summarize([0x45, 0x00, 0x00], LinkKind.Other);

        Assert.False(s.Hints.HasFlag(FrameHints.Malformed));
        Assert.Equal("Unknown", InfoFormatter.Format([0x45, 0x00, 0x00], LinkKind.Other));
    }

    // Mutation survivor: a TCP option with length 0 must be Malformed (and must not loop).
    [Fact]
    public void TcpOptionLengthZero_IsMalformed_InInfoAndTree()
    {
        var frame = new PacketBuilder { TcpOptions = [2, 0, 1, 1, 1, 1, 1, 1] }.WithTcp("SYN").Build();

        Assert.True(FrameDecoder.Summarize(frame, LinkKind.Ethernet).Hints.HasFlag(FrameHints.Malformed));
        Assert.EndsWith("[Malformed Packet]", InfoFormatter.Format(frame, LinkKind.Ethernet), StringComparison.Ordinal);
        Assert.Contains("[Malformed]", ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet).Text, StringComparison.Ordinal);
    }

    // Mutation survivor: Latin1 keeps byte 0x20 (space) but replaces 0x7F and bytes >= 0x80.
    [Fact]
    public void Latin1_KeepsSpace_ReplacesDelAndHighBytes()
    {
        Assert.Equal(" ~", HttpSegment.Latin1([0x20, 0x7E]));
        Assert.Equal("..", HttpSegment.Latin1([0x7F, 0x80]));
    }

    // Mutation survivor: a TCP option with length 1 (below the minimum 2) must be Malformed.
    [Fact]
    public void TcpOptionLengthOne_IsMalformed()
    {
        var frame = new PacketBuilder { TcpOptions = [2, 1, 1, 1, 1, 1, 1, 1] }.WithTcp("SYN").Build();

        Assert.True(FrameDecoder.Summarize(frame, LinkKind.Ethernet).Hints.HasFlag(FrameHints.Malformed));
        Assert.EndsWith("[Malformed Packet]", InfoFormatter.Format(frame, LinkKind.Ethernet), StringComparison.Ordinal);
    }

    [Fact]
    public void TcpOptionLengthValid_IsNotMalformed()
    {
        var frame = new PacketBuilder { TcpOptions = [2, 4, 0x05, 0xB4, 1, 1, 1, 1] }.WithTcp("SYN").Build();

        Assert.False(FrameDecoder.Summarize(frame, LinkKind.Ethernet).Hints.HasFlag(FrameHints.Malformed));
    }
}
