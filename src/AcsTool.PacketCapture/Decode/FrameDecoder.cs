using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Files;
using AcsTool.PacketCapture.Model;

namespace AcsTool.PacketCapture.Decode;

/// <summary>
/// Per-frame summary (design §5.1 <c>Decode/</c>). Stateless and thread-safe; never throws for any input: a truncated or
/// inconsistent header sets <see cref="FrameHints.Malformed"/> and the summary keeps whatever was decoded before it.
/// </summary>
public static class FrameDecoder
{
    /// <summary>Summarises one captured frame of link type <paramref name="link"/>.</summary>
    public static FrameSummary Summarize(ReadOnlySpan<byte> frame, LinkKind link) => new FrameParser(frame, link).ToSummary();

    /// <summary>Summarises a live frame; <paramref name="link"/> is <see cref="ICaptureSession.LinkType"/>.</summary>
    public static FrameSummary Summarize(in RawFrame frame, LinkKind link) => Summarize(frame.Data.Span, link);

    /// <summary>Summarises a file frame; <paramref name="link"/> is the frame interface's <see cref="CaptureFileInterface.Link"/>.</summary>
    public static FrameSummary Summarize(CaptureFileFrame frame, LinkKind link)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Summarize(frame.Data, link);
    }
}
