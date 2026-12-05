#region

using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Combat;

#endregion

namespace NebulaeNetwork.PacketProcessors.Combat;
internal class CombatTruceUpdateProcessor : PacketProcessor<CombatTruceUpdatePacket>
{
    protected override void ProcessPacket(CombatTruceUpdatePacket packet, NebulaeConnection conn)
    {
        if (IsHost)
        {
            return; // Clients request a transaction; this packet is an authoritative result.
        }

        var hadTruce = GameMain.history.dfTruceTimer > 0;
        var remaining = packet.TruceEndTime - GameMain.gameTick;
        // Ending a truce must not invoke OnDFTruce and reset hatred/attack waves again.
        if (remaining > 0)
        {
            GameMain.history.AddTruceTime(remaining - GameMain.history.dfTruceTimer);
            if (!hadTruce && GameMain.history.dfTruceTimer > 0)
            {
                var doodadManager = GameMain.gameScenario?.doodadManager;
                doodadManager?.TryCollectDecoration(doodadManager.dfCommunicator, ignoreDistance: true);
            }
        }
        else GameMain.history.dfTruceTimer = 0;

    }
}
