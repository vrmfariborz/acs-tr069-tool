namespace AcsTool.PacketCapture.Files;

/// <summary>
/// Sequential reader over a (possibly non-seekable) stream that tracks the absolute byte offset for error reports and can
/// replay a prefix already consumed by format detection.
/// </summary>
internal sealed class ByteSource : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _prefix;
    private int _prefixPos;
    private bool _disposed;

    public ByteSource(Stream stream, bool leaveOpen, byte[]? prefix = null, long startOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _leaveOpen = leaveOpen;
        _prefix = prefix ?? [];
        Position = startOffset;
    }

    /// <summary>Absolute offset of the next byte (counted from the start of the file).</summary>
    public long Position { get; private set; }

    /// <summary>Fills as much of <paramref name="buffer"/> as the stream has; returns the count (less than requested only at end of stream).</summary>
    public int ReadFully(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ReadRaw(buffer);
    }

    /// <summary>
    /// Bytes still available (unconsumed prefix + stream remainder) when the underlying stream is seekable; otherwise null.
    /// </summary>
    public long? Remaining
    {
        get
        {
            var prefixLeft = _prefix.Length - _prefixPos;
            if (!_stream.CanSeek)
            {
                return null;
            }
            try
            {
                return prefixLeft + Math.Max(0, _stream.Length - _stream.Position);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes into a new array sized to what is actually available. When the stream
    /// length is known the array is at most the remaining length; otherwise it grows in bounded chunks, so a tiny file that
    /// claims a huge block does not allocate the claimed size (PT1.3 review n7). The result is shorter than
    /// <paramref name="count"/> only at end of stream.
    /// </summary>
    public byte[] ReadBounded(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        const int Chunk = 64 * 1024;
        var capacity = count;
        if (Remaining is { } remaining)
        {
            capacity = (int)Math.Min(count, remaining);
        }
        else if (count > Chunk)
        {
            capacity = Chunk;
        }
        var buffer = new byte[capacity];
        var total = 0;
        while (total < count)
        {
            if (total == buffer.Length)
            {
                var grown = (int)Math.Min(count, Math.Max((long)buffer.Length * 2, Chunk));
                Array.Resize(ref buffer, grown);
            }
            var want = Math.Min(buffer.Length - total, count - total);
            var n = ReadRaw(buffer.AsSpan(total, want));
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        if (total < buffer.Length)
        {
            Array.Resize(ref buffer, total);
        }
        return buffer;
    }

    private int ReadRaw(Span<byte> buffer)
    {
        var total = 0;
        if (_prefixPos < _prefix.Length)
        {
            var n = Math.Min(buffer.Length, _prefix.Length - _prefixPos);
            _prefix.AsSpan(_prefixPos, n).CopyTo(buffer);
            _prefixPos += n;
            total = n;
        }
        while (total < buffer.Length)
        {
            var n = _stream.Read(buffer[total..]);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        Position += total;
        return total;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }
}
