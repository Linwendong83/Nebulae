#region

using NebulaeModel.DataStructures;

#endregion

namespace NebulaeModel.Packets.Universe;

[NebulaeModel.Networking.PacketId((ushort)200)]
internal class DysonLaunchDataPacket
{
    public DysonLaunchDataPacket() { }

    public DysonLaunchDataPacket(DysonLaunchData data)
    {
        Data = data;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public DysonLaunchData Data { get; set; }
}
