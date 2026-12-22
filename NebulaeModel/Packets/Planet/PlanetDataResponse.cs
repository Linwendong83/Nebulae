namespace NebulaeModel.Packets.Planet;

[NebulaeModel.Networking.PacketId((ushort)141)]
internal class PlanetDataResponse
{
    public PlanetDataResponse() { }

    public PlanetDataResponse(int planetId, byte[] planetData)
    {
        PlanetDataID = planetId;
        PlanetDataByte = planetData;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int PlanetDataID { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public byte[] PlanetDataByte { get; set; }
}
