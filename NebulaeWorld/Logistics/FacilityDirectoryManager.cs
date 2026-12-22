using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking;
using NebulaeModel.Packets.Logistics.ControlPanel;
using UnityEngine;

namespace NebulaeWorld.Logistics;

internal sealed class FacilityDirectoryManager : IDisposable
{
    private readonly HashSet<object> consumers = new();
    private readonly HashSet<INebulaeConnection> viewers = new();
    private readonly Dictionary<INebulaeConnection, FacilityRowsSubscription> rows = new();
    private readonly Dictionary<INebulaeConnection, Dictionary<string, byte[]>> sentRows = new();
    private readonly Dictionary<INebulaeConnection, HashSet<long>> initializedRows = new();
    private readonly Dictionary<int, List<FacilityDirectoryEntry>> byPlanet = new();
    private readonly Dictionary<int, ulong> planetHashes = new();
    private readonly HashSet<int> dirtyPlanets = new();
    private readonly object dirtyGate = new();
    private readonly List<FacilityDirectoryEntry> entries = new();
    private readonly List<UIControlPanelObjectEntry> matchedEntries = new();
    private (int Index, int AstroId, int ObjId, EControlPanelEntryType Type)[] lastRows = [];
    private FacilityDirectoryPacket snapshot;
    private float lastUpdate;
    private float lastFullAudit;
    private int generation;
    private string rowTargets = "";
    public long Revision { get; private set; }
    public bool HasSnapshot { get; private set; }
    public Action<INebulaeConnection, LCPObjectEntryRequest> SendRow { get; set; }

    public void MarkPlanetDirty(int planetId)
    {
        // Storage deltas can be recorded from a simulation worker while the main thread scans.
        if (planetId > 0) lock (dirtyGate) dirtyPlanets.Add(planetId);
    }

    public void Subscribe(object consumer)
    {
        if (!consumers.Add(consumer) || consumers.Count != 1) return;
        Multiplayer.Session.Network.SendPacket(new FacilityDirectoryRequest { Subscribe = true });
    }
    public void Unsubscribe(object consumer)
    {
        if (consumers.Remove(consumer) && consumers.Count == 0)
            Multiplayer.Session.Network.SendPacket(new FacilityDirectoryRequest { Subscribe = false });
    }
    public void Subscribe(INebulaeConnection connection, bool subscribe)
    {
        if (!subscribe) { Remove(connection); return; }
        if (viewers.Contains(connection)) return;
        Capture(fullScan: true);
        viewers.Add(connection);
        connection.SendPacket(snapshot);
    }
    public void SetRows(INebulaeConnection connection, FacilityRowsSubscription packet)
    {
        var count = packet.Indices?.Length ?? -1;
        if (count < 0 || count > 512 || packet.Planets?.Length != count || packet.Entities?.Length != count || packet.Types?.Length != count) return;
        if (count == 0) { rows.Remove(connection); sentRows.Remove(connection); initializedRows.Remove(connection); return; }
        // Serializer reuses packet instances and arrays; subscriptions own their copy.
        rows[connection] = new FacilityRowsSubscription
        {
            Generation = packet.Generation,
            Indices = (int[])packet.Indices.Clone(),
            Planets = (int[])packet.Planets.Clone(),
            Entities = (int[])packet.Entities.Clone(),
            Types = (short[])packet.Types.Clone()
        };
        sentRows.Remove(connection);
        initializedRows.Remove(connection);
        PublishRows(connection, rows[connection]);
    }
    public void Remove(INebulaeConnection connection) { viewers.Remove(connection); rows.Remove(connection); sentRows.Remove(connection); initializedRows.Remove(connection); }
    public void Update()
    {
        var now = Time.realtimeSinceStartup;
        if (now - lastUpdate < 1) return;
        lastUpdate = now;
        foreach (var connection in viewers.Where(c => !c.IsAlive).ToArray()) Remove(connection);
        foreach (var connection in rows.Keys.Where(c => !c.IsAlive).ToArray()) Remove(connection);
        if (viewers.Count > 0)
        {
            var fullAudit = now - lastFullAudit >= 10f;
            if (fullAudit) lastFullAudit = now;
            bool hasDirty;
            lock (dirtyGate) hasDirty = dirtyPlanets.Count > 0;
            if (hasDirty || fullAudit) Capture(fullAudit);
        }
        FlushRows();
    }
    internal void FlushRows() { foreach (var pair in rows) PublishRows(pair.Key, pair.Value); }
    private void PublishRows(INebulaeConnection connection, FacilityRowsSubscription subscription)
    {
        if (!initializedRows.TryGetValue(connection, out var initSet))
            initializedRows[connection] = initSet = new HashSet<long>();
        for (var i = 0; i < subscription.Indices.Length; i++)
        {
            var initKey = ((long)subscription.Generation << 32) | (uint)subscription.Indices[i];
            var needsInit = initSet.Add(initKey);
            SendRow?.Invoke(connection, new LCPObjectEntryRequest
            {
                Generation = subscription.Generation,
                Index = subscription.Indices[i],
                AstroId = subscription.Planets[i],
                ObjId = needsInit ? -subscription.Entities[i] : subscription.Entities[i],
                EntryType = subscription.Types[i]
            });
        }
    }
    public void SendChanged<T>(INebulaeConnection connection, T packet, int astroId, int objId) where T : class, new()
    {
        if (!sentRows.TryGetValue(connection, out var sent)) sentRows[connection] = sent = new Dictionary<string, byte[]>();
        var key = typeof(T).Name + ":" + astroId + ":" + objId;
        var bytes = Multiplayer.Session.Network.WriteOnce(packet);
        if (sent.TryGetValue(key, out var previous) && FieldDeltaCodec.Equal(bytes, previous)) return;
        sent[key] = bytes;
        connection.SendRawPacket(bytes);
    }
    public void SendChanged<T>(INebulaeConnection connection, T packet, int index) where T : class, new() =>
        SendChanged(connection, packet, 0, index);
    public void UpdateVisibleRows(UIControlPanelWindow window)
    {
        // Gather the visible remote rows without sorting or allocating. The panel can sit
        // open for a long time, and the old Where/OrderBy/ToArray/string.Join ran on every
        // single frame it was open.
        matchedEntries.Clear();
        if (window.active)
        {
            foreach (var entry in window.objectEntryPool)
            {
                if (entry == null || !entry.active) continue;
                var target = entry.target;
                if (GameMain.galaxy.PlanetById(target.astroId)?.factory != null) continue;
                if (target.objId <= 0 || target.entryType == EControlPanelEntryType.Marker) continue;
                matchedEntries.Add(entry);
            }
        }

        // Fast path: same membership, same pool order and same values as the last send.
        if (matchedEntries.Count == lastRows.Length)
        {
            var unchanged = true;
            for (var i = 0; i < matchedEntries.Count; i++)
            {
                var entry = matchedEntries[i];
                var row = lastRows[i];
                if (entry.index != row.Index || entry.target.astroId != row.AstroId ||
                    entry.target.objId != row.ObjId || entry.target.entryType != row.Type)
                {
                    unchanged = false;
                    break;
                }
            }
            if (unchanged) return;
        }

        // Slow path: values, membership or pool order changed. The ordered signature keeps
        // the comparison order-insensitive, exactly like the original one.
        var targets = matchedEntries.OrderBy(e => e.index).ToArray();
        var signature = string.Join(";", targets.Select(e => $"{e.index}:{e.target.astroId}:{e.target.objId}:{(int)e.target.entryType}"));
        if (signature != rowTargets)
        {
            rowTargets = signature;
            Multiplayer.Session.Network.SendPacket(new FacilityRowsSubscription
            {
                Generation = ++generation,
                Indices = targets.Select(e => e.index).ToArray(),
                Planets = targets.Select(e => e.target.astroId).ToArray(),
                Entities = targets.Select(e => e.target.objId).ToArray(),
                Types = targets.Select(e => (short)e.target.entryType).ToArray()
            });
        }
        lastRows = matchedEntries.Select(e => (e.index, e.target.astroId, e.target.objId, e.target.entryType)).ToArray();
    }
    public bool AcceptRow(int packetGeneration) => packetGeneration == generation;

    private void Capture(bool fullScan)
    {
        var changedPlanets = new List<int>();
        var hadSnapshot = snapshot != null;
        if (fullScan || snapshot == null)
        {
            var seenPlanets = new HashSet<int>();
            if (GameMain.data?.factories != null)
            {
                for (var f = 0; f < GameMain.data.factoryCount; f++)
                {
                    var factory = GameMain.data.factories[f];
                    if (factory == null) continue;
                    seenPlanets.Add(factory.planetId);
                    var list = CapturePlanetEntries(factory);
                    var hash = ComputePlanetHash(list);
                    if (!planetHashes.TryGetValue(factory.planetId, out var prevHash) || prevHash != hash)
                    {
                        byPlanet[factory.planetId] = list;
                        planetHashes[factory.planetId] = hash;
                        changedPlanets.Add(factory.planetId);
                    }
                }
            }
            foreach (var removed in planetHashes.Keys.Where(p => !seenPlanets.Contains(p)).ToArray())
            {
                byPlanet.Remove(removed);
                planetHashes.Remove(removed);
                changedPlanets.Add(removed);
            }
            lock (dirtyGate) dirtyPlanets.Clear();
        }
        else
        {
            int[] dirty;
            lock (dirtyGate)
            {
                dirty = dirtyPlanets.ToArray();
                dirtyPlanets.Clear();
            }
            foreach (var planetId in dirty)
            {
                var factory = GameMain.galaxy?.PlanetById(planetId)?.factory;
                if (factory == null)
                {
                    if (planetHashes.Remove(planetId))
                    {
                        byPlanet.Remove(planetId);
                        changedPlanets.Add(planetId);
                    }
                    continue;
                }
                var list = CapturePlanetEntries(factory);
                var hash = ComputePlanetHash(list);
                if (!planetHashes.TryGetValue(planetId, out var prevHash) || prevHash != hash)
                {
                    byPlanet[planetId] = list;
                    planetHashes[planetId] = hash;
                    changedPlanets.Add(planetId);
                }
            }
        }

        if (hadSnapshot && changedPlanets.Count == 0) return;

        // Rebuild full grouped snapshot for new subscribers. The host revision always moves with
        // it, even while nobody is subscribed, so a viewer that took this snapshot never ignores
        // the next update as "already seen".
        var nextRevision = Math.Max(Revision, snapshot?.Revision ?? 0) + 1;
        using (var writer = new BinaryUtils.Writer())
        {
            var bw = writer.BinaryWriter;
            VarInt.WriteVarUInt(bw, (ulong)byPlanet.Count);
            foreach (var pair in byPlanet)
            {
                VarInt.WriteVarUInt(bw, (ulong)pair.Key);
                VarInt.WriteVarUInt(bw, (ulong)pair.Value.Count);
                for (var i = 0; i < pair.Value.Count; i++) pair.Value[i].WriteCompact(bw, includePlanetId: false);
            }
            snapshot = new FacilityDirectoryPacket { Revision = nextRevision, Data = writer.CloseAndGetBytes() };
        }
        Revision = nextRevision;

        if (viewers.Count == 0) return;

        // Send only changed planets to existing viewers. This also applies to the periodic full
        // audit: every planet is rescanned/hashed, but only planets whose hash changed are sent.
        if (hadSnapshot && changedPlanets.Count > 0)
        {
            using var dw = new BinaryUtils.Writer();
            var dbw = dw.BinaryWriter;
            VarInt.WriteVarUInt(dbw, (ulong)changedPlanets.Count);
            foreach (var pid in changedPlanets)
            {
                VarInt.WriteVarUInt(dbw, (ulong)pid);
                if (byPlanet.TryGetValue(pid, out var list))
                {
                    VarInt.WriteVarUInt(dbw, (ulong)list.Count);
                    for (var i = 0; i < list.Count; i++) list[i].WriteCompact(dbw, includePlanetId: false);
                }
                else
                {
                    VarInt.WriteVarUInt(dbw, 0);
                }
            }
            var delta = new FacilityDirectoryDeltaPacket { Revision = Revision, Data = dw.CloseAndGetBytes() };
            var encodedDelta = Multiplayer.Session.Network.WriteOnce(delta);
            foreach (var viewer in viewers) viewer.SendRawPacket(encodedDelta);
            return;
        }

        var encodedFull = Multiplayer.Session.Network.WriteOnce(snapshot);
        foreach (var viewer in viewers) viewer.SendRawPacket(encodedFull);
    }

    private static ulong ComputePlanetHash(List<FacilityDirectoryEntry> list)
    {
        var hash = 14695981039346656037UL;
        void Mix(long v) { hash ^= (ulong)v; hash *= 1099511628211UL; }
        void MixStr(string s)
        {
            if (string.IsNullOrEmpty(s)) { Mix(0); return; }
            Mix(s.Length);
            for (var i = 0; i < s.Length; i++) Mix(s[i]);
        }
        Mix(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i];
            Mix(e.EntityId); Mix(e.Id); Mix(e.GId); Mix(e.ProtoId); Mix((int)e.Type);
            MixStr(e.Name); MixStr(e.Tags); MixStr(e.Comment); Mix(e.PlayerMode); Mix(e.StorageMode);
            Mix(e.Items.Length);
            for (var j = 0; j < e.Items.Length; j++) { Mix(e.Items[j]); Mix(e.LocalModes[j]); Mix(e.RemoteModes[j]); }
        }
        return hash;
    }

    internal static List<FacilityDirectoryEntry> CapturePlanetEntries(PlanetFactory factory)
    {
        var result = new List<FacilityDirectoryEntry>();
        var transport = factory.transport;
        for (var i = 1; i < transport.stationCursor; i++)
        {
            var station = transport.stationPool[i];
            if (station == null || station.id != i) continue;
            var type = station.isStellar ? (station.isCollector ? EControlPanelEntryType.OrbitCollector : EControlPanelEntryType.InterstellarStation) :
                (station.isVeinCollector ? EControlPanelEntryType.VeinCollector : EControlPanelEntryType.LocalStation);
            var entry = Entry(factory, station.entityId, i, type); entry.GId = station.gid;
            var storage = station.storage ?? Array.Empty<StationStore>();
            entry.Items = new int[storage.Length]; entry.LocalModes = new int[storage.Length]; entry.RemoteModes = new int[storage.Length];
            for (var s = 0; s < storage.Length; s++)
            {
                entry.Items[s] = storage[s].itemId;
                entry.LocalModes[s] = (int)storage[s].localLogic;
                entry.RemoteModes[s] = (int)storage[s].remoteLogic;
            }
            result.Add(entry);
        }
        for (var i = 1; i < transport.dispenserCursor; i++)
        {
            var dispenser = transport.dispenserPool[i];
            if (dispenser == null || dispenser.id != i) continue;
            var entry = Entry(factory, dispenser.entityId, i, EControlPanelEntryType.Dispenser);
            entry.Items = new[] { dispenser.filter }; entry.LocalModes = new[] { 0 }; entry.RemoteModes = new[] { 0 };
            entry.PlayerMode = (int)dispenser.playerMode; entry.StorageMode = (int)dispenser.storageMode; result.Add(entry);
        }
        var markers = factory.digitalSystem.markers;
        for (var i = 1; i < markers.cursor; i++)
        {
            var marker = markers[i]; if (marker == null || marker.id != i) continue;
            var entry = Entry(factory, marker.entityId, i, EControlPanelEntryType.Marker);
            entry.Name = marker.name; entry.Tags = marker.tags ?? ""; entry.Comment = factory.ReadMarkerComment(i); result.Add(entry);
        }
        return result;
    }

    internal static List<FacilityDirectoryEntry> CaptureEntries()
    {
        var result = new List<FacilityDirectoryEntry>();
        if (GameMain.data?.factories == null) return result;
        for (var f = 0; f < GameMain.data.factoryCount; f++)
        {
            var factory = GameMain.data.factories[f];
            if (factory != null) result.AddRange(CapturePlanetEntries(factory));
        }
        return result;
    }
    private static FacilityDirectoryEntry Entry(PlanetFactory factory, int entity, int id, EControlPanelEntryType type) =>
        new()
        {
            PlanetId = factory.planetId,
            EntityId = entity,
            Id = id,
            Type = type,
            ProtoId = factory.entityPool[entity].protoId,
            Name = factory.ReadExtraInfoOnEntity(entity) ?? ""
        };

    public void Receive(FacilityDirectoryPacket packet)
    {
        if (packet.Revision <= Revision || packet.Data == null) return;
        using var reader = new BinaryUtils.Reader(packet.Data);
        var br = reader.BinaryReader;
        var planetCount = checked((int)VarInt.ReadVarUInt(br));
        if (planetCount < 0 || planetCount > 100000) throw new InvalidDataException("Invalid facility planet count");
        byPlanet.Clear();
        entries.Clear();
        for (var p = 0; p < planetCount; p++)
        {
            var planetId = checked((int)VarInt.ReadVarUInt(br));
            var count = checked((int)VarInt.ReadVarUInt(br));
            if (count < 0 || count > 100000) throw new InvalidDataException("Invalid facility count");
            var list = new List<FacilityDirectoryEntry>(count);
            for (var i = 0; i < count; i++) list.Add(FacilityDirectoryEntry.ReadCompact(br, planetId));
            byPlanet[planetId] = list;
            entries.AddRange(list);
        }
        Revision = packet.Revision; HasSnapshot = true;
        RefreshUi();
    }

    public void ReceiveDelta(FacilityDirectoryDeltaPacket packet)
    {
        if (packet.Revision <= Revision || packet.Data == null) return;
        using var reader = new BinaryUtils.Reader(packet.Data);
        var br = reader.BinaryReader;
        var planetCount = checked((int)VarInt.ReadVarUInt(br));
        if (planetCount < 0 || planetCount > 100000) throw new InvalidDataException("Invalid facility delta planet count");
        for (var p = 0; p < planetCount; p++)
        {
            var planetId = checked((int)VarInt.ReadVarUInt(br));
            var count = checked((int)VarInt.ReadVarUInt(br));
            if (count == 0)
            {
                byPlanet.Remove(planetId);
                continue;
            }
            if (count > 100000) throw new InvalidDataException("Invalid facility delta count");
            var list = new List<FacilityDirectoryEntry>(count);
            for (var i = 0; i < count; i++) list.Add(FacilityDirectoryEntry.ReadCompact(br, planetId));
            byPlanet[planetId] = list;
        }
        entries.Clear();
        foreach (var list in byPlanet.Values) entries.AddRange(list);
        Revision = packet.Revision; HasSnapshot = true;
        RefreshUi();
    }

    private static void RefreshUi()
    {
        var ui = UIRoot.instance?.uiGame;
        if (ui?.controlPanelWindow != null) ui.controlPanelWindow.needDetermineFilterResults = true;
        foreach (var panel in new[] { ui?.stationWindow?.uiRoutePanel, ui?.controlPanelWindow?.stationInspector?.uiRoutePanel })
            if (panel != null && panel.active)
            {
                panel.RefreshSearchEntries();
                if (panel.searchNameInputField.isFocused) panel.OnSearchNameInputChanged(panel.searchNameInputField.text);
            }
    }
    public void DetermineResults(UIControlPanelWindow window)
    {
        var localPlanet = GameMain.localPlanet?.astroId ?? 0; var localStar = GameMain.localStar?.astroId ?? 0;
        // Fresh local configuration wins over the periodically replicated directory.
        var local = CaptureEntries(); var loaded = new HashSet<int>(GameMain.data.factories.Take(GameMain.data.factoryCount).Where(f => f != null).Select(f => f.planetId));
        var all = entries.Where(e => !loaded.Contains(e.PlanetId)).Concat(local).ToArray();
        window.ResetObjectEntryPool(); window.ClearFilterResults(); window.sortedAstros.Clear();
        var groups = all.GroupBy(e => e.PlanetId).ToList();
        if ((window.filter.sortMethod & ControlPanelFilter.ESortMethod.AstroDistance) != 0)
            groups.Sort((a, b) => Distance(a.Key).CompareTo(Distance(b.Key)));
        else groups.Sort((a, b) => a.Key.CompareTo(b.Key));
        foreach (var group in groups)
        {
            var filter = window.filter;
            if (filter.astroFilter != -1 && filter.astroFilter != group.Key && filter.astroFilter != group.Key / 100 * 100 &&
                !(filter.astroFilter == 0 && (group.Key == localPlanet || (localPlanet == 0 && group.Key / 100 * 100 == localStar)))) continue;
            var matched = group.Where(e => e.Matches(filter)).OrderBy(e => Category(e.Type)).ThenBy(e => e.Id).ToList();
            if (matched.Count == 0) continue;
            if ((filter.sortMethod & ControlPanelFilter.ESortMethod.EntityName) != 0)
                matched.Sort((a, b) => Category(a.Type) != Category(b.Type) ? Category(a.Type).CompareTo(Category(b.Type)) : window.CompareEntityName(a.Name, b.Name));
            window.sortedAstros.Add(new ControlPanelAstroData(group.Key, Distance(group.Key)));
            var planet = new ControlPanelTarget(EObjectType.None, 0, group.Key, EControlPanelEntryType.Planet);
            window.AddFilterResult(ref planet, true);
            var visible = group.Key == localPlanet ? !window.astroExpands.Contains(0) : window.astroExpands.Contains(group.Key);
            foreach (var entry in matched)
            {
                var target = new ControlPanelTarget(EObjectType.None, entry.EntityId, entry.PlanetId, entry.Type);
                window.AddFilterResult(ref target, visible);
            }
        }
        window.resultGeneration++; window.needDetermineEntryVisible = true; window.needDetermineFilterResults = false;
        window.ReconnSelectionOnDetermineResults();
    }
    private static double Distance(int planet) => (GameMain.data.spaceSector.galaxyAstros[planet].uPos - GameMain.mainPlayer.uPosition).sqrMagnitude;
    private static int Category(EControlPanelEntryType type) => type <= EControlPanelEntryType.VeinCollector ? 0 : (int)type;
    public IEnumerable<FacilityDirectoryEntry> Search(string text, int planet, bool exact) => entries.Where(e => e.GId > 0 &&
        e.PlanetId != planet && !string.IsNullOrEmpty(e.Name) && (exact ? e.Name == text : e.Name.IndexOf(text, StringComparison.Ordinal) >= 0));
    public void Dispose()
    {
        consumers.Clear();
        viewers.Clear();
        rows.Clear();
        sentRows.Clear();
        initializedRows.Clear();
        byPlanet.Clear();
        planetHashes.Clear();
        lock (dirtyGate) dirtyPlanets.Clear();
        entries.Clear();
        matchedEntries.Clear();
        lastRows = [];
        rowTargets = "";
        snapshot = null;
        lastUpdate = 0;
        lastFullAudit = 0;
        generation = 0;
        Revision = 0;
        HasSnapshot = false;
        SendRow = null;
    }
}
