using System.Buffers.Binary;
using System.Diagnostics;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;
using AcsTool.Testing;

namespace AcsTool.PacketCapture.Tests;

/// <summary>PT1.3: hostile / malformed frames — no throws, no hangs, bounded output.</summary>
public class DecoderHostileInputTests
{
    private static readonly LinkKind[] Links =
        [LinkKind.Ethernet, LinkKind.Null, LinkKind.Loop, LinkKind.Raw, LinkKind.LinuxSll, LinkKind.LinuxSll2, LinkKind.Other];

    private static void Exercise(ReadOnlySpan<byte> frame, LinkKind link)
    {
        _ = FrameDecoder.Summarize(frame, link);
        var tree = ProtocolTreeBuilder.Build(frame, link, new TcpRelativeBases(1, 2));
        ProtocolTreeTests.AssertNesting(tree, frame.Length);
        _ = InfoFormatter.Format(frame, link);
    }

    [Fact]
    public void MutatedFixtureFrames_NeverThrow_AndTreesNest()
    {
        var rnd = new Random(4242);
        var frames = new List<byte[]>();
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures", "pcap")).Where(f => !f.EndsWith(".py", StringComparison.Ordinal)))
        {
            var content = CaptureFileReader.ReadAll(new MemoryStream(File.ReadAllBytes(file)));
            frames.AddRange(content.Frames.Select(f => f.Data));
        }
        Assert.NotEmpty(frames);
        for (var i = 0; i < 5_000; i++)
        {
            var d = (byte[])frames[rnd.Next(frames.Count)].Clone();
            for (var m = rnd.Next(0, 8); m > 0 && d.Length > 0; m--)
            {
                d[rnd.Next(d.Length)] = (byte)rnd.Next(256);
            }
            if (rnd.Next(3) == 0 && d.Length > 0)
            {
                d = d[..rnd.Next(d.Length)];
            }
            foreach (var link in Links)
            {
                Exercise(d, link);
            }
        }
    }

    [Fact]
    public void TcpOptionWithZeroLength_DoesNotHang()
    {
        // PacketDotNet 1.4.8 OptionsCollection loops forever on this; our parser must not.
        var frame = new PacketBuilder { TcpOptions = [2, 0, 1, 1, 1, 1, 1, 1] }.WithTcp("SYN").Build();

        var sw = Stopwatch.StartNew();
        foreach (var link in Links)
        {
            Exercise(frame, link);
        }
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(FrameDecoder.Summarize(frame, LinkKind.Ethernet).Hints.HasFlag(FrameHints.Malformed));
    }

    [Fact]
    public void IPv6ExtensionHeaderChain_IsBounded()
    {
        // 40 hop-by-hop headers chained (next = 0), then TCP.
        var ext = new List<byte>();
        for (var i = 0; i < 40; i++)
        {
            ext.AddRange([0, 0, 1, 4, 0, 0, 0, 0]);
        }
        var frame = new PacketBuilder { IPv6ExtensionHeaders = ext.ToArray(), IPv6NextHeader = 0 }.IPv6Addresses().WithTcp("SYN").Build();

        var sw = Stopwatch.StartNew();
        Exercise(frame, LinkKind.Ethernet);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void DnsCompressionPointerLoop_DoesNotHang()
    {
        // Question name is a pointer to itself.
        var dns = new byte[12 + 6];
        BinaryPrimitives.WriteUInt16BigEndian(dns.AsSpan(4), 1); // qdcount
        dns[12] = 0xC0;
        dns[13] = 12;
        var frame = new PacketBuilder { Transport = Transport.Udp, SourcePort = 50000, DestinationPort = 53 }.WithPayload(dns).Build();

        var sw = Stopwatch.StartNew();
        Exercise(frame, LinkKind.Ethernet);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        // A question whose name is a self-pointer cannot be read: the frame is reported as plain UDP.
        Assert.Equal("50000 → 53 Len=18", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void TlsRecordDeclaringHugeLength_IsShownTruncated()
    {
        var tls = new byte[] { 22, 3, 3, 0xFF, 0xFF, 1, 0, 0, 0 };
        var frame = new PacketBuilder { SourcePort = 50000, DestinationPort = 443 }.WithTcp("PSH,ACK").WithPayload(tls).Build();

        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);

        ProtocolTreeTests.AssertNesting(tree, frame.Length);
        Assert.Contains(ProtocolTreeTests.Texts(tree), t => t.Contains("[truncated]", StringComparison.Ordinal));
    }

    [Fact]
    public void HttpChunkedWithBadChunkSize_IsHttpOnly()
    {
        var http = "POST /acs HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\nhello\r\n0\r\n\r\n";
        var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(http).Build();

        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    [Fact]
    public void CwmpBodyOverSmallLimit_IsNotParsed()
    {
        var padding = new string(' ', InfoFormatter.MaxCwmpBodyBytes);
        var body = "<soap-env:Envelope xmlns:soap-env=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:cwmp=\"urn:dslforum-org:cwmp-1-0\">" +
                   padding + "<soap-env:Body><cwmp:Inform><DeviceId><Manufacturer>a</Manufacturer><OUI>b</OUI><ProductClass>c</ProductClass><SerialNumber>d</SerialNumber></DeviceId>" +
                   "<Event></Event><MaxEnvelopes>1</MaxEnvelopes><CurrentTime>x</CurrentTime><RetryCount>0</RetryCount><ParameterList></ParameterList></cwmp:Inform></soap-env:Body></soap-env:Envelope>";
        var http = $"POST /acs HTTP/1.1\r\nContent-Length: {body.Length}\r\n\r\n{body}";
        var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(http).Build();

        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
    }

    // PT1.3 review M1: chunk sizes 7FFFFFFC-7FFFFFFF overflowed pos + size + 2 (IndexOutOfRange); 80000000-FFFFFFFF parsed as
    // negative ints (ArgumentOutOfRange from Slice).
    [Theory]
    [InlineData("7FFFFFFC")]
    [InlineData("7FFFFFFD")]
    [InlineData("7FFFFFFE")]
    [InlineData("7FFFFFFF")]
    [InlineData("80000000")]
    [InlineData("FFFFFFFE")]
    [InlineData("FFFFFFFF")]
    public void ChunkedHttp_HugeChunkSize_NeverThrows(string size)
    {
        var http = $"POST /acs HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n{size}\r\nab\r\n0\r\n\r\n";
        var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(http).Build();

        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
        ProtocolTreeTests.AssertNesting(tree, frame.Length);
    }

    [Fact]
    public void ChunkedHttp_AnyEightHexDigitChunkSize_NeverThrows()
    {
        var rng = new Random(20261204);
        var sizes = new List<uint> { 0, 1, 2, 0x7FFFFFFB, 0x7FFFFFFC, 0x7FFFFFFF, 0x80000000, 0x80000001, 0xFFFFFFFD, 0xFFFFFFFE, 0xFFFFFFFF };
        for (var i = 0; i < 3000; i++)
        {
            sizes.Add((uint)rng.NextInt64(0, 1L << 32));
        }
        foreach (var size in sizes)
        {
            foreach (var upper in new[] { "X8", "x8" })
            {
                var text = size.ToString(upper, System.Globalization.CultureInfo.InvariantCulture);
                var http = $"POST /acs HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n{text}\r\nab\r\n0\r\n\r\n";
                var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(http).Build();
                var info = InfoFormatter.Format(frame, LinkKind.Ethernet);
                var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
                Assert.StartsWith("POST /acs", info, StringComparison.Ordinal);
                ProtocolTreeTests.AssertNesting(tree, frame.Length);
            }
        }
    }

    // PT1.3 re-review r1-n9: chunk data runs to the end of the segment without its trailing CRLF. Must be "POST /acs", no throw
    // (kills the mutant that drops the "+2" in the chunk bounds check, HttpSegment.cs).
    [Theory]
    [InlineData("2\r\nXY")]
    [InlineData("2\r\nXY\r")]
    public void ChunkedHttp_ChunkDataEndsAtSegmentEnd_IsHttpOnly(string chunked)
    {
        var http = "POST /acs HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n" + chunked;
        var frame = new PacketBuilder().WithTcp("PSH,ACK").WithPayload(http).Build();

        Assert.Equal("POST /acs", InfoFormatter.Format(frame, LinkKind.Ethernet));
        var tree = ProtocolTreeBuilder.Build(frame, LinkKind.Ethernet);
        ProtocolTreeTests.AssertNesting(tree, frame.Length);
    }
}
