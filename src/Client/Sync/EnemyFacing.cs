using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace IronBlightMP.Sync
{
    // Host only. NPC.Update hard-codes Player.instance (the host's own player) in two places that matter for an enemy
    // whose npcTarget is a remote stand-in:
    //   * while attackTimer > 0 (grab / bite / punch cooldown) it slerps the enemy towards Player.instance (an inlined
    //     LookRotation + Slerp + set_rotation block, no RotateTowards call; t = Time.deltaTime * 5, read from the binary),
    //     so the zombie turns away from its victim;
    //   * the chase block measures "distance to the target" against Player.instance: it zeroes the zigzag offset under
    //     10 m and sets autoBraking under 1.9 m, which bends the approach to the stand-in.
    // Before (Update prefix) records the rotation, fixes the zigzag / autoBraking inputs for the stand-in's distance, and
    // notes whether the grab-turn applies; Correct (HostTick, before the snapshot) redoes that turn towards the stand-in
    // with the game's own factor. It never touches the agent's destination: the game's chase gates stay in charge.
    // Kill switch: IBMP_NO_FACING_DETOUR=1. Soldiers are left to FacingDetours (RotateTowards).
    internal static class EnemyFacing
    {
        private struct Rec { public NPC Npc; public Transform Target; public Quaternion Before; }
        private static readonly Dictionary<int, Rec> _recs = new Dictionary<int, Rec>();
        private static readonly bool Disabled = System.Environment.GetEnvironmentVariable("IBMP_NO_FACING_DETOUR") == "1";
        public static long Corrected;

        public static void Clear() { _recs.Clear(); }

        /// <summary>From the Update prefix (host).</summary>
        public static void Before(NPC npc, Transform target)
        {
            if (Disabled || npc == null || target == null || !AvatarUtil.IsRemoteAvatar(target)) return;
            try
            {
                if (npc.isFakingDeath || npc.isAttackingDoor || npc.isSoldier || npc.GetIsDead()) return;
                float d = Vector3.Distance(npc.transform.position, target.position);
                if (npc.IsAlert)
                {
                    if (d < 10f) npc.zigzagOffset = 0f;                           // vanilla's rule, with the right distance
                    var ag = npc.agent;
                    if (d < 1.9f && ag != null && !ag.autoBraking) ag.autoBraking = true;
                }
                if (npc.attackTimer > 0f && !npc.canAttack && !npc.isStrafe)
                    _recs[npc.GetInstanceID()] = new Rec { Npc = npc, Target = target, Before = npc.transform.rotation };
            }
            catch { }
        }

        /// <summary>Every frame on the host, after all Updates and before the snapshot.</summary>
        public static void Correct()
        {
            if (_recs.Count == 0) return;
            var me = Player.instance != null ? Player.instance.transform : null;
            float t = Mathf.Clamp01(Time.deltaTime * 5f);
            foreach (var kv in _recs)
            {
                var r = kv.Value;
                try
                {
                    if (me == null || r.Npc == null || r.Target == null || r.Npc.GetIsDead() || r.Npc.isFakingDeath) continue;
                    var tr = r.Npc.transform;
                    // skip frames where the game's block did not run at all (it would have turned the enemy, and did not)
                    Quaternion toHost = Look(r.Npc, tr.position, me.position, r.Before);
                    if (Quaternion.Angle(r.Before, tr.rotation) < 0.01f && Quaternion.Angle(r.Before, toHost) > 1f) continue;
                    Quaternion toVictim = Look(r.Npc, tr.position, r.Target.position, r.Before);
                    tr.rotation = Quaternion.Slerp(r.Before, toVictim, t);
                    Corrected++;
                }
                catch { }
            }
            _recs.Clear();
        }

        // the game's own look direction: horizontal unless the enemy is stationary
        private static Quaternion Look(NPC npc, Vector3 from, Vector3 to, Quaternion fallback)
        {
            Vector3 d = to - from;
            if (!npc.isStationary) d.y = 0f;
            return d.sqrMagnitude < 1e-10f ? fallback : Quaternion.LookRotation(d, Vector3.up);
        }
    }
}
