using System.Reflection.Emit;
using HarmonyLib;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking;
using NebulaeModel.Packets.Authority;
using NebulaeModel.Packets.Factory.Foundation;
using NebulaeModel.Packets.Session;
using NebulaeModel.Packets.Trash;
using NebulaePatcher.Patches.Transpilers;
using NebulaeWorld.Combat;
using Check = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace NebulaeTests;

[TestClass]
public class Dsp29642CompatibilityTest
{
    [TestMethod]
    public void SkillSystemDamageObjectRewritesBothEnvironmentAndCombatPlayerMechaLoads()
    {
        var damageObject = AccessTools.Method(typeof(SkillSystem), nameof(SkillSystem.DamageObject));
        var resolveMecha = AccessTools.Method(typeof(CombatTargetContext), nameof(CombatTargetContext.ResolveDamageMecha));
        var isPlayerTarget = AccessTools.Method(typeof(CombatTargetContext), nameof(CombatTargetContext.IsPlayerTarget));
        var generator = new DynamicMethod("probe", typeof(void), Type.EmptyTypes).GetILGenerator();

        var rewritten = SkillSystem_Transpiler.DamageObject_Transpiler(
            PatchProcessor.GetOriginalInstructions(damageObject), damageObject, generator).ToArray();

        Check.AreEqual(1, rewritten.Count(i => i.Calls(isPlayerTarget)), "Expected one player-id predicate rewrite.");
        Check.AreEqual(4, rewritten.Count(i => i.Calls(resolveMecha)),
            "Expected all 4 player mecha loads (null check, shield resist, env damage, combat damage) to be routed.");

        foreach (var name in new[] { nameof(SkillSystem.DamageGroundObjectByLocalCaster), nameof(SkillSystem.DamageGroundObjectByRemoteCaster) })
        {
            var method = AccessTools.Method(typeof(SkillSystem), name);
            var ground = SkillSystem_Transpiler.DamageGroundObject_Transpiler(
                PatchProcessor.GetOriginalInstructions(method), method, generator).ToArray();
            Check.AreEqual(1, ground.Count(i => i.Calls(resolveMecha)), name);
        }
    }

    [TestMethod]
    public void SessionPacketsRoundTripNewGameDescEnvironmentModes()
    {
        var desc = new GameDesc
        {
            galaxyAlgo = 20200403,
            galaxySeed = 42,
            starCount = 64,
            resourceMultiplier = 1f,
            isPeaceMode = true,
            isSandboxMode = false,
            isDamageEnvMode = false,
            isEnvDamageMode = true,
            savedThemeIds = []
        };

        var handshake = RoundTrip(new HandshakeResponse(desc, [], true, new PlayerData(2, 101, "p2"), 2), PacketUtils.RegisterNestedTypes);
        Check.IsFalse(handshake.IsDamageEnvMode);
        Check.IsTrue(handshake.IsEnvDamageMode);

        var lobby = RoundTrip(new LobbyResponse(desc, [], 1), PacketUtils.RegisterNestedTypes);
        Check.IsFalse(lobby.IsDamageEnvMode);
        Check.IsTrue(lobby.IsEnvDamageMode);

        var update = RoundTrip(new LobbyUpdateValues(desc), PacketUtils.RegisterNestedTypes);
        Check.IsFalse(update.IsDamageEnvMode);
        Check.IsTrue(update.IsEnvDamageMode);
    }

    [TestMethod]
    public void LootFilterCodecRoundTripsGlobalAndPerPlanetSettingsAndRejectsInvalidValues()
    {
        var source = Uninitialized<TrashSystem>();
        source.globalEnemyDropBans = new HashSet<int> { 1201, 5201 };
        source.customEnemyDropSettings = new Dictionary<long, int>
        {
            [((long)101 << 32) | 1201u] = 1,
            [((long)102 << 32) | 1202u] = 0
        };

        var packet = RoundTrip(TrashSystemLootFilterPacket.Capture(source));
        var target = Uninitialized<TrashSystem>();
        target.globalEnemyDropBans = new HashSet<int> { 9999 };
        target.customEnemyDropSettings = new Dictionary<long, int> { [1L] = 1 };

        Check.IsTrue(TrashSystemLootFilterPacket.TryApply(target, packet.EnemyDropBansData));
        CollectionAssert.AreEquivalent(source.globalEnemyDropBans.ToArray(), target.globalEnemyDropBans.ToArray());
        CollectionAssert.AreEquivalent(source.customEnemyDropSettings.ToArray(), target.customEnemyDropSettings.ToArray());

        // Malformed custom value (not 0 or 1) must be rejected without mutating existing target state.
        using var bad = new BinaryUtils.Writer();
        bad.BinaryWriter.Write(0);
        bad.BinaryWriter.Write(1);
        bad.BinaryWriter.Write(((long)101 << 32) | 1201u);
        bad.BinaryWriter.Write(7);
        Check.IsFalse(TrashSystemLootFilterPacket.TryApply(target, bad.CloseAndGetBytes()));
        CollectionAssert.AreEquivalent(source.globalEnemyDropBans.ToArray(), target.globalEnemyDropBans.ToArray());
    }

    [TestMethod]
    public void ReformPacketsRoundTripKeepVegesFlag()
    {
        var reform = RoundTrip(new PlanetReformPacket(101, true, 1, 2, true, keepVeges: true));
        Check.IsTrue(reform.KeepVeges);

        var blueprint = RoundTrip(new FoundationBlueprintPastePacket(101, new Dictionary<int, int> { [3] = 3 }, [10, 11], 1, 0, keepVeges: true));
        Check.IsTrue(blueprint.KeepVeges);

        var brush = RoundTrip(new FoundationBuildUpdatePacket { PlanetId = 101, ReformIndices = [], KeepVeges = true }, PacketUtils.RegisterNestedTypes);
        Check.IsTrue(brush.KeepVeges);
    }

    [TestMethod]
    public void EnvironmentDamageCombatIntentRoundTrips()
    {
        var sent = new CombatIntent(CombatIntentKind.EnvironmentDamage, 250, 3, 101, 1);
        Check.IsTrue(CombatIntent.TryDecode(sent.Encode(), out var decoded));
        Check.AreEqual(CombatIntentKind.EnvironmentDamage, decoded.Kind);
        Check.AreEqual(250, decoded.Argument);
        Check.AreEqual(3, (int)decoded.X);
        Check.AreEqual(101, (int)decoded.Y);
        Check.AreEqual(1, (int)decoded.Z);
    }

    private static TechProtoSet? _stubTechs;

    private static bool StubTechsPrefix(ref TechProtoSet? __result)
    {
        __result = _stubTechs;
        return false;
    }

    [TestMethod]
    public void GameHistoryExportUsesVersion21Header()
    {
        var game = Uninitialized<GameData>();
        game.gameDesc = new GameDesc();
        game.patch = 100;
        var history = new GameHistoryData();
        history.Init(game);
        history.techQueue = Array.Empty<int>();
        history.doodadSaveDatas[1000001] = new DoodadSaveData { protoId = 3, decorationReadyTick = 12345 };

        _stubTechs = Uninitialized<TechProtoSet>();
        _stubTechs.dataArray = Array.Empty<TechProto>();
        _stubTechs.OnAfterDeserialize();

        var harmony = new Harmony("NebulaeTests.Dsp29642CompatibilityTest.GameHistoryExportUsesVersion21Header");
        harmony.Patch(
            AccessTools.PropertyGetter(typeof(LDB), nameof(LDB.techs)),
            prefix: new HarmonyMethod(typeof(Dsp29642CompatibilityTest), nameof(StubTechsPrefix)));
        try
        {
            using var writer = new BinaryUtils.Writer();
            history.Export(writer.BinaryWriter);
            using var reader = new BinaryUtils.Reader(writer.CloseAndGetBytes(), 21);
            var restored = new GameHistoryData();
            restored.Init(game);
            restored.techQueue = Array.Empty<int>();
            restored.Import(reader.BinaryReader);
            reader.RequireEnd();
            Check.IsTrue(restored.doodadSaveDatas.TryGetValue(1000001, out var saved));
            Check.AreEqual(3, saved.protoId);
            Check.AreEqual(12345L, saved.decorationReadyTick);
        }
        finally
        {
            harmony.UnpatchSelf();
            _stubTechs = null;
        }
    }
}
