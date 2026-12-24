using HarmonyLib;
using Il2Cpp;

namespace IronBlightMP.Hooks
{
    /// <summary>The game overwrites the explored map from its file in Load: MapSync must not share cells before that.</summary>
    [HarmonyPatch(typeof(FogOfWarManager), nameof(FogOfWarManager.Load))]
    internal static class MapFogHook
    {
        private static void Prefix(FogOfWarManager __instance)
        {
            try { Sync.MapSync.OnFogLoad(__instance); }
            catch (System.Exception e) { Sync.MapSync.Warn("load hook", e); }
        }
    }
}
