#region

using System;
using NebulaeModel.DataStructures;

#endregion

namespace NebulaeModel.Packets.Players;

/// <summary>
///     What one player's body is doing, as the host relays it to the players who can see it.
/// </summary>
/// <remarks>
///     <para>
///     A client reports its own movement at full precision in <see cref="PlayerMovement" />, and the host
///     forwards that packet to everyone else. Everything the relay carries is presentation: positions,
///     rotations and animation weights, all of which a remote player only ever interpolates or blends.
///     Quantising those fields costs resolution no eye can resolve and removes most of the bytes.
///     </para>
///     <para>
///     Ground combat also consumes the local velocity from this same movement sample, so turret
///     prediction never borrows the camera player's velocity. Build capability stays host-only.
///     </para>
/// </remarks>
[NebulaeModel.Networking.PacketId((ushort)154)]
internal class PlayerMovementDisplay
{
    /// <summary>Angles are stored against a full turn, so one step is 360/65536 degrees.</summary>
    public const float EulerTurns = 65535f;

    /// <summary>
    ///     Scale for the horizontal speed. The game caps sail speed at 1000, so this covers the whole
    ///     range with a resolution finer than any animation threshold reads.
    /// </summary>
    public const float SpeedScale = 64f;

    /// <summary>
    ///     Scale for the vertical speed, which is signed: a falling player has a negative one. Half the
    ///     horizontal scale buys the sign bit and still resolves well below the animation thresholds.
    /// </summary>
    public const float VerticalSpeedScale = 32f;

    /// <summary>Encoded value that stands for zero vertical speed.</summary>
    public const ushort VerticalSpeedZero = 32768;

    /// <summary>Vertical speeds the encoding can hold. The two bounds are not symmetric: zero sits above
    /// the middle of the range, so there is slightly more room below it than above it.</summary>
    public const float VerticalSpeedMin = -VerticalSpeedZero / VerticalSpeedScale;

    public const float VerticalSpeedMax = (ushort.MaxValue - VerticalSpeedZero) / VerticalSpeedScale;

    /// <summary>
    /// Velocity component fixed-point scales. A packet carries one scale code for all three
    /// components, so 6 bytes still cover the whole speed range: 1/256 m/s up to ±127.996 m/s,
    /// 1/64 m/s up to ±511.98 m/s, 1/8 m/s up to ±4095.87 m/s and 1 m/s up to ±32767 m/s.
    /// Atmospheric ascent can exceed the old ±128 m/s clamp; picking the smallest covering scale
    /// keeps sub-centimetre precision at walking speed and never truncates flight velocity.
    /// </summary>
    public static readonly float[] VelocityScales = { 256f, 64f, 8f, 1f };
    public const byte DefaultVelocityScaleCode = 0;

    public static byte ChooseVelocityScaleCode(float x, float y, float z)
    {
        var max = 0f;
        if (!float.IsNaN(x) && !float.IsInfinity(x)) max = Math.Max(max, Math.Abs(x));
        if (!float.IsNaN(y) && !float.IsInfinity(y)) max = Math.Max(max, Math.Abs(y));
        if (!float.IsNaN(z) && !float.IsInfinity(z)) max = Math.Max(max, Math.Abs(z));
        for (var code = 0; code < VelocityScales.Length; code++)
            if (max * VelocityScales[code] <= short.MaxValue) return (byte)code;
        return (byte)(VelocityScales.Length - 1);
    }

    public static short EncodeVelocityComponent(float value) => EncodeVelocityComponent(value, VelocityScales[0]);

    public static short EncodeVelocityComponent(float value, float scale)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) return 0;
        var scaled = value * scale;
        if (scaled >= short.MaxValue) return short.MaxValue;
        if (scaled <= short.MinValue) return short.MinValue;
        return (short)Math.Round(scaled);
    }

    public static float DecodeVelocityComponent(short encoded) => encoded / VelocityScales[0];

    public static float DecodeVelocityComponent(short encoded, float scale) => encoded / scale;

    public float VelocityScaleValue => VelocityScales[
        VelocityScaleCode < VelocityScales.Length ? VelocityScaleCode : DefaultVelocityScaleCode];

    public Float3 VelocityL => new(
        DecodeVelocityComponent(VelX, VelocityScaleValue),
        DecodeVelocityComponent(VelY, VelocityScaleValue),
        DecodeVelocityComponent(VelZ, VelocityScaleValue));

    public PlayerMovementDisplay() { }

    public PlayerMovementDisplay(PlayerMovement movement)
    {
        PlayerId = movement.PlayerId;
        LocalPlanetId = movement.LocalPlanetId;
        LocalPlanetPosition = movement.LocalPlanetPosition;
        UPosition = movement.UPosition;
        RotationX = EncodeEuler(movement.Rotation.x);
        RotationY = EncodeEuler(movement.Rotation.y);
        RotationZ = EncodeEuler(movement.Rotation.z);
        BodyRotationX = EncodeEuler(movement.BodyRotation.x);
        BodyRotationY = EncodeEuler(movement.BodyRotation.y);
        BodyRotationZ = EncodeEuler(movement.BodyRotation.z);
        MovementState = (byte)movement.MovementState;
        HorzSpeed = EncodeSpeed(movement.HorzSpeed);
        VertSpeed = EncodeVerticalSpeed(movement.VertSpeed);
        Turning = EncodeTurning(movement.Turning);
        JumpWeight = EncodeWeight(movement.JumpWeight);
        JumpNormalizedTime = EncodeWeight(movement.JumpNormalizedTime);
        IdleAnimIndex = movement.IdleAnimIndex;
        MiningAnimIndex = movement.MiningAnimIndex;
        MiningWeight = EncodeWeight(movement.MiningWeight);
        Flags = movement.Flags;
        var velocity = movement.VelocityL;
        VelocityScaleCode = ChooseVelocityScaleCode(velocity.x, velocity.y, velocity.z);
        var velocityScale = VelocityScales[VelocityScaleCode];
        VelX = EncodeVelocityComponent(velocity.x, velocityScale);
        VelY = EncodeVelocityComponent(velocity.y, velocityScale);
        VelZ = EncodeVelocityComponent(velocity.z, velocityScale);
    }

    /// <summary>An angle in degrees against a full turn, clamped into the range it can represent.</summary>
    public static ushort EncodeEuler(float degrees)
    {
        var turns = degrees / 360f;
        if (float.IsNaN(turns))
        {
            return 0;
        }
        turns = turns < 0f ? 0f : turns > 1f ? 1f : turns;
        return (ushort)(turns * EulerTurns);
    }

    public static float DecodeEuler(ushort encoded) => encoded / EulerTurns * 360f;

    /// <summary>A speed against <see cref="SpeedScale" />, clamped into the range it can represent.</summary>
    public static ushort EncodeSpeed(float speed)
    {
        if (float.IsNaN(speed) || speed <= 0f)
        {
            return 0;
        }
        return speed >= ushort.MaxValue / SpeedScale ? ushort.MaxValue : (ushort)(speed * SpeedScale);
    }

    public static float DecodeSpeed(ushort encoded) => encoded / SpeedScale;

    /// <summary>
    ///     A signed vertical speed, stored as an offset from <see cref="VerticalSpeedZero" /> so a falling
    ///     player keeps the sign rather than being clamped to a standstill.
    /// </summary>
    public static ushort EncodeVerticalSpeed(float speed)
    {
        if (float.IsNaN(speed))
        {
            return VerticalSpeedZero;
        }
        var clamped = speed < VerticalSpeedMin ? VerticalSpeedMin
            : speed > VerticalSpeedMax ? VerticalSpeedMax : speed;
        return (ushort)(VerticalSpeedZero + clamped * VerticalSpeedScale);
    }

    public static float DecodeVerticalSpeed(ushort encoded) =>
        (encoded - VerticalSpeedZero) / VerticalSpeedScale;

    /// <summary>A turn rate in [-1, 1] against the full unsigned range.</summary>
    public static ushort EncodeTurning(float turning)
    {
        if (float.IsNaN(turning))
        {
            return EncodeTurning(0f);
        }
        var clamped = turning < -1f ? -1f : turning > 1f ? 1f : turning;
        return (ushort)((clamped + 1f) * 0.5f * EulerTurns);
    }

    public static float DecodeTurning(ushort encoded) => encoded / EulerTurns * 2f - 1f;

    /// <summary>A weight in [0, 1] against the full byte range.</summary>
    public static byte EncodeWeight(float weight)
    {
        if (float.IsNaN(weight) || weight <= 0f)
        {
            return 0;
        }
        return weight >= 1f ? byte.MaxValue : (byte)(weight * byte.MaxValue);
    }

    public static float DecodeWeight(byte encoded) => encoded / (float)byte.MaxValue;

    public Float3 Rotation => new(DecodeEuler(RotationX), DecodeEuler(RotationY), DecodeEuler(RotationZ));

    public Float3 BodyRotation =>
        new(DecodeEuler(BodyRotationX), DecodeEuler(BodyRotationY), DecodeEuler(BodyRotationZ));

    public float HorzSpeedValue => DecodeSpeed(HorzSpeed);

    public float VertSpeedValue => DecodeVerticalSpeed(VertSpeed);

    public float TurningValue => DecodeTurning(Turning);

    public float JumpWeightValue => DecodeWeight(JumpWeight);

    public float JumpNormalizedTimeValue => DecodeWeight(JumpNormalizedTime);

    public float MiningWeightValue => DecodeWeight(MiningWeight);

    /// <summary>
    ///     The pose must be finite, inside the bounds a position can hold, and in a movement state the
    ///     game defines. Whether the named planet exists is a question about the world, not about the
    ///     wire, so the processor asks it separately.
    /// </summary>
    /// <summary>
    ///     Non-serialized universal position carried in-memory for relay map updates; on the wire,
    ///     planet-mode packets omit this 24B field and space-mode packets use PlayerSpaceMovementDisplay.
    /// </summary>
    [System.Runtime.Serialization.IgnoreDataMember]
    public Double3 UPosition { get; set; }

    public bool HasFinitePose()
    {
        return Finite(LocalPlanetPosition.x) && Finite(LocalPlanetPosition.y) && Finite(LocalPlanetPosition.z) &&
               Math.Abs(LocalPlanetPosition.x) <= 1e9 && Math.Abs(LocalPlanetPosition.y) <= 1e9 &&
               Math.Abs(LocalPlanetPosition.z) <= 1e9 &&
               MovementState >= (byte)EMovementState.Walk && MovementState <= (byte)EMovementState.Sail;
    }

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    [NebulaeModel.Networking.WireOrder(0)]
    public ushort PlayerId { get; set; }

    [NebulaeModel.Networking.WireOrder(1)]
    public int LocalPlanetId { get; set; }

    [NebulaeModel.Networking.WireOrder(2)]
    public Float3 LocalPlanetPosition { get; set; }

    [NebulaeModel.Networking.WireOrder(3)]
    public ushort RotationX { get; set; }

    [NebulaeModel.Networking.WireOrder(4)]
    public ushort RotationY { get; set; }

    [NebulaeModel.Networking.WireOrder(5)]
    public ushort RotationZ { get; set; }

    [NebulaeModel.Networking.WireOrder(6)]
    public ushort BodyRotationX { get; set; }

    [NebulaeModel.Networking.WireOrder(7)]
    public ushort BodyRotationY { get; set; }

    [NebulaeModel.Networking.WireOrder(8)]
    public ushort BodyRotationZ { get; set; }

    [NebulaeModel.Networking.WireOrder(9)]
    public byte MovementState { get; set; }

    [NebulaeModel.Networking.WireOrder(10)]
    public ushort HorzSpeed { get; set; }

    [NebulaeModel.Networking.WireOrder(11)]
    public ushort VertSpeed { get; set; }

    [NebulaeModel.Networking.WireOrder(12)]
    public ushort Turning { get; set; }

    [NebulaeModel.Networking.WireOrder(13)]
    public byte JumpWeight { get; set; }

    [NebulaeModel.Networking.WireOrder(14)]
    public byte JumpNormalizedTime { get; set; }

    [NebulaeModel.Networking.WireOrder(15)]
    public byte IdleAnimIndex { get; set; }

    [NebulaeModel.Networking.WireOrder(16)]
    public byte MiningAnimIndex { get; set; }

    [NebulaeModel.Networking.WireOrder(17)]
    public byte MiningWeight { get; set; }

    [NebulaeModel.Networking.WireOrder(18)]
    public PlayerMovement.EFlags Flags { get; set; }

    [NebulaeModel.Networking.WireOrder(19)]
    public short VelX { get; set; }

    [NebulaeModel.Networking.WireOrder(20)]
    public short VelY { get; set; }

    [NebulaeModel.Networking.WireOrder(21)]
    public short VelZ { get; set; }

    /// <summary>Index into <see cref="VelocityScales"/> shared by VelX/VelY/VelZ.</summary>
    [NebulaeModel.Networking.WireOrder(22)]
    public byte VelocityScaleCode { get; set; }
}
