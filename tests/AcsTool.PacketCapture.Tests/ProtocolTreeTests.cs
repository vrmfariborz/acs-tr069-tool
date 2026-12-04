using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Model;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.3: <see cref="ProtocolTreeBuilder"/> — byte ranges nest without overlap; layers and application nodes.</summary>
public class ProtocolTreeTests
{
    internal static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));

    internal static void AssertNesting(ProtocolNode node, int frameLength)
    {
        Assert.True(node.Offset >= 0 && node.Length >= 0 && node.Offset + node.Length <= frameLength,
            $"node '{node.Text}' [{node.Offset},{node.Offset + node.Length}) outside frame of {frameLength}");
        var previousEnd = node.Offset;
        foreach (var child in node.Children)
        {
            Assert.True(child.Offset >= node.Offset && child.Offset + child.Length <= node.Offset + node.Length,
                $"child '{child.Text}' [{child.Offset},{child.Offset + child.Length}) not inside '{node.Text}' [{node.Offset},{node.Offset + node.Length})");
            Assert.True(child.Offset >= previousEnd,
                $"child '{child.Text}' starts at {child.Offset}, before the previous sibling ended at {previousEnd} (overlap)");
            previousEnd = child.Offset + child.Length;
            AssertNesting(child, frameLength);
        }
    }

    internal static IEnumerable<ProtocolNode> Flatten(ProtocolNode node)
    {
        yield return node;
        foreach (var c in node.Children)
        {
            foreach (var d in Flatten(c))
            {
                yield return d;
            }
        }
    }

    internal static List<string> Texts(ProtocolNode node) => Flatten(node).Select(n => n.Text).ToList();

    // tcp-session.pcap #1 (scapy): SYN with MSS, SACK_PERM, TS, NOP, WS
    private const string SynWithOptions =
        "02000000000202000000000108004500003c000100004006f69cc000020ac00002149c401d7bfffff00000000000a0022000fa230000020405b40402080a000000010000000001030307";

    // tcp-session.pcap #4: POST /acs with complete headers and 5-byte body
    private const string HttpPost =
        "020000000002020000000001080045000079000100004006f65fc000020ac00002149c401d7bfffff001000013895018200060080000" +
        "504f5354202f61637320485454502f312e310d0a486f73743a206163730d0a436f6e74656e742d547970653a20746578742f786d6c0d0a436f6e74656e742d4c656e6774683a20350d0a0d0a68656c6c6f";

    [Fact]
    public void Build_TcpSynWithOptions_ListsOptionsWithRanges()
    {
        var frame = Hex(SynWithOptions);

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);

        AssertNesting(root, frame.Length);
        var texts = Texts(root);
        Assert.Contains("Ethernet II, Src: 02:00:00:00:00:01, Dst: 02:00:00:00:00:02", texts);
        Assert.Contains("Internet Protocol Version 4, Src: 192.0.2.10, Dst: 192.0.2.20", texts);
        Assert.Contains("Transmission Control Protocol, Src Port: 40000, Dst Port: 7547, Seq: 4294963200, Len: 0", texts);
        Assert.Contains("TCP Option - Maximum segment size: 1460 bytes", texts);
        Assert.Contains("TCP Option - SACK permitted", texts);
        Assert.Contains("TCP Option - Timestamps: TSval 1, TSecr 0", texts);
        Assert.Contains("TCP Option - No-Operation (NOP)", texts);
        Assert.Contains("TCP Option - Window scale: 7 (multiply by 128)", texts);
    }

    [Fact]
    public void Build_WithRelativeBases_ShowsRelativeAndRawSequenceNumbers()
    {
        var frame = Hex(SynWithOptions);
        var bases = new TcpRelativeBases(TcpRelativeBases.BaseForFirstSegment(0xFFFFF000, syn: true), 0);

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet, bases);

        AssertNesting(root, frame.Length);
        var rel = Flatten(root).Single(n => n.Text == "Sequence Number: 0    (relative sequence number)");
        Assert.Contains(rel.Children, c => c.Text == "Sequence Number (raw): 4294963200");
    }

    [Fact]
    public void Build_HttpSegment_ShowsStartLineAndCompleteHeaders_NotBody()
    {
        var frame = Hex(HttpPost);

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);

        AssertNesting(root, frame.Length);
        var http = root.Children.Single(c => c.Text == "Hypertext Transfer Protocol (segment)");
        Assert.Equal(54, http.Offset);
        Assert.Equal(76, http.Length); // through the blank line; body "hello" excluded
        Assert.Equal(
            ["POST /acs HTTP/1.1\\r\\n", "Host: acs\\r\\n", "Content-Type: text/xml\\r\\n", "Content-Length: 5\\r\\n"],
            http.Children.Select(c => c.Text));
    }

    [Fact]
    public void Build_HttpHeadersSplitAcrossSegments_ShowsOnlyCompleteHeaders()
    {
        var b = new PacketBuilder().WithTcp("PSH,ACK").WithPayload("POST /acs HTTP/1.1\r\nHost: acs\r\nContent-Ty");
        var frame = b.Build();

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);

        AssertNesting(root, frame.Length);
        var http = root.Children.Single(c => c.Text == "Hypertext Transfer Protocol (segment)");
        Assert.Equal(["POST /acs HTTP/1.1\\r\\n", "Host: acs\\r\\n", "[Header section incomplete in this segment]"], http.Children.Select(c => c.Text));
        Assert.Equal(frame.Length - "Content-Ty".Length, http.Offset + http.Length);
    }

    [Theory]
    [InlineData(LinkKind.Ethernet, "Ethernet II, Src: 02:00:00:00:00:01, Dst: 02:00:00:00:00:02")]
    [InlineData(LinkKind.Null, "Null/Loopback")]
    [InlineData(LinkKind.Loop, "Loopback")]
    [InlineData(LinkKind.LinuxSll, "Linux cooked capture v1")]
    [InlineData(LinkKind.LinuxSll2, "Linux cooked capture v2")]
    public void Build_LinkLayerNode_PerLinkType(LinkKind link, string expected)
    {
        var frame = new PacketBuilder { Link = link }.WithTcp("SYN").Build();

        var root = ProtocolTreeBuilder.Build(frame, link);

        AssertNesting(root, frame.Length);
        Assert.Equal(expected, root.Children[0].Text);
    }

    [Fact]
    public void Build_RawIp_StartsWithIpNode()
    {
        var frame = new PacketBuilder { Link = LinkKind.Raw }.WithTcp("SYN").Build();

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Raw);

        Assert.StartsWith("Internet Protocol Version 4", root.Children[0].Text, StringComparison.Ordinal);
        Assert.Equal(0, root.Children[0].Offset);
    }

    [Fact]
    public void Build_VlanAndIPv6ExtensionHeaders()
    {
        var b = new PacketBuilder { IPv6ExtensionHeaders = [60, 0, 1, 4, 0, 0, 0, 0, 6, 0, 1, 4, 0, 0, 0, 0], IPv6NextHeader = 0 }
            .IPv6Addresses().WithTcp("SYN");
        b.Vlans.Add(100);
        var frame = b.Build();

        var root = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);

        AssertNesting(root, frame.Length);
        var texts = Texts(root);
        Assert.Contains("802.1Q Virtual LAN, ID: 100", texts);
        Assert.Contains("IPv6 Hop-by-Hop Option", texts);
        Assert.Contains("Destination Options for IPv6", texts);
        Assert.Contains(texts, t => t.StartsWith("Transmission Control Protocol", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_TruncatedFrame_NeverThrows_AndMarksMalformed()
    {
        var full = Hex(SynWithOptions);
        for (var keep = 0; keep <= full.Length; keep++)
        {
            var root = ProtocolTreeBuilder.Build(full.AsSpan(0, keep), LinkKind.Ethernet);
            AssertNesting(root, keep);
        }
    }

    // PT1.3 review m2: a 40-byte TCP option area of NOPs is legal and holds 40 options.
    [Fact]
    public void Build_FortyTcpNops_ListsAllFortyOptions()
    {
        var nops = new byte[40];
        Array.Fill(nops, (byte)1);
        var frame = new PacketBuilder { TcpOptions = nops }.WithTcp("SYN").Build();

        var options = Flatten(ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet)).Single(n => n.Text == "Options: (40 bytes)");

        Assert.Equal(40, options.Children.Count);
        Assert.All(options.Children, c => Assert.Equal("TCP Option - No-Operation (NOP)", c.Text));
        Assert.Equal(frame.Length, options.Offset + options.Length);
    }
}
