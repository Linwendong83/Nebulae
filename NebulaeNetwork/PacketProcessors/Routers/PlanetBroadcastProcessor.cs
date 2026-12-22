#region

using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Routers;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Routers;
internal class PlanetBroadcastProcessor : PacketProcessor<PlanetBroadcastPacket>
{
    protected override void ProcessPacket(PlanetBroadcastPacket packet, NebulaeConnection conn)
    {
        // Validate the envelope before cloning anything: an oversized packet must be dropped
        // without allocating a matching array first.
        var source = packet.PacketObjects;
        if (source == null || source.Length == 0 || source.Length > PlanetBroadcastPacket.MaxPacketObjects)
        {
            NebulaeModel.Logger.Log.Warn(
                $"Dropping planet envelope with {source?.Length ?? 0} inner packets.");
            return;
        }
        // Only the outer array is shared by SubscribeReusable. The inner blobs were allocated by
        // GetBytesWithLength for this packet and are never reused, so a shallow outer copy is
        // enough and avoids cloning every payload.
        var owned = (byte[][])source.Clone();
        var envelope = new PlanetBroadcastPacket(owned, packet.PlanetId);
        //Forward packet data to be processed
        var packetObjects = envelope.PacketObjects;
        foreach (var packetObject in packetObjects)
        {
            if (packetObject == null || packetObject.Length == 0)
            {
                continue;
            }
            ((NebulaeModel.Networking.Serialization.NebulaeNetPacketProcessor)Multiplayer.Session.Network.PacketProcessor)
                .DispatchInline(packetObject, conn);
        }
        if (IsHost && ((NebulaeModel.Networking.Serialization.NebulaeNetPacketProcessor)Multiplayer.Session.Network.PacketProcessor).DispatchDepth <= 1)
            Multiplayer.Session.Server.SendToMatching(envelope, p =>
                p.Data.LocalPlanetId == envelope.PlanetId && !p.Connection.Equals(conn));
    }
}
