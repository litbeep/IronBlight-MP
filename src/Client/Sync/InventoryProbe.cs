using System;
using System.Text;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Sync
{
    /// <summary>Dev probe: DemoInput op <c>inv&lt;label&gt;</c> logs the 3D inventory (state, slots, hierarchy, camera-relative pose).</summary>
    internal static class InventoryProbe
    {
        public static void Dump(string label, bool tree)
        {
            var ui = InventoryUI.instance;
            if (ui == null) { MelonLogger.Msg($"[inv-probe {label}] no InventoryUI"); return; }
            var sb = new StringBuilder($"[inv-probe {label}]\n");
            var cam = Camera.main;
            sb.Append($"  toggled={ui.isBackpackToggled} moving={ui.isMoving} puzzle={ui.isPuzzleMode} map={ui.isMapToggled} menu={ui.menuType} blocked={ui.isViewBlocked} canToggle={ui.canToggle} ts={Time.timeScale} pack={PlayerInventory.instance?.backpackType}\n");
            sb.Append($"  ui={Path(ui.transform)} cam={(cam != null ? Path(cam.transform) : "null")}\n");
            Ref(sb, cam, "inventoryBackpack", ui.inventoryBackpack);
            Ref(sb, cam, "small", ui.inventoryBackpackSmall); Ref(sb, cam, "medium", ui.inventoryBackpackMedium); Ref(sb, cam, "large", ui.inventoryBackpackLarge);
            Ref(sb, cam, "gridObject", ui.inventoryGridObject);
            Ref(sb, cam, "smallGrid", ui.smallGridObject); Ref(sb, cam, "mediumGrid", ui.mediumGridObject); Ref(sb, cam, "largeGrid", ui.largeGridObject);
            Ref(sb, cam, "attachmentMenu", ui.attachmentMenuObject); Ref(sb, cam, "puzzleMenu", ui.puzzleMenuObject); Ref(sb, cam, "activeMenu", ui.currentActiveMenuObject);
            Ref(sb, cam, "clipboard", ui.clipboard); Ref(sb, cam, "map", ui.mapObject); Ref(sb, cam, "inventoryLight", ui.inventoryLight);
            Slots(sb, cam, "current", ui.currentSlots); Slots(sb, cam, "weapon", ui.weaponSlots); Slots(sb, cam, "puzzle", ui.puzzleSlots);
            var inv = PlayerInventory.instance;
            if (inv != null)
                for (int i = 0; i < inv.items.Count; i++)
                {
                    var it = inv.items[i]; if (it == null) continue;
                    sb.Append($"  item {i} so='{it.name}' name='{it.itemName}' id='{it.itemNameID}' type={it.GetIl2CppType().Name} slotObj={(it.inventorySlotObject != null ? it.inventorySlotObject.name : "null")}\n");
                }
            foreach (var c in Camera.allCameras) sb.Append($"  CAMERA {Path(c.transform)} depth={c.depth} mask=0x{c.cullingMask:X8} near={c.nearClipPlane} fov={c.fieldOfView} clear={c.clearFlags}\n");
            if (ui.inventoryBackpack != null)
                foreach (var l in ui.inventoryBackpack.GetComponentsInChildren<Light>(false))
                    sb.Append($"  LIGHT {Path(l.transform)} type={l.type} int={l.intensity} range={l.range} mask=0x{l.cullingMask:X8} shadows={l.shadows} en={l.enabled}\n");
            if (ui.weaponSlots != null && ui.weaponSlots.Count > 0) sb.Append($"  BELTSLOT {Path(ui.weaponSlots[0].transform)}\n");
            if (BeltUI.instance != null) sb.Append($"  BELTUI {Path(BeltUI.instance.transform)}\n");
            foreach (var r in Player.instance.GetComponentsInChildren<Renderer>(false))
                if (r.enabled && (ui.inventoryBackpack == null || !r.transform.IsChildOf(ui.inventoryBackpack.transform)) && (BeltUI.instance == null || !r.transform.IsChildOf(BeltUI.instance.transform)))
                    sb.Append($"  OTHER {Path(r.transform)} L{r.gameObject.layer}\n");
            MelonLogger.Msg(sb.ToString());
            if (!tree) return;
            sb.Clear().Append($"[inv-probe {label}] TREE\n");
            Tree(sb, ui.transform, 0);
            foreach (var go in new[] { ui.inventoryBackpack, ui.inventoryGridObject, ui.clipboard, ui.mapObject })
                if (go != null && !go.transform.IsChildOf(ui.transform)) { sb.Append($" -- outside ui: {Path(go.transform)}\n"); Tree(sb, go.transform, 0); }
            var rsw = ReadableSwapper.instance;
            if (rsw != null && rsw.journalObject != null)
            {
                sb.Append($" -- journal: swapper={Path(rsw.transform)} obj={Path(rsw.journalObject.transform)} hier={rsw.journalObject.activeInHierarchy} parent={(rsw.readableParent != null ? Path(rsw.readableParent) : "null")} current={(rsw.currentReadable != null ? Path(rsw.currentReadable.transform) : "null")} activePrefab={(rsw.activePrefab != null ? rsw.activePrefab.name : "null")} idx={rsw.readableIndex}\n");
                Tree(sb, rsw.journalObject.transform, 0);
                for (int i = 0; i < rsw.ownedReadables.Count; i++) sb.Append($"   owned {i}: {rsw.ownedReadables[i].name}\n");
            }
            if (ui.weaponSlots != null && ui.weaponSlots.Count > 0)
            {
                var bt = ui.weaponSlots[0].transform; for (int k = 0; k < 3 && bt.parent != null; k++) bt = bt.parent;
                sb.Append($" -- belt: {Path(bt)}\n"); Tree(sb, bt, 0);
            }
            MelonLogger.Msg(sb.ToString());
        }

        /// <summary>Press an inventory header tab ("&lt;name&gt; Button") through the game's own ActionButton.</summary>
        /// <summary>Journal render materials + every light that could reach it (why does the clone look brighter than the original?).</summary>
        public static void DumpJournalMats()
        {
            var j = ReadableSwapper.instance.journalObject;
            var sb = new StringBuilder("[inv-probe] journal mats\n");
            var an = j.GetComponent<Animator>();
            if (an != null && an.runtimeAnimatorController != null)
                foreach (var cl in an.runtimeAnimatorController.animationClips) sb.Append($"  CLIP {cl.name} len={cl.length:F2} loop={cl.isLooping}\n");
            var cam = Camera.main != null ? Camera.main.transform : null;
            foreach (var t in j.GetComponentsInChildren<Transform>(true))
                if (cam != null && (t.name == "Cube.759" || t.name.StartsWith("Hand_") || t.name.StartsWith("Lower_Arm") || t.name.StartsWith("Upper_Arm")))
                    sb.Append($"  POSE {t.name} cam={cam.InverseTransformPoint(t.position).ToString("F3")}\n");
            foreach (var r in j.GetComponentsInChildren<Renderer>(true))
            {
                sb.Append($"  {r.name} L{r.gameObject.layer} {r.GetIl2CppType().Name} on={r.enabled} rlm={r.renderingLayerMask}");
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null) { sb.Append(" <null>"); continue; }
                    sb.Append($" | {m.name} sh={m.shader.name} q={m.renderQueue}");
                    foreach (var k in new[] { "_ZTest", "_ZTestMode", "unity_GUIZTestMode", "_Smoothness", "_Metallic" }) if (m.HasProperty(k)) sb.Append($" {k}={m.GetFloat(k)}");
                    foreach (var k in new[] { "_BaseColor", "_Color", "_EmissionColor" }) if (m.HasProperty(k)) sb.Append($" {k}={m.GetColor(k).ToString()}");
                }
                sb.Append('\n');
            }
            var pos = j.transform.position;
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                if (Vector3.Distance(l.transform.position, pos) < l.range + 1f || l.type == LightType.Directional)
                    sb.Append($"  LIGHT {Path(l.transform)} {l.type} i={l.intensity} r={l.range} d={Vector3.Distance(l.transform.position, pos):F2} mask=0x{l.cullingMask:X8} rlm={l.renderingLayerMask}\n");
            MelonLogger.Msg(sb.ToString());
        }

        private static float _trackUntil = -1f, _trackNext;
        public static void Track(float secs) { _trackUntil = Time.time + secs; _trackNext = 0f; }

        /// <summary>DemoInput op <c>track&lt;s&gt;</c>: every 0.15 s log each visible piece's height above the feet and its place in the local view.</summary>
        public static void TrackTick()
        {
            if (Time.time > _trackUntil || Time.time < _trackNext) return;
            _trackNext = Time.time + 0.15f;
            var ui = InventoryUI.instance; var cam = Camera.main;
            if (ui == null || cam == null) return;
            foreach (var oc in Camera.allCameras) if (oc.name == "OverlayCam") cam = oc;   // the pack is drawn by this one (narrower FOV)
            PlayerSync.LocalFeetAndYaw(out var feet, out _);
            var sb = new StringBuilder($"[track] t={Time.time:F2} toggled={ui.isBackpackToggled} moving={ui.isMoving} camY={cam.transform.position.y - feet.y:F2} camPitch={Mathf.DeltaAngle(0f, cam.transform.eulerAngles.x):F0} yaw={cam.transform.eulerAngles.y:F0}\n");
            var rootA = ui.inventoryBackpack.transform;
            for (int i = 0; i < rootA.childCount; i++) TrackPiece(sb, cam, feet, rootA.GetChild(i));
            if (BeltUI.instance != null) TrackPiece(sb, cam, feet, BeltUI.instance.transform);
            if (ReadableSwapper.instance != null && ReadableSwapper.instance.journalObject != null) TrackPiece(sb, cam, feet, ReadableSwapper.instance.journalObject.transform);
            MelonLogger.Msg(sb.ToString());
        }

        private static void TrackPiece(StringBuilder sb, Camera cam, Vector3 feet, Transform t)
        {
            if (!t.gameObject.activeInHierarchy) return;
            bool any = false; var b = new Bounds();
            foreach (var r in t.GetComponentsInChildren<Renderer>(false))
            {
                if (!r.enabled || r.name.StartsWith("Arms_")) continue;
                if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
            }
            if (!any) return;
            Vector3 c = b.center, e = b.extents, lo = Vector3.one * 99f, hi = Vector3.one * -99f;
            for (int k = 0; k < 8; k++)
            {
                var v = cam.WorldToViewportPoint(c + new Vector3((k & 1) == 0 ? -e.x : e.x, (k & 2) == 0 ? -e.y : e.y, (k & 4) == 0 ? -e.z : e.z));
                lo = Vector3.Min(lo, v); hi = Vector3.Max(hi, v);
            }
            var cp = cam.transform.InverseTransformPoint(c);
            sb.Append($"    {t.name}: floor={b.min.y - feet.y:F2}..{b.max.y - feet.y:F2} size={b.size.ToString("F2")} cam={cp.ToString("F2")} view x={lo.x:F2}..{hi.x:F2} y={lo.y:F2}..{hi.y:F2} z={lo.z:F2}..{hi.z:F2} scale={t.lossyScale.x:F2}\n");
        }

        /// <summary>DemoInput op <c>hands</c>: journal hand versus the peer doll's hand (metres, in each hand bone's own axes).</summary>
        public static void DumpHands()
        {
            var sb = new StringBuilder("[hands]\n");
            foreach (var t in ReadableSwapper.instance.journalObject.GetComponentsInChildren<Transform>(true))
                if (t.name == "Hand_L") HandTree(sb, t, t, 1);
            var av = PlayerSync.FindAvatar(0);
            if (av != null)
                foreach (var t in av.GetComponentsInChildren<Transform>(true))
                    if (t.name == "mixamorig:LeftHand") HandTree(sb, t, t, 1);
            MelonLogger.Msg(sb.ToString());
        }

        private static void HandTree(StringBuilder sb, Transform hand, Transform t, int d)
        {
            sb.Append(' ', d * 2).Append($"{t.name} p={(Quaternion.Inverse(hand.rotation) * (t.position - hand.position)).ToString("F4")} r={(Quaternion.Inverse(hand.rotation) * t.rotation).eulerAngles.ToString("F0")} len={(t.parent != null ? Vector3.Distance(t.position, t.parent.position) : 0f):F4} s={t.lossyScale.x:F2}\n");
            for (int i = 0; i < t.childCount; i++) HandTree(sb, hand, t.GetChild(i), d + 1);
        }

        public static void PressTab(string name)
        {
            foreach (var b in InventoryUI.instance.inventoryBackpack.GetComponentsInChildren<ActionButton>(false))
            {
                if (b == null || b.transform.parent == null || b.transform.parent.name != name + " Button") continue;
                MelonLogger.Msg($"[inv-probe] press {Path(b.transform)}");
                b.PerformAction();
                return;
            }
            MelonLogger.Warning($"[inv-probe] no active tab '{name} Button'");
        }

        private static void Ref(StringBuilder sb, Camera cam, string n, GameObject go)
        {
            sb.Append("  ").Append(n).Append(": ");
            if (go == null) { sb.Append("null\n"); return; }
            var t = go.transform;
            sb.Append($"{Path(t)} self={go.activeSelf} hier={go.activeInHierarchy} lossy={t.lossyScale:F3}");
            if (cam != null) sb.Append($" camPos={cam.transform.InverseTransformPoint(t.position).ToString("F3")} camEuler={(Quaternion.Inverse(cam.transform.rotation) * t.rotation).eulerAngles.ToString("F1")}");
            sb.Append('\n');
        }

        private static void Slots(StringBuilder sb, Camera cam, string n, Il2CppSystem.Collections.Generic.List<InventorySlot> l)
        {
            if (l == null) { sb.Append($"  slots {n}: null\n"); return; }
            sb.Append($"  slots {n}: {l.Count}\n");
            for (int i = 0; i < l.Count; i++)
            {
                var s = l[i]; if (s == null) continue;
                var mp = s.modelParent;
                sb.Append($"    [{i}] {s.name} idx={s.index} act={s.gameObject.activeInHierarchy} item={(s.item != null ? s.item.name : "-")} key={s.puzzleKeyType} rotate={s.isRotate}");
                if (cam != null) sb.Append($" camPos={cam.transform.InverseTransformPoint(s.transform.position).ToString("F3")}");
                if (mp != null) for (int c = 0; c < mp.childCount; c++) sb.Append($" model='{mp.GetChild(c).name}' on={mp.GetChild(c).gameObject.activeSelf}");
                sb.Append('\n');
            }
        }

        private static void Tree(StringBuilder sb, Transform t, int d)
        {
            sb.Append(' ', d * 2 + 2).Append(t.name).Append(t.gameObject.activeSelf ? "" : "(off)").Append(" L").Append(t.gameObject.layer).Append(" [");
            foreach (var c in t.GetComponents<Component>())
            {
                if (c == null) continue;
                string n = c.GetIl2CppType().Name;
                if (n == "Transform") continue;
                sb.Append(n);
                var mf = c.TryCast<MeshFilter>(); if (mf != null && mf.sharedMesh != null) sb.Append(':').Append(mf.sharedMesh.name);
                var r = c.TryCast<Renderer>(); if (r != null) sb.Append(r.enabled ? "" : "(dis)").Append('<').Append(r.sharedMaterial != null ? r.sharedMaterial.shader.name : "nomat").Append('>');
                sb.Append(',');
            }
            sb.Append($"] p={t.localPosition.ToString("F3")} r={t.localEulerAngles.ToString("F0")} s={t.localScale.ToString("F2")}\n");
            for (int i = 0; i < t.childCount; i++) Tree(sb, t.GetChild(i), d + 1);
        }

        internal static string Path(Transform t)
        {
            string s = t.name;
            for (var q = t.parent; q != null; q = q.parent) s = q.name + "/" + s;
            return s;
        }
    }
}
