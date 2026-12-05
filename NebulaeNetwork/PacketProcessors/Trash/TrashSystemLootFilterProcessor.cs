#region

using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Trash;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Trash;
internal class TrashSystemLootFilterProcessor : PacketProcessor<TrashSystemLootFilterPacket>
{
    protected override void ProcessPacket(TrashSystemLootFilterPacket packet, NebulaeConnection conn)
    {
        if (!TrashSystemLootFilterPacket.TryApply(GameMain.data?.trashSystem, packet.EnemyDropBansData))
        {
            return;
        }

        if (IsHost)
        {
            Multiplayer.Session.Network.SendPacketExclude(packet, conn);
        }
    }
}
