namespace NebulaeModel.Packets.GameStates;

[NebulaeModel.Networking.PacketId((ushort)105)]
internal class MetadataProductionPacket
{
    [NebulaeModel.Networking.WireOrder(0)]
    public string WorldId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public long ClusterKey { get; set; }
    [NebulaeModel.Networking.WireOrder(2)]
    public long Sequence { get; set; }
    [NebulaeModel.Networking.WireOrder(3)]
    public int[] Earned { get; set; }
    [NebulaeModel.Networking.WireOrder(4)]
    public int[] WorldPeak { get; set; }
}

[NebulaeModel.Networking.PacketId((ushort)106)]
internal class MetadataReceiptPacket
{
    [NebulaeModel.Networking.WireOrder(0)]
    public string WorldId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public long Sequence { get; set; }
}
