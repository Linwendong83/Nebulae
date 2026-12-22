using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Logistics;

/// <summary>Client notifies host when opening/closing the starmap for exact ILS interest filtering.</summary>
[PacketId((ushort)230)]
internal sealed class StarmapSubscriptionPacket
{
    public StarmapSubscriptionPacket() { }
    public StarmapSubscriptionPacket(bool open) { Open = open; }

    [WireOrder(0)] public bool Open { get; set; }
}
