namespace NebulaeModel.Networking;

internal static class RealtimePacketBatch
{
    /// <summary>Star id that no player can hold, so a transport batch is never fanned out.</summary>
    internal const int UnroutableStarId = int.MinValue;

    // The old StarBroadcastPacket-based combining was replaced by the pure NBLE transport batch
    // (PacketCompression.WrapBatch) driven by OrderedSendQueue; StarBroadcastPacket itself remains
    // only as the routed fan-out envelope.
}
