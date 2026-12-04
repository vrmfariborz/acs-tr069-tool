using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AcsTool.PacketCapture.Decode;

internal sealed class TlsRecord
{
    public int Offset;
    public int HeaderLength = 5;
    public int Length; // captured record length including header
    public byte ContentType;
    public ushort Version;
    public int DeclaredLength;
    public bool Complete;
    public int HandshakeType = -1;
    public int HandshakeOffset;
    public int HandshakeLength;
    public string? Sni;
    public int AlertLevel = -1;
    public int AlertDescription = -1;
}

/// <summary>
/// TLS record-layer facts for one TCP segment (design §10.1, §11.1): content type, version, length, handshake type,
/// ClientHello SNI, alert level/description. Records are recognised on port 443/7443 or when the first payload byte is
/// 0x14–0x17 and the version is 0x03xx. Never throws.
/// </summary>
internal static class TlsRecordSniffer
{
    public const int MaxRecords = 16;

    public static bool LooksLikeTls(ReadOnlySpan<byte> payload, ushort srcPort, ushort dstPort)
    {
        if (payload.Length < 5)
        {
            return false;
        }
        var type = payload[0];
        if (type is < 20 or > 23 || payload[1] != 0x03 || payload[2] > 0x04)
        {
            return false;
        }
        var declared = BinaryPrimitives.ReadUInt16BigEndian(payload[3..]);
        if (declared == 0)
        {
            return false;
        }
        return srcPort is 443 or 7443 || dstPort is 443 or 7443 || type is >= 20 and <= 23;
    }

    public static List<TlsRecord> Parse(ReadOnlySpan<byte> frame, int offset, int length)
    {
        var records = new List<TlsRecord>();
        var pos = offset;
        var end = offset + length;
        while (pos + 5 <= end && records.Count < MaxRecords)
        {
            var type = frame[pos];
            if (type is < 20 or > 23 || frame[pos + 1] != 0x03)
            {
                break;
            }
            var declared = BinaryPrimitives.ReadUInt16BigEndian(frame[(pos + 3)..]);
            var available = end - pos - 5;
            var body = Math.Min(declared, available);
            var r = new TlsRecord
            {
                Offset = pos,
                Length = 5 + body,
                ContentType = type,
                Version = BinaryPrimitives.ReadUInt16BigEndian(frame[(pos + 1)..]),
                DeclaredLength = declared,
                Complete = declared <= available,
            };
            if (type == 22 && body >= 4)
            {
                r.HandshakeType = frame[pos + 5];
                r.HandshakeOffset = pos + 5;
                var hsLen = (frame[pos + 6] << 16) | (frame[pos + 7] << 8) | frame[pos + 8];
                r.HandshakeLength = Math.Min(hsLen + 4, body);
                if (r.HandshakeType == 1)
                {
                    r.Sni = ReadClientHelloSni(frame.Slice(pos + 5, body));
                }
            }
            else if (type == 21 && body >= 2)
            {
                r.AlertLevel = frame[pos + 5];
                r.AlertDescription = frame[pos + 6];
            }
            records.Add(r);
            if (!r.Complete)
            {
                break;
            }
            pos += 5 + declared;
        }
        return records;
    }

    private static string? ReadClientHelloSni(ReadOnlySpan<byte> hs)
    {
        // hs: type(1) len(3) version(2) random(32) ...
        var pos = 4 + 2 + 32;
        if (pos >= hs.Length)
        {
            return null;
        }
        pos += 1 + hs[pos]; // session id
        if (pos + 2 > hs.Length)
        {
            return null;
        }
        pos += 2 + BinaryPrimitives.ReadUInt16BigEndian(hs[pos..]); // cipher suites
        if (pos + 1 > hs.Length)
        {
            return null;
        }
        pos += 1 + hs[pos]; // compression methods
        if (pos + 2 > hs.Length)
        {
            return null;
        }
        var extLen = BinaryPrimitives.ReadUInt16BigEndian(hs[pos..]);
        pos += 2;
        var extEnd = Math.Min(hs.Length, pos + extLen);
        while (pos + 4 <= extEnd)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(hs[pos..]);
            var len = BinaryPrimitives.ReadUInt16BigEndian(hs[(pos + 2)..]);
            var data = pos + 4;
            if (data + len > extEnd)
            {
                return null;
            }
            if (type == 0 && len >= 5)
            {
                var listLen = BinaryPrimitives.ReadUInt16BigEndian(hs[data..]);
                var p = data + 2;
                var listEnd = Math.Min(data + 2 + listLen, data + len);
                while (p + 3 <= listEnd)
                {
                    var nameType = hs[p];
                    var nameLen = BinaryPrimitives.ReadUInt16BigEndian(hs[(p + 1)..]);
                    if (p + 3 + nameLen > listEnd)
                    {
                        return null;
                    }
                    if (nameType == 0)
                    {
                        // Latin1 sanitises control/non-ASCII bytes to '.' (PT1.3 review m1).
                        return HttpSegment.Latin1(hs.Slice(p + 3, nameLen));
                    }
                    p += 3 + nameLen;
                }
            }
            pos = data + len;
        }
        return null;
    }

    public static string ContentTypeName(byte type) => type switch
    {
        20 => "Change Cipher Spec",
        21 => "Alert",
        22 => "Handshake",
        23 => "Application Data",
        _ => "Unknown",
    };

    public static string VersionName(ushort version) => version switch
    {
        0x0300 => "SSLv3",
        0x0301 => "TLS 1.0",
        0x0302 => "TLS 1.1",
        0x0303 => "TLS 1.2",
        0x0304 => "TLS 1.3",
        _ => "0x" + version.ToString("x4", CultureInfo.InvariantCulture),
    };

    public static string HandshakeTypeName(int type) => type switch
    {
        0 => "Hello Request",
        1 => "Client Hello",
        2 => "Server Hello",
        4 => "New Session Ticket",
        8 => "Encrypted Extensions",
        11 => "Certificate",
        12 => "Server Key Exchange",
        13 => "Certificate Request",
        14 => "Server Hello Done",
        15 => "Certificate Verify",
        16 => "Client Key Exchange",
        20 => "Finished",
        24 => "Key Update",
        _ => "Handshake Type " + type.ToString(CultureInfo.InvariantCulture),
    };

    public static string AlertLevelName(int level) => level switch
    {
        1 => "Warning",
        2 => "Fatal",
        _ => level.ToString(CultureInfo.InvariantCulture),
    };

    public static string AlertDescriptionName(int d) => d switch
    {
        0 => "Close Notify",
        10 => "Unexpected Message",
        20 => "Bad Record MAC",
        40 => "Handshake Failure",
        42 => "Bad Certificate",
        43 => "Unsupported Certificate",
        44 => "Certificate Revoked",
        45 => "Certificate Expired",
        46 => "Certificate Unknown",
        47 => "Illegal Parameter",
        48 => "Unknown CA",
        50 => "Decode Error",
        51 => "Decrypt Error",
        70 => "Protocol Version",
        71 => "Insufficient Security",
        80 => "Internal Error",
        90 => "User Canceled",
        109 => "Missing Extension",
        112 => "Unrecognized Name",
        116 => "Certificate Required",
        _ => "Description " + d.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Wireshark-style protocol column text for the first record, e.g. <c>TLSv1.2</c>.</summary>
    public static string ProtocolColumn(TlsRecord r) => r.Version switch
    {
        0x0300 => "SSLv3",
        0x0301 => "TLSv1",
        0x0302 => "TLSv1.1",
        0x0303 => "TLSv1.2",
        0x0304 => "TLSv1.3",
        _ => "TLS",
    };

    /// <summary>Info text for one record, e.g. <c>Client Hello (SNI=acs.example.com)</c>.</summary>
    public static string Info(TlsRecord r)
    {
        switch (r.ContentType)
        {
            case 22 when r.HandshakeType >= 0:
                var name = HandshakeTypeName(r.HandshakeType);
                return r.Sni is not null ? $"{name} (SNI={r.Sni})" : name;
            case 21 when r.AlertDescription >= 0:
                return $"Alert (Level: {AlertLevelName(r.AlertLevel)}, Description: {AlertDescriptionName(r.AlertDescription)})";
            default:
                return ContentTypeName(r.ContentType);
        }
    }
}
