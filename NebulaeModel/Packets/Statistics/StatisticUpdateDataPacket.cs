namespace NebulaeModel.Packets.Statistics;

[NebulaeModel.Networking.PacketId((ushort)193)]
internal class StatisticUpdateDataPacket
{
    public StatisticUpdateDataPacket() { }

    public StatisticUpdateDataPacket(byte[] statisticsBinaryData)
    {
        StatisticsBinaryData = statisticsBinaryData;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public byte[] StatisticsBinaryData { get; set; }
}
