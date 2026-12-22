using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NebulaeModel.Authority;
using NebulaeModel.Logger;
using NebulaeModel.Packets.Factory;
using NebulaeModel.Packets.Logistics;
using NebulaeWorld.Authority;
using NebulaeWorld.Warning;

namespace NebulaeWorld.Factory;

internal static class BuildingDeathReplication
{
    private sealed class State
    {
        public long Sent, Applied;
        public readonly Dictionary<int, BuildingDeathPacket> Pending = new();
        public readonly Dictionary<(PoolKind Kind, int Id), long> Retired = new();
        // Set when a death was interrupted halfway: the local pools no longer line up with the
        // host's, and applying more replication would walk them further apart.
        public bool Broken;
    }
    private static readonly ConditionalWeakTable<PlanetFactory, State> states = new();
    private static readonly AccessTools.FieldRef<PlanetFactory, int> prebuildRecycleCursor =
        AccessTools.FieldRefAccess<PlanetFactory, int>("prebuildRecycleCursor");
    private static readonly AccessTools.FieldRef<PlanetFactory, int[]> prebuildRecycle =
        AccessTools.FieldRefAccess<PlanetFactory, int[]>("prebuildRecycle");
    [ThreadStatic] private static StationRemovalDeferralScope currentStationDeferral;

    private sealed class StationRemovalDeferralScope : IDisposable
    {
        private readonly StationRemovalDeferralScope previous;
        internal readonly List<ILSRemoveStationComponent> Deferred = new();
        private bool disposed;

        internal StationRemovalDeferralScope()
        {
            previous = currentStationDeferral;
            currentStationDeferral = this;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            currentStationDeferral = previous;
            FlushDeferred(Deferred);
        }
    }

    // KillEntityFinally removes components (firing PlanetTransport.RemoveStationComponent) before
    // OnKillObject publishes BuildingDeathPacket. Deferring stellar station removal packets until
    // right after BuildingDeathPacket keeps clients from resetting a station while its entity or
    // adjacent disconnections still reference it.
    public static IDisposable BeginStationRemovalDeferral() => new StationRemovalDeferralScope();

    public static bool TryDeferStationRemoval(ILSRemoveStationComponent packet)
    {
        if (packet == null || currentStationDeferral == null) return false;
        currentStationDeferral.Deferred.Add(packet);
        return true;
    }

    private static void FlushDeferredStationRemovals()
    {
        if (currentStationDeferral == null) return;
        FlushDeferred(currentStationDeferral.Deferred);
    }

    private static void FlushDeferred(List<ILSRemoveStationComponent> deferred)
    {
        if (deferred.Count == 0) return;
        var network = Multiplayer.Session?.Network;
        var snapshot = deferred.ToArray();
        deferred.Clear();
        if (network == null) return;
        for (var i = 0; i < snapshot.Length; i++) network.SendPacket(snapshot[i]);
    }

    public static bool IsRetired(PlanetFactory factory, in ObjectKey key) => factory != null &&
        states.TryGetValue(factory, out var state) && state.Retired.TryGetValue((key.Kind, key.NativeId), out var generation) &&
        key.Generation <= generation;

    public static void Capture(PlanetFactory factory, int id)
    {
        var proto = FactoryManager.GetObjectProtoId(factory, id);
        if (proto <= 0) return;
        var packet = new BuildingDeathPacket
        {
            PlanetId = factory.planetId,
            ObjectId = id,
            ProtoId = proto,
            Wreckage = BuildingDeathVisuals.Capture(factory, id)
        };
        var runtime = Multiplayer.Session.AuthorityRuntime;
        if (id > 0)
        {
            if (runtime?.FactoryCombatHost?.TryGetEntityKey(factory, id, out var key) == true)
                packet.EntityGeneration = key.Generation;
            packet.TurretGeneration = Multiplayer.Session.Turrets.HostView?.Generation(factory.planetId, id) ?? 0;
        }
        states.GetOrCreateValue(factory).Pending[id] = packet;
    }

    public static void Publish(PlanetFactory factory, int prebuild, int oldObject)
    {
        var state = states.GetOrCreateValue(factory);
        if (!state.Pending.TryGetValue(oldObject, out var packet)) return;
        state.Pending.Remove(oldObject);
        packet.Sequence = ++state.Sent;
        packet.Prebuild = prebuild > 0 ? DeathPrebuildCodec.Encode(factory.prebuildPool[prebuild]) : Array.Empty<byte>();
        packet.Connections = new int[16];
        packet.ExtraInfo = prebuild > 0 ? factory.ReadExtraInfoOnPrebuild(prebuild) ?? "" : "";
        if (prebuild > 0)
        {
            Array.Copy(factory.prebuildConnPool, prebuild * 16, packet.Connections, 0, 16);
            packet.PrebuildGeneration = Multiplayer.Session.BuildDispatch.Instances.Get(factory, prebuild);
        }
        Multiplayer.Session.Network.SendPacketToStar(packet, factory.planet.star.id);
        FlushDeferredStationRemovals();
    }

    public static void Apply(PlanetFactory factory, BuildingDeathPacket packet)
    {
        if (packet.PlanetId != factory.planetId || packet.Sequence <= 0 || packet.ObjectId == 0 ||
            packet.ObjectId == int.MinValue || packet.Connections?.Length != 16)
            throw new InvalidDataException("Invalid building death operation.");
        var state = states.GetOrCreateValue(factory);
        if (packet.Sequence <= state.Applied) return;
        if (state.Broken)
        {
            Diagnostics.Warn("death-apply:broken:" + factory.planetId,
                () => $"[factory] planet {factory.planetId} still holds an interrupted death (object {packet.ObjectId}); dropping this one instead of diverging further.");
            return;
        }
        var prebuild = DeathPrebuildCodec.Decode(packet.Prebuild);
        var wreckage = BuildingDeathVisuals.Decode(packet.Wreckage);
        if (FactoryManager.GetObjectProtoId(factory, packet.ObjectId) != packet.ProtoId)
            throw Quarantine(state, factory, packet,
                new InvalidOperationException($"Building death identity mismatch planet={packet.PlanetId} object={packet.ObjectId}"));
        if (prebuild.id > 0 && (packet.PrebuildGeneration <= 0 ||
            prebuild.id != (prebuildRecycleCursor(factory) > 0 ? prebuildRecycle(factory)[prebuildRecycleCursor(factory) - 1] : factory.prebuildCursor)))
            throw Quarantine(state, factory, packet,
                new InvalidOperationException($"Building death prebuild allocator mismatch planet={packet.PlanetId}"));

        try
        {
            using var incoming = Multiplayer.Session.Factories.IsIncomingRequest.On();
            using var operation = new FactoryOperationScope();
            Multiplayer.Session.Factories.EventFactory = factory;
            Multiplayer.Session.Factories.TargetPlanet = factory.planetId;
            if (GameMain.gpuiManager != null) GameMain.gpuiManager.specifyPlanet = factory.planet;

            factory.BeforeKillObject(packet.ObjectId);
            BuildingDeathVisuals.Play(factory, packet.ObjectId, wreckage);
            // Native death allocates the replacement before freeing the old slot (including
            // stacked prebuilds). Preserve that order so the subsequent allocator agrees.
            if (prebuild.id > 0)
            {
                var id = factory.AddPrebuildDataWithComponents(prebuild);
                if (id != prebuild.id) throw new InvalidOperationException("Destroyed prebuild allocation failed.");
                Multiplayer.Session.BuildDispatch.Instances.Apply(new PrebuildInstancePacket
                { PlanetId = factory.planetId, PrebuildId = id, Generation = packet.PrebuildGeneration });
            }
            var splitterPriorities = new List<(int Id, int Slot, int Filter)>();
            var oldBelt = packet.ObjectId > 0 ? factory.entityPool[packet.ObjectId].beltId : 0;
            for (var slot = 0; slot < 16; slot++)
            {
                factory.ReadObjectConn(packet.ObjectId, slot, out var output, out var other, out var otherSlot);
                if (prebuild.id > 0 && oldBelt > 0 && other > 0 && factory.entityPool[other].splitterId > 0)
                {
                    var splitter = factory.entityPool[other].splitterId;
                    ref var s = ref factory.cargoTraffic.splitterPool[splitter];
                    var priority = slot == 0 && output && s.inPriority && s.input0 == oldBelt;
                    var filter = slot == 1 && !output && s.output0 == oldBelt ? s.outFilter : 0;
                    if (priority || filter > 0) splitterPriorities.Add((splitter, otherSlot, filter == 0 ? s.outFilterPreset : filter));
                }
                if (other > 0 && packet.ObjectId > 0) factory.ApplyEntityDisconnection(other, packet.ObjectId, otherSlot, slot);
                if (other != 0) factory.ClearObjectConn(other, otherSlot);
                factory.ClearObjectConn(packet.ObjectId, slot);
            }
            if (prebuild.id > 0)
            {
                Array.Copy(packet.Connections, 0, factory.prebuildConnPool, prebuild.id * 16, 16);
                for (var slot = 0; slot < 16; slot++)
                {
                    factory.ReadObjectConn(-prebuild.id, slot, out var output, out var other, out var otherSlot);
                    if (other != 0) factory.WriteObjectConn(other, otherSlot, !output, -prebuild.id, slot);
                }
                factory.WriteExtraInfoOnPrebuild(prebuild.id, packet.ExtraInfo ?? "");
            }
            foreach (var priority in splitterPriorities)
                factory.cargoTraffic.splitterPool[priority.Id].SetPriority(priority.Slot, true, priority.Filter);
            if (factory.planet.factoryLoaded && GameMain.mainPlayer?.controller != null)
            {
                GameMain.mainPlayer.controller.actionBuild.NotifyKilled(packet.ObjectId, -prebuild.id);
                GameMain.mainPlayer.controller.actionInspect.NotifyObjectKill(packet.ObjectId > 0 ? EObjectType.None : EObjectType.Prebuild, Math.Abs(packet.ObjectId));
            }
            if (packet.ObjectId > 0)
            {
                // Release binding-owned stats before native removal. Later lifecycle packets
                // must neither release them twice nor write stale HP into a reused entity slot.
                Retire(factory, state, PoolKind.Entity, packet.ObjectId, packet.EntityGeneration);
                Retire(factory, state, PoolKind.Turret, packet.ObjectId, packet.TurretGeneration);
                ClearDestroyedStationStorage(factory, packet.ObjectId);
                factory.RemoveEntityWithComponents(packet.ObjectId, false);
            }
            else
            {
                factory.prebuildPool[-packet.ObjectId].ruinId = 0; // The new prebuild retains the host ruin.
                factory.RemovePrebuildWithComponents(-packet.ObjectId);
            }
            // Ruins/drop rewards are independently server-owned. Replaying KillEntityFinally
            // here would create duplicate ruins and repeat resource side effects.
            factory.OnKillObject(prebuild.id, packet.ObjectId);
            state.Applied = packet.Sequence;
        }
        catch (Exception error)
        {
            throw Quarantine(state, factory, packet, error);
        }
    }

    /// <summary>
    ///     Stops a planet from applying more deaths and tells the player why.
    /// </summary>
    /// <remarks>
    ///     Past the first mutation the death has no rollback: the prebuild is allocated, the
    ///     connections are cleared and the entity may still be there, so replaying the packet cannot
    ///     repair it and applying the next deaths only walks the pools further apart (2026-11-03:
    ///     one interrupted death on planet 6301 produced a stream of identity and allocator
    ///     mismatches plus a replica inbox overflow). Quarantining keeps the failure to one packet
    ///     and one report; the factory itself is only repaired by a reload (reconnect).
    /// </remarks>
    private static Exception Quarantine(State state, PlanetFactory factory, BuildingDeathPacket packet, Exception error)
    {
        var first = !state.Broken;
        state.Broken = true;
        if (first)
        {
            Diagnostics.Error("death-apply:" + factory.planetId,
                () => $"[factory] building death apply failed planet={packet.PlanetId} object={packet.ObjectId} proto={packet.ProtoId} sequence={packet.Sequence}; the planet stops applying replication until it is reloaded", error);
            try
            {
                var warning = string.Format(
                    "(Desync) Building death on planet {0} could not be applied. Reconnect to reload the factory.".Translate(),
                    factory.planet?.displayName);
                Log.Warn(warning);
                if (!Multiplayer.IsDedicated) WarningManager.DisplayTemporaryWarning(warning, 15000);
            }
            catch (Exception)
            {
                // A headless or not yet initialised UI must not replace the original failure.
            }
        }
        return error;
    }

    private static void ClearDestroyedStationStorage(PlanetFactory factory, int entityId)
    {
        var stationId = factory.entityPool[entityId].stationId;
        var stations = factory.transport?.stationPool;
        if (stationId <= 0 || stations == null || stationId >= stations.Length) return;
        var station = stations[stationId];
        if (station == null || station.id != stationId || station.storage == null) return;
        // Native KillEntityFinally runs ThrowItemsInEntity before RemoveEntityWithComponents.
        // Clients skip ThrowItemsInEntity (drops are server-owned), so zero storage counts here
        // to stop RemoveStationComponent -> SetStationStorage from attempting local refunds.
        for (var i = 0; i < station.storage.Length; i++)
        {
            station.storage[i].count = 0;
            station.storage[i].inc = 0;
        }
    }

    private static void Retire(PlanetFactory factory, State state, PoolKind kind, int id, long generation)
    {
        if (generation <= 0) return;
        var runtime = Multiplayer.Session.AuthorityRuntime;
        var scope = new ScopeKey(kind, factory.planetId);
        var key = ObjectKey.Create(runtime.Identity.Epoch, kind, factory.planetId, id, generation);
        runtime.ApplyContext.Run(new ApplyScope(scope), () => runtime.WorldReplica.MirrorObserver.OnMemberRemoved(scope, key));
        state.Retired[(kind, id)] = generation;
    }
}
