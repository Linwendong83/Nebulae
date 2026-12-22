#region

using System;
using System.Collections.Generic;
using NebulaeModel.Authority;
using NebulaeModel.Networking;

#endregion

namespace NebulaeModel.Packets.Authority;

/// <summary>
/// Compact delta-keyed encoding of records inside one <see cref="AuthorityWorldStatePacket"/>.
/// Records are sorted stably by NativeId ascending:
///   [Flags:1 (bit0=IsDelta, bit1=BaseIsRevMinus1, bit2=GenIsOne)]
///   [NativeIdDelta:VarUInt]
///   [Generation:VarUInt (omitted when GenIsOne)]
///   [Revision:VarUInt]
///   [RevMinusBase:VarUInt (only when IsDelta &amp;&amp; !BaseIsRevMinus1)]
///   [StateLen:VarUInt][State...]
/// Typical delta record metadata drops from 33B to 5-6B (-79% to -85%).
/// </summary>
internal static class AuthorityWorldStateCodec
{
    private const byte FlagIsDelta = 1 << 0;
    private const byte FlagBaseIsRevMinus1 = 1 << 1;
    private const byte FlagGenIsOne = 1 << 2;

    public const int MinRecordBytes = 4;

    public static bool TryEncode(IReadOnlyList<AuthorityWorldStateRecord> records, out byte[] data)
    {
        data = null;
        if (records == null) return false;
        if (records.Count > AuthorityLimits.StateRecordCountMax) return false;

        // Validate every record before sorting or allocating the output buffer. An invalid record
        // must be refused without a partial encode and without trusting a worst-case size estimate.
        var shared = records.Count > 0 ? records[0].Key : default;
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r.State == null || r.State.Length > AuthorityLimits.StateRecordMaxBytes ||
                r.Key.NativeId <= 0 || r.Key.Generation <= 0 || r.Revision <= 0 ||
                !AuthorityBatchCodec.SameScope(shared, r.Key)) return false;
            if (r.IsDelta && (r.BaseRevision <= 0 || r.BaseRevision >= r.Revision)) return false;
        }

        // Stable by NativeId ascending: equal NativeIds keep their original relative order so a
        // revision chain or a spawn/death sequence is never reordered by an unstable sort.
        var order = StableOrder(records);
        var limit = AuthorityLimits.PayloadMaxBytes(AuthorityFamily.WorldState);
        long total = 0;
        var prevNativeId = 0;
        for (var i = 0; i < order.Length; i++)
        {
            var record = records[order[i]];
            var idDelta = record.Key.NativeId - prevNativeId;
            prevNativeId = record.Key.NativeId;
            var genIsOne = record.Key.Generation == 1;
            var baseIsRevMinusOne = record.IsDelta && record.BaseRevision == record.Revision - 1;
            total += 1 + VarInt.SizeOfVarUInt((ulong)idDelta) +
                (genIsOne ? 0 : VarInt.SizeOfVarUInt(unchecked((ulong)record.Key.Generation))) +
                VarInt.SizeOfVarUInt(unchecked((ulong)record.Revision)) +
                (record.IsDelta && !baseIsRevMinusOne ? VarInt.SizeOfVarUInt((ulong)(record.Revision - record.BaseRevision)) : 0) +
                VarInt.SizeOfVarUInt((ulong)record.State.Length) + record.State.Length;
            if (total > limit) return false;
        }

        // One exact allocation: the size was computed from the very values that are about to be
        // written, so no record can overrun the buffer and no second copy is needed.
        var buffer = new byte[(int)total];
        var pos = 0;
        prevNativeId = 0;
        for (var i = 0; i < order.Length; i++)
        {
            var record = records[order[i]];
            var idDelta = record.Key.NativeId - prevNativeId;
            prevNativeId = record.Key.NativeId;

            byte flags = 0;
            if (record.Key.Generation == 1) flags |= FlagGenIsOne;
            if (record.IsDelta)
            {
                if (record.BaseRevision <= 0 || record.BaseRevision >= record.Revision) return false;
                flags |= FlagIsDelta;
                if (record.BaseRevision == record.Revision - 1) flags |= FlagBaseIsRevMinus1;
            }

            buffer[pos++] = flags;
            pos = VarInt.WriteVarUInt(buffer, pos, (ulong)idDelta);
            if ((flags & FlagGenIsOne) == 0) pos = VarInt.WriteVarUInt(buffer, pos, unchecked((ulong)record.Key.Generation));
            pos = VarInt.WriteVarUInt(buffer, pos, unchecked((ulong)record.Revision));
            if (record.IsDelta && (flags & FlagBaseIsRevMinus1) == 0)
                pos = VarInt.WriteVarUInt(buffer, pos, (ulong)(record.Revision - record.BaseRevision));
            pos = VarInt.WriteVarUInt(buffer, pos, (ulong)record.State.Length);
            Buffer.BlockCopy(record.State, 0, buffer, pos, record.State.Length);
            pos += record.State.Length;
        }

        if (pos != buffer.Length) return false;
        data = buffer;
        return true;
    }

    /// <summary>
    /// Bottom-up stable merge sort over original indexes. Equal NativeIds keep their input order;
    /// the caller owns the scope and key validation, so the comparator only reads NativeId.
    /// </summary>
    private static int[] StableOrder(IReadOnlyList<AuthorityWorldStateRecord> records)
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
                    // <= takes the earlier original index first when NativeIds are equal.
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

    public static bool TryDecode(byte[] source, int offset, int length, int declaredRecordCount,
        ScopeKey declaredScope, in AuthoritySessionContext context,
        out List<AuthorityWorldStateRecord> records, out AuthorityReject reject)
    {
        records = null;
        reject = AuthorityReject.Accepted;
        if (source == null || offset < 0 || length < 0 || offset > source.Length - length)
        {
            reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "world state bounds");
            return false;
        }
        var pos = offset;
        var end = offset + length;
        var count = declaredRecordCount;
        if (count < 0 || count > AuthorityLimits.StateRecordCountMax)
        { reject = new AuthorityReject(AuthorityRejectCode.PayloadTooLarge, "records=" + count); return false; }

        var shared = new ObjectKey(context.Epoch, declaredScope.Kind, declaredScope.Scope, 0, 0);
        if (count > (end - pos) / MinRecordBytes)
        { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "truncated records"); return false; }

        var result = new List<AuthorityWorldStateRecord>(count);
        var prevNativeId = 0;
        for (var i = 0; i < count; i++)
        {
            if (pos >= end) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " flags"); return false; }
            var flags = source[pos++];
            if ((flags & ~0x07) != 0) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " unknown flags"); return false; }
            // BaseIsRevMinus1 has no meaning without IsDelta: the bit would be silently ignored,
            // so a non-canonical flag combination is malformed rather than a different encoding.
            if ((flags & FlagBaseIsRevMinus1) != 0 && (flags & FlagIsDelta) == 0)
            { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " non-canonical flags"); return false; }

            long generation, revision, baseRevision = 0;
            int nativeId, stateLength;
            try
            {
                var idDelta = checked((int)VarInt.ReadVarUInt(source, ref pos, end));
                nativeId = checked(prevNativeId + idDelta);
                prevNativeId = nativeId;
                generation = (flags & FlagGenIsOne) != 0 ? 1L : unchecked((long)VarInt.ReadVarUInt(source, ref pos, end));
                revision = unchecked((long)VarInt.ReadVarUInt(source, ref pos, end));
                if (revision <= 0) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " revision"); return false; }
                // GenIsOne is canonical: a generation of one is always carried by its flag,
                // never by an explicit VarUInt.
                if ((flags & FlagGenIsOne) == 0 && generation == 1)
                { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " generation"); return false; }
                if ((flags & FlagIsDelta) != 0)
                {
                    if ((flags & FlagBaseIsRevMinus1) != 0) baseRevision = revision - 1;
                    else
                    {
                        var diff = unchecked((long)VarInt.ReadVarUInt(source, ref pos, end));
                        if (diff <= 0 || diff >= revision) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "state base revision"); return false; }
                        baseRevision = revision - diff;
                    }
                    if (baseRevision <= 0 || baseRevision >= revision) { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "state base revision"); return false; }
                }
                stateLength = checked((int)VarInt.ReadVarUInt(source, ref pos, end));
            }
            catch
            {
                reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " varint");
                return false;
            }

            var key = new ObjectKey(shared.Epoch, shared.Kind, shared.Scope, nativeId, generation);
            reject = AuthorityEnvelopeGate.ValidateObjectKey(context, key);
            if (reject.IsRejected) return false;
            if (stateLength < 0 || stateLength > AuthorityLimits.StateRecordMaxBytes)
            { reject = new AuthorityReject(AuthorityRejectCode.PayloadTooLarge, "record " + i + " state"); return false; }
            if (stateLength > end - pos)
            { reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "record " + i + " state"); return false; }
            var state = new byte[stateLength];
            if (stateLength > 0) Buffer.BlockCopy(source, pos, state, 0, stateLength);
            pos += stateLength;
            result.Add(new AuthorityWorldStateRecord(key, revision, state, baseRevision));
        }

        if (pos != end)
        {
            reject = new AuthorityReject(AuthorityRejectCode.MalformedEnvelope, "trailing bytes");
            return false;
        }
        records = result;
        return true;
    }
}

/// <summary>One object's absolute state inside a world-state batch.</summary>
internal readonly struct AuthorityWorldStateRecord
{
    public AuthorityWorldStateRecord(in ObjectKey key, long revision, byte[] state, long baseRevision = 0)
    {
        Key = key;
        Revision = revision;
        State = state;
        BaseRevision = baseRevision;
    }

    public long BaseRevision { get; }
    public bool IsDelta => BaseRevision != 0;
    public ObjectKey Key { get; }
    public long Revision { get; }
    /// <summary>Opaque canonical state. Its layout is owned by the adapter that produced it.</summary>
    public byte[] State { get; }
}
