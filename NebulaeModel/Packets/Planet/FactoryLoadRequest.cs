namespace NebulaeModel.Packets.Planet;

[NebulaeModel.Networking.PacketId((ushort)139)]
internal class FactoryLoadRequest
{
    public FactoryLoadRequest() { }

    public FactoryLoadRequest(int planetID)
    {
        PlanetID = planetID;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int PlanetID { get; set; }
}
