namespace NebulaeModel.Packets.GameHistory;

[NebulaeModel.Networking.PacketId((ushort)91)]
internal class GameHistoryRemoveTechPacket
{
    public GameHistoryRemoveTechPacket() { }

    public GameHistoryRemoveTechPacket(int techId)
    {
        TechId = techId;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int TechId { get; set; }
}
