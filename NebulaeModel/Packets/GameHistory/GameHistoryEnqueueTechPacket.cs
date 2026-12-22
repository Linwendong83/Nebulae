namespace NebulaeModel.Packets.GameHistory;

[NebulaeModel.Networking.PacketId((ushort)88)]
internal class GameHistoryEnqueueTechPacket
{
    public GameHistoryEnqueueTechPacket() { }

    public GameHistoryEnqueueTechPacket(int techId)
    {
        TechId = techId;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int TechId { get; set; }
}
