#region

using System;
using HarmonyLib;
using NebulaeModel.Packets.Logistics;
using NebulaeWorld;
using NebulaeWorld.Factory;

#endregion

namespace NebulaePatcher.Patches.Dynamic.Factory;

[HarmonyPatch(typeof(PlanetTransport))]
internal class PlanetTransport_Patch
{
    [HarmonyPrefix]
    [HarmonyPatch(nameof(PlanetTransport.SetStationStorage))]
    public static bool SetStationStorage_Prefix(PlanetTransport __instance, int stationId, int storageIdx, int itemId,
        int itemCountMax, ELogisticStorage localLogic, ELogisticStorage remoteLogic)
    {
        if (!Multiplayer.IsActive || Multiplayer.Session.Ships.PatchLockILS)
        {
            return true;
        }
        var stationComponent = __instance.stationPool[stationId];

        if (stationComponent == null)
        {
            return Multiplayer.Session.LocalPlayer.IsHost;
        }
        var packet = new StorageUI(__instance.planet.id, stationComponent.id, stationComponent.gid, storageIdx, itemId,
            itemCountMax, localLogic, remoteLogic);
        Multiplayer.Session.Network.SendPacket(packet);

        return Multiplayer.Session.LocalPlayer.IsHost;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PlanetTransport.NewStationComponent))]
    public static void NewStationComponent_Postfix(PlanetTransport __instance, StationComponent __result, PrefabDesc _desc)
    {
        if (!Multiplayer.IsActive)
        {
            return;
        }

        if (!__result.isStellar && __result.planetId == 0)
        {
            // for the PLS slot to sync properly the StationComponent of the PLS needs to have planetId set to the correct value.
            // as the game does not do that for some reason, we need to do it here
            __result.planetId = __instance.planet.id;
        }

        if (__result.gid <= 0 || !Multiplayer.Session.LocalPlayer.IsHost)
        {
            return;
        }
        // After host has added the StationComponent it has planetId, id and gId, now we can inform all clients about this station
        // so they can add it to their GalacticTransport as they don't do that. Note that we're doing this in
        // PlanetTransport.NewStationComponent and not GalacticTransport.AddStationComponent because stationId will be set at this point.
        Multiplayer.Session.Network.SendPacket(new ILSAddStationComponent(__result.planetId, __result.id, __result.gid,
            __result.entityId, _desc.stationMaxShipCount));
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(PlanetTransport.Import))]
    public static void Import_Postfix(PlanetTransport __instance)
    {
        if (!Multiplayer.IsActive)
        {
            return;
        }
        foreach (var stationComponent in __instance.stationPool)
        {
            if (Multiplayer.Session.IsClient && Multiplayer.Session.JoinSync.CanInteract && stationComponent is { isStellar: true, gid: > 0 } &&
                Multiplayer.Session.Ships.Lifecycle.NeedsRepair(stationComponent.gid))
                Multiplayer.Session.Network.SendPacket(new ILSRequestStationPoolSync { GId = stationComponent.gid });
            if (Multiplayer.Session.IsClient && Multiplayer.Session.JoinSync.CanInteract && stationComponent is { isStellar: true, gid: > 0 } &&
                Multiplayer.Session.Ships.Inventory.NeedsRepair(stationComponent.gid))
                Multiplayer.Session.Network.SendPacket(new ILSArriveStarPlanetRequest(__instance.planet.id / 100) { GId = stationComponent.gid });
            if (stationComponent is { planetId: 0, isStellar: false })
            {
                stationComponent.planetId = __instance.planet.id;
            }
        }
    }

    internal struct RemoveStationState
    {
        public int GId;
        public IDisposable Lock;
    }

    // Non-stellar stations (vein collectors, PLS, gid <= 0) never enter galacticTransport and tear
    // down atomically inside RemoveEntityWithComponents on clients. Stellar stations (gid > 0)
    // still follow host ILSRemoveStationComponent events so remote rematching stays host-owned.
    [HarmonyPrefix]
    [HarmonyPatch(nameof(PlanetTransport.RemoveStationComponent))]
    public static bool RemoveStationComponent_Prefix(PlanetTransport __instance, int id, out RemoveStationState __state)
    {
        __state = default;
        var station = id > 0 && __instance.stationPool != null && id < __instance.stationPool.Length
            ? __instance.stationPool[id]
            : null;
        var gid = station?.gid ?? 0;
        __state.GId = gid; // cache this as we need it in the postfix but its gone there already.
        var isLocalStation = station != null && station.id == id && !station.isStellar && gid <= 0;
        var run = !Multiplayer.IsActive || Multiplayer.Session.LocalPlayer.IsHost ||
                  Multiplayer.Session.Ships.PatchLockILS || isLocalStation;
        if (run && Multiplayer.IsActive && (Multiplayer.Session.LocalPlayer.IsHost || isLocalStation))
        {
            // Native removal zeroes every occupied storage slot through SetStationStorage, which the
            // prefix above would otherwise turn into one StorageUI packet per slot. Suppress that on
            // both host (only ILSRemoveStationComponent is needed for stellar stations) and client
            // (local non-stellar removal must not send StorageUI back to the host).
            __state.Lock = Multiplayer.Session.Ships.PatchLockILS.On();
        }
        return run;
    }

    [HarmonyFinalizer]
    [HarmonyPatch(nameof(PlanetTransport.RemoveStationComponent))]
    public static void RemoveStationComponent_Finalizer(RemoveStationState __state)
    {
        __state.Lock?.Dispose();
    }

    // Ship decisions caused by removal are committed at the next completed frame boundary.
    [HarmonyPostfix]
    [HarmonyPatch(nameof(PlanetTransport.RemoveStationComponent))]
    public static void RemoveStationComponent_Postfix(PlanetTransport __instance, int id, RemoveStationState __state)
    {
        if (!Multiplayer.IsActive || !Multiplayer.Session.LocalPlayer.IsHost || __state.GId <= 0)
        {
            return;
        }
        var packet = new ILSRemoveStationComponent(id, __instance.planet.id, __state.GId);
        if (!BuildingDeathReplication.TryDeferStationRemoval(packet))
        {
            Multiplayer.Session.Network.SendPacket(packet);
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(PlanetTransport.SetDispenserFilter))]
    public static void SetDispenserFilter_Prefix(PlanetTransport __instance, int dispenserId, int filter)
    {
        if (Multiplayer.IsActive)
        {
            Multiplayer.Session.Network.SendPacketToLocalStar(new DispenserSettingPacket(__instance.planet.id, dispenserId,
                EDispenserSettingEvent.SetFilter, filter));
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(PlanetTransport.SetDispenserPlayerDeliveryMode))]
    public static void SetDispenserPlayerDeliveryMode_Prefix(PlanetTransport __instance, int dispenserId,
        EPlayerDeliveryMode playerDeliveryMode)
    {
        if (Multiplayer.IsActive)
        {
            Multiplayer.Session.Network.SendPacketToLocalStar(new DispenserSettingPacket(__instance.planet.id, dispenserId,
                EDispenserSettingEvent.SetPlayerDeliveryMode, (int)playerDeliveryMode));
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(PlanetTransport.SetDispenserStorageDeliveryMode))]
    public static void SetDispenserStorageDeliveryMode_Prefix(PlanetTransport __instance, int dispenserId,
        EStorageDeliveryMode storageDeliveryMode)
    {
        if (Multiplayer.IsActive)
        {
            Multiplayer.Session.Network.SendPacketToLocalStar(new DispenserSettingPacket(__instance.planet.id, dispenserId,
                EDispenserSettingEvent.SetStorageDeliveryMode, (int)storageDeliveryMode));
        }
    }
}
