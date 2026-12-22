namespace NebulaeModel.Packets.Players;

[NebulaeModel.Networking.PacketId((ushort)155)]
internal class PlayerSandCount
{
    public PlayerSandCount() { }

    public PlayerSandCount(long sandCount)
    {
        SandCount = sandCount;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public long SandCount { get; set; }
}
