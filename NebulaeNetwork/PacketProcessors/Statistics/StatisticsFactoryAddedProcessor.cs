using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Statistics;
using NebulaeWorld;

namespace NebulaeNetwork.PacketProcessors.Statistics;

internal sealed class StatisticsFactoryAddedProcessor : PacketProcessor<StatisticsFactoryAddedPacket>
{
    protected override void ProcessPacket(StatisticsFactoryAddedPacket packet, NebulaeConnection conn)
    {
        if (IsHost) return;
        Multiplayer.Session.Statistics.ImportAddedFactories(packet.FactoryIndices, packet.PlanetIds);
    }
}
