using System.Globalization;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Decode;

internal static class ProtocolNames
{
    public static string EtherType(ushort type) => type switch
    {
        0x0800 => "IPv4 (0x0800)",
        0x0806 => "ARP (0x0806)",
        0x86DD => "IPv6 (0x86dd)",
        0x8100 => "802.1Q Virtual LAN (0x8100)",
        0x88A8 => "802.1ad (0x88a8)",
        _ => "0x" + type.ToString("x4", CultureInfo.InvariantCulture),
    };

    public static string IpProtocol(byte p) => p switch
    {
        1 => "ICMP (1)",
        2 => "IGMP (2)",
        6 => "TCP (6)",
        17 => "UDP (17)",
        41 => "IPv6 (41)",
        47 => "GRE (47)",
        50 => "Encapsulation Security Payload (50)",
        51 => "Authentication Header (51)",
        58 => "ICMPv6 (58)",
        59 => "No Next Header (59)",
        _ => p.ToString(CultureInfo.InvariantCulture),
    };

    public static string TcpFlagsText(TcpFlags flags)
    {
        // Wireshark order: FIN, SYN, RST, PSH, ACK, URG, ECE, CWR, AE(NS)
        (TcpFlags Flag, string Name)[] order =
        [
            (TcpFlags.Fin, "FIN"), (TcpFlags.Syn, "SYN"), (TcpFlags.Rst, "RST"), (TcpFlags.Psh, "PSH"), (TcpFlags.Ack, "ACK"),
            (TcpFlags.Urg, "URG"), (TcpFlags.Ece, "ECE"), (TcpFlags.Cwr, "CWR"), (TcpFlags.Ns, "AE"),
        ];
        var parts = new List<string>();
        foreach (var (flag, name) in order)
        {
            if (flags.HasFlag(flag))
            {
                parts.Add(name);
            }
        }
        return parts.Count == 0 ? "None" : string.Join(", ", parts);
    }

    public static string IcmpV4Type(byte type) => type switch
    {
        0 => "Echo (ping) reply",
        3 => "Destination unreachable",
        4 => "Source quench",
        5 => "Redirect",
        8 => "Echo (ping) request",
        9 => "Router advertisement",
        10 => "Router solicitation",
        11 => "Time-to-live exceeded",
        12 => "Parameter problem",
        13 => "Timestamp",
        14 => "Timestamp reply",
        _ => "Type " + type.ToString(CultureInfo.InvariantCulture),
    };

    public static string IcmpV4Code(byte type, byte code) => (type, code) switch
    {
        (3, 0) => "Net unreachable",
        (3, 1) => "Host unreachable",
        (3, 2) => "Protocol unreachable",
        (3, 3) => "Port unreachable",
        (3, 4) => "Fragmentation needed",
        (3, 13) => "Communication administratively filtered",
        (5, 0) => "Redirect for network",
        (5, 1) => "Redirect for host",
        (11, 0) => "Time to live exceeded in transit",
        (11, 1) => "Fragment reassembly time exceeded",
        _ => "Code " + code.ToString(CultureInfo.InvariantCulture),
    };

    public static string IcmpV6Type(byte type) => type switch
    {
        1 => "Destination Unreachable",
        2 => "Packet Too Big",
        3 => "Time Exceeded",
        4 => "Parameter Problem",
        128 => "Echo (ping) request",
        129 => "Echo (ping) reply",
        133 => "Router Solicitation",
        134 => "Router Advertisement",
        135 => "Neighbor Solicitation",
        136 => "Neighbor Advertisement",
        137 => "Redirect",
        _ => "Type " + type.ToString(CultureInfo.InvariantCulture),
    };

    public static string IcmpV6Code(byte type, byte code) => (type, code) switch
    {
        (1, 0) => "No route to destination",
        (1, 1) => "Communication with destination administratively prohibited",
        (1, 3) => "Address unreachable",
        (1, 4) => "Port unreachable",
        (3, 0) => "Hop limit exceeded in transit",
        (3, 1) => "Fragment reassembly time exceeded",
        _ => "Code " + code.ToString(CultureInfo.InvariantCulture),
    };

    public static string ExtensionHeader(byte type) => type switch
    {
        0 => "IPv6 Hop-by-Hop Option",
        43 => "Routing Header for IPv6",
        44 => "Fragment Header for IPv6",
        51 => "Authentication Header",
        60 => "Destination Options for IPv6",
        _ => "IPv6 Extension Header " + type.ToString(CultureInfo.InvariantCulture),
    };

    public static string Mac(ReadOnlySpan<byte> mac) =>
        string.Create(17, mac.ToArray(), static (span, b) =>
        {
            const string hex = "0123456789abcdef";
            for (var i = 0; i < 6; i++)
            {
                span[i * 3] = hex[b[i] >> 4];
                span[i * 3 + 1] = hex[b[i] & 0xF];
                if (i < 5)
                {
                    span[i * 3 + 2] = ':';
                }
            }
        });
}
