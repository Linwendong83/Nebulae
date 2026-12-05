using System.Collections.Generic;
using NebulaeModel.Networking;

namespace NebulaeModel.Packets.Trash;

[NebulaeModel.Networking.PacketId(2929721336225327657UL)]
internal class TrashSystemLootFilterPacket
{
    private const int MaxGlobalBans = 10000;
    private const int MaxCustomSettings = 1000000;

    public TrashSystemLootFilterPacket() { }

    public TrashSystemLootFilterPacket(byte[] enemyDropBansData)
    {
        EnemyDropBansData = enemyDropBansData;
    }

    [NebulaeModel.Networking.WireOrder(0)]
    public byte[] EnemyDropBansData { get; set; }

    public static TrashSystemLootFilterPacket Capture(TrashSystem trashSystem)
    {
        using var writer = new BinaryUtils.Writer();
        var bw = writer.BinaryWriter;
        bw.Write(trashSystem.globalEnemyDropBans.Count);
        foreach (var itemId in trashSystem.globalEnemyDropBans)
        {
            bw.Write(itemId);
        }
        bw.Write(trashSystem.customEnemyDropSettings.Count);
        foreach (var entry in trashSystem.customEnemyDropSettings)
        {
            bw.Write(entry.Key);
            bw.Write(entry.Value);
        }
        return new TrashSystemLootFilterPacket(writer.CloseAndGetBytes());
    }

    public static bool TryApply(TrashSystem trashSystem, byte[] data)
    {
        if (trashSystem == null || data == null || data.Length == 0) return false;
        using var reader = new BinaryUtils.Reader(data);
        var br = reader.BinaryReader;
        var globalCount = br.ReadInt32();
        if (globalCount < 0 || globalCount > MaxGlobalBans) return false;
        var globalBans = new HashSet<int>();
        for (var i = 0; i < globalCount; i++)
        {
            globalBans.Add(br.ReadInt32());
        }
        var customCount = br.ReadInt32();
        if (customCount < 0 || customCount > MaxCustomSettings) return false;
        var customSettings = new Dictionary<long, int>(customCount);
        for (var i = 0; i < customCount; i++)
        {
            var key = br.ReadInt64();
            var value = br.ReadInt32();
            if (value != 0 && value != 1) return false;
            customSettings[key] = value;
        }
        reader.RequireEnd();

        trashSystem.globalEnemyDropBans.Clear();
        foreach (var itemId in globalBans)
        {
            trashSystem.globalEnemyDropBans.Add(itemId);
        }
        trashSystem.customEnemyDropSettings.Clear();
        foreach (var entry in customSettings)
        {
            trashSystem.customEnemyDropSettings[entry.Key] = entry.Value;
        }
        return true;
    }
}
