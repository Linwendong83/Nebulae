#region

using System;

#endregion

namespace NebulaeModel.Packets.GameStates;

[NebulaeModel.Networking.PacketId((ushort)98)]
internal class GameStateRequest
{
    [NebulaeModel.Networking.WireOrder(0)]
    public long SentTimestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
