using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using AcsTool.PacketCapture.Backend;
using PacketDotNet;

namespace AcsTool.Testing;

/// <summary>
/// Builds synthetic frames for decoder tests (design §5.1: PacketDotNet is used only inside <c>FrameDecoder</c> and here).
/// Link-layer headers for Null/Loop (4-byte family), Linux SLL (16) and Linux SLL2 (20) are written by hand, because
/// PacketDotNet 1.4.8 cannot build DLT_LOOP. Addresses default to RFC 5737 / RFC 3849 documentation ranges.
/// </summary>
public sealed class PacketBuilder
{
    public LinkKind Link { get; set; } = LinkKind.Ethernet;

    /// <summary>Write the 4-byte Null/Loop family in big-endian order (always true for DLT_LOOP).</summary>
    public bool NullFamilyBigEndian { get; set; }

    public PhysicalAddress EthernetSource { get; set; } = PhysicalAddress.Parse("02-00-00-00-00-01");

    public PhysicalAddress EthernetDestination { get; set; } = PhysicalAddress.Parse("02-00-00-00-00-02");

    /// <summary>802.1Q VLAN ids, outermost first (0, 1 or 2 tags).</summary>
    public List<ushort> Vlans { get; } = [];

    public IPAddress Source { get; set; } = IPAddress.Parse("192.0.2.1");

    public IPAddress Destination { get; set; } = IPAddress.Parse("192.0.2.2");

    public byte HopLimit { get; set; } = 64;

    /// <summary>IPv4 fragment offset in 8-byte units.</summary>
    public int FragmentOffset { get; set; }

    public bool MoreFragments { get; set; }

    /// <summary>IPv6 extension header bytes inserted between the IPv6 header and the upper layer (already chained by Next Header).</summary>
    public byte[] IPv6ExtensionHeaders { get; set; } = [];

    /// <summary>Overrides the IPv6 Next Header of the base header (e.g. to point at <see cref="IPv6ExtensionHeaders"/>).</summary>
    public byte? IPv6NextHeader { get; set; }

    public Transport Transport { get; set; } = Transport.Tcp;

    public ushort SourcePort { get; set; } = 40000;

    public ushort DestinationPort { get; set; } = 7547;

    public uint Seq { get; set; } = 1;

    public uint Ack { get; set; } = 1;

    /// <summary>TCP flags as in the header: FIN 0x01, SYN 0x02, RST 0x04, PSH 0x08, ACK 0x10, URG 0x20, ECE 0x40, CWR 0x80, NS 0x100.</summary>
    public ushort TcpFlags { get; set; } = 0x10;

    public ushort Window { get; set; } = 8192;

    /// <summary>Raw TCP options (already padded to a multiple of 4 if wanted).</summary>
    public byte[] TcpOptions { get; set; } = [];

    public byte IcmpType { get; set; } = 8;

    public byte IcmpCode { get; set; }

    public ushort IcmpId { get; set; } = 1;

    public ushort IcmpSequence { get; set; } = 1;

    public byte[] Payload { get; set; } = [];

    /// <summary>Overrides the IPv4 IHL / version nibble byte.</summary>
    public byte? IPv4VersionIhl { get; set; }

    /// <summary>Overrides the IPv4 total length field.</summary>
    public ushort? IPv4TotalLength { get; set; }

    public bool IsIPv6 => Source.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;

    public PacketBuilder WithTcp(string flags = "A")
    {
        Transport = Transport.Tcp;
        ushort f = 0;
        foreach (var part in flags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            f |= part.ToUpperInvariant() switch
            {
                "FIN" => 0x01,
                "SYN" => 0x02,
                "RST" => 0x04,
                "PSH" => 0x08,
                "ACK" => 0x10,
                "URG" => 0x20,
                "ECE" => 0x40,
                "CWR" => 0x80,
                "NS" => 0x100,
                _ => throw new ArgumentException($"Unknown TCP flag '{part}'.", nameof(flags)),
            };
        }
        TcpFlags = f;
        return this;
    }

    public PacketBuilder WithPayload(string ascii)
    {
        Payload = Encoding.Latin1.GetBytes(ascii);
        return this;
    }

    public PacketBuilder WithPayload(byte[] payload)
    {
        Payload = payload;
        return this;
    }

    public PacketBuilder IPv6Addresses(string src = "2001:db8::1", string dst = "2001:db8::2")
    {
        Source = IPAddress.Parse(src);
        Destination = IPAddress.Parse(dst);
        return this;
    }

    public byte[] Build()
    {
        var upper = BuildTransport();
        var network = IsIPv6 ? BuildIPv6(upper) : BuildIPv4(upper);
        var link = BuildLinkHeader(IsIPv6);
        var frame = new byte[link.Length + network.Length];
        link.CopyTo(frame, 0);
        network.CopyTo(frame, link.Length);
        return frame;
    }

    private byte[] BuildTransport()
    {
        switch (Transport)
        {
            case Transport.Tcp:
                {
                    var tcp = new TcpPacket(SourcePort, DestinationPort)
                    {
                        SequenceNumber = Seq,
                        AcknowledgmentNumber = Ack,
                        Flags = TcpFlags,
                        WindowSize = Window,
                        PayloadData = Payload,
                    };
                    var bytes = tcp.Bytes;
                    if (TcpOptions.Length > 0)
                    {
                        if (TcpOptions.Length % 4 != 0)
                        {
                            throw new InvalidOperationException("TCP options must be a multiple of 4 bytes.");
                        }
                        var headerLen = 20 + TcpOptions.Length;
                        var rebuilt = new byte[headerLen + Payload.Length];
                        bytes.AsSpan(0, 20).CopyTo(rebuilt);
                        TcpOptions.CopyTo(rebuilt, 20);
                        Payload.CopyTo(rebuilt, headerLen);
                        rebuilt[12] = (byte)((rebuilt[12] & 0x0F) | ((headerLen / 4) << 4));
                        bytes = rebuilt;
                    }
                    FixTransportChecksum(bytes, 16);
                    return bytes;
                }
            case Transport.Udp:
                {
                    var udp = new UdpPacket(SourcePort, DestinationPort) { PayloadData = Payload };
                    var bytes = udp.Bytes;
                    FixTransportChecksum(bytes, 6);
                    return bytes;
                }
            case Transport.Icmp:
                {
                    var icmp = new byte[8 + Payload.Length];
                    icmp[0] = IcmpType;
                    icmp[1] = IcmpCode;
                    BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(4), IcmpId);
                    BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(6), IcmpSequence);
                    Payload.CopyTo(icmp, 8);
                    FixTransportChecksum(icmp, 2);
                    return icmp;
                }
            default:
                return Payload;
        }
    }

    private void FixTransportChecksum(byte[] segment, int checksumOffset)
    {
        segment[checksumOffset] = 0;
        segment[checksumOffset + 1] = 0;
        var src = Source.GetAddressBytes();
        var dst = Destination.GetAddressBytes();
        var pseudo = new byte[src.Length + dst.Length + 8 + segment.Length + (segment.Length & 1)];
        src.CopyTo(pseudo, 0);
        dst.CopyTo(pseudo, src.Length);
        var o = src.Length + dst.Length;
        if (IsIPv6)
        {
            BinaryPrimitives.WriteUInt32BigEndian(pseudo.AsSpan(o), (uint)segment.Length);
            pseudo[o + 7] = Transport == Transport.Tcp ? (byte)6 : Transport == Transport.Udp ? (byte)17 : (byte)58;
        }
        else
        {
            pseudo[o + 1] = Transport == Transport.Tcp ? (byte)6 : Transport == Transport.Udp ? (byte)17 : (byte)1;
            BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(o + 2), (ushort)segment.Length);
        }
        segment.CopyTo(pseudo, o + 8);
        var sum = Checksum(pseudo);
        if (Transport == Transport.Udp && sum == 0)
        {
            sum = 0xFFFF;
        }
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(checksumOffset), sum);
    }

    private static ushort Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        }
        if ((data.Length & 1) != 0)
        {
            sum += (uint)(data[^1] << 8);
        }
        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        return (ushort)~sum;
    }

    private byte ProtocolNumber() => Transport switch
    {
        Transport.Tcp => 6,
        Transport.Udp => 17,
        Transport.Icmp => IsIPv6 ? (byte)58 : (byte)1,
        _ => 59,
    };

    private byte[] BuildIPv4(byte[] upper)
    {
        var ip = new IPv4Packet(Source, Destination)
        {
            Protocol = (ProtocolType)ProtocolNumber(),
            TimeToLive = HopLimit,
            FragmentOffset = FragmentOffset,
            PayloadData = upper,
        };
        var bytes = ip.Bytes;
        if (MoreFragments)
        {
            bytes[6] |= 0x20;
        }
        if (IPv4VersionIhl is { } vi)
        {
            bytes[0] = vi;
        }
        if (IPv4TotalLength is { } tl)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), tl);
        }
        bytes[10] = 0;
        bytes[11] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10), Checksum(bytes.AsSpan(0, (bytes[0] & 0x0F) * 4)));
        return bytes;
    }

    private byte[] BuildIPv6(byte[] upper)
    {
        var ext = IPv6ExtensionHeaders;
        var ip = new byte[40 + ext.Length + upper.Length];
        ip[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(4), (ushort)(ext.Length + upper.Length));
        ip[6] = IPv6NextHeader ?? ProtocolNumber();
        ip[7] = HopLimit;
        Source.GetAddressBytes().CopyTo(ip, 8);
        Destination.GetAddressBytes().CopyTo(ip, 24);
        ext.CopyTo(ip, 40);
        upper.CopyTo(ip, 40 + ext.Length);
        return ip;
    }

    private ushort EtherType() => IsIPv6 ? (ushort)0x86DD : (ushort)0x0800;

    private byte[] BuildLinkHeader(bool ipv6)
    {
        switch (Link)
        {
            case LinkKind.Ethernet:
                {
                    var tags = Vlans.Count;
                    var h = new byte[14 + 4 * tags];
                    EthernetDestination.GetAddressBytes().CopyTo(h, 0);
                    EthernetSource.GetAddressBytes().CopyTo(h, 6);
                    var o = 12;
                    for (var i = 0; i < tags; i++)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(o), 0x8100);
                        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(o + 2), Vlans[i]);
                        o += 4;
                    }
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(o), EtherType());
                    return h;
                }
            case LinkKind.Null:
            case LinkKind.Loop:
                {
                    var h = new byte[4];
                    uint family = ipv6 ? 24u : 2u;
                    if (Link == LinkKind.Loop || NullFamilyBigEndian)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(h, family);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(h, family);
                    }
                    return h;
                }
            case LinkKind.Raw:
                return [];
            case LinkKind.LinuxSll:
                {
                    var h = new byte[16];
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(2), 1); // ARPHRD_ETHER
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(4), 6);
                    EthernetSource.GetAddressBytes().CopyTo(h, 8);
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(14), EtherType());
                    return h;
                }
            case LinkKind.LinuxSll2:
                {
                    var h = new byte[20];
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(0), EtherType());
                    BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), 1); // ifindex
                    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(8), 1); // ARPHRD_ETHER
                    h[11] = 6;
                    EthernetSource.GetAddressBytes().CopyTo(h, 12);
                    return h;
                }
            default:
                return [];
        }
    }
}

public enum Transport
{
    Tcp,
    Udp,
    Icmp,
    None,
}
