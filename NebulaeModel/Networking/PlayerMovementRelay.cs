using NebulaeModel.Contracts;
using NebulaeModel.Packets.Players;

namespace NebulaeModel.Networking;

/// <summary>Routes one player's presentation to nearby peers and a slower map update to everyone else.</summary>
internal sealed class PlayerMovementRelay
{
    private const float MapPositionInterval = 1f;
    private bool hasMapPosition;
    private float lastMapPositionAt;
    private int lastStarId, lastPlanetId;

    public void Send(INetworkProvider network, PlayerMovementDisplay display, int starId, float now,
        INebulaeConnection exclude = null)
    {
        if (display.LocalPlanetId > 0)
        {
            network.SendPacketToStarExclude(display, starId, exclude);
        }
        else
        {
            var space = new PlayerSpaceMovementDisplay
            {
                PlayerId = display.PlayerId,
                UPosition = display.UPosition,
                RotationX = display.RotationX,
                RotationY = display.RotationY,
                RotationZ = display.RotationZ,
                BodyRotationX = display.BodyRotationX,
                BodyRotationY = display.BodyRotationY,
                BodyRotationZ = display.BodyRotationZ,
                MovementState = display.MovementState,
                HorzSpeed = display.HorzSpeed,
                VertSpeed = display.VertSpeed,
                Turning = display.Turning,
                JumpWeight = display.JumpWeight,
                JumpNormalizedTime = display.JumpNormalizedTime,
                IdleAnimIndex = display.IdleAnimIndex,
                MiningAnimIndex = display.MiningAnimIndex,
                MiningWeight = display.MiningWeight,
                Flags = display.Flags
            };
            network.SendPacketToStarExclude(space, starId, exclude);
        }
        // A transition must leave the old star with the new map position immediately. A clock reset
        // must not suppress updates until the old timestamp is reached again.
        if (hasMapPosition && starId == lastStarId && display.LocalPlanetId == lastPlanetId &&
            now >= lastMapPositionAt && now - lastMapPositionAt < MapPositionInterval) return;

        hasMapPosition = true;
        lastMapPositionAt = now;
        lastStarId = starId;
        lastPlanetId = display.LocalPlanetId;
        network.SendToMatching(new PlayerMapPosition(display.PlayerId, display.LocalPlanetId, display.UPosition, starId),
            p => p.Data.LocalStarId != starId && !p.Connection.Equals(exclude));
    }
}
