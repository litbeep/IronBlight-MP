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

    /// <summary>Fires when the player takes damage. On host, routes damage to the targeted player.</summary>
    [HarmonyPatch(typeof(Player), nameof(Player.TakeDamage))]
    internal static class Player_TakeDamage_Patch
    {
        private static bool Prefix(Player __instance, float amount)
        {
            // God Mode check: suppress incoming damage to local player
            if (Debugging.DebugMenu.GodMode)
            {
                return false;
            }

            // A projectile that hit a remote avatar already routed its damage explicitly
            // (EnemySync NPCProjectile patch). The avatar is tagged "Player", so vanilla also
            // calls Player.instance.TakeDamage here — suppress that host hit without re-routing.
            if (Net.CoopNet.SuppressPlayerDamageRoute)
            {
                Net.CoopNet.SuppressPlayerDamageRoute = false;
                return false;
            }


            if (Net.CoopNet.IsHost && __instance != null)
            {
                var mgr = NPCManager.instance;
                if (mgr != null)
                {
                    var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
                    if (spawners != null)
                    {
                        for (int i = 0; i < spawners.Count; i++)
                        {
                            var s = spawners[i];
                            if (s == null || s.npcInstance == null) continue;
                            var npc = s.npcInstance;
                            if (!npc.GetIsDead() && npc.IsAlert && npc.npcTarget != null)
                            {
                                if (npc.npcTarget != __instance.transform)
                                {
                                    // Attacker is targeting the remote client player!
                                    Net.CoopNet.SendPlayerDamage(amount);
                                    MelonLogger.Msg($"[combat] routed {amount} damage from {npc.name} to remote client");
                                    return false; // suppress damage on host player
                                }
                            }
                        }
                    }
                }
            }

            return true;
        }

        private static void Postfix(Player __instance, float amount)
        {
            MelonLogger.Msg($"[hook] Player.TakeDamage({amount}) — health now {__instance.health}");
        }
    }

    // GunHandler.TryShoot is now hooked for real networking in Sync/CombatSync.cs.
}
