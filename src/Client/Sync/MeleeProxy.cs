using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    // Host-side melee on a remote stand-in. The game's bite/punch (Player.ZombieBite/ZombiePunch) hurt and pin
    // Player.instance (the host), so for an enemy whose npcTarget is a stand-in the detours (Hooks/MeleeDetours)
    // skip the original and record ONE pending attack here. Each frame we run its impact timeline and, when
    // every validity check passes, send the damage (and sickness) to the client through the PlayerDamage packet.
    // Timings measured from Player.GetBitten / AttackRoutine (docs/sync-gotchas.md "Enemy melee on a stand-in").
    internal static class MeleeProxy
    {
        private sealed class Pending
        {
            public NPC Npc;
            public string Name;         // cached: the NPC's native object may be destroyed by the time we log
            public Transform Target;
            public int Peer;
            public float T0;            // Time.time when the proxy started (windup already elapsed for fallback)
            public float[] At;          // impact times relative to T0
            public float[] Dmg;
            public float[] Sick;
            public bool Bite;           // goon bite: a miss ends the remaining hits, sickness clamp + death check at its end
            public bool SetAnim;        // we raised the attack animator bool
            public bool Gopnik;         // different animator flag; never touch IsAttacking
            public int Next;
            public float EndAt;
            public bool OwnState;       // fallback: we set isAttackingPlayer / canAttack ourselves
        }

        private static readonly Dictionary<int, Pending> _pending = new Dictionary<int, Pending>();
        private static readonly List<int> _scratch = new List<int>();
        private static readonly int HashAttack = Animator.StringToHash("IsAttacking");

        public static int PendingCount => _pending.Count;

        // ---- capture (called from the native detours, main thread) ----
        private static bool TryStand(IntPtr npcPtr, out NPC npc, out Transform tgt, out int peer)
        {
            npc = null; tgt = null; peer = 0;
            if (!CoopNet.IsHost || npcPtr == IntPtr.Zero) return false;
            try
            {
                npc = new NPC(npcPtr);
                if (npc.WasCollected || npc.Pointer == IntPtr.Zero || npc == null) return false; // destroyed enemy
                tgt = npc.npcTarget;
                if (tgt == null || !AvatarUtil.IsRemoteAvatar(tgt)) return false;
                return PlayerSync.TryGetAvatarPeer(tgt, out peer);
            }
            catch { return false; }
        }

        private static void RaiseAnim(Pending p)
        {
            // GetBitten / ZombiePunch raise this animator bool on the enemy; we skipped them. Gopnik uses another flag.
            try
            {
                if (p.Gopnik || p.Npc.animator == null) return;
                p.Npc.animator.SetBool(HashAttack, true); p.SetAnim = true;
            }
            catch { }
        }

        public static bool CaptureBite(IntPtr npcPtr, bool isOnlyPin, float baseDamage)
        {
            if (!TryStand(npcPtr, out var npc, out var tgt, out int peer)) return false;
            if (_pending.ContainsKey(npc.GetInstanceID())) return true; // never more than one per enemy
            var p = new Pending
            {
                Npc = npc, Name = npc.name, Target = tgt, Peer = peer, T0 = Time.time, Bite = true,
                Gopnik = npc.npcVariant == NPC.Variant.gopnik,
                At = new[] { 0.6f, 1.1f, 1.77f },
                Dmg = isOnlyPin ? new[] { 0f, 0f, 0f } : new[] { baseDamage, baseDamage * 0.5f, baseDamage * 0.25f },
                Sick = new[] { isOnlyPin ? 0f : 0.1f, 0f, 0f },
                EndAt = 2.47f,
            };
            RaiseAnim(p);
            _pending[npc.GetInstanceID()] = p;
            return true;
        }

        public static bool CapturePunch(IntPtr npcPtr, float damage, float delay, bool isSFX, int count, bool isSicken)
        {
            if (!TryStand(npcPtr, out var npc, out var tgt, out int peer)) return false;
            if (_pending.ContainsKey(npc.GetInstanceID())) return true;
            if (count < 1) count = 1;
            var p = new Pending
            {
                Npc = npc, Name = npc.name, Target = tgt, Peer = peer, T0 = Time.time,
                Gopnik = npc.npcVariant == NPC.Variant.gopnik,
                At = new float[count], Dmg = new float[count], Sick = new float[count],
                EndAt = delay * count + 0.2f,
            };
            for (int i = 0; i < count; i++) { p.At[i] = delay * (i + 1); p.Dmg[i] = damage; p.Sick[i] = isSicken ? 0.1f : 0f; }
            // Enemy-side parts of the original ZombiePunch that we skipped (so the swing looks right):
            if (isSFX) RaiseAnim(p);
            try
            {
                var ag = npc.agent;
                if (ag != null && ag.isOnNavMesh) { ag.velocity = ag.velocity * 0.02f; ag.SetDestination(npc.transform.position); }
            }
            catch { }
            _pending[npc.GetInstanceID()] = p;
            return true;
        }

        // ---- per-frame driver (host only) ----
        public static void HostTick()
        {
            if (!CoopNet.IsHost) { if (_pending.Count > 0) ClearAll("not host"); return; }
            bool linked = CoopNet.HasPeer && SceneSync.SameScene;
            if (!linked) { if (_pending.Count > 0) ClearAll("peer gone / scene apart"); return; }

            if (_pending.Count > 0)
            {
                _scratch.Clear();
                foreach (var k in _pending.Keys) _scratch.Add(k);
                foreach (var k in _scratch)
                {
                    if (!_pending.TryGetValue(k, out var pp)) continue;
                    try { Step(k, pp); }
                    catch (Exception e)
                    {
                        MelonLogger.Warning($"[melee] {pp.Name}: tick failed, attack dropped: {e.Message}");
                        Finish(k, pp, null); // never leave the animator flag / own state set
                    }
                }
            }
            FallbackScan();
        }

        private static void Finish(int key, Pending p, string why)
        {
            _pending.Remove(key);
            try
            {
                if (p.Npc != null && !p.Npc.WasCollected)
                {
                    if (p.SetAnim && p.Npc.animator != null) p.Npc.animator.SetBool(HashAttack, false);
                    if (p.OwnState) p.Npc.isAttackingPlayer = false;
                }
            }
            catch { }
            if (why != null) MelonLogger.Msg($"[melee] {p.Name}: attack ended ({why})");
        }

        private static float RangeOf(NPC n)
        {
            if (n.npcVariant == NPC.Variant.gopnik) return 3.0f;
            if (n.npcVariant == NPC.Variant.headless) return 2.5f;
            return n.attackRange;
        }

        private static bool Canceled(NPC n, Pending p, out string why)
        {
            why = null;
            if (n == null || n.WasCollected) { why = "npc gone"; return true; }
            if (n.GetIsDead()) { why = "dead"; return true; }
            if (n.staggerRoutine != null) { why = "staggered"; return true; }
            if (n.isStunned) { why = "stunned"; return true; }
            if (n.isFleeing) { why = "fleeing"; return true; }
            if (n.isFakingDeath) { why = "faking death"; return true; }
            if (!n.IsAlert) { why = $"not alert (t={Time.time - p.T0:0.00})"; return true; }
            if (n.npcTarget != p.Target || p.Target == null) { why = "target changed"; return true; }
            return false;
        }

        // A finished (or missed) goon bite runs EndBite, which kills at sickness >= 1.0; a bite cut short by
        // NPC.Unbite (death / stagger) never reaches it. Punches reach it through PushPlayer after each landed hit.
        private static void SendHit(Pending p, float dmg, float sick, bool die)
        {
            int flags = CoopNet.PdEnemy | (die ? CoopNet.PdDieCheck : 0) | (p.Bite ? CoopNet.PdClamp : 0);
            CoopNet.SendPlayerDamage(dmg, p.Peer, sick, flags);
        }

        private static void Step(int key, Pending p)
        {
            var n = p.Npc;
            if (Canceled(n, p, out string why)) { Finish(key, p, why); return; }
            if (ReviveSystem.RemoteDowned) { Finish(key, p, "client downed"); return; }
            float t = Time.time - p.T0;
            while (p.Next < p.At.Length && t >= p.At[p.Next])
            {
                int i = p.Next++;
                string miss = ImpactMiss(n, p);
                if (miss != null)
                {
                    MelonLogger.Msg($"[melee] {p.Name}: hit {i + 1}/{p.At.Length} missed ({miss})");
                    if (p.Bite)
                    {
                        if (miss == "disconnected" || miss == "other scene" || miss == "client downed" || miss == "no target") { Finish(key, p, "bite broken"); return; }
                        SendHit(p, 0f, 0f, true); // the bite aborts into EndBite: sickness >= 1.0 still kills
                        Finish(key, p, "bite broken");
                        return;
                    }
                    continue;
                }
                if (p.Dmg[i] > 0f || p.Sick[i] > 0f || !p.Bite)
                {
                    SendHit(p, p.Dmg[i], p.Sick[i], !p.Bite);
                    MelonLogger.Msg($"[melee] {p.Name}: hit {i + 1}/{p.At.Length} -> client dmg {p.Dmg[i]:0.##} sick {p.Sick[i]:0.##} t={t:0.00} d={Vector3.Distance(n.transform.position, p.Target.position):0.00}");
                }
            }
            if (t >= p.EndAt)
            {
                if (p.Bite) SendHit(p, 0f, 0f, true); // EndBite
                Finish(key, p, null);
            }
        }

        // Clear straight line from the enemy's eye to the stand-in, ignoring the enemy's own and the stand-in's colliders.
        private static string BlockedBy(NPC n, Transform tgt, float d)
        {
            Vector3 a = n.eye != null ? n.eye.position : n.transform.position + Vector3.up * 1.6f; // the game's sight-test origin
            Vector3 to = tgt.position;
            int mask = n.obstacleMask.value;
            if (mask == 0) return null;
            var hits = Physics.RaycastAll(a, (to - a).normalized, Vector3.Distance(a, to), mask, QueryTriggerInteraction.Ignore);
            foreach (var h in hits)
            {
                var ct = h.collider != null ? h.collider.transform : null;
                if (ct == null || ct.IsChildOf(n.transform) || ct.IsChildOf(tgt) || AvatarUtil.IsRemoteAvatarPart(ct)) continue;
                return $"blocked by {h.collider.name} layer {h.collider.gameObject.layer} at {h.distance:0.00}/{d:0.00}";
            }
            return null;
        }

        // Returns null when the impact lands, else why it missed.
        private static string ImpactMiss(NPC n, Pending p)
        {
            if (!CoopNet.HasPeer) return "disconnected";
            if (!SceneSync.SameScene) return "other scene";
            if (ReviveSystem.RemoteDowned) return "client downed";
            var tgt = p.Target;
            if (tgt == null) return "no target";
            float d = Vector3.Distance(n.transform.position, tgt.position);
            float range = RangeOf(n);
            if (d > range) return $"out of range {d:0.00}>{range:0.00}";
            return BlockedBy(n, tgt, d);
        }

        // ---- fallback: the game never STARTS an attack on the stand-in while its gate is closed ----
        // NPC.Update's attack branch needs PlayerMovement.canMove (or another static flag) and Player.getDamagedRoutine
        // == null (host downed / being bitten / ...). Rather than guess the gate, detect it: an enemy that is eligible
        // (alert, canAttack, stand-in inside its trigger, clear view, facing it) whose windup timer attackDelayTimer
        // does not advance for 0.3 s is being held by the gate, so we start the same attack ourselves.
        private struct Spec { public bool Bite; public float Dmg, Delay; public int Count; public bool Sick; public float Windup, Cooldown; }

        private static bool SpecOf(NPC n, out Spec s)
        {
            float m = n.isArmGone ? 0.5f : 1f;
            switch (n.npcVariant)
            {
                case NPC.Variant.goon: s = new Spec { Bite = true, Dmg = 8f * m, Windup = 0.4f, Cooldown = 3.25f }; return true;
                case NPC.Variant.fast: s = new Spec { Dmg = 20f * m, Delay = 0.5f, Count = 1, Sick = true, Windup = 0.15f, Cooldown = 1.5f }; return true;
                case NPC.Variant.tank: s = new Spec { Dmg = 40f * m, Delay = 0.75f, Count = 1, Windup = 0.15f, Cooldown = 2.75f }; return true;
                case NPC.Variant.headless: s = new Spec { Dmg = 13f * m, Delay = 0.445f, Count = 3, Windup = 0.4f, Cooldown = 3.25f }; return true;
                case NPC.Variant.taller: s = new Spec { Dmg = 30f * m, Delay = 0.75f, Count = 1, Windup = 0.15f, Cooldown = 3.0f }; return true;
            }
            s = default; return false;
        }

        private struct Stall { public float Last; public float Since; }
        private static readonly Dictionary<int, Stall> _stall = new Dictionary<int, Stall>();
        private static readonly List<NPC> _all = new List<NPC>();
        private static readonly List<NPC> _tankNpcs = new List<NPC>();
        private static readonly HashSet<int> _seen = new HashSet<int>();

        // Same enemies HostRetargetTick covers, once each.
        private static void AllEnemies(List<NPC> into)
        {
            into.Clear(); _seen.Clear();
            var mgr = NPCManager.instance;
            var sp = mgr != null ? mgr.npcSpawnersWithInactive ?? mgr.npcSpawners : null;
            if (sp != null)
                for (int i = 0; i < sp.Count; i++) { var n = sp[i]?.npcInstance; if (n != null && _seen.Add(n.GetInstanceID())) into.Add(n); }
            var l = mgr != null ? mgr.npcs : null;
            if (l != null)
                for (int i = 0; i < l.Count; i++) { var n = l[i]; if (n != null && _seen.Add(n.GetInstanceID())) into.Add(n); }
            TankSync.ActiveNpcs(_tankNpcs);
            foreach (var n in _tankNpcs)
                if (n != null && _seen.Add(n.GetInstanceID())) into.Add(n);
        }

        private static bool FallbackEligible(NPC n, int id, out Spec s, out Transform tgt, out float d)
        {
            s = default; tgt = null; d = 0f;
            if (n.GetIsDead() || !n.IsAlert || !n.canAttack || n.isSoldier) return false;
            tgt = n.npcTarget;
            if (tgt == null || !AvatarUtil.IsRemoteAvatar(tgt)) return false;
            if (_pending.ContainsKey(id) || !SpecOf(n, out s)) return false;
            if (n.staggerRoutine != null || n.isStunned || n.isFleeing || n.isFakingDeath) return false;
            d = Vector3.Distance(n.transform.position, tgt.position);
            if (d > RangeOf(n)) return false;
            // inside the enemy's own trigger range, like the game's attack gate (isPlayerInRange)
            if (NpcRangeTrigger.TriggerOf(n) != null && !NpcRangeTrigger.TargetInside(n, tgt)) return false;
            // facing it and in clear view
            Transform eye = n.eye != null ? n.eye : n.transform;
            if (Vector3.Angle(eye.forward, tgt.position - eye.position) > n.sightAngle * 0.5f) return false;
            return BlockedBy(n, tgt, d) == null;
        }

        private static void FallbackScan()
        {
            if (Player.instance == null || ReviveSystem.RemoteDowned || Debugging.AiTest.AiPaused) { _stall.Clear(); return; }
            AllEnemies(_all);
            float now = Time.time;
            for (int i = 0; i < _all.Count; i++)
            {
                var n = _all[i];
                try
                {
                    int id = n.GetInstanceID();
                    // Any early exit forgets the stall record, so a later stall is timed from zero.
                    if (!FallbackEligible(n, id, out var s, out var tgt, out float d)) { _stall.Remove(id); continue; }

                    float w = n.attackDelayTimer;
                    if (!_stall.TryGetValue(id, out var st) || Mathf.Abs(w - st.Last) > 1e-4f) { _stall[id] = new Stall { Last = w, Since = now }; continue; }
                    if (now - st.Since < 0.3f) continue;
                    if (!PlayerSync.TryGetAvatarPeer(tgt, out int peer)) { _stall.Remove(id); continue; }

                    var p = new Pending { Npc = n, Name = n.name, Target = tgt, Peer = peer, T0 = now, Bite = s.Bite, OwnState = true,
                                          Gopnik = n.npcVariant == NPC.Variant.gopnik };
                    if (s.Bite)
                    {
                        p.At = new[] { 0.6f, 1.1f, 1.77f };
                        p.Dmg = new[] { s.Dmg, s.Dmg * 0.5f, s.Dmg * 0.25f };
                        p.Sick = new[] { 0.1f, 0f, 0f };
                        p.EndAt = 2.47f;
                    }
                    else
                    {
                        p.At = new float[s.Count]; p.Dmg = new float[s.Count]; p.Sick = new float[s.Count];
                        for (int k = 0; k < s.Count; k++) { p.At[k] = s.Delay * (k + 1); p.Dmg[k] = s.Dmg; p.Sick[k] = s.Sick ? 0.1f : 0f; }
                        p.EndAt = s.Delay * s.Count + 0.2f;
                    }
                    n.canAttack = false;
                    n.attackTimer = s.Cooldown;
                    n.isAttackingPlayer = true;
                    var ag = n.agent; // stand still while attacking, like the game's own attack branch
                    if (ag != null && ag.enabled && ag.isOnNavMesh) { ag.velocity = ag.velocity * 0.02f; ag.SetDestination(n.transform.position); }
                    RaiseAnim(p);
                    _pending[id] = p; _stall.Remove(id);
                    MelonLogger.Msg($"[melee] {p.Name}: fallback attack on stand-in (the game's attack gate is closed)");
                }
                catch (Exception e) { MelonLogger.Warning("[melee] fallback scan: " + e.Message); }
            }
        }

        // ---- cancellation ----
        // Called from the NPC.Unbite detour. True when this enemy really had a pending stand-in attack that is now
        // cancelled (so its Unbite must not release a bite another enemy has on the host).
        public static bool CancelForUnbite(NPC n)
        {
            if (n == null || _pending.Count == 0) return false;
            int id = n.GetInstanceID();
            if (!_pending.TryGetValue(id, out var p)) return false;
            Finish(id, p, "unbite (death/stagger)");
            return true;
        }

        public static void ClearAll(string why)
        {
            _stall.Clear();
            if (_pending.Count == 0) return;
            _scratch.Clear();
            foreach (var k in _pending.Keys) _scratch.Add(k);
            foreach (var k in _scratch) if (_pending.TryGetValue(k, out var p)) Finish(k, p, why);
        }
    }

    // The stand-in is tagged "Player", so NPC.OnTriggerEnter/Exit react to its colliders like to the host. For the
    // variants where OUR code owns isPlayerInRange (goon/fast/tank/gopnik/taller, see NpcRangeTrigger) that only
    // overwrote a value we rewrite every frame; for the poison enemy (variant 3) Enter sets the HOST's
    // Player.isPoisonZombieInRange, i.e. the host would be poisoned by a stand-in standing next to it. Ranged, headless and
    // soldier enemies keep the base-game path (their isPlayerInRange still comes from the trigger / our forcing).
    internal static class StandInTrigger
    {
        public static bool Ignore(NPC npc, Collider other)
        {
            try
            {
                if (!CoopNet.IsRunning || npc == null || other == null) return false;
                if (!AvatarUtil.IsRemoteAvatarPart(other.transform)) return false;
                // poison: on both sides (the stand-in must never set Player.isPoisonZombieInRange); the rest: host only
                if (npc.npcVariant == NPC.Variant.poison) return true;
                return CoopNet.IsHost && NpcRangeTrigger.UsesTrigger(npc);
            }
            catch { return false; }
        }
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.OnTriggerEnter))]
    internal static class NPC_OnTriggerEnter_StandIn_Patch
    {
        private static bool Prefix(NPC __instance, Collider other) => !StandInTrigger.Ignore(__instance, other);
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.OnTriggerExit))]
    internal static class NPC_OnTriggerExit_StandIn_Patch
    {
        private static bool Prefix(NPC __instance, Collider other) => !StandInTrigger.Ignore(__instance, other);
    }
}
