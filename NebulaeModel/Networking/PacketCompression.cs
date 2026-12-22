#region

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.Logger;
using NebulaeModel.Packets.Authority;
using NebulaeModel.Packets.Combat;
using NebulaeModel.Packets.GameStates;
using NebulaeModel.Packets.Planet;
using NebulaeModel.Packets.Routers;
using NebulaeModel.Packets.Session;
using ZstdSharp;

#endregion

namespace NebulaeModel.Networking;

/// <summary>
/// Wire framing using NBLE magic header + 1B flags + 4B decoded length:
///   bit 7 (0x80) = FlagBatch (payload is [count:VarUInt][len0:VarUInt][pkt0]...)
///   bit 6 (0x40) = FlagChunk (payload is [offset:int32][slice of a larger inner NBLE frame])
///   bits 0..2    = Compression mode: Raw=0, StreamZstd=1, BulkZstd=2
/// Legacy FlagDeflate is removed (incompatible 1.1.8 wire protocol).
/// </summary>
internal static class PacketCompression
{
    public const uint Signature = 0x454C424E;
    public const int FlagOffset = sizeof(uint);
    public const int LengthOffset = FlagOffset + sizeof(byte);
    public const int HeaderBytes = LengthOffset + sizeof(int);

    /// <summary>Frame payload is uncompressed.</summary>
    public const byte FlagRaw = 0;

    /// <summary>Frame payload is compressed with connection-scoped Zstd (Level 1).</summary>
    public const byte FlagStreamZstd = 1;

    /// <summary>Frame payload is compressed with stateless bulk Zstd (Level 3).</summary>
    public const byte FlagBulkZstd = 2;

    /// <summary>Compression mask (bits 0..2).</summary>
    public const byte CompressionMask = 0x07;

    /// <summary>Bit 7: payload contains a transport batch of serialized packets.</summary>
    public const byte FlagBatch = 0x80;

    /// <summary>Bit 6: payload carries a 32 KiB slice of a larger already-framed message.</summary>
    public const byte FlagChunk = 0x40;

    public const int CompressionThresholdBytes = 128 * 1024;
    public const int StateCompressionThresholdBytes = 192;
    public const int MaxDecompressedMessageBytes = 64 * 1024 * 1024;
    public const int MaxBatchPackets = 256;

    /// <summary>Connected bulk snapshots are sliced at 32 KiB so urgent frames can interleave.</summary>
    public const int FragmentPayloadBytes = 32 * 1024;

    private static readonly ushort planetRuntimeId = WireContract.PacketId(typeof(PlanetDataResponse));
    private static readonly ushort factoryDataId = WireContract.PacketId(typeof(FactoryData));
    private static readonly ushort dysonSphereDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Universe.DysonSphereData));
    private static readonly ushort dysonLaunchDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Universe.DysonLaunchDataPacket));
    private static readonly ushort statisticsDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Statistics.StatisticsDataPacket));
    private static readonly ushort statisticUpdateDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Statistics.StatisticUpdateDataPacket));
    private static readonly ushort statisticsExtraDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Statistics.StatisticsExtraDataPacket));
    private static readonly ushort statisticsReferenceTipId = WireContract.PacketId(typeof(NebulaeModel.Packets.Statistics.StatisticsReferenceSpeedTipPacket));
    private static readonly ushort combatGenerationId = WireContract.PacketId(typeof(CombatGenerationPacket));
    private static readonly ushort globalDataId = WireContract.PacketId(typeof(GlobalGameDataResponse));
    private static readonly ushort joinChunkId = WireContract.PacketId(typeof(JoinDataTransferChunk));
    private static readonly ushort facilityDirectoryId = WireContract.PacketId(typeof(NebulaeModel.Packets.Logistics.ControlPanel.FacilityDirectoryPacket));
    private static readonly ushort facilityDirectoryDeltaId = WireContract.PacketId(typeof(NebulaeModel.Packets.Logistics.ControlPanel.FacilityDirectoryDeltaPacket));
    private static readonly ushort warningDataId = WireContract.PacketId(typeof(NebulaeModel.Packets.Warning.WarningDataPacket));
    private static readonly ushort snapshotChunkId = WireContract.PacketId(typeof(AuthoritySnapshotChunkPacket));
    private static readonly ushort stateDeltaId = WireContract.PacketId(typeof(StateDeltaPacket));
    private static readonly ushort worldStateId = WireContract.PacketId(typeof(AuthorityWorldStatePacket));
    private static readonly ushort playerCombatStateId = WireContract.PacketId(typeof(AuthorityPlayerCombatStatePacket));
    private static readonly ushort lifecycleId = WireContract.PacketId(typeof(AuthorityLifecyclePacket));
    private static readonly ushort battleVisualId = WireContract.PacketId(typeof(BattleVisualPacket));
    private static readonly ushort playerWeaponId = WireContract.PacketId(typeof(PlayerWeaponPacket));
    private static readonly ushort fragmentInfoId = WireContract.PacketId(typeof(FragmentInfo));
    // Routed fan-out envelopes are not transport batches any more, but a single routed packet can
    // still be worth stream compression when it is the only item in a frame.
    private static readonly ushort starBroadcastId = WireContract.PacketId(typeof(StarBroadcastPacket));

    private static bool ShouldCompress(byte[] packet, bool favorLatency)
    {
        if (packet.Length < StateCompressionThresholdBytes) return false;
        if (IsPrecompressed(packet)) return false;
        if (packet.Length >= CompressionThresholdBytes) return true;
        var id = BitConverter.ToUInt16(packet, 0);
        if (favorLatency && (id == worldStateId || id == playerCombatStateId || id == lifecycleId ||
            id == battleVisualId || id == playerWeaponId || id == stateDeltaId))
            return false;
        return id == starBroadcastId || id == stateDeltaId || id == snapshotChunkId || id == worldStateId ||
               id == playerCombatStateId || id == lifecycleId || id == battleVisualId || id == playerWeaponId ||
               id == dysonLaunchDataId;
    }

    internal static bool IsPrecompressed(byte[] packet)
    {
        if (packet == null || packet.Length < 3) return false;
        var id = BitConverter.ToUInt16(packet, 0);
        if (id == planetRuntimeId || id == factoryDataId || id == dysonSphereDataId ||
            id == statisticsDataId || id == statisticUpdateDataId || id == statisticsExtraDataId ||
            id == statisticsReferenceTipId || id == warningDataId || id == combatGenerationId ||
            id == facilityDirectoryId || id == facilityDirectoryDeltaId || id == joinChunkId)
            return true;
        if (id != globalDataId) return false;
        var type = (GlobalGameDataResponse.EDataType)packet[2];
        return type is GlobalGameDataResponse.EDataType.History or GlobalGameDataResponse.EDataType.GalacticTransport
            or GlobalGameDataResponse.EDataType.SpaceSector or GlobalGameDataResponse.EDataType.MilestoneSystem
            or GlobalGameDataResponse.EDataType.TrashSystem or GlobalGameDataResponse.EDataType.GalacticDigital
            or GlobalGameDataResponse.EDataType.Goals or GlobalGameDataResponse.EDataType.KillStatistics
            or GlobalGameDataResponse.EDataType.Ready or GlobalGameDataResponse.EDataType.Session or GlobalGameDataResponse.EDataType.PlanetBaseline;
    }

    /// <summary>
    /// Large connected snapshot packets are put on the bulk lane and sliced into 32 KiB frames.
    /// The receiver transparently reassembles them before normal decoding.
    /// </summary>
    internal static bool ShouldFragment(byte[] packet)
    {
        if (packet == null || packet.Length <= FragmentPayloadBytes || packet.Length < 3) return false;
        var id = BitConverter.ToUInt16(packet, 0);
        return id == factoryDataId || id == dysonSphereDataId;
    }

    /// <summary>A small progress hint that carries no game state; it may pass causal barriers.</summary>
    internal static bool IsBarrierExempt(byte[] packet) =>
        packet != null && packet.Length >= sizeof(ushort) && BitConverter.ToUInt16(packet, 0) == fragmentInfoId;

    public static byte[] WrapForSend(byte[] packet, bool favorLatency = false,
        ConnectionCompressionContext streamContext = null, bool bypassStreamDictionary = false)
    {
        if (packet == null) throw new ArgumentNullException(nameof(packet));
        if (packet.Length < sizeof(ushort) || packet.Length > MaxDecompressedMessageBytes)
            throw new InvalidDataException("Invalid packet length.");

        if (bypassStreamDictionary || IsPrecompressed(packet))
            return Frame(packet, FlagRaw, packet.Length);

        if (!ShouldCompress(packet, favorLatency))
            return Frame(packet, FlagRaw, packet.Length);

        return WrapCompressed(packet, FlagRaw, streamContext, packet.Length >= CompressionThresholdBytes);
    }

    /// <summary>
    /// Encodes a pure transport NBLE batch frame covering any packet types.
    /// Precompressed / oversize packets must never be included (see OrderedSendQueue) and are
    /// rejected here rather than silently polluting the streaming dictionary or exceeding the
    /// receiver's decoded-size ceiling.
    /// </summary>
    public static byte[] WrapBatch(IReadOnlyList<byte[]> packets,
        ConnectionCompressionContext streamContext = null, bool favorLatency = false)
    {
        if (packets == null || packets.Count == 0) throw new ArgumentException("Empty batch.", nameof(packets));
        if (packets.Count == 1) return WrapForSend(packets[0], favorLatency, streamContext);
        if (packets.Count > MaxBatchPackets)
            throw new InvalidDataException($"NBLE batch exceeds {MaxBatchPackets} packets.");

        long size = VarInt.SizeOfVarUInt((ulong)packets.Count);
        for (var i = 0; i < packets.Count; i++)
        {
            var p = packets[i];
            if (p == null || p.Length < sizeof(ushort))
                throw new InvalidDataException("Invalid batched packet.");
            if (p.Length > MaxDecompressedMessageBytes || IsPrecompressed(p) || ShouldFragment(p))
                throw new InvalidDataException("Precompressed or oversized packet cannot join an NBLE batch.");
            size += VarInt.SizeOfVarUInt((ulong)p.Length) + p.Length;
            if (size > MaxDecompressedMessageBytes)
                throw new InvalidDataException("NBLE batch exceeds the decompressed message limit.");
        }

        var raw = new byte[(int)size];
        var pos = VarInt.WriteVarUInt(raw, 0, (ulong)packets.Count);
        for (var i = 0; i < packets.Count; i++)
        {
            var p = packets[i];
            pos = VarInt.WriteVarUInt(raw, pos, (ulong)p.Length);
            Buffer.BlockCopy(p, 0, raw, pos, p.Length);
            pos += p.Length;
        }

        if (raw.Length < StateCompressionThresholdBytes || (favorLatency && raw.Length < 4096))
            return Frame(raw, FlagBatch | FlagRaw, raw.Length);

        return WrapCompressed(raw, FlagBatch, streamContext, raw.Length >= CompressionThresholdBytes);
    }

    private static byte[] WrapCompressed(byte[] payload, byte baseFlags,
        ConnectionCompressionContext streamContext, bool useBulk)
    {
        if (!useBulk && streamContext != null)
        {
            // Streaming frames always advance the rolling encoder dictionary. They MUST be sent
            // as FlagStreamZstd even when they expand: emitting FlagRaw after the encoder advanced
            // would permanently desynchronize the peer's decoder.
            byte[] rented;
            int written;
            try
            {
                written = streamContext.CompressStream(payload, 0, payload.Length, out rented);
            }
            catch (Exception error) when (error is ZstdException or ObjectDisposedException)
            {
                throw new InvalidDataException("Zstd streaming compression failed.", error);
            }
            try
            {
                var framed = new byte[HeaderBytes + written];
                WriteHeader(framed, (byte)(baseFlags | FlagStreamZstd), payload.Length);
                Buffer.BlockCopy(rented, 0, framed, HeaderBytes, written);
                return framed;
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }

        try
        {
            var compressed = ConnectionCompressionContext.CompressBulk(payload, 0, payload.Length);
            if (compressed.Length < payload.Length)
            {
                var framed = new byte[HeaderBytes + compressed.Length];
                WriteHeader(framed, (byte)(baseFlags | FlagBulkZstd), payload.Length);
                Buffer.BlockCopy(compressed, 0, framed, HeaderBytes, compressed.Length);
                return framed;
            }
        }
        catch (Exception exception)
        {
            Log.Warn($"Zstd bulk compression failed, sending {payload.Length} bytes raw: {exception.Message}");
        }
        return Frame(payload, (byte)(baseFlags | FlagRaw), payload.Length);
    }

    /// <summary>
    /// Slices a complete inner NBLE frame into FlagChunk frames carrying [offset:int32][bytes].
    /// Chunks are emitted lazily; only the last chunk finishes the receiver-side reassembly.
    /// </summary>
    internal static IEnumerable<byte[]> FragmentFrame(byte[] framed)
    {
        if (framed == null || framed.Length < HeaderBytes || framed.Length > MaxDecompressedMessageBytes + HeaderBytes)
            throw new InvalidDataException("Invalid frame for fragmentation.");
        for (var offset = 0; offset < framed.Length; offset += FragmentPayloadBytes)
        {
            var count = Math.Min(FragmentPayloadBytes, framed.Length - offset);
            var chunk = new byte[HeaderBytes + sizeof(int) + count];
            WriteHeader(chunk, FlagChunk | FlagRaw, framed.Length);
            WriteInt32(chunk, HeaderBytes, offset);
            Buffer.BlockCopy(framed, offset, chunk, HeaderBytes + sizeof(int), count);
            yield return chunk;
        }
    }

    /// <summary>True when a received wire frame is one slice of a fragmented message.</summary>
    internal static bool IsChunkFrame(byte[] frame)
    {
        return frame != null && frame.Length > HeaderBytes + sizeof(int) &&
               BitConverter.ToUInt32(frame, 0) == Signature && (frame[FlagOffset] & FlagChunk) != 0;
    }

    /// <summary>
    /// Appends one FlagChunk frame to per-connection reassembly state. Returns the complete inner
    /// frame when the last slice arrives, otherwise null. Any non-sequential or oversized slicing
    /// raises <see cref="InvalidDataException"/> so the connection closes cleanly.
    /// </summary>
    internal static byte[] AppendChunk(byte[] frame, ref byte[] buffer, ref int received)
    {
        if (frame == null || frame.Length <= HeaderBytes + sizeof(int) || BitConverter.ToUInt32(frame, 0) != Signature)
            throw new InvalidDataException("Invalid chunk frame header.");
        var flags = frame[FlagOffset];
        if ((flags & FlagChunk) == 0 || (flags & CompressionMask) != FlagRaw ||
            (flags & ~(FlagChunk | CompressionMask)) != 0)
            throw new InvalidDataException("Invalid chunk frame flags.");
        var total = BitConverter.ToInt32(frame, LengthOffset);
        if (total < HeaderBytes || total > MaxDecompressedMessageBytes + HeaderBytes)
            throw new InvalidDataException("Invalid chunked frame length.");
        var offset = BitConverter.ToInt32(frame, HeaderBytes);
        var count = frame.Length - HeaderBytes - sizeof(int);
        if (received == 0)
        {
            if (offset != 0) throw new InvalidDataException("Chunked frame must start at offset 0.");
            buffer = new byte[total];
        }
        else if (offset != received || buffer == null || buffer.Length != total)
        {
            throw new InvalidDataException("Out-of-order chunked frame.");
        }
        if (count <= 0 || count > total - received)
            throw new InvalidDataException("Chunked frame exceeds its declared length.");
        Buffer.BlockCopy(frame, HeaderBytes + sizeof(int), buffer, received, count);
        received += count;
        if (received != total) return null;
        var complete = buffer;
        buffer = null;
        received = 0;
        return complete;
    }

    public static byte[] UnwrapForReceive(byte[] message, ConnectionCompressionContext streamContext = null)
    {
        var payload = UnwrapPayload(message, streamContext, out var isBatch);
        if (isBatch) throw new InvalidDataException("Unexpected batch frame on single-packet receive path.");
        return payload;
    }

    /// <summary>
    /// Unwraps either a single-packet frame or a transport NBLE batch frame.
    /// Returns one or more complete serialized packets in wire order.
    /// </summary>
    public static void UnwrapFrame(byte[] message, ConnectionCompressionContext streamContext, List<byte[]> output)
    {
        var payload = UnwrapPayload(message, streamContext, out var isBatch);
        if (!isBatch)
        {
            output.Add(payload);
            return;
        }
        var pos = 0;
        var end = payload.Length;
        var count = checked((int)VarInt.ReadVarUInt(payload, ref pos, end));
        if (count <= 0 || count > MaxBatchPackets)
            throw new InvalidDataException($"Invalid NBLE batch count {count}.");
        for (var i = 0; i < count; i++)
        {
            var len = checked((int)VarInt.ReadVarUInt(payload, ref pos, end));
            if (len < sizeof(ushort) || len > end - pos)
                throw new InvalidDataException("Truncated packet inside NBLE batch.");
            var child = new byte[len];
            Buffer.BlockCopy(payload, pos, child, 0, len);
            pos += len;
            output.Add(child);
        }
        if (pos != end)
            throw new InvalidDataException("Trailing bytes inside NBLE batch.");
    }

    private static byte[] UnwrapPayload(byte[] message, ConnectionCompressionContext streamContext, out bool isBatch)
    {
        if (message == null || message.Length <= HeaderBytes || BitConverter.ToUInt32(message, 0) != Signature)
            throw new InvalidDataException("Invalid packet frame header.");
        var flags = message[FlagOffset];
        isBatch = (flags & FlagBatch) != 0;
        var mode = (byte)(flags & CompressionMask);
        if ((flags & ~(FlagBatch | CompressionMask)) != 0)
            throw new InvalidDataException($"Unknown packet frame flags {flags}.");
        var length = BitConverter.ToInt32(message, LengthOffset);
        if (length < sizeof(ushort) || length > MaxDecompressedMessageBytes)
            throw new InvalidDataException("Invalid decoded packet length.");

        var compressedLen = message.Length - HeaderBytes;
        switch (mode)
        {
            case FlagRaw:
                if (compressedLen != length)
                    throw new InvalidDataException("Raw packet length does not match its frame header.");
                var raw = new byte[length];
                Buffer.BlockCopy(message, HeaderBytes, raw, 0, length);
                return raw;
            case FlagStreamZstd:
                if (streamContext == null)
                    throw new InvalidDataException("Stream Zstd frame received without compression context.");
                try
                {
                    return streamContext.DecompressStream(message, HeaderBytes, compressedLen, length);
                }
                catch (InvalidDataException) { throw; }
                catch (Exception error) when (error is ZstdException or ObjectDisposedException or ArgumentException or OverflowException)
                {
                    throw new InvalidDataException("Invalid Zstd stream frame.", error);
                }
            case FlagBulkZstd:
                try
                {
                    return ConnectionCompressionContext.DecompressBulk(message, HeaderBytes, compressedLen, length);
                }
                catch (InvalidDataException) { throw; }
                catch (Exception error) when (error is ZstdException or ObjectDisposedException or ArgumentException or OverflowException)
                {
                    throw new InvalidDataException("Invalid Zstd bulk frame.", error);
                }
            default:
                throw new InvalidDataException($"Unknown packet compression mode {mode}.");
        }
    }

    private static void WriteHeader(byte[] buffer, byte flag, int packetLength)
    {
        WriteInt32(buffer, 0, unchecked((int)Signature));
        buffer[FlagOffset] = flag;
        WriteInt32(buffer, LengthOffset, packetLength);
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static byte[] Frame(byte[] payload, byte flag, int packetLength)
    {
        var framed = new byte[payload.Length + HeaderBytes];
        WriteHeader(framed, flag, packetLength);
        Buffer.BlockCopy(payload, 0, framed, HeaderBytes, payload.Length);
        return framed;
    }
}
