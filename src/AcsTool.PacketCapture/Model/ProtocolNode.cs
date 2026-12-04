namespace AcsTool.PacketCapture.Model;

/// <summary>
/// One row of the protocol tree (design §6.1). <see cref="Offset"/> and <see cref="Length"/> are byte ranges in the frame
/// (for the hex highlight). Children lie inside their parent and do not overlap each other.
/// </summary>
public sealed record ProtocolNode(string Text, int Offset, int Length, IReadOnlyList<ProtocolNode> Children)
{
    public static ProtocolNode Leaf(string text, int offset, int length) => new(text, offset, length, []);
}
