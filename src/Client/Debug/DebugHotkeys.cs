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
        private static bool _autoDumpDone;
        private static bool _autoKillDone;

        private static bool _noclip;
        public static bool IsNoclip => _noclip;

        public static void Tick()
        {
            if (!Enabled) return;

            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb[Key.F6].wasPressedThisFrame) OnF6Pressed();
                if (kb[Key.F7].wasPressedThisFrame) OnF7Pressed();
                if (kb[Key.F8].wasPressedThisFrame) GiveBlowtorch();
                if (kb[Key.F9].wasPressedThisFrame) DumpNearestNpcAnimator();
                if (kb[Key.F10].wasPressedThisFrame) Sync.DownedState.Revive();
                if (kb[Key.F11].wasPressedThisFrame) Sync.DownedState.EnterDowned(); // force self downed (test)
                if (kb[Key.V].wasPressedThisFrame) ToggleNoclip();
            }

            if (_noclip)
            {
                UpdateNoclip(kb);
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
                    SpawnEnemyNear(Player.instance.transform.position);
                }
                else if (_autoSpawnDone && !_autoDumpDone && elapsed > 10f)
                {
                    _autoDumpDone = true;
                    MelonLogger.Msg("[dbg] auto-dump timer reached — dumping NPC animator…");
                    DumpNearestNpcAnimator();
                }
                else if (_autoDumpDone && !_autoKillDone && elapsed > 16f)
                {
                    _autoKillDone = true;
                    MelonLogger.Msg("[dbg] auto-kill timer reached — killing enemy…");
                    KillEnemyNear(Player.instance.transform.position);
                }
            }
        }

        public static void ToggleNoclip()
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null) return;

            _noclip = !_noclip;
            var cc = pm.playerController;
            if (cc != null) cc.enabled = !_noclip;
            pm.canMove = !_noclip;

            MelonLogger.Msg($"[dbg] Noclip {(_noclip ? "ENABLED (WASD to fly, Space=Up, Ctrl/C=Down, Shift=Fast)" : "DISABLED")}");
        }

        private static void UpdateNoclip(Keyboard kb)
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            if (p == null || pm == null || kb == null) return;

            var cam = pm.playerCamera != null ? pm.playerCamera.transform : Camera.main != null ? Camera.main.transform : null;
            if (cam == null) return;

            Vector3 dir = Vector3.zero;
            if (kb[Key.W].isPressed) dir += cam.forward;
            if (kb[Key.S].isPressed) dir -= cam.forward;
            if (kb[Key.D].isPressed) dir += cam.right;
            if (kb[Key.A].isPressed) dir -= cam.right;
            if (kb[Key.Space].isPressed) dir += Vector3.up;
            if (kb[Key.LeftCtrl].isPressed || kb[Key.C].isPressed) dir -= Vector3.up;

            float speed = kb[Key.LeftShift].isPressed ? 25f : 10f;
            if (dir.sqrMagnitude > 0.001f)
            {
                p.transform.position += dir.normalized * (speed * Time.deltaTime);
            }
        }

        public static void GiveBlowtorch()
        {
            var pkh = PuzzleKeyHandler.instance;
            if (pkh == null)
            {
                MelonLogger.Warning("[dbg] no PuzzleKeyHandler found");
                return;
            }

            var key = PuzzleKey.KeyType.Blowtorch;
            if (pkh.ownedKeyTypes == null) pkh.ownedKeyTypes = new Il2CppSystem.Collections.Generic.List<PuzzleKey.KeyType>();
            if (!pkh.ownedKeyTypes.Contains(key))
            {
                pkh.ownedKeyTypes.Add(key);
            }
            try
            {
                pkh.SetKeyStates();
                pkh.SelectPuzzleKey(key);
                pkh.TogglePuzzleItemSelectorOn();
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning("[dbg] GiveBlowtorch UI threw: " + e.Message);
            }
            MelonLogger.Msg("[dbg] Blowtorch granted in PuzzleKeyHandler (F8)!");
        }

        private static void OnF6Pressed()
        {
            var player = Player.instance;
            if (player == null) return;
            Vector3 pos = player.transform.position;

            if (Net.CoopNet.IsHost)
            {
                SpawnEnemyNear(pos);
            }
            else if (Net.CoopNet.IsClient)
            {
                MelonLogger.Msg("[dbg] client requesting enemy spawn from host…");
                Net.CoopNet.RequestSpawnEnemy(pos.x, pos.y, pos.z);
            }
        }

        private static void OnF7Pressed()
        {
            var player = Player.instance;
            if (player == null) return;
            Vector3 pos = player.transform.position;

            if (Net.CoopNet.IsHost)
            {
                KillEnemyNear(pos);
            }
            else if (Net.CoopNet.IsClient)
            {
                MelonLogger.Msg("[dbg] client requesting enemy kill from host…");
                Net.CoopNet.RequestKillEnemy(pos.x, pos.y, pos.z);
            }
        }

        // F9: dump the nearest NPC's animator parameters (names, types, current values). Press while
        // the enemy is WALKING to see which param the game drives for locomotion — that's what the
        // client must set on mirrored NPCs (their NPC.Update is suppressed, so nothing sets it).
        public static void DumpNearestNpcAnimator()

        {
            var player = Player.instance;
            var mgr = NPCManager.instance;
            if (player == null || mgr == null || mgr.npcs == null) { MelonLogger.Warning("[dbg] no player/NPCManager"); return; }

            Vector3 pp = player.transform.position;
            NPC best = null; float bestDist = float.MaxValue;
            for (int i = 0; i < mgr.npcs.Count; i++)
            {
                var n = mgr.npcs[i];
                if (n == null || n.GetIsDead()) continue;
                float d = (n.transform.position - pp).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = n; }
            }
            // Also search spawners in case the NPC isn't in the npcs roster.
            var sp = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (sp != null)
                for (int i = 0; i < sp.Count; i++)
                {
                    var s = sp[i];
                    if (s == null || s.npcInstance == null || s.npcInstance.GetIsDead()) continue;
                    float d = (s.npcInstance.transform.position - pp).sqrMagnitude;
                    if (d < bestDist) { bestDist = d; best = s.npcInstance; }
                }
            if (best == null)
            {
                MelonLogger.Warning("[dbg] no live NPC nearby — dumping player & movement only:");
                Sync.PlayerModelProbe.DumpLocalPlayerAndMovement();
                return;
            }

            Sync.PlayerModelProbe.DumpLocalPlayerAndMovement();
            Sync.PlayerModelProbe.DumpSoldierNpc(best.gameObject, "F9 Hotkey Dump");

            var anim = best.animator != null ? best.animator : best.GetComponentInChildren<Animator>(true);
            if (anim == null) { MelonLogger.Warning($"[dbg] NPC '{best.name}' has no animator (field or child)"); return; }
            MelonLogger.Msg($"[animdump] NPC '{best.name}' animationMoveSpeed={best.animationMoveSpeed} " +
                            $"speed={best.speed} walkSpeed={best.walkSpeed} sprintSpeed={best.sprintSpeed} " +
                            $"IsAlert={best.IsAlert} applyRootMotion={anim.applyRootMotion}");
            int count = anim.parameterCount;
            MelonLogger.Msg($"[animdump] {count} animator parameters:");
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var p = anim.GetParameter(i);
                    string def;
                    switch (p.type)
                    {
                        case AnimatorControllerParameterType.Float: def = "default=" + p.defaultFloat.ToString("F3"); break;
                        case AnimatorControllerParameterType.Int:   def = "default=" + p.defaultInt; break;
                        case AnimatorControllerParameterType.Bool:  def = "default=" + p.defaultBool; break;
                        default: def = "(trigger)"; break;
                    }
                    MelonLogger.Msg($"[animdump]   [{i}] {p.name} : {p.type} {def}");
                }
                catch (System.Exception e) { MelonLogger.Warning($"[animdump]   [{i}] read threw: {e.Message}"); }
            }
        }

        public static void SpawnEnemyNear(Vector3 pp)
        {
            var mgr = NPCManager.instance;
            if (mgr == null) { MelonLogger.Warning("[dbg] no NPCManager"); return; }

            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners == null || spawners.Count == 0) { MelonLogger.Warning("[dbg] no spawners in scene"); return; }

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

        public static void KillEnemyNear(Vector3 pp)
        {
            var mgr = NPCManager.instance;
            if (mgr == null) { MelonLogger.Warning("[dbg] no NPCManager"); return; }

            NPC best = null;
            float bestDist = float.MaxValue;

            // 1. Check spawners
            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners != null)
            {
                for (int i = 0; i < spawners.Count; i++)
                {
                    var s = spawners[i];
                    if (s == null || s.npcInstance == null) continue;
                    var n = s.npcInstance;
                    if (n.GetIsDead()) continue;
                    float d = (n.transform.position - pp).sqrMagnitude;
                    if (d < bestDist) { bestDist = d; best = n; }
                }
            }

            // 2. Check npcs list
            if (mgr.npcs != null)
            {
                for (int i = 0; i < mgr.npcs.Count; i++)
                {
                    var n = mgr.npcs[i];
                    if (n == null || n.GetIsDead()) continue;
                    float d = (n.transform.position - pp).sqrMagnitude;
                    if (d < bestDist) { bestDist = d; best = n; }
                }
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
