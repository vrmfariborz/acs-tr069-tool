using System.Net;
using System.Net.Sockets;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.3: <see cref="FrameDecoder.Summarize"/> over every link type × IPv4/IPv6 × TCP/UDP/ICMP, plus malformed input.</summary>
public class FrameDecoderTests
{
    public static TheoryData<LinkKind> AllLinks => new()
    {
        LinkKind.Ethernet, LinkKind.Null, LinkKind.Loop, LinkKind.Raw, LinkKind.LinuxSll, LinkKind.LinuxSll2,
    };

    [Theory]
    [MemberData(nameof(AllLinks))]
    public void Summarize_IPv4Tcp_EachLinkType(LinkKind link)
    {
        var frame = new PacketBuilder { Link = link, SourcePort = 40000, DestinationPort = 7547, Seq = 1000, Ack = 2000, Window = 4096 }
            .WithTcp("PSH,ACK").WithPayload("hello").Build();

        var s = FrameDecoder.Summarize(frame, link);

        Assert.Equal(link, s.Link);
        Assert.Equal(AddressFamily.InterNetwork, s.Family);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), s.Src);
        Assert.Equal(IPAddress.Parse("192.0.2.2"), s.Dst);
        Assert.Equal(TransportKind.Tcp, s.Transport);
        Assert.Equal(40000, s.SrcPort);
        Assert.Equal(7547, s.DstPort);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, s.Flags);
        Assert.Equal(1000u, s.Seq);
        Assert.Equal(2000u, s.Ack);
        Assert.Equal(4096, s.Window);
        Assert.Equal(5, s.PayloadLength);
        Assert.Equal(-1, s.StreamId);
        Assert.Equal(StreamDirection.Unknown, s.Direction);
        Assert.Equal(FrameHints.None, s.Hints);
    }

    [Theory]
    [MemberData(nameof(AllLinks))]
    public void Summarize_IPv6Udp_EachLinkType(LinkKind link)
    {
        var frame = new PacketBuilder { Link = link, Transport = Transport.Udp, SourcePort = 5353, DestinationPort = 53 }
            .IPv6Addresses().WithPayload("abcd").Build();

        var s = FrameDecoder.Summarize(frame, link);

        Assert.Equal(AddressFamily.InterNetworkV6, s.Family);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), s.Src);
        Assert.Equal(IPAddress.Parse("2001:db8::2"), s.Dst);
        Assert.Equal(TransportKind.Udp, s.Transport);
        Assert.Equal(5353, s.SrcPort);
        Assert.Equal(53, s.DstPort);
        Assert.Equal(4, s.PayloadLength);
        Assert.Equal(FrameHints.None, s.Hints);
    }

    [Theory]
    [MemberData(nameof(AllLinks))]
    public void Summarize_IPv4Icmp_EachLinkType(LinkKind link)
    {
        var frame = new PacketBuilder { Link = link, Transport = Transport.Icmp, IcmpType = 8 }.Build();

        var s = FrameDecoder.Summarize(frame, link);

        Assert.Equal(TransportKind.Icmp, s.Transport);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), s.Src);
        Assert.Equal(0, s.SrcPort);
        Assert.Equal(0, s.DstPort);
        Assert.Equal(FrameHints.None, s.Hints);
    }

    [Theory]
    [MemberData(nameof(AllLinks))]
    public void Summarize_IPv6Icmp_EachLinkType(LinkKind link)
    {
        var frame = new PacketBuilder { Link = link, Transport = Transport.Icmp, IcmpType = 128 }.IPv6Addresses().Build();

        var s = FrameDecoder.Summarize(frame, link);

        Assert.Equal(AddressFamily.InterNetworkV6, s.Family);
        Assert.Equal(TransportKind.Icmp, s.Transport);
        Assert.Equal(FrameHints.None, s.Hints);
    }

    [Fact]
    public void Summarize_NullBigEndianFamily_IsDecoded()
    {
        var frame = new PacketBuilder { Link = LinkKind.Null, NullFamilyBigEndian = true }.WithTcp("SYN").Build();

        var s = FrameDecoder.Summarize(frame, LinkKind.Null);

        Assert.Equal(TransportKind.Tcp, s.Transport);
        Assert.Equal(TcpFlags.Syn, s.Flags);
    }

    [Fact]
    public void Summarize_EthernetVlan_IsDecoded()
    {
        var b = new PacketBuilder();
        b.Vlans.Add(100);
        var s = FrameDecoder.Summarize(b.WithTcp("SYN").Build(), LinkKind.Ethernet);

        Assert.Equal(TransportKind.Tcp, s.Transport);
        Assert.Equal(7547, s.DstPort);
    }

    [Fact]
    public void Summarize_TcpOptions_PayloadLengthExcludesOptions()
    {
        var b = new PacketBuilder { TcpOptions = [2, 4, 0x05, 0xB4, 1, 3, 3, 7] }.WithPayload("0123456789");

        var s = FrameDecoder.Summarize(b.Build(), LinkKind.Ethernet);

        Assert.Equal(10, s.PayloadLength);
    }

    [Fact]
    public void Summarize_RstAndZeroWindow_SetHints()
    {
        var rst = new PacketBuilder { Window = 0 }.WithTcp("RST,ACK").Build();

        var s = FrameDecoder.Summarize(rst, LinkKind.Ethernet);

        Assert.True(s.Hints.HasFlag(FrameHints.Rst));
        Assert.True(s.Hints.HasFlag(FrameHints.ZeroWindow));
    }

    [Fact]
    public void Summarize_IPv4NonFirstFragment_DoesNotDecodeTransport()
    {
        var b = new PacketBuilder { FragmentOffset = 10 }.WithPayload("0123456789abcdef");

        var s = FrameDecoder.Summarize(b.Build(), LinkKind.Ethernet);

        Assert.Equal(TransportKind.Other, s.Transport);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), s.Src);
        Assert.False(s.Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void Summarize_IPv6ExtensionHeaders_FindsTcp()
    {
        // Hop-by-hop (next = destination options 60), destination options (next = TCP 6), 8 bytes each.
        var b = new PacketBuilder { IPv6ExtensionHeaders = [60, 0, 1, 4, 0, 0, 0, 0, 6, 0, 1, 4, 0, 0, 0, 0], IPv6NextHeader = 0 }
            .IPv6Addresses().WithTcp("SYN");

        var s = FrameDecoder.Summarize(b.Build(), LinkKind.Ethernet);

        Assert.Equal(TransportKind.Tcp, s.Transport);
        Assert.Equal(7547, s.DstPort);
        Assert.Equal(FrameHints.None, s.Hints);
    }

    [Fact]
    public void Summarize_Arp_HasNoAddresses()
    {
        var arp = Convert.FromHexString("ffffffffffff02000000000108060001080006040001020000000001c0000201" + "000000000000c0000202");

        var s = FrameDecoder.Summarize(arp, LinkKind.Ethernet);

        Assert.Equal(TransportKind.Other, s.Transport);
        Assert.Null(s.Src);
        Assert.Equal(AddressFamily.Unknown, s.Family);
    }

    [Theory]
    [InlineData(LinkKind.Ethernet, 10)]
    [InlineData(LinkKind.Ethernet, 14 + 12)]
    [InlineData(LinkKind.Ethernet, 14 + 20 + 10)]
    [InlineData(LinkKind.Null, 2)]
    [InlineData(LinkKind.LinuxSll, 10)]
    [InlineData(LinkKind.LinuxSll2, 10)]
    public void Summarize_TruncatedHeaders_AreMalformed_WithoutThrowing(LinkKind link, int keep)
    {
        var full = new PacketBuilder { Link = link }.WithTcp("SYN").Build();

        var s = FrameDecoder.Summarize(full.AsSpan(0, keep), link);

        Assert.True(s.Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void Summarize_EmptyFrame_IsMalformed()
    {
        var s = FrameDecoder.Summarize([], LinkKind.Ethernet);

        Assert.True(s.Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void Summarize_BogusIPv4HeaderLength_IsMalformed()
    {
        var frame = new PacketBuilder { IPv4VersionIhl = 0x42 }.Build();

        var s = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.True(s.Hints.HasFlag(FrameHints.Malformed));
        Assert.NotEqual(TransportKind.Tcp, s.Transport);
    }

    [Fact]
    public void Summarize_BogusTcpDataOffset_IsMalformed()
    {
        var frame = new PacketBuilder().WithTcp("SYN").Build();
        frame[14 + 20 + 12] = 0x02; // data offset 0

        var s = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.True(s.Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void Summarize_LiveAndFileFrames_GiveSameSummary()
    {
        var bytes = new PacketBuilder().WithTcp("PSH,ACK").WithPayload("POST /acs HTTP/1.1\r\n\r\n").Build();
        var live = new RawFrame(0, 123, bytes.Length, bytes);
        var file = new CaptureFileFrame(0, 123, bytes.Length, bytes);

        var a = FrameDecoder.Summarize(live, LinkKind.Ethernet);
        var b = FrameDecoder.Summarize(file, LinkKind.Ethernet);

        Assert.Equal(a, b);
        Assert.Equal(FrameDecoder.Summarize(bytes, LinkKind.Ethernet), a);
    }

    [Fact]
    public void Summarize_TenThousandRandomFrames_NeverThrow()
    {
        var rnd = new Random(20261204);
        LinkKind[] links = [LinkKind.Ethernet, LinkKind.Null, LinkKind.Loop, LinkKind.Raw, LinkKind.LinuxSll, LinkKind.LinuxSll2, LinkKind.Other];
        for (var i = 0; i < 10_000; i++)
        {
            var data = new byte[rnd.Next(0, 200)];
            rnd.NextBytes(data);
            var link = links[rnd.Next(links.Length)];
            var s = FrameDecoder.Summarize(data, link);
            Assert.Equal(link, s.Link);
            _ = ProtocolTreeBuilder.Build(data, link);
            _ = InfoFormatter.Format(data, link);
        }
    }

    [Fact]
    public void CapturedFrame_FromFileFrame_KeepsHasTimestampCommentAndSummary()
    {
        var bytes = new PacketBuilder().WithTcp("SYN").Build();
        var spb = new CaptureFileFrame(2, DateTime.UnixEpoch.Ticks, bytes.Length, bytes, "c", HasTimestamp: false);

        var f = CapturedFrame.FromFileFrame(spb, 7, LinkKind.Ethernet);

        Assert.Equal(7, f.Number);
        Assert.Equal(2, f.InterfaceId);
        Assert.False(f.HasTimestamp);
        Assert.Equal("c", f.Comment);
        Assert.Same(bytes, f.Data);
        Assert.Equal(TcpFlags.Syn, f.Summary.Flags);

        var live = CapturedFrame.FromRawFrame(new RawFrame(1, 55, bytes.Length, bytes), 8, LinkKind.Ethernet);
        Assert.True(live.HasTimestamp);
        Assert.Equal(55, live.TimestampTicksUtc);
        Assert.Equal(TcpFlags.Syn, live.Summary.Flags);
    }

    // PT1.3 review m4: TCP data offset < 5 (bogus header length). tshark still shows "src → dst [SYN] … bogus TCP header length".
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void Summarize_TcpDataOffsetBelowFive_KeepsPortsAndTcpNode(int doff)
    {
        var frame = new PacketBuilder().WithTcp("SYN").Build();
        var tcp = 14 + 20;
        frame[tcp + 12] = (byte)((frame[tcp + 12] & 0x0F) | (doff << 4));

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.Equal(TransportKind.Tcp, summary.Transport);
        Assert.Equal(40000, summary.SrcPort);
        Assert.Equal(7547, summary.DstPort);
        Assert.True(summary.Hints.HasFlag(FrameHints.Malformed));
        Assert.StartsWith("40000 → 7547 [SYN]", InfoFormatter.Format(frame, LinkKind.Ethernet), StringComparison.Ordinal);
        Assert.EndsWith("[Malformed Packet]", InfoFormatter.Format(frame, LinkKind.Ethernet), StringComparison.Ordinal);
        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
        ProtocolTreeTests.AssertNesting(tree, frame.Length);
        var tcpNode = ProtocolTreeTests.Flatten(tree).Single(n => n.Text.StartsWith("Transmission Control Protocol", StringComparison.Ordinal));
        Assert.Equal(tcp, tcpNode.Offset);
        Assert.Contains(tcpNode.Children, c => c.Text.StartsWith($"Header Length: {doff * 4} bytes ({doff}) [bogus, must be at least 20], Flags:", StringComparison.Ordinal));
        Assert.Equal(20, tcpNode.Length);
    }

    // PT1.3 review n8: UDP length larger than the IP payload is "[BAD UDP LENGTH …]" / Malformed in tshark 4.4.19; a snap-truncated
    // frame whose UDP length fits the declared IP payload is only "Packet size limited during capture".
    [Theory]
    [InlineData(false, 109, FrameHints.Malformed)]
    [InlineData(false, 400, FrameHints.Malformed)]
    [InlineData(true, 109, FrameHints.Malformed)]
    [InlineData(true, 400, FrameHints.Malformed)]
    public void Summarize_UdpLengthExceedsIpPayload_IsMalformed(bool v6, int udpLen, FrameHints expected)
    {
        var b = new PacketBuilder { Transport = Transport.Udp }.WithPayload(new byte[100]);
        if (v6)
        {
            b.IPv6Addresses();
        }
        var frame = b.Build();
        var udp = 14 + (v6 ? 40 : 20);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(udp + 4), (ushort)udpLen);

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.Equal(expected, summary.Hints & (FrameHints.Malformed | FrameHints.Truncated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Summarize_SnapTruncatedUdp_IsTruncatedNotMalformed(bool v6)
    {
        var b = new PacketBuilder { Transport = Transport.Udp }.WithPayload(new byte[100]);
        if (v6)
        {
            b.IPv6Addresses();
        }
        var frame = b.Build()[..(14 + (v6 ? 40 : 20) + 8 + 50)];

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.Equal(FrameHints.Truncated, summary.Hints & (FrameHints.Malformed | FrameHints.Truncated));
    }

    // PT1.3 re-review r1-n11: a truncated TCP header of 4-19 bytes. tshark 4.4.19 shows "40000 → 7547[Malformed Packet]" and a
    // TCP node (from 16 bytes it also shows "[SYN] Seq=0 Win=8192").
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(19)]
    public void Summarize_TruncatedTcpHeader_KeepsPortsAndTcpNode(int tcpBytes)
    {
        var full = new PacketBuilder().WithTcp("SYN").Build();
        var frame = full[..(34 + tcpBytes)];

        var summary = FrameDecoder.Summarize(frame, LinkKind.Ethernet);

        Assert.Equal(TransportKind.Tcp, summary.Transport);
        Assert.Equal(40000, summary.SrcPort);
        Assert.Equal(7547, summary.DstPort);
        Assert.True(summary.Hints.HasFlag(FrameHints.Malformed));
        var info = InfoFormatter.Format(frame, LinkKind.Ethernet);
        Assert.StartsWith("40000 → 7547", info, StringComparison.Ordinal);
        Assert.EndsWith("[Malformed Packet]", info, StringComparison.Ordinal);
        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
        ProtocolTreeTests.AssertNesting(tree, frame.Length);
        var tcp = ProtocolTreeTests.Flatten(tree).Single(n => n.Text.StartsWith("Transmission Control Protocol", StringComparison.Ordinal));
        Assert.Equal(34, tcp.Offset);
        Assert.Equal(tcpBytes, tcp.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Summarize_TcpHeaderUnderFourBytes_HasNoTcpNode(int tcpBytes)
    {
        var full = new PacketBuilder().WithTcp("SYN").Build();
        var frame = full[..(34 + tcpBytes)];

        Assert.NotEqual(TransportKind.Tcp, FrameDecoder.Summarize(frame, LinkKind.Ethernet).Transport);
        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
        Assert.DoesNotContain(ProtocolTreeTests.Flatten(tree), n => n.Text.StartsWith("Transmission Control Protocol", StringComparison.Ordinal));
    }
}
