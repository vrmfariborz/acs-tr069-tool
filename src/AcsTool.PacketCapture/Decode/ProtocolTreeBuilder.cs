using System.Buffers.Binary;
using System.Globalization;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Decode;

/// <summary>
/// Protocol tree for one frame (design §10.1): link layer → IP (incl. IPv6 extension headers) → TCP (incl. options) / UDP /
/// ICMP → DNS summary, TLS record headers (handshake type, ClientHello SNI), HTTP start line + complete headers in the segment.
/// Layer nodes are siblings under the root "Frame" node (as in Wireshark), each covering its own header bytes, so sibling
/// ranges never overlap and children lie inside their parent. Built on demand for the selected frame (PT-4). Never throws.
/// </summary>
public static class ProtocolTreeBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static ProtocolNode Build(ReadOnlySpan<byte> frame, LinkKind link, TcpRelativeBases? relative = null)
    {
        var p = new FrameParser(frame, link);
        var children = new List<ProtocolNode>();
        var s = p.Bytes;
        AddLinkNodes(p, s, children);
        if (p.Ip.Present)
        {
            children.Add(p.Ip.IsV6 ? BuildIPv6(p, s) : BuildIPv4(p, s));
        }
        switch (p.Transport.Kind)
        {
            case TransportKind.Tcp:
                children.Add(BuildTcp(p, s, relative));
                break;
            case TransportKind.Udp:
                children.Add(BuildUdp(p, s));
                break;
            case TransportKind.Icmp:
                children.Add(BuildIcmp(p, s));
                break;
        }
        AddApplicationNode(p, s, children);
        var rootText = $"Frame: {p.Length.ToString(Inv)} bytes captured";
        if (p.Hints.HasFlag(FrameHints.Malformed))
        {
            rootText += " [Malformed]";
        }
        return new ProtocolNode(rootText, 0, p.Length, children);
    }

    private static void AddLinkNodes(FrameParser p, ReadOnlySpan<byte> s, List<ProtocolNode> children)
    {
        foreach (var l in p.Links)
        {
            switch (l.Kind)
            {
                case LinkHeaderKind.Ethernet when l.Length >= 14:
                    {
                        var dst = ProtocolNames.Mac(s.Slice(0, 6));
                        var src = ProtocolNames.Mac(s.Slice(6, 6));
                        children.Add(new ProtocolNode($"Ethernet II, Src: {src}, Dst: {dst}", 0, 14,
                        [
                            ProtocolNode.Leaf($"Destination: {dst}", 0, 6),
                            ProtocolNode.Leaf($"Source: {src}", 6, 6),
                            ProtocolNode.Leaf($"Type: {ProtocolNames.EtherType(l.Protocol)}", 12, 2),
                        ]));
                        break;
                    }
                case LinkHeaderKind.Vlan:
                    children.Add(new ProtocolNode($"802.1Q Virtual LAN, ID: {l.VlanId.ToString(Inv)}", l.Offset, l.Length,
                    [
                        ProtocolNode.Leaf($"ID: {l.VlanId.ToString(Inv)}", l.Offset, 2),
                        ProtocolNode.Leaf($"Type: {ProtocolNames.EtherType(l.Protocol)}", l.Offset + 2, 2),
                    ]));
                    break;
                case LinkHeaderKind.Null when l.Length >= 4:
                    {
                        var family = p.Link == LinkKind.Loop ? "Loopback" : "Null/Loopback";
                        var proto = l.Protocol switch { 2 => "IPv4 (2)", 24 or 28 or 30 => $"IPv6 ({l.Protocol.ToString(Inv)})", _ => l.Protocol.ToString(Inv) };
                        children.Add(new ProtocolNode(family, 0, 4, [ProtocolNode.Leaf($"Family: {proto}", 0, 4)]));
                        break;
                    }
                case LinkHeaderKind.LinuxSll when l.Length >= 16:
                    children.Add(new ProtocolNode("Linux cooked capture v1", 0, 16,
                        [ProtocolNode.Leaf($"Protocol type: {ProtocolNames.EtherType(l.Protocol)}", 14, 2)]));
                    break;
                case LinkHeaderKind.LinuxSll2 when l.Length >= 20:
                    children.Add(new ProtocolNode("Linux cooked capture v2", 0, 20,
                        [ProtocolNode.Leaf($"Protocol type: {ProtocolNames.EtherType(l.Protocol)}", 0, 2)]));
                    break;
                default:
                    if (l.Length > 0)
                    {
                        children.Add(ProtocolNode.Leaf($"{LinkName(l.Kind)} (truncated)", l.Offset, l.Length));
                    }
                    break;
            }
        }
    }

    private static string LinkName(LinkHeaderKind k) => k switch
    {
        LinkHeaderKind.Ethernet => "Ethernet II",
        LinkHeaderKind.Vlan => "802.1Q Virtual LAN",
        LinkHeaderKind.Null => "Null/Loopback",
        LinkHeaderKind.LinuxSll => "Linux cooked capture v1",
        _ => "Linux cooked capture v2",
    };

    private static ProtocolNode BuildIPv4(FrameParser p, ReadOnlySpan<byte> s)
    {
        var ip = p.Ip;
        var o = ip.Offset;
        var kids = new List<ProtocolNode>
        {
            ProtocolNode.Leaf($"Header Length: {ip.HeaderLength.ToString(Inv)} bytes ({(ip.HeaderLength / 4).ToString(Inv)})", o, 1),
            ProtocolNode.Leaf($"Total Length: {ip.TotalLength.ToString(Inv)}", o + 2, 2),
            ProtocolNode.Leaf($"Identification: 0x{ip.Identification.ToString("x4", Inv)} ({ip.Identification.ToString(Inv)})", o + 4, 2),
            ProtocolNode.Leaf($"Flags: 0x{((s[o + 6] >> 5) & 0x7).ToString("x", Inv)}{(ip.MoreFragments ? " (More fragments)" : string.Empty)}, Fragment Offset: {(ip.FragmentOffset * 8).ToString(Inv)}", o + 6, 2),
            ProtocolNode.Leaf($"Time to Live: {ip.HopLimit.ToString(Inv)}", o + 8, 1),
            ProtocolNode.Leaf($"Protocol: {ProtocolNames.IpProtocol(ip.Protocol)}", o + 9, 1),
            ProtocolNode.Leaf($"Header Checksum: 0x{BinaryPrimitives.ReadUInt16BigEndian(s[(o + 10)..]).ToString("x4", Inv)}", o + 10, 2),
            ProtocolNode.Leaf($"Source Address: {ip.Src}", o + 12, 4),
            ProtocolNode.Leaf($"Destination Address: {ip.Dst}", o + 16, 4),
        };
        if (ip.HeaderLength > 20)
        {
            kids.Add(ProtocolNode.Leaf($"Options: ({(ip.HeaderLength - 20).ToString(Inv)} bytes)", o + 20, ip.HeaderLength - 20));
        }
        return new ProtocolNode($"Internet Protocol Version 4, Src: {ip.Src}, Dst: {ip.Dst}", o, ip.HeaderLength, kids);
    }

    private static ProtocolNode BuildIPv6(FrameParser p, ReadOnlySpan<byte> s)
    {
        var ip = p.Ip;
        var o = ip.Offset;
        var kids = new List<ProtocolNode>
        {
            ProtocolNode.Leaf($"Payload Length: {BinaryPrimitives.ReadUInt16BigEndian(s[(o + 4)..]).ToString(Inv)}", o + 4, 2),
            ProtocolNode.Leaf($"Next Header: {ProtocolNames.IpProtocol(s[o + 6])}", o + 6, 1),
            ProtocolNode.Leaf($"Hop Limit: {ip.HopLimit.ToString(Inv)}", o + 7, 1),
            ProtocolNode.Leaf($"Source Address: {ip.Src}", o + 8, 16),
            ProtocolNode.Leaf($"Destination Address: {ip.Dst}", o + 24, 16),
        };
        for (var i = 0; i < p.ExtensionCount; i++)
        {
            var e = p.GetExtension(i);
            kids.Add(new ProtocolNode(ProtocolNames.ExtensionHeader(e.Type), e.Offset, e.Length,
                [ProtocolNode.Leaf($"Next Header: {ProtocolNames.IpProtocol(e.NextHeader)}", e.Offset, 1)]));
        }
        return new ProtocolNode($"Internet Protocol Version 6, Src: {ip.Src}, Dst: {ip.Dst}", o, ip.HeaderLength, kids);
    }

    private static ProtocolNode BuildTcp(FrameParser p, ReadOnlySpan<byte> s, TcpRelativeBases? relative)
    {
        var t = p.Transport;
        var o = t.Offset;
        var kids = new List<ProtocolNode>
        {
            ProtocolNode.Leaf($"Source Port: {t.SrcPort.ToString(Inv)}", o, 2),
            ProtocolNode.Leaf($"Destination Port: {t.DstPort.ToString(Inv)}", o + 2, 2),
        };
        var avail = Math.Min(t.HeaderLength, s.Length - o);
        if (t.TruncatedHeader)
        {
            // Truncated TCP header: only rows whose bytes are fully present (PT1.3 re-review r1-n11).
            if (avail >= 8)
            {
                kids.Add(ProtocolNode.Leaf($"Sequence Number: {t.Seq.ToString(Inv)}", o + 4, 4));
            }
            if (avail >= 12)
            {
                kids.Add(ProtocolNode.Leaf($"Acknowledgment Number: {t.Ack.ToString(Inv)}", o + 8, 4));
            }
            if (avail >= 14)
            {
                kids.Add(ProtocolNode.Leaf($"Flags: 0x{((ushort)t.Flags).ToString("x3", Inv)} ({ProtocolNames.TcpFlagsText(t.Flags)})", o + 12, 2));
            }
            if (avail >= 16)
            {
                kids.Add(ProtocolNode.Leaf($"Window: {t.Window.ToString(Inv)}", o + 14, 2));
            }
            if (avail >= 18)
            {
                kids.Add(ProtocolNode.Leaf($"Checksum: 0x{BinaryPrimitives.ReadUInt16BigEndian(s[(o + 16)..]).ToString("x4", Inv)}", o + 16, 2));
            }
            return new ProtocolNode(
                $"Transmission Control Protocol, Src Port: {t.SrcPort.ToString(Inv)}, Dst Port: {t.DstPort.ToString(Inv)} [truncated header]",
                o, avail, kids);
        }
        if (relative is { } b)
        {
            kids.Add(new ProtocolNode($"Sequence Number: {b.RelativeSequence(t.Seq).ToString(Inv)}    (relative sequence number)", o + 4, 4,
                [ProtocolNode.Leaf($"Sequence Number (raw): {t.Seq.ToString(Inv)}", o + 4, 4)]));
            if (t.Flags.HasFlag(TcpFlags.Ack))
            {
                kids.Add(new ProtocolNode($"Acknowledgment Number: {b.RelativeAcknowledgment(t.Ack).ToString(Inv)}    (relative ack number)", o + 8, 4,
                    [ProtocolNode.Leaf($"Acknowledgment number (raw): {t.Ack.ToString(Inv)}", o + 8, 4)]));
            }
            else
            {
                kids.Add(ProtocolNode.Leaf($"Acknowledgment Number: {t.Ack.ToString(Inv)}", o + 8, 4));
            }
        }
        else
        {
            kids.Add(ProtocolNode.Leaf($"Sequence Number: {t.Seq.ToString(Inv)}", o + 4, 4));
            kids.Add(ProtocolNode.Leaf($"Acknowledgment Number: {t.Ack.ToString(Inv)}", o + 8, 4));
        }
        var shownHeaderLength = t.BogusDataOffset ? t.DeclaredHeaderLength : t.HeaderLength;
        var bogus = t.BogusDataOffset ? " [bogus, must be at least 20]" : string.Empty;
        kids.Add(ProtocolNode.Leaf($"Header Length: {shownHeaderLength.ToString(Inv)} bytes ({(shownHeaderLength / 4).ToString(Inv)}){bogus}, Flags: 0x{((ushort)t.Flags).ToString("x3", Inv)} ({ProtocolNames.TcpFlagsText(t.Flags)})", o + 12, 2));
        kids.Add(ProtocolNode.Leaf($"Window: {t.Window.ToString(Inv)}", o + 14, 2));
        kids.Add(ProtocolNode.Leaf($"Checksum: 0x{BinaryPrimitives.ReadUInt16BigEndian(s[(o + 16)..]).ToString("x4", Inv)}", o + 16, 2));
        kids.Add(ProtocolNode.Leaf($"Urgent Pointer: {BinaryPrimitives.ReadUInt16BigEndian(s[(o + 18)..]).ToString(Inv)}", o + 18, 2));
        if (t.TcpOptionCount > 0)
        {
            var optKids = new List<ProtocolNode>();
            for (var i = 0; i < t.TcpOptionCount; i++)
            {
                var opt = p.GetTcpOption(i);
                optKids.Add(ProtocolNode.Leaf(TcpOptionText(s, opt), opt.Offset, opt.Length));
            }
            var optStart = o + 20;
            var optLen = t.HeaderLength - 20;
            kids.Add(new ProtocolNode($"Options: ({optLen.ToString(Inv)} bytes)", optStart, optLen, optKids));
        }
        var text = $"Transmission Control Protocol, Src Port: {t.SrcPort.ToString(Inv)}, Dst Port: {t.DstPort.ToString(Inv)}, Seq: {ShownSeq(t, relative)}, Len: {t.PayloadLength.ToString(Inv)}";
        return new ProtocolNode(text, o, t.HeaderLength, kids);
    }

    private static string ShownSeq(TransportInfo t, TcpRelativeBases? relative) =>
        (relative is { } b ? b.RelativeSequence(t.Seq) : t.Seq).ToString(Inv);

    private static string TcpOptionText(ReadOnlySpan<byte> s, TcpOptionInfo opt)
    {
        var o = opt.Offset;
        switch (opt.Kind)
        {
            case 0:
                return "TCP Option - End of Option List (EOL)";
            case 1:
                return "TCP Option - No-Operation (NOP)";
            case 2 when opt.Length == 4:
                return $"TCP Option - Maximum segment size: {BinaryPrimitives.ReadUInt16BigEndian(s[(o + 2)..]).ToString(Inv)} bytes";
            case 3 when opt.Length == 3:
                return $"TCP Option - Window scale: {s[o + 2].ToString(Inv)} (multiply by {(1L << Math.Min((int)s[o + 2], 14)).ToString(Inv)})";
            case 4 when opt.Length == 2:
                return "TCP Option - SACK permitted";
            case 5 when opt.Length >= 2:
                return $"TCP Option - SACK {(opt.Length - 2) / 8} blocks";
            case 8 when opt.Length == 10:
                return $"TCP Option - Timestamps: TSval {BinaryPrimitives.ReadUInt32BigEndian(s[(o + 2)..]).ToString(Inv)}, TSecr {BinaryPrimitives.ReadUInt32BigEndian(s[(o + 6)..]).ToString(Inv)}";
            default:
                return $"TCP Option - Kind {opt.Kind.ToString(Inv)}, length {opt.Length.ToString(Inv)}";
        }
    }

    private static ProtocolNode BuildUdp(FrameParser p, ReadOnlySpan<byte> s)
    {
        var t = p.Transport;
        var o = t.Offset;
        var length = BinaryPrimitives.ReadUInt16BigEndian(s[(o + 4)..]);
        return new ProtocolNode($"User Datagram Protocol, Src Port: {t.SrcPort.ToString(Inv)}, Dst Port: {t.DstPort.ToString(Inv)}", o, 8,
        [
            ProtocolNode.Leaf($"Source Port: {t.SrcPort.ToString(Inv)}", o, 2),
            ProtocolNode.Leaf($"Destination Port: {t.DstPort.ToString(Inv)}", o + 2, 2),
            ProtocolNode.Leaf($"Length: {length.ToString(Inv)}", o + 4, 2),
            ProtocolNode.Leaf($"Checksum: 0x{BinaryPrimitives.ReadUInt16BigEndian(s[(o + 6)..]).ToString("x4", Inv)}", o + 6, 2),
        ]);
    }

    private static ProtocolNode BuildIcmp(FrameParser p, ReadOnlySpan<byte> s)
    {
        var t = p.Transport;
        var o = t.Offset;
        var v6 = p.Ip.IsV6;
        var kids = new List<ProtocolNode>
        {
            ProtocolNode.Leaf($"Type: {t.IcmpType.ToString(Inv)} ({(v6 ? ProtocolNames.IcmpV6Type(t.IcmpType) : ProtocolNames.IcmpV4Type(t.IcmpType))})", o, 1),
            ProtocolNode.Leaf(v6 ? $"Code: {t.IcmpCode.ToString(Inv)} ({ProtocolNames.IcmpV6Code(t.IcmpType, t.IcmpCode)})"
                                 : $"Code: {t.IcmpCode.ToString(Inv)}", o + 1, 1),
            ProtocolNode.Leaf($"Checksum: 0x{BinaryPrimitives.ReadUInt16BigEndian(s[(o + 2)..]).ToString("x4", Inv)}", o + 2, 2),
        };
        if (t.HeaderLength >= 8 && ((!v6 && t.IcmpType is 0 or 8) || (v6 && t.IcmpType is 128 or 129)))
        {
            kids.Add(ProtocolNode.Leaf($"Identifier (BE): {t.IcmpId.ToString(Inv)} (0x{t.IcmpId.ToString("x4", Inv)})", o + 4, 2));
            kids.Add(ProtocolNode.Leaf($"Sequence Number (BE): {t.IcmpSeq.ToString(Inv)} (0x{t.IcmpSeq.ToString("x4", Inv)})", o + 6, 2));
        }
        var name = v6 ? "Internet Control Message Protocol v6" : "Internet Control Message Protocol";
        return new ProtocolNode(name, o, t.HeaderLength, kids);
    }

    internal static void AddApplicationNode(FrameParser p, ReadOnlySpan<byte> s, List<ProtocolNode> children)
    {
        var t = p.Transport;
        if (t.PayloadLength <= 0 || (t.Kind != TransportKind.Tcp && t.Kind != TransportKind.Udp))
        {
            return;
        }
        var payload = s.Slice(t.PayloadOffset, t.PayloadLength);
        if (t.SrcPort == 53 || t.DstPort == 53)
        {
            var dns = DnsSummary.Parse(s, t.PayloadOffset, t.PayloadLength, t.Kind == TransportKind.Tcp);
            if (dns.Valid)
            {
                children.Add(BuildDns(dns));
                return;
            }
        }
        if (t.Kind == TransportKind.Tcp)
        {
            var http = HttpSegment.Parse(s, t.PayloadOffset, t.PayloadLength, InfoFormatter.MaxCwmpBodyBytes);
            if (http.IsHttp)
            {
                children.Add(BuildHttp(http));
                return;
            }
            if (TlsRecordSniffer.LooksLikeTls(payload, t.SrcPort, t.DstPort))
            {
                var records = TlsRecordSniffer.Parse(s, t.PayloadOffset, t.PayloadLength);
                if (records.Count > 0)
                {
                    children.Add(BuildTls(records, t.PayloadOffset, t.PayloadLength));
                    return;
                }
            }
        }
        children.Add(ProtocolNode.Leaf($"Data ({t.PayloadLength.ToString(Inv)} bytes)", t.PayloadOffset, t.PayloadLength));
    }

    private static ProtocolNode BuildDns(DnsSummary dns)
    {
        var kids = new List<ProtocolNode>();
        var headerOffset = dns.Offset + (dns.TcpLengthPrefix ? 2 : 0);
        if (dns.TcpLengthPrefix)
        {
            kids.Add(ProtocolNode.Leaf($"Length: {(dns.Length - 2).ToString(Inv)}", dns.Offset, 2));
        }
        kids.Add(ProtocolNode.Leaf($"Transaction ID: 0x{dns.Id.ToString("x4", Inv)}", headerOffset, 2));
        kids.Add(ProtocolNode.Leaf($"Flags: 0x{dns.Flags.ToString("x4", Inv)}", headerOffset + 2, 2));
        kids.Add(ProtocolNode.Leaf($"Questions: {dns.QuestionCount.ToString(Inv)}", headerOffset + 4, 2));
        kids.Add(ProtocolNode.Leaf($"Answer RRs: {dns.AnswerCount.ToString(Inv)}", headerOffset + 6, 2));
        kids.Add(ProtocolNode.Leaf($"Authority RRs: {dns.AuthorityCount.ToString(Inv)}", headerOffset + 8, 2));
        kids.Add(ProtocolNode.Leaf($"Additional RRs: {dns.AdditionalCount.ToString(Inv)}", headerOffset + 10, 2));
        foreach (var q in dns.Questions)
        {
            kids.Add(ProtocolNode.Leaf($"Query: {q.Name}: type {DnsSummary.TypeName(q.Type)}, class {(q.Class == 1 ? "IN" : q.Class.ToString(Inv))}", headerOffset + 12, 0));
        }
        foreach (var a in dns.Answers)
        {
            kids.Add(ProtocolNode.Leaf($"Answer: {a.Name}: type {DnsSummary.TypeName(a.Type)}{(a.Data is null ? string.Empty : " " + a.Data)}", headerOffset + 12, 0));
        }
        return new ProtocolNode($"Domain Name System ({(dns.IsResponse ? "response" : "query")})", dns.Offset, dns.Length, kids);
    }

    private static ProtocolNode BuildTls(List<TlsRecord> records, int offset, int length)
    {
        var kids = new List<ProtocolNode>();
        foreach (var r in records)
        {
            var rk = new List<ProtocolNode>
            {
                ProtocolNode.Leaf($"Content Type: {TlsRecordSniffer.ContentTypeName(r.ContentType)} ({r.ContentType.ToString(Inv)})", r.Offset, 1),
                ProtocolNode.Leaf($"Version: {TlsRecordSniffer.VersionName(r.Version)} (0x{r.Version.ToString("x4", Inv)})", r.Offset + 1, 2),
                ProtocolNode.Leaf($"Length: {r.DeclaredLength.ToString(Inv)}", r.Offset + 3, 2),
            };
            if (r.HandshakeType >= 0)
            {
                // The handshake message follows the 5-byte record header; SNI (if any) lies inside it.
                var hs = ProtocolNode.Leaf($"Handshake Type: {TlsRecordSniffer.HandshakeTypeName(r.HandshakeType)} ({r.HandshakeType.ToString(Inv)})", r.HandshakeOffset, r.HandshakeLength);
                if (r.Sni is not null)
                {
                    hs = hs with { Children = [ProtocolNode.Leaf($"Server Name: {r.Sni}", r.HandshakeOffset, r.HandshakeLength)] };
                }
                rk.Add(hs);
            }
            if (r.AlertDescription >= 0)
            {
                rk.Add(ProtocolNode.Leaf($"Level: {TlsRecordSniffer.AlertLevelName(r.AlertLevel)} ({r.AlertLevel.ToString(Inv)})", r.Offset + 5, 1));
                rk.Add(ProtocolNode.Leaf($"Description: {TlsRecordSniffer.AlertDescriptionName(r.AlertDescription)} ({r.AlertDescription.ToString(Inv)})", r.Offset + 6, 1));
            }
            var suffix = r.Complete ? string.Empty : " [truncated]";
            kids.Add(new ProtocolNode($"{TlsRecordSniffer.VersionName(r.Version)} Record Layer: {TlsRecordSniffer.ContentTypeName(r.ContentType)} Protocol: {RecordDetail(r)}{suffix}", r.Offset, r.Length, rk));
        }
        return new ProtocolNode("Transport Layer Security", offset, length, kids);
    }

    private static string RecordDetail(TlsRecord r) => r.ContentType switch
    {
        22 when r.HandshakeType >= 0 => TlsRecordSniffer.HandshakeTypeName(r.HandshakeType),
        21 when r.AlertDescription >= 0 => TlsRecordSniffer.Info(r),
        _ => TlsRecordSniffer.ContentTypeName(r.ContentType),
    };

    private static ProtocolNode BuildHttp(HttpSegment http)
    {
        var kids = new List<ProtocolNode>
        {
            ProtocolNode.Leaf($"{http.StartLine}\\r\\n", http.StartLineOffset, http.StartLineLength),
        };
        foreach (var h in http.Headers)
        {
            kids.Add(ProtocolNode.Leaf($"{h.Name}: {h.Value}\\r\\n", h.Offset, h.Length));
        }
        var end = http.HeadersComplete ? http.HeadersEnd : LastHeaderEnd(http);
        if (!http.HeadersComplete)
        {
            kids.Add(ProtocolNode.Leaf("[Header section incomplete in this segment]", end, 0));
        }
        return new ProtocolNode("Hypertext Transfer Protocol (segment)", http.Offset, Math.Max(0, end - http.Offset), kids);
    }

    private static int LastHeaderEnd(HttpSegment http)
    {
        if (http.Headers.Count > 0)
        {
            var last = http.Headers[^1];
            return last.Offset + last.Length;
        }
        return http.StartLineOffset + http.StartLineLength;
    }
}
