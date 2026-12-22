namespace NebulaeModel.Packets.Trash;

[NebulaeModel.Networking.PacketId((ushort)199)]
internal class TrashSystemTrashRemovedPacket
{
    public TrashSystemTrashRemovedPacket() { }

    public TrashSystemTrashRemovedPacket(int trashId, int itemId)
    {
        TrashId = trashId;
        ItemId = itemId;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int TrashId { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public int ItemId { get; set; }
}
