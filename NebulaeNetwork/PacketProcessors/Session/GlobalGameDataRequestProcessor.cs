#region

using System;
using System.Collections.Generic;
using NebulaeModel.Logger;
using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.GameStates;
using NebulaeModel.Packets.Session;
using NebulaeWorld.GameStates;

#endregion

namespace NebulaeNetwork.PacketProcessors.Session;
internal class GlobalGameDataRequestProcessor : PacketProcessor<GlobalGameDataRequest>
{
    protected override void ProcessPacket(GlobalGameDataRequest packet, NebulaeConnection conn)
    {
        if (IsClient)
        {
            return;
        }
        var joining = Players.Get(conn, NebulaeModel.Networking.EConnectionStatus.Syncing);
        if (joining == null) return;
        JoinSyncManager.WaitForSimulation();
        var session = NebulaeWorld.Multiplayer.Session;
        session.Ships.FlushLifecycle();
        session.JoinSync.Begin(conn, new NebulaeModel.DataStructures.PlayerTechBonuses(GameMain.mainPlayer.mecha));

        // Serialize the small synchronous snapshots on the main thread exactly as before.
        var head = new List<byte[]>();
        void AddSnapshot<T>(T value) where T : class, new() => head.Add(conn.SerializePacket(value));
        AddSnapshot(new GlobalGameDataResponse(GlobalGameDataResponse.EDataType.PlanetBaseline,
            session.Planets.ExportFactoryPresence()));

        using (var writer = new BinaryUtils.Writer())
        {
            writer.BinaryWriter.Write(NebulaeWorld.SaveManager.WorldId);
            writer.BinaryWriter.Write(GameMain.galaxy.birthStarId);
            writer.BinaryWriter.Write(GameMain.galaxy.birthPlanetId);
            writer.BinaryWriter.Write((int)GameMain.data.gameDesc.goalLevel);
            writer.BinaryWriter.Write(session.Metadata.SourceClusterKey);
            writer.BinaryWriter.Write(GameMain.gameTick);
            writer.BinaryWriter.Write(GameStatesManager.HostWorldPaused);
            writer.BinaryWriter.Write(GameStatesManager.HostPauseLimit);
            AddSnapshot(new GlobalGameDataResponse(GlobalGameDataResponse.EDataType.Session, writer.CloseAndGetBytes()));
        }

        AddSnapshot(new GlobalGameDataResponse(GlobalGameDataResponse.EDataType.Goals,
            session.Goals.Export()));
        AddSnapshot(new NebulaeModel.Packets.Combat.CombatGenerationPacket
        { Data = session.Generations.Export() });
        AddSnapshot(new GlobalGameDataResponse(GlobalGameDataResponse.EDataType.KillStatistics,
            session.Kills.ExportSnapshot(joining.Id)));

        // The six potentially multi-MB world snapshots: only raw export happens on the main thread.
        // Zstd Level 3 compression runs on a worker thread and the send resumes on the main thread.
        var raw = new byte[6][];
        using (var writer = new BinaryUtils.RawWriter())
        {
            GameMain.history.Export(writer.BinaryWriter);
            raw[0] = writer.CloseAndGetBytes();
        }
        using (var writer = new BinaryUtils.RawWriter())
        {
            GameMain.data.galacticTransport.Export(writer.BinaryWriter);
            raw[1] = writer.CloseAndGetBytes();
        }
        using (var writer = new BinaryUtils.RawWriter())
        {
            SpaceSectorBootstrap.Export(GameMain.data.spaceSector, writer.BinaryWriter);
            raw[2] = writer.CloseAndGetBytes();
        }
        using (var writer = new BinaryUtils.RawWriter())
        {
            GameMain.data.milestoneSystem.Export(writer.BinaryWriter);
            raw[3] = writer.CloseAndGetBytes();
        }
        using (var writer = new BinaryUtils.RawWriter())
        {
            GameMain.data.trashSystem.Export(writer.BinaryWriter);
            raw[4] = writer.CloseAndGetBytes();
        }
        using (var writer = new BinaryUtils.RawWriter())
        {
            GameMain.data.galacticDigital.Export(writer.BinaryWriter);
            raw[5] = writer.CloseAndGetBytes();
        }

        // The snapshot cut is defined here, on the main thread, before compression starts.
        session.JoinSync.Checkpoint(conn, 0);

        byte[] ready;
        using (var writer = new BinaryUtils.Writer())
        {
            writer.BinaryWriter.Write(GameMain.sandboxToolsEnabled);
            ready = conn.SerializePacket(new GlobalGameDataResponse(
                GlobalGameDataResponse.EDataType.Ready, writer.CloseAndGetBytes()));
        }

        conn.BeginBulkBarrier();
        BinaryUtils.CompressZstdInBackground(raw,
            compressed =>
            {
                if (conn.IsStopped || !ReferenceEquals(NebulaeWorld.Multiplayer.Session, session) || session.JoinSync == null || session.Server == null)
                {
                    conn.CancelBulkBarrier();
                    return;
                }
                try
                {
                    var messages = new List<byte[]>(head.Count + compressed.Length + 1);
                    messages.AddRange(head);
                    for (var i = 0; i < compressed.Length; i++)
                    {
                        var type = i switch
                        {
                            0 => GlobalGameDataResponse.EDataType.History,
                            1 => GlobalGameDataResponse.EDataType.GalacticTransport,
                            2 => GlobalGameDataResponse.EDataType.SpaceSector,
                            3 => GlobalGameDataResponse.EDataType.MilestoneSystem,
                            4 => GlobalGameDataResponse.EDataType.TrashSystem,
                            _ => GlobalGameDataResponse.EDataType.GalacticDigital
                        };
                        messages.Add(conn.SerializePacket(new GlobalGameDataResponse(type, compressed[i])));
                    }
                    messages.Add(ready);
                    conn.SendJoinTransfer(JoinDataStage.World, 0, messages.ToArray());
                    // Causal boundary: the transition/control packets below must not overtake the
                    // JoinDataTransfer chunks on the bulk lane.
                    conn.EnqueueBulkBarrier();
                    conn.CommitBulkBarrier();
                    conn.SendPacket(new GameStateSaveInfoPacket(GameStatesManager.LastSaveTime));
                    conn.SendPacket(new GamePausePacket(NebulaeWorld.Multiplayer.Session.WorldPaused, NebulaeWorld.Multiplayer.Session.WorldPauseStepTick));
                    conn.SendPacket(new SimSpeedPacket(NebulaeWorld.Multiplayer.Session.WorldSimSpeed));
                }
                catch (Exception error)
                {
                    conn.CancelBulkBarrier();
                    FailSnapshot(conn, error);
                }
            },
            error =>
            {
                conn.CancelBulkBarrier();
                FailSnapshot(conn, error);
            });
    }

    private static void FailSnapshot(NebulaeConnection conn, Exception error)
    {
        if (conn.IsStopped) return;
        Diagnostics.Error("world-snapshot:" + conn.Id, () => $"[network] world snapshot failed connection={conn.Id} status={conn.ConnectionStatus}", error);
        try { conn.StopSending(); } catch { }
        try { conn.peerSocket?.Close((ushort)DisconnectionReason.InvalidData, "World snapshot failed"); }
        catch { }
    }
}
