using System;
using System.IO;
using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Logistics;

/// <summary>
/// Batched, compactly encoded ILS ship lifecycle events emitted in one tick:
///   [Count:VarUInt] repeat:
///     [GId:VarUInt][PlanetId:VarUInt][PrevRevDelta:VarUInt][Rev:VarUInt]
///     [WorkCount:1][IdleCount:1][WorkMask:VarUInt][IdleMask:VarUInt]
///     [EventCount:VarUInt] repeat: compact Depart / Return / Facts
///   plus energy/warper pushed separately at star scope.
/// </summary>
[PacketId((ushort)231)]
internal sealed class ILSShipLifecycleBatchPacket
{
    public const int MaxStationsPerBatch = 65536;

    [WireOrder(0)] public byte[] Data { get; set; }

    public static byte[] Encode(System.Collections.Generic.IReadOnlyList<ILSShipLifecyclePacket> items)
    {
        using var ms = new MemoryStream(items.Count * 48);
        using var w = new BinaryWriter(ms);
        VarInt.WriteVarUInt(w, (ulong)items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var p = items[i];
            VarInt.WriteVarUInt(w, (ulong)p.GId);
            VarInt.WriteVarUInt(w, (ulong)p.PlanetId);
            VarInt.WriteVarUInt(w, (ulong)(p.Revision - p.PreviousRevision));
            VarInt.WriteVarUInt(w, (ulong)p.Revision);
            w.Write((byte)p.WorkShipCount);
            w.Write((byte)p.IdleShipCount);
            VarInt.WriteVarUInt(w, p.WorkShipIndices);
            VarInt.WriteVarUInt(w, p.IdleShipIndices);
            // Station energy is a signed long (it can be in debt); ZigZag keeps the wire symmetric.
            VarInt.WriteZigZagVarInt(w, p.Energy);
            VarInt.WriteVarUInt(w, (ulong)p.WarperCount);
            w.Write(p.WarpEnableDistance);
            WriteChanges(w, p.Changes);
        }
        return ms.ToArray();
    }

    public static System.Collections.Generic.List<ILSShipLifecyclePacket> Decode(byte[] data)
    {
        if (data == null) throw new InvalidDataException("Missing ILS lifecycle batch data.");
        try
        {
            using var ms = new MemoryStream(data, false);
            using var r = new BinaryReader(ms);
            var rawCount = VarInt.ReadVarUInt(r);
            if (rawCount > MaxStationsPerBatch || rawCount > (ulong)ms.Length)
                throw new InvalidDataException("Invalid ILS lifecycle station count.");
            var count = (int)rawCount;
            var list = new System.Collections.Generic.List<ILSShipLifecyclePacket>(count);
            for (var i = 0; i < count; i++)
            {
                var gid = ReadInt32(r, "station gid");
                var planetId = ReadInt32(r, "planet id");
                var revDelta = ReadInt64(r, "revision delta");
                var rev = ReadInt64(r, "revision");
                if (gid <= 0 || planetId <= 0 || revDelta < 0 || rev <= 0 || revDelta > rev)
                    throw new InvalidDataException("Invalid ILS lifecycle station header.");
                var workCount = r.ReadByte();
                var idleCount = r.ReadByte();
                var workMask = VarInt.ReadVarUInt(r);
                var idleMask = VarInt.ReadVarUInt(r);
                var energy = VarInt.ReadZigZagVarInt(r);
                var warperCount = ReadInt32(r, "warper count");
                if (warperCount < 0) throw new InvalidDataException("Invalid ILS lifecycle warper count.");
                var warpDist = r.ReadDouble();
                if (double.IsNaN(warpDist) || double.IsInfinity(warpDist) || warpDist < 0)
                    throw new InvalidDataException("Invalid ILS lifecycle warp distance.");
                var changes = ReadChanges(r);
                list.Add(new ILSShipLifecyclePacket
                {
                    GId = gid,
                    PlanetId = planetId,
                    PreviousRevision = rev - revDelta,
                    Revision = rev,
                    WorkShipCount = workCount,
                    IdleShipCount = idleCount,
                    WorkShipIndices = workMask,
                    IdleShipIndices = idleMask,
                    Energy = energy,
                    WarperCount = warperCount,
                    WarpEnableDistance = warpDist,
                    Changes = changes
                });
            }
            if (ms.Position != ms.Length) throw new InvalidDataException("Trailing ILS lifecycle batch bytes.");
            return list;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception e) when (e is EndOfStreamException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("Malformed ILS lifecycle batch.", e);
        }
    }

    private static int ReadInt32(BinaryReader r, string field)
    {
        var value = VarInt.ReadVarUInt(r);
        if (value > int.MaxValue) throw new InvalidDataException($"Invalid ILS lifecycle {field}.");
        return (int)value;
    }

    private static long ReadInt64(BinaryReader r, string field)
    {
        var value = VarInt.ReadVarUInt(r);
        if (value > long.MaxValue) throw new InvalidDataException($"Invalid ILS lifecycle {field}.");
        return (long)value;
    }

    private static void WriteChanges(BinaryWriter w, int[] changes)
    {
        var count = changes?.Length ?? 0;
        var events = 0;
        for (var i = 0; i < count;)
        {
            var kind = changes[i];
            events++;
            i += kind == ILSShipLifecyclePacket.Depart ? 9 : kind == ILSShipLifecyclePacket.Return ? 2 : 12;
        }
        VarInt.WriteVarUInt(w, (ulong)events);
        for (var i = 0; i < count;)
        {
            var kind = changes[i++];
            var slot = changes[i++];
            w.Write((byte)kind);
            w.Write((byte)slot);
            if (kind == ILSShipLifecyclePacket.Return) continue;
            if (kind == ILSShipLifecyclePacket.Depart)
            {
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // planetB
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // otherGId
                w.Write(unchecked((ushort)changes[i++]));    // itemId
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // itemCount
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // inc
                w.Write((byte)changes[i++]);                 // warperCnt
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // gene
            }
            else if (kind == ILSShipLifecyclePacket.Facts)
            {
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // planetB
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // otherGId
                w.Write((byte)(changes[i++] > 0 ? 1 : 0));   // direction: 1b
                w.Write(unchecked((ushort)changes[i++]));    // itemId
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // itemCount
                VarInt.WriteVarUInt(w, (ulong)changes[i++]); // inc
                w.Write((byte)changes[i++]);                 // warperCnt
                w.Write((sbyte)changes[i++]);                // stage
                w.Write(changes[i++]);                       // t bits
                w.Write(changes[i++]);                       // warpState bits
            }
        }
    }

    private static int[] ReadChanges(BinaryReader r)
    {
        var rawEvents = VarInt.ReadVarUInt(r);
        var remaining = r.BaseStream.Length - r.BaseStream.Position;
        // Bound the allocation by the bytes that remain and a hard cap. (The per-station commit
        // validator applies its own MaxChanges limit; an oversized but well-formed commit must fail
        // that station's chain check and be repaired, not abort decoding of the whole batch.)
        if (rawEvents > 65536 || rawEvents > (ulong)(remaining / 2))
            throw new InvalidDataException("Invalid ILS lifecycle event count.");
        var events = (int)rawEvents;
        var list = new System.Collections.Generic.List<int>(events * 8);
        for (var e = 0; e < events; e++)
        {
            var kind = r.ReadByte();
            var slot = r.ReadByte();
            if (kind != ILSShipLifecyclePacket.Depart && kind != ILSShipLifecyclePacket.Return && kind != ILSShipLifecyclePacket.Facts)
                throw new InvalidDataException($"Unknown ILS lifecycle event kind {kind}.");
            if (slot >= 64) throw new InvalidDataException("Invalid ILS lifecycle ship slot.");
            list.Add(kind);
            list.Add(slot);
            if (kind == ILSShipLifecyclePacket.Return) continue;
            if (kind == ILSShipLifecyclePacket.Depart)
            {
                list.Add(ReadInt32(r, "depart planet"));
                list.Add(ReadInt32(r, "depart target"));
                list.Add(r.ReadUInt16());
                list.Add(ReadInt32(r, "depart item count"));
                list.Add(ReadInt32(r, "depart inc"));
                list.Add(r.ReadByte());
                list.Add(ReadInt32(r, "depart gene"));
            }
            else if (kind == ILSShipLifecyclePacket.Facts)
            {
                list.Add(ReadInt32(r, "facts planet"));
                list.Add(ReadInt32(r, "facts target"));
                list.Add(r.ReadByte() != 0 ? 1 : -1);
                list.Add(r.ReadUInt16());
                list.Add(ReadInt32(r, "facts item count"));
                list.Add(ReadInt32(r, "facts inc"));
                list.Add(r.ReadByte());
                list.Add(r.ReadSByte());
                list.Add(r.ReadInt32());
                list.Add(r.ReadInt32());
            }
        }
        return list.ToArray();
    }
}
