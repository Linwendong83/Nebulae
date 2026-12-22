namespace NebulaeModel.Packets.GameStates;

[NebulaeModel.Networking.PacketId((ushort)99)]
internal class GameStateSaveInfoPacket
{
    public GameStateSaveInfoPacket() { }

    public GameStateSaveInfoPacket(long lastSaveTime)
    {
        LastSaveTime = lastSaveTime;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public long LastSaveTime { get; set; }
}
