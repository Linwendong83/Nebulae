#region

using System;
using System.Collections.Generic;
using NebulaeModel.Authority;
using NebulaeModel.Networking;

#endregion

namespace NebulaeModel.Packets.Authority;

/// <summary>Which membership change one lifecycle record publishes.</summary>
internal enum AuthorityLifecycleOp : byte
{
    None = 0,
    Spawn = 1,
    Despawn = 2,
    Death = 3
}

/// <summary>One membership change inside an <see cref="AuthorityLifecyclePacket"/>.</summary>
internal readonly struct AuthorityLifecycleRecord
{
    public AuthorityLifecycleRecord(AuthorityLifecycleOp op, in ObjectKey key, long revision)
    {
        Op = op;
        Key = key;
        Revision = revision;
    }

    public AuthorityLifecycleOp Op { get; }
    public ObjectKey Key { get; }
    public long Revision { get; }
}

/// <summary>
/// Compact encoding of records inside one <see cref="AuthorityLifecyclePacket"/>.
/// Sorted stably by NativeId ascending:
///   [Flags:1 (bits 0..1=Op, bit2=GenIsOne, bit3=RevIsOne)]
///   [NativeIdDelta:VarUInt]
///   [Generation:VarUInt (omitted when GenIsOne)]
///   [Revision:VarUInt (omitted when RevIsOne)]
/// Typical record metadata drops from 21B to 2-5B (-76% to -90%).
/// </summary>
internal static class AuthorityLifecycleCodec
{
    private const byte FlagGenIsOne = 1 << 2;
    private const byte FlagRevIsOne = 1 << 3;
    private const int MinRecordBytes = 2;

    public static bool TryEncode(IReadOnlyList<AuthorityLifecycleRecord> records, out byte[] data)
    {
        data = null;
        if (records == null) return false;
        if (records.Count > AuthorityLimits.LifecycleRecordCountMax) return false;

        // Validate everything before sorting or allocating so an invalid record is refused
        // without writing a partial batch and without trusting a per-record size guess.
        var shared = records.Count > 0 ? records[0].Key : default;
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (!IsKnownOp(r.Op) || !AuthorityBatchCodec.SameScope(shared, r.Key) ||
                r.Key.NativeId <= 0 || r.Key.Generation <= 0 || r.Revision <= 0) return false;
        }

        // Stable by NativeId ascending: equal NativeIds keep their original order, so a
        // Spawn -> Death sequence or a generation hand-off is never inverted.
        var order = StableOrder(records);
        var limit = AuthorityLimits.PayloadMaxBytes(AuthorityFamily.Lifecycle);
        long total = 0;
        var prevNativeId = 0;
        for (var i = 0; i < order.Length; i++)
        {
            var record = records[order[i]];
            var idDelta = record.Key.NativeId - prevNativeId;
            prevNativeId = record.Key.NativeId;
            total += 1 + VarInt.SizeOfVarUInt((ulong)idDelta) +
                (record.Key.Generation == 1 ? 0 : VarInt.SizeOfVarUInt(unchecked((ulong)record.Key.Generation))) +
                (record.Revision == 1 ? 0 : VarInt.SizeOfVarUInt(unchecked((ulong)record.Revision)));
            if (total > limit) return false;
        }

        // One exact allocation sized from the validated records.
        var buffer = new byte[(int)total];
        var pos = 0;
        prevNativeId = 0;
        for (var i = 0; i < order.Length; i++)
        {
            var record = records[order[i]];
            var idDelta = record.Key.NativeId - prevNativeId;
            prevNativeId = record.Key.NativeId;

            var flags = (byte)record.Op;
            if (record.Key.Generation == 1) flags |= FlagGenIsOne;
            if (record.Revision == 1) flags |= FlagRevIsOne;

            buffer[pos++] = flags;
            pos = VarInt.WriteVarUInt(buffer, pos, (ulong)idDelta);
            if ((flags & FlagGenIsOne) == 0) pos = VarInt.WriteVarUInt(buffer, pos, unchecked((ulong)record.Key.Generation));
            if ((flags & FlagRevIsOne) == 0) pos = VarInt.WriteVarUInt(buffer, pos, unchecked((ulong)record.Revision));
        }

        if (pos != buffer.Length) return false;
        data = buffer;
        return true;
    }

    /// <summary>Bottom-up stable merge sort over original indexes; equal NativeIds stay in input order.</summary>
    private static int[] StableOrder(IReadOnlyList<AuthorityLifecycleRecord> records)
    {
        var count = records.Count;
        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;
        if (count <= 1) return order;
        var temp = new int[count];
        for (var width = 1; width < count; width <<= 1)
        {
            for (var left = 0; left < count; left += width << 1)
            {
                var mid = Math.Min(left + width, count);
                var right = Math.Min(left + (width << 1), count);
                var a = left; var b = mid; var k = left;
                while (a < mid && b < right)
                {
                    if (records[order[a]].Key.NativeId <= records[order[b]].Key.NativeId) temp[k++] = order[a++];
                    else temp[k++] = order[b++];
                }
                while (a < mid) temp[k++] = order[a++];
                while (b < right) temp[k++] = order[b++];
            }
            var swap = order; order = temp; temp = swap;
        }
        return order;
    }

    private static bool IsKnownOp(AuthorityLifecycleOp op) =>
        op is AuthorityLifecycleOp.Spawn or AuthorityLifecycleOp.Despawn or AuthorityLifecycleOp.Death;

    public static bool TryDecode(byte[] source, int offset, int length, int declaredRecordCount,
        ScopeKey declaredScope, in AuthoritySessionContext context,
        out List<AuthorityLifecycleRecord> records, out AuthorityReject reject)
    {
        records = null;
        reject = AuthorityReject.Accepted;
        if (source == null || offset < 0 || length < 0 || offset > source.Length - length)
        { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "lifecycle bounds"); return false; }

        var pos = offset;
        var end = offset + length;
        var count = declaredRecordCount;
        if (count < 0 || count > AuthorityLimits.LifecycleRecordCountMax)
        { reject = new AuthorityReject(AuthorityRejectCode.PayloadTooLarge, "records=" + count); return false; }

        var shared = new ObjectKey(context.Epoch, declaredScope.Kind, declaredScope.Scope, 0, 0);
        if (count > (end - pos) / MinRecordBytes)
        { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "truncated records"); return false; }

        var result = new List<AuthorityLifecycleRecord>(count);
        var prevNativeId = 0;
        for (var i = 0; i < count; i++)
        {
            if (pos >= end) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " flags"); return false; }
            var flags = source[pos++];
            if ((flags & ~0x0F) != 0) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " unknown flags"); return false; }
            var op = (AuthorityLifecycleOp)(flags & 0x03);
            if (!IsKnownOp(op)) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " op"); return false; }

            int nativeId;
            long generation, revision;
            try
            {
                var idDelta = checked((int)VarInt.ReadVarUInt(source, ref pos, end));
                nativeId = checked(prevNativeId + idDelta);
                prevNativeId = nativeId;
                generation = (flags & FlagGenIsOne) != 0 ? 1L : unchecked((long)VarInt.ReadVarUInt(source, ref pos, end));
                revision = (flags & FlagRevIsOne) != 0 ? 1L : unchecked((long)VarInt.ReadVarUInt(source, ref pos, end));
            }
            catch
            {
                reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " varint");
                return false;
            }
            if (revision <= 0) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " revision"); return false; }
            // Generation/Revision flags are canonical: a value of one is always carried by its
            // flag, never by an explicit VarUInt. Rejecting the other form keeps one encoding.
            if ((flags & FlagGenIsOne) == 0 && generation == 1)
            { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " generation"); return false; }
            if ((flags & FlagRevIsOne) == 0 && revision == 1)
            { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " revision"); return false; }
            var key = new ObjectKey(shared.Epoch, shared.Kind, shared.Scope, nativeId, generation);
            reject = AuthorityEnvelopeGate.ValidateObjectKey(context, key);
            if (reject.IsRejected) return false;
            result.Add(new AuthorityLifecycleRecord(op, key, revision));
        }

        if (pos != end)
        { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "trailing bytes"); return false; }
        records = result;
        return true;
    }
}
