using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using Il2Cpp;

namespace IronBlightMP.Debugging
{
    /// <summary>
    /// Finds standing spots on the loaded map for AI tests (the `points` command of <see cref="AiTest"/>): random samples of
    /// the NavMesh, filtered by indoor/outdoor, distance, line of sight and reachability relative to a reference position.
    /// </summary>
    internal static class AiTestPoints
    {
        internal sealed class Query
        {
            public Vector3 Ref;
            public string Where;          // indoor | outdoor | null
            public string Los;            // clear | blocked | null
            public float Min, Max = float.MaxValue;
            public float NpcClear;        // keep this far from every living enemy
            public bool ReachOnly, SameFloor;
            public string Sort;           // near | far | null (random)
            public int Count = 5, Seed = 1;
        }

        internal sealed class Spot
        {
            public Vector3 Pos;
            public float Dist, PathLength, Ceiling;   // Ceiling / PathLength < 0: open sky / no complete path
            public bool Indoor, Clear;
            public string Blocker;
            public float NearestNpc;
        }

        private const int Columns = 4000, MaxPathChecks = 300;
        private const float EyeHeight = 1.6f, RoofRange = 40f;

        // Straight up plus four leaning rays: a doorway or roof hole must not flip the result.
        private static readonly Vector3[] RoofRays =
        {
            Vector3.up, new Vector3(0.35f, 1f, 0f).normalized, new Vector3(-0.35f, 1f, 0f).normalized,
            new Vector3(0f, 1f, 0.35f).normalized, new Vector3(0f, 1f, -0.35f).normalized
        };

        public static List<Spot> Find(Query q, List<Vector3> npcs, int sightMask)
        {
            // NavMesh.CalculateTriangulation is stripped from this game, so sample columns instead: a ray down through the whole
            // level hits every storey, and each hit that lies on the NavMesh is a floor someone can stand on.
            Bounds map = MapBounds(q.Ref);
            var rng = new System.Random(q.Seed);
            var samples = new List<Vector3>();
            float top = map.max.y, depth = map.size.y;
            for (int i = 0; i < Columns; i++)
            {
                // Half of the columns stay near the reference: spread over the whole map they would miss the spots next to it.
                float reach = Mathf.Min(q.Max, (i & 1) == 0 ? 30f : float.MaxValue);
                float x = Pick(rng, Mathf.Max(map.min.x, q.Ref.x - reach), Mathf.Min(map.max.x, q.Ref.x + reach));
                float z = Pick(rng, Mathf.Max(map.min.z, q.Ref.z - reach), Mathf.Min(map.max.z, q.Ref.z + reach));
                var hits = Physics.RaycastAll(new Vector3(x, top, z), Vector3.down, depth, sightMask, QueryTriggerInteraction.Ignore);
                for (int h = 0; h < hits.Length; h++)
                {
                    if (hits[h].normal.y < 0.6f || !NavMesh.SamplePosition(hits[h].point, out NavMeshHit nav, 0.4f, NavMesh.AllAreas)) continue;
                    float d = Vector3.Distance(nav.position, q.Ref);
                    if (d >= q.Min && d <= q.Max && !(q.SameFloor && Mathf.Abs(nav.position.y - q.Ref.y) > 1.5f)) samples.Add(nav.position);
                }
            }
            if (q.Sort == "near" || q.Sort == "far")
            {
                int sign = q.Sort == "near" ? 1 : -1;
                samples.Sort((a, b) => sign * (a - q.Ref).sqrMagnitude.CompareTo((b - q.Ref).sqrMagnitude));
            }

            var found = new List<Spot>();
            int paths = 0;
            for (int i = 0; i < samples.Count && paths < MaxPathChecks && found.Count < q.Count; i++)
            {
                // Spread the results: several picks in one corner say nothing new.
                bool close = false;
                for (int k = 0; k < found.Count && !close; k++) close = (found[k].Pos - samples[i]).sqrMagnitude < 4f;
                if (close) continue;

                var s = Describe(samples[i], q.Ref, npcs, sightMask);
                if (s == null) continue;
                if (q.Where == "indoor" && !s.Indoor || q.Where == "outdoor" && s.Indoor) continue;
                if (q.Los == "clear" && !s.Clear || q.Los == "blocked" && s.Clear) continue;
                if (s.NearestNpc < q.NpcClear) continue;
                paths++;   // the one expensive check, so it runs last
                s.PathLength = PathLength(q.Ref, s.Pos);
                if (q.ReachOnly && s.PathLength < 0f) continue;
                found.Add(s);
            }
            return found;
        }

        private static float Pick(System.Random rng, float lo, float hi) => lo + (float)rng.NextDouble() * (hi - lo);

        /// <summary>The playable area, judged by where the level puts its enemies, plus a margin.</summary>
        private static Bounds MapBounds(Vector3 from)
        {
            var b = new Bounds(from, Vector3.zero);
            var mgr = NPCManager.instance;
            var sp = mgr != null ? (mgr.npcSpawnersWithInactive ?? mgr.npcSpawners) : null;
            if (sp != null)
                for (int i = 0; i < sp.Count; i++)
                    if (sp[i] != null) b.Encapsulate(sp[i].transform.position);
            b.Expand(new Vector3(40f, 30f, 40f));
            return b;
        }

        /// <summary>Classify one spot, or null when a player doesn't fit there. Positions are feet positions.</summary>
        public static Spot Describe(Vector3 p, Vector3 from, List<Vector3> npcs, int sightMask, bool needRoom = true)
        {
            // The NavMesh floats a little over the floor, and has no floor at all where a level part is switched off.
            if (!Cast(p + Vector3.up * 0.5f, Vector3.down, 2f, ~0, out RaycastHit floor)) return null;
            p = floor.point;
            if (needRoom && Physics.CheckCapsule(p + Vector3.up * 0.5f, p + Vector3.up * 1.5f, 0.3f, sightMask, QueryTriggerInteraction.Ignore)) return null;

            var s = new Spot { Pos = p, Dist = Vector3.Distance(p, from), Ceiling = -1f, PathLength = -1f, NearestNpc = float.MaxValue };
            int roofs = 0;
            for (int i = 0; i < RoofRays.Length; i++)
            {
                if (!Cast(p + Vector3.up * EyeHeight, RoofRays[i], RoofRange, sightMask, out RaycastHit roof)) continue;
                roofs++;
                if (i == 0) s.Ceiling = roof.distance + EyeHeight;
            }
            s.Indoor = roofs >= 4;

            Vector3 eye = from + Vector3.up * EyeHeight, line = p + Vector3.up * EyeHeight - eye;
            s.Clear = !Cast(eye, line.normalized, line.magnitude, sightMask, out RaycastHit hit);
            if (!s.Clear) s.Blocker = hit.collider.name;

            for (int i = 0; i < npcs.Count; i++) s.NearestNpc = Mathf.Min(s.NearestNpc, Vector3.Distance(npcs[i], p));

            return s;
        }

        /// <summary>Walking distance an enemy would cover, or -1 when it can't get there.</summary>
        public static float PathLength(Vector3 from, Vector3 to)
        {
            if (!NavMesh.SamplePosition(from, out NavMeshHit a, 4f, NavMesh.AllAreas) || !NavMesh.SamplePosition(to, out NavMeshHit b, 2f, NavMesh.AllAreas)) return -1f;
            var path = new NavMeshPath();
            if (!NavMesh.CalculatePath(a.position, b.position, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete) return -1f;
            var c = path.corners;
            float len = 0f;
            for (int i = 1; i < c.Length; i++) len += Vector3.Distance(c[i - 1], c[i]);
            return len;
        }

        /// <summary>Nearest hit on the level itself: players, dolls and enemies don't count as walls, floors or roofs.</summary>
        private static bool Cast(Vector3 origin, Vector3 dir, float dist, int mask, out RaycastHit best)
        {
            best = default;
            float bestDist = float.MaxValue;
            var hits = Physics.RaycastAll(origin, dir, dist, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < hits.Length; i++)
                if (hits[i].distance < bestDist && !IsActor(hits[i].collider)) { best = hits[i]; bestDist = hits[i].distance; }
            return bestDist < float.MaxValue;
        }

        private static bool IsActor(Collider c)
            => c == null || Sync.AvatarUtil.IsRemoteAvatarPart(c.transform) || c.GetComponentInParent<Player>() != null || c.GetComponentInParent<NPC>() != null;

        /// <summary>The layers that block enemy sight, taken from a real enemy so "cover" means what the AI thinks it means.</summary>
        public static int SightMask()
        {
            var mgr = NPCManager.instance;
            if (mgr != null)
            {
                if (mgr.npcs != null)
                    for (int i = 0; i < mgr.npcs.Count; i++)
                        if (mgr.npcs[i] != null && mgr.npcs[i].obstacleMask.value != 0) return mgr.npcs[i].obstacleMask.value;
                var sp = mgr.npcSpawnersWithInactive ?? mgr.npcSpawners;
                if (sp != null)
                    for (int i = 0; i < sp.Count; i++)
                        if (sp[i] != null && sp[i].npcPrefab != null && sp[i].npcPrefab.obstacleMask.value != 0) return sp[i].npcPrefab.obstacleMask.value;
            }
            return Physics.DefaultRaycastLayers;
        }
    }
}
