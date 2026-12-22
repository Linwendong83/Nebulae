#region

using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Logistics;
using NebulaeWorld;

#endregion

/*
 * If client knows the planets factory we call the removal there, if not we call it on the gStationPool if possible
 */
namespace NebulaeNetwork.PacketProcessors.Logistics;
internal class ILSRemoveStationComponentProcessor : PacketProcessor<ILSRemoveStationComponent>
{
    protected override void ProcessPacket(ILSRemoveStationComponent packet, NebulaeConnection conn)
    {
        var pData = GameMain.galaxy.PlanetById(packet.PlanetId);
        if (pData?.factory?.transport != null && packet.StationId > 0 && packet.StationId < pData.factory.transport.stationPool.Length)
        {
            var station = pData.factory.transport.stationPool[packet.StationId];
            if (station != null && station.id == packet.StationId)
            {
                // Defense-in-depth: if an entity still points to this station (for instance after a
                // quarantined death packet), detach entity.stationId before Reset() nulls storage so
                // _miner_parallel and ApplyEntityDisconnection cannot dereference null arrays.
                var entityId = station.entityId;
                if (entityId > 0 && pData.factory.entityPool != null && entityId < pData.factory.entityPool.Length &&
                    pData.factory.entityPool[entityId].stationId == packet.StationId)
                {
                    pData.factory.entityPool[entityId].stationId = 0;
                }
                using (Multiplayer.Session.Ships.PatchLockILS.On())
                {
                    pData.factory.transport.RemoveStationComponent(packet.StationId);
                }
                return;
            }
        }

        var gStationPool = GameMain.data.galacticTransport.stationPool;
        if (packet.StationGId <= 0 || packet.StationGId >= gStationPool.Length)
        {
            return;
        }
        using (Multiplayer.Session.Ships.PatchLockILS.On())
        {
            GameMain.data.galacticTransport.RemoveStationComponent(packet.StationGId);
        }
    }
}
