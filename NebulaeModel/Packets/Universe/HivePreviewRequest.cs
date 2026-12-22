using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Universe;

[PacketId((ushort)220)]
internal sealed class HivePreviewRequest
{
    // Zero closes this connection's previous star preview.
    [WireOrder(0)] public int StarId { get; set; }
    [WireOrder(1)] public int TargetEnemyId { get; set; }
}
