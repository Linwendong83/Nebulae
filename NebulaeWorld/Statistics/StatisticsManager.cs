#region

using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.DataStructures;
using NebulaeModel.Logger;
using NebulaeModel.Networking;
using NebulaeModel.Packets.Statistics;
using NebulaeModel.Utils;
using UnityEngine;
#pragma warning disable IDE0007 // Use implicit type
#pragma warning disable IDE1006 // Naming rule

#endregion

namespace NebulaeWorld.Statistics;

internal class StatisticsManager : IDisposable
{
    public readonly ToggleSwitch IsIncomingRequest = new();
    private readonly ThreadSafe threadSafe = new();
    private Dictionary<int, int> factoryIndexMap = new();
    private PlanetData[] planetDataMap = [];

    // Per-second 6-tick bucket accumulator (10 buckets x 6 ticks = 60 ticks).
    private long windowStartTick = -1;
    private long windowLastTick = -1;
    private int currentBucketIndex = -1;
    private readonly Dictionary<int, FactoryAccumulator>[] bucketAccum = CreateBucketAccumulators();
    private readonly Dictionary<ushort, long> viewerSnapshotTicks = new();
    private readonly Dictionary<ushort, SnapshotPrefix> viewerSnapshotPrefixes = new();
    private long lastUpdateTime;
    private long[] lastEnergyStored = [];

    private static Dictionary<int, FactoryAccumulator>[] CreateBucketAccumulators()
    {
        var arr = new Dictionary<int, FactoryAccumulator>[StatisticalSnapShot.MaxBucketsPerSecond];
        for (var i = 0; i < arr.Length; i++) arr[i] = new Dictionary<int, FactoryAccumulator>();
        return arr;
    }

    private sealed class FactoryAccumulator
    {
        public long PowerGen, PowerCon, PowerCha, PowerDis, PowerExp, Hash;
        public readonly Dictionary<ushort, long> Prod = new();
        public readonly Dictionary<ushort, long> Cons = new();

        public bool HasAnyChange => PowerGen != 0 || PowerCon != 0 || PowerCha != 0 || PowerDis != 0 || PowerExp != 0 || Hash != 0 || Prod.Count > 0 || Cons.Count > 0;
    }

    /// <summary>
    /// The part of one aligned bucket that was already captured when a viewer took its full
    /// snapshot. It is subtracted from the bucket before replaying the ticks after the snapshot.
    /// </summary>
    private sealed class SnapshotPrefix
    {
        public long BucketStartTick;
        public StatisticalSnapShot.Bucket Bucket;
    }
    private readonly UIReferenceSpeedTip referenceSpeedTip;
    public LocalReferenceStatistics LocalReferences { get; } = new();
    private RefSpeedTipEntryData[] referenceEntryScratch;
    private RefSpeedSubTipEntryData[] referenceSubScratch;

    // Mecha production and consumption statistics are reported by the client once per vanilla call,
    // which fires on every crafted item and every mined node. They are netted per item here and sent
    // together, so a mining trip is one message instead of one per item touched.
    private readonly Dictionary<int, int> pendingMechaStats = [];
    private long lastMechaStatTick;
    private const int MECHA_STAT_INTERVAL_TICKS = 30;

    public bool IsStatisticsNeeded { get; set; }
    public long[] PowerEnergyStoredData { get; set; }
    public int FactoryCount { get; set; }
    public int TechHashedFor10Frames { get; set; }
    public bool HasActiveAutomaticResearch { get; set; }
    public bool HasSnapshot { get; private set; }
    private long lastSyncedTick = -1;
    public long LastSyncedTick => lastSyncedTick;
    public void UpdateSyncedTick(long tick) { if (tick >= 0) lastSyncedTick = tick; }

    public static long DisplayTick()
    {
        if (!Multiplayer.IsActive || Multiplayer.Session.IsServer)
        {
            return GameMain.gameTick;
        }
        var synced = Multiplayer.Session.Statistics?.LastSyncedTick ?? -1;
        return synced >= 0 ? synced : GameMain.gameTick;
    }

    public Action<StatisticsExtraDataPacket> ExtraDataImporter { get; set; }
    private StatisticsExtraDataPacket pendingExtra;
    public void BeginStatisticsRequest() { HasSnapshot = false; pendingExtra = null; lastSyncedTick = -1; }

    /// <summary>
    ///     Record one mecha statistic for the next report. A later entry for the same item replaces the
    ///     running total rather than adding a message, so producing and consuming the same item within
    ///     one interval nets out.
    /// </summary>
    public void RegisterMechaStat(int itemId, int itemCount)
    {
        pendingMechaStats.TryGetValue(itemId, out var total);
        pendingMechaStats[itemId] = total + itemCount;
    }

    /// <summary>
    ///     Report the accumulated mecha statistics. Called once per tick, and only sends when the
    ///     interval has passed, so a quiet player sends nothing at all.
    /// </summary>
    public void SendMechaStatsIfNeeded(long time)
    {
        if (pendingMechaStats.Count == 0)
        {
            return;
        }
        if (time - lastMechaStatTick < MECHA_STAT_INTERVAL_TICKS)
        {
            return;
        }
        lastMechaStatTick = time;

        var itemId = new List<int>(pendingMechaStats.Count);
        var itemCount = new List<int>(pendingMechaStats.Count);
        foreach (var pair in pendingMechaStats)
        {
            // A net change of zero says nothing, so it is not worth a message.
            if (pair.Value == 0)
            {
                continue;
            }
            itemId.Add(pair.Key);
            itemCount.Add(pair.Value);
        }
        pendingMechaStats.Clear();

        if (itemId.Count == 0)
        {
            return;
        }
        Multiplayer.Session.Network.SendPacket(new PlayerMechaStatBatchPacket(itemId.ToArray(), itemCount.ToArray()));
    }

    public void ReceiveExtraData(StatisticsExtraDataPacket packet)
    {
        if (!HasSnapshot)
            pendingExtra = new StatisticsExtraDataPacket(packet.FactoryCount, (byte[])packet.BinaryData.Clone());
        else ExtraDataImporter?.Invoke(packet);
    }

    public StatisticsManager()
    {
        var gameObject = GameObject.Find("UI Root/Overlay Canvas/In Game/Top Tips/Item Reference Speed Tips/ref-speed-tip");
        if (gameObject == null)
        {
            Log.Warn("StatisticsManager: Can't find ref-speed-tip!");
        }
        else
        {
            referenceSpeedTip = gameObject.GetComponent<UIReferenceSpeedTip>();
            if (referenceSpeedTip == null)
            {
                Log.Warn("StatisticsManager: Can't find UIReferenceSpeedTip component!");
            }
        }
    }

    public void Dispose()
    {
        ClearCapturedData();
        lastSyncedTick = -1;
        planetDataMap = null;
        factoryIndexMap = null;
        GC.SuppressFinalize(this);
    }

    private Locker GetRequestors(out Dictionary<ushort, NebulaeConnection> requestors)
    {
        return threadSafe.Requestors.GetLocked(out requestors);
    }

    private void ClearCapturedData()
    {
        windowStartTick = -1;
        windowLastTick = -1;
        currentBucketIndex = -1;
        for (var i = 0; i < bucketAccum.Length; i++) bucketAccum[i].Clear();
        viewerSnapshotTicks.Clear();
        viewerSnapshotPrefixes.Clear();
    }

    public void CaptureStatisticalSnapshot()
    {
        if (!IsStatisticsNeeded || GameMain.statistics?.production == null)
        {
            return;
        }
        var tick = GameMain.gameTick;
        if (windowStartTick < 0 || tick < windowStartTick)
        {
            if (windowStartTick >= 0) ClearCapturedData();
            windowStartTick = tick;
            windowLastTick = tick - 1;
        }
        // One capture per tick: a repeated GameTickCharts hook must not add the registers twice.
        if (tick <= windowLastTick) return;
        // Buckets are aligned to absolute ticks ending at tick % 6 == 0, exactly like vanilla's
        // Level-1 rollover. The first captured tick may be mid-bucket (a window that started after
        // a viewer opened at an arbitrary tick); the client replay splits by the present tick count.
        var firstBucketStart = StatisticalSnapShot.BucketStart(windowStartTick);
        var bucketIdx = (int)((StatisticalSnapShot.BucketStart(tick) - firstBucketStart) / StatisticalSnapShot.BucketTicks);
        if (bucketIdx < 0) bucketIdx = 0;
        if (bucketIdx >= StatisticalSnapShot.MaxBucketsPerSecond)
        {
            // Never fold an overdue window into the last bucket: that would corrupt every replay.
            ClearCapturedData();
            windowStartTick = tick;
            windowLastTick = tick - 1;
            bucketIdx = 0;
        }
        windowLastTick = tick;
        currentBucketIndex = bucketIdx;
        var map = bucketAccum[bucketIdx];

        var factoryNum = GameMain.data.factoryCount;
        // Vanilla FactoryProductionStat.GameTick iterates ItemProto.itemIds (which includes
        // 11901..11903), not all 12000 register slots (M11).
        var itemIds = ItemProto.itemIds;
        if (itemIds == null) return;
        for (var i = 0; i < factoryNum; i++)
        {
            var stat = GameMain.statistics.production.factoryStatPool[i];
            if (stat == null) continue;

            var anyPower = stat.powerGenRegister != 0 || stat.powerConRegister != 0 ||
                           stat.powerChaRegister != 0 || stat.powerDisRegister != 0 ||
                           stat.powerExpRegister != 0 || stat.hashRegister != 0;
            FactoryAccumulator acc = null;
            if (anyPower)
            {
                if (!map.TryGetValue(i, out acc)) map[i] = acc = new FactoryAccumulator();
                acc.PowerGen += stat.powerGenRegister;
                acc.PowerCon += stat.powerConRegister;
                acc.PowerCha += stat.powerChaRegister;
                acc.PowerDis += stat.powerDisRegister;
                acc.PowerExp += stat.powerExpRegister;
                acc.Hash += stat.hashRegister;
            }
            var registerLen = stat.productRegister.Length;
            for (var j = 0; j < itemIds.Length; j++)
            {
                var itemId = itemIds[j];
                if (itemId <= 0 || itemId >= registerLen) continue;
                var p = stat.productRegister[itemId];
                if (p != 0)
                {
                    if (acc == null && !map.TryGetValue(i, out acc)) map[i] = acc = new FactoryAccumulator();
                    acc.Prod.TryGetValue((ushort)itemId, out var cur);
                    acc.Prod[(ushort)itemId] = cur + p;
                }
                var c = stat.consumeRegister[itemId];
                if (c != 0)
                {
                    if (acc == null && !map.TryGetValue(i, out acc)) map[i] = acc = new FactoryAccumulator();
                    acc.Cons.TryGetValue((ushort)itemId, out var cur);
                    acc.Cons[(ushort)itemId] = cur + c;
                }
            }
        }
    }

    public void SendBroadcastIfNeeded(long time)
    {
        if (!IsStatisticsNeeded || time % 60 != 0 || lastUpdateTime == time)
        {
            return;
        }
        lastUpdateTime = time;
        using (GetRequestors(out var requestors))
        {
            if (requestors.Count <= 0)
            {
                return;
            }
            var factoryNum = GameMain.data.factoryCount;
            if (FactoryCount != factoryNum)
            {
                // Incremental factory registration replaces ExportAllData (saves hundreds of MB spike).
                var oldCount = FactoryCount;
                var addedCount = Math.Max(0, factoryNum - oldCount);
                if (addedCount > 0)
                {
                    var indices = new int[addedCount];
                    var planets = new int[addedCount];
                    for (var i = 0; i < addedCount; i++)
                    {
                        var idx = oldCount + i;
                        indices[i] = idx;
                        planets[i] = GameMain.data.factories[idx]?.planetId ?? 0;
                    }
                    FactoryCount = factoryNum;
                    var addedEncoded = Multiplayer.Session.Network.WriteOnce(new StatisticsFactoryAddedPacket(indices, planets));
                    foreach (var player in requestors) player.Value.SendRawPacket(addedEncoded);
                }
                else
                {
                    FactoryCount = factoryNum;
                }
            }

            // Build aggregated 1s batch. Its replay span is exactly the ticks captured since the
            // previous broadcast; an empty window replays nothing instead of injecting 60 zero ticks.
            var hasWindow = windowStartTick >= 0 && windowLastTick >= windowStartTick;
            var batch = new StatisticalSnapShot
            {
                StartTick = hasWindow ? windowStartTick : time + 1,
                TickCount = hasWindow
                    ? (ushort)Math.Min(StatisticalSnapShot.MaxTickCount, windowLastTick - windowStartTick + 1)
                    : (ushort)0
            };
            var usedBuckets = Math.Min(bucketAccum.Length, currentBucketIndex + 1);
            for (var b = 0; b < usedBuckets; b++)
            {
                var map = bucketAccum[b];
                if (map.Count == 0) continue;
                var bucket = new StatisticalSnapShot.Bucket { BucketIndex = (byte)b };
                foreach (var pair in map)
                {
                    var acc = pair.Value;
                    if (!acc.HasAnyChange) continue;
                    bucket.Factories.Add(BuildFactoryDelta(pair.Key, acc));
                }
                if (!bucket.IsEmpty) batch.Buckets.Add(bucket);
            }

            // Sample EnergyStored at 1 Hz (matching vanilla discarding the first 59 ticks).
            if (lastEnergyStored.Length < factoryNum) Array.Resize(ref lastEnergyStored, factoryNum);
            for (var i = 0; i < factoryNum; i++)
            {
                var factory = GameMain.data.factories[i];
                var stored = ComputeStoredEnergy(factory);
                if (stored != lastEnergyStored[i])
                {
                    lastEnergyStored[i] = stored;
                    batch.EnergyStored.Add(new StatisticalSnapShot.EnergyEntry(i, stored));
                }
            }

            // Reuse one serialized packet across all viewers whose snapshot precedes this window.
            byte[] fullEncoded = null;
            foreach (var player in requestors)
            {
                if (viewerSnapshotTicks.TryGetValue(player.Key, out var snapTick) && snapTick >= batch.StartTick)
                {
                    var filtered = batch.FilterAfter(snapTick);
                    if (viewerSnapshotPrefixes.TryGetValue(player.Key, out var prefix) &&
                        filtered.TickCount > 0 && filtered.Buckets.Count > 0 &&
                        filtered.Buckets[0].BucketIndex == 0 &&
                        StatisticalSnapShot.BucketStart(filtered.StartTick) == prefix.BucketStartTick)
                    {
                        SubtractBucket(filtered.Buckets[0], prefix.Bucket);
                        if (filtered.Buckets[0].IsEmpty) filtered.Buckets.RemoveAt(0);
                    }
                    viewerSnapshotTicks.Remove(player.Key);
                    viewerSnapshotPrefixes.Remove(player.Key);
                    if (filtered.TickCount == 0 && filtered.EnergyStored.Count == 0) continue;
                    using var fw = new BinaryUtils.Writer();
                    filtered.Export(fw.BinaryWriter);
                    player.Value.SendPacket(new StatisticUpdateDataPacket(fw.CloseAndGetBytes()));
                }
                else
                {
                    viewerSnapshotTicks.Remove(player.Key);
                    viewerSnapshotPrefixes.Remove(player.Key);
                    if (batch.TickCount == 0 && batch.EnergyStored.Count == 0) continue;
                    if (fullEncoded == null)
                    {
                        using var writer = new BinaryUtils.Writer();
                        batch.Export(writer.BinaryWriter);
                        fullEncoded = Multiplayer.Session.Network.WriteOnce(new StatisticUpdateDataPacket(writer.CloseAndGetBytes()));
                    }
                    player.Value.SendRawPacket(fullEncoded);
                }
            }
            ClearCapturedData();
        }
    }

    private static StatisticalSnapShot.FactoryDelta BuildFactoryDelta(int factoryId, FactoryAccumulator acc)
    {
        var fd = new StatisticalSnapShot.FactoryDelta { FactoryId = factoryId };
        if (acc.PowerGen != 0) { fd.RegMask |= StatisticalSnapShot.MaskPowerGen; fd.PowerGen = acc.PowerGen; }
        if (acc.PowerCon != 0) { fd.RegMask |= StatisticalSnapShot.MaskPowerCon; fd.PowerCon = acc.PowerCon; }
        if (acc.PowerCha != 0) { fd.RegMask |= StatisticalSnapShot.MaskPowerCha; fd.PowerCha = acc.PowerCha; }
        if (acc.PowerDis != 0) { fd.RegMask |= StatisticalSnapShot.MaskPowerDis; fd.PowerDis = acc.PowerDis; }
        if (acc.PowerExp != 0) { fd.RegMask |= StatisticalSnapShot.MaskPowerExp; fd.PowerExp = acc.PowerExp; }
        if (acc.Hash != 0) { fd.RegMask |= StatisticalSnapShot.MaskHash; fd.Hash = acc.Hash; }
        foreach (var p in acc.Prod)
            if (p.Value != 0) fd.ProdChanges.Add(new StatisticalSnapShot.ProductionChangeStruct(true, p.Key, p.Value));
        foreach (var c in acc.Cons)
            if (c.Value != 0) fd.ProdChanges.Add(new StatisticalSnapShot.ProductionChangeStruct(false, c.Key, c.Value));
        return fd;
    }

    private static long ComputeStoredEnergy(PlanetFactory factory)
    {
        var powerSystem = factory?.powerSystem;
        var netPool = powerSystem?.netPool;
        if (netPool == null) return 0;
        long stored = 0;
        var cursor = Math.Min(powerSystem.netCursor, netPool.Length);
        // Vanilla skips slot 0 and freed networks leave null holes; never dereference those.
        for (var n = 1; n < cursor; n++)
        {
            var network = netPool[n];
            if (network != null && network.id != 0) stored += network.energyStored;
        }
        return stored;
    }

    /// <summary>
    /// Removes the ticks that were already included in a viewer's full snapshot from the first
    /// boundary bucket of its filtered batch.
    /// </summary>
    private static void SubtractBucket(StatisticalSnapShot.Bucket target, StatisticalSnapShot.Bucket prefix)
    {
        if (prefix?.Factories == null || prefix.Factories.Count == 0) return;
        var prefixById = new Dictionary<int, StatisticalSnapShot.FactoryDelta>(prefix.Factories.Count);
        for (var i = 0; i < prefix.Factories.Count; i++) prefixById[prefix.Factories[i].FactoryId] = prefix.Factories[i];
        for (var i = target.Factories.Count - 1; i >= 0; i--)
        {
            var fd = target.Factories[i];
            if (!prefixById.TryGetValue(fd.FactoryId, out var pre)) continue;
            SubtractRegister(ref fd.PowerGen, ref fd.RegMask, StatisticalSnapShot.MaskPowerGen, pre.PowerGen, pre.RegMask);
            SubtractRegister(ref fd.PowerCon, ref fd.RegMask, StatisticalSnapShot.MaskPowerCon, pre.PowerCon, pre.RegMask);
            SubtractRegister(ref fd.PowerCha, ref fd.RegMask, StatisticalSnapShot.MaskPowerCha, pre.PowerCha, pre.RegMask);
            SubtractRegister(ref fd.PowerDis, ref fd.RegMask, StatisticalSnapShot.MaskPowerDis, pre.PowerDis, pre.RegMask);
            SubtractRegister(ref fd.PowerExp, ref fd.RegMask, StatisticalSnapShot.MaskPowerExp, pre.PowerExp, pre.RegMask);
            SubtractRegister(ref fd.Hash, ref fd.RegMask, StatisticalSnapShot.MaskHash, pre.Hash, pre.RegMask);
            if (pre.ProdChanges.Count > 0)
            {
                var sub = new Dictionary<long, long>(pre.ProdChanges.Count);
                for (var c = 0; c < pre.ProdChanges.Count; c++)
                {
                    var ch = pre.ProdChanges[c];
                    var key = ProductKey(ch.IsProduction, ch.ProductId);
                    sub.TryGetValue(key, out var sum);
                    sub[key] = sum + ch.Amount;
                }
                for (var c = fd.ProdChanges.Count - 1; c >= 0; c--)
                {
                    var ch = fd.ProdChanges[c];
                    if (!sub.TryGetValue(ProductKey(ch.IsProduction, ch.ProductId), out var value)) continue;
                    var remaining = ch.Amount - value;
                    if (remaining == 0) fd.ProdChanges.RemoveAt(c);
                    else fd.ProdChanges[c] = new StatisticalSnapShot.ProductionChangeStruct(ch.IsProduction, ch.ProductId, remaining);
                }
            }
            if (fd.RegMask == 0 && fd.ProdChanges.Count == 0) target.Factories.RemoveAt(i);
        }
    }

    private static long ProductKey(bool isProduction, ushort productId) => ((long)(isProduction ? 1 : 0) << 16) | productId;

    private static void SubtractRegister(ref long value, ref byte mask, byte bit, long prefixValue, byte prefixMask)
    {
        if ((prefixMask & bit) != 0) value -= prefixValue;
        if (value == 0) mask = (byte)(mask & ~bit);
        else mask |= bit;
    }

    public void RecordViewerSnapshotTick(ushort playerId, long snapshotTick)
    {
        using (GetRequestors(out _))
        {
            viewerSnapshotTicks[playerId] = snapshotTick;
            viewerSnapshotPrefixes.Remove(playerId);
            // A viewer that opens while the window is being captured already has every tick through
            // snapshotTick in its full snapshot. Remember the part of the partially captured aligned
            // bucket that precedes that cut so it can be subtracted from this viewer's first batch.
            if (!IsStatisticsNeeded || windowStartTick < 0 || snapshotTick != windowLastTick ||
                snapshotTick < windowStartTick || snapshotTick - windowStartTick >= StatisticalSnapShot.MaxTickCount)
                return;
            var firstBucketStart = StatisticalSnapShot.BucketStart(windowStartTick);
            var bucketIdx = (int)((StatisticalSnapShot.BucketStart(snapshotTick) - firstBucketStart) / StatisticalSnapShot.BucketTicks);
            if (bucketIdx < 0 || bucketIdx >= bucketAccum.Length || bucketIdx > currentBucketIndex) return;
            // At the end of an aligned bucket there is nothing after the snapshot inside that bucket.
            if (StatisticalSnapShot.TickOffsetInBucket(snapshotTick) == StatisticalSnapShot.BucketTicks - 1) return;
            var map = bucketAccum[bucketIdx];
            if (map.Count == 0) return;
            var prefix = new StatisticalSnapShot.Bucket { BucketIndex = (byte)bucketIdx };
            foreach (var pair in map)
            {
                if (!pair.Value.HasAnyChange) continue;
                prefix.Factories.Add(BuildFactoryDelta(pair.Key, pair.Value));
            }
            if (prefix.Factories.Count == 0) return;
            viewerSnapshotPrefixes[playerId] = new SnapshotPrefix { BucketStartTick = StatisticalSnapShot.BucketStart(snapshotTick), Bucket = prefix };
        }
    }

    public void ImportAddedFactories(int[] factoryIndices, int[] planetIds)
    {
        if (factoryIndices == null || planetIds == null || factoryIndices.Length != planetIds.Length) return;
        var stats = GameMain.statistics;
        for (var i = 0; i < factoryIndices.Length; i++)
        {
            var idx = factoryIndices[i];
            if (idx < 0) continue;
            if (stats.production.factoryStatPool.Length <= idx)
                Array.Resize(ref stats.production.factoryStatPool, idx + 1);
            if (stats.production.factoryStatPool[idx] == null)
            {
                stats.production.factoryStatPool[idx] = new FactoryProductionStat();
                stats.production.factoryStatPool[idx].Init();
            }
            if (planetDataMap.Length <= idx)
                Array.Resize(ref planetDataMap, idx + 1);
            var pd = GameMain.galaxy?.PlanetById(planetIds[i]);
            if (pd != null)
            {
                planetDataMap[idx] = pd;
                factoryIndexMap[pd.id] = idx;
            }
            if (idx + 1 > FactoryCount) FactoryCount = idx + 1;
        }
        UIRoot.instance?.uiGame?.statWindow?.RefreshAll();
    }

    public void RegisterPlayer(NebulaeConnection nebulaeConnection, ushort playerId)
    {
        using (GetRequestors(out var requestors))
        {
            requestors[playerId] = nebulaeConnection;
        }

        // A new (or reopened) viewer needs the full EnergyStored values once, even when they are steady.
        lastEnergyStored = Array.Empty<long>();

        if (IsStatisticsNeeded)
        {
            return;
        }
        ClearCapturedData();
        IsStatisticsNeeded = true;
    }

    public void UnRegisterPlayer(ushort playerId)
    {
        using (GetRequestors(out var requestors))
        {
            viewerSnapshotTicks.Remove(playerId);
            viewerSnapshotPrefixes.Remove(playerId);
            if (requestors.Remove(playerId) && requestors.Count == 0)
            {
                IsStatisticsNeeded = false;
            }
        }
    }

    public void ExportAllData(BinaryWriter bw, long snapshotTick = -1)
    {
        var Stats = GameMain.statistics;
        // Do not write this shared host watermark here: FactoryCount tracks which factory-added
        // packets were broadcast to existing viewers. Advancing it from a viewer snapshot would
        // suppress the StatisticsFactoryAddedPacket that existing viewers still need.
        bw.Write(GameMain.data.factoryCount);

        //Export planetId data
        for (var i = 0; i < GameMain.data.factoryCount; i++)
        {
            bw.Write(GameMain.data.factories[i].planetId);
        }

        //Export production statistics for every planet
        for (var i = 0; i < GameMain.data.factoryCount; i++)
        {
            Stats.production.factoryStatPool[i].Export(bw.BaseStream, bw);
        }

        //Export Research statistics
        bw.Write(Stats.techHashedHistory.Length);
        foreach (var t in Stats.techHashedHistory)
        {
            bw.Write(t);
        }

        // Initial EnergyStored values for the new viewer (steady values are not repeated by deltas).
        for (var i = 0; i < GameMain.data.factoryCount; i++)
        {
            bw.Write(ComputeStoredEnergy(GameMain.data.factories[i]));
        }

        // Host tick at which this snapshot was captured so client detail graphs stay aligned with synced cursors.
        bw.Write(snapshotTick >= 0 ? snapshotTick : GameMain.gameTick);
    }

    public void ImportAllData(BinaryReader br)
    {
        var Stats = GameMain.statistics;
        FactoryCount = br.ReadInt32();
        if (FactoryCount < 0 || FactoryCount > GameMain.galaxy.starCount * 100) throw new InvalidDataException("Invalid statistics factory count.");
        factoryIndexMap.Clear();
        if (Stats.production.factoryStatPool.Length < FactoryCount) Array.Resize(ref Stats.production.factoryStatPool, FactoryCount);
        if (planetDataMap.Length < FactoryCount)
        {
            Array.Resize(ref planetDataMap, FactoryCount);
        }

        //Import planet data
        for (var i = 0; i < FactoryCount; i++)
        {
            var pd = GameMain.galaxy.PlanetById(br.ReadInt32());
            if (pd == null) throw new InvalidDataException("Unknown statistics planet.");
            planetDataMap[i] = pd;
            factoryIndexMap[pd.id] = i;
        }

        //Import Factory statistics
        for (var i = 0; i < FactoryCount; i++)
        {
            if (Stats.production.factoryStatPool[i] == null)
            {
                Stats.production.factoryStatPool[i] = new FactoryProductionStat();
                Stats.production.factoryStatPool[i].Init();
            }
            Stats.production.factoryStatPool[i].Import(br.BaseStream, br);
        }

        //Import Research Statistics
        var num = br.ReadInt32();
        if (num < 0 || num > 1000000) throw new InvalidDataException("Invalid research statistics count.");
        if (num > Stats.techHashedHistory.Length)
        {
            Stats.techHashedHistory = new int[num];
        }
        for (var i = 0; i < num; i++)
        {
            Stats.techHashedHistory[i] = br.ReadInt32();
        }

        var stored = new long[FactoryCount];
        for (var i = 0; i < FactoryCount; i++) stored[i] = br.ReadInt64();
        PowerEnergyStoredData = stored;

        // ExportAllData always appends the capture tick; the snapshot stream is not seekable,
        // so consume it unconditionally instead of probing Position/Length.
        UpdateSyncedTick(br.ReadInt64());

        //Refresh the view
        HasSnapshot = true;
        if (pendingExtra != null) { ExtraDataImporter?.Invoke(pendingExtra); pendingExtra = null; }
        UIRoot.instance.uiGame.statWindow.RefreshAll();
    }

    public int GetFactoryIndex(PlanetData planet)
    {
        if (factoryIndexMap.TryGetValue(planet.id, out var factoryIndex))
        {
            return factoryIndex;
        }
        return -1;
    }

    public bool HasFactory(PlanetData planet)
    {
        return factoryIndexMap.ContainsKey(planet.id);
    }

    public long UpdateTotalChargedEnergy(int factoryIndex)
    {
        if (PowerEnergyStoredData == null || factoryIndex >= PowerEnergyStoredData.Length) return 0;
        return PowerEnergyStoredData[factoryIndex];
    }

    public void GetReferenceSpeedTip(BinaryWriter bw, int itemId, int astroFilter, int itemCycle, int productionProtoId)
    {
        if (referenceSpeedTip == null) return;

        var tmpItemId = referenceSpeedTip.itemId;
        var tmpAstroFilter = referenceSpeedTip.astroFilter;
        var tmpItemCycle = referenceSpeedTip.itemCycle;
        var tmpProductionProtoId = referenceSpeedTip.productionProtoId;
        var tmpEntries = referenceSpeedTip.loadedEntryDatas;
        var tmpSubEntries = referenceSpeedTip.loadedSubTipDatas;
        referenceSpeedTip.loadedEntryDatas = referenceEntryScratch ??= new RefSpeedTipEntryData[12000];
        var astroCapacity = GalaxyLimits.AstroCapacity(GameMain.galaxy.starCount);
        if (referenceSubScratch == null || referenceSubScratch.Length < astroCapacity)
            Array.Resize(ref referenceSubScratch, astroCapacity);
        referenceSpeedTip.loadedSubTipDatas = referenceSubScratch;

        try
        {

            referenceSpeedTip.itemId = itemId;
            referenceSpeedTip.astroFilter = astroFilter;
            referenceSpeedTip.itemCycle = (UIReferenceSpeedTip.EItemCycle)itemCycle;
            referenceSpeedTip.productionProtoId = productionProtoId;
            CalculateReferenceSpeedTip();

            var list = new List<int>();
            for (var i = 0; i < referenceSpeedTip.loadedEntryDatas.Length; i++)
            {
                if (referenceSpeedTip.loadedEntryDatas[i].productionProtoId != 0) list.Add(i);
            }
            bw.Write(list.Count);
            foreach (var index in list)
            {
                ref var ptr = ref referenceSpeedTip.loadedEntryDatas[index];
                bw.Write(index);
                bw.Write(ptr.productionProtoId);
                bw.Write(ptr.normalCount);
                bw.Write(ptr.normalSpeed);
                bw.Write(ptr.useInc2IncCount);
                bw.Write(ptr.useInc2IncSpeed);
                bw.Write(ptr.useInc2AccCount);
                bw.Write(ptr.useInc2AccSpeed);
                bw.Write(ptr.outNetworkCount);
                bw.Write(ptr.outNetworkSpeed);
            }

            list.Clear();
            for (var i = 0; i < referenceSpeedTip.loadedSubTipDatas.Length; i++)
            {
                if (referenceSpeedTip.loadedSubTipDatas[i].astroId != 0) list.Add(i);
            }
            bw.Write(list.Count);
            foreach (var index in list)
            {
                ref var ptr = ref referenceSpeedTip.loadedSubTipDatas[index];
                bw.Write(index);
                bw.Write(ptr.astroId);
                bw.Write(ptr.normalCount);
                bw.Write(ptr.normalSpeed);
                bw.Write(ptr.useInc2IncCount);
                bw.Write(ptr.useInc2IncSpeed);
                bw.Write(ptr.useInc2AccCount);
                bw.Write(ptr.useInc2AccSpeed);
                bw.Write(ptr.outNetworkCount);
                bw.Write(ptr.outNetworkSpeed);
            }

        }
        finally
        {
            referenceSpeedTip.loadedEntryDatas = tmpEntries;
            referenceSpeedTip.loadedSubTipDatas = tmpSubEntries;
            referenceSpeedTip.itemId = tmpItemId;
            referenceSpeedTip.astroFilter = tmpAstroFilter;
            referenceSpeedTip.itemCycle = tmpItemCycle;
            referenceSpeedTip.productionProtoId = tmpProductionProtoId;
        }
    }

    public void SetReferenceSpeedTip(BinaryReader br, int itemId, int astroFilter, int itemCycle, int productionProtoId)
    {
        if (referenceSpeedTip == null) return;
        GalaxyLimits.EnsureReferenceCapacity(referenceSpeedTip);
        if (referenceSpeedTip.itemId != itemId || referenceSpeedTip.astroFilter != astroFilter || (int)referenceSpeedTip.itemCycle != itemCycle) return;
        if (productionProtoId != 0 && referenceSpeedTip.productionProtoId != productionProtoId) return;

        Array.Clear(referenceSpeedTip.loadedEntryDatas, 0, referenceSpeedTip.loadedEntryDatas.Length);
        var listCount = br.ReadInt32();
        for (var i = 0; i < listCount; i++)
        {
            var index = br.ReadInt32();
            ref var ptr = ref referenceSpeedTip.loadedEntryDatas[index];
            ptr.productionProtoId = br.ReadInt32();
            ptr.normalCount = br.ReadInt32();
            ptr.normalSpeed = br.ReadSingle();
            ptr.useInc2IncCount = br.ReadInt32();
            ptr.useInc2IncSpeed = br.ReadSingle();
            ptr.useInc2AccCount = br.ReadInt32();
            ptr.useInc2AccSpeed = br.ReadSingle();
            ptr.outNetworkCount = br.ReadInt32();
            ptr.outNetworkSpeed = br.ReadSingle();
        }
        // Refresh UI
        RefreshReferenceSpeedTipEntries();

        if (productionProtoId != 0 && referenceSpeedTip.productionProtoId == productionProtoId)
        {
            Array.Clear(referenceSpeedTip.loadedSubTipDatas, 0, referenceSpeedTip.loadedSubTipDatas.Length);
            listCount = br.ReadInt32();
            for (var i = 0; i < listCount; i++)
            {
                var index = br.ReadInt32();
                ref var ptr = ref referenceSpeedTip.loadedSubTipDatas[index];
                ptr.astroId = br.ReadInt32();
                ptr.normalCount = br.ReadInt32();
                ptr.normalSpeed = br.ReadSingle();
                ptr.useInc2IncCount = br.ReadInt32();
                ptr.useInc2IncSpeed = br.ReadSingle();
                ptr.useInc2AccCount = br.ReadInt32();
                ptr.useInc2AccSpeed = br.ReadSingle();
                ptr.outNetworkCount = br.ReadInt32();
                ptr.outNetworkSpeed = br.ReadSingle();
            }
            referenceSpeedTip.RefreshSubEntries();
        }
    }

    private void CalculateReferenceSpeedTip()
    {
        // Part of UIReferenceSpeedTip.SetSubTip
        if (referenceSpeedTip == null) return;

        if (referenceSpeedTip.loadedEntryDatas == null)
        {
            referenceSpeedTip.loadedEntryDatas = new RefSpeedTipEntryData[12000];
        }
        GalaxyLimits.EnsureReferenceCapacity(referenceSpeedTip);
        Array.Clear(referenceSpeedTip.loadedEntryDatas, 0, referenceSpeedTip.loadedEntryDatas.Length);
        Array.Clear(referenceSpeedTip.loadedSubTipDatas, 0, referenceSpeedTip.loadedSubTipDatas.Length);
        var data = GameMain.data;
        var history = data.history;
        var itemProto = LDB.items.Select(2313);
        var array = ((itemProto != null) ? itemProto.prefabDesc.incItemId : null);
        var num = 0;
        if (array != null)
        {
            for (var i = 0; i < array.Length; i++)
            {
                if (history.ItemUnlocked(array[i]))
                {
                    var itemProto2 = LDB.items.Select(array[i]);
                    if (itemProto2 != null && itemProto2.Ability > num)
                    {
                        num = itemProto2.Ability;
                    }
                }
            }
        }
        var incMulti = 1f + (float)Cargo.incTableMilli[num];
        var accMulti = 1f + (float)Cargo.accTableMilli[num];
        var maxStack = 1;
        if (history.TechUnlocked(1607))
        {
            maxStack = 4;
        }
        var inserterStackOutput = history.inserterStackOutput;
        var stationPilerLevel = history.stationPilerLevel;
        if (inserterStackOutput > maxStack)
        {
            maxStack = inserterStackOutput;
        }
        if (inserterStackOutput > maxStack)
        {
            maxStack = stationPilerLevel;
        }
        if (referenceSpeedTip.astroFilter == 0)
        {
            var factoryCount = data.factoryCount;
            for (var j = 0; j < factoryCount; j++)
            {
                referenceSpeedTip.AddEntryDataWithFactory(data.factories[j], incMulti, accMulti, maxStack, referenceSpeedTip.productionProtoId);
            }
        }
        else if (referenceSpeedTip.astroFilter % 100 == 0)
        {
            var starData = data.galaxy.StarById(referenceSpeedTip.astroFilter / 100);
            if (starData != null)
            {
                var planets = starData.planets;
                for (var k = 0; k < starData.planetCount; k++)
                {
                    var planetData = planets[k];
                    if (planetData != null && planetData.factory != null)
                    {
                        referenceSpeedTip.AddEntryDataWithFactory(data.factories[planetData.factoryIndex], incMulti, accMulti, maxStack, referenceSpeedTip.productionProtoId);
                    }
                }
            }
            else
            {
                var factoryCount = data.factoryCount;
                for (var l = 0; l < factoryCount; l++)
                {
                    referenceSpeedTip.AddEntryDataWithFactory(data.factories[l], incMulti, accMulti, maxStack, referenceSpeedTip.productionProtoId);
                }
            }
        }
        else
        {
            var planetData = data.galaxy.PlanetById(referenceSpeedTip.astroFilter);
            if (planetData != null && planetData.factory != null)
            {
                referenceSpeedTip.AddEntryDataWithFactory(planetData.factory, incMulti, accMulti, maxStack, referenceSpeedTip.productionProtoId);
            }
        }
    }

    private void RefreshReferenceSpeedTipEntries()
    {
        // Lower part of UIReferenceSpeedTip.SetTip
        if (referenceSpeedTip == null) return;

        ItemProto[] dataArray = LDB.items.dataArray;
        referenceSpeedTip.activeEntryCount = 0;
        float num5 = 0f;
        int num6 = (int)referenceSpeedTip.entryPrefab.rectTrans.anchoredPosition.y;
        int num7 = (int)(referenceSpeedTip.entryPrefab.rectTrans.rect.width + 0.5f);
        for (int m = 0; m < dataArray.Length; m++)
        {
            if (referenceSpeedTip.loadedEntryDatas[dataArray[m].ID].productionProtoId != 0)
            {
                if (referenceSpeedTip.activeEntryCount >= referenceSpeedTip.entries.Count)
                {
                    UIReferenceSpeedTipEntry uireferenceSpeedTipEntry = UnityEngine.Object.Instantiate(referenceSpeedTip.entryPrefab, referenceSpeedTip.entryPrefab.rectTrans.parent);
                    referenceSpeedTip.entries.Add(uireferenceSpeedTipEntry);
                }
                ref RefSpeedTipEntryData ptr = ref referenceSpeedTip.loadedEntryDatas[dataArray[m].ID];
                referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].gameObject.SetActive(true);
                referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].entryData = ptr;
                referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].Refresh();
                referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].rectTrans.anchoredPosition = new Vector2(referenceSpeedTip.entryPrefab.rectTrans.anchoredPosition.x, (float)num6);
                num6 -= referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].entryHeight;
                if (num7 < referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].entryWidth)
                {
                    num7 = referenceSpeedTip.entries[referenceSpeedTip.activeEntryCount].entryWidth;
                }
                num5 += ptr.normalSpeed + ptr.useInc2IncSpeed + ptr.useInc2AccSpeed + ptr.outNetworkSpeed;
                referenceSpeedTip.activeEntryCount++;
            }
        }
        for (int n = referenceSpeedTip.activeEntryCount; n < referenceSpeedTip.entries.Count; n++)
        {
            referenceSpeedTip.entries[n].gameObject.SetActive(false);
        }
        if (referenceSpeedTip.activeEntryCount == 0)
        {
            referenceSpeedTip.zeroCountTipText.gameObject.SetActive(true);
            if (referenceSpeedTip.itemCycle == UIReferenceSpeedTip.EItemCycle.Production)
            {
                referenceSpeedTip.zeroCountTipText.text = "参考速率无生产设施".Translate();
            }
            else if (referenceSpeedTip.itemCycle == UIReferenceSpeedTip.EItemCycle.Consumption)
            {
                referenceSpeedTip.zeroCountTipText.text = "参考速率无消耗设施".Translate();
            }
            num6 -= (int)(referenceSpeedTip.zeroCountTipText.rectTransform.rect.height + 0.5f);
        }
        else
        {
            referenceSpeedTip.zeroCountTipText.gameObject.SetActive(false);
        }
        referenceSpeedTip.totalSpeedText.text = ((long)(num5 + 0.5f)).ToString("#,##0") + " / min";
        if (referenceSpeedTip.itemCycle == UIReferenceSpeedTip.EItemCycle.Production)
        {
            referenceSpeedTip.totalSpeedLabel.color = referenceSpeedTip.productColor;
            referenceSpeedTip.totalSpeedText.color = referenceSpeedTip.productColor;
        }
        else if (referenceSpeedTip.itemCycle == UIReferenceSpeedTip.EItemCycle.Consumption)
        {
            referenceSpeedTip.totalSpeedLabel.color = referenceSpeedTip.consumeColor;
            referenceSpeedTip.totalSpeedText.color = referenceSpeedTip.consumeColor;
        }
        else
        {
            referenceSpeedTip.totalSpeedLabel.color = Color.white;
            referenceSpeedTip.totalSpeedText.color = Color.white;
        }
        referenceSpeedTip.rectTrans.SetParent(UIRoot.instance.itemReferenceSpeedTipTransform, true);
        referenceSpeedTip.rectTrans.sizeDelta = new Vector2(num7 + 20f, (float)(-(float)num6) + 2f);
        Rect rect = UIRoot.instance.itemReferenceSpeedTipTransform.rect;
        float num8 = Mathf.RoundToInt(rect.width);
        float num9 = Mathf.RoundToInt(rect.height);
        Vector2 anchoredPosition = referenceSpeedTip.rectTrans.anchoredPosition;
        float num10 = referenceSpeedTip.rectTrans.anchorMin.x * num8 + anchoredPosition.x;
        float num11 = referenceSpeedTip.rectTrans.anchorMin.y * num9 + anchoredPosition.y;
        Rect rect2 = referenceSpeedTip.rectTrans.rect;
        rect2.x += num10;
        rect2.y += num11;
        Vector2 zero = Vector2.zero;
        if (rect2.xMin < 0f)
        {
            zero.x -= rect2.xMin;
        }
        if (rect2.yMin < 0f)
        {
            zero.y -= rect2.yMin;
        }
        if (rect2.xMax > num8)
        {
            zero.x -= rect2.xMax - num8;
        }
        if (rect2.yMax > num9)
        {
            zero.y -= rect2.yMax - num9;
        }
        Vector2 vector2 = anchoredPosition + zero;
        vector2 = new Vector2(Mathf.Round(vector2.x), Mathf.Round(vector2.y));
        referenceSpeedTip.rectTrans.anchoredPosition = vector2;
    }

    private sealed class ThreadSafe
    {
        internal readonly Dictionary<ushort, NebulaeConnection> Requestors = new();
    }
}
