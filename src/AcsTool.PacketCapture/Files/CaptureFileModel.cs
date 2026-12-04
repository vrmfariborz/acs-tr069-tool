using System.Numerics;
using AcsTool.PacketCapture.Backend;

namespace AcsTool.PacketCapture.Files;

/// <summary>One section of a capture file: a PCAPNG Section Header Block, or the PCAP global header.</summary>
public sealed record CaptureFileSection(
    int Index,
    bool BigEndian,
    int MajorVersion,
    int MinorVersion,
    string? UserApplication = null,
    string? Os = null,
    string? Hardware = null,
    string? Comment = null);

/// <summary>
/// One interface of a capture file. <see cref="Id"/> is file-global (it keeps counting across PCAPNG sections) and is the
/// value in <see cref="CaptureFileFrame.InterfaceId"/>; <see cref="LocalId"/> is the index inside its section.
/// <see cref="TimestampResolution"/> is the raw <c>if_tsresol</c> byte (6 = µs default, 9 = ns, 7 = 100 ns; MSB set = 2^-n).
/// </summary>
public sealed record CaptureFileInterface(
    int Id,
    int SectionIndex,
    int LocalId,
    int LinkType,
    int SnapLength,
    byte TimestampResolution,
    long TimestampOffsetSeconds = 0,
    string? Name = null,
    string? Description = null,
    string? Filter = null)
{
    public LinkKind Link => LinkTypes.ToLinkKind(LinkType);
}

/// <summary>
/// One frame read from a file. <see cref="TimestampTicksUtc"/> uses the <see cref="DateTime.Ticks"/> epoch (like
/// <see cref="RawFrame"/>); it is the Unix epoch when <see cref="HasTimestamp"/> is false (PCAPNG Simple Packet Block).
/// <see cref="Comment"/> is the <c>opt_comment</c> value(s), joined with <c>\n</c> when a block has several (at most
/// <see cref="CaptureReadLimits.MaxCommentsPerBlock"/> / <see cref="CaptureReadLimits.MaxCommentBytesPerBlock"/>).
/// </summary>
public sealed record CaptureFileFrame(
    int InterfaceId,
    long TimestampTicksUtc,
    int OriginalLength,
    byte[] Data,
    string? Comment = null,
    bool HasTimestamp = true);

/// <summary>
/// Read limits (design §7 D8 and §9; hostile-file caps from the PT1.2 review). Defaults:
/// <list type="bullet">
/// <item><see cref="MaxFrames"/> 200,000 and <see cref="MaxBytes"/> 128 MiB follow D8 (<c>PacketCaptureSettings.MaxFrames</c> /
/// <c>FrameBudgetBytes</c>). <see cref="CaptureFileReader.ReadAll(Stream, CaptureReadLimits?, bool)"/> charges each frame its data
/// bytes plus 2 bytes per comment character (the in-memory UTF-16 size) and stops before the frame that would exceed either.</item>
/// <item><see cref="MaxBlockBytes"/> 16 MiB rejects absurd PCAPNG block or PCAP record lengths before allocating (corrupt input).</item>
/// <item><see cref="MaxSections"/> 1,024 Section Header Blocks and <see cref="MaxInterfaces"/> 65,536 Interface Description Blocks
/// per file (file-wide, across sections); one more is corrupt.</item>
/// <item><see cref="MaxMetadataBytes"/> 16 MiB for everything kept about sections and interfaces: 64 bytes per record plus 2 bytes
/// per character of their strings (names, descriptions, filters, OS, application, hardware, comments); going over is corrupt.</item>
/// <item><see cref="MaxCommentsPerBlock"/> 64 <c>opt_comment</c>s and <see cref="MaxCommentBytesPerBlock"/> 65,536 UTF-8 bytes of
/// comment text are kept per block; further comments (or one that would go over the byte cap) are ignored, not corrupt.</item>
/// </list>
/// Every value must be positive (<see cref="MaxBlockBytes"/> between 28, the smallest Section Header Block, and
/// <see cref="MaxBlockBytesLimit"/> = 256 MiB, so a caller cannot switch off the length cap with <see cref="int.MaxValue"/>);
/// the two comment caps may be 0.
/// </summary>
public sealed record CaptureReadLimits(
    int MaxFrames = 200_000,
    long MaxBytes = 134_217_728,
    int MaxBlockBytes = 16 * 1024 * 1024,
    int MaxSections = 1_024,
    int MaxInterfaces = 65_536,
    long MaxMetadataBytes = 16 * 1024 * 1024,
    int MaxCommentsPerBlock = 64,
    int MaxCommentBytesPerBlock = 65_536)
{
    /// <summary>Smallest legal <see cref="MaxBlockBytes"/>: a Section Header Block without options.</summary>
    public const int MinBlockBytes = 28;

    /// <summary>Largest legal <see cref="MaxBlockBytes"/> (256 MiB): above it the pre-allocation check stops rejecting absurd lengths.</summary>
    public const int MaxBlockBytesLimit = 256 * 1024 * 1024;

    public static CaptureReadLimits Default { get; } = new();

    public int MaxFrames { get; init => field = Positive(value, nameof(MaxFrames)); } = Positive(MaxFrames, nameof(MaxFrames));

    public long MaxBytes { get; init => field = Positive(value, nameof(MaxBytes)); } = Positive(MaxBytes, nameof(MaxBytes));

    public int MaxBlockBytes { get; init => field = InRange(value, MinBlockBytes, MaxBlockBytesLimit, nameof(MaxBlockBytes)); } = InRange(MaxBlockBytes, MinBlockBytes, MaxBlockBytesLimit, nameof(MaxBlockBytes));

    public int MaxSections { get; init => field = Positive(value, nameof(MaxSections)); } = Positive(MaxSections, nameof(MaxSections));

    public int MaxInterfaces { get; init => field = Positive(value, nameof(MaxInterfaces)); } = Positive(MaxInterfaces, nameof(MaxInterfaces));

    public long MaxMetadataBytes { get; init => field = Positive(value, nameof(MaxMetadataBytes)); } = Positive(MaxMetadataBytes, nameof(MaxMetadataBytes));

    public int MaxCommentsPerBlock { get; init => field = AtLeast(value, 0, nameof(MaxCommentsPerBlock)); } = AtLeast(MaxCommentsPerBlock, 0, nameof(MaxCommentsPerBlock));

    public int MaxCommentBytesPerBlock { get; init => field = AtLeast(value, 0, nameof(MaxCommentBytesPerBlock)); } = AtLeast(MaxCommentBytesPerBlock, 0, nameof(MaxCommentBytesPerBlock));

    private static T Positive<T>(T value, string name)
        where T : struct, INumber<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, name);
        return value;
    }

    private static int AtLeast(int value, int minimum, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, minimum, name);
        return value;
    }

    private static int InRange(int value, int minimum, int maximum, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, minimum, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, maximum, name);
        return value;
    }
}

/// <summary>
/// Result of <see cref="CaptureFileReader.ReadAll(Stream, CaptureReadLimits?, bool)"/>. A corrupt or truncated block after the
/// header does not throw: <see cref="Frames"/> holds everything before it and <see cref="Error"/> says where reading stopped.
/// <see cref="StoppedAtLimit"/> is true when the frame or byte budget cut the file short ("file truncated at frame N").
/// </summary>
public sealed record CaptureFileContent(
    CaptureFileFormat Format,
    IReadOnlyList<CaptureFileSection> Sections,
    IReadOnlyList<CaptureFileInterface> Interfaces,
    IReadOnlyList<CaptureFileFrame> Frames,
    bool StoppedAtLimit,
    CaptureFileException? Error);
