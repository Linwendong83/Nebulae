namespace NebulaeModel.Packets.Statistics;

[NebulaeModel.Networking.PacketId((ushort)184)]
internal class KillStatisticsPacket
{
    [NebulaeModel.Networking.WireOrder(0)]
    public bool Snapshot { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public long FromTick { get; set; }
    [NebulaeModel.Networking.WireOrder(2)]
    public long ToTick { get; set; }
    [NebulaeModel.Networking.WireOrder(3)]
    public byte[] Data { get; set; }
}

[NebulaeModel.Networking.PacketId((ushort)185)]
internal class KillStatisticsRequest
{
    [NebulaeModel.Networking.WireOrder(0)]
    public bool Subscribe { get; set; }
}
