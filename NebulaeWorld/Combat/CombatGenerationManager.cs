using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.DataStructures;
using NebulaeModel.Packets.Combat;

namespace NebulaeWorld.Combat;

internal sealed class CombatGenerationManager : IDisposable
{
    private readonly object gate = new();
    private readonly CombatGenerationState state = new();

    public long Get(int astro, int id)
    {
        lock (gate)
        {
            var generation = state.Get(astro, id);
            if (generation == 0 && Multiplayer.Session.IsServer) generation = state.Create(astro, id);
            return generation;
        }
    }

    public void Created(int astro, int id)
    {
        if (!Multiplayer.Session.IsServer || id <= 0) return;
        long generation;
        lock (gate) generation = state.Create(astro, id);
        if (!Multiplayer.Session.IsGameLoaded) return;
        // A single generation record is only 20 bytes; LZ4 framing inflates it and allocates
        // several kilobytes per enemy spawn. Live records use the same raw format as snapshots.
        var bytes = new byte[20];
        WriteInt32(bytes, 0, 1);
        WriteInt32(bytes, 4, CombatGenerationState.NormalizeAstro(astro));
        WriteInt32(bytes, 8, id);
        WriteInt64(bytes, 12, generation);
        Multiplayer.Session.Server.SendPacket(new CombatGenerationPacket { Data = bytes });
    }

    public byte[] Export(int planetId = 0)
    {
        var list = new List<(int Astro, int Id, long Generation)>();
        // Space enemies already ship their baseline via the authority snapshot stream.
        if (planetId > 0)
        {
            var enemies = GameMain.galaxy.PlanetById(planetId)?.factory?.enemyPool;
            if (enemies != null) for (var i = 1; i < enemies.Length; i++)
                    if (enemies[i].id == i) list.Add((planetId, i, Get(planetId, i)));
        }
        var bytes = new byte[checked(4 + list.Count * 16)];
        WriteInt32(bytes, 0, list.Count);
        var offset = 4;
        foreach (var item in list)
        {
            WriteInt32(bytes, offset, item.Astro);
            WriteInt32(bytes, offset + 4, item.Id);
            WriteInt64(bytes, offset + 8, item.Generation);
            offset += 16;
        }
        return bytes;
    }

    public void Import(byte[] bytes)
    {
        if (bytes == null || bytes.Length < 4) throw new InvalidDataException("Invalid combat generations");
        var count = ReadInt32(bytes, 0);
        if (count < 0 || count > 1000000 || bytes.Length != 4L + count * 16L)
            throw new InvalidDataException("Invalid combat generations");
        lock (gate)
            for (var i = 0; i < count; i++)
            {
                var offset = 4 + i * 16;
                state.Set(ReadInt32(bytes, offset), ReadInt32(bytes, offset + 4), ReadInt64(bytes, offset + 8));
            }
    }

    public void Dispose() { state.Clear(); }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteInt64(byte[] buffer, int offset, long value)
    {
        WriteInt32(buffer, offset, (int)value);
        WriteInt32(buffer, offset + 4, (int)(value >> 32));
    }

    private static int ReadInt32(byte[] buffer, int offset) =>
        buffer[offset] | buffer[offset + 1] << 8 | buffer[offset + 2] << 16 | buffer[offset + 3] << 24;

    private static long ReadInt64(byte[] buffer, int offset) =>
        (uint)ReadInt32(buffer, offset) | ((long)(uint)ReadInt32(buffer, offset + 4) << 32);
}
