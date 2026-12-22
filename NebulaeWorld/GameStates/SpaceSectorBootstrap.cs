using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;

namespace NebulaeWorld.GameStates;

/// <summary>Native sector initialization without enemy instances; authority baselines supply combat facts.</summary>
internal static class SpaceSectorBootstrap
{
    private const int MaxAstroCapacity = 1 << 20;
    private const int MaxEnemyCapacity = 1 << 18;
    private const int MaxCraftCapacity = 1 << 18;

    private static readonly AccessTools.FieldRef<SpaceSector, int> CraftRecycleCursor = AccessTools.FieldRefAccess<SpaceSector, int>("craftRecycleCursor");
    private static readonly AccessTools.FieldRef<SpaceSector, int[]> CraftRecycle = AccessTools.FieldRefAccess<SpaceSector, int[]>("craftRecycle");
    private static readonly AccessTools.FieldRef<SpaceSector, int> EnemyRecycleCursor = AccessTools.FieldRefAccess<SpaceSector, int>("enemyRecycleCursor");
    private static readonly AccessTools.FieldRef<SpaceSector, int[]> EnemyRecycle = AccessTools.FieldRefAccess<SpaceSector, int[]>("enemyRecycle");
    private static readonly Action<SpaceSector, int> SetAstroCapacity = AccessTools.MethodDelegate<Action<SpaceSector, int>>(AccessTools.Method(typeof(SpaceSector), "SetAstroCapacity"));

    public static bool IsImporting { get; private set; }

    public static void Import(SpaceSector sector, BinaryReader reader)
    {
        var previous = IsImporting;
        try
        {
            IsImporting = true;
            ClearGeneratedEnemies(sector);
            var version = reader.ReadInt32();
            if (version != 1) throw new InvalidDataException($"Unsupported SpaceSector bootstrap version {version}.");

            sector.maxHiveCount = checked(sector.galaxy.starCount * 8 + 2);
            sector.dynamicAstroIdBase = 1000000 + sector.maxHiveCount;
            sector.maxHiveAstroId = sector.dynamicAstroIdBase - 1;

            var astroCapacity = reader.ReadInt32();
            if (astroCapacity < sector.maxHiveCount + 1 || astroCapacity > MaxAstroCapacity)
                throw new InvalidDataException($"Invalid astro capacity: {astroCapacity}.");
            var astroCursor = reader.ReadInt32();
            if (astroCursor < 1 || astroCursor > astroCapacity)
                throw new InvalidDataException($"Invalid astro cursor: {astroCursor} (capacity {astroCapacity}).");
            var hiveCount = reader.ReadInt32();
            if (hiveCount != sector.maxHiveCount) throw new InvalidDataException($"SpaceSector maxHiveCount mismatch: {hiveCount} != {sector.maxHiveCount}.");

            SetAstroCapacity(sector, astroCapacity);
            sector.astroCursor = astroCursor;
            for (var i = 1; i < sector.astros.Length; i++) sector.astros[i].SetEmpty();
            // Recreate the deterministic native hive astro slots that SetForNewGame normally creates.
            // Their ids are astro ids (1000000 + index), not sector.astros[] indices.
            for (var i = 1; i <= sector.maxHiveCount && i < sector.astros.Length; i++)
            {
                ref var hiveAstro = ref sector.astros[i];
                hiveAstro.id = 1000000 + i;
                hiveAstro.type = EAstroType.EnemyHive;
                hiveAstro.uRot.w = 0f;
                hiveAstro.uRotNext.w = 0f;
            }

            var dynamicCount = reader.ReadInt32();
            var dynamicStart = sector.maxHiveCount;
            var maxDynamicCount = Math.Max(0, Math.Min(sector.astros.Length, sector.astroCursor) - dynamicStart);
            if (dynamicCount < 0 || dynamicCount > maxDynamicCount) throw new InvalidDataException($"Invalid dynamic astro count: {dynamicCount}.");
            var seenDynamic = new HashSet<int>();
            for (var n = 0; n < dynamicCount; n++)
            {
                var id = reader.ReadInt32();
                var index = id - 1000000;
                if (id < sector.dynamicAstroIdBase || index < sector.maxHiveCount || index >= sector.astroCursor ||
                    index >= sector.astros.Length || !seenDynamic.Add(index))
                    throw new InvalidDataException($"Invalid dynamic astro id: {id}.");
                var astroType = (EAstroType)reader.ReadInt32();
                if (astroType != EAstroType.Creation && astroType != EAstroType.Asteroid)
                    throw new InvalidDataException($"Invalid dynamic astro type: {(int)astroType}.");
                ref var astro = ref sector.astros[index];
                astro.id = id;
                astro.type = astroType;
                astro.parentId = reader.ReadInt32();
                astro.uPos.x = reader.ReadDouble(); astro.uPos.y = reader.ReadDouble(); astro.uPos.z = reader.ReadDouble();
                astro.uPosNext.x = reader.ReadDouble(); astro.uPosNext.y = reader.ReadDouble(); astro.uPosNext.z = reader.ReadDouble();
                astro.uRot.x = reader.ReadSingle(); astro.uRot.y = reader.ReadSingle(); astro.uRot.z = reader.ReadSingle(); astro.uRot.w = reader.ReadSingle();
                astro.uRotNext.x = reader.ReadSingle(); astro.uRotNext.y = reader.ReadSingle(); astro.uRotNext.z = reader.ReadSingle(); astro.uRotNext.w = reader.ReadSingle();
                astro.uRadius = reader.ReadSingle();
            }

            // Read native enemy/craft/ruins/skill/hive/combat sections matching SpaceSector.Import.
            var enemyCapacity = reader.ReadInt32();
            if (enemyCapacity < 1 || enemyCapacity > MaxEnemyCapacity)
                throw new InvalidDataException($"Invalid enemy capacity: {enemyCapacity}.");
            var enemyCursor = reader.ReadInt32();
            var enemyRecycleCount = reader.ReadInt32();
            if (enemyCursor < 1 || enemyCursor > enemyCapacity)
                throw new InvalidDataException($"Invalid enemy cursor: {enemyCursor} (capacity {enemyCapacity}).");
            if (enemyRecycleCount < 0 || enemyRecycleCount > enemyCursor - 1)
                throw new InvalidDataException($"Invalid enemy recycle count: {enemyRecycleCount}.");
            sector.SetEnemyCapacity(enemyCapacity);
            sector.enemyCursor = enemyCursor;
            EnemyRecycleCursor(sector) = enemyRecycleCount;
            for (var j = 1; j < sector.enemyCursor; j++) sector.enemyPool[j].Import(reader);
            var enemyRecycle = EnemyRecycle(sector);
            for (var k = 0; k < enemyRecycleCount; k++)
            {
                var id = reader.ReadInt32();
                if (id <= 0 || id >= enemyCursor) throw new InvalidDataException($"Invalid enemy recycle id: {id}.");
                enemyRecycle[k] = id;
            }
            for (var l = 1; l < sector.enemyCursor; l++)
            {
                ref var anim = ref sector.enemyAnimPool[l];
                anim.time = reader.ReadSingle(); anim.prepare_length = reader.ReadSingle();
                anim.working_length = reader.ReadSingle(); anim.state = reader.ReadUInt32(); anim.power = reader.ReadSingle();
            }

            var craftCapacity = reader.ReadInt32();
            if (craftCapacity < 1 || craftCapacity > MaxCraftCapacity)
                throw new InvalidDataException($"Invalid craft capacity: {craftCapacity}.");
            var craftCursor = reader.ReadInt32();
            var craftRecycleCount = reader.ReadInt32();
            if (craftCursor < 1 || craftCursor > craftCapacity)
                throw new InvalidDataException($"Invalid craft cursor: {craftCursor} (capacity {craftCapacity}).");
            if (craftRecycleCount < 0 || craftRecycleCount > craftCursor - 1)
                throw new InvalidDataException($"Invalid craft recycle count: {craftRecycleCount}.");
            sector.SetCraftCapacity(craftCapacity);
            sector.craftCursor = craftCursor;
            CraftRecycleCursor(sector) = craftRecycleCount;
            for (var m = 1; m < sector.craftCursor; m++) sector.craftPool[m].Import(reader);
            var craftRecycle = CraftRecycle(sector);
            for (var n = 0; n < craftRecycleCount; n++)
            {
                var id = reader.ReadInt32();
                if (id <= 0 || id >= craftCursor) throw new InvalidDataException($"Invalid craft recycle id: {id}.");
                craftRecycle[n] = id;
            }
            for (var c = 1; c < sector.craftCursor; c++)
            {
                ref var anim = ref sector.craftAnimPool[c];
                anim.time = reader.ReadSingle(); anim.prepare_length = reader.ReadSingle();
                anim.working_length = reader.ReadSingle(); anim.state = reader.ReadUInt32(); anim.power = reader.ReadSingle();
            }

            sector.spaceRuins.Import(reader);
            sector.skillSystem.Import(reader);

            var starCount = reader.ReadInt32();
            if (starCount < 0 || starCount > 65535 || starCount != sector.galaxy.starCount || starCount != sector.galaxy.stars.Length)
                throw new InvalidDataException($"Invalid hive star count: {starCount}.");
            sector.dfHives = new EnemyDFHiveSystem[starCount];
            for (var s = 0; s < starCount; s++)
            {
                sector.dfHives[s] = null;
                EnemyDFHiveSystem prevHive = null;
                while (true)
                {
                    var marker = reader.ReadInt32();
                    if (marker == 0) break;
                    if (marker != 19884) throw new InvalidDataException($"Invalid hive marker: {marker}.");
                    var hive = new EnemyDFHiveSystem();
                    hive.Init(sector.gameData, sector.galaxy.stars[s].id);
                    hive.Import(reader);
                    if (prevHive == null) sector.dfHives[s] = hive;
                    else prevHive.nextSibling = hive;
                    hive.prevSibling = prevHive;
                    prevHive = hive;
                }
            }
            sector.combatSpaceSystem = new CombatSpaceSystem(sector);
            sector.combatSpaceSystem.Import(reader);
        }
        finally { IsImporting = previous; }
    }

    public static void Export(SpaceSector sector, BinaryWriter writer)
    {
        writer.Write(1); // SpaceSector bootstrap version.
        var maxHiveCount = sector.maxHiveCount > 0 ? sector.maxHiveCount : sector.galaxy.starCount * 8 + 2;
        var dynamicBase = 1000000 + maxHiveCount;
        writer.Write(sector.astros.Length);
        writer.Write(sector.astroCursor);
        writer.Write(maxHiveCount);
        // Dynamic astros are indexed by astroId - 1000000, while astroCursor is an array index.
        // The final reserved hive slot has id == dynamicAstroIdBase; only Creation/Asteroid data
        // at that index is a real dynamic astro, the EnemyHive placeholder is never exported.
        var dynamicStart = Math.Min(sector.astros.Length, maxHiveCount);
        var dynamicLimit = Math.Min(sector.astroCursor, sector.astros.Length);
        var dynamicCount = 0;
        for (var index = dynamicStart; index < dynamicLimit; index++)
            if (IsExportableDynamic(sector.astros[index], index, dynamicBase)) dynamicCount++;
        writer.Write(dynamicCount);
        for (var index = dynamicStart; index < dynamicLimit; index++)
        {
            ref var astro = ref sector.astros[index];
            if (!IsExportableDynamic(astro, index, dynamicBase)) continue;
            writer.Write(astro.id);
            writer.Write((int)astro.type); writer.Write(astro.parentId);
            writer.Write(astro.uPos.x); writer.Write(astro.uPos.y); writer.Write(astro.uPos.z);
            writer.Write(astro.uPosNext.x); writer.Write(astro.uPosNext.y); writer.Write(astro.uPosNext.z);
            writer.Write(astro.uRot.x); writer.Write(astro.uRot.y); writer.Write(astro.uRot.z); writer.Write(astro.uRot.w);
            writer.Write(astro.uRotNext.x); writer.Write(astro.uRotNext.y); writer.Write(astro.uRotNext.z); writer.Write(astro.uRotNext.w);
            writer.Write(astro.uRadius);
        }

        writer.Write(32); writer.Write(1); writer.Write(0); // Empty enemy pool, recycle list and animation pool.

        // Compact the retained craft HP records instead of exporting holes for every omitted enemy stat.
        var stats = new DataPool<CombatStat>(); stats.Reset();
        var craftRecycleCount = CraftRecycleCursor(sector);
        writer.Write(sector.craftPool.Length); writer.Write(sector.craftCursor); writer.Write(craftRecycleCount);
        for (var id = 1; id < sector.craftCursor; id++)
        {
            var craft = sector.craftPool[id];
            var statId = craft.combatStatId; craft.combatStatId = 0;
            var source = sector.skillSystem.combatStats;
            if (craft.id == id && statId > 0 && statId < source.cursor &&
                source.buffer[statId].id == statId && source.buffer[statId].objectType == (int)EObjectType.Craft &&
                source.buffer[statId].objectId == id && source.buffer[statId].astroId == craft.astroId)
            {
                ref var copy = ref stats.Add();
                var localId = copy.id;
                copy = source.buffer[statId]; copy.id = localId;
                if (copy.lastCaster.type == ETargetType.Enemy) copy.lastCaster = default;
                craft.combatStatId = localId;
            }
            craft.Export(writer);
        }
        var craftRecycle = CraftRecycle(sector);
        for (var id = 0; id < craftRecycleCount; id++) writer.Write(craftRecycle[id]);
        for (var id = 1; id < sector.craftCursor; id++)
        {
            var anim = sector.craftAnimPool[id];
            writer.Write(anim.time); writer.Write(anim.prepare_length); writer.Write(anim.working_length);
            writer.Write(anim.state); writer.Write(anim.power);
        }
        sector.spaceRuins.Export(writer);

        writer.Write(3); // The join SkillSystem payload consumed by SkillSystem_Patch.Import_Prefix.
        stats.Export(writer);
        var removed = new List<SkillTarget>();
        foreach (var target in sector.skillSystem.removedSkillTargets)
            if (target.type != ETargetType.Enemy) removed.Add(target);
        writer.Write(removed.Count);
        foreach (var target in removed)
        { writer.Write(target.id); writer.Write(target.astroId); writer.Write((int)target.type); }

        writer.Write(sector.galaxy.starCount);
        for (var star = 0; star < sector.galaxy.starCount; star++) writer.Write(0); // No native hive components.
        writer.Write(0); // CombatSpaceSystem native version.
        WritePool(sector.combatSpaceSystem.units, writer, unit => { unit.hatred = default; return unit; });
        WritePool(sector.combatSpaceSystem.fleets, writer, fleet =>
        {
            fleet.hatred = default;
            if (fleet.target.type == ETargetType.Enemy) fleet.target = default;
            return fleet;
        });
    }

    private static bool IsExportableDynamic(AstroData astro, int index, int dynamicBase) =>
        astro.id == index + 1000000 && astro.id >= dynamicBase &&
        (astro.type == EAstroType.Creation || astro.type == EAstroType.Asteroid);

    private static void WritePool<T>(DataPool<T> pool, BinaryWriter writer, Func<T, T> project) where T : struct, IPoolElement
    {
        writer.Write(pool.capacity); writer.Write(pool.cursor); writer.Write(pool.recycleCursor);
        for (var id = 1; id < pool.cursor; id++) project(pool.buffer[id]).Export(writer);
        for (var id = 0; id < pool.recycleCursor; id++) writer.Write(pool.recycleIds[id]);
    }

    public static void ClearGeneratedEnemies(SpaceSector sector)
    {
        // Import replaces the native arrays but does not release pre-generated components or clear the hive index.
        for (var id = sector.enemyCursor - 1; id > 0; id--)
            if (sector.enemyPool[id].id == id) sector.RemoveEnemyWithComponents(id);
        if (sector.dfHives != null)
            for (var star = 0; star < sector.dfHives.Length; star++)
            {
                var hive = sector.dfHives[star];
                while (hive != null) { var next = hive.nextSibling; hive.Free(); hive = next; }
                sector.dfHives[star] = null;
            }
        Array.Clear(sector.dfHivesByAstro, 0, sector.dfHivesByAstro.Length);
        Array.Clear(sector.enemyPool, 0, sector.enemyPool.Length);
        Array.Clear(sector.enemyAnimPool, 0, sector.enemyAnimPool.Length);
        sector.enemyCursor = 1; EnemyRecycleCursor(sector) = 0;
        sector.skillSystem.removedSkillTargets.Clear();
    }
}
