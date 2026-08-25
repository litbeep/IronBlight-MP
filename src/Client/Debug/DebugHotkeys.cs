using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using MelonLoader;

// Developer hotkeys for testing co-op systems (spawn enemies, later: weapons/ammo). Uses the NEW
// Input System (the game switched to it, so legacy UnityEngine.Input throws). Call Tick() every
// frame. Gated behind IBMP_DEBUG=1 so it's inert for normal players.
//
// Keys:
//   F6 — spawn an enemy at the NPCSpawner nearest the local player

namespace IronBlightMP.Debugging
{
    internal static class DebugHotkeys
    {
        // On by default during development; set IBMP_DEBUG=0 to disable. (Make this opt-IN before
        // any real release so players can't spawn enemies with a keypress.)
        private static readonly bool Enabled =
            System.Environment.GetEnvironmentVariable("IBMP_DEBUG") != "0";

        public static void Tick()
        {
            if (!Enabled) return;
            var kb = Keyboard.current;
            if (kb == null) return;

            if (kb[Key.F6].wasPressedThisFrame) SpawnEnemyNearPlayer();
        }

        private static void SpawnEnemyNearPlayer()
        {
            var mgr = NPCManager.instance;
            var player = Player.instance;
            if (mgr == null || player == null) { MelonLogger.Warning("[dbg] no NPCManager/Player"); return; }

            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners == null || spawners.Count == 0) { MelonLogger.Warning("[dbg] no spawners in scene"); return; }

            Vector3 pp = player.transform.position;
            NPCSpawner best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < spawners.Count; i++)
            {
                var s = spawners[i];
                if (s == null) continue;
                float d = (s.transform.position - pp).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = s; }
            }
            if (best == null) { MelonLogger.Warning("[dbg] no usable spawner"); return; }

            try
            {
                var npc = best.SpawnNPC();
                MelonLogger.Msg($"[dbg] spawned enemy from spawner {best.GetGUID()} " +
                                $"at {best.transform.position} (dist {Mathf.Sqrt(bestDist):F1}m), npc={(npc != null ? npc.name : "<null>")}");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning("[dbg] SpawnNPC threw: " + e);
            }
        }
    }
}
