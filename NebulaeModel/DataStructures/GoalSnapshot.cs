using System;
using System.Collections.Generic;
using System.IO;
using NebulaeModel.Networking.Serialization;

namespace NebulaeModel.DataStructures;

internal sealed class GoalSnapshot
{
    public bool SandboxMode { get; private set; }
    public bool SandboxToolsEnabled { get; private set; }
    public EGoalLevel Level { get; private set; }
    public GoalSnapshotEntry[] Goals { get; private set; }
    public int[] Queue { get; private set; }
    public EGoalLevel DefaultLevel { get; private set; }
    public int[] IgnoredGoals { get; private set; }

    public static GoalSnapshot Read(byte[] bytes, int maxGoals, int maxQueue)
    {
        if (bytes == null) throw new ParseException("Missing goal snapshot");
        if (maxGoals < 0 || maxQueue < 0) throw new ParseException("Invalid goal snapshot limits");
        using var lz4 = new NebulaeModel.Networking.BinaryUtils.Reader(bytes);
        // Fixed prefix + 30/34 bytes per goal + 4 bytes per queue id; identical to GoalManager.Export.
        var maximumDecompressed = 64L + (long)maxGoals * 34L + (long)maxQueue * 4L;
        if (maximumDecompressed > int.MaxValue) throw new ParseException("Goal snapshot limits are too large");
        using var decompressed = new MemoryStream();
        try
        {
            var source = lz4.BinaryReader.BaseStream;
            var buffer = new byte[4096];
            var total = 0L;
            while (true)
            {
                var read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (total > maximumDecompressed) throw new ParseException("Goal snapshot exceeds maximum size");
                decompressed.Write(buffer, 0, read);
            }
        }
        catch (ParseException) { throw; }
        catch (Exception ex) when (ex is EndOfStreamException || ex is InvalidDataException || ex is IOException ||
                                   ex.GetType().Namespace?.StartsWith("K4os", System.StringComparison.Ordinal) == true)
        {
            throw new ParseException("Invalid compressed goal snapshot");
        }
        var reader = new NetDataReader(decompressed.ToArray());
        var snapshot = new GoalSnapshot
        {
            SandboxMode = reader.GetBool(),
            SandboxToolsEnabled = reader.GetBool(),
            Level = ReadLevel(reader)
        };
        var count = ReadCount(reader, maxGoals, 30);
        snapshot.Goals = new GoalSnapshotEntry[count];
        var ids = new HashSet<int>();
        for (var i = 0; i < count; i++)
        {
            var id = reader.GetInt();
            var stage = (EGoalStage)reader.GetInt();
            if (id <= 0 || !ids.Add(id) || stage < EGoalStage.Disabled || stage > EGoalStage.Completed)
                throw new ParseException("Invalid goal identity or stage");
            snapshot.Goals[i] = new GoalSnapshotEntry(id, stage, reader.GetLong(), reader.GetLong(),
                reader.GetBool(), reader.GetBool(), reader.GetInt());
        }
        snapshot.Queue = ReadIds(reader, maxQueue);
        snapshot.DefaultLevel = ReadLevel(reader);
        snapshot.IgnoredGoals = ReadIds(reader, maxGoals);
        if (!reader.EndOfData) throw new ParseException("Trailing goal snapshot data");
        return snapshot;
    }

    private static EGoalLevel ReadLevel(NetDataReader reader)
    {
        var level = (EGoalLevel)reader.GetInt();
        if (level < EGoalLevel.Off || level > EGoalLevel.Full) throw new ParseException("Invalid goal level");
        return level;
    }

    private static int ReadCount(NetDataReader reader, int maximum, int entryBytes)
    {
        var count = reader.GetInt();
        if (count < 0 || count > maximum || count > reader.AvailableBytes / entryBytes)
            throw new ParseException("Invalid goal snapshot count");
        return count;
    }

    private static int[] ReadIds(NetDataReader reader, int maximum)
    {
        var count = ReadCount(reader, maximum, sizeof(int));
        var values = new int[count];
        var ids = new HashSet<int>();
        for (var i = 0; i < count; i++)
        {
            var id = reader.GetInt();
            if (id <= 0 || !ids.Add(id)) throw new ParseException("Invalid goal reference");
            values[i] = id;
        }
        return values;
    }
}

internal readonly struct GoalSnapshotEntry(int id, EGoalStage stage, long current, long target,
    bool ignored, bool patched, int ignoreLevel)
{
    public int Id { get; } = id;
    public EGoalStage Stage { get; } = stage;
    public long Current { get; } = current;
    public long Target { get; } = target;
    public bool Ignored { get; } = ignored;
    public bool Patched { get; } = patched;
    public int IgnoreLevel { get; } = ignoreLevel;
}
