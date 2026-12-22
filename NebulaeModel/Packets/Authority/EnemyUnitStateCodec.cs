using System;
using System.IO;
using NebulaeModel.Networking;
using UnityEngine;

namespace NebulaeModel.Packets.Authority;

/// <summary>
/// Compact structured codec for EnemyUnitComponent (replaces opaque native Export):
/// - Eliminates blockSkill (8B, unconditionally cleared on client)
/// - Encodes HatredList via ActiveMask:1B + active slots only (typically 9-17B vs fixed 65B)
/// - Uses half-precision repulsion/disturbValue (8B vs 16B) and VarUInt-free fixed scalars
/// </summary>
internal static class EnemyUnitStateCodec
{
    public const int MaxBytes = 256;
    public const int MaxPoolId = 65536;
    private const byte FormatVersion = 1;
    // FormatVersion + fixed scalars + assault linkage + hatred mask, with an empty assault list
    // and no active hatred slots. Keep in sync with the field order below.
    private const int MinimumBytes = 57;

    public static byte[] Encode(in EnemyUnitComponent unit)
    {
        var buffer = new byte[MaxBytes];
        var pos = 0;
        buffer[pos++] = FormatVersion;
        WriteInt(buffer, ref pos, unit.id);
        WriteInt(buffer, ref pos, unit.planetId);
        WriteInt(buffer, ref pos, unit.enemyId);
        WriteShort(buffer, ref pos, (short)unit.protoId);
        buffer[pos++] = (byte)Math.Max(0, Math.Min(255, unit.level));
        WriteUShort(buffer, ref pos, unchecked((ushort)unit.baseId));
        WriteInt(buffer, ref pos, unit.baseEnemyId);
        buffer[pos++] = (byte)unit.behavior;
        WriteInt(buffer, ref pos, unit.stateTick);
        WriteShort(buffer, ref pos, unchecked((short)unit.fire0));
        WriteShort(buffer, ref pos, unchecked((short)unit.fire1));
        WriteShort(buffer, ref pos, unchecked((short)unit.fire2));
        WriteShort(buffer, ref pos, unchecked((short)unit.heat));
        WriteUShort(buffer, ref pos, CompactMath.EncodeHalf(unit.repulsion.x));
        WriteUShort(buffer, ref pos, CompactMath.EncodeHalf(unit.repulsion.y));
        WriteUShort(buffer, ref pos, CompactMath.EncodeHalf(unit.repulsion.z));
        WriteUShort(buffer, ref pos, CompactMath.EncodeHalf(unit.disturbValue));

        // Assaults target queue (count 0..2).
        var aCount = (byte)Math.Max(0, Math.Min(2, unit.assaults.count));
        buffer[pos++] = aCount;
        if (aCount > 0)
        {
            WriteFloat(buffer, ref pos, unit.assaults.target.x);
            WriteFloat(buffer, ref pos, unit.assaults.target.y);
            WriteFloat(buffer, ref pos, unit.assaults.target.z);
        }
        if (aCount > 1)
        {
            WriteFloat(buffer, ref pos, unit.assaults.tar1.x);
            WriteFloat(buffer, ref pos, unit.assaults.tar1.y);
            WriteFloat(buffer, ref pos, unit.assaults.tar1.z);
        }
        WriteInt(buffer, ref pos, unit.assaults.targetAstroId);
        WriteInt(buffer, ref pos, unit.assaults.targetObject);
        WriteInt(buffer, ref pos, unit.assaults.threatCarry);

        // Sparse HatredList: 1B ActiveMask + only non-zero slots (8B each vs 65B fixed).
        var maskPos = pos++;
        byte mask = 0;
        WriteHatredSlot(buffer, ref pos, ref mask, 0, unit.hatred.max);
        WriteHatredSlot(buffer, ref pos, ref mask, 1, unit.hatred.h1);
        WriteHatredSlot(buffer, ref pos, ref mask, 2, unit.hatred.h2);
        WriteHatredSlot(buffer, ref pos, ref mask, 3, unit.hatred.h3);
        WriteHatredSlot(buffer, ref pos, ref mask, 4, unit.hatred.h4);
        WriteHatredSlot(buffer, ref pos, ref mask, 5, unit.hatred.h5);
        WriteHatredSlot(buffer, ref pos, ref mask, 6, unit.hatred.h6);
        WriteHatredSlot(buffer, ref pos, ref mask, 7, unit.hatred.min);
        buffer[maskPos] = mask;

        if (pos > MaxBytes) throw new InvalidDataException("Enemy unit state exceeds its bound.");
        var result = new byte[pos];
        Buffer.BlockCopy(buffer, 0, result, 0, pos);
        return result;
    }

    public static bool TryDecode(byte[] bytes, out EnemyUnitComponent unit)
    {
        unit = default;
        if (bytes == null || bytes.Length < MinimumBytes || bytes.Length > MaxBytes) return false;
        if (bytes[0] != FormatVersion) return false;
        var pos = 1;
        var end = bytes.Length;
        try
        {
            unit.id = ReadInt(bytes, ref pos, end);
            unit.planetId = ReadInt(bytes, ref pos, end);
            unit.enemyId = ReadInt(bytes, ref pos, end);
            unit.protoId = ReadShort(bytes, ref pos, end);
            unit.level = ReadByte(bytes, ref pos, end);
            unit.baseId = ReadUShort(bytes, ref pos, end);
            unit.baseEnemyId = ReadInt(bytes, ref pos, end);
            unit.behavior = (EEnemyBehavior)ReadByte(bytes, ref pos, end);
            unit.stateTick = ReadInt(bytes, ref pos, end);
            unit.fire0 = ReadShort(bytes, ref pos, end);
            unit.fire1 = ReadShort(bytes, ref pos, end);
            unit.fire2 = ReadShort(bytes, ref pos, end);
            unit.heat = ReadShort(bytes, ref pos, end);
            unit.repulsion.x = CompactMath.DecodeHalf(ReadUShort(bytes, ref pos, end));
            unit.repulsion.y = CompactMath.DecodeHalf(ReadUShort(bytes, ref pos, end));
            unit.repulsion.z = CompactMath.DecodeHalf(ReadUShort(bytes, ref pos, end));
            unit.disturbValue = CompactMath.DecodeHalf(ReadUShort(bytes, ref pos, end));

            var aCount = ReadByte(bytes, ref pos, end);
            if (aCount > 2) return false;
            unit.assaults.count = aCount;
            if (aCount > 0)
            {
                unit.assaults.target.x = ReadFloat(bytes, ref pos, end);
                unit.assaults.target.y = ReadFloat(bytes, ref pos, end);
                unit.assaults.target.z = ReadFloat(bytes, ref pos, end);
            }
            if (aCount > 1)
            {
                unit.assaults.tar1.x = ReadFloat(bytes, ref pos, end);
                unit.assaults.tar1.y = ReadFloat(bytes, ref pos, end);
                unit.assaults.tar1.z = ReadFloat(bytes, ref pos, end);
            }
            unit.assaults.targetAstroId = ReadInt(bytes, ref pos, end);
            unit.assaults.targetObject = ReadInt(bytes, ref pos, end);
            unit.assaults.threatCarry = ReadInt(bytes, ref pos, end);

            var mask = ReadByte(bytes, ref pos, end);
            if ((mask & (1 << 0)) != 0) unit.hatred.max = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 1)) != 0) unit.hatred.h1 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 2)) != 0) unit.hatred.h2 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 3)) != 0) unit.hatred.h3 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 4)) != 0) unit.hatred.h4 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 5)) != 0) unit.hatred.h5 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 6)) != 0) unit.hatred.h6 = ReadHatredSlot(bytes, ref pos, end);
            if ((mask & (1 << 7)) != 0) unit.hatred.min = ReadHatredSlot(bytes, ref pos, end);
            unit.blockSkill = default;
            return pos == end && IsValid(unit);
        }
        catch { return false; }
    }

    private static void WriteHatredSlot(byte[] buf, ref int pos, ref byte mask, int bit, in HatredTarget slot)
    {
        if (slot.target == 0 && slot.value == 0) return;
        mask |= (byte)(1 << bit);
        WriteInt(buf, ref pos, slot.target);
        WriteInt(buf, ref pos, slot.value);
    }

    private static HatredTarget ReadHatredSlot(byte[] buf, ref int pos, int end) =>
        new() { target = ReadInt(buf, ref pos, end), value = ReadInt(buf, ref pos, end) };

    private static void WriteUShort(byte[] buf, ref int pos, ushort v) { buf[pos++] = (byte)v; buf[pos++] = (byte)(v >> 8); }
    private static void WriteShort(byte[] buf, ref int pos, short v) => WriteUShort(buf, ref pos, unchecked((ushort)v));
    private static void WriteInt(byte[] buf, ref int pos, int v)
    { buf[pos++] = (byte)v; buf[pos++] = (byte)(v >> 8); buf[pos++] = (byte)(v >> 16); buf[pos++] = (byte)(v >> 24); }
    private static void WriteFloat(byte[] buf, ref int pos, float v) => WriteInt(buf, ref pos, WireBits.FromSingle(v));

    private static byte ReadByte(byte[] buf, ref int pos, int end)
    { if (pos >= end) throw new EndOfStreamException(); return buf[pos++]; }
    private static ushort ReadUShort(byte[] buf, ref int pos, int end)
    { if (pos + 2 > end) throw new EndOfStreamException(); var v = (ushort)(buf[pos] | (buf[pos + 1] << 8)); pos += 2; return v; }
    private static short ReadShort(byte[] buf, ref int pos, int end) => unchecked((short)ReadUShort(buf, ref pos, end));
    private static int ReadInt(byte[] buf, ref int pos, int end)
    { if (pos + 4 > end) throw new EndOfStreamException(); var v = buf[pos] | (buf[pos + 1] << 8) | (buf[pos + 2] << 16) | (buf[pos + 3] << 24); pos += 4; return v; }
    private static float ReadFloat(byte[] buf, ref int pos, int end) => WireBits.ToSingle(ReadInt(buf, ref pos, end));

    internal static bool IsValid(in EnemyUnitComponent unit) => unit.id > 0 && unit.id <= MaxPoolId &&
        unit.enemyId > 0 && unit.protoId > 0 && unit.level >= 0 && unit.level <= 100 &&
        (byte)unit.behavior <= GroundEnemyStateCodec.MaxUnitBehavior &&
        unit.assaults.count >= 0 && unit.assaults.count <= 2 &&
        Finite(unit.repulsion.x) && Finite(unit.repulsion.y) && Finite(unit.repulsion.z) &&
        Finite(unit.disturbValue);

    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
