using System.Runtime.InteropServices;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Decode;
using AcsTool.PacketCapture.Files;

namespace AcsTool.PacketCapture.Model;

/// <summary>
/// One stored frame (design §6.1), immutable. <see cref="HasTimestamp"/> is false for PCAPNG Simple Packet Blocks; PT1.8/PT2
/// must skip those for time matching (r4 note).
/// </summary>
public sealed class CapturedFrame
{
    /// <summary>1-based, arrival order (= Wireshark "No.").</summary>
    public long Number { get; init; }

    /// <summary>Index into the capture's interface table (PCAPNG IDB).</summary>
    public int InterfaceId { get; init; }

    /// <summary>UTC ticks (100 ns), <see cref="DateTime.Ticks"/> epoch.</summary>
    public long TimestampTicksUtc { get; init; }

    public bool HasTimestamp { get; init; } = true;

    /// <summary>Wire length.</summary>
    public int OriginalLength { get; init; }

    /// <summary>≤ snap length (CapturedLength = Data.Length).</summary>
    public byte[] Data { get; init; } = [];

    /// <summary>Computed once on the ingest thread.</summary>
    public FrameSummary Summary { get; init; }

    /// <summary>PCAPNG <c>opt_comment</c> on read; never user secrets.</summary>
    public string? Comment { get; init; }

    public int CapturedLength => Data.Length;

    /// <summary>The backing array when <paramref name="data"/> covers a whole array, else a copy.</summary>
    private static byte[] OwnArray(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is not null && segment.Offset == 0 && segment.Count == segment.Array.Length
            ? segment.Array
            : data.ToArray();

    /// <summary>Maps a live frame; <paramref name="link"/> is <see cref="ICaptureSession.LinkType"/>.</summary>
    public static CapturedFrame FromRawFrame(in RawFrame frame, long number, LinkKind link) => new()
    {
        Number = number,
        InterfaceId = frame.InterfaceId,
        TimestampTicksUtc = frame.TimestampTicksUtc,
        HasTimestamp = true,
        OriginalLength = frame.OriginalLength,
        Data = OwnArray(frame.Data),
        Summary = FrameDecoder.Summarize(frame.Data.Span, link),
    };

    /// <summary>Maps a file frame; <paramref name="link"/> is the frame interface's <see cref="CaptureFileInterface.Link"/>.</summary>
    public static CapturedFrame FromFileFrame(CaptureFileFrame frame, long number, LinkKind link)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new CapturedFrame
        {
            Number = number,
            InterfaceId = frame.InterfaceId,
            TimestampTicksUtc = frame.TimestampTicksUtc,
            HasTimestamp = frame.HasTimestamp,
            OriginalLength = frame.OriginalLength,
            Data = frame.Data,
            Comment = frame.Comment,
            Summary = FrameDecoder.Summarize(frame.Data, link),
        };
    }
}
