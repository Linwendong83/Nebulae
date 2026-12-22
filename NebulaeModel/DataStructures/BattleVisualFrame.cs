using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.Networking;

namespace NebulaeModel.DataStructures;

internal enum BattleEffectKind : byte
{
    GroundLaser, GroundPlasma, GroundShieldPlasma, SpaceLaser, SpacePlasmaF, SpacePlasmaA,
    TurretMissile, TurretPlasma, LancerSweep, BomberProjectile, Impact,
    MechaGroundLaser, MechaGroundGauss, MechaSpaceLaser, MechaSpaceGauss, MechaPlasma, MechaMissile, MechaLocalCannon, MechaSpaceCannon, MechaShieldBurst, ExplosiveBomb, LiquidBomb, EMBomb,
    TurretGauss, TurretCannon, TurretLocalPlasma, TurretLaser, TurretDisturb,
    RaiderLaser, RangerPlasma, GuardianPlasma, GroundTowerLaser, GroundTowerPlasma,
    SpaceTowerLaser, SpaceTowerPlasma, LancerLaser, LancerPlasma
}

internal sealed class BattleEffectData
{
    public BattleEffectKind Kind;
    public int Id;
    public long Generation;
    public long Tick;
    public bool End;
    public int Subtype;
    public int Life;
    public int SourceAstroId;
    public BattleEffectKind OriginKind = BattleEffectKind.Impact;
    public int SourceObjectId;
    public long SourceGeneration;
    public long TargetGeneration;
    public long LaunchTick = -1;
    public int SourcePort = -1, MuzzleIndex = -1;
    public byte[] Payload;
    public static bool IsTurret(BattleEffectKind kind) => kind is BattleEffectKind.TurretGauss or
        BattleEffectKind.TurretCannon or BattleEffectKind.TurretLocalPlasma or BattleEffectKind.TurretLaser or
        BattleEffectKind.TurretDisturb or BattleEffectKind.TurretMissile or BattleEffectKind.TurretPlasma;
    public static bool IsEnemyUnit(BattleEffectKind kind) => kind is BattleEffectKind.RaiderLaser or
        BattleEffectKind.RangerPlasma or BattleEffectKind.GuardianPlasma or BattleEffectKind.LancerLaser or
        BattleEffectKind.LancerPlasma or BattleEffectKind.LancerSweep or BattleEffectKind.BomberProjectile;
    public static bool IsCraft(BattleEffectKind kind) => kind is BattleEffectKind.GroundLaser or BattleEffectKind.GroundPlasma or
        BattleEffectKind.GroundShieldPlasma or BattleEffectKind.SpaceLaser or BattleEffectKind.SpacePlasmaF or BattleEffectKind.SpacePlasmaA;
    public static bool IsDarkFogTurret(BattleEffectKind kind) => kind is BattleEffectKind.GroundTowerLaser or BattleEffectKind.GroundTowerPlasma or
        BattleEffectKind.SpaceTowerLaser or BattleEffectKind.SpaceTowerPlasma;

    public bool NeedsReplication(int localPlanet, bool simulatesTurrets) =>
        !simulatesTurrets || SourceAstroId <= 0 || SourceAstroId != localPlanet || !IsTurret(Kind);
    public static bool IsOneShotLaser(BattleEffectKind kind) => kind is BattleEffectKind.GroundLaser or
        BattleEffectKind.SpaceLaser or BattleEffectKind.MechaGroundLaser or BattleEffectKind.MechaSpaceLaser or
        BattleEffectKind.RaiderLaser or BattleEffectKind.GroundTowerLaser or BattleEffectKind.SpaceTowerLaser or BattleEffectKind.LancerLaser;

    /// <summary>These trajectories need only their start state and an authoritative end event.</summary>
    public static bool SimulatesLocally(BattleEffectKind kind) => IsOneShotLaser(kind) || kind is
        BattleEffectKind.GroundPlasma or BattleEffectKind.GroundShieldPlasma or BattleEffectKind.MechaGroundGauss or
        BattleEffectKind.TurretGauss or BattleEffectKind.RangerPlasma or BattleEffectKind.GuardianPlasma or
        BattleEffectKind.GroundTowerPlasma or BattleEffectKind.TurretCannon or BattleEffectKind.MechaLocalCannon or
        BattleEffectKind.MechaSpaceCannon or BattleEffectKind.TurretDisturb or BattleEffectKind.Impact;
}

/// <summary>
/// Compact split-table wire format for battle visuals:
///   [BaseTick:8]          newest tick in the frame; each record carries its own ZigZag delta
///   [EndCount:VarUInt]    repeat: [Kind:1][Id:VarUInt][Gen:VarUInt][TickDelta:ZigZag]
///   [EventCount:VarUInt]  repeat: [Kind:1][Id:VarUInt][Gen:VarUInt][TickDelta:ZigZag]
///                                 [Flags:1][Life:VarUInt][(optional fields)]
///                                 [PayloadLen:VarUInt][Payload...]
/// Shared BaseTick eliminates 8B per record. Ends omit all dead metadata except their tick, because
/// one frame can mix older-tick Impact records with current Ends.
/// </summary>
internal sealed class BattleVisualFrame
{
    public const int MaxEffects = 16384;
    private const byte FlagHasSubtype = 1 << 0;
    private const byte FlagHasSourceAstro = 1 << 1;
    private const byte FlagHasOriginKind = 1 << 2;
    private const byte FlagHasSourceObj = 1 << 3;
    private const byte FlagHasSourceGen = 1 << 4;
    private const byte FlagIsCraft = 1 << 5;
    private const byte FlagHasCraftShot = 1 << 6;
    private const byte AllFlags = FlagHasSubtype | FlagHasSourceAstro | FlagHasOriginKind | FlagHasSourceObj |
        FlagHasSourceGen | FlagIsCraft | FlagHasCraftShot;

    public List<BattleEffectData> Effects { get; } = new();

    public byte[] Export()
    {
        var ends = new List<BattleEffectData>();
        var events = new List<BattleEffectData>();
        long baseTick = 0;
        for (var i = 0; i < Effects.Count; i++)
        {
            var e = Effects[i];
            // The newest tick anchors every record. Using an older Impact's tick here made End
            // records replay at that older tick and despawn live projectiles prematurely.
            if (i == 0 || e.Tick > baseTick) baseTick = e.Tick;
            if (e.End) ends.Add(e);
            else events.Add(e);
        }

        using var stream = new MemoryStream(Math.Max(64, Effects.Count * 24));
        using var w = new BinaryWriter(stream);
        w.Write(baseTick);

        // Table 1: Ends. Their tick is an explicit delta from BaseTick rather than an assumption
        // that every effect in the frame shares one tick.
        VarInt.WriteVarUInt(w, (ulong)ends.Count);
        for (var i = 0; i < ends.Count; i++)
        {
            var e = ends[i];
            w.Write((byte)e.Kind);
            VarInt.WriteVarUInt(w, (ulong)e.Id);
            VarInt.WriteVarUInt(w, (ulong)e.Generation);
            VarInt.WriteZigZagVarInt(w, e.Tick - baseTick);
        }

        // Table 2: Launches & Corrections (compact VarUInt + presence flags)
        VarInt.WriteVarUInt(w, (ulong)events.Count);
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var isCraft = BattleEffectData.IsCraft(e.Kind);
            byte flags = 0;
            if (e.Subtype != 0) flags |= FlagHasSubtype;
            if (e.SourceAstroId != 0) flags |= FlagHasSourceAstro;
            if (e.OriginKind != BattleEffectKind.Impact) flags |= FlagHasOriginKind;
            if (e.SourceObjectId != 0) flags |= FlagHasSourceObj;
            if (e.SourceGeneration != 0) flags |= FlagHasSourceGen;
            if (isCraft)
            {
                flags |= FlagIsCraft;
                // An untracked craft launch (LaunchTick == -1) has no shot identity to send. A
                // presence bit avoids paying a far-negative LaunchTick delta for every such record.
                if (e.LaunchTick >= 0) flags |= FlagHasCraftShot;
            }

            w.Write((byte)e.Kind);
            VarInt.WriteVarUInt(w, (ulong)e.Id);
            VarInt.WriteVarUInt(w, (ulong)e.Generation);
            VarInt.WriteZigZagVarInt(w, e.Tick - baseTick);
            w.Write(flags);
            VarInt.WriteVarUInt(w, (ulong)e.Life);
            if ((flags & FlagHasSubtype) != 0) VarInt.WriteZigZagVarInt(w, e.Subtype);
            if ((flags & FlagHasSourceAstro) != 0) VarInt.WriteVarUInt(w, (ulong)e.SourceAstroId);
            if ((flags & FlagHasOriginKind) != 0) w.Write((byte)e.OriginKind);
            if ((flags & FlagHasSourceObj) != 0) VarInt.WriteVarUInt(w, (ulong)e.SourceObjectId);
            if ((flags & FlagHasSourceGen) != 0) VarInt.WriteVarUInt(w, (ulong)e.SourceGeneration);
            if ((flags & FlagHasCraftShot) != 0)
            {
                if (e.LaunchTick > e.Tick || e.TargetGeneration < 0 ||
                    e.SourcePort < -1 || e.SourcePort > 254 || e.MuzzleIndex < -1 || e.MuzzleIndex > 254)
                    throw new InvalidDataException("Invalid craft shot identity");
                VarInt.WriteVarUInt(w, (ulong)e.TargetGeneration);
                VarInt.WriteZigZagVarInt(w, e.LaunchTick - e.Tick);
                // Map [-1, 254] onto the full byte range: sbyte narrowed 128..254 to negative.
                w.Write((byte)(e.SourcePort + 1));
                w.Write((byte)(e.MuzzleIndex + 1));
            }
            VarInt.WriteVarUInt(w, (ulong)e.Payload.Length);
            w.Write(e.Payload);
        }
        return stream.ToArray();
    }

    public static BattleVisualFrame Import(byte[] bytes)
    {
        if (bytes == null || bytes.Length < sizeof(long) + 2 || bytes.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("Invalid visual frame size");
        using var stream = new MemoryStream(bytes, false);
        using var r = new BinaryReader(stream);
        var frame = new BattleVisualFrame();
        var baseTick = r.ReadInt64();
        if (baseTick < 0) throw new InvalidDataException("Invalid visual base tick");

        var endCount = checked((int)VarInt.ReadVarUInt(r));
        if (endCount < 0 || endCount > MaxEffects) throw new InvalidDataException("Invalid end count");
        for (var i = 0; i < endCount; i++)
        {
            var kind = (BattleEffectKind)r.ReadByte();
            var id = checked((int)VarInt.ReadVarUInt(r));
            var gen = checked((long)VarInt.ReadVarUInt(r));
            var tick = checked(baseTick + VarInt.ReadZigZagVarInt(r));
            if (kind > BattleEffectKind.LancerPlasma || id <= 0 || gen <= 0 || tick < 0)
                throw new InvalidDataException("Invalid combat effect end");
            frame.Effects.Add(new BattleEffectData
            {
                Kind = kind,
                Id = id,
                Generation = gen,
                Tick = tick,
                End = true,
                Payload = Array.Empty<byte>()
            });
        }

        var eventCount = checked((int)VarInt.ReadVarUInt(r));
        if (eventCount < 0 || endCount + eventCount > MaxEffects) throw new InvalidDataException("Invalid effect count");
        for (var i = 0; i < eventCount; i++)
        {
            var kind = (BattleEffectKind)r.ReadByte();
            if (kind > BattleEffectKind.LancerPlasma) throw new InvalidDataException("Invalid combat effect kind");
            var id = checked((int)VarInt.ReadVarUInt(r));
            var gen = checked((long)VarInt.ReadVarUInt(r));
            var tick = checked(baseTick + VarInt.ReadZigZagVarInt(r));
            var flags = r.ReadByte();
            if ((flags & ~AllFlags) != 0) throw new InvalidDataException("Invalid combat effect flags");
            var isCraft = (flags & FlagIsCraft) != 0;
            if (isCraft != BattleEffectData.IsCraft(kind) ||
                (flags & FlagHasCraftShot) != 0 && !isCraft)
                throw new InvalidDataException("Invalid craft effect flags");
            var life = checked((int)VarInt.ReadVarUInt(r));
            var effect = new BattleEffectData
            {
                Kind = kind,
                Id = id,
                Generation = gen,
                Tick = tick,
                Life = life,
                OriginKind = BattleEffectKind.Impact
            };
            if ((flags & FlagHasSubtype) != 0) effect.Subtype = checked((int)VarInt.ReadZigZagVarInt(r));
            if ((flags & FlagHasSourceAstro) != 0) effect.SourceAstroId = checked((int)VarInt.ReadVarUInt(r));
            if ((flags & FlagHasOriginKind) != 0) effect.OriginKind = (BattleEffectKind)r.ReadByte();
            if ((flags & FlagHasSourceObj) != 0) effect.SourceObjectId = checked((int)VarInt.ReadVarUInt(r));
            if ((flags & FlagHasSourceGen) != 0) effect.SourceGeneration = checked((long)VarInt.ReadVarUInt(r));
            if ((flags & FlagHasCraftShot) != 0)
            {
                effect.TargetGeneration = checked((long)VarInt.ReadVarUInt(r));
                effect.LaunchTick = checked(tick + VarInt.ReadZigZagVarInt(r));
                effect.SourcePort = r.ReadByte() - 1;
                effect.MuzzleIndex = r.ReadByte() - 1;
                if (effect.TargetGeneration < 0 || effect.LaunchTick < 0 || effect.LaunchTick > effect.Tick ||
                    effect.SourcePort < -1 || effect.SourcePort > 254 || effect.MuzzleIndex < -1 || effect.MuzzleIndex > 254)
                    throw new InvalidDataException("Invalid craft shot identity");
            }
            var length = checked((int)VarInt.ReadVarUInt(r));
            if (effect.OriginKind > BattleEffectKind.LancerPlasma ||
                effect.SourceObjectId < 0 || effect.SourceGeneration < 0 || id <= 0 || gen <= 0 || tick < 0 ||
                life < 0 || life > 360000 || effect.SourceAstroId < 0 ||
                length <= 0 || length > 4096 || length > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid combat effect");
            effect.Payload = r.ReadBytes(length);
            frame.Effects.Add(effect);
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing battle visual bytes");
        return frame;
    }
}
