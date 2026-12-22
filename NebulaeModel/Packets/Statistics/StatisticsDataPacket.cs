namespace NebulaeModel.Packets.Statistics;

[NebulaeModel.Networking.PacketId((ushort)188)]
internal class StatisticsDataPacket
{
    public StatisticsDataPacket() { }

    public StatisticsDataPacket(byte[] statisticsBinaryData)
    {
        StatisticsBinaryData = statisticsBinaryData;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public byte[] StatisticsBinaryData { get; set; }
}
