using System.Globalization;
using System.Text;

namespace AcsTool.PacketCapture.Decode;

internal sealed class HttpHeaderLine
{
    public int Offset;
    public int Length; // including line terminator
    public string Name = string.Empty;
    public string Value = string.Empty;
}

/// <summary>
/// HTTP/1.x start line and the header lines that are complete within one TCP segment (design §10.1 "HTTP (segment)").
/// Also locates the body and tells whether it is complete in this segment (Content-Length or terminating chunk).
/// Never throws.
/// </summary>
internal sealed class HttpSegment
{
    public const int MaxHeaderLines = 100;
    private const int MaxLineLength = 8192;

    private static readonly string[] Methods =
        ["GET", "POST", "PUT", "DELETE", "HEAD", "OPTIONS", "PATCH", "CONNECT", "TRACE"];

    public bool IsHttp;
    public bool IsRequest;
    public int Offset;
    public int StartLineOffset;
    public int StartLineLength;
    public string StartLine = string.Empty;
    public string Method = string.Empty;
    public string Target = string.Empty;
    public string Version = string.Empty;
    public int StatusCode;
    public List<HttpHeaderLine> Headers { get; } = [];
    public bool HeadersComplete;
    public int HeadersEnd;      // offset after the blank line (start of body) when complete
    public int BodyOffset;
    public int BodyAvailable;
    public long? ContentLength;
    public bool Chunked;
    public bool BodyComplete;
    public int BodyLength;      // decoded body length when complete (de-chunked)
    public byte[]? Body;        // decoded body when complete and small enough

    public string? Header(string name)
    {
        foreach (var h in Headers)
        {
            if (string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return h.Value;
            }
        }
        return null;
    }

    public static HttpSegment Parse(ReadOnlySpan<byte> frame, int offset, int length, int maxBodyBytes)
    {
        var h = new HttpSegment { Offset = offset };
        var seg = frame.Slice(offset, length);
        if (!TryReadLine(seg, 0, out var lineEnd, out var next))
        {
            // start line must be complete? accept if the whole segment is a start line without CRLF? No: incomplete.
            return h;
        }
        var line = Latin1(seg[..lineEnd]);
        if (!ParseStartLine(h, line))
        {
            return h;
        }
        h.IsHttp = true;
        h.StartLineOffset = offset;
        h.StartLineLength = next;
        h.StartLine = line;
        var pos = next;
        while (h.Headers.Count < MaxHeaderLines)
        {
            if (!TryReadLine(seg, pos, out lineEnd, out next))
            {
                return h; // incomplete header line: stop, headers not complete
            }
            if (lineEnd == pos)
            {
                h.HeadersComplete = true;
                h.HeadersEnd = offset + next;
                pos = next;
                break;
            }
            var text = Latin1(seg[pos..lineEnd]);
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return h;
            }
            h.Headers.Add(new HttpHeaderLine
            {
                Offset = offset + pos,
                Length = next - pos,
                Name = text[..colon].Trim(),
                Value = text[(colon + 1)..].Trim(),
            });
            pos = next;
        }
        if (!h.HeadersComplete)
        {
            return h;
        }
        h.BodyOffset = offset + pos;
        h.BodyAvailable = seg.Length - pos;
        var te = h.Header("Transfer-Encoding");
        h.Chunked = te is not null && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        var cl = h.Header("Content-Length");
        if (cl is not null && long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            h.ContentLength = n;
        }
        var body = seg[pos..];
        if (h.Chunked)
        {
            if (TryDechunk(body, maxBodyBytes, out var decoded, out var consumed))
            {
                h.BodyComplete = true;
                h.Body = decoded;
                h.BodyLength = decoded.Length;
                _ = consumed;
            }
        }
        else if (h.ContentLength is { } declared)
        {
            if (body.Length >= declared)
            {
                h.BodyComplete = true;
                h.BodyLength = (int)Math.Min(declared, int.MaxValue);
                if (declared <= maxBodyBytes)
                {
                    h.Body = body[..(int)declared].ToArray();
                }
            }
        }
        else if (h.IsRequest)
        {
            h.BodyComplete = true;
            h.BodyLength = 0;
            h.Body = [];
        }
        return h;
    }

    private static bool ParseStartLine(HttpSegment h, string line)
    {
        if (line.Length == 0 || line.Length > MaxLineLength)
        {
            return false;
        }
        if (line.StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[1].Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            {
                return false;
            }
            h.IsRequest = false;
            h.Version = parts[0];
            h.StatusCode = code;
            return true;
        }
        var sp = line.IndexOf(' ', StringComparison.Ordinal);
        if (sp <= 0)
        {
            return false;
        }
        var method = line[..sp];
        if (Array.IndexOf(Methods, method) < 0)
        {
            return false;
        }
        var rest = line[(sp + 1)..];
        var sp2 = rest.LastIndexOf(' ');
        if (sp2 <= 0 || !rest[(sp2 + 1)..].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            return false;
        }
        h.IsRequest = true;
        h.Method = method;
        h.Target = rest[..sp2];
        h.Version = rest[(sp2 + 1)..];
        return true;
    }

    /// <summary>Finds the end of a CRLF- or LF-terminated line. <paramref name="lineEnd"/> excludes the terminator; <paramref name="next"/> is after it.</summary>
    private static bool TryReadLine(ReadOnlySpan<byte> s, int pos, out int lineEnd, out int next)
    {
        lineEnd = -1;
        next = -1;
        var limit = Math.Min(s.Length, pos + MaxLineLength + 2);
        for (var i = pos; i < limit; i++)
        {
            if (s[i] == (byte)'\n')
            {
                lineEnd = i > pos && s[i - 1] == (byte)'\r' ? i - 1 : i;
                next = i + 1;
                return true;
            }
        }
        return false;
    }

    private static bool TryDechunk(ReadOnlySpan<byte> body, int maxBodyBytes, out byte[] decoded, out int consumed)
    {
        decoded = [];
        consumed = 0;
        var output = new MemoryStream();
        var pos = 0;
        for (var chunks = 0; chunks < 10_000; chunks++)
        {
            if (!TryReadLine(body, pos, out var lineEnd, out var next))
            {
                return false;
            }
            var sizeText = Latin1(body[pos..lineEnd]);
            var semi = sizeText.IndexOf(';', StringComparison.Ordinal);
            if (semi >= 0)
            {
                sizeText = sizeText[..semi];
            }
            // Unsigned: 8 hex digits can exceed int.MaxValue (PT1.3 review M1).
            if (!uint.TryParse(sizeText.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size))
            {
                return false;
            }
            pos = next;
            if (size == 0)
            {
                // Trailer section: zero or more trailer lines followed by an empty line.
                for (var trailers = 0; trailers < MaxHeaderLines; trailers++)
                {
                    if (!TryReadLine(body, pos, out lineEnd, out next))
                    {
                        return false;
                    }
                    var blank = lineEnd == pos;
                    pos = next;
                    if (blank)
                    {
                        decoded = output.ToArray();
                        consumed = pos;
                        return true;
                    }
                }
                return false;
            }
            if ((long)pos + size + 2 > body.Length || body[pos + (int)size] != (byte)'\r' || body[pos + (int)size + 1] != (byte)'\n')
            {
                return false;
            }
            if (output.Length + size > maxBodyBytes)
            {
                return false; // complete but too big to inspect
            }
            output.Write(body.Slice(pos, (int)size));
            pos += (int)size + 2;
        }
        return false;
    }

    internal static string Latin1(ReadOnlySpan<byte> s)
    {
        var chars = new char[s.Length];
        for (var i = 0; i < s.Length; i++)
        {
            var b = s[i];
            chars[i] = b is >= 0x20 and < 0x7F ? (char)b : '.';
        }
        return new string(chars);
    }

    /// <summary>Replaces control and non-ASCII characters in a decoded string with '.' (same rule as <see cref="Latin1"/>).</summary>
    internal static string SanitizeText(string s)
    {
        char[]? chars = null;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is < ' ' or >= '\x7F')
            {
                chars ??= s.ToCharArray();
                chars[i] = '.';
            }
        }
        return chars is null ? s : new string(chars);
    }
}
