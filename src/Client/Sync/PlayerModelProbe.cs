using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

// TEMPORARY debug utility: dump the live local player's GameObject hierarchy so we can see
// exactly which child holds the third-person body mesh (the one casting the shadow), its
// PlayerBody/Animator, renderers, and layers. That tells us what to Instantiate for a real
// remote-player doll instead of the placeholder capsule. Press F8 in-game to dump.
// Remove once the doll model is wired up.

namespace IronBlightMP.Sync
{
    internal static class PlayerModelProbe
    {
        private static readonly bool AutoProbe =
            System.Environment.GetEnvironmentVariable("IBMP_PROBE") == "1";
        private static bool _autoDumped;
        private static float _playerSeenAt = -1f;

        public static void Tick()
        {
            // Auto-dump once, ~3s after the player first appears (let the body finish spawning).
            // (This game uses the new Input System, so no legacy keypress trigger.)
            if (!AutoProbe || _autoDumped || Player.instance == null) return;
            if (_playerSeenAt < 0f) _playerSeenAt = Time.time;
            if (Time.time - _playerSeenAt < 3f) return;
            _autoDumped = true;

            var p = Player.instance;

            var sb = new StringBuilder();
            sb.AppendLine("[probe] ===== Player.instance hierarchy =====");
            Walk(p.transform, 0, sb);
            MelonLogger.Msg(sb.ToString());

            // Find every SkinnedMeshRenderer under the player that has a REAL mesh + material —
            // that's a usable body to clone (oldBody is gutted: null mesh & material).
            MelonLogger.Msg("[probe] ===== usable skinned meshes under Player =====");
            foreach (var smr in p.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = smr.sharedMesh;
                var mat = smr.sharedMaterial;
                MelonLogger.Msg($"[probe] SMR path='{Path(smr.transform, p.transform)}' " +
                                $"mesh={(mesh != null ? mesh.name : "<null>")} " +
                                $"verts={(mesh != null ? mesh.vertexCount : 0)} " +
                                $"mat={(mat != null ? mat.name : "<null>")} " +
                                $"shader={(mat != null && mat.shader != null ? mat.shader.name : "<null>")}");
            }

            // Also report the named body fields directly.
            try
            {
                MelonLogger.Msg("[probe] bodyParent = " + Describe(p.bodyParent));
                MelonLogger.Msg("[probe] bodyParentParent = " + Describe(p.bodyParentParent));
            }
            catch (System.Exception e) { MelonLogger.Warning("[probe] body field read: " + e.Message); }
        }

        // Transform path relative to an ancestor, e.g. "Body/Body Parent/Body Model/oldBody/Ch18".
        private static string Path(Transform t, Transform root)
        {
            var parts = new System.Collections.Generic.List<string>();
            while (t != null && t != root) { parts.Insert(0, t.name); t = t.parent; }
            return string.Join("/", parts.ToArray());
        }

        private static string Describe(GameObject go)
        {
            if (go == null) return "<null>";
            return go.name + " (active=" + go.activeInHierarchy + ", layer=" + go.layer + ")";
        }

        private static void Walk(Transform t, int depth, StringBuilder sb)
        {
            if (t == null || depth > 6) return;
            var pad = new string(' ', depth * 2);
            var go = t.gameObject;

            // Collect component type names, flag the interesting ones.
            var comps = new StringBuilder();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                comps.Append(c.GetIl2CppType().Name).Append(' ');
            }

            sb.Append(pad).Append(t.name)
              .Append("  [layer=").Append(go.layer)
              .Append(" active=").Append(go.activeSelf)
              .Append("]  {").Append(comps.ToString().TrimEnd()).Append('}')
              .AppendLine();

            for (int i = 0; i < t.childCount; i++)
                Walk(t.GetChild(i), depth + 1, sb);
        }
    }
}
