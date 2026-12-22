using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Statistics;

[PacketId((ushort)190)]
internal sealed class StatisticsFactoryAddedPacket
{
    public StatisticsFactoryAddedPacket() { }

    public StatisticsFactoryAddedPacket(int[] factoryIndices, int[] planetIds)
    {
        FactoryIndices = factoryIndices;
        PlanetIds = planetIds;
    }

    [WireOrder(0)] public int[] FactoryIndices { get; set; }
    [WireOrder(1)] public int[] PlanetIds { get; set; }
}
