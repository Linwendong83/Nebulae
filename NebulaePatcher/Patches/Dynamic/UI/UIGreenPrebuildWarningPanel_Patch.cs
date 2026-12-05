using HarmonyLib;
using NebulaeWorld;

namespace NebulaePatcher.Patches.Dynamic.UI;

[HarmonyPatch(typeof(UIGreenPrebuildWarningPanel))]
internal class UIGreenPrebuildWarningPanel_Patch
{
    [HarmonyPrefix, HarmonyPatch("OnCurrentAstroWarningToggle")]
    public static bool OnCurrentAstroWarningToggle_Prefix(UIGreenPrebuildWarningPanel __instance, bool enable)
    {
        if (!Multiplayer.IsActive) return true;
        var astroId = __instance.astroId;
        var factories = GameMain.galaxy?.astrosFactory;
        if (factories != null && astroId > 0 && astroId < factories.Length && factories[astroId] != null)
            Multiplayer.Session.Warning.ChangeGreenPrebuildWarning(astroId, enable);
        __instance.RefreshSwitches();
        return false;
    }

    [HarmonyPrefix, HarmonyPatch("OnAllGalaxyWarningToggle")]
    public static bool OnAllGalaxyWarningToggle_Prefix(UIGreenPrebuildWarningPanel __instance, bool enable)
    {
        if (!Multiplayer.IsActive) return true;
        Multiplayer.Session.Warning.ChangeGreenPrebuildWarning(0, enable);
        __instance.RefreshSwitches();
        return false;
    }
}
