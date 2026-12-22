namespace NebulaeModel.Packets.Planet;

[NebulaeModel.Networking.PacketId((ushort)138)]
internal class FactoryData
{
    public FactoryData() { }

    public FactoryData(int id, byte[] data)
    {
        PlanetId = id;
        BinaryData = data;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int PlanetId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public byte[] BinaryData { get; set; }
}
