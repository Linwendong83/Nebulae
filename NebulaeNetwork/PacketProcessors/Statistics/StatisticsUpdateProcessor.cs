#region

using System;
using System.Collections.Generic;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.Statistics;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Statistics;

internal class StatisticsUpdateProcessor : PacketProcessor<StatisticUpdateDataPacket>
{
    protected override void ProcessPacket(StatisticUpdateDataPacket packet, NebulaeConnection conn)
    {
        if (IsHost || packet.StatisticsBinaryData == null) return;
        using (Multiplayer.Session.Statistics.IsIncomingRequest.On())
        {
            using var reader = new BinaryUtils.Reader(packet.StatisticsBinaryData);
            var batch = StatisticalSnapShot.Import(reader.BinaryReader);
            var itemChanged = false;
            ref var productionStats = ref GameMain.statistics.production.factoryStatPool;
            var factoryCount = Math.Max(Multiplayer.Session.Statistics.FactoryCount, productionStats.Length);

            // Apply 1 Hz EnergyStored updates.
            if (batch.EnergyStored.Count > 0)
            {
                var stored = Multiplayer.Session.Statistics.PowerEnergyStoredData;
                if (stored == null || stored.Length < factoryCount)
                {
                    Array.Resize(ref stored, factoryCount);
                    Multiplayer.Session.Statistics.PowerEnergyStoredData = stored;
                }
                for (var i = 0; i < batch.EnergyStored.Count; i++)
                {
                    var entry = batch.EnergyStored[i];
                    if (entry.FactoryId < 0) continue;
                    if (entry.FactoryId >= stored.Length)
                    {
                        Array.Resize(ref stored, entry.FactoryId + 1);
                        Multiplayer.Session.Statistics.PowerEnergyStoredData = stored;
                    }
                    stored[entry.FactoryId] = entry.EnergyStored;
                }
            }

            // Build lookup from bucketIndex -> bucket for O(1) access during tick replay.
            var bucketMap = new Dictionary<int, StatisticalSnapShot.Bucket>(batch.Buckets.Count);
            for (var i = 0; i < batch.Buckets.Count; i++)
                bucketMap[batch.Buckets[i].BucketIndex] = batch.Buckets[i];

            var activeFactories = new Dictionary<int, StatisticalSnapShot.FactoryDelta>();
            var activeProd = new Dictionary<int, long>();
            var activeCons = new Dictionary<int, long>();

            // Advance each tick in [StartTick, StartTick + TickCount - 1] cleanly so idle ticks decay
            // and all Level-1..5 rollover boundaries stay bit-exact with the host. Buckets are aligned
            // to absolute 6-tick boundaries; a partially replayed first/last bucket is split over the
            // number of ticks actually replayed (after the viewer's snapshot cut or the window start).
            var endTick = batch.StartTick + batch.TickCount - 1;
            var firstBucketStart = StatisticalSnapShot.BucketStart(batch.StartTick);
            for (var t = 0; t < batch.TickCount; t++)
            {
                var tick = batch.StartTick + t;
                var bucketIdx = (int)((StatisticalSnapShot.BucketStart(tick) - firstBucketStart) / StatisticalSnapShot.BucketTicks);
                if (bucketIdx < 0 || bucketIdx >= StatisticalSnapShot.MaxBucketsPerSecond) continue;
                var bucketStart = firstBucketStart + (long)bucketIdx * StatisticalSnapShot.BucketTicks;
                var firstKeptTick = Math.Max(bucketStart, batch.StartTick);
                var lastKeptTick = Math.Min(bucketStart + StatisticalSnapShot.BucketTicks - 1, endTick);
                var slotsInBucket = (int)(lastKeptTick - firstKeptTick + 1);
                var slotInBucket = (int)(tick - firstKeptTick);
                activeFactories.Clear();
                if (bucketMap.TryGetValue(bucketIdx, out var bucket))
                {
                    for (var bi = 0; bi < bucket.Factories.Count; bi++)
                    {
                        var fd = bucket.Factories[bi];
                        activeFactories[fd.FactoryId] = fd;
                    }
                }

                for (var fid = 0; fid < factoryCount; fid++)
                {
                    if (fid >= productionStats.Length) break;
                    var stat = productionStats[fid];
                    if (stat == null) continue;

                    StatisticalSnapShot.FactoryDelta fd = null;
                    activeFactories.TryGetValue(fid, out fd);

                    // Ensure newly produced items have ProductStat entries before updating Level-0 ring buffers.
                    activeProd.Clear();
                    activeCons.Clear();
                    if (fd != null)
                    {
                        for (var c = 0; c < fd.ProdChanges.Count; c++)
                        {
                            var ch = fd.ProdChanges[c];
                            var val = StatisticalSnapShot.SplitSlot(ch.Amount, slotInBucket, slotsInBucket);
                            if (ch.IsProduction)
                            {
                                activeProd[ch.ProductId] = val;
                                if (stat.productIndices[ch.ProductId] <= 0 && val > 0)
                                {
                                    stat.productIndices[ch.ProductId] = stat.productCursor;
                                    stat.CreateProductStat(ch.ProductId);
                                    stat.itemChanged = true;
                                }
                            }
                            else
                            {
                                activeCons[ch.ProductId] = val;
                                if (stat.productIndices[ch.ProductId] <= 0 && val > 0)
                                {
                                    stat.productIndices[ch.ProductId] = stat.productCursor;
                                    stat.CreateProductStat(ch.ProductId);
                                    stat.itemChanged = true;
                                }
                            }
                        }
                    }

                    // Advance only active created products (not all 250 ItemProto.itemIds).
                    for (var pid = 1; pid < stat.productCursor; pid++)
                    {
                        var prod = stat.productPool[pid];
                        if (prod == null) continue;
                        var itemId = prod.itemId;
                        activeProd.TryGetValue(itemId, out var pVal);
                        activeCons.TryGetValue(itemId, out var cVal);
                        var count = prod.count;
                        var cursor = prod.cursor;
                        var total = prod.total;
                        var pCur = cursor[0];
                        var pDelta = (int)pVal - count[pCur];
                        count[pCur] = (int)pVal;
                        total[0] += pDelta;
                        total[6] += pVal;
                        cursor[0] = pCur + 1 >= 600 ? pCur + 1 - 600 : pCur + 1;

                        var cCur = cursor[6];
                        var cDelta = (int)cVal - count[cCur];
                        count[cCur] = (int)cVal;
                        total[7] += cDelta;
                        total[13] += cVal;
                        cursor[6] = cCur + 1 >= 4200 ? cCur + 1 - 600 : cCur + 1;
                    }

                    // Advance powerPool[0..5] including powerExpRegister (index 5).
                    var pool = stat.powerPool;
                    for (var j = 0; j < pool.Length; j++)
                    {
                        long v = 0;
                        if (fd != null)
                        {
                            v = j switch
                            {
                                0 => StatisticalSnapShot.SplitSlot(fd.PowerGen, slotInBucket, slotsInBucket),
                                1 => StatisticalSnapShot.SplitSlot(fd.PowerCon, slotInBucket, slotsInBucket),
                                2 => StatisticalSnapShot.SplitSlot(fd.PowerCha, slotInBucket, slotsInBucket),
                                3 => StatisticalSnapShot.SplitSlot(fd.PowerDis, slotInBucket, slotsInBucket),
                                4 => StatisticalSnapShot.SplitSlot(fd.Hash, slotInBucket, slotsInBucket),
                                5 => StatisticalSnapShot.SplitSlot(fd.PowerExp, slotInBucket, slotsInBucket),
                                _ => 0
                            };
                        }
                        var ps = pool[j];
                        var energy = ps.energy;
                        var total = ps.total;
                        var cursor = ps.cursor;
                        var cur = cursor[0];
                        total[0] += v - energy[cur];
                        energy[cur] = v;
                        total[6] += v;
                        cursor[0] = cur + 1 >= 600 ? cur + 1 - 600 : cur + 1;
                    }

                    if (tick % 6 == 0L) stat.ComputeTheMiddleLevel(1);
                    if (tick % 60 == 0L) stat.ComputeTheMiddleLevel(2);
                    if (tick % 360 == 0L) stat.ComputeTheMiddleLevel(3);
                    if (tick % 3600 == 0L) stat.ComputeTheMiddleLevel(4);
                    if (tick % 36000 == 0L) stat.ComputeTheMiddleLevel(5);
                    itemChanged |= stat.itemChanged;
                    stat.itemChanged = false;
                }
            }

            if (batch.TickCount > 0)
            {
                Multiplayer.Session.Statistics.UpdateSyncedTick(endTick);
            }
            if (itemChanged) UIRoot.instance.uiGame.statWindow.OnItemChange();
        }
    }
}
