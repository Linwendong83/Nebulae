namespace NebulaeModel.Packets.Logistics;

[NebulaeModel.Networking.PacketId((ushort)127)]
internal class ILSRequestStationPoolSync
{
    // Zero requests the initial baseline; a positive gid repairs only that station.
    [NebulaeModel.Networking.WireOrder(0)]
    public int GId { get; set; }
}
