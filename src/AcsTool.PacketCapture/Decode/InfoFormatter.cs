using System.Globalization;
using AcsTool.Core.Model;
using AcsTool.Core.Parsing;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Decode;

/// <summary>
/// Wireshark-like Info column for one frame (design §6.1: built lazily at row creation). TCP segments that carry an HTTP
/// start line show the start line without the version (<c>POST /acs</c>, <c>HTTP/1.1 200 OK</c> stays as is for responses);
/// when the segment also holds the complete HTTP body and it is a CWMP message of at most <see cref="MaxCwmpBodyBytes"/>,
/// the CWMP name is appended, e.g. <c>POST /acs, Inform (1 BOOT)</c>. Never throws.
/// </summary>
public static class InfoFormatter
{
    /// <summary>"Small" CWMP body: at most 64 KiB of decoded body is parsed for the Info column.</summary>
    public const int MaxCwmpBodyBytes = 64 * 1024;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly CwmpParser Parser = new();

    public static string Format(ReadOnlySpan<byte> frame, LinkKind link, TcpRelativeBases? relative = null)
    {
        var p = new FrameParser(frame, link);
        var info = FormatCore(p, relative);
        if (p.Hints.HasFlag(FrameHints.Malformed))
        {
            info = info.Length == 0 ? "[Malformed Packet]" : info + " [Malformed Packet]";
        }
        return info;
    }

    public static string Format(in RawFrame frame, LinkKind link, TcpRelativeBases? relative = null) =>
        Format(frame.Data.Span, link, relative);

    public static string Format(CaptureFileFrame frame, LinkKind link, TcpRelativeBases? relative = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Format(frame.Data, link, relative);
    }

    private static string FormatCore(FrameParser p, TcpRelativeBases? relative)
    {
        var s = p.Bytes;
        var t = p.Transport;
        if (t.Kind == TransportKind.Tcp)
        {
            if (t.PayloadLength > 0)
            {
                var http = HttpSegment.Parse(s, t.PayloadOffset, t.PayloadLength, MaxCwmpBodyBytes);
                if (http.IsHttp)
                {
                    return HttpInfo(http);
                }
                if (TlsRecordSniffer.LooksLikeTls(s.Slice(t.PayloadOffset, t.PayloadLength), t.SrcPort, t.DstPort))
                {
                    var records = TlsRecordSniffer.Parse(s, t.PayloadOffset, t.PayloadLength);
                    if (records.Count > 0)
                    {
                        return string.Join(", ", records.Select(TlsRecordSniffer.Info));
                    }
                }
            }
            if (t.SrcPort == 53 || t.DstPort == 53)
            {
                var dns = DnsSummary.Parse(s, t.PayloadOffset, t.PayloadLength, tcp: true);
                if (dns.Valid)
                {
                    return dns.Info();
                }
            }
            return TcpInfo(p, s, relative);
        }
        if (t.Kind == TransportKind.Udp)
        {
            if (t.SrcPort == 53 || t.DstPort == 53)
            {
                var dns = DnsSummary.Parse(s, t.PayloadOffset, t.PayloadLength, tcp: false);
                if (dns.Valid)
                {
                    return dns.Info();
                }
            }
            return $"{t.SrcPort.ToString(Inv)} → {t.DstPort.ToString(Inv)} Len={t.PayloadLength.ToString(Inv)}";
        }
        if (t.Kind == TransportKind.Icmp)
        {
            return IcmpInfo(p);
        }
        if (p.Ip.Present && p.Ip.Fragmented && !p.Ip.FirstFragment)
        {
            var proto = ProtocolNames.IpProtocol(p.Ip.Protocol);
            return p.Ip.IsV6
                ? $"IPv6 fragment (off={(p.Ip.FragmentOffset * 8).ToString(Inv)} more={(p.Ip.MoreFragments ? "y" : "n")} ident=0x{p.Ip.Identification.ToString("x8", Inv)} nxt={p.Ip.Protocol.ToString(Inv)})"
                : $"Fragmented IP protocol (proto={proto}, off={(p.Ip.FragmentOffset * 8).ToString(Inv)}, ID={p.Ip.Identification.ToString("x4", Inv)})";
        }
        if (p.Ip.Present)
        {
            return $"{(p.Ip.IsV6 ? "IPv6" : "IPv4")} protocol {ProtocolNames.IpProtocol(p.Ip.Protocol)}";
        }
        if (p.Links.Count > 0)
        {
            var l = p.Links[^1];
            if (l.Kind == LinkHeaderKind.Ethernet || l.Kind == LinkHeaderKind.Vlan)
            {
                return l.Protocol == 0x0806 ? "ARP" : $"Ethertype {ProtocolNames.EtherType(l.Protocol)}";
            }
        }
        return p.Length == 0 ? string.Empty : "Unknown";
    }

    private static string TcpInfo(FrameParser p, ReadOnlySpan<byte> s, TcpRelativeBases? relative)
    {
        var t = p.Transport;
        if (t.TruncatedHeader)
        {
            // Truncated TCP header (PT1.3 re-review r1-n11): ports only, plus flags/seq/window once those bytes are present
            // (tshark shows them from 16 bytes). The "[Malformed Packet]" marker is appended by the caller.
            var ports = $"{t.SrcPort.ToString(Inv)} → {t.DstPort.ToString(Inv)}";
            return t.HeaderLength >= 16
                ? $"{ports} [{ProtocolNames.TcpFlagsText(t.Flags)}] Seq={t.Seq.ToString(Inv)} Win={t.Window.ToString(Inv)}"
                : ports;
        }
        var seq = relative is { } b ? b.RelativeSequence(t.Seq) : t.Seq;
        var sb = new System.Text.StringBuilder();
        sb.Append(t.SrcPort.ToString(Inv)).Append(" → ").Append(t.DstPort.ToString(Inv))
          .Append(" [").Append(ProtocolNames.TcpFlagsText(t.Flags)).Append("] Seq=").Append(seq.ToString(Inv));
        if (t.Flags.HasFlag(TcpFlags.Ack))
        {
            var ack = relative is { } b2 ? b2.RelativeAcknowledgment(t.Ack) : t.Ack;
            sb.Append(" Ack=").Append(ack.ToString(Inv));
        }
        sb.Append(" Win=").Append(t.Window.ToString(Inv));
        if (t.Flags.HasFlag(TcpFlags.Urg))
        {
            sb.Append(" Urg=").Append(System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(s[(t.Offset + 18)..]).ToString(Inv));
        }
        sb.Append(" Len=").Append(t.PayloadLength.ToString(Inv));
        AppendTcpOptions(p, s, sb);
        return sb.ToString();
    }

    /// <summary>Wireshark appends MSS, WS, SACK_PERM and TSval/TSecr to the TCP Info column.</summary>
    private static void AppendTcpOptions(FrameParser p, ReadOnlySpan<byte> s, System.Text.StringBuilder sb)
    {
        for (var i = 0; i < p.Transport.TcpOptionCount; i++)
        {
            var o = p.GetTcpOption(i);
            switch (o.Kind)
            {
                case 2 when o.Length == 4:
                    sb.Append(" MSS=").Append(System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(s[(o.Offset + 2)..]).ToString(Inv));
                    break;
                case 3 when o.Length == 3:
                    sb.Append(" WS=").Append((1L << Math.Min((int)s[o.Offset + 2], 14)).ToString(Inv));
                    break;
                case 4 when o.Length == 2:
                    sb.Append(" SACK_PERM");
                    break;
                case 8 when o.Length == 10:
                    sb.Append(" TSval=").Append(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(s[(o.Offset + 2)..]).ToString(Inv))
                      .Append(" TSecr=").Append(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(s[(o.Offset + 6)..]).ToString(Inv));
                    break;
            }
        }
    }

    private static string IcmpInfo(FrameParser p)
    {
        var t = p.Transport;
        if (p.Ip.IsV6)
        {
            var name = ProtocolNames.IcmpV6Type(t.IcmpType);
            return t.IcmpType switch
            {
                128 or 129 => $"{name} id=0x{t.IcmpId.ToString("x4", Inv)}, seq={t.IcmpSeq.ToString(Inv)}, hop limit={p.Ip.HopLimit.ToString(Inv)}",
                1 or 2 or 3 or 4 => $"{name} ({ProtocolNames.IcmpV6Code(t.IcmpType, t.IcmpCode)})",
                _ => name,
            };
        }
        var v4 = ProtocolNames.IcmpV4Type(t.IcmpType);
        return t.IcmpType switch
        {
            0 or 8 => $"{v4}  id=0x{t.IcmpId.ToString("x4", Inv)}, seq={t.IcmpSeq.ToString(Inv)}/{BinaryPrimitivesReverse(t.IcmpSeq).ToString(Inv)}, ttl={p.Ip.HopLimit.ToString(Inv)}",
            3 or 5 or 11 or 12 => $"{v4} ({ProtocolNames.IcmpV4Code(t.IcmpType, t.IcmpCode)})",
            _ => v4,
        };
    }

    private static ushort BinaryPrimitivesReverse(ushort v) => (ushort)((v >> 8) | (v << 8));

    private static string HttpInfo(HttpSegment http)
    {
        string line;
        if (http.IsRequest)
        {
            line = $"{http.Method} {http.Target}";
        }
        else
        {
            line = http.StartLine;
        }
        var cwmp = CwmpLabel(http);
        return cwmp is null ? line : $"{line}, {cwmp}";
    }

    private static string? CwmpLabel(HttpSegment http)
    {
        if (!http.HeadersComplete || !http.BodyComplete || http.Body is not { Length: > 0 } body || body.Length > MaxCwmpBodyBytes)
        {
            return null;
        }
        var i = 0;
        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
        {
            i = 3;
        }
        while (i < body.Length && body[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }
        if (i >= body.Length || body[i] != (byte)'<')
        {
            return null;
        }
        try
        {
            var result = Parser.Parse(body, http.Header("Content-Type"));
            return result.Envelope?.Message switch
            {
                InformMessage inform => inform.Events.Count == 0
                    ? "Inform"
                    : $"Inform ({string.Join(", ", inform.Events.Select(e => HttpSegment.SanitizeText(e.EventCode)))})",
                null => null,
                _ => result.Kind is CwmpMessageKind.NotXml or CwmpMessageKind.NotSoap or CwmpMessageKind.Unknown or CwmpMessageKind.Empty
                    ? null
                    : result.Kind.ShortName(),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
