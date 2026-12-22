#region

using System;
using NebulaeModel.Logger;
using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.GameStates;
using NebulaeModel.Packets.Planet;
using NebulaeModel.Packets.Session;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Planet;
internal class FactoryLoadRequestProcessor : PacketProcessor<FactoryLoadRequest>
{
    protected override void ProcessPacket(FactoryLoadRequest packet, NebulaeConnection conn)
    {
        if (IsClient)
        {
            return;
        }

        var planet = GameMain.galaxy.PlanetById(packet.PlanetID);
        if (planet == null || (Players.Get(conn, EConnectionStatus.Syncing) == null &&
                               Players.Get(conn, EConnectionStatus.Connected) == null)) return;
        Multiplayer.Session.Planets.HostPreparation.RequestFactory(planet, conn,
            () => SendFactory(planet, conn), error =>
            {
                NebulaeModel.Logger.Log.Error($"Factory preparation failed on planet {planet.id}", error);
                conn.peerSocket.Close((ushort)DisconnectionReason.InvalidData, "Factory preparation failed");
            });
    }

    /// <summary>
    /// Exports the raw snapshot bytes on the Unity main thread. Zstd Level 3 compression runs on a
    /// background thread afterwards (see SendFactory), so there is no cross-tick / cross-session
    /// static cache: every request reflects the current factory state.
    /// </summary>
    private static byte[] BuildSnapshotRaw(PlanetData planet)
    {
        var factory = GameMain.data.GetOrCreateFactory(planet);
        GameMain.galaxy.astrosFactory[planet.id] = factory;
        OnPlanetFactoryLoad(planet);
        Multiplayer.Session.BuildDispatch.SeedForSnapshot(factory);

        // Single stream combines factory data (which already includes planet.ExportRuntime/modData),
        // enemy generations and build assignments; only the outer stream is Zstd-compressed off-thread.
        using var writer = new BinaryUtils.RawWriter();
        var bw = writer.BinaryWriter;
        var generations = Multiplayer.Session.Generations.Export(planet.id);
        var assignments = Multiplayer.Session.BuildDispatch.ExportSnapshot(planet.id);
        bw.Write(generations?.Length ?? 0);
        if (generations != null && generations.Length > 0) bw.Write(generations);
        bw.Write(assignments?.Length ?? 0);
        if (assignments != null && assignments.Length > 0) bw.Write(assignments);
        factory.Export(bw.BaseStream, bw);
        return writer.CloseAndGetBytes();
    }

    private static void SendFactory(PlanetData planet, NebulaeConnection conn)
    {
        var session = Multiplayer.Session;
        NebulaeWorld.GameStates.JoinSyncManager.WaitForSimulation();
        session.Ships.FlushLifecycle();
        var raw = BuildSnapshotRaw(planet);
        // Hold later realtime packets behind the not-yet-enqueued snapshot: game updates produced
        // while Zstd compresses must not overtake the snapshot cut.
        conn.BeginBulkBarrier();
        BinaryUtils.CompressZstdInBackground(new[] { raw },
            compressed =>
            {
                if (conn.IsStopped || !ReferenceEquals(Multiplayer.Session, session) || session.Server == null)
                {
                    conn.CancelBulkBarrier();
                    return;
                }
                try
                {
                    var snapshot = new FactoryData(planet.id, compressed[0]);
                    if (session.Server.Players.Get(conn, EConnectionStatus.Syncing) != null)
                        conn.SendJoinTransfer(JoinDataStage.Factory, planet.id, new[] { conn.SerializePacket(snapshot) });
                    else
                    {
                        conn.SendPacket(new FragmentInfo(snapshot.BinaryData.Length));
                        conn.SendPacket(snapshot);
                    }
                    conn.CommitBulkBarrier();
                }
                catch (Exception error)
                {
                    conn.CancelBulkBarrier();
                    FailSnapshot(planet, conn, error);
                }
            },
            error =>
            {
                conn.CancelBulkBarrier();
                FailSnapshot(planet, conn, error);
            });
        session.JoinSync.Checkpoint(conn, planet.id);

        // Update syncing player data (Connected player will be update by movement packets)
        var player = session.Server.Players.Get(conn, EConnectionStatus.Syncing);
        if (player != null)
        {
            player.Data.LocalPlanetId = planet.id;
            player.Data.LocalStarId = planet.star.id;
            // Subscription eligibility reads this accepted location directly.
        }
    }

    private static void FailSnapshot(PlanetData planet, NebulaeConnection conn, Exception error)
    {
        if (conn.IsStopped) return;
        Diagnostics.Error("factory-load:snapshot:" + planet.id, () => $"[factory-load] snapshot send failed planet={planet.id} connection={conn.Id}", error);
        try { conn.StopSending(); } catch { }
        try { conn.peerSocket?.Close((ushort)DisconnectionReason.InvalidData, "Factory preparation failed"); }
        catch { }
    }

    static void OnPlanetFactoryLoad(PlanetData planet)
    {
        // Realize planet bases before sending the factory data. This is the host lifecycle
        // transaction of the load: bases must exist as objects before any snapshot or replication
        // read of this factory, and it is kept as its own step so that reading never mixes with
        // mutating.
        // Damaged state ships as canonical replication state; a load request never heals.
        RealizeDarkFogPlanetBases(planet);
    }

    static void RealizeDarkFogPlanetBases(PlanetData planet)
    {
        var spaceSector = GameMain.data.spaceSector;
        var enemyDFHiveSystem = spaceSector.dfHives[planet.star.index];
        while (enemyDFHiveSystem != null)
        {
            for (var i = 0; i < enemyDFHiveSystem.relays.cursor; i++)
            {
                var dfrelayComponent = enemyDFHiveSystem.relays[i];
                if (dfrelayComponent?.targetAstroId == planet.astroId && dfrelayComponent.baseState == 1 && dfrelayComponent.stage == 2)
                {
                    dfrelayComponent.RealizePlanetBase(spaceSector);
                }
            }
            enemyDFHiveSystem = enemyDFHiveSystem.nextSibling;
        }
    }

}
