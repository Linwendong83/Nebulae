using System;
using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Session;

[PacketId((ushort)167)]
internal class JoinSyncBegin
{
    [WireOrder(0)] public long Generation { get; set; }
    [WireOrder(1)] public NebulaeModel.DataStructures.PlayerTechBonuses TechBonuses { get; set; } = new();
}

[PacketId((ushort)168)]
internal class JoinSyncBatch
{
    [WireOrder(0)] public long Generation { get; set; }
    [WireOrder(1)] public long FirstSequence { get; set; }
    [WireOrder(2)] public int[] Scopes { get; set; } = Array.Empty<int>();
    [WireOrder(3)] public byte[][] Packets { get; set; } = Array.Empty<byte[]>();
}

[PacketId((ushort)169)]
internal class JoinSyncBarrier
{
    [WireOrder(0)] public long Generation { get; set; }
    [WireOrder(1)] public long Sequence { get; set; }
}

[PacketId((ushort)170)]
internal class JoinSyncAck
{
    [WireOrder(0)] public long Generation { get; set; }
    [WireOrder(1)] public long Sequence { get; set; }
}

[PacketId((ushort)171)]
internal class JoinSyncProgress
{
    [WireOrder(0)] public long Generation { get; set; }
    [WireOrder(1)] public long Progress { get; set; }
}
