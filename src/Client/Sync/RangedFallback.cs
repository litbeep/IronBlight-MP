using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    // Host only. Since the late-2026 game update, soldiers and the ranged zombie aim and fire at `npcTarget` on their
    // own, stand-in included (bench 2026-12-20: same cadence as at the host, every projectile/pellet reaches it).
    // Vanilla's attack branch still has a gate bound to the host (it stops firing while the host is downed), so this
    // fires the same attack ourselves only when vanilla is STALLED: the enemy has been eligible to shoot the stand-in
    // for StallAfter seconds and nobody (vanilla or us) called NPC.ZombieRanged for it within Cadence. Normal play
    // never reaches it, so the fire rate is never doubled. Same idea as MeleeProxy.FallbackScan for melee.
    internal static class RangedFallback
    {
        private const float Cadence = 3.5f;    // vanilla soldier/ranged cadence measured 3.1-3.4 s
        private const float StallAfter = 1.0f; // eligible this long before a stall counts

        internal struct Args { public float Damage, Speed, Delay, Between; public int Count; }

        private struct Track { public float LastShot, EligibleSince; }
        private static readonly Dictionary<IntPtr, Track> _track = new Dictionary<IntPtr, Track>();
        private static readonly Dictionary<NPC.Variant, Args> _captured = new Dictionary<NPC.Variant, Args>();
        private static bool _firing;

        // From the NPC.ZombieRanged native detour (every call: vanilla's and ours).
        public static void OnZombieRanged(IntPtr self, float damage, float speed, float delay, int count, float between)
        {
            if (self == IntPtr.Zero) return;
            _track.TryGetValue(self, out var t);
            t.LastShot = Time.time;
            _track[self] = t;
            if (_firing) return;
            var v = new NPC(self).npcVariant;
            var a = new Args { Damage = damage, Speed = speed, Delay = delay, Count = count, Between = between };
            if (!_captured.TryGetValue(v, out var old) || old.Damage != a.Damage || old.Count != a.Count)
                MelonLogger.Msg($"[combat] ranged args {v}: dmg={damage} speed={speed} delay={delay} n={count} between={between}");
            _captured[v] = a;
        }

        public static void Clear() { _track.Clear(); }

        // From EnemySync's host retarget pass, after the target was chosen.
        public static void Tick(NPC npc, Transform target)
        {
            if (!CoopNet.IsHost || npc == null) return;
            IntPtr key = npc.Pointer;
            float now = Time.time;
            if (!Eligible(npc, target))
            {
                if (_track.TryGetValue(key, out var r) && r.EligibleSince != 0f) { r.EligibleSince = 0f; _track[key] = r; }
                return;
            }
            if (_track.Count > 256) _track.Clear();
            _track.TryGetValue(key, out var t);
            if (t.EligibleSince == 0f) { t.EligibleSince = now; _track[key] = t; return; }
            if (now - t.EligibleSince < StallAfter || now - t.LastShot < Cadence) return;

            bool sees;
            try { sees = npc.CanSeeTarget(target.position, false, false); } catch { sees = false; }
            if (!sees) return;

            if (!_captured.TryGetValue(npc.npcVariant, out var a)) a = Defaults(npc.npcVariant);
            t.LastShot = now;
            _track[key] = t;
            _firing = true;
            try
            {
                npc.ZombieRanged(a.Damage, a.Speed, a.Delay, a.Count, a.Between);
                MelonLogger.Msg($"[combat] ranged fallback: {npc.name} fired at the stand-in (vanilla stalled; {a.Damage} dmg x{a.Count})");
            }
            catch (Exception e) { MelonLogger.Warning($"[combat] ranged fallback failed: {e.Message}"); }
            finally { _firing = false; }
        }

        private static bool Eligible(NPC n, Transform tgt)
        {
            if (tgt == null || n.npcTarget != tgt || !AvatarUtil.IsRemoteAvatar(tgt)) return false;
            if (!(n.isSoldier || n.npcVariant == NPC.Variant.ranged)) return false;
            if (n.GetIsDead() || !n.IsAlert || !n.canAttack || !n.isInAttackRange || n.isAttackingPlayer) return false;
            if (n.projectile == null || n.projectileSpawn == null) return false;
            if (n.staggerRoutine != null || n.isStunned || n.isFleeing || n.isFakingDeath) return false;
            return SceneSync.SameScene;
        }

        // Only until the first vanilla shot of that variant this session is captured. Measured 2026-12-20 (bench).
        private static Args Defaults(NPC.Variant v)
        {
            switch (v)
            {
                case NPC.Variant.soldierShotgun: return new Args { Damage = 3.125f, Speed = 50f, Delay = 0.7f, Count = 8, Between = 0f };
                case NPC.Variant.soldierSniper: return new Args { Damage = 20f, Speed = 60f, Delay = 1.35f, Count = 1, Between = 0f };
                case NPC.Variant.ranged: return new Args { Damage = 12f, Speed = 18f, Delay = 1.2f, Count = 1, Between = 0f };
                default: return new Args { Damage = 4.5f, Speed = 50f, Delay = 0.7f, Count = 3, Between = 0.15f }; // rifle (pistol unmeasured: no prefab)
            }
        }
    }
}
