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
            try { Sync.LiveBag.OnInventoryRestored(__instance); }
            catch (System.Exception e) { MelonLogger.Warning("[livebag] inventory restore threw: " + e.Message); }
            try { Sync.LootZoneSync.OnWorldRestored(); }
            catch (System.Exception e) { MelonLogger.Warning("[lootzone] world restore threw: " + e.Message); }
            Sync.DropSync.OnWorldRestored();
            Sync.SaveSync.OnWorldRestored(__instance);
        }
    }
}
