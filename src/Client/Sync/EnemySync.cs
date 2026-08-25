using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AI;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Host-authoritative enemy sync (docs/coop-sync-design.md §5). Only the HOST runs enemy AI; it
// broadcasts each NPC's transform + alive/dead keyed by the NPC's spawner GUID (NPC.spawner /
// NPCSpawner.GetGUID — a stable 1:1 id). CLIENTS suppress their own NPC AI (NPC.Update prefix),
// lazily spawn the matching NPC via its spawner on first sight, disable its NavMeshAgent, and
// drive its transform from the host. Death mirrors host→client.
//
// Slice 1: presence/movement/death mirroring host→client. Client-side damage reporting (so the
// client can hurt enemies) and animation-state sync come next.

namespace IronBlightMP.Sync
{
    internal static class EnemySync
    {
        private static readonly int HashMoveSpeed = Animator.StringToHash("MoveSpeed");
        private static readonly int HashIsAttacking = Animator.StringToHash("IsAttacking");
        private static readonly int HashIsAttackingDoor = Animator.StringToHash("IsAttackingDoor");

        private sealed class Mirror
        {
            public NPC Npc;
            public Vector3 TargetPos;
            public float TargetYaw;
            public float AnimSpeed;
            public bool IsAttacking;
            public bool IsAttackingDoor;
            public bool Dead;
        }

        private static readonly Dictionary<string, Mirror> _mirrors = new Dictionary<string, Mirror>();
        private static float _lastSend;
        private const float SendInterval = 1f / 15f; // ~15 Hz

        /// <summary>
        /// Safely resolves a stable GUID for an NPCSpawner. Falls back to deterministic
        /// name + position if ObjectStateSave is missing or GetGUID() throws in vanilla.
        /// </summary>
        public static string GetSpawnerGuid(NPCSpawner spawner)
        {
            if (spawner == null) return null;
            try
            {
                var oss = spawner.objectStateSave
                       ?? spawner.GetComponent<ObjectStateSave>()
                       ?? spawner.GetComponentInParent<ObjectStateSave>()
                       ?? spawner.GetComponentInChildren<ObjectStateSave>(true);
                if (oss != null)
                {
                    string g = oss.GetGuid();
                    if (!string.IsNullOrEmpty(g)) return g;
                }
                string guid = spawner.GetGUID();
                if (!string.IsNullOrEmpty(guid)) return guid;
            }
            catch
            {
                // Ignore NRE from vanilla GetGUID() when objectStateSave is unassigned
            }

            var t = spawner.transform;
            return $"{spawner.gameObject.name}_{t.position.x:F1}_{t.position.y:F1}_{t.position.z:F1}";
        }

        // ---- Host: broadcast every live NPC's transform ----

        private static readonly HashSet<int> _sentThisTick = new HashSet<int>();

        public static void HostTick()
        {
            if (!CoopNet.IsHost) return;
            if (Time.time - _lastSend < SendInterval) return;
            _lastSend = Time.time;

            var mgr = NPCManager.instance;
            if (mgr == null) return;

            _sentThisTick.Clear();

            // 1. Spawners list (catches both initial and dynamically spawned enemies)
            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners != null)
            {
                for (int i = 0; i < spawners.Count; i++)
                {
                    var s = spawners[i];
                    if (s == null || s.npcInstance == null) continue;
                    var npc = s.npcInstance;
                    _sentThisTick.Add(npc.GetInstanceID());

                    string guid = GetSpawnerGuid(s);
                    if (string.IsNullOrEmpty(guid)) continue;

                    var t = npc.transform;
                    float animSpeed = npc.animationMoveSpeed;
                    bool isAttacking = npc.isAttackingPlayer;
                    bool isAttackingDoor = npc.isAttackingDoor;
                    CoopNet.SendNpcTransform(guid, t.position.x, t.position.y, t.position.z,
                                             t.eulerAngles.y, npc.GetIsDead(), animSpeed,
                                             isAttacking, isAttackingDoor);
                }
            }

            // 2. npcs list (catches any non-spawner or standalone NPCs)
            var list = mgr.npcs;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var npc = list[i];
                    if (npc == null || _sentThisTick.Contains(npc.GetInstanceID())) continue;

                    string guid = null;
                    if (npc.spawner != null)
                    {
                        guid = GetSpawnerGuid(npc.spawner);
                    }
                    else
                    {
                        var oss = npc.GetComponent<ObjectStateSave>() ?? npc.GetComponentInParent<ObjectStateSave>();
                        if (oss != null) guid = oss.GetGuid();
                    }
                    if (string.IsNullOrEmpty(guid)) continue;

                    var t = npc.transform;
                    float animSpeed = npc.animationMoveSpeed;
                    bool isAttacking = npc.isAttackingPlayer;
                    bool isAttackingDoor = npc.isAttackingDoor;
                    CoopNet.SendNpcTransform(guid, t.position.x, t.position.y, t.position.z,
                                             t.eulerAngles.y, npc.GetIsDead(), animSpeed,
                                             isAttacking, isAttackingDoor);
                }
            }
        }

        // ---- Client: apply host state (spawn on first sight, drive transform, mirror death) ----

        public static void ApplyRemote(string guid, float x, float y, float z, float yaw, bool dead, float animSpeed = 0f, bool isAttacking = false, bool isAttackingDoor = false)
        {
            if (!CoopNet.IsClient) return;

            Mirror m;
            if (!_mirrors.TryGetValue(guid, out m))
            {
                m = new Mirror();
                _mirrors[guid] = m;
            }
            m.TargetPos = new Vector3(x, y, z);
            m.TargetYaw = yaw;
            m.AnimSpeed = animSpeed;
            m.IsAttacking = isAttacking;
            m.IsAttackingDoor = isAttackingDoor;

            // Resolve (or lazily spawn) the local NPC for this spawner.
            if (m.Npc == null && !dead)
                m.Npc = ResolveOrSpawn(guid, m.TargetPos);

            if (m.Npc == null) return;

            // Mirror death once.
            if (dead && !m.Dead)
            {
                m.Dead = true;
                // Snap to the host's death position first — UpdateMirrors stops driving a dead
                // mirror, so without this it would freeze wherever its interpolation had lagged to,
                // dropping the corpse in a different spot than on the host.
                m.Npc.transform.position = m.TargetPos;
                m.Npc.transform.rotation = Quaternion.Euler(0f, m.TargetYaw, 0f);
                try { if (!m.Npc.GetIsDead()) m.Npc.Die(); }
                catch (System.Exception e) { MelonLogger.Warning("[enemy] Die() threw: " + e.Message); }
            }
        }

        /// <summary>Smoothly move mirrored NPCs toward their host targets. Call every frame (client).</summary>
        public static void UpdateMirrors()
        {
            if (!CoopNet.IsClient) return;
            float dt = Time.deltaTime;
            foreach (var m in _mirrors.Values)
            {
                if (m.Npc == null || m.Dead) continue;
                var tr = m.Npc.transform;
                tr.position = Vector3.Lerp(tr.position, m.TargetPos, dt * 12f);
                tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.Euler(0f, m.TargetYaw, 0f), dt * 12f);
                m.Npc.animationMoveSpeed = m.AnimSpeed;

                var anim = m.Npc.animator != null ? m.Npc.animator : m.Npc.GetComponentInChildren<Animator>(true);
                if (anim != null)
                {
                    anim.applyRootMotion = false;
                    anim.SetFloat(HashMoveSpeed, m.AnimSpeed);
                    anim.SetBool(HashIsAttacking, m.IsAttacking);
                    anim.SetBool(HashIsAttackingDoor, m.IsAttackingDoor);
                }
            }
        }

        public static void Clear() => _mirrors.Clear();

        /// <summary>Host: apply damage the client reported, to the authoritative NPC for this spawner
        /// GUID. The resulting death (if any) mirrors back to clients via the NpcTransform dead flag.</summary>
        public static void ApplyRemoteDamage(string guid, float amount)
        {
            var spawner = FindSpawner(guid);
            var npc = spawner != null ? spawner.npcInstance : null;
            if (npc == null || npc.GetIsDead()) return;
            try { npc.TakeDamage(amount); }
            catch (System.Exception e) { MelonLogger.Warning("[enemy] host apply damage threw: " + e.Message); }
        }

        // Find the NPC for a spawner GUID; if its spawner hasn't spawned yet, spawn it now. Then
        // neutralize it as a puppet: disable the NavMeshAgent so our transform writes stick.
        private static NPC ResolveOrSpawn(string guid, Vector3 pos)
        {
            var mgr = NPCManager.instance;
            if (mgr == null) return null;

            var spawner = FindSpawner(guid);
            if (spawner == null) return null;

            NPC npc = spawner.npcInstance;
            if (npc == null)
            {
                try { npc = spawner.SpawnNPC(); }
                catch (System.Exception e) { MelonLogger.Warning("[enemy] client mirrored spawn threw: " + e.Message); return null; }
                if (npc == null) return null;
                MelonLogger.Msg($"[enemy] client mirrored spawn for spawner {guid}");
            }

            Puppetize(npc, pos);
            return npc;
        }

        private static NPCSpawner FindSpawner(string guid)
        {
            var mgr = NPCManager.instance;
            if (mgr == null) return null;
            var list = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s != null && GetSpawnerGuid(s) == guid) return s;
            }
            return null;
        }

        // Turn a client NPC into a network puppet: kill its self-motion so host transforms hold.
        private static void Puppetize(NPC npc, Vector3 pos)
        {
            var agent = npc.agent;
            if (agent != null && agent.enabled)
            {
                if (agent.isOnNavMesh) agent.isStopped = true;
                agent.enabled = false; // stop it steering the transform out from under us
            }
            if (npc.rb != null) npc.rb.isKinematic = true;
            var anim = npc.animator != null ? npc.animator : npc.GetComponentInChildren<Animator>(true);
            if (anim != null) anim.applyRootMotion = false;
            npc.transform.position = pos;
        }
    }

    // Enemies are host-authoritative, so a CLIENT's hit must not kill its local puppet directly —
    // it reports the damage to the host (keyed by the NPC's spawner GUID), the host applies it, and
    // any death mirrors back via NpcTransform. Host (and singleplayer) apply damage normally.
    [HarmonyPatch(typeof(NPC), nameof(NPC.TakeDamage))]
    internal static class NPC_TakeDamage_Patch
    {
        private static bool Prefix(NPC __instance, float damage)
        {
            if (!CoopNet.IsClient) return true; // host / singleplayer: apply normally
            if (__instance == null || __instance.spawner == null) return true; // unidentifiable → local
            string guid = EnemySync.GetSpawnerGuid(__instance.spawner);
            if (string.IsNullOrEmpty(guid)) return true;
            CoopNet.SendNpcDamage(guid, damage);
            return false; // suppress local application; the host owns enemy health
        }
    }

    // Host: retarget to the nearest player (local host player or remote client dolls).
    // Client: suppress local AI completely (the host is authoritative and moves the puppet).
    [HarmonyPatch(typeof(NPC), nameof(NPC.Update))]
    internal static class NPC_Update_Patch
    {
        private static readonly List<Transform> _playerTargets = new List<Transform>();

        private static bool Prefix(NPC __instance)
        {
            if (CoopNet.IsClient) return false;

            // Host AI: evaluate nearest player target each frame
            if (CoopNet.IsHost && __instance != null && !__instance.GetIsDead())
            {
                PlayerSync.PopulatePlayerTargets(_playerTargets);
                if (_playerTargets.Count > 0)
                {
                    Vector3 npcPos = __instance.transform.position;
                    Transform best = null;
                    float bestDistSq = float.MaxValue;
                    for (int i = 0; i < _playerTargets.Count; i++)
                    {
                        var t = _playerTargets[i];
                        if (t == null) continue;
                        float d = (t.position - npcPos).sqrMagnitude;
                        if (d < bestDistSq)
                        {
                            bestDistSq = d;
                            best = t;
                        }
                    }
                    if (best != null)
                    {
                        if (__instance.npcTarget != best)
                        {
                            __instance.npcTarget = best;
                            __instance.npcTargetHeadless = best;
                        }

                        float dist = Mathf.Sqrt(bestDistSq);
                        if (dist <= __instance.sightRange * 1.5f)
                        {
                            __instance.isPlayerInRange = true;
                        }

                        if (!__instance.IsAlert && dist <= __instance.sightRange)
                        {
                            try
                            {
                                if (__instance.CanSeeTarget(best.position, false, false))
                                {
                                    __instance.GetAlert(true, false, false);
                                    MelonLogger.Msg($"[enemy-ai] NPC {__instance.name} alerted by target {best.name} at {dist:F1}m");
                                }
                            }
                            catch { }
                        }
                    }
                }
            }

            return true;
        }

        private static void Postfix(NPC __instance)
        {
            if (!CoopNet.IsHost || __instance == null || __instance.GetIsDead()) return;

            // Re-assert target in Postfix so vanilla NPC.Update doesn't revert to local player
            PlayerSync.PopulatePlayerTargets(_playerTargets);
            if (_playerTargets.Count > 0)
            {
                Vector3 npcPos = __instance.transform.position;
                Transform best = null;
                float bestDistSq = float.MaxValue;
                for (int i = 0; i < _playerTargets.Count; i++)
                {
                    var t = _playerTargets[i];
                    if (t == null) continue;
                    float d = (t.position - npcPos).sqrMagnitude;
                    if (d < bestDistSq)
                    {
                        bestDistSq = d;
                        best = t;
                    }
                }
                if (best != null && __instance.npcTarget != best)
                {
                    __instance.npcTarget = best;
                    __instance.npcTargetHeadless = best;
                }
            }
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.UpdateHeadlessTarget))]
    internal static class NPC_UpdateHeadlessTarget_Patch
    {
        private static bool Prefix(NPC __instance)
        {
            // Suppress vanilla from resetting npcTargetHeadless to local player
            return !CoopNet.IsHost && !CoopNet.IsClient;
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.ClampDistanceWithPlayer))]
    internal static class NPC_ClampDistanceWithPlayer_Patch
    {
        private static bool Prefix(NPC __instance)
        {
            if (CoopNet.IsClient) return false;

            // On host, clamp using the active multi-player target
            if (CoopNet.IsHost && __instance != null && __instance.npcTarget != null)
            {
                __instance.clampPlayerDistance = Vector3.Distance(__instance.transform.position, __instance.npcTarget.position);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.CanSeeTarget), new System.Type[] { typeof(Vector3), typeof(bool), typeof(bool) })]
    internal static class NPC_CanSeeTarget_Patch
    {
        private static void Postfix(NPC __instance, Vector3 targetPosition, bool isInfiniteFOV, bool onlyCheckBack, ref bool __result)
        {
            if (!CoopNet.IsHost || __instance == null || __instance.eye == null) return;

            // If vanilla didn't see the target, check if line of sight is clear
            if (!__result && __instance.npcTarget != null)
            {
                Vector3 eyePos = __instance.eye.position;
                Vector3 dir = targetPosition - eyePos;
                float dist = dir.magnitude;
                if (dist <= __instance.sightRange)
                {
                    float angle = Vector3.Angle(__instance.eye.forward, dir);
                    if (isInfiniteFOV || angle < __instance.sightAngle * 0.5f)
                    {
                        RaycastHit hit;
                        if (!Physics.Raycast(eyePos, dir.normalized, out hit, dist - 0.2f, __instance.obstacleMask))
                        {
                            __result = true;
                        }
                    }
                }
            }
        }
    }
}
