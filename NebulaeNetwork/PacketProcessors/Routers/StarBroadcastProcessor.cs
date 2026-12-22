#region

using NebulaeModel.Logger;
using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Routers;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Routers;
internal class StarBroadcastProcessor : PacketProcessor<StarBroadcastPacket>
{
    protected override void ProcessPacket(StarBroadcastPacket packet, NebulaeConnection conn)
    {
        // Validate the envelope before cloning anything: an oversized packet must be dropped
        // without allocating a matching array first.
        var source = packet.PacketObjects;
        if (source == null || source.Length == 0 || source.Length > StarBroadcastPacket.MaxPacketObjects)
        {
            Log.Warn($"Dropping star envelope with {source?.Length ?? 0} inner packets.");
            return;
        }
        // Only the outer array is shared by SubscribeReusable. The inner blobs were allocated by
        // GetBytesWithLength for this packet and are never reused, so a shallow outer copy is
        // enough and avoids cloning every payload.
        var owned = (byte[][])source.Clone();
        var envelope = new StarBroadcastPacket(owned, packet.StarId);
        // Apply the children in order before forwarding the committed operation. Requeueing
        // them could let a later snapshot include the wrong side of this change.
        ForwardInnerPackets(envelope.PacketObjects, conn);
        //Forward packet to other users if we're the host. A transport batch carries
        //RealtimePacketBatch.UnroutableStarId: the host already applied it and nobody may receive it.
        //Every other scope, including "no star" (-1), keeps the vanilla forwarding behaviour.
        if (envelope.StarId != RealtimePacketBatch.UnroutableStarId && IsHost && ((NebulaeModel.Networking.Serialization.NebulaeNetPacketProcessor)Multiplayer.Session.Network.PacketProcessor).DispatchDepth <= 1)
            Multiplayer.Session.Server.SendToMatching(envelope, p =>
                p.Data.LocalStarId == envelope.StarId &&
                !p.Connection.Equals(conn)
            );

    }

    /// <summary>
    ///     Re-enqueue every blob an envelope carried. The count is bounded by the packet itself, so a
    ///     peer cannot make the host allocate or loop past the envelope ceiling.
    /// </summary>
    private static void ForwardInnerPackets(byte[][] packetObjects, NebulaeConnection conn)
    {
        if (packetObjects == null || packetObjects.Length == 0 || packetObjects.Length > StarBroadcastPacket.MaxPacketObjects)
        {
            Log.Warn($"Dropping star envelope with {packetObjects?.Length ?? 0} inner packets.");
            return;
        }
        foreach (var packetObject in packetObjects)
        {
            if (packetObject == null || packetObject.Length == 0)
            {
                continue;
            }
            ((NebulaeModel.Networking.Serialization.NebulaeNetPacketProcessor)Multiplayer.Session.Network.PacketProcessor)
                .DispatchInline(packetObject, conn);
        }
    }
}
