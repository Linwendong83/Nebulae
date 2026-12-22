using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Players;
using NebulaeWorld;

namespace NebulaeNetwork.PacketProcessors.Players;

internal sealed class PlayerSpaceMovementDisplayProcessor : PacketProcessor<PlayerSpaceMovementDisplay>
{
    protected override void ProcessPacket(PlayerSpaceMovementDisplay packet, NebulaeConnection conn)
    {
        if (IsHost || !packet.HasFinitePose()) return;
        Multiplayer.Session.World.UpdateRemotePlayerRealtimeState(packet.ToDisplay());
    }
}
