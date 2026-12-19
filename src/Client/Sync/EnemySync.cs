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
            PlayerSync.AuditEnemyMasks();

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
            if (SceneSync.Apart) return; // host's enemies belong to the host's scene, not ours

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

        internal static bool TryGetMirror(string guid, out Vector3 targetPos, out float targetYaw, out bool dead)
        {
            if (!string.IsNullOrEmpty(guid) && _mirrors.TryGetValue(guid, out Mirror m) && m != null)
            {
                targetPos = m.TargetPos;
                targetYaw = m.TargetYaw;
                dead = m.Dead;
                return true;
            }
            targetPos = Vector3.zero;
            targetYaw = 0f;
            dead = false;
            return false;
        }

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

        internal static NPCSpawner FindSpawner(string guid)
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
    // NOTE: NPC.TakeDamage(float) CANNOT be Harmony-patched on Iron Blight 1.01 — the Il2CppInterop
    // trampoline access-violates boxing its by-value float arg. It's hooked with a RAW NATIVE DETOUR
    // instead (Hooks/CombatDamageDetours.cs); this class now just holds the plain co-op logic the
    // detour shim calls (§6 of docs/handoff-native-detours.md).
    internal static class NPC_TakeDamage_Patch
    {
        // Called from the native detour shim. Returns whether the original TakeDamage should run.
        public static bool HandleTakeDamage(NPC __instance, float damage)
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
    // Client: suppress local AI ONLY when co-located with the host (the host drives the shared
    // enemies as puppets). A client alone in a different scene runs its own local enemy AI.
    [HarmonyPatch(typeof(NPC), nameof(NPC.Update))]
    internal static class NPC_Update_Patch
    {
        private static readonly List<Transform> _playerTargets = new List<Transform>();

        private static bool Prefix(NPC __instance)
        {
            if (Debugging.AiTest.AiPaused) return false;
            if (CoopNet.IsClient) return SceneSync.Apart; // suppress (puppet) when together/unknown; run own AI only when apart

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

        private static readonly Dictionary<int, float> _fireCooldowns = new Dictionary<int, float>();

        // Default ranged args per soldier variant (used until we capture real values at runtime).
        private static NPC_ZombieRanged_Patch.RangedArgs DefaultArgs(NPC.Variant v)
        {
            switch (v)
            {
                case NPC.Variant.soldierPistol:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 10f, ProjectileSpeed = 60f, Delay = 0.3f, ProjectilesPerShot = 1, TimeBetween = 0f };
                case NPC.Variant.soldierShotgun:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 8f, ProjectileSpeed = 50f, Delay = 0.4f, ProjectilesPerShot = 5, TimeBetween = 0f };
                case NPC.Variant.soldierSniper:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 30f, ProjectileSpeed = 100f, Delay = 0.8f, ProjectilesPerShot = 1, TimeBetween = 0f };
                case NPC.Variant.soldierRifle:
                default:
                    return new NPC_ZombieRanged_Patch.RangedArgs { Damage = 12f, ProjectileSpeed = 70f, Delay = 0.3f, ProjectilesPerShot = 3, TimeBetween = 0.1f };
            }
        }

        // Per-frame host pass, driven from ModEntry.OnUpdate (NOT a Harmony postfix). On Iron Blight
        // 1.01 the MelonLoader/Il2CppInterop POSTFIX trampoline access-violates for some methods, so
        // we do this post-vanilla work from OnUpdate instead. OnUpdate runs after the frame's NPC
        // Updates, so re-asserting the target here still overrides vanilla's revert-to-local-player.
        public static void HostRetargetTick()
        {
            if (!CoopNet.IsHost || Debugging.AiTest.AiPaused) return;
            var mgr = NPCManager.instance;
            if (mgr == null) return;

            var spawners = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
            if (spawners != null)
                for (int i = 0; i < spawners.Count; i++)
                {
                    var s = spawners[i];
                    if (s != null && s.npcInstance != null) RetargetAndFire(s.npcInstance);
                }

            var list = mgr.npcs;
            if (list != null)
                for (int i = 0; i < list.Count; i++)
                    if (list[i] != null) RetargetAndFire(list[i]);
        }

        private static void RetargetAndFire(NPC __instance)
        {
            if (!CoopNet.IsHost || __instance == null || __instance.GetIsDead()) return;

            // Re-assert target so vanilla NPC.Update doesn't revert to local player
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

                // Force-fire: when a soldier targets a remote avatar and all vanilla gates are
                // green but vanilla won't fire (because its fire path reads Player.instance),
                // we trigger ZombieRanged ourselves. The projectile pool patch redirects aim
                // and the NPCProjectile patches route damage to the client.
                if (best != null && __instance.isSoldier && AvatarUtil.IsRemoteAvatar(best)
                    && __instance.IsAlert && __instance.canAttack
                    && __instance.isInAttackRange && !__instance.isAttackingPlayer
                    && __instance.projectile != null && __instance.projectileSpawn != null)
                {
                    int id = __instance.GetInstanceID();
                    float now = Time.time;
                    float lastFire;
                    _fireCooldowns.TryGetValue(id, out lastFire);
                    float cooldown = 2.5f;

                    if (now - lastFire >= cooldown)
                    {
                        try
                        {
                            if (__instance.CanSeeTarget(best.position, false, false))
                            {
                                NPC_ZombieRanged_Patch.RangedArgs args;
                                if (!NPC_ZombieRanged_Patch.CapturedArgs.TryGetValue(__instance.npcVariant, out args))
                                    args = DefaultArgs(__instance.npcVariant);

                                _fireCooldowns[id] = now;
                                __instance.ZombieRanged(args.Damage, args.ProjectileSpeed, args.Delay,
                                                        args.ProjectilesPerShot, args.TimeBetween);
                                MelonLogger.Msg($"[combat] force-fired {__instance.name} at remote avatar ({args.Damage} dmg, {args.ProjectilesPerShot} shots)");
                            }
                        }
                        catch (System.Exception e)
                        {
                            MelonLogger.Warning($"[combat] force-fire failed: {e.Message}");
                        }
                    }
                }
            }
        }
    }

    // NATIVE DETOUR (float param — unpatchable via Harmony on 1.01); see Hooks/EnemyAiDetours.cs.
    internal static class NPC_UpdateHeadlessTarget_Patch
    {
        // Returns whether the original should run. Suppress vanilla from resetting npcTargetHeadless to
        // the local player whenever we're in co-op (host or client).
        public static bool HandleUpdateHeadlessTarget()
            => !CoopNet.IsHost && !CoopNet.IsClient;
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

    // NATIVE DETOUR (Vector3 by-value param + bool return — unpatchable via Harmony on 1.01); see
    // Hooks/EnemyAiDetours.cs.
    internal static class NPC_CanSeeTarget_Patch
    {
        // Returns whether the original should run; when it returns false, `result` is the value to
        // report. Our augmented line-of-sight check only UPGRADES a vanilla "false" to "true" for co-op
        // targets — net result = (ours OR vanilla).
        public static bool HandleCanSeeTarget(NPC __instance, Vector3 targetPosition, bool isInfiniteFOV, out bool result)
        {
            result = false;
            if (!CoopNet.IsHost || __instance == null || __instance.eye == null || __instance.npcTarget == null)
                return true; // let vanilla run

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
                        result = true;
                        return false; // we can see it — skip vanilla
                    }
                }
            }
            return true; // fall through to vanilla's own check
        }
    }

    // ---- Enemy-vs-client combat: make host soldiers fire at remote player avatars ----

    // Capture ZombieRanged args per variant so we know what values to use when force-firing.
    // NATIVE DETOUR (float params — unpatchable via Harmony on 1.01); see Hooks/EnemyAiDetours.cs.
    internal static class NPC_ZombieRanged_Patch
    {
        internal struct RangedArgs
        {
            public float Damage;
            public float ProjectileSpeed;
            public float Delay;
            public int ProjectilesPerShot;
            public float TimeBetween;
        }

        internal static readonly Dictionary<NPC.Variant, RangedArgs> CapturedArgs =
            new Dictionary<NPC.Variant, RangedArgs>();

        // Track which NPC is currently firing at a remote avatar so the projectile pool
        // patch can redirect the projectile aim.
        internal static NPC FiringAtAvatar;

        public static void HandleZombieRanged(NPC __instance, float damage, float projectileSpeed, float delay,
                                   int projectilesPerShot, float timeBetweenProjectiles)
        {
            if (__instance == null) return;
            var args = new RangedArgs
            {
                Damage = damage,
                ProjectileSpeed = projectileSpeed,
                Delay = delay,
                ProjectilesPerShot = projectilesPerShot,
                TimeBetween = timeBetweenProjectiles
            };
            CapturedArgs[__instance.npcVariant] = args;

            // If the NPC is targeting a remote avatar, flag it so the projectile pool patch
            // can redirect aim. The coroutine will spawn the projectile later, so we store
            // the NPC reference and clear it in EndRangedAttack.
            if (CoopNet.IsHost && __instance.npcTarget != null && AvatarUtil.IsRemoteAvatar(__instance.npcTarget))
            {
                FiringAtAvatar = __instance;
            }
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.EndRangedAttack))]
    internal static class NPC_EndRangedAttack_Patch
    {
        // PREFIX (postfix trampolines AV on 1.01). Clearing the flag before the original runs is
        // fine — the projectile was already spawned during the ranged-attack coroutine.
        private static void Prefix(NPC __instance)
        {
            if (NPC_ZombieRanged_Patch.FiringAtAvatar == __instance)
                NPC_ZombieRanged_Patch.FiringAtAvatar = null;
        }
    }

    // Redirect projectile aim toward the avatar when an NPC is firing at a remote player.
    //
    // DISABLED on Iron Blight 1.01: this read the pooled projectile via a Postfix `__result`, and
    // postfix trampolines access-violate on 1.01 (MelonLoader/Il2CppInterop). A Prefix can't see the
    // returned projectile, so this needs a redesign (e.g. hook the projectile's own launch/enable, or
    // grab the just-spawned projectile from a per-frame tick) before it can be re-enabled.
    // Impact while disabled: co-op-combat polish only — an enemy firing at a REMOTE client's avatar
    // will aim its projectile at the host's position instead of the avatar. No effect in
    // single-player, and not a crash. TODO(coop-combat): reimplement without a postfix __result.
    /*
    [HarmonyPatch(typeof(NPCProjectilePool), nameof(NPCProjectilePool.Get))]
    internal static class NPCProjectilePool_Get_Patch
    {
        private static void Postfix(NPCProjectile __result)
        {
            var npc = NPC_ZombieRanged_Patch.FiringAtAvatar;
            if (npc == null || __result == null) return;
            if (npc.npcTarget == null || !AvatarUtil.IsRemoteAvatar(npc.npcTarget)) return;

            var rb = __result.rb;
            if (rb == null) return;

            Vector3 origin = __result.transform.position;
            Vector3 target = npc.npcTarget.position;
            target.x += Random.Range(-npc.rangedDissipationHor, npc.rangedDissipationHor);
            target.y += Random.Range(-npc.rangedDissipationVert, npc.rangedDissipationVert);
            target.z += Random.Range(-npc.rangedDissipationHor, npc.rangedDissipationHor);

            Vector3 dir = (target - origin).normalized;
            float speed = rb.linearVelocity.magnitude;
            if (speed < 1f) speed = 50f; // fallback
            rb.linearVelocity = dir * speed;
            __result.transform.forward = dir;
        }
    }
    */

    // Detect projectile hits on the remote avatar doll and route damage to the client.
    // The avatar is tagged "Player" on the player layer, so vanilla OnTriggerEnter *also* calls
    // Player.instance.TakeDamage (hitting the host) — which SanityHooks would re-route, doubling
    // the damage. We route once here (precise: the projectile KNOWS it hit the avatar) and raise
    // CoopNet.SuppressPlayerDamageRoute so SanityHooks suppresses the vanilla host hit without
    // re-routing. The Postfix clears the flag as a guard (in case vanilla didn't damage Player).
    [HarmonyPatch(typeof(NPCProjectile), nameof(NPCProjectile.OnTriggerEnter))]
    internal static class NPCProjectile_OnTriggerEnter_Patch
    {
        private static void Prefix(NPCProjectile __instance, Collider other)
        {
            if (!CoopNet.IsHost || __instance == null || other == null) return;
            if (!AvatarUtil.IsRemoteAvatarPart(other.transform)) return;
            // A single projectile passes through the avatar's Body AND Head trigger colliders;
            // only deal damage on the first contact for that projectile.
            if (!ProjectileHitDedupe.TryConsume(__instance)) return;

            CoopNet.SendPlayerDamage(__instance.damage);
            CoopNet.SuppressPlayerDamageRoute = true;
            MelonLogger.Msg($"[combat] projectile hit remote avatar — routed {__instance.damage} damage to client");
        }
        // (Flag-clearing Postfix removed — postfix trampolines AV on 1.01. SanityHooks clears the flag
        // when it consumes it; ModEntry.OnUpdate clears it at end-of-frame as the stale-flag guard.)
    }

    [HarmonyPatch(typeof(NPCProjectile), nameof(NPCProjectile.OnCollisionEnter))]
    internal static class NPCProjectile_OnCollisionEnter_Patch
    {
        private static void Prefix(NPCProjectile __instance, Collision other)
        {
            if (!CoopNet.IsHost || __instance == null || other == null) return;
            var contact = other.collider;
            if (contact == null || !AvatarUtil.IsRemoteAvatarPart(contact.transform)) return;
            if (!ProjectileHitDedupe.TryConsume(__instance)) return;

            CoopNet.SendPlayerDamage(__instance.damage);
            CoopNet.SuppressPlayerDamageRoute = true;
            MelonLogger.Msg($"[combat] projectile collision hit remote avatar — routed {__instance.damage} damage to client");
        }
        // (Flag-clearing Postfix removed — see the OnTriggerEnter note above.)
    }

    // Projectiles are pooled + reused and pass through both the Body and Head avatar colliders,
    // so a single shot would otherwise route damage twice. Consume once per projectile instance;
    // the short time window lets a later reuse of the same pooled instance hit again.
    internal static class ProjectileHitDedupe
    {
        private static readonly Dictionary<int, float> _lastHit = new Dictionary<int, float>();
        private const float Window = 0.25f;

        internal static bool TryConsume(NPCProjectile p)
        {
            int id = p.GetInstanceID();
            float now = Time.time;
            float last;
            if (_lastHit.TryGetValue(id, out last) && now - last < Window)
                return false;
            _lastHit[id] = now;
            return true;
        }
    }

    internal static class AvatarUtil
    {
        internal static bool IsRemoteAvatar(Transform t)
        {
            if (t == null) return false;
            var root = t;
            if (root.parent != null && root.parent.name != null && root.parent.name.StartsWith("IBMP_RemotePlayer_"))
                root = root.parent;
            return root.name != null && root.name.StartsWith("IBMP_RemotePlayer_");
        }

        internal static bool IsRemoteAvatarPart(Transform t)
        {
            if (t == null) return false;
            if (t.name != null && t.name.StartsWith("IBMP_RemotePlayer_")) return true;
            if (t.parent != null && t.parent.name != null && t.parent.name.StartsWith("IBMP_RemotePlayer_")) return true;
            return false;
        }
    }
}
