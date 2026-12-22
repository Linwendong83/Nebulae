using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Session;

/// <summary>
/// Marker for the connection-local delta wire type (packet id 181). It is NOT a NetSerializer
/// DTO: <see cref="NebulaeModel.Networking.StateDeltaChannel"/> writes and reads the bytes
/// directly, so no property on this type describes the wire format.
/// </summary>
/// <remarks>
/// Actual wire layout (all integers little-endian, VarUInt = unsigned LEB128):
/// <code>
/// [deltaId:2 = 181][originalPacketId:2][keyLen:VarUInt][key:keyLen bytes]
/// [baselineHash32:4][fromRevision:VarUInt][fieldPatch:rest of packet]
/// </code>
/// There is no packet-level <c>ulong</c> id, no separate baseline/revision pair and no
/// <c>byte[]</c> payload length prefix: the target revision is always <c>fromRevision + 1</c>,
/// the baseline is identified by its 32-bit hash, and the patch runs to the end of the packet.
/// Keeping this type property-free prevents accidental NetSerializer use from emitting a
/// contract that differs from the real one.
/// </remarks>
[PacketId((ushort)181)]
internal sealed class StateDeltaPacket
{
}

/// <summary>
/// Marker for the connection-local baseline repair request (packet id 182). Like
/// <see cref="StateDeltaPacket"/> it is written directly by
/// <see cref="NebulaeModel.Networking.StateDeltaChannel"/> and carries no serialized properties.
/// </summary>
/// <remarks>
/// Actual wire layout: <code>[resyncId:2 = 182][originalPacketId:2][keyLen:VarUInt][key:keyLen bytes]</code>
/// </remarks>
[PacketId((ushort)182)]
internal sealed class StateResyncPacket
{
}
