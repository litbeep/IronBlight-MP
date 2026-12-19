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
        // PREFIX (postfix trampolines AV on Iron Blight 1.01). Diagnostic only; field values are read
        // as the player object begins initializing.
        private static void Prefix(Player __instance)
        {
            MelonLogger.Msg($"[hook] Player.Start — initializing. hardcore={__instance.isHardcoreMode}, " +
                            $"realisticReload={__instance.isRealisticReloadMode}");
        }
    }

    // Player.TakeDamage(float) CANNOT be Harmony-patched on Iron Blight 1.01: the Il2CppInterop
    // detour access-violates while boxing its by-value float argument (bad class pointer on Unity
    // 6000.3), independent of what our patch declares. So instead of a Harmony patch we hook it with a
    // RAW NATIVE DETOUR — see Hooks/PlayerDamageDetour.cs (§5 #1 of docs/handoff-native-detours.md).
    // The detour is a thin shim; the co-op decision logic lives here (§6) in a plain method.
    internal static class Player_DamageHelpers
    {
        // Called from PlayerDamageDetour.Detour with the real incoming `amount`. Returns whether the
        // original TakeDamage should run (true) or be suppressed (false). Mirrors the old
        // Player_TakeDamage_Patch.Prefix, now with `amount` available for exact routing.
        public static bool HandleIncomingDamage(float amount)
        {
            // God Mode: suppress all incoming damage to the local player.
            if (Debugging.DebugMenu.GodMode) return false;

            // Host damage stays on the host. Damage meant for the remote client is routed explicitly at its source:
            // enemy melee by MeleeProxy, enemy projectiles by the NPCProjectile prefixes (EnemySync), friendly fire
            // by CombatSync. (The old "any alert enemy targeting the client => forward every host hit" scan misrouted
            // hits from other enemies that were biting the host.)
            return true;
        }

        // Debug god mode fallback: if the native detour failed to install, keep health topped up so the
        // dev toggle still works. (When the detour is active, HandleIncomingDamage suppresses the hit
        // outright and this is a harmless no-op.)
        public static void GodModeTick()
        {
            if (!Debugging.DebugMenu.GodMode) return;
            var p = Player.instance;
            if (p != null && p.health < 100f) p.health = 100f;
        }
    }

    // GunHandler.TryShoot is now hooked for real networking in Sync/CombatSync.cs.
}
