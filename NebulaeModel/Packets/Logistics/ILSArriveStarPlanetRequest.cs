namespace NebulaeModel.Packets.Logistics;

[NebulaeModel.Networking.PacketId((ushort)123)]
internal class ILSArriveStarPlanetRequest
{
    public ILSArriveStarPlanetRequest() { }

    public ILSArriveStarPlanetRequest(int starId)
    {
        StarId = starId;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int StarId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public int GId { get; set; }
}
