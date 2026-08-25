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
        private sealed class Mirror
        {
            public NPC Npc;
            public Vector3 TargetPos;
            public float TargetYaw;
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

        public static void HostTick()
        {
            if (!CoopNet.IsHost) return;
            if (Time.time - _lastSend < SendInterval) return;
            _lastSend = Time.time;

            var mgr = NPCManager.instance;
            if (mgr == null || mgr.npcs == null) return;

            var list = mgr.npcs;
            for (int i = 0; i < list.Count; i++)
            {
                var npc = list[i];
                if (npc == null) continue;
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
                CoopNet.SendNpcTransform(guid, t.position.x, t.position.y, t.position.z,
                                         t.eulerAngles.y, npc.GetIsDead());
            }
        }

        // ---- Client: apply host state (spawn on first sight, drive transform, mirror death) ----

        public static void ApplyRemote(string guid, float x, float y, float z, float yaw, bool dead)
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

            // Resolve (or lazily spawn) the local NPC for this spawner.
            if (m.Npc == null && !dead)
                m.Npc = ResolveOrSpawn(guid, m.TargetPos);

            if (m.Npc == null) return;

            // Mirror death once.
            if (dead && !m.Dead)
            {
                m.Dead = true;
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
            }
        }

        public static void Clear() => _mirrors.Clear();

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
                catch (System.Exception e) { MelonLogger.Warning("[enemy] client SpawnNPC threw: " + e.Message); return null; }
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
            npc.transform.position = pos;
        }
    }

    // Client-only: NPCs are host-authoritative, so a client must NOT run their AI (it would fight
    // the networked transforms and desync). Skip NPC.Update entirely on the client.
    [HarmonyPatch(typeof(NPC), nameof(NPC.Update))]
    internal static class NPC_Update_ClientSuppress
    {
        private static bool Prefix() => !CoopNet.IsClient;
    }
}
