#region

using System;
using HarmonyLib;
using NebulaeModel.Logger;
using NebulaePatcher.Patches.Transpilers;
using NebulaeWorld;

#endregion

namespace NebulaePatcher.Patches.Dynamic.Game;

[HarmonyPatch(typeof(GameLogic))]
internal class GameLogic_Patch
{
    [HarmonyPrefix, HarmonyPatch(nameof(GameLogic.PlayerGameTick))]
    public static void BeginConstructionFrame()
    {
        if (!Multiplayer.IsActive || GameMain.data == null) return;
        var dispatch = Multiplayer.Session.BuildDispatch;
        dispatch.InitializeLoadedFactories();
        for (var i = 0; i < GameMain.data.factoryCount; i++)
            if (GameMain.data.factories[i] != null)
            {
                dispatch.BeginLaunchFrame(GameMain.data.factories[i]);
                Multiplayer.Session.Repairs?.BeginFrame(GameMain.data.factories[i]);
            }
    }

    private static long LocalDysonSphereEnergyReq; //Client

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GameLogic.Draw))]
    public static void Draw_Postfix()
    {
        if (!Multiplayer.IsActive || !Multiplayer.Session.IsGameLoaded)
        {
            return;
        }

        Multiplayer.Session.World.RenderPlayerNameTagsInGame();
        Multiplayer.Session.BattleVisuals.Draw();
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GameLogic.LogicFrame))]
    public static void LogicFrame_Postfix(bool __runOriginal)
    {
        if (!Multiplayer.IsActive || !__runOriginal)
        {
            return;
        }
        var time = GameMain.gameTick;
        Multiplayer.Session.Couriers.GameTick();
        Multiplayer.Session.Belts.GameTick();
        Multiplayer.Session.Combat.GameTick();
        Multiplayer.Session.Metadata.GameTick();
        Multiplayer.Session.PropertyTransactions.GameTick();
        Multiplayer.Session.Drops.GameTick();
        Multiplayer.Session.BuildDispatch.Tick();
        Multiplayer.Session.Repairs?.Tick();
        Multiplayer.Session.Life.GameTick();
        Multiplayer.Session.Goals.GameTick();
        Multiplayer.Session.Kills.GameTick();
        Multiplayer.Session.Vegetation.Tick();
        Multiplayer.Session.DysonSpheres.GameTick();
        if (Multiplayer.Session.IsClient) Multiplayer.Session.Statistics.SendMechaStatsIfNeeded(time);
        if (!Multiplayer.Session.IsServer) Multiplayer.Session.BattleVisuals.GameTick();

        if (Multiplayer.Session.IsServer)
        {
            Multiplayer.Session.Launch.CollectProjectile();
            Multiplayer.Session.Statistics.SendBroadcastIfNeeded(time);
            FlushSendQueues();
            return;
        }

        try
        {
            // Client: Update visual effects that don't affect the production
            Multiplayer.Session.Launch.LaunchProjectile();
            ILSUpdateShipPos(time);
        }
        catch (Exception e)
        {
            // Client-side visual updates can throw during scene transitions. Keep the swallow so a
            // transition never kills the tick, but leave a trace instead of dropping it silently.
            Log.Debug(e);
        }
        FlushSendQueues();
    }

    /// <summary>
    /// Frame-end cork release for both roles. Game logic runs inside GameLogic.LogicFrame, so all
    /// packets queued during this tick leave together as one NBLE batch at the frame boundary.
    /// </summary>
    private static void FlushSendQueues()
    {
        var session = Multiplayer.Session;
        if (session == null) return;
        if (session.Network is NebulaeNetwork.Server server) server.FlushConnectedFrames();
        else if (session.IsServer && session.Server is NebulaeNetwork.Server hostServer) hostServer.FlushConnectedFrames();
        if (session.Network is NebulaeNetwork.Client client) client.FlushSendQueue();
        else if (session.IsClient && session.Client is NebulaeNetwork.Client localClient) localClient.FlushSendQueue();
    }

    private static void ILSUpdateShipPos(long time)
    {
        if (!Multiplayer.Session.IsGameLoaded) return;

        // call StationComponent::InternalTickRemote() from here, see StationComponent_Patch.cs for info
        var timeGene = (int)(time % 60L);
        if (timeGene < 0)
        {
            timeGene += 60;
        }
        var history = GameMain.history;
        var shipSailSpeed = history.logisticShipSailSpeedModified;
        var shipWarpSpeed = !history.logisticShipWarpDrive ? shipSailSpeed : history.logisticShipWarpSpeedModified;
        var shipCarries = history.logisticShipCarries;
        var gameData = GameMain.data;
        var gStationPool = gameData.galacticTransport.stationPool;
        var astroPoses = gameData.galaxy.astrosData;
        var relativePos = gameData.relativePos;
        var relativeRot = gameData.relativeRot;
        var starmap = UIGame.viewMode == EViewMode.Starmap;

        foreach (var stationComponent in GameMain.data.galacticTransport.stationPool)
        {
            if (stationComponent != null && stationComponent.isStellar && stationComponent.planetId > 0 && stationComponent.workShipCount > 0)
            {
                var planet = GameMain.galaxy.PlanetById(stationComponent.planetId);
                if (planet == null) continue;

                StationComponent_Transpiler.ILSUpdateShipPos(stationComponent,
                    planet.factory, timeGene, shipSailSpeed, shipWarpSpeed,
                    shipCarries, gStationPool, astroPoses, ref relativePos, ref relativeRot, starmap, null);
            }
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GameLogic.OnFactoryFrameBegin))]
    public static void OnFactoryFrameBegin_Postfix()
    {
        if (!Multiplayer.IsActive) return;

        // Update the IsHumanInput flag to indicate the starting of factory phase
        Multiplayer.Session.Storage.IsHumanInput = false;

        if (Multiplayer.Session.IsClient)
        {
            if (GameMain.localStar != null)
            {
                // Record the value of requested power before it changes
                LocalDysonSphereEnergyReq = GameMain.data.dysonSpheres[GameMain.localStar.index]?.energyReqCurrentTick ?? 0;
            }
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GameLogic.FactoryBeforePowerGameTick_Parallel))]
    public static void FactoryBeforePowerGameTick_Parallel_Postfix()
    {
        if (Multiplayer.IsActive && Multiplayer.Session.IsClient)
        {
            if (GameMain.localStar != null)
            {
                // Undo the change to energyReqCurrentTick done by _power_gen_gamma_parallel
                // Can't do the transpiler on _power_gen_gamma_parallel because the error:
                // System.MissingFieldException: Field not found: int .ScatterThreadContext.idCurrent Due to: Could not find field in class
                var dysonSphere = GameMain.data.dysonSpheres[GameMain.localStar.index];
                if (dysonSphere != null)
                {
                    dysonSphere.energyReqCurrentTick = LocalDysonSphereEnergyReq;
                }
            }
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(GameLogic.OnFactoryFrameEnd))]
    public static void OnFactoryFrameEnd_Postfix()
    {
        if (!Multiplayer.IsActive) return;

        // Update the IsHumanInput flag to indicate the ending of factory phase
        Multiplayer.Session.Storage.IsHumanInput = true;
    }

}
