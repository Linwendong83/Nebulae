namespace NebulaeModel.Packets.Universe;

[NebulaeModel.Networking.PacketId((ushort)203)]
internal class DysonSphereLoadRequest
{
    public DysonSphereLoadRequest() { }

    public DysonSphereLoadRequest(int starIndex, DysonSphereRequestEvent requestEvent, int requestId = 0)
    {
        StarIndex = starIndex;
        Event = requestEvent;
        RequestId = requestId;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int StarIndex { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public DysonSphereRequestEvent Event { get; set; }
    [NebulaeModel.Networking.WireOrder(2)]
    public int RequestId { get; set; }
}

internal enum DysonSphereRequestEvent
{
    List = 1,
    Load = 2,
    Unload = 3,
    Query = 4
}
