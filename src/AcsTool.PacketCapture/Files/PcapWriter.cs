using System.Buffers.Binary;
using AcsTool.PacketCapture.Backend;

namespace AcsTool.PacketCapture.Files;

/// <summary>Timestamp precision of a classic PCAP file (selects the magic number).</summary>
public enum PcapTimestampPrecision
{
    /// <summary><c>0xA1B23C4D</c>: lossless for 100 ns ticks.</summary>
    Nanosecond,

    /// <summary><c>0xA1B2C3D4</c>: the most widely read; ticks are truncated to µs.</summary>
    Microsecond,
}

/// <summary>
/// Managed classic PCAP writer (design §12.1): one link type per file, little-endian, version 2.4. Not thread-safe; no native library.
/// </summary>
public sealed class PcapWriter : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly PcapTimestampPrecision _precision;
    private readonly int _snapLength;
    private bool _disposed;

    /// <summary>
    /// Creates a writer and writes the 24-byte file header. <paramref name="snapLength"/> 0 means unlimited. The default 262,144 is
    /// Wireshark's maximum packet size; D8's live snap length is 65,535, so pass the capture's snap length when exporting captured
    /// frames. If writing the header fails, <paramref name="stream"/> is disposed unless <paramref name="leaveOpen"/>.
    /// </summary>
    public PcapWriter(Stream stream, int linkType, int snapLength = PcapngBlocks.MaxPacketBytes,
        PcapTimestampPrecision precision = PcapTimestampPrecision.Nanosecond, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _leaveOpen = leaveOpen;
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(linkType);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(linkType, ushort.MaxValue);
            ArgumentOutOfRangeException.ThrowIfNegative(snapLength);
        }
        catch
        {
            DisposeStreamOnFailedOpen();
            throw;
        }
        _precision = precision;
        _snapLength = snapLength;
        LinkType = linkType;

        Span<byte> h = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(h, precision == PcapTimestampPrecision.Nanosecond ? PcapReader.MagicNano : PcapReader.MagicMicro);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], 4);
        BinaryPrimitives.WriteInt32LittleEndian(h[8..], 0);  // thiszone
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], 0); // sigfigs
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], (uint)snapLength);
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], (uint)linkType);
        try
        {
            _stream.Write(h);
        }
        catch
        {
            DisposeStreamOnFailedOpen();
            throw;
        }
    }

    private void DisposeStreamOnFailedOpen()
    {
        if (_leaveOpen)
        {
            return;
        }
        try
        {
            _stream.Dispose();
        }
        catch (IOException)
        {
            // keep the original failure
        }
    }

    public int LinkType { get; }

    public LinkKind Link => LinkTypes.ToLinkKind(LinkType);

    public long FramesWritten { get; private set; }

    /// <summary>Writes one record. <paramref name="timestampTicksUtc"/> must lie in 1970..2106 (32-bit seconds).</summary>
    public void WritePacket(long timestampTicksUtc, int originalLength, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(originalLength, data.Length);
        CheckFrameSize(data.Length, _snapLength);
        var units = CaptureTimestamps.ToUnitsSinceEpoch(timestampTicksUtc, nameof(timestampTicksUtc));
        var seconds = units / TimeSpan.TicksPerSecond;
        if (seconds > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampTicksUtc), timestampTicksUtc, "PCAP timestamps end in 2106.");
        }
        var remainder = units % TimeSpan.TicksPerSecond;
        var fraction = _precision == PcapTimestampPrecision.Nanosecond ? remainder * 100 : remainder / 10;

        Span<byte> h = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(h, (uint)seconds);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], (uint)fraction);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)originalLength);
        _stream.Write(h);
        _stream.Write(data);
        FramesWritten++;
    }

    /// <summary>Writes a captured <see cref="RawFrame"/> (its interface id is ignored: a PCAP file has one link).</summary>
    public void WritePacket(in RawFrame frame) => WritePacket(frame.TimestampTicksUtc, frame.OriginalLength, frame.Data.Span);

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stream.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_leaveOpen)
        {
            _stream.Flush();
        }
        else
        {
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Writers reject frames above the snap length (when non-zero) or above <see cref="PcapngBlocks.MaxPacketBytes"/> (262,144):
    /// Wireshark calls such files corrupt and <see cref="CaptureFileReader"/> rejects them (PT1.2 review m1).
    /// </summary>
    internal static void CheckFrameSize(int length, int snapLength)
    {
        if (length > PcapngBlocks.MaxPacketBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length,
                $"Frame is larger than {PcapngBlocks.MaxPacketBytes} bytes, the largest packet Wireshark accepts.");
        }
        if (snapLength > 0 && length > snapLength)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, $"Frame is larger than the snap length {snapLength}.");
        }
    }
}
