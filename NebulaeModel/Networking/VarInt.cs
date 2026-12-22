using System;
using System.IO;

namespace NebulaeModel.Networking;

/// <summary>
/// Shared unsigned LEB128 and ZigZag signed variable-length integer helpers.
/// </summary>
internal static class VarInt
{
    internal static int SizeOfVarUInt(ulong value)
    {
        var size = 1;
        while (value >= 0x80UL)
        {
            value >>= 7;
            size++;
        }
        return size;
    }

    internal static void WriteVarUInt(BinaryWriter w, ulong value)
    {
        while (value >= 0x80UL)
        {
            w.Write((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        w.Write((byte)value);
    }

    internal static ulong ReadVarUInt(BinaryReader r)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (shift >= 70) throw new InvalidDataException("VarUInt overflow.");
            var b = r.ReadByte();
            // The tenth byte (shift 63) may only contribute the single remaining bit; a
            // continuation bit or any higher payload bit would be silently truncated.
            if (shift == 63 && b > 1) throw new InvalidDataException("VarUInt overflow.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
    }

    internal static void WriteZigZagVarInt(BinaryWriter w, long value)
    {
        var encoded = (ulong)((value << 1) ^ (value >> 63));
        WriteVarUInt(w, encoded);
    }

    internal static long ReadZigZagVarInt(BinaryReader r)
    {
        var encoded = ReadVarUInt(r);
        return (long)(encoded >> 1) ^ -(long)(encoded & 1UL);
    }

    internal static int WriteVarUInt(byte[] buffer, int offset, ulong value)
    {
        while (value >= 0x80UL)
        {
            buffer[offset++] = (byte)((value & 0x7FUL) | 0x80UL);
            value >>= 7;
        }
        buffer[offset++] = (byte)value;
        return offset;
    }

    internal static ulong ReadVarUInt(byte[] buffer, ref int offset, int end)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (offset >= end || shift >= 70) throw new InvalidDataException("Invalid VarUInt.");
            var b = buffer[offset++];
            // The tenth byte (shift 63) carries only bit 63; reject any other value instead of
            // silently dropping bits 64..69 through the shift.
            if (shift == 63 && b > 1) throw new InvalidDataException("Invalid VarUInt.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
    }

    internal static int WriteZigZagVarInt(byte[] buffer, int offset, long value) =>
        WriteVarUInt(buffer, offset, (ulong)((value << 1) ^ (value >> 63)));

    internal static long ReadZigZagVarInt(byte[] buffer, ref int offset, int end)
    {
        var encoded = ReadVarUInt(buffer, ref offset, end);
        return (long)(encoded >> 1) ^ -(long)(encoded & 1UL);
    }
}
