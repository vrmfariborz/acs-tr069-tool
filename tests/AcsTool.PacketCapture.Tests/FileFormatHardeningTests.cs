using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using AcsTool.PacketCapture.Backend;
using AcsTool.PacketCapture.Files;

namespace AcsTool.PacketCapture.Tests;

/// <summary>
/// PT1.2 review fixes (REVIEW_feat-packet-trace-PT1.2.md): hostile-input caps (M1, M2), writer frame-size checks (m1), sticky
/// reader errors (m2), the surviving mutants and extra edge cases (m3), pooled-buffer clearing (n2), stream ownership on
/// failure (n3), limit validation (n4), and Wireshark-made fixtures.
/// </summary>
public partial class FileFormatTests
{
    // ------------------------------------------------------------------ option / block builders

    private static byte[] Option(ushort code, ReadOnlySpan<byte> value)
    {
        var b = new byte[4 + ((value.Length + 3) & ~3)];
        BinaryPrimitives.WriteUInt16LittleEndian(b, code);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)value.Length);
        value.CopyTo(b.AsSpan(4));
        return b;
    }

    private static byte[] Comment(string text) => Option(1, Encoding.UTF8.GetBytes(text));

    private static readonly byte[] EndOfOpt = new byte[4];

    /// <summary>EPB on interface 0 with <paramref name="data"/> and the raw option bytes (caller adds opt_endofopt if wanted).</summary>
    private static byte[] EpbWithOptions(byte[] data, byte[] options)
    {
        var padded = (data.Length + 3) & ~3;
        var body = new byte[20 + padded + options.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), (uint)data.Length);
        data.CopyTo(body, 20);
        options.CopyTo(body, 20 + padded);
        return Block(6, body);
    }

    private static byte[] ShbWithOptions(byte[] options)
    {
        var body = new byte[16 + options.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, 0x1A2B3C4D);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(8), -1);
        options.CopyTo(body, 16);
        return Block(0x0A0D0D0A, body);
    }

    private static byte[] IdbWithOptions(byte[] options)
    {
        var body = new byte[8 + options.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, 1);
        options.CopyTo(body, 8);
        return Block(1, body);
    }

    private static byte[] Repeat(byte[] item, int count)
    {
        var b = new byte[item.Length * count];
        for (var i = 0; i < count; i++)
        {
            item.CopyTo(b, i * item.Length);
        }
        return b;
    }

    // ------------------------------------------------------------------ M1: comment joining is linear and capped

    [Fact]
    public void PcapngReader_400kEmptyComments_FastAndBounded()
    {
        // 400,000 empty opt_comment options in one EPB (1.6 MB): was 43 s and 149 GiB allocated (quadratic join).
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. EpbWithOptions([1, 2], [.. Repeat(Comment(""), 400_000), .. EndOfOpt])];

        var sw = Stopwatch.StartNew();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var c = ReadAll(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        sw.Stop();

        Assert.Null(c.Error);
        var f = Assert.Single(c.Frames);
        Assert.Equal(string.Join('\n', Enumerable.Repeat("", CaptureReadLimits.Default.MaxCommentsPerBlock)), f.Comment);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.True(allocated < 32L * 1024 * 1024, $"allocated {allocated:N0} bytes"); // input 1.6 MB; block body read once
    }

    [Fact]
    public void PcapngReader_ManyShbComments_FastAndCapped()
    {
        byte[] bytes = [.. ShbWithOptions([.. Repeat(Comment("s"), 200_000), .. EndOfOpt]), .. MinimalIdb(), .. Epb(0, [7])];
        var sw = Stopwatch.StartNew();
        var c = ReadAll(bytes);
        sw.Stop();

        Assert.Null(c.Error);
        Assert.Equal(string.Join('\n', Enumerable.Repeat("s", 64)), c.Sections[0].Comment);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public void PcapngReader_CommentsPerBlock_CappedByCount()
    {
        var options = Enumerable.Range(0, 100).SelectMany(i => Comment("c" + i)).Concat(EndOfOpt).ToArray();
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. EpbWithOptions([], options)];
        var f = Assert.Single(ReadAll(bytes, new CaptureReadLimits(MaxCommentsPerBlock: 3)).Frames);
        Assert.Equal("c0\nc1\nc2", f.Comment);
    }

    [Fact]
    public void PcapngReader_CommentsPerBlock_CappedByBytes()
    {
        // Default cap 65,536 UTF-8 bytes: the first 40,000-byte comment fits, the next two would exceed it and are ignored.
        byte[] options = [.. Comment(new string('a', 40_000)), .. Comment(new string('b', 40_000)), .. Comment("c"), .. EndOfOpt];
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. EpbWithOptions([], options)];
        var f = Assert.Single(ReadAll(bytes).Frames);
        Assert.Equal(new string('a', 40_000) + "\nc", f.Comment);
    }

    // ------------------------------------------------------------------ M2: budget covers comments, interfaces, sections, metadata

    [Fact]
    public void ReadAll_CommentBytesCountTowardMaxBytes()
    {
        // Comment-only frames (0 data bytes) used to cost nothing. Each costs 2 × 1,000 chars (UTF-16) = 2,000 bytes here.
        var epb = EpbWithOptions([], [.. Comment(new string('x', 1_000)), .. EndOfOpt]);
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. Repeat(epb, 10)];
        var c = ReadAll(bytes, new CaptureReadLimits(MaxBytes: 5_000));
        Assert.Equal(2, c.Frames.Count);
        Assert.True(c.StoppedAtLimit);
        Assert.Null(c.Error);
    }

    [Fact]
    public void ReadAll_FrameCostIsDataPlusCommentChars() =>
        Assert.Equal(10 + (2 * 3), CaptureFileReader.FrameCost(new CaptureFileFrame(0, 0, 10, new byte[10], "abc")));

    [Fact]
    public void PcapngReader_InterfaceCap_IsCorrupt()
    {
        var shb = MinimalShb();
        var idb = MinimalIdb();
        byte[] bytes = [.. shb, .. Repeat(idb, 4), .. Epb(0, [1])];
        var c = ReadAll(bytes, new CaptureReadLimits(MaxInterfaces: 3));
        Assert.Equal(3, c.Interfaces.Count);
        Assert.Empty(c.Frames);
        Assert.Equal(shb.Length + (3 * idb.Length), c.Error!.Offset);
        Assert.Contains("interfaces", c.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PcapngReader_SectionCap_IsCorrupt()
    {
        var shb = MinimalShb();
        byte[] bytes = [.. shb, .. MinimalIdb(), .. Epb(0, [1]), .. shb, .. shb, .. MinimalIdb(), .. Epb(0, [2])];
        var c = ReadAll(bytes, new CaptureReadLimits(MaxSections: 2));
        Assert.Equal(2, c.Sections.Count);
        Assert.Single(c.Frames);
        Assert.Contains("sections", c.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PcapngReader_InterfacesAcrossSections_CountTowardTheFileWideCap()
    {
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. MinimalIdb(), .. MinimalShb(), .. MinimalIdb()];
        var c = ReadAll(bytes, new CaptureReadLimits(MaxInterfaces: 2));
        Assert.Equal(2, c.Interfaces.Count);
        Assert.NotNull(c.Error);
    }

    [Fact]
    public void PcapngReader_MetadataBudget_IsCorrupt()
    {
        // Three IDBs with a 1,000-char if_name: each costs 64 + 2 × 1,000 bytes; the budget below holds the SHB and one IDB.
        var idb = IdbWithOptions([.. Option(2, Encoding.UTF8.GetBytes(new string('n', 1_000))), .. EndOfOpt]);
        var shb = MinimalShb();
        byte[] bytes = [.. shb, .. idb, .. idb, .. idb];
        var c = ReadAll(bytes, new CaptureReadLimits(MaxMetadataBytes: 3_000));
        Assert.Single(c.Interfaces);
        Assert.Equal(shb.Length + idb.Length, c.Error!.Offset);
        Assert.Contains("metadata", c.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureReadLimits_DefaultsAreDocumented()
    {
        var d = CaptureReadLimits.Default;
        Assert.Equal(200_000, d.MaxFrames);
        Assert.Equal(128L * 1024 * 1024, d.MaxBytes);
        Assert.Equal(16 * 1024 * 1024, d.MaxBlockBytes);
        Assert.Equal(1_024, d.MaxSections);
        Assert.Equal(65_536, d.MaxInterfaces);
        Assert.Equal(16 * 1024 * 1024, d.MaxMetadataBytes);
        Assert.Equal(64, d.MaxCommentsPerBlock);
        Assert.Equal(65_536, d.MaxCommentBytesPerBlock);
    }

    // ------------------------------------------------------------------ n4: limits are validated

    [Fact]
    public void CaptureReadLimits_RejectsOutOfRangeValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxBlockBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxBlockBytes: 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxFrames: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxBytes: -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxSections: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxInterfaces: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxMetadataBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxCommentsPerBlock: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxCommentBytesPerBlock: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureReadLimits.Default with { MaxBlockBytes = -1 });
        Assert.Equal(0, new CaptureReadLimits(MaxCommentsPerBlock: 0).MaxCommentsPerBlock); // 0 = drop comments
    }

    // ------------------------------------------------------------------ PT1.2 re-review r1-n2: MaxBlockBytes has an upper bound

    [Fact]
    public void CaptureReadLimits_MaxBlockBytes_HasUpperBound()
    {
        Assert.Equal(256 * 1024 * 1024, CaptureReadLimits.MaxBlockBytesLimit);
        Assert.Equal(CaptureReadLimits.MaxBlockBytesLimit, new CaptureReadLimits(MaxBlockBytes: CaptureReadLimits.MaxBlockBytesLimit).MaxBlockBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxBlockBytes: CaptureReadLimits.MaxBlockBytesLimit + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureReadLimits(MaxBlockBytes: int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureReadLimits.Default with { MaxBlockBytes = int.MaxValue });
    }

    // ------------------------------------------------------------------ m1: writers reject oversized frames

    [Fact]
    public void PcapWriter_RejectsFramesOverSnapLengthOrMaximum()
    {
        using var ms = new MemoryStream();
        using (var w = new PcapWriter(ms, LinkTypes.Ethernet, snapLength: 10))
        {
            w.WritePacket(GoldenTicks, 10, new byte[10]);
            Assert.Throws<ArgumentOutOfRangeException>(() => w.WritePacket(GoldenTicks, 11, new byte[11]));
            Assert.Equal(1, w.FramesWritten);
        }
        using var ms2 = new MemoryStream();
        using var unlimited = new PcapWriter(ms2, LinkTypes.Ethernet, snapLength: 0);
        unlimited.WritePacket(GoldenTicks, PcapngBlocks.MaxPacketBytes, new byte[PcapngBlocks.MaxPacketBytes]);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            unlimited.WritePacket(GoldenTicks, PcapngBlocks.MaxPacketBytes + 1, new byte[PcapngBlocks.MaxPacketBytes + 1]));
        Assert.Equal(1, unlimited.FramesWritten);
    }

    [Fact]
    public void PcapngWriter_RejectsFramesOverSnapLengthOrMaximum()
    {
        using var ms = new MemoryStream();
        using var w = new PcapngWriter(ms);
        w.AddInterface(new PcapngInterface(LinkTypes.Ethernet, SnapLength: 10));
        w.AddInterface(new PcapngInterface(LinkTypes.Ethernet, SnapLength: 0));
        w.WritePacket(0, GoldenTicks, 10, new byte[10]);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.WritePacket(0, GoldenTicks, 11, new byte[11]));
        w.WritePacket(1, GoldenTicks, PcapngBlocks.MaxPacketBytes, new byte[PcapngBlocks.MaxPacketBytes]);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            w.WritePacket(1, GoldenTicks, PcapngBlocks.MaxPacketBytes + 1, new byte[PcapngBlocks.MaxPacketBytes + 1]));
        Assert.Equal(2, w.FramesWritten);
    }

    // ------------------------------------------------------------------ m2: errors are sticky

    [Fact]
    public void PcapngReader_ErrorIsSticky()
    {
        // A block whose trailer is wrong, followed by a valid EPB: later calls must not resume inside the bad block.
        var bad = Epb(0, Payload(40, 1));
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(bad.Length - 4), 12);
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. Epb(0, [1]), .. bad, .. Epb(0, [2]), .. Epb(0, [3])];
        using var reader = CaptureFileReader.Open(new MemoryStream(bytes));
        Assert.True(reader.TryReadNext(out _));
        var first = Assert.Throws<CaptureFileException>(() => reader.TryReadNext(out _));
        var position = reader.Position;
        for (var i = 0; i < 3; i++)
        {
            var again = Assert.Throws<CaptureFileException>(() => reader.TryReadNext(out _));
            Assert.Same(first, again);
            Assert.Equal(position, reader.Position);
        }
    }

    [Fact]
    public void PcapReader_ErrorIsSticky()
    {
        var bytes = Fixture("us-le.pcap");
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24 + 76 + 8), 0x7FFF_FFFF); // second record incl_len
        using var reader = CaptureFileReader.Open(new MemoryStream(bytes));
        Assert.True(reader.TryReadNext(out _));
        var first = Assert.Throws<CaptureFileException>(() => reader.TryReadNext(out _));
        Assert.Same(first, Assert.Throws<CaptureFileException>(() => reader.TryReadNext(out _)));
        Assert.Equal(24 + 76, first.Offset);
    }

    // ------------------------------------------------------------------ m3: surviving mutants and option edge cases

    [Fact]
    public void PcapngReader_DataAfterEndOfOptions_IsIgnored()
    {
        byte[] bytes = [.. MinimalShb(), .. MinimalIdb(), .. EpbWithOptions([5], [.. Comment("kept"), .. EndOfOpt, .. Comment("after end")])];
        var c = ReadAll(bytes);
        Assert.Null(c.Error);
        Assert.Equal("kept", Assert.Single(c.Frames).Comment);
    }

    [Fact]
    public void PcapngReader_IdbDataAfterEndOfOptions_IsIgnored()
    {
        var idb = IdbWithOptions([.. Option(2, "eth0"u8), .. EndOfOpt, .. Option(2, "ghost"u8), .. Option(9, [60])]);
        var c = ReadAll([.. MinimalShb(), .. idb]);
        Assert.Null(c.Error); // tsresol 60 would be corrupt if it were parsed
        Assert.Equal("eth0", Assert.Single(c.Interfaces).Name);
    }

    [Fact]
    public void PcapngReader_UnknownOptionCodes_AreSkipped()
    {
        // 0x7123 is unassigned; 2988/2989 are custom options. Odd lengths exercise the padding.
        byte[] epbOptions = [.. Option(0x7123, "abc"u8), .. Option(2988, "\0\0\0\0zz"u8), .. Comment("ok"), .. Option(0x7FFF, []), .. EndOfOpt];
        var idb = IdbWithOptions([.. Option(0x4242, "xyzzy"u8), .. Option(2, "eth9"u8), .. EndOfOpt]);
        var shb = ShbWithOptions([.. Option(0x5151, "?"u8), .. Option(4, "appl"u8), .. EndOfOpt]);
        var c = ReadAll([.. shb, .. idb, .. EpbWithOptions([1, 2, 3], epbOptions)]);
        Assert.Null(c.Error);
        Assert.Equal("appl", c.Sections[0].UserApplication);
        Assert.Equal("eth9", c.Interfaces[0].Name);
        var f = Assert.Single(c.Frames);
        Assert.Equal("ok", f.Comment);
        Assert.Equal(new byte[] { 1, 2, 3 }, f.Data);
    }

    [Theory]
    [InlineData(0x1000_0001u)] // 'f' bit (FCS length present) with FCS length 0
    [InlineData(0x4400_0001u)] // FCS length 4 (bits 28-31) + 'f' bit (bit 26)
    [InlineData(0x0001_0001u)] // reserved bits 16-25 set
    public void PcapReader_LinkTypeIgnoresFcsAndReservedBits(uint field)
    {
        var bytes = Fixture("us-le.pcap");
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), field);
        var c = ReadAll(bytes);
        Assert.Null(c.Error);
        Assert.Equal(1, c.Interfaces[0].LinkType);
        Assert.Equal(LinkKind.Ethernet, c.Interfaces[0].Link);
    }

    // ------------------------------------------------------------------ hostile inputs

    [Fact]
    public void PcapngReader_HugeLengthClaimThenEof_IsTruncatedNotOom()
    {
        var head = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(head, 6);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), 16 * 1024 * 1024);
        var shb = MinimalShb();
        var c = ReadAll([.. shb, .. MinimalIdb(), .. head, 0, 0, 0, 0]);
        Assert.Equal(shb.Length + MinimalIdb().Length, c.Error!.Offset);
        Assert.Contains("truncated", c.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PcapngReader_IdbFlood_StopsAtDefaultCap()
    {
        var idb = MinimalIdb();
        var c = ReadAll([.. MinimalShb(), .. Repeat(idb, CaptureReadLimits.Default.MaxInterfaces + 10)]);
        Assert.Equal(CaptureReadLimits.Default.MaxInterfaces, c.Interfaces.Count);
        Assert.NotNull(c.Error);
    }

    [Fact]
    public void PcapngReader_ShbFlood_StopsAtDefaultCap()
    {
        var c = ReadAll(Repeat(MinimalShb(), CaptureReadLimits.Default.MaxSections + 10));
        Assert.Equal(CaptureReadLimits.Default.MaxSections, c.Sections.Count);
        Assert.NotNull(c.Error);
    }

    [Fact]
    public void Readers_RandomMutations_OnlyThrowCaptureFileException()
    {
        // A small seeded version of ReviewerBot's 564k-case fuzz run: corrupt any field, never anything but CaptureFileException.
        var rnd = new Random(20261111);
        uint[] interesting = [0, 8, 12, 28, 0x00FF_FFFC, 0x7FFF_FFFF, 0xFFFF_FFFF, 0x0A0D0D0A, 0x1A2B3C4D, 0x4D3C2B1A, 1, 6];
        foreach (var name in new[] { "multi-section.pcapng", "golden-writer.pcapng", "ws-merged.pcapng", "ns-be.pcap", "us-le.pcap" })
        {
            var original = Fixture(name);
            for (var i = 0; i < 600; i++)
            {
                var bytes = (byte[])original.Clone();
                var at = rnd.Next(bytes.Length);
                switch (rnd.Next(4))
                {
                    case 0:
                        bytes[at] ^= (byte)(1 << rnd.Next(8));
                        break;
                    case 1:
                        bytes[at] = (byte)rnd.Next(256);
                        break;
                    case 2 when at + 4 <= bytes.Length:
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), interesting[rnd.Next(interesting.Length)]);
                        break;
                    default:
                        bytes = bytes[..at];
                        break;
                }
                try
                {
                    var c = ReadAll(bytes);
                    Assert.True(c.Error is null || c.Error.Offset <= bytes.Length, $"{name} #{i}: offset {c.Error?.Offset}");
                }
                catch (CaptureFileException)
                {
                    // header unusable: fine
                }
            }
        }
    }

    // ------------------------------------------------------------------ n2: pooled writer buffers are cleared

    [Fact]
    public void PcapngWriter_ReturnsPooledBuffersCleared()
    {
        // The pool hands the same array back to this thread; it must not still hold the packet bytes.
        var secret = Encoding.ASCII.GetBytes("Authorization: Basic c2VjcmV0OnNlY3JldA== " + Guid.NewGuid().ToString("N"));
        using var ms = new MemoryStream();
        using var w = new PcapngWriter(ms);
        w.AddInterface(new PcapngInterface(LinkTypes.Ethernet));
        w.WritePacket(0, GoldenTicks, secret.Length, secret);

        var length = PcapngBlocks.BlockOverhead + 20 + ((secret.Length + 3) & ~3);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Assert.Equal(-1, rented.AsSpan().IndexOf(secret));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // ------------------------------------------------------------------ n3: streams disposed on any open failure

    private sealed class FailingStream(bool failRead, bool failWrite) : MemoryStream
    {
        public bool Disposed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => failRead ? throw new IOException("read failed") : base.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => failRead ? throw new IOException("read failed") : base.Read(buffer);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (failWrite)
            {
                throw new IOException("write failed");
            }
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (failWrite)
            {
                throw new IOException("write failed");
            }
            base.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void Open_IoErrorBeforeHandOff_DisposesStreamUnlessLeaveOpen()
    {
        var s = new FailingStream(failRead: true, failWrite: false);
        Assert.Throws<IOException>(() => CaptureFileReader.Open(s));
        Assert.True(s.Disposed);

        using var kept = new FailingStream(failRead: true, failWrite: false);
        Assert.Throws<IOException>(() => CaptureFileReader.Open(kept, leaveOpen: true));
        Assert.False(kept.Disposed);
    }

    [Fact]
    public void Writers_HeaderWriteFailure_DisposesStreamUnlessLeaveOpen()
    {
        var a = new FailingStream(failRead: false, failWrite: true);
        Assert.Throws<IOException>(() => new PcapngWriter(a));
        Assert.True(a.Disposed);

        var b = new FailingStream(failRead: false, failWrite: true);
        Assert.Throws<IOException>(() => new PcapWriter(b, LinkTypes.Ethernet));
        Assert.True(b.Disposed);

        using var c = new FailingStream(failRead: false, failWrite: true);
        Assert.Throws<IOException>(() => new PcapngWriter(c, leaveOpen: true));
        Assert.False(c.Disposed);
    }

    // ------------------------------------------------------------------ PT1.2 re-review r1-n7: PcapngWriter constructor guards Dispose

    private sealed class WriteAndDisposeFailingStream : MemoryStream
    {
        public bool DisposeAttempted { get; private set; }

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write failed");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("write failed");

        protected override void Dispose(bool disposing)
        {
            DisposeAttempted = true;
            base.Dispose(disposing);
            throw new IOException("dispose failed");
        }
    }

    [Fact]
    public void Writers_HeaderWriteFailure_KeepsOriginalError_WhenDisposeThrows()
    {
        var a = new WriteAndDisposeFailingStream();
        var ex = Assert.Throws<IOException>(() => new PcapngWriter(a));
        Assert.Equal("write failed", ex.Message);
        Assert.True(a.DisposeAttempted);

        var b = new WriteAndDisposeFailingStream();
        ex = Assert.Throws<IOException>(() => new PcapWriter(b, LinkTypes.Ethernet));
        Assert.Equal("write failed", ex.Message);
        Assert.True(b.DisposeAttempted);
    }

    // ------------------------------------------------------------------ Wireshark-made fixtures (editcap/mergecap 4.4.18)
    // Provenance: made by ReviewerBot in its PT1.2 review with Wireshark 4.4.18 editcap/mergecap from this repo's synthetic/scapy
    // fixtures (clone /tmp/rv-pt12). The pcapng files embed "Editcap (Wireshark) 4.4.18" / "Mergecap (Wireshark) 4.4.18" and the
    // merged file names its inputs under /tmp/rv-pt12. ws-nsec.pcap / ws-usec.pcap have no tool string; they equal
    // scapy-ns.pcap / scapy-us.pcap except snap length 262,144 instead of 65,535 (editcap's output). See IMPLEMENTATION_NOTES.

    /// <summary>
    /// Expected values from <c>tshark -T fields -e frame.interface_id -e frame.time_epoch -e frame.cap_len -e frame.len
    /// -e frame.comment</c> (Wireshark 4.4.18): interface, seconds, nanoseconds, captured, original, comment.
    /// </summary>
    public static TheoryData<string, CaptureFileFormat, int, string> WiresharkFixtures => new()
    {
        { "ws-comments.pcapng", CaptureFileFormat.Pcapng, 1,
            "0 1762000000 500000000 71 71 ws comment|0 1762000001 500000000 71 71 c2b|0 1762000002 500000000 71 71" },
        { "ws-dsb.pcapng", CaptureFileFormat.Pcapng, 1,
            "0 1762000000 500000000 71 71 ws comment|0 1762000001 500000000 71 71 c2b|0 1762000002 500000000 71 71" },
        { "ws-from-ns.pcapng", CaptureFileFormat.Pcapng, 1,
            "0 1762000000 123456789 60 60|0 1762000001 999999999 54 1514|0 1762000002 000000005 1 1" },
        { "ws-merged.pcapng", CaptureFileFormat.Pcapng, 2,
            "0 1762000000 123456000 60 60|1 1762000000 500000000 71 71|1 1762000001 500000000 71 71 scapy comment|" +
            "0 1762000001 999999000 54 1514|0 1762000002 000000000 1 1|1 1762000002 500000000 71 71" },
        { "ws-nsec.pcap", CaptureFileFormat.Pcap, 1,
            "0 1762000000 500000000 71 71|0 1762000001 500000000 71 71|0 1762000002 500000000 71 71" },
        { "ws-usec.pcap", CaptureFileFormat.Pcap, 1,
            "0 1762000000 500000000 71 71|0 1762000001 500000000 71 71|0 1762000002 500000000 71 71" },
    };

    [Theory]
    [MemberData(nameof(WiresharkFixtures))]
    public void Readers_MatchTshark_OnWiresharkMadeFiles(string name, CaptureFileFormat format, int interfaces, string expected)
    {
        var c = ReadAll(Fixture(name));
        Assert.Null(c.Error);
        Assert.Equal(format, c.Format);
        Assert.Equal(interfaces, c.Interfaces.Count);
        Assert.All(c.Interfaces, i => Assert.Equal(LinkKind.Ethernet, i.Link));
        var rows = expected.Split('|');
        Assert.Equal(rows.Length, c.Frames.Count);
        for (var i = 0; i < rows.Length; i++)
        {
            var p = rows[i].Split(' ', 6);
            var f = c.Frames[i];
            var ticks = Epoch + (long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) * Sec)
                + ((long.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture) + 50) / 100);
            Assert.Equal(int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), f.InterfaceId);
            Assert.Equal(ticks, f.TimestampTicksUtc);
            Assert.Equal(int.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture), f.Data.Length);
            Assert.Equal(int.Parse(p[4], System.Globalization.CultureInfo.InvariantCulture), f.OriginalLength);
            Assert.Equal(p.Length > 5 ? p[5] : null, f.Comment);
            Assert.True(f.HasTimestamp);
        }
    }
}

public class ReaderAllocationTests
{
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private const int Big = 256 * 1024 * 1024;

    private static byte[] TinyPcapngClaimingBigShb()
    {
        var b = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x0A0D0D0A);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), Big);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 0x1A2B3C4D);
        return b;
    }

    private static byte[] TinyPcapngClaimingBigBlock()
    {
        // Valid SHB (28 bytes) + IDB (20 bytes), then an EPB header claiming 256 MiB with no body.
        var b = new List<byte>();
        b.AddRange(Block(0x0A0D0D0A, [0x4D, 0x3C, 0x2B, 0x1A, 1, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]));
        b.AddRange(Block(1, [1, 0, 0, 0, 0xFF, 0xFF, 0, 0]));
        var epb = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(epb, 6);
        BinaryPrimitives.WriteUInt32LittleEndian(epb.AsSpan(4), Big);
        b.AddRange(epb);
        return [.. b];
    }

    private static byte[] Block(uint type, byte[] body)
    {
        var len = 12 + body.Length;
        var b = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(b, type);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)len);
        body.CopyTo(b, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(len - 4), (uint)len);
        return b;
    }

    private static byte[] TinyPcapClaimingBigRecord()
    {
        var b = new byte[24 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0xA1B2C3D4);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), 65535);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24 + 8), Big);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24 + 12), Big);
        return b;
    }

    public static TheoryData<string, bool> Cases => new()
    {
        { "pcapng-shb", true },
        { "pcapng-shb", false },
        { "pcapng-epb", true },
        { "pcapng-epb", false },
        { "pcap", true },
        { "pcap", false },
    };

    // PT1.3 review n7: a tiny truncated file that claims a 256 MiB block must not allocate 256 MiB before reporting Truncated.
    [Theory]
    [MemberData(nameof(Cases))]
    public void Readers_TinyFileClaimingHugeBlock_DoesNotAllocateClaimedSize(string kind, bool seekable)
    {
        var bytes = kind switch
        {
            "pcapng-shb" => TinyPcapngClaimingBigShb(),
            "pcapng-epb" => TinyPcapngClaimingBigBlock(),
            _ => TinyPcapClaimingBigRecord(),
        };
        var limits = new CaptureReadLimits(MaxBlockBytes: Big);
        Stream stream = seekable ? new MemoryStream(bytes) : new NonSeekableStream(bytes);

        string? error = null;
        var before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            error = CaptureFileReader.ReadAll(stream, limits).Error?.Message;
        }
        catch (CaptureFileException ex)
        {
            error = ex.Message; // an unusable file header throws instead of returning a partial result
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(error);
        Assert.Contains("runcated", error, StringComparison.Ordinal);
        Assert.True(allocated < 4L * 1024 * 1024, $"{kind} seekable={seekable}: allocated {allocated:N0} bytes");
    }
}
