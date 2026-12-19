using System;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>Dev probe (IBMP_FPRIG_PROBE=1): logs the first-person weapon rig hierarchy once.</summary>
    internal static class FpRigProbe
    {
        private static bool _done;

        public static void Tick()
        {
            if (_done || Environment.GetEnvironmentVariable("IBMP_FPRIG_PROBE") != "1") return;
            var p = Player.instance;
            if (p == null) return;
            _done = true;
            try
            {
                foreach (var h in p.GetComponentsInChildren<GunHandler>(true))
                {
                    if (h == null) continue;
                    string n = h.gameObject.name;
                    if (WeaponSync.IdForName(n) == 0 || WeaponSync.DefById(WeaponSync.IdForName(n)).Cls == WeaponClass.Melee) continue;
                    var sb = new StringBuilder();
                    sb.AppendLine($"[fprig-probe] GunHandler '{n}' path={Path(h.transform)} active={h.gameObject.activeInHierarchy} parent comps={Comps(h.transform.parent)}");
                    Dump(h.transform, 0, 14, sb);
                    MelonLogger.Msg(sb.ToString());
                }
                var sb2 = new StringBuilder();
                sb2.AppendLine("[fprig-probe] all Arms_Rig / Animators under Player:");
                foreach (var t in p.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    var an = t.GetComponent<Animator>();
                    if (t.name == "Arms_Rig" || an != null)
                        sb2.AppendLine($"  {Path(t)} active={t.gameObject.activeInHierarchy} animator={(an != null ? (an.runtimeAnimatorController != null ? an.runtimeAnimatorController.name : "<noctrl>") + " layers=" + an.layerCount : "-")} scale={t.localScale}");
                }
                MelonLogger.Msg(sb2.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[fprig-probe] " + e); }
        }

        private static string Path(Transform t)
        {
            var sb = new StringBuilder(t.name);
            for (var q = t.parent; q != null; q = q.parent) sb.Insert(0, q.name + "/");
            return sb.ToString();
        }

        private static string Comps(Transform t)
        {
            if (t == null) return "";
            var sb = new StringBuilder();
            foreach (var c in t.GetComponents<Component>()) if (c != null) sb.Append(c.GetIl2CppType().Name).Append(',');
            return sb.ToString();
        }

        private static void Dump(Transform t, int depth, int maxDepth, StringBuilder sb)
        {
            sb.Append(new string(' ', depth * 2 + 2)).Append(t.name).Append(t.gameObject.activeSelf ? "" : "(off)")
              .Append(" [").Append(Comps(t)).Append("] pos=").Append(t.localPosition).Append(" scl=").Append(t.localScale).AppendLine();
            if (depth >= maxDepth) return;
            for (int i = 0; i < t.childCount; i++) Dump(t.GetChild(i), depth + 1, maxDepth, sb);
        }
    }
}
