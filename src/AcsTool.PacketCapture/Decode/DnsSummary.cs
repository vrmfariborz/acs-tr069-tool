using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace AcsTool.PacketCapture.Decode;

internal sealed class DnsQuestion
{
    public string Name = string.Empty;
    public ushort Type;
    public ushort Class;
}

internal sealed class DnsAnswer
{
    public string Name = string.Empty;
    public ushort Type;
    public string? Data;
}

/// <summary>
/// DNS message summary (design §5.1 <c>DnsSummary</c>): header, questions and the first answers, with bounded name
/// decompression (pointer loops / deep chains stop the parse). Never throws.
/// </summary>
internal sealed class DnsSummary
{
    public const int MaxQuestions = 16;
    public const int MaxAnswers = 16;
    private const int MaxPointerJumps = 32;
    private const int MaxNameLength = 255;

    public bool Valid;
    public int Offset;
    public int Length;
    public bool TcpLengthPrefix;
    public ushort Id;
    public ushort Flags;
    public int QuestionCount;
    public int AnswerCount;
    public int AuthorityCount;
    public int AdditionalCount;
    public List<DnsQuestion> Questions { get; } = [];
    public List<DnsAnswer> Answers { get; } = [];

    public bool IsResponse => (Flags & 0x8000) != 0;

    public int Opcode => (Flags >> 11) & 0x0F;

    public int Rcode => Flags & 0x0F;

    /// <summary>Parses a DNS message at <paramref name="offset"/>. <paramref name="tcp"/> skips the 2-byte length prefix.</summary>
    public static DnsSummary Parse(ReadOnlySpan<byte> frame, int offset, int length, bool tcp)
    {
        var d = new DnsSummary { Offset = offset, Length = length, TcpLengthPrefix = tcp };
        var msg = frame.Slice(offset, length);
        var start = 0;
        if (tcp)
        {
            if (msg.Length < 2)
            {
                return d;
            }
            start = 2;
        }
        if (msg.Length - start < 12)
        {
            return d;
        }
        d.Id = BinaryPrimitives.ReadUInt16BigEndian(msg[start..]);
        d.Flags = BinaryPrimitives.ReadUInt16BigEndian(msg[(start + 2)..]);
        d.QuestionCount = BinaryPrimitives.ReadUInt16BigEndian(msg[(start + 4)..]);
        d.AnswerCount = BinaryPrimitives.ReadUInt16BigEndian(msg[(start + 6)..]);
        d.AuthorityCount = BinaryPrimitives.ReadUInt16BigEndian(msg[(start + 8)..]);
        d.AdditionalCount = BinaryPrimitives.ReadUInt16BigEndian(msg[(start + 10)..]);
        var pos = start + 12;
        for (var i = 0; i < d.QuestionCount && i < MaxQuestions; i++)
        {
            if (!TryReadName(msg, pos, out var name, out var next) || next + 4 > msg.Length)
            {
                return d;
            }
            d.Questions.Add(new DnsQuestion
            {
                Name = name,
                Type = BinaryPrimitives.ReadUInt16BigEndian(msg[next..]),
                Class = BinaryPrimitives.ReadUInt16BigEndian(msg[(next + 2)..]),
            });
            pos = next + 4;
        }
        for (var i = 0; i < d.AnswerCount && i < MaxAnswers && d.Questions.Count == Math.Min(d.QuestionCount, MaxQuestions); i++)
        {
            if (!TryReadName(msg, pos, out var name, out var next) || next + 10 > msg.Length)
            {
                break;
            }
            var type = BinaryPrimitives.ReadUInt16BigEndian(msg[next..]);
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(msg[(next + 8)..]);
            var rd = next + 10;
            if (rd + rdLength > msg.Length)
            {
                break;
            }
            d.Answers.Add(new DnsAnswer { Name = name, Type = type, Data = ReadRdata(msg, type, rd, rdLength) });
            pos = rd + rdLength;
        }
        d.Valid = d.Questions.Count > 0 || d.QuestionCount == 0;
        return d;
    }

    private static string? ReadRdata(ReadOnlySpan<byte> msg, ushort type, int rd, int len)
    {
        switch (type)
        {
            case 1 when len == 4:
                return new IPAddress(msg.Slice(rd, 4)).ToString();
            case 28 when len == 16:
                return new IPAddress(msg.Slice(rd, 16)).ToString();
            case 5:
            case 2:
            case 12:
                return TryReadName(msg, rd, out var n, out _) ? n : null;
            default:
                return null;
        }
    }

    /// <summary>Reads a (possibly compressed) name. <paramref name="next"/> is the position after the name in the record stream.</summary>
    internal static bool TryReadName(ReadOnlySpan<byte> msg, int pos, out string name, out int next)
    {
        var sb = new StringBuilder();
        name = string.Empty;
        next = pos;
        var jumps = 0;
        var jumped = false;
        var total = 0;
        while (true)
        {
            if (pos >= msg.Length)
            {
                return false;
            }
            var len = msg[pos];
            if (len == 0)
            {
                pos++;
                if (!jumped)
                {
                    next = pos;
                }
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= msg.Length || ++jumps > MaxPointerJumps)
                {
                    return false;
                }
                var target = ((len & 0x3F) << 8) | msg[pos + 1];
                if (!jumped)
                {
                    next = pos + 2;
                    jumped = true;
                }
                if (target >= pos + 2 || target >= msg.Length)
                {
                    return false; // forward / self pointers are not allowed
                }
                pos = target;
                continue;
            }
            if ((len & 0xC0) != 0 || pos + 1 + len > msg.Length)
            {
                return false;
            }
            total += len + 1;
            if (total > MaxNameLength)
            {
                return false;
            }
            if (sb.Length > 0)
            {
                sb.Append('.');
            }
            foreach (var b in msg.Slice(pos + 1, len))
            {
                sb.Append(b is > 0x20 and < 0x7F && b != '.' ? (char)b : '.');
            }
            pos += 1 + len;
        }
        name = sb.Length == 0 ? "<Root>" : sb.ToString();
        return true;
    }

    public static string TypeName(ushort type) => type switch
    {
        1 => "A",
        2 => "NS",
        5 => "CNAME",
        6 => "SOA",
        12 => "PTR",
        15 => "MX",
        16 => "TXT",
        28 => "AAAA",
        33 => "SRV",
        41 => "OPT",
        255 => "ANY",
        _ => "TYPE" + type.ToString(CultureInfo.InvariantCulture),
    };

    private static string RcodeName(int rcode) => rcode switch
    {
        1 => "Format error",
        2 => "Server failure",
        3 => "No such name",
        4 => "Not implemented",
        5 => "Refused",
        _ => "Rcode " + rcode.ToString(CultureInfo.InvariantCulture),
    };

    private static string OpcodeName(int opcode) => opcode switch
    {
        0 => "Standard query",
        1 => "Inverse query",
        2 => "Status",
        4 => "Zone change notification",
        5 => "Dynamic update",
        _ => "Opcode " + opcode.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Wireshark-style Info column text, e.g. <c>Standard query 0x1234 A acs.example.com</c>.</summary>
    public string Info()
    {
        var sb = new StringBuilder();
        sb.Append(OpcodeName(Opcode));
        if (IsResponse)
        {
            sb.Append(" response");
        }
        sb.Append(" 0x").Append(Id.ToString("x4", CultureInfo.InvariantCulture));
        if (IsResponse && Rcode != 0)
        {
            sb.Append(' ').Append(RcodeName(Rcode));
        }
        if (Questions.Count > 0)
        {
            var q = Questions[0];
            sb.Append(' ').Append(TypeName(q.Type)).Append(' ').Append(q.Name);
        }
        if (IsResponse && Answers.Count > 0)
        {
            var a = Answers[0];
            sb.Append(' ').Append(TypeName(a.Type));
            if (a.Data is not null)
            {
                sb.Append(' ').Append(a.Data);
            }
        }
        return sb.ToString();
    }
}
