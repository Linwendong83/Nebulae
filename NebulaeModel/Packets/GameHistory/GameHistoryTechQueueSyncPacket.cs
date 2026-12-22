using System;

namespace NebulaeModel.Packets.GameHistory;

[NebulaeModel.Networking.PacketId((ushort)93)]
internal class GameHistoryTechQueueSyncPacket
{
    public GameHistoryTechQueueSyncPacket() { }

    public GameHistoryTechQueueSyncPacket(bool isRequest)
    {
        IsRequest = isRequest;
        TechQueue = Array.Empty<int>();
    }

    public GameHistoryTechQueueSyncPacket(int[] techQueue)
    {
        IsRequest = false;
        TechQueue = techQueue;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public int[] TechQueue { get; set; }
    [NebulaeModel.Networking.WireOrder(1)]
    public bool IsRequest { get; set; }
}
