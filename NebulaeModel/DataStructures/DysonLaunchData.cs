#region

using System;
using System.Collections.Generic;
using NebulaeModel.Contracts;
using NebulaeModel.Networking.Serialization;
using UnityEngine;

#endregion

namespace NebulaeModel.DataStructures;

/// <summary>
/// Compact grouped Dyson launch encoding:
/// - Groups bullets by (PlanetOffset, OrbitId) and rockets by (PlanetOffset, LayerId, NodeId)
/// - Writes BaseTick once; each projectile is [TickOffset:1][LocalPos: 3 x short] = 7B raw (vs 26B)
/// - Each group picks the finest fixed-point scale whose short range covers all its coordinates:
///   0.01m up to ±327m, 0.02m up to ±655m, 0.1m up to ±3.2km, 1m up to ±32.7km.
/// </summary>
internal class DysonLaunchData(int starIndex) : INetSerializable
{
    public const int MaxProjectiles = 4096;
    public const int MaxGroups = MaxProjectiles;
    // Fixed-point scales selected per group. The code travels in the byte that used to be the
    // coarse flag, so the per-projectile size stays 7 bytes.
    private static readonly float[] ScaleCodes = { 100f, 50f, 10f, 1f };

    public DysonLaunchData() : this(0) { }

    [NebulaeModel.Networking.WireOrder(0)]
    public int StarIndex { get; set; } = starIndex;
    [NebulaeModel.Networking.WireOrder(1)]
    public List<Projectile> BulletList { get; set; } = [];
    [NebulaeModel.Networking.WireOrder(2)]
    public List<Projectile> RocketList { get; set; } = [];
    [NebulaeModel.Networking.WireOrder(3)]
    public int BulletCursor { get; set; }
    [NebulaeModel.Networking.WireOrder(4)]
    public int RocketCursor { get; set; }

    public void Serialize(INetDataWriter writer)
    {
        if (BulletList.Count > MaxProjectiles || RocketList.Count > MaxProjectiles)
            throw new ArgumentOutOfRangeException(nameof(BulletList), "Launch batch exceeds packet limit");
        var ndw = (NetDataWriter)writer;
        ndw.WriteVarUInt((ulong)StarIndex);

        var baseTick = ComputeBaseTick();
        ndw.Put(baseTick);

        SerializeBullets(ndw, baseTick);
        SerializeRockets(ndw, baseTick);
    }

    private long ComputeBaseTick()
    {
        var min = long.MaxValue;
        for (var i = 0; i < BulletList.Count; i++) if (BulletList[i].Tick < min) min = BulletList[i].Tick;
        for (var i = 0; i < RocketList.Count; i++) if (RocketList[i].Tick < min) min = RocketList[i].Tick;
        return min == long.MaxValue ? 0 : min;
    }

    private void SerializeBullets(NetDataWriter w, long baseTick)
    {
        var groups = new Dictionary<(byte Planet, int Orbit), List<Projectile>>();
        for (var i = 0; i < BulletList.Count; i++)
        {
            var p = BulletList[i];
            var key = ((byte)(p.PlanetId % 100), p.TargetId);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<Projectile>();
            list.Add(p);
        }
        w.WriteVarUInt((ulong)groups.Count);
        foreach (var pair in groups)
        {
            var list = pair.Value;
            var scaleCode = ChooseScaleCode(list);
            w.Put(pair.Key.Planet);
            w.WriteVarUInt((ulong)pair.Key.Orbit);
            w.Put((byte)scaleCode);
            w.WriteVarUInt((ulong)list.Count);
            var scale = ScaleCodes[scaleCode];
            for (var i = 0; i < list.Count; i++) WriteProjectileBody(w, list[i], baseTick, scale);
        }
    }

    private void SerializeRockets(NetDataWriter w, long baseTick)
    {
        var groups = new Dictionary<(byte Planet, byte Layer, int Node), List<Projectile>>();
        for (var i = 0; i < RocketList.Count; i++)
        {
            var p = RocketList[i];
            var key = ((byte)(p.PlanetId % 100), (byte)p.LayerId, p.TargetId);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<Projectile>();
            list.Add(p);
        }
        w.WriteVarUInt((ulong)groups.Count);
        foreach (var pair in groups)
        {
            var list = pair.Value;
            var scaleCode = ChooseScaleCode(list);
            w.Put(pair.Key.Planet);
            w.Put(pair.Key.Layer);
            w.WriteVarUInt((ulong)pair.Key.Node);
            w.Put((byte)scaleCode);
            w.WriteVarUInt((ulong)list.Count);
            var scale = ScaleCodes[scaleCode];
            for (var i = 0; i < list.Count; i++) WriteProjectileBody(w, list[i], baseTick, scale);
        }
    }

    private static int ChooseScaleCode(List<Projectile> list)
    {
        var max = 0f;
        for (var i = 0; i < list.Count; i++)
        {
            var pos = list[i].LocalPos;
            if (float.IsNaN(pos.x) || float.IsNaN(pos.y) || float.IsNaN(pos.z)) continue;
            max = Math.Max(max, Math.Max(Math.Abs(pos.x), Math.Max(Math.Abs(pos.y), Math.Abs(pos.z))));
        }
        // Stay strictly inside the short range so rounding cannot clamp at the endpoint.
        for (var code = 0; code < ScaleCodes.Length; code++)
            if (max * ScaleCodes[code] <= short.MaxValue) return code;
        return ScaleCodes.Length - 1;
    }

    private static void WriteProjectileBody(NetDataWriter w, in Projectile p, long baseTick, float scale)
    {
        var dt = p.Tick - baseTick;
        if (dt >= 0 && dt < 255)
        {
            w.Put((byte)dt);
        }
        else
        {
            w.Put((byte)255);
            w.WriteZigZagVarInt(dt);
        }
        w.Put(ClampShort(p.LocalPos.x * scale));
        w.Put(ClampShort(p.LocalPos.y * scale));
        w.Put(ClampShort(p.LocalPos.z * scale));
    }

    private static short ClampShort(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return 0;
        if (v >= short.MaxValue) return short.MaxValue;
        if (v <= short.MinValue) return short.MinValue;
        return (short)Math.Round(v);
    }

    public void Deserialize(INetDataReader reader)
    {
        var ndr = (NetDataReader)reader;
        StarIndex = checked((int)ndr.ReadVarUInt());
        if (StarIndex < 0 || StarIndex >= int.MaxValue / 100 - 1) throw new ParseException("Invalid solar system index");
        var starId = (StarIndex + 1) * 100;
        var baseTick = ndr.GetLong();

        // Bullets
        var bulletGroupCount = checked((int)ndr.ReadVarUInt());
        if (bulletGroupCount < 0 || bulletGroupCount > MaxGroups) throw new ParseException("Invalid solar sail launch group count");
        BulletList = new List<Projectile>();
        var totalBullets = 0;
        for (var g = 0; g < bulletGroupCount; g++)
        {
            var planet = ndr.GetByte() + starId;
            var orbit = checked((int)ndr.ReadVarUInt());
            var scaleCode = ndr.GetByte();
            if (scaleCode >= ScaleCodes.Length) throw new ParseException("Invalid solar sail launch scale");
            var count = checked((int)ndr.ReadVarUInt());
            if (count < 0 || count > MaxProjectiles) throw new ParseException("Invalid solar sail launch count");
            totalBullets += count;
            if (totalBullets > MaxProjectiles) throw new ParseException("Invalid solar sail launch count");
            var invScale = 1f / ScaleCodes[scaleCode];
            for (var i = 0; i < count; i++)
                BulletList.Add(ReadProjectileBody(ndr, baseTick, planet, 0, orbit, invScale));
        }

        // Rockets
        var rocketGroupCount = checked((int)ndr.ReadVarUInt());
        if (rocketGroupCount < 0 || rocketGroupCount > MaxGroups) throw new ParseException("Invalid rocket launch group count");
        RocketList = new List<Projectile>();
        var totalRockets = 0;
        for (var g = 0; g < rocketGroupCount; g++)
        {
            var planet = ndr.GetByte() + starId;
            var layer = ndr.GetByte();
            var node = checked((int)ndr.ReadVarUInt());
            var scaleCode = ndr.GetByte();
            if (scaleCode >= ScaleCodes.Length) throw new ParseException("Invalid rocket launch scale");
            var count = checked((int)ndr.ReadVarUInt());
            if (count < 0 || count > MaxProjectiles) throw new ParseException("Invalid rocket launch count");
            totalRockets += count;
            if (totalRockets > MaxProjectiles) throw new ParseException("Invalid rocket launch count");
            var invScale = 1f / ScaleCodes[scaleCode];
            for (var i = 0; i < count; i++)
                RocketList.Add(ReadProjectileBody(ndr, baseTick, planet, layer, node, invScale));
        }
    }

    private static Projectile ReadProjectileBody(NetDataReader r, long baseTick, int planet, int layer, int targetId, float invScale)
    {
        var dtByte = r.GetByte();
        var dt = dtByte == 255 ? r.ReadZigZagVarInt() : dtByte;
        var x = r.GetShort() * invScale;
        var y = r.GetShort() * invScale;
        var z = r.GetShort() * invScale;
        return new Projectile
        {
            PlanetId = planet,
            Tick = baseTick + dt,
            LayerId = layer,
            TargetId = targetId,
            LocalPos = new Vector3(x, y, z)
        };
    }

    internal struct Projectile
    {
        public int PlanetId;
        public long Tick;
        public int LayerId;
        public int TargetId;
        public Vector3 LocalPos;
    }
}
