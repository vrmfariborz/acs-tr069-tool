using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Decode;

internal enum LinkHeaderKind
{
    None,
    Ethernet,
    Vlan,
    Null,
    LinuxSll,
    LinuxSll2,
}

internal struct LinkHeader
{
    public LinkHeaderKind Kind;
    public int Offset;
    public int Length;
    public ushort Protocol; // ethertype for Ethernet/SLL; address family for Null/Loop
    public ushort VlanId;
}

internal struct IpInfo
{
    public bool Present;
    public bool IsV6;
    public int Offset;
    public int HeaderLength; // including IPv6 extension headers
    public int End;          // end of the IP packet within the captured bytes
    public IPAddress? Src;
    public IPAddress? Dst;
    public byte Protocol;    // upper-layer protocol (after extension headers)
    public byte HopLimit;
    public bool Fragmented;
    public bool FirstFragment;
    public int FragmentOffset;
    public uint Identification;
    public bool MoreFragments;
    public byte Dscp;
    public byte Ecn;
    public ushort TotalLength;
}

internal struct ExtensionHeaderInfo
{
    public int Offset;
    public int Length;
    public byte Type;
    public byte NextHeader;
}

internal struct TcpOptionInfo
{
    public int Offset;
    public int Length;
    public byte Kind;
}

internal struct TransportInfo
{
    public TransportKind Kind;
    public int Offset;
    public int HeaderLength;
    public int PayloadOffset;
    public int PayloadLength;
    public ushort SrcPort;
    public ushort DstPort;
    public TcpFlags Flags;
    public uint Seq;
    public uint Ack;
    public ushort Window;
    public int TcpOptionCount;
    /// <summary>TCP data offset field &lt; 5: <see cref="HeaderLength"/> is the fixed 20-byte header shown, <see cref="DeclaredHeaderLength"/> the bogus value.</summary>
    public bool BogusDataOffset;
    /// <summary>Fewer than 20 TCP header bytes captured: only fields fully present are filled.</summary>
    public bool TruncatedHeader;
    public int DeclaredHeaderLength;
    public byte IcmpType;
    public byte IcmpCode;
    public ushort IcmpId;
    public ushort IcmpSeq;
}

/// <summary>
/// Bounded, exception-free parser for the layers PT1.3 decodes. Link-layer headers (Ethernet, 802.1Q, Null/Loop, Linux
/// SLL/SLL2, Raw), IP (IPv4/IPv6 incl. extension headers) and TCP/UDP/ICMP headers are all parsed here by bounded, managed code.
/// </summary>
internal sealed class FrameParser
{
    public const int MaxVlanTags = 2;
    public const int MaxIPv6ExtensionHeaders = 8;

    private readonly byte[] _bytes;
    private readonly int _length;
    private readonly List<LinkHeader> _links = [];
    // 40 one-byte options (NOPs) fit in the 40-byte TCP option area (PT1.3 review m2).
    private readonly TcpOptionInfo[] _tcpOptions = new TcpOptionInfo[40];

    public FrameParser(ReadOnlySpan<byte> frame, LinkKind link)
    {
        Link = link;
        _bytes = frame.ToArray(); // one exact-size copy per decode (PT1.3; pooled buffers can come later)
        _length = frame.Length;
        Parse();
    }

    public LinkKind Link { get; }

    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, _length);

    public int Length => _length;

    public IReadOnlyList<LinkHeader> Links => _links;

    public int NetworkOffset { get; private set; }

    public IpInfo Ip;

    public TransportInfo Transport;

    public FrameHints Hints { get; private set; }

    public TcpOptionInfo GetTcpOption(int index) => _tcpOptions[index];

    private readonly ExtensionHeaderInfo[] _extensions = new ExtensionHeaderInfo[MaxIPv6ExtensionHeaders];

    public int ExtensionCount { get; private set; }

    public ExtensionHeaderInfo GetExtension(int index) => _extensions[index];

    private void AddExtension(int offset, int length, byte type, byte next)
    {
        if (ExtensionCount < _extensions.Length)
        {
            _extensions[ExtensionCount++] = new ExtensionHeaderInfo { Offset = offset, Length = length, Type = type, NextHeader = next };
        }
    }

    private ReadOnlySpan<byte> Span => Bytes;

    private void Malformed() => Hints |= FrameHints.Malformed;

    private void Parse()
    {
        var s = Span;
        if (s.Length == 0)
        {
            Malformed();
            return;
        }
        var offset = ParseLink(s);
        if (offset < 0)
        {
            return;
        }
        NetworkOffset = offset;
        ParseNetwork(s, offset);
    }

    /// <summary>Returns the offset of the network layer, or -1 if the link header is truncated / unknown.</summary>
    private int ParseLink(ReadOnlySpan<byte> s)
    {
        switch (Link)
        {
            case LinkKind.Ethernet:
                return ParseEthernet(s);
            case LinkKind.Null:
            case LinkKind.Loop:
                return ParseNull(s);
            case LinkKind.Raw:
                return 0;
            case LinkKind.LinuxSll:
                if (s.Length < 16)
                {
                    _links.Add(new LinkHeader { Kind = LinkHeaderKind.LinuxSll, Offset = 0, Length = s.Length });
                    Malformed();
                    return -1;
                }
                _links.Add(new LinkHeader { Kind = LinkHeaderKind.LinuxSll, Offset = 0, Length = 16, Protocol = BinaryPrimitives.ReadUInt16BigEndian(s[14..]) });
                return 16;
            case LinkKind.LinuxSll2:
                if (s.Length < 20)
                {
                    _links.Add(new LinkHeader { Kind = LinkHeaderKind.LinuxSll2, Offset = 0, Length = s.Length });
                    Malformed();
                    return -1;
                }
                _links.Add(new LinkHeader { Kind = LinkHeaderKind.LinuxSll2, Offset = 0, Length = 20, Protocol = BinaryPrimitives.ReadUInt16BigEndian(s) });
                return 20;
            default:
                return -1;
        }
    }

    private int ParseEthernet(ReadOnlySpan<byte> s)
    {
        if (s.Length < 14)
        {
            _links.Add(new LinkHeader { Kind = LinkHeaderKind.Ethernet, Offset = 0, Length = s.Length });
            Malformed();
            return -1;
        }
        var type = BinaryPrimitives.ReadUInt16BigEndian(s[12..]);
        _links.Add(new LinkHeader { Kind = LinkHeaderKind.Ethernet, Offset = 0, Length = 14, Protocol = type });
        var offset = 14;
        var tags = 0;
        while (IsVlan(type) && tags < MaxVlanTags)
        {
            if (s.Length < offset + 4)
            {
                Malformed();
                return -1;
            }
            var tci = BinaryPrimitives.ReadUInt16BigEndian(s[offset..]);
            type = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 2)..]);
            _links.Add(new LinkHeader { Kind = LinkHeaderKind.Vlan, Offset = offset, Length = 4, Protocol = type, VlanId = (ushort)(tci & 0x0FFF) });
            offset += 4;
            tags++;
        }
        return offset;
    }

    private static bool IsVlan(ushort type) => type is 0x8100 or 0x88A8 or 0x9100;

    private int ParseNull(ReadOnlySpan<byte> s)
    {
        if (s.Length < 4)
        {
            _links.Add(new LinkHeader { Kind = LinkHeaderKind.Null, Offset = 0, Length = s.Length });
            Malformed();
            return -1;
        }
        // DLT_NULL: host byte order of the capturing host; DLT_LOOP: network byte order. Take whichever reads as an IP family.
        var le = BinaryPrimitives.ReadUInt32LittleEndian(s);
        var be = BinaryPrimitives.ReadUInt32BigEndian(s);
        uint family;
        if (Link == LinkKind.Loop)
        {
            family = be;
        }
        else if (IsIpFamily(le))
        {
            family = le;
        }
        else if (IsIpFamily(be))
        {
            family = be;
        }
        else
        {
            family = le;
        }
        _links.Add(new LinkHeader { Kind = LinkHeaderKind.Null, Offset = 0, Length = 4, Protocol = (ushort)Math.Min(family, ushort.MaxValue) });
        return 4;
    }

    private static bool IsIpFamily(uint family) => family is 2 or 24 or 28 or 30;

    /// <summary>Ethertype / family → IP version (4, 6) or 0.</summary>
    private int NetworkVersion(ReadOnlySpan<byte> s, int offset)
    {
        if (_links.Count == 0)
        {
            // Raw IP: version nibble.
            return offset < s.Length ? s[offset] >> 4 : 0;
        }
        var last = _links[^1];
        if (last.Kind == LinkHeaderKind.Null)
        {
            return last.Protocol switch
            {
                2 => 4,
                24 or 28 or 30 => 6,
                _ => 0,
            };
        }
        return last.Protocol switch
        {
            0x0800 => 4,
            0x86DD => 6,
            _ => 0,
        };
    }

    private void ParseNetwork(ReadOnlySpan<byte> s, int offset)
    {
        var version = NetworkVersion(s, offset);
        if (offset >= s.Length)
        {
            if (version is 4 or 6)
            {
                Malformed();
            }
            return;
        }
        var nibble = s[offset] >> 4;
        if (version == 0 && Link == LinkKind.Raw && nibble is 4 or 6)
        {
            version = nibble;
        }
        if (version == 4)
        {
            ParseIPv4(s, offset);
        }
        else if (version == 6)
        {
            ParseIPv6(s, offset);
        }
        else if (Link == LinkKind.Raw)
        {
            // DLT_RAW carries IP only. Flagging a Raw frame whose version nibble is neither 4 nor 6 as Malformed is our own
            // choice (PT1.3 re-review r1-n10): tshark 4.4.19 shows such frames as "Raw packet data" without a malformed
            // marker; only a 1-byte Raw frame is "[Malformed Packet]" there, because it is truncated.
            // LinkKind.Other (unsupported link types) is left unflagged: the encapsulation is unknown, so the bytes cannot
            // be judged malformed.
            Malformed();
        }
    }

    private void ParseIPv4(ReadOnlySpan<byte> s, int offset)
    {
        if (s.Length - offset < 20)
        {
            Malformed();
            Ip = new IpInfo { Present = false, Offset = offset };
            return;
        }
        var vi = s[offset];
        var ihl = (vi & 0x0F) * 4;
        if (vi >> 4 != 4 || ihl < 20 || offset + ihl > s.Length)
        {
            Malformed();
            return;
        }
        var total = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 2)..]);
        var flagsFrag = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 6)..]);
        var fragOffset = flagsFrag & 0x1FFF;
        var mf = (flagsFrag & 0x2000) != 0;
        var end = s.Length;
        if (total < ihl)
        {
            Malformed();
        }
        else
        {
            if (offset + total < s.Length)
            {
                end = offset + total; // Ethernet padding
            }
            else if (offset + total > s.Length)
            {
                Hints |= FrameHints.Truncated;
            }
        }
        Ip = new IpInfo
        {
            Present = true,
            IsV6 = false,
            Offset = offset,
            HeaderLength = ihl,
            End = end,
            Src = new IPAddress(s.Slice(offset + 12, 4)),
            Dst = new IPAddress(s.Slice(offset + 16, 4)),
            Protocol = s[offset + 9],
            HopLimit = s[offset + 8],
            FragmentOffset = fragOffset,
            MoreFragments = mf,
            Fragmented = mf || fragOffset != 0,
            FirstFragment = fragOffset == 0,
            Identification = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 4)..]),
            Dscp = (byte)(s[offset + 1] >> 2),
            Ecn = (byte)(s[offset + 1] & 3),
            TotalLength = total,
        };
        if (Ip.Fragmented)
        {
            Hints |= FrameHints.Fragmented;
        }
        if (fragOffset != 0 || Hints.HasFlag(FrameHints.Malformed))
        {
            return;
        }
        ParseTransport(s, offset + ihl, end, Ip.Protocol);
    }

    private void ParseIPv6(ReadOnlySpan<byte> s, int offset)
    {
        if (s.Length - offset < 40)
        {
            Malformed();
            return;
        }
        if (s[offset] >> 4 != 6)
        {
            Malformed();
            return;
        }
        var payloadLength = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 4)..]);
        var end = s.Length;
        if (offset + 40 + payloadLength < s.Length)
        {
            end = offset + 40 + payloadLength;
        }
        else if (offset + 40 + payloadLength > s.Length)
        {
            Hints |= FrameHints.Truncated;
        }
        var next = s[offset + 6];
        var pos = offset + 40;
        var fragmented = false;
        var firstFragment = true;
        var fragOffset = 0;
        uint id = 0;
        var count = 0;
        var stop = false;
        while (!stop && count < MaxIPv6ExtensionHeaders)
        {
            switch (next)
            {
                case 0:   // Hop-by-hop
                case 43:  // Routing
                case 60:  // Destination options
                    if (pos + 2 > end)
                    {
                        Malformed();
                        stop = true;
                        break;
                    }
                    var len = (s[pos + 1] + 1) * 8;
                    if (pos + len > end)
                    {
                        Malformed();
                        stop = true;
                        break;
                    }
                    AddExtension(pos, len, next, s[pos]);
                    next = s[pos];
                    pos += len;
                    count++;
                    break;
                case 44: // Fragment
                    if (pos + 8 > end)
                    {
                        Malformed();
                        stop = true;
                        break;
                    }
                    var fo = BinaryPrimitives.ReadUInt16BigEndian(s[(pos + 2)..]);
                    fragOffset = fo >> 3;
                    var more = (fo & 1) != 0;
                    id = BinaryPrimitives.ReadUInt32BigEndian(s[(pos + 4)..]);
                    fragmented = true;
                    firstFragment = fragOffset == 0;
                    MoreFragmentsV6 = more;
                    AddExtension(pos, 8, 44, s[pos]);
                    next = s[pos];
                    pos += 8;
                    count++;
                    break;
                case 51: // AH
                    if (pos + 2 > end)
                    {
                        Malformed();
                        stop = true;
                        break;
                    }
                    var ahLen = (s[pos + 1] + 2) * 4;
                    if (pos + ahLen > end)
                    {
                        Malformed();
                        stop = true;
                        break;
                    }
                    AddExtension(pos, ahLen, 51, s[pos]);
                    next = s[pos];
                    pos += ahLen;
                    count++;
                    break;
                default:
                    stop = true;
                    break;
            }
        }
        Ip = new IpInfo
        {
            Present = true,
            IsV6 = true,
            Offset = offset,
            HeaderLength = pos - offset,
            End = end,
            Src = new IPAddress(s.Slice(offset + 8, 16)),
            Dst = new IPAddress(s.Slice(offset + 24, 16)),
            Protocol = next,
            HopLimit = s[offset + 7],
            Fragmented = fragmented,
            FirstFragment = firstFragment,
            FragmentOffset = fragOffset,
            Identification = id,
            MoreFragments = MoreFragmentsV6,
            TotalLength = (ushort)Math.Min(payloadLength + 40, ushort.MaxValue),
        };
        if (fragmented)
        {
            Hints |= FrameHints.Fragmented;
        }
        if (!firstFragment || Hints.HasFlag(FrameHints.Malformed) || next is 50 or 59)
        {
            return;
        }
        ParseTransport(s, pos, end, next);
    }

    private bool MoreFragmentsV6;

    /// <summary>End offset of the IP packet as declared by the IP header (may be beyond the captured bytes when snap-truncated).</summary>
    private int DeclaredIpPayloadEnd()
    {
        if (!Ip.Present)
        {
            return Span.Length;
        }
        var declared = Ip.Offset + Ip.TotalLength;
        if (Ip.IsV6 && Ip.TotalLength == 40)
        {
            return Math.Max(declared, Span.Length); // payload length 0 (jumbogram / unset): no declared end
        }
        return declared;
    }

    private void ParseTransport(ReadOnlySpan<byte> s, int offset, int end, byte protocol)
    {
        var avail = end - offset;
        switch (protocol)
        {
            case 6:
                ParseTcp(s, offset, end);
                break;
            case 17:
                if (avail < 8)
                {
                    Malformed();
                    return;
                }
                var udpLen = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 4)..]);
                var udpEnd = end;
                if (udpLen >= 8 && offset + udpLen <= end)
                {
                    udpEnd = offset + udpLen;
                }
                else if (udpLen < 8)
                {
                    Malformed();
                }
                else if (udpLen > DeclaredIpPayloadEnd() - offset)
                {
                    // UDP length larger than the IP payload: "[BAD UDP LENGTH …]" in tshark (PT1.3 review n8).
                    Malformed();
                }
                else
                {
                    Hints |= FrameHints.Truncated; // the capture is snap-truncated before the declared IP end
                }
                Transport = new TransportInfo
                {
                    Kind = TransportKind.Udp,
                    Offset = offset,
                    HeaderLength = 8,
                    PayloadOffset = offset + 8,
                    PayloadLength = udpEnd - (offset + 8),
                    SrcPort = BinaryPrimitives.ReadUInt16BigEndian(s[offset..]),
                    DstPort = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 2)..]),
                };
                break;
            case 1:
            case 58:
                if (avail < 4)
                {
                    Malformed();
                    return;
                }
                Transport = new TransportInfo
                {
                    Kind = TransportKind.Icmp,
                    Offset = offset,
                    HeaderLength = Math.Min(8, avail),
                    PayloadOffset = offset + Math.Min(8, avail),
                    PayloadLength = Math.Max(0, avail - 8),
                    IcmpType = s[offset],
                    IcmpCode = s[offset + 1],
                    IcmpId = avail >= 8 ? BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 4)..]) : (ushort)0,
                    IcmpSeq = avail >= 8 ? BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 6)..]) : (ushort)0,
                };
                break;
        }
    }

    private void ParseTcp(ReadOnlySpan<byte> s, int offset, int end)
    {
        var avail = end - offset;
        if (avail < 20)
        {
            Malformed();
            if (avail >= 4)
            {
                // Truncated TCP header (4-19 bytes): keep the ports and a TCP node over the bytes present, plus Malformed
                // (PT1.3 re-review r1-n11, as tshark). Fields beyond the captured bytes stay 0 and are not shown.
                Transport = new TransportInfo
                {
                    Kind = TransportKind.Tcp,
                    Offset = offset,
                    HeaderLength = avail,
                    PayloadOffset = offset + avail,
                    PayloadLength = 0,
                    TruncatedHeader = true,
                    SrcPort = BinaryPrimitives.ReadUInt16BigEndian(s[offset..]),
                    DstPort = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 2)..]),
                    Seq = avail >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(s[(offset + 4)..]) : 0,
                    Ack = avail >= 12 ? BinaryPrimitives.ReadUInt32BigEndian(s[(offset + 8)..]) : 0,
                    Flags = avail >= 14 ? (TcpFlags)(((s[offset + 12] & 0x01) << 8) | s[offset + 13]) : TcpFlags.None,
                    Window = avail >= 16 ? BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 14)..]) : (ushort)0,
                };
            }
            return;
        }
        var doff = (s[offset + 12] >> 4) * 4;
        var bogusDataOffset = doff < 20;
        var declaredHeaderLen = doff;
        if (bogusDataOffset)
        {
            // Bogus header length (data offset < 5): keep the ports and the TCP node over the fixed 20-byte header,
            // mark Malformed, and do not dissect options or payload (PT1.3 review m4, matches tshark).
            Malformed();
            doff = 20;
        }
        var headerLen = doff;
        if (offset + doff > end)
        {
            Malformed();
            headerLen = avail;
        }
        var flags = (ushort)(((s[offset + 12] & 0x01) << 8) | s[offset + 13]);
        Transport = new TransportInfo
        {
            Kind = TransportKind.Tcp,
            Offset = offset,
            HeaderLength = headerLen,
            PayloadOffset = offset + headerLen,
            PayloadLength = end - (offset + headerLen),
            SrcPort = BinaryPrimitives.ReadUInt16BigEndian(s[offset..]),
            DstPort = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 2)..]),
            Seq = BinaryPrimitives.ReadUInt32BigEndian(s[(offset + 4)..]),
            Ack = BinaryPrimitives.ReadUInt32BigEndian(s[(offset + 8)..]),
            Flags = (TcpFlags)flags,
            Window = BinaryPrimitives.ReadUInt16BigEndian(s[(offset + 14)..]),
        };
        if (Transport.Flags.HasFlag(TcpFlags.Rst))
        {
            Hints |= FrameHints.Rst;
        }
        if (Transport.Window == 0)
        {
            Hints |= FrameHints.ZeroWindow;
        }
        if (bogusDataOffset)
        {
            Transport.BogusDataOffset = true;
            Transport.DeclaredHeaderLength = declaredHeaderLen;
            Transport.PayloadLength = 0;
            Transport.PayloadOffset = offset + 20;
            return;
        }
        ParseTcpOptions(s, offset + 20, offset + headerLen);
    }

    private void ParseTcpOptions(ReadOnlySpan<byte> s, int start, int end)
    {
        var pos = start;
        var count = 0;
        while (pos < end && count < _tcpOptions.Length)
        {
            var kind = s[pos];
            if (kind == 0)
            {
                _tcpOptions[count++] = new TcpOptionInfo { Offset = pos, Length = end - pos, Kind = 0 };
                break;
            }
            if (kind == 1)
            {
                _tcpOptions[count++] = new TcpOptionInfo { Offset = pos, Length = 1, Kind = 1 };
                pos++;
                continue;
            }
            if (pos + 1 >= end)
            {
                _tcpOptions[count++] = new TcpOptionInfo { Offset = pos, Length = end - pos, Kind = kind };
                Malformed();
                break;
            }
            var len = s[pos + 1];
            if (len < 2 || pos + len > end)
            {
                _tcpOptions[count++] = new TcpOptionInfo { Offset = pos, Length = end - pos, Kind = kind };
                Malformed();
                break;
            }
            _tcpOptions[count++] = new TcpOptionInfo { Offset = pos, Length = len, Kind = kind };
            pos += len;
        }
        Transport.TcpOptionCount = count;
    }

    public FrameSummary ToSummary()
    {
        var family = !Ip.Present ? AddressFamily.Unknown : Ip.IsV6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        return new FrameSummary(
            Link,
            family,
            Ip.Src,
            Ip.Dst,
            Transport.SrcPort,
            Transport.DstPort,
            Transport.Kind,
            Transport.Flags,
            Transport.Seq,
            Transport.Ack,
            Transport.Window,
            Transport.PayloadLength,
            -1,
            StreamDirection.Unknown,
            Hints);
    }
}
