using System;
using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Dev probe (IBMP_IMPACT_PROBE=1): what a local shot spawns at its impact. Dumps the GunHandler impact prefab fields
    /// once, then on each local shot snapshots every ParticleSystem / AudioSource / DecalProjector instance id and, a few
    /// frames later, logs the new ones (name, root, distance from the crosshair hit, clip) plus the hit Surface's
    /// GetDecalToUse(). Read-only; no hooks.
    /// </summary>
    internal static class ImpactProbe
    {
        public static readonly bool Enabled = Environment.GetEnvironmentVariable("IBMP_IMPACT_PROBE") == "1";

        private static bool _dumped;
        private static HashSet<int> _before;
        private static int _framesLeft = -1;
        private static Vector3 _hit;
        private static int _shot;

        public static void OnLocalShot(GunHandler gh)
        {
            if (!Enabled || gh == null) return;
            try
            {
                if (!_dumped) { _dumped = true; DumpPrefabs(gh); }
                _shot++;
                _hit = Vector3.zero;
                var cam = Camera.main;
                if (cam != null && Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit h, 100f, gh.shootLayers.value != 0 ? gh.shootLayers.value : ~0))
                {
                    _hit = h.point;
                    var s = h.collider.GetComponent<Surface>() ?? h.collider.GetComponentInParent<Surface>();
                    string dec = "-";
                    try { var d = s != null ? s.GetDecalToUse() : null; dec = d != null ? d.name : "null"; } catch (Exception e) { dec = "err " + e.Message; }
                    MelonLogger.Msg($"[impact-probe] shot {_shot}: hit '{h.collider.name}' layer={LayerMask.LayerToName(h.collider.gameObject.layer)} surface={(s != null ? s.surfaceType.ToString() : "none")} decalToUse={dec} pellets={(gh.currentGun != null ? gh.currentGun.projectilesPerShot : -1)}");
                }
                _before = Snapshot();
                _framesLeft = 3;
            }
            catch (Exception e) { MelonLogger.Warning("[impact-probe] " + e.Message); }
        }

        public static void Tick()
        {
            if (!Enabled || _framesLeft < 0) return;
            if (--_framesLeft > 0) return;
            _framesLeft = -1;
            try
            {
                var sb = new StringBuilder();
                int n = 0;
                foreach (var c in AllComponents())
                {
                    if (c == null || _before.Contains(c.GetInstanceID())) continue;
                    var t = c.transform;
                    string extra = "";
                    var a = c.TryCast<AudioSource>();
                    if (a != null) extra = $" clip={(a.clip != null ? a.clip.name : "null")} playing={a.isPlaying}";
                    sb.Append($"\n  {c.GetIl2CppType().Name} '{t.name}' root='{t.root.name}' d={(t.position - _hit).magnitude:F2}{extra}");
                    if (++n >= 40) break;
                }
                MelonLogger.Msg($"[impact-probe] shot {_shot}: {n} new components{sb}");
            }
            catch (Exception e) { MelonLogger.Warning("[impact-probe] tick: " + e.Message); }
        }

        private static IEnumerable<Component> AllComponents()
        {
            foreach (var p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>()) yield return p;
            foreach (var a in UnityEngine.Object.FindObjectsOfType<AudioSource>()) yield return a;
            foreach (var d in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.Universal.DecalProjector>()) yield return d;
        }

        private static HashSet<int> Snapshot()
        {
            var s = new HashSet<int>();
            foreach (var c in AllComponents()) if (c != null) s.Add(c.GetInstanceID());
            return s;
        }

        private static void DumpPrefabs(GunHandler gh)
        {
            void D(string label, GameObject go)
            {
                if (go == null) { MelonLogger.Msg($"[impact-probe] {label}: null"); return; }
                var sb = new StringBuilder();
                foreach (var t in go.GetComponentsInChildren<Transform>(true))
                {
                    sb.Append("\n  ").Append(t.name).Append(':');
                    foreach (var c in t.GetComponents<Component>()) if (c != null) sb.Append(' ').Append(c.GetIl2CppType().Name);
                }
                MelonLogger.Msg($"[impact-probe] {label} '{go.name}' scene={go.scene.name}{sb}");
            }
            D("decal", gh.decal); D("metalDecal", gh.metalDecal); D("waterDecal", gh.waterDecal);
            D("fleshDecal", gh.fleshDecal); D("fleshDecalMeaty", gh.fleshDecalMeaty);
            string Rel(Transform t, Transform root)
            {
                if (t == null) return "null";
                var parts = new List<string>();
                for (var x = t; x != null && x != root; x = x.parent) parts.Insert(0, x.name);
                return string.Join("/", parts);
            }
            var pl = Player.instance;
            if (pl != null)
                foreach (var h in pl.GetComponentsInChildren<GunHandler>(true))
                    if (h != null)
                        MelonLogger.Msg($"[impact-probe] handler '{h.name}': eject={Rel(h.ejectTransform, h.transform)} magEject={Rel(h.magEjectTransform, h.transform)} force={h.bulletEjectForce:F2} bullet={(h.bulletPrefab != null ? h.bulletPrefab.name : "null")}");
            var am = AudioManager.instance;
            if (am != null && am.combinedArray != null)
            {
                var sb = new StringBuilder();
                foreach (var s in am.combinedArray)
                    if (s != null && s.name != null && System.Text.RegularExpressions.Regex.IsMatch(s.name, "impact|ricochet|hit|bullet|concrete|metal|wood|glass|water|dirt|surface", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        sb.Append(" | ").Append(s.name);
                MelonLogger.Msg($"[impact-probe] sounds ({am.combinedArray.Length}):{sb}");
            }
            var ph = PrefabHandler.instance;
            if (ph != null)
                MelonLogger.Msg($"[impact-probe] PrefabHandler holes: concrete={(ph.concreteHole != null ? ph.concreteHole.name : "null")} metal={(ph.metalHole != null ? ph.metalHole.name : "null")} flesh={(ph.fleshHole != null ? ph.fleshHole.name : "null")} scene={ph.gameObject.scene.name}");
        }
    }
}
