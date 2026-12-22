namespace NebulaeModel.Packets.Combat;

[NebulaeModel.Networking.PacketId((ushort)17)]
internal class CombatGenerationPacket
{
    [NebulaeModel.Networking.WireOrder(0)]
    public byte[] Data { get; set; }
}
