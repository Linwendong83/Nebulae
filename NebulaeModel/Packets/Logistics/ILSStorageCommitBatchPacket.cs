using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Logistics;

/// <summary>
/// Star-level batched ILS storage commits using ZigZagVarInt deltas (24B -> ~10B per slot delta)
/// plus decoupled station warper/energy updates.
/// </summary>
[PacketId((ushort)232)]
internal sealed class ILSStorageCommitBatchPacket
{
    public const int MaxCommitsPerBatch = 65536;
    public const int MaxDeltasPerCommit = 256;

    [WireOrder(0)] public int StarId { get; set; }
    [WireOrder(1)] public byte[] Data { get; set; }

    public static byte[] Encode(IReadOnlyList<ILSStorageCommitPacket> commits,
        IReadOnlyList<(int GId, int PlanetId, long Energy, int WarperCount, double WarpDist)> warpers = null)
    {
        using var ms = new MemoryStream((commits?.Count ?? 0) * 32 + (warpers?.Count ?? 0) * 20);
        using var w = new BinaryWriter(ms);
        var cCount = commits?.Count ?? 0;
        VarInt.WriteVarUInt(w, (ulong)cCount);
        for (var i = 0; i < cCount; i++)
        {
            var p = commits[i];
            VarInt.WriteVarUInt(w, (ulong)p.GId);
            VarInt.WriteVarUInt(w, (ulong)p.PlanetId);
            VarInt.WriteVarUInt(w, (ulong)(p.Revision - p.PreviousRevision));
            VarInt.WriteVarUInt(w, (ulong)p.Revision);
            var n = p.Index?.Length ?? 0;
            VarInt.WriteVarUInt(w, (ulong)n);
            for (var j = 0; j < n; j++)
            {
                w.Write((byte)p.Index[j]);
                w.Write(unchecked((ushort)p.ItemId[j]));
                VarInt.WriteZigZagVarInt(w, p.CountDelta[j]);
                VarInt.WriteZigZagVarInt(w, p.IncDelta[j]);
            }
        }
        var wCount = warpers?.Count ?? 0;
        VarInt.WriteVarUInt(w, (ulong)wCount);
        for (var i = 0; i < wCount; i++)
        {
            var st = warpers[i];
            VarInt.WriteVarUInt(w, (ulong)st.GId);
            VarInt.WriteVarUInt(w, (ulong)st.PlanetId);
            VarInt.WriteZigZagVarInt(w, st.Energy);
            VarInt.WriteVarUInt(w, (ulong)st.WarperCount);
            w.Write(st.WarpDist);
        }
        return ms.ToArray();
    }

    public static void Decode(byte[] data,
        out List<ILSStorageCommitPacket> commits,
        out List<(int GId, int PlanetId, long Energy, int WarperCount, double WarpDist)> warpers)
    {
        commits = null;
        warpers = null;
        if (data == null) throw new InvalidDataException("Missing ILS storage batch data.");
        try
        {
            using var ms = new MemoryStream(data, false);
            using var r = new BinaryReader(ms);
            var rawCommitCount = VarInt.ReadVarUInt(r);
            if (rawCommitCount > MaxCommitsPerBatch || rawCommitCount > (ulong)ms.Length)
                throw new InvalidDataException("Invalid ILS storage commit count.");
            var cCount = (int)rawCommitCount;
            commits = new List<ILSStorageCommitPacket>(cCount);
            for (var i = 0; i < cCount; i++)
            {
                var gid = ReadInt32(r, "station gid");
                var planetId = ReadInt32(r, "planet id");
                var revDelta = ReadInt64(r, "revision delta");
                var rev = ReadInt64(r, "revision");
                if (gid <= 0 || planetId <= 0 || revDelta < 0 || rev <= 0 || revDelta > rev)
                    throw new InvalidDataException("Invalid ILS storage commit header.");
                var rawN = VarInt.ReadVarUInt(r);
                if (rawN > MaxDeltasPerCommit || rawN > (ulong)(ms.Length - ms.Position))
                    throw new InvalidDataException("Invalid ILS storage delta count.");
                var n = (int)rawN;
                var idx = new int[n];
                var item = new int[n];
                var cd = new long[n];
                var id = new long[n];
                for (var j = 0; j < n; j++)
                {
                    idx[j] = r.ReadByte();
                    item[j] = r.ReadUInt16();
                    cd[j] = VarInt.ReadZigZagVarInt(r);
                    id[j] = VarInt.ReadZigZagVarInt(r);
                }
                commits.Add(new ILSStorageCommitPacket
                {
                    GId = gid,
                    PlanetId = planetId,
                    PreviousRevision = rev - revDelta,
                    Revision = rev,
                    Index = idx,
                    ItemId = item,
                    CountDelta = cd,
                    IncDelta = id
                });
            }
            var rawWarperCount = VarInt.ReadVarUInt(r);
            if (rawWarperCount > MaxCommitsPerBatch || rawWarperCount > (ulong)(ms.Length - ms.Position))
                throw new InvalidDataException("Invalid ILS warper update count.");
            var wCount = (int)rawWarperCount;
            warpers = new List<(int, int, long, int, double)>(wCount);
            for (var i = 0; i < wCount; i++)
            {
                var gid = ReadInt32(r, "warper gid");
                var planetId = ReadInt32(r, "warper planet id");
                var energy = VarInt.ReadZigZagVarInt(r);
                var warperCount = ReadInt32(r, "warper count");
                var warpDist = r.ReadDouble();
                if (gid <= 0 || planetId <= 0 || warperCount < 0 ||
                    double.IsNaN(warpDist) || double.IsInfinity(warpDist) || warpDist < 0)
                    throw new InvalidDataException("Invalid ILS warper update.");
                warpers.Add((gid, planetId, energy, warperCount, warpDist));
            }
            if (ms.Position != ms.Length) throw new InvalidDataException("Trailing ILS storage batch bytes.");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception e) when (e is EndOfStreamException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("Malformed ILS storage batch.", e);
        }
    }

    private static int ReadInt32(BinaryReader r, string field)
    {
        var value = VarInt.ReadVarUInt(r);
        if (value > int.MaxValue) throw new InvalidDataException($"Invalid ILS storage {field}.");
        return (int)value;
    }

    private static long ReadInt64(BinaryReader r, string field)
    {
        var value = VarInt.ReadVarUInt(r);
        if (value > long.MaxValue) throw new InvalidDataException($"Invalid ILS storage {field}.");
        return (long)value;
    }
}
