namespace NebulaeModel.Packets.Planet;

[NebulaeModel.Networking.PacketId((ushort)140)]
internal class PlanetDataRequest
{
    public PlanetDataRequest() { }

    public PlanetDataRequest(int[] planetIDs)
    {
        PlanetIDs = planetIDs;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int[] PlanetIDs { get; set; }
}
