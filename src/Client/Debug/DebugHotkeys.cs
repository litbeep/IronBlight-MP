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
//   F7 — kill the nearest live enemy (host test)

namespace IronBlightMP.Debugging
{
    internal static class DebugHotkeys
    {
        // On by default during development; set IBMP_DEBUG=0 to disable. (Make this opt-IN before
        // any real release so players can't spawn enemies with a keypress.)
        private static readonly bool Enabled =
            System.Environment.GetEnvironmentVariable("IBMP_DEBUG") != "0";

        private static readonly bool AutoSpawn =
            System.Environment.GetEnvironmentVariable("IBMP_AUTO_SPAWN") == "1";

        private static float _playerSeenAt = -1f;
        private static bool _autoSpawnDone;
        private static bool _autoKillDone;

        public static void Tick()
        {
            if (!Enabled) return;

            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb[Key.F6].wasPressedThisFrame) SpawnEnemyNearPlayer();
                if (kb[Key.F7].wasPressedThisFrame) KillEnemyNearPlayer();
            }

            // Auto-spawn test for automated verification
            if (AutoSpawn && Net.CoopNet.IsHost && Player.instance != null)
            {
                if (_playerSeenAt < 0f) _playerSeenAt = Time.time;
                float elapsed = Time.time - _playerSeenAt;

                if (!_autoSpawnDone && elapsed > 6f)
                {
                    _autoSpawnDone = true;
                    MelonLogger.Msg("[dbg] auto-spawn timer reached — spawning enemy…");
                    SpawnEnemyNearPlayer();
                }
                else if (_autoSpawnDone && !_autoKillDone && elapsed > 14f)
                {
                    _autoKillDone = true;
                    MelonLogger.Msg("[dbg] auto-kill timer reached — killing enemy…");
                    KillEnemyNearPlayer();
                }
            }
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
                // Only spawners that can actually spawn: have a prefab and aren't already spawned
                // (SpawnNPC NREs otherwise).
                if (s.npcPrefab == null || s.isSpawned || s.isStartDead) continue;
                float d = (s.transform.position - pp).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = s; }
            }
            if (best == null) { MelonLogger.Warning("[dbg] no un-spawned spawner with a prefab nearby"); return; }

            try
            {
                var npc = best.SpawnNPC();
                string guid = Sync.EnemySync.GetSpawnerGuid(best);
                MelonLogger.Msg($"[dbg] spawned enemy from spawner {guid} " +
                                $"at {best.transform.position} (dist {Mathf.Sqrt(bestDist):F1}m), npc={(npc != null ? npc.name : "<null>")}");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning("[dbg] SpawnNPC threw: " + e);
            }
        }

        private static void KillEnemyNearPlayer()
        {
            var mgr = NPCManager.instance;
            var player = Player.instance;
            if (mgr == null || player == null || mgr.npcs == null) { MelonLogger.Warning("[dbg] no NPCManager/Player/npcs"); return; }

            Vector3 pp = player.transform.position;
            NPC best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < mgr.npcs.Count; i++)
            {
                var n = mgr.npcs[i];
                if (n == null || n.GetIsDead()) continue;
                float d = (n.transform.position - pp).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = n; }
            }
            if (best == null) { MelonLogger.Warning("[dbg] no live NPC nearby to kill"); return; }

            try
            {
                best.Die();
                MelonLogger.Msg($"[dbg] killed enemy {best.name} at dist {Mathf.Sqrt(bestDist):F1}m");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning("[dbg] NPC.Die() threw: " + e);
            }
        }
    }
}
