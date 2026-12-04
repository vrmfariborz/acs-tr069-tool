using System.Diagnostics.CodeAnalysis;

namespace AcsTool.PacketCapture.Files;

/// <summary>
/// Pull-based reader of a capture file. <see cref="Sections"/> and <see cref="Interfaces"/> grow as blocks are read.
/// Not thread-safe.
/// </summary>
public interface ICaptureFileReader : IDisposable
{
    CaptureFileFormat Format { get; }

    IReadOnlyList<CaptureFileSection> Sections { get; }

    IReadOnlyList<CaptureFileInterface> Interfaces { get; }

    /// <summary>Byte offset of the next block/record.</summary>
    long Position { get; }

    /// <summary>
    /// Reads the next frame; false at a clean end of file. Throws <see cref="CaptureFileException"/> (with the failing block's
    /// offset) for corrupt or truncated input; frames returned before stay valid. The error is sticky: once
    /// <see cref="CaptureFileException"/> was thrown, every later call throws the same exception again without reading more, so a
    /// caller cannot resume inside a corrupt block. Use <see cref="CaptureFileReader.ReadAll(Stream, CaptureReadLimits?, bool)"/>
    /// to get the frames before the error in one call.
    /// </summary>
    bool TryReadNext([NotNullWhen(true)] out CaptureFileFrame? frame);
}
