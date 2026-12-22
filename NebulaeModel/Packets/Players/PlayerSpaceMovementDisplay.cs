using System;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Players;

/// <summary>
///     Space-mode player presentation packet (omits planet-local position and VelocityL: 63B vs 87B).
/// </summary>
[PacketId((ushort)157)]
internal sealed class PlayerSpaceMovementDisplay
{
    public PlayerSpaceMovementDisplay() { }

    public PlayerSpaceMovementDisplay(PlayerMovement movement)
    {
        PlayerId = movement.PlayerId;
        UPosition = movement.UPosition;
        RotationX = PlayerMovementDisplay.EncodeEuler(movement.Rotation.x);
        RotationY = PlayerMovementDisplay.EncodeEuler(movement.Rotation.y);
        RotationZ = PlayerMovementDisplay.EncodeEuler(movement.Rotation.z);
        BodyRotationX = PlayerMovementDisplay.EncodeEuler(movement.BodyRotation.x);
        BodyRotationY = PlayerMovementDisplay.EncodeEuler(movement.BodyRotation.y);
        BodyRotationZ = PlayerMovementDisplay.EncodeEuler(movement.BodyRotation.z);
        MovementState = (byte)movement.MovementState;
        HorzSpeed = PlayerMovementDisplay.EncodeSpeed(movement.HorzSpeed);
        VertSpeed = PlayerMovementDisplay.EncodeVerticalSpeed(movement.VertSpeed);
        Turning = PlayerMovementDisplay.EncodeTurning(movement.Turning);
        JumpWeight = PlayerMovementDisplay.EncodeWeight(movement.JumpWeight);
        JumpNormalizedTime = PlayerMovementDisplay.EncodeWeight(movement.JumpNormalizedTime);
        IdleAnimIndex = movement.IdleAnimIndex;
        MiningAnimIndex = movement.MiningAnimIndex;
        MiningWeight = PlayerMovementDisplay.EncodeWeight(movement.MiningWeight);
        Flags = movement.Flags;
    }

    public PlayerMovementDisplay ToDisplay() => new()
    {
        PlayerId = PlayerId,
        LocalPlanetId = -1,
        UPosition = UPosition,
        RotationX = RotationX,
        RotationY = RotationY,
        RotationZ = RotationZ,
        BodyRotationX = BodyRotationX,
        BodyRotationY = BodyRotationY,
        BodyRotationZ = BodyRotationZ,
        MovementState = MovementState,
        HorzSpeed = HorzSpeed,
        VertSpeed = VertSpeed,
        Turning = Turning,
        JumpWeight = JumpWeight,
        JumpNormalizedTime = JumpNormalizedTime,
        IdleAnimIndex = IdleAnimIndex,
        MiningAnimIndex = MiningAnimIndex,
        MiningWeight = MiningWeight,
        Flags = Flags
    };

    public bool HasFinitePose() =>
        !double.IsNaN(UPosition.x) && !double.IsInfinity(UPosition.x) &&
        !double.IsNaN(UPosition.y) && !double.IsInfinity(UPosition.y) &&
        !double.IsNaN(UPosition.z) && !double.IsInfinity(UPosition.z) &&
        Math.Abs(UPosition.x) <= 1e12 && Math.Abs(UPosition.y) <= 1e12 && Math.Abs(UPosition.z) <= 1e12 &&
        MovementState >= (byte)EMovementState.Walk && MovementState <= (byte)EMovementState.Sail;

    [WireOrder(0)] public ushort PlayerId { get; set; }
    [WireOrder(1)] public Double3 UPosition { get; set; }
    [WireOrder(2)] public ushort RotationX { get; set; }
    [WireOrder(3)] public ushort RotationY { get; set; }
    [WireOrder(4)] public ushort RotationZ { get; set; }
    [WireOrder(5)] public ushort BodyRotationX { get; set; }
    [WireOrder(6)] public ushort BodyRotationY { get; set; }
    [WireOrder(7)] public ushort BodyRotationZ { get; set; }
    [WireOrder(8)] public byte MovementState { get; set; }
    [WireOrder(9)] public ushort HorzSpeed { get; set; }
    [WireOrder(10)] public ushort VertSpeed { get; set; }
    [WireOrder(11)] public ushort Turning { get; set; }
    [WireOrder(12)] public byte JumpWeight { get; set; }
    [WireOrder(13)] public byte JumpNormalizedTime { get; set; }
    [WireOrder(14)] public byte IdleAnimIndex { get; set; }
    [WireOrder(15)] public byte MiningAnimIndex { get; set; }
    [WireOrder(16)] public byte MiningWeight { get; set; }
    [WireOrder(17)] public PlayerMovement.EFlags Flags { get; set; }
}
