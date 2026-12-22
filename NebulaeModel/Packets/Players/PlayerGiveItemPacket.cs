namespace NebulaeModel.Packets.Players;

[NebulaeModel.Networking.PacketId((ushort)148)]
internal class PlayerGiveItemPacket
{
    [NebulaeModel.Networking.WireOrder(0)]
    public int ItemId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public int ItemCount { get; set; }
    [NebulaeModel.Networking.WireOrder(2)]
    public int ItemInc { get; set; }
}
