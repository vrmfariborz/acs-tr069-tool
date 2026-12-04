namespace AcsTool.PacketCapture.Decode;

/// <summary>
/// Bases for Wireshark-style relative TCP sequence/acknowledgment numbers of one segment: relative = raw − base (mod 2^32).
/// <see cref="SequenceBase"/> belongs to the segment's own direction, <see cref="AcknowledgmentBase"/> to the opposite one.
/// The TCP stream tracker (PT1.4) computes them; until then callers may pass null to show raw numbers only.
/// </summary>
public readonly record struct TcpRelativeBases(uint SequenceBase, uint AcknowledgmentBase)
{
    /// <summary>
    /// Wireshark's base for the first segment seen in a direction: a SYN gives relative sequence 0 (base = seq); any other
    /// first segment gives relative sequence 1 (base = seq − 1).
    /// </summary>
    public static uint BaseForFirstSegment(uint sequenceNumber, bool syn) => syn ? sequenceNumber : unchecked(sequenceNumber - 1);

    public uint RelativeSequence(uint sequenceNumber) => unchecked(sequenceNumber - SequenceBase);

    public uint RelativeAcknowledgment(uint acknowledgmentNumber) => unchecked(acknowledgmentNumber - AcknowledgmentBase);
}
