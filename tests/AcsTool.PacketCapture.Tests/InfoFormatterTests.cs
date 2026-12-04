using System.Text;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>
/// PT1.3: <see cref="InfoFormatter"/>. Expected strings are tshark 4.4.19 <c>_ws.col.Info</c> output for the same frames
/// (generated with scapy in a scratch folder; see IMPLEMENTATION_NOTES "Frame decoder").
/// </summary>
public class InfoFormatterTests
{
    private static byte[] Hex(string hex) => ProtocolTreeTests.Hex(hex);

    // tcp-session.pcap: handshake (client ISN 0xFFFFF000, server ISN 5000), POST, FINs; #9/#10 a second stream mid-stream.
    private static readonly string[] TcpSession =
    [
        "02000000000202000000000108004500003c000100004006f69cc000020ac00002149c401d7bfffff00000000000a0022000fa230000020405b40402080a000000010000000001030307",
        "02000000000202000000000108004500002c000100004006f6acc0000214c000020a1d7b9c4000001388fffff0016012200036b20000020405b4",
        "020000000002020000000001080045000028000100004006f6b0c000020ac00002149c401d7bfffff00100001389501020004e6f0000",
        "020000000002020000000001080045000079000100004006f65fc000020ac00002149c401d7bfffff001000013895018200060080000504f5354202f61637320485454502f312e310d0a486f73743a206163730d0a436f6e74656e742d547970653a20746578742f786d6c0d0a436f6e74656e742d4c656e6774683a20350d0a0d0a68656c6c6f",
        "020000000002020000000001080045000028000100004006f6b0c0000214c000020a1d7b9c4000001389fffff052501020004e1e0000",
        "020000000002020000000001080045000028000100004006f6b0c000020ac00002149c401d7bfffff05200001389501120004e1d0000",
        "020000000002020000000001080045000028000100004006f6b0c0000214c000020a1d7b9c4000001389fffff053501120004e1c0000",
        "020000000002020000000001080045000028000100004006f6b0c000020ac00002149c401d7bfffff0530000138a501020004e1c0000",
        "02000000000202000000000108004500003b000100004006f69dc000020ac00002149c411d7b000003090000037850182000456b0000474554202f7820485454502f312e310d0a0d0a",
        "020000000002020000000001080045000028000100004006f6b0c0000214c000020a1d7b9c41000003780000031c501020004b650000",
    ];

    /// <summary>tshark -T fields -e _ws.col.Info (relative sequence numbers on, the Wireshark default).</summary>
    private static readonly string[] TcpSessionInfo =
    [
        "40000 → 7547 [SYN] Seq=0 Win=8192 Len=0 MSS=1460 SACK_PERM TSval=1 TSecr=0 WS=128",
        "7547 → 40000 [SYN, ACK] Seq=0 Ack=1 Win=8192 Len=0 MSS=1460",
        "40000 → 7547 [ACK] Seq=1 Ack=1 Win=8192 Len=0",
        "POST /acs", // tshark: "POST /acs HTTP/1.1" — PT1.3 drops the version (task: "otherwise just POST /acs")
        "7547 → 40000 [ACK] Seq=1 Ack=82 Win=8192 Len=0",
        "40000 → 7547 [FIN, ACK] Seq=82 Ack=1 Win=8192 Len=0",
        "7547 → 40000 [FIN, ACK] Seq=1 Ack=83 Win=8192 Len=0",
        "40000 → 7547 [ACK] Seq=83 Ack=2 Win=8192 Len=0",
        "GET /x", // tshark: "GET /x HTTP/1.1"
        "7547 → 40001 [ACK] Seq=1 Ack=20 Win=8192 Len=0",
    ];

    [Fact]
    public void Format_RelativeSequenceNumbers_MatchTshark_OnTcpSession()
    {
        // Per-direction bases, as the PT1.4 stream tracker will supply them: computed here with Wireshark's rule
        // (first segment in a direction: SYN → base = seq; otherwise base = seq − 1), keyed by (stream, source endpoint).
        var bases = new Dictionary<(int Stream, string Endpoint), uint>();
        for (var i = 0; i < TcpSession.Length; i++)
        {
            var frame = Hex(TcpSession[i]);
            var s = FrameDecoder.Summarize(frame, LinkKind.Ethernet);
            var stream = i < 8 ? 0 : 1;
            var src = $"{s.Src}:{s.SrcPort}";
            var dst = $"{s.Dst}:{s.DstPort}";
            if (!bases.ContainsKey((stream, src)))
            {
                bases[(stream, src)] = TcpRelativeBases.BaseForFirstSegment(s.Seq, s.Flags.HasFlag(Model.TcpFlags.Syn));
            }
            if (!bases.ContainsKey((stream, dst)) && s.Flags.HasFlag(Model.TcpFlags.Syn) && s.Flags.HasFlag(Model.TcpFlags.Ack))
            {
                bases[(stream, dst)] = s.Ack; // SYN,ACK acknowledges the SYN: the peer's ISN
            }
            var relative = new TcpRelativeBases(bases[(stream, src)], bases.GetValueOrDefault((stream, dst)));

            var info = InfoFormatter.Format(frame, LinkKind.Ethernet, relative);

            Assert.Equal(TcpSessionInfo[i].TrimEnd(), info.TrimEnd());
        }
    }

    [Fact]
    public void Format_WithoutBases_ShowsRawSequenceNumbers()
    {
        var info = InfoFormatter.Format(Hex(TcpSession[0]), LinkKind.Ethernet);

        Assert.Equal("40000 → 7547 [SYN] Seq=4294963200 Win=8192 Len=0 MSS=1460 SACK_PERM TSval=1 TSecr=0 WS=128", info);
    }

    [Theory]
    // misc.pcap: DNS query/response/NXDOMAIN, ICMPv6 echo, ICMPv4 echo request/reply, unreachable, TTL exceeded
    [InlineData("02000000000202000000000108004500003d000100004011f678c0000201c0000235c350003500296f6912340100000100000000000003616373076578616d706c6503636f6d0000010001",
        "Standard query 0x1234 A acs.example.com")]
    [InlineData("02000000000202000000000108004500007b000100004011f63ac0000235c00002010035c35000674ecb12348180000100010000000003616373076578616d706c6503636f6d000001000103616373076578616d706c6503636f6d0000010001000000000004c000026303616373076578616d706c6503636f6d0000010001000000000004c0000262",
        "Standard query response 0x1234 A acs.example.com A 192.0.2.99")]
    [InlineData("02000000000202000000000108004500003e000100004011f677c0000235c00002010035c350002af0bb005581030001000000000000046e6f7065076578616d706c6503636f6d00001c0001",
        "Standard query response 0x0055 No such name AAAA nope.example.com")]
    [InlineData("02000000000202000000000186dd6000000000083a4020010db800000000000000000000000120010db80000000000000000000000028000244500010002",
        "Echo (ping) request id=0x0001, seq=2, hop limit=64")]
    [InlineData("02000000000202000000000108004500001c000100004001f6dcc0000201c00002020800f7fd00010001",
        "Echo (ping) request  id=0x0001, seq=1/256, ttl=64")]
    [InlineData("020000000002020000000001080045000038000100004001f6c0c0000202c00002010303811a000000004500001c000100004011f6ccc0000201c000020213881d7b00084ad7",
        "Destination unreachable (Port unreachable)")]
    [InlineData("020000000002020000000001080045000038000100004001f6c0c0000202c00002010b00791d000000004500001c000100004011f6ccc0000201c000020213881d7b00084ad7",
        "Time-to-live exceeded (Time to live exceeded in transit)")]
    public void Format_DnsAndIcmp_MatchTshark(string hex, string expected)
    {
        Assert.Equal(expected, InfoFormatter.Format(Hex(hex), LinkKind.Ethernet));
    }

    [Fact]
    public void Format_TlsClientHello_ShowsSni()
    {
        var hello = Hex("02000000000202000000000108004500008c000100004006f667c0000201c0000202c35001bb00000001000000015018200045080000160303005f0100005b030300000000d14b6489fc94cdee0b8a9fbb2680f7357762b867c30ff84bacef3eab00001ac02bc023c02fc027009e0067009c003cc009c0130033002f000a0100001800000014001200000f6163732e6578616d706c652e636f6d");
        var alert = Hex("02000000000202000000000108004500002f000100004006f6c4c0000201c0000202c35001bb00000bb80000000150182000f8f7000015030300020228");

        Assert.Equal("Client Hello (SNI=acs.example.com)", InfoFormatter.Format(hello, LinkKind.Ethernet));
        Assert.Equal("Alert (Level: Fatal, Description: Handshake Failure)", InfoFormatter.Format(alert, LinkKind.Ethernet));
    }

    private static byte[] HttpFrame(string http, ushort srcPort = 40000, ushort dstPort = 7547) =>
        new PacketBuilder { SourcePort = srcPort, DestinationPort = dstPort }.WithTcp("PSH,ACK").WithPayload(Encoding.UTF8.GetBytes(http)).Build();

    private static string InformBody(string events)
    {
        var structs = string.Concat(events.Split('|').Select(e => $"<EventStruct><EventCode>{e}</EventCode><CommandKey></CommandKey></EventStruct>"));
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<soap-env:Envelope xmlns:soap-env=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
               "xmlns:soap-enc=\"http://schemas.xmlsoap.org/soap/encoding/\" xmlns:cwmp=\"urn:dslforum-org:cwmp-1-0\">" +
               "<soap-env:Header><cwmp:ID soap-env:mustUnderstand=\"1\">1</cwmp:ID></soap-env:Header><soap-env:Body><cwmp:Inform>" +
               "<DeviceId><Manufacturer>Acme</Manufacturer><OUI>00D09E</OUI><ProductClass>IGD</ProductClass><SerialNumber>SN1</SerialNumber></DeviceId>" +
               $"<Event soap-enc:arrayType=\"cwmp:EventStruct[1]\">{structs}</Event>" +
               "<MaxEnvelopes>1</MaxEnvelopes><CurrentTime>2026-10-28T23:10:04+03:30</CurrentTime><RetryCount>0</RetryCount>" +
               "<ParameterList soap-enc:arrayType=\"cwmp:ParameterValueStruct[0]\"></ParameterList>" +
               "</cwmp:Inform></soap-env:Body></soap-env:Envelope>";
    }

    private static string Post(string body, string extraHeaders = "") =>
        $"POST /acs HTTP/1.1\r\nHost: acs\r\nContent-Type: text/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{extraHeaders}\r\n{body}";

    [Fact]
    public void Format_CompleteInformInSegment_AppendsCwmpEvents()
    {
        var frame = HttpFrame(Post(InformBody("1 BOOT")));

        Assert.Equal("POST /acs, Inform (1 BOOT)", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void Format_InformWithTwoEvents_ListsBoth()
    {
        var frame = HttpFrame(Post(InformBody("1 BOOT|M Reboot")));

        Assert.Equal("POST /acs, Inform (1 BOOT, M Reboot)", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void Format_InformBodySplitAcrossSegments_ShowsHttpOnly()
    {
        var full = Post(InformBody("1 BOOT"));
        var frame = HttpFrame(full[..(full.Length - 200)]);

        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void Format_ChunkedCompleteInform_AppendsCwmpEvents()
    {
        var body = InformBody("2 PERIODIC");
        var bytes = Encoding.UTF8.GetByteCount(body);
        var http = $"POST /acs HTTP/1.1\r\nHost: acs\r\nTransfer-Encoding: chunked\r\n\r\n{bytes:x}\r\n{body}\r\n0\r\n\r\n";

        Assert.Equal("POST /acs, Inform (2 PERIODIC)", InfoFormatter.Format(HttpFrame(http), LinkKind.Ethernet));
    }

    [Fact]
    public void Format_HttpResponse_KeepsStatusLine()
    {
        var frame = HttpFrame("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", srcPort: 7547, dstPort: 40000);

        Assert.Equal("HTTP/1.1 200 OK", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void Format_MalformedFrame_AppendsMarker()
    {
        var info = InfoFormatter.Format(Hex(TcpSession[0]).AsSpan(0, 30), LinkKind.Ethernet);

        Assert.EndsWith("[Malformed Packet]", info, StringComparison.Ordinal);
    }

    // PT1.3 review m1: control characters in TLS SNI and CWMP event codes must be replaced like HTTP/DNS strings.
    [Fact]
    public void Format_TlsSniWithControlCharacters_IsSanitized()
    {
        var hello = Hex("02000000000202000000000108004500008c000100004006f667c0000201c0000202c35001bb00000001000000015018200045080000160303005f0100005b030300000000d14b6489fc94cdee0b8a9fbb2680f7357762b867c30ff84bacef3eab00001ac02bc023c02fc027009e0067009c003cc009c0130033002f000a0100001800000014001200000f6163731b0078610a706c652e636f6d");

        var info = InfoFormatter.Format(hello, LinkKind.Ethernet);

        Assert.Equal("Client Hello (SNI=acs..xa.ple.com)", info);
    }

    [Fact]
    public void Build_TlsSniWithControlCharacters_IsSanitized()
    {
        var hello = Hex("02000000000202000000000108004500008c000100004006f667c0000201c0000202c35001bb00000001000000015018200045080000160303005f0100005b030300000000d14b6489fc94cdee0b8a9fbb2680f7357762b867c30ff84bacef3eab00001ac02bc023c02fc027009e0067009c003cc009c0130033002f000a0100001800000014001200000f6163731b0078610a706c652e636f6d");

        var texts = ProtocolTreeTests.Texts(ProtocolTreeBuilder.Build(hello, LinkKind.Ethernet));

        Assert.Contains("Server Name: acs..xa.ple.com", texts);
        Assert.All(texts, t => Assert.DoesNotContain(t, c => char.IsControl(c)));
    }

    [Fact]
    public void Format_CwmpEventCodeWithControlCharacters_IsSanitized()
    {
        var frame = HttpFrame(Post(InformBody("1 BOOT&#xA;X|M Reboot")));

        var info = InfoFormatter.Format(frame, LinkKind.Ethernet);

        Assert.Equal("POST /acs, Inform (1 BOOT.X, M Reboot)", info);
        Assert.DoesNotContain(info, c => char.IsControl(c));
    }

    // PT1.3 review m3: the XML is complete but the HTTP body is not (chunked, final 0-chunk missing / Content-Length larger than
    // the bytes present). The BodyComplete gate must suppress the CWMP label.
    [Fact]
    public void Format_ChunkedInformXmlCompleteButFinalChunkMissing_ShowsHttpOnly()
    {
        var body = InformBody("1 BOOT");
        var bytes = Encoding.UTF8.GetByteCount(body);
        var complete = $"POST /acs HTTP/1.1\r\nHost: acs\r\nTransfer-Encoding: chunked\r\n\r\n{bytes:x}\r\n{body}\r\n0\r\n\r\n";
        var missingTerminator = $"POST /acs HTTP/1.1\r\nHost: acs\r\nTransfer-Encoding: chunked\r\n\r\n{bytes:x}\r\n{body}\r\n";

        Assert.Equal("POST /acs, Inform (1 BOOT)", InfoFormatter.Format(HttpFrame(complete), LinkKind.Ethernet));
        Assert.Equal("POST /acs", InfoFormatter.Format(HttpFrame(missingTerminator), LinkKind.Ethernet));
    }

    [Fact]
    public void Format_ContentLengthLargerThanPresentButXmlComplete_ShowsHttpOnly()
    {
        var body = InformBody("1 BOOT");
        var len = Encoding.UTF8.GetByteCount(body);
        var http = $"POST /acs HTTP/1.1\r\nHost: acs\r\nContent-Type: text/xml\r\nContent-Length: {len + 10}\r\n\r\n{body}";

        Assert.Equal("POST /acs", InfoFormatter.Format(HttpFrame(http), LinkKind.Ethernet));
    }

    // PT1.3 review m3: 64 KiB CWMP limit. Not reachable through one frame: an IP packet is at most 65,535 bytes (16-bit length
    // field) and Null (4) + IPv4 (20) + TCP (20) + minimal HTTP headers (~40) leave at most ~65,450 body bytes. This test uses the
    // largest HTTP body one Null/IPv4 frame can carry and checks it is still labelled (below the limit).
    [Fact]
    public void Format_LargestCwmpBodyInOneFrame_IsLabelled()
    {
        var httpHeader = "POST / HTTP/1.1\r\nContent-Length: {0}\r\n\r\n";
        var bodyLen = 65535 - 20 - 20 - 45;
        bodyLen -= string.Format(System.Globalization.CultureInfo.InvariantCulture, httpHeader, bodyLen).Length - 45;
        var hh = string.Format(System.Globalization.CultureInfo.InvariantCulture, httpHeader, bodyLen);
        var baseBody = InformBody("1 BOOT");
        var decl = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n";
        var pad = bodyLen - Encoding.UTF8.GetByteCount(baseBody);
        var body = decl + "<!--" + new string('x', pad - 7) + "-->" + baseBody[decl.Length..];
        Assert.Equal(bodyLen, Encoding.UTF8.GetByteCount(body));
        var frame = new PacketBuilder { Link = LinkKind.Null }.WithTcp("PSH,ACK").WithPayload(Encoding.UTF8.GetBytes(hh + body)).Build();
        var ipTotal = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4 + 2));

        Assert.Equal(65535, ipTotal);
        Assert.Equal(4 + 65535, frame.Length);
        Assert.True(bodyLen < InfoFormatter.MaxCwmpBodyBytes);
        Assert.Equal("POST /, Inform (1 BOOT)", InfoFormatter.Format(frame, LinkKind.Null));
    }
}
