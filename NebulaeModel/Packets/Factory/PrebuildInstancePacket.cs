namespace NebulaeModel.Packets.Factory;

[NebulaeModel.Networking.PacketId((ushort)68)]
internal sealed class PrebuildInstancePacket
{
    [NebulaeModel.Networking.WireOrder(0)] public int PlanetId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)] public int PrebuildId { get; set; }
    [NebulaeModel.Networking.WireOrder(2)] public long Generation { get; set; }
}
