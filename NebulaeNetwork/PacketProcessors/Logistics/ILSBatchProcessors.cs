using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Logistics;
using NebulaeWorld;

namespace NebulaeNetwork.PacketProcessors.Logistics;

internal sealed class StarmapSubscriptionProcessor : PacketProcessor<StarmapSubscriptionPacket>
{
    protected override void ProcessPacket(StarmapSubscriptionPacket packet, NebulaeConnection conn)
    {
        if (IsClient) return;
        Multiplayer.Session.Ships.SetStarmapOpen(conn, packet.Open);
    }
}

internal sealed class ILSShipLifecycleBatchProcessor : PacketProcessor<ILSShipLifecycleBatchPacket>
{
    protected override void ProcessPacket(ILSShipLifecycleBatchPacket packet, NebulaeConnection conn)
    {
        if (IsHost || packet.Data == null) return;
        var items = ILSShipLifecycleBatchPacket.Decode(packet.Data);
        for (var i = 0; i < items.Count; i++)
            Multiplayer.Session.Ships.ReceiveLifecycle(items[i]);
    }
}

internal sealed class ILSStorageCommitBatchProcessor : PacketProcessor<ILSStorageCommitBatchPacket>
{
    protected override void ProcessPacket(ILSStorageCommitBatchPacket packet, NebulaeConnection conn)
    {
        if (IsHost || packet.Data == null) return;
        ILSStorageCommitBatchPacket.Decode(packet.Data, out var commits, out var warpers);
        for (var i = 0; i < commits.Count; i++)
            Multiplayer.Session.Ships.ReceiveStorage(commits[i]);
        var pool = GameMain.data?.galacticTransport?.stationPool;
        if (pool == null) return;
        for (var i = 0; i < warpers.Count; i++)
        {
            var w = warpers[i];
            if (w.GId <= 0 || w.GId >= pool.Length) continue;
            var station = pool[w.GId];
            if (station == null || station.gid != w.GId || station.planetId != w.PlanetId) continue;
            station.energy = w.Energy;
            station.warperCount = w.WarperCount;
            station.warpEnableDist = w.WarpDist;
        }
    }
}
