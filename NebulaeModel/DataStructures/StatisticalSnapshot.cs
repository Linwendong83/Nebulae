#region

using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.Networking;

#endregion

namespace NebulaeModel.DataStructures;

/// <summary>
/// Compact 0.1s (6-tick) aggregated statistics batch (1 second = up to 10 buckets) + 1 Hz EnergyStored.
/// Aligns with vanilla Level-1 (6-tick/bar) for 100% bit-exact 1m/10m/1h/10h/100h/total/power/research views.
/// </summary>
internal sealed class StatisticalSnapShot
{
    public const int BucketTicks = 6;
    public const int MaxBucketsPerSecond = 10;
    public const int MaxTickCount = 60;

    public const byte MaskPowerGen = 1 << 0;
    public const byte MaskPowerCon = 1 << 1;
    public const byte MaskPowerCha = 1 << 2;
    public const byte MaskPowerDis = 1 << 3;
    public const byte MaskPowerExp = 1 << 4;
    public const byte MaskHash = 1 << 5;

    public long StartTick;
    public ushort TickCount;
    public readonly List<Bucket> Buckets = new(MaxBucketsPerSecond);
    public readonly List<EnergyEntry> EnergyStored = new();

    public sealed class Bucket
    {
        public byte BucketIndex;
        public readonly List<FactoryDelta> Factories = new();

        public bool IsEmpty => Factories.Count == 0;
    }

    public sealed class FactoryDelta
    {
        public int FactoryId;
        public byte RegMask;
        public long PowerGen;
        public long PowerCon;
        public long PowerCha;
        public long PowerDis;
        public long PowerExp;
        public long Hash;
        public readonly List<ProductionChangeStruct> ProdChanges = new();

        public bool HasAnyChange => RegMask != 0 || ProdChanges.Count > 0;
    }

    public readonly struct EnergyEntry(int factoryId, long energyStored)
    {
        public readonly int FactoryId = factoryId;
        public readonly long EnergyStored = energyStored;
    }

    public readonly struct ProductionChangeStruct(bool isProduction, ushort productId, long amount)
    {
        public readonly bool IsProduction = isProduction;
        public readonly ushort ProductId = productId;
        public readonly long Amount = amount;
    }

    public void Export(BinaryWriter bw)
    {
        bw.Write(StartTick);
        bw.Write(TickCount);
        bw.Write((byte)BucketTicks);
        bw.Write((byte)Buckets.Count);
        for (var i = 0; i < Buckets.Count; i++)
        {
            var bucket = Buckets[i];
            bw.Write(bucket.BucketIndex);
            VarInt.WriteVarUInt(bw, (ulong)bucket.Factories.Count);
            for (var f = 0; f < bucket.Factories.Count; f++)
            {
                var fd = bucket.Factories[f];
                VarInt.WriteVarUInt(bw, (ulong)fd.FactoryId);
                bw.Write(fd.RegMask);
                if ((fd.RegMask & MaskPowerGen) != 0) bw.Write(fd.PowerGen);
                if ((fd.RegMask & MaskPowerCon) != 0) bw.Write(fd.PowerCon);
                if ((fd.RegMask & MaskPowerCha) != 0) bw.Write(fd.PowerCha);
                if ((fd.RegMask & MaskPowerDis) != 0) bw.Write(fd.PowerDis);
                if ((fd.RegMask & MaskPowerExp) != 0) bw.Write(fd.PowerExp);
                if ((fd.RegMask & MaskHash) != 0) bw.Write(fd.Hash);
                VarInt.WriteVarUInt(bw, (ulong)fd.ProdChanges.Count);
                for (var p = 0; p < fd.ProdChanges.Count; p++)
                {
                    var ch = fd.ProdChanges[p];
                    var packed = (ushort)((ch.IsProduction ? 0x8000 : 0) | (ch.ProductId & 0x7FFF));
                    bw.Write(packed);
                    VarInt.WriteZigZagVarInt(bw, ch.Amount);
                }
            }
        }
        VarInt.WriteVarUInt(bw, (ulong)EnergyStored.Count);
        for (var i = 0; i < EnergyStored.Count; i++)
        {
            var entry = EnergyStored[i];
            VarInt.WriteVarUInt(bw, (ulong)entry.FactoryId);
            bw.Write(entry.EnergyStored);
        }
    }

    public static StatisticalSnapShot Import(BinaryReader br)
    {
        var batch = new StatisticalSnapShot
        {
            StartTick = br.ReadInt64(),
            TickCount = br.ReadUInt16()
        };
        if (batch.TickCount > MaxTickCount)
            throw new InvalidDataException($"Invalid statistics tick count: {batch.TickCount}.");
        var bucketTicks = br.ReadByte();
        if (bucketTicks != BucketTicks)
            throw new InvalidDataException($"Unsupported statistics bucket size: {bucketTicks}.");
        var bucketCount = br.ReadByte();
        if (bucketCount > MaxBucketsPerSecond)
            throw new InvalidDataException($"Invalid statistics bucket count: {bucketCount}.");
        var firstBucketStart = BucketStart(batch.StartTick);
        var endTick = batch.StartTick + batch.TickCount - 1;
        var lastBucketIndex = -1;
        for (var i = 0; i < bucketCount; i++)
        {
            var bucketIndex = br.ReadByte();
            if (bucketIndex >= MaxBucketsPerSecond || bucketIndex <= lastBucketIndex)
                throw new InvalidDataException($"Invalid statistics bucket index: {bucketIndex}.");
            lastBucketIndex = bucketIndex;
            var bucketStart = firstBucketStart + (long)bucketIndex * BucketTicks;
            if (batch.TickCount == 0 || bucketStart + BucketTicks <= batch.StartTick || bucketStart > endTick)
                throw new InvalidDataException("Statistics bucket outside the replay window.");
            var bucket = new Bucket { BucketIndex = bucketIndex };
            var factoryCount = checked((int)VarInt.ReadVarUInt(br));
            if (factoryCount > 100000) throw new InvalidDataException("Invalid statistics factory count.");
            for (var f = 0; f < factoryCount; f++)
            {
                var fd = new FactoryDelta { FactoryId = checked((int)VarInt.ReadVarUInt(br)) };
                if (fd.FactoryId < 0) throw new InvalidDataException("Invalid statistics factory id.");
                fd.RegMask = br.ReadByte();
                if ((fd.RegMask & ~(MaskPowerGen | MaskPowerCon | MaskPowerCha | MaskPowerDis | MaskPowerExp | MaskHash)) != 0)
                    throw new InvalidDataException("Invalid statistics register mask.");
                if ((fd.RegMask & MaskPowerGen) != 0) fd.PowerGen = br.ReadInt64();
                if ((fd.RegMask & MaskPowerCon) != 0) fd.PowerCon = br.ReadInt64();
                if ((fd.RegMask & MaskPowerCha) != 0) fd.PowerCha = br.ReadInt64();
                if ((fd.RegMask & MaskPowerDis) != 0) fd.PowerDis = br.ReadInt64();
                if ((fd.RegMask & MaskPowerExp) != 0) fd.PowerExp = br.ReadInt64();
                if ((fd.RegMask & MaskHash) != 0) fd.Hash = br.ReadInt64();
                var prodCount = checked((int)VarInt.ReadVarUInt(br));
                if (prodCount > 65536) throw new InvalidDataException("Invalid statistics product change count.");
                for (var p = 0; p < prodCount; p++)
                {
                    var packed = br.ReadUInt16();
                    var isProd = (packed & 0x8000) != 0;
                    var itemId = (ushort)(packed & 0x7FFF);
                    if (itemId == 0 || itemId >= 12000)
                        throw new InvalidDataException("Invalid statistics item id.");
                    var amount = VarInt.ReadZigZagVarInt(br);
                    fd.ProdChanges.Add(new ProductionChangeStruct(isProd, itemId, amount));
                }
                bucket.Factories.Add(fd);
            }
            batch.Buckets.Add(bucket);
        }
        var energyCount = checked((int)VarInt.ReadVarUInt(br));
        if (energyCount > 100000) throw new InvalidDataException("Invalid energy stored count.");
        for (var i = 0; i < energyCount; i++)
        {
            var fid = checked((int)VarInt.ReadVarUInt(br));
            if (fid < 0) throw new InvalidDataException("Invalid energy stored factory id.");
            var energy = br.ReadInt64();
            batch.EnergyStored.Add(new EnergyEntry(fid, energy));
        }
        return batch;
    }

    /// <summary>Start tick of the absolute 6-tick bucket containing <paramref name="tick"/>.</summary>
    public static long BucketStart(long tick) => tick - PositiveMod(tick - 1, BucketTicks);

    /// <summary>0..5 position of <paramref name="tick"/> inside its absolute 6-tick bucket.</summary>
    public static int TickOffsetInBucket(long tick) => (int)PositiveMod(tick - 1, BucketTicks);

    private static long PositiveMod(long value, long mod)
    {
        var r = value % mod;
        return r < 0 ? r + mod : r;
    }

    public static long SplitSlot(long sum, int slotIndex) => SplitSlot(sum, slotIndex, BucketTicks);

    /// <summary>
    /// Splits a bucket sum over the ticks that are actually replayed. A first bucket may only
    /// cover the suffix after a viewer's snapshot tick, or the tail of a window that opened mid-bucket,
    /// so the divisor is the number of present ticks and not always 6.
    /// </summary>
    public static long SplitSlot(long sum, int slotIndex, int slots)
    {
        if (slots <= 0 || slotIndex < 0 || slotIndex >= slots) return 0;
        var q = sum / slots;
        var r = sum % slots;
        if (r > 0 && slotIndex < r) return q + 1;
        if (r < 0 && slotIndex < -r) return q - 1;
        return q;
    }

    public static int SplitSlotInt(long sum, int slotIndex) => checked((int)SplitSlot(sum, slotIndex));

    /// <summary>
    /// Returns a copy that replays only ticks strictly after <paramref name="afterTick"/>, rebuilding
    /// <see cref="StartTick"/>/<see cref="TickCount"/> and re-basing bucket indices on the first kept
    /// aligned bucket. The manager trims the boundary bucket sum to the ticks after the snapshot
    /// tick before calling this, because the sum of a partially included bucket is only known there.
    /// </summary>
    public StatisticalSnapShot FilterAfter(long afterTick)
    {
        var endTick = StartTick + TickCount - 1;
        var newStart = Math.Max(StartTick, afterTick + 1);
        if (newStart <= StartTick && TickCount > 0) return this;
        var copy = new StatisticalSnapShot
        {
            StartTick = newStart,
            TickCount = TickCount == 0 || newStart > endTick ? (ushort)0 : checked((ushort)(endTick - newStart + 1))
        };
        copy.EnergyStored.AddRange(EnergyStored);
        if (copy.TickCount == 0) return copy;

        var firstBucketStart = BucketStart(StartTick);
        var shift = (BucketStart(newStart) - firstBucketStart) / BucketTicks;
        for (var i = 0; i < Buckets.Count; i++)
        {
            var b = Buckets[i];
            var bucketStart = firstBucketStart + (long)b.BucketIndex * BucketTicks;
            if (bucketStart + BucketTicks - 1 < newStart || bucketStart > endTick) continue;
            var shifted = b.BucketIndex - shift;
            if (shifted < 0 || shifted >= MaxBucketsPerSecond)
                throw new InvalidDataException("Statistics bucket index outside the filtered window.");
            var target = new Bucket { BucketIndex = (byte)shifted };
            // Deep-copy the factory deltas: the manager trims this viewer's boundary bucket by
            // subtracting its snapshot prefix, and that must not mutate the shared batch.
            for (var f = 0; f < b.Factories.Count; f++)
            {
                var source = b.Factories[f];
                var clone = new FactoryDelta
                {
                    FactoryId = source.FactoryId,
                    RegMask = source.RegMask,
                    PowerGen = source.PowerGen,
                    PowerCon = source.PowerCon,
                    PowerCha = source.PowerCha,
                    PowerDis = source.PowerDis,
                    PowerExp = source.PowerExp,
                    Hash = source.Hash
                };
                clone.ProdChanges.AddRange(source.ProdChanges);
                target.Factories.Add(clone);
            }
            copy.Buckets.Add(target);
        }
        return copy;
    }
}
