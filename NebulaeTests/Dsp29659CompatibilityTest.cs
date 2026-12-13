using HarmonyLib;
using NebulaeModel.Packets.Authority;
using NebulaeNetwork.PacketProcessors.Factory.Foundation;
using NebulaePatcher.Patches.Transpilers;
using NebulaeWorld;
using NebulaeWorld.Player;
using UnityEngine;
using Check = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace NebulaeTests;

[TestClass]
public class Dsp29659CompatibilityTest
{
    [TestMethod]
    public void FlattenTerrainReformTranspilerMatchesNewLocalLayout()
    {
        var flatten = AccessTools.Method(typeof(PlanetFactory), nameof(PlanetFactory.FlattenTerrainReform));
        var setVeinPos = AccessTools.Method(typeof(PlanetFactory_Transpiler), "SetVeinPos");
        Check.IsNotNull(flatten);
        Check.IsNotNull(setVeinPos);

        var rewritten = PlanetFactory_Transpiler.FlattenTerrainReform_Transpiler(
            PatchProcessor.GetOriginalInstructions(flatten)).ToArray();

        Check.AreEqual(1, rewritten.Count(i => i.Calls(setVeinPos)),
            "FlattenTerrainReform_Transpiler must still locate and rewrite the veinPool[].pos assignment in DSP 0.10.35.29659.");
    }

    [TestMethod]
    public void FoundationToolTranspilerMatchesNewFlattenTerrainReformSignature()
    {
        var flatten = AccessTools.Method(typeof(PlanetFactory), nameof(PlanetFactory.FlattenTerrainReform));
        var refresh = AccessTools.Method(typeof(PlanetFactory), nameof(PlanetFactory.RefreshPlantersAfterReform));
        var helper = AccessTools.Method(typeof(FoundationTool_Transpiler), nameof(FoundationTool_Transpiler.Flatten));

        Check.IsNotNull(flatten);
        Check.IsNotNull(refresh);
        Check.IsNotNull(helper);
        Check.HasCount(0, refresh.GetParameters(), "RefreshPlantersAfterReform takes no parameters in DSP 0.10.35.29659.");

        var expected = new[] { typeof(PlanetFactory) }
            .Concat(flatten.GetParameters().Select(p => p.ParameterType))
            .Concat(new[] { typeof(BuildTool_Reform), typeof(bool) })
            .ToArray();
        var actual = helper.GetParameters().Select(p => p.ParameterType).ToArray();
        CollectionAssert.AreEqual(expected, actual);
    }

    [TestMethod]
    public void BlueprintPasteKeptVegeHeightClampsToIceRadius()
    {
        // Populate PlanetRawData directly without CalcVerts() because CalcVerts invokes Vector3.Slerp (Unity ECall).
        var raw = new PlanetRawData(20);
        raw.InitModData(null);
        var unitPos = new Vector3(0f, 1f, 0f);
        raw.vertices[0] = unitPos;
        for (var i = 1; i < raw.vertices.Length; i++)
        {
            raw.vertices[i] = -unitPos;
        }
        raw.heightData[0] = 19800; // 198.00 m

        var planet = new PlanetData
        {
            radius = 200f,
            scale = 1f,
            waterHeight = 0f,
            iceFlag = 1,
            data = raw
        };

        var pos = unitPos * 200f;
        Check.AreEqual(200f, planet.iceRadius, 1e-4f);
        Check.AreEqual(200f, FoundationBlueprintPasteProcessor.ComputeKeptVegeHeight(planet, pos), 1e-4f,
            "On an ice planet, kept vegetation below the ice surface must clamp to planet.iceRadius.");

        planet.iceFlag = 0;
        Check.AreEqual(0f, planet.iceRadius, 1e-4f);
        Check.AreEqual(197.97f, FoundationBlueprintPasteProcessor.ComputeKeptVegeHeight(planet, pos), 1e-3f,
            "On a non-ice planet, kept vegetation height remains QueryModifiedHeight - 0.03f.");

        planet.iceFlag = 1;
        raw.heightData[0] = 20500; // 205.00 m (above ice surface)
        Check.AreEqual(204.97f, FoundationBlueprintPasteProcessor.ComputeKeptVegeHeight(planet, pos), 1e-3f,
            "Above the ice surface, kept vegetation height remains QueryModifiedHeight - 0.03f.");
    }

    [TestMethod]
    public void VegetationAccessTranspilerCoversPlayerActionInspectGameTick()
    {
        var inspectTick = AccessTools.Method(typeof(PlayerAction_Inspect), nameof(PlayerAction_Inspect.GameTick));
        var getter = AccessTools.PropertyGetter(typeof(Player), nameof(Player.vegetableCollection));
        var replacement = AccessTools.Method(typeof(VegetationAccess), nameof(VegetationAccess.Collection));
        Check.IsNotNull(inspectTick);

        var targets = VegetationAccess_Transpiler.TargetMethods().ToHashSet();
        Check.Contains(inspectTick, targets,
            "PlayerAction_Inspect.GameTick reads player.vegetableCollection in DSP 0.10.35.29659 and must be covered.");

        var original = PatchProcessor.GetOriginalInstructions(inspectTick).ToArray();
        var originalCalls = original.Count(i => i.Calls(getter));
        Check.IsGreaterThan(0, originalCalls);

        var rewritten = VegetationAccess_Transpiler.Transpiler(original).ToArray();
        Check.AreEqual(0, rewritten.Count(i => i.Calls(getter)));
        Check.AreEqual(originalCalls, rewritten.Count(i => i.Calls(replacement)));
    }

    [TestMethod]
    public void BlackHoleEnvironmentDamageFitsCombatIntentLimit()
    {
        var field = AccessTools.Field(typeof(EnvironmentConfig), "blackHoleDamagePerTick");
        Check.IsNotNull(field, "DSP 0.10.35.29659 defines EnvironmentConfig.blackHoleDamagePerTick.");
        Check.AreEqual(typeof(int), field.FieldType);

        var sent = new CombatIntent(CombatIntentKind.EnvironmentDamage, 30000, 11, 100, 1);
        Check.IsTrue(CombatIntent.TryDecode(sent.Encode(), out var decoded));
        Check.AreEqual(CombatIntentKind.EnvironmentDamage, decoded.Kind);
        Check.AreEqual(30000, decoded.Argument);
        Check.IsLessThanOrEqualTo(1000000, decoded.Argument);
    }

    [TestMethod]
    public void StationWindowSliderAndIconPatchesAreSafeInSingleplayer()
    {
        var previousSession = Multiplayer.Session;
        Multiplayer.Session = null;
        try
        {
            Check.IsFalse(Multiplayer.IsActive);

            var window = Uninitialized<UIStationWindow>();
            Check.IsTrue(UIStationWindow_Patch.OnMaxChargePowerSliderValueChange_Prefix(window, 10f));
            Check.IsTrue(UIStationWindow_Patch.OnMaxTripDroneSliderValueChange_Prefix(window, 180f));
            Check.IsTrue(UIStationWindow_Patch.OnMaxTripVesselSliderValueChange_Prefix(window, 41f));
            Check.IsTrue(UIStationWindow_Patch.OnMinDeliverDroneValueChange_Prefix(window, 5f));
            Check.IsTrue(UIStationWindow_Patch.OnMinDeliverVesselValueChange_Prefix(window, 5f));
            Check.IsTrue(UIStationWindow_Patch.OnMaxMiningSpeedChanged_Prefix(window, 10f));
            Check.IsTrue(UIStationWindow_Patch.OnWarperDistanceValueChange_Prefix(window, 12f));

            var state = 0;
            UIStationWindow_Patch.OnDroneIconClick_Prefix(window, ref state);
            UIStationWindow_Patch.OnShipIconClick_Prefix(window, ref state);
            UIStationWindow_Patch.OnWarperIconClick_Prefix(window, ref state);
            Check.AreEqual(0, state);

            var inspector = Uninitialized<UIControlPanelStationInspector>();
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMaxChargePowerSliderValueChange_Prefix(inspector, 10f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMaxTripDroneSliderValueChange_Prefix(inspector, 180f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMaxTripVesselSliderValueChange_Prefix(inspector, 41f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMinDeliverDroneValueChange_Prefix(inspector, 5f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMinDeliverVesselValueChange_Prefix(inspector, 5f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnMaxMiningSpeedChanged_Prefix(inspector, 10f));
            Check.IsTrue(UIControlPanelStationInspector_Patch.OnWarperDistanceValueChange_Prefix(inspector, 12f));

            UIControlPanelStationInspector_Patch.OnDroneIconClick_Prefix(inspector, ref state);
            UIControlPanelStationInspector_Patch.OnShipIconClick_Prefix(inspector, ref state);
            UIControlPanelStationInspector_Patch.OnWarperIconClick_Prefix(inspector, ref state);
            Check.AreEqual(0, state);
        }
        finally
        {
            Multiplayer.Session = previousSession;
        }
    }
}
