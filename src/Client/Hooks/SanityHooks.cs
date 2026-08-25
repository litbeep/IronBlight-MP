using HarmonyLib;
using MelonLoader;
using Il2Cpp;

// Milestone 4: prove Harmony patching works against the game's real IL2CPP methods.
// These three targets are also on the co-op critical path (see docs/coop-sync-design.md),
// so this doubles as the first real groundwork. MelonLoader auto-applies [HarmonyPatch]
// classes in the mod assembly; ModEntry logs how many actually got patched.

namespace IronBlightMP.Hooks
{
    /// <summary>Fires automatically when the player object initializes on loading a save.</summary>
    [HarmonyPatch(typeof(Player), "Start")]
    internal static class Player_Start_Patch
    {
        private static void Postfix(Player __instance)
        {
            MelonLogger.Msg($"[hook] Player.Start — spawned. health={__instance.health}, " +
                            $"hardcore={__instance.isHardcoreMode}, realisticReload={__instance.isRealisticReloadMode}");
        }
    }

    /// <summary>Fires when the local player takes damage. Reads the method argument + resulting state.</summary>
    [HarmonyPatch(typeof(Player), "TakeDamage")]
    internal static class Player_TakeDamage_Patch
    {
        private static void Postfix(Player __instance, float amount)
        {
            MelonLogger.Msg($"[hook] Player.TakeDamage({amount}) — health now {__instance.health}");
        }
    }

    /// <summary>Fires when the player fires a weapon. The combat seam we'll replicate for co-op.</summary>
    [HarmonyPatch(typeof(GunHandler), "TryShoot")]
    internal static class GunHandler_TryShoot_Patch
    {
        private static void Postfix(GunHandler __instance)
        {
            MelonLogger.Msg($"[hook] GunHandler.TryShoot — shotCount={__instance.shotCount}, aiming={__instance.isAiming}");
        }
    }
}
