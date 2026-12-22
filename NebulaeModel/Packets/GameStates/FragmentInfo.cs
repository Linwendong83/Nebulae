namespace NebulaeModel.Packets.GameStates;

[NebulaeModel.Networking.PacketId((ushort)95)]
internal class FragmentInfo
{
    public FragmentInfo() { }

    public FragmentInfo(int size)
    {
        Size = size;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int Size { get; set; }
}
