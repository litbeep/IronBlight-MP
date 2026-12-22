using HarmonyLib;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    [HarmonyPatch(typeof(Player), nameof(Player.LoadSaveLastPart))]
    internal static class InventoryRestoreHook
    {
        private static void Prefix(Player __instance)
        {
            try { Sync.KeyItemSync.OnInventoryRestored(__instance); }
            catch (System.Exception e) { MelonLogger.Warning("[keypool] inventory restore threw: " + e.Message); }
        }
    }
}
