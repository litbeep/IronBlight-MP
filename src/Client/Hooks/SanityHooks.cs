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

            // A projectile that hit a remote avatar already routed its damage explicitly (EnemySync's
            // NPCProjectile prefixes). The avatar is tagged "Player", so vanilla also calls
            // Player.instance.TakeDamage here — suppress that duplicate host hit without re-routing.
            if (Net.CoopNet.SuppressPlayerDamageRoute)
            {
                Net.CoopNet.SuppressPlayerDamageRoute = false;
                return false;
            }

            // Host: if an enemy is attacking the REMOTE client (not the host), forward the exact damage
            // to the targeted client and suppress the host's own hit.
            if (Net.CoopNet.IsHost)
            {
                var self = Player.instance;
                var mgr = NPCManager.instance;
                if (self != null && mgr != null)
                {
                    var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
                    if (spawners != null)
                    {
                        for (int i = 0; i < spawners.Count; i++)
                        {
                            var s = spawners[i];
                            if (s == null || s.npcInstance == null) continue;
                            var npc = s.npcInstance;
                            if (!npc.GetIsDead() && npc.IsAlert && npc.npcTarget != null &&
                                npc.npcTarget != self.transform)
                            {
                                Net.CoopNet.SendPlayerDamage(amount);
                                MelonLogger.Msg($"[combat] routed {amount} damage from {npc.name} to remote client");
                                return false; // suppress the host's duplicate hit
                            }
                        }
                    }
                }
            }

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
