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
    // detour for this method access-violates while boxing its by-value float argument — independent
    // of what our own patch declares (verified: omitting/ref-ing the param, and even an __instance-only
    // prefix, all still crash; only NOT patching it is stable). So we do NOT patch it. Its former
    // responsibilities are re-homed:
    //   * God mode — handled by GodModeTick() below (tops health back up each frame instead of
    //     suppressing the damage call).
    //   * Enemy → remote-client damage routing (the host suppressed its own hit and forwarded the
    //     damage to the targeted client) — DROPPED for now. Impact: when an enemy attacks a REMOTE
    //     client's avatar, the host also takes that hit and the exact amount isn't forwarded. Projectile
    //     hits are still detected in EnemySync's NPCProjectile prefixes (which forward damage to the
    //     client); only the host's duplicate vanilla hit can no longer be suppressed here.
    //   TODO(coop-combat): re-home routing onto a patchable method (or have the NPCProjectile prefix
    //   skip the vanilla collision on avatar hits so the host never takes the duplicate hit).
    internal static class Player_DamageHelpers
    {
        // Debug god mode: keep health topped up (TakeDamage can't be intercepted; this is the
        // patch-free equivalent for a dev toggle).
        public static void GodModeTick()
        {
            if (!Debugging.DebugMenu.GodMode) return;
            var p = Player.instance;
            if (p != null && p.health < 100f) p.health = 100f;
        }
    }

    // GunHandler.TryShoot is now hooked for real networking in Sync/CombatSync.cs.
}
