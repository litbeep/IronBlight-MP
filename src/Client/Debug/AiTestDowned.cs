using System.Collections.Generic;
using System.Text;
using Il2Cpp;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace IronBlightMP.Debugging
{
    internal static partial class AiTest
    {
        private static Dictionary<string, object> CmdDownedProbe(Args args)
        {
            if (args.Bool("use", false)) Interaction.instance.isUsing = true;   // all the game's use-key handler does; injected keys do not reach it
            if (args.Bool("state", false)) return DownedProbeState();
            var sb = new StringBuilder("[downed-probe]\n");
            var p = Player.instance;
            void Tree(Transform t, int d)
            {
                if (t == null || d > 5) return;
                sb.Append(' ', d * 2).Append($"{t.name} on={t.gameObject.activeSelf} L{t.gameObject.layer} lp={t.localPosition.ToString("F3")} le={t.localEulerAngles.ToString("F0")} ls={t.localScale.ToString("F3")} |");
                foreach (var c in t.GetComponents<Component>())
                {
                    if (c == null || c.TryCast<Transform>() != null) continue;
                    sb.Append(' ').Append(c.GetIl2CppType().Name);
                    var r = c.TryCast<Renderer>();
                    if (r != null && r.sharedMaterial != null) sb.Append($"[{r.sharedMaterial.name} sh={r.sharedMaterial.shader.name} q={r.sharedMaterial.renderQueue} size={r.bounds.size.ToString("F3")} rlm={r.renderingLayerMask}]");
                    var s = c.TryCast<SpriteRenderer>();
                    if (s != null && s.sprite != null) sb.Append($"[sprite {s.sprite.name} rect={s.sprite.rect.ToString()} tex={s.sprite.texture.name} {s.sprite.texture.width}x{s.sprite.texture.height} ppu={s.sprite.pixelsPerUnit} piv={s.sprite.pivot.ToString()} packed={s.sprite.packed} col={s.color.ToString()} order={s.sortingOrder}]");
                    var tm = c.TryCast<Il2CppTMPro.TMP_Text>();
                    if (tm != null) sb.Append($"[tmp '{tm.text}' font={tm.font?.name} size={tm.fontSize} col={tm.color.ToString()} mat={tm.fontSharedMaterial?.name} sh={tm.fontSharedMaterial?.shader?.name}]");
                }
                sb.Append('\n');
                for (int i = 0; i < t.childCount; i++) Tree(t.GetChild(i), d + 1);
            }
            foreach (var (n, s) in new[] { ("healthIndicator", p.healthIndicator), ("backpackHealthRenderer", p.backpackHealthRenderer) })
            {
                if (s == null) { sb.Append(n + " null\n"); continue; }
                sb.Append($"== {n}: "); for (var t = s.transform; t != null; t = t.parent) sb.Append(t.name).Append(" < "); sb.Append('\n');
                Tree(s.transform.parent, 0);
                var m = s.sharedMaterial;
                foreach (var k in new[] { "_Color", "_BaseColor", "_EmissionColor" }) if (m != null && m.HasProperty(k)) sb.Append($"  {k}={m.GetColor(k).ToString()}");
                sb.Append('\n');
            }
            var it = Interaction.instance;
            sb.Append("== iconFollow\n"); Tree(it.iconFollow, 0);
            sb.Append("== useIcon\n"); Tree(it.useIcon, 0);
            sb.Append("== itemName\n"); Tree(it.itemName != null ? it.itemName.transform : null, 0);
            void Decal(string src, GameObject g)
            {
                if (g == null) return;
                sb.Append($"== decal {src} {g.name}\n"); Tree(g.transform, 1);
                foreach (var d in g.GetComponentsInChildren<DecalProjector>(true))
                    sb.Append($"    proj mat={d.material?.name} sh={d.material?.shader?.name} size={d.size.ToString("F2")} pivot={d.pivot.ToString("F2")} fade={d.fadeFactor} dist={d.drawDistance} fs={d.fadeScale} a0={d.startAngleFade} a1={d.endAngleFade} uvs={d.uvScale.ToString()} uvb={d.uvBias.ToString()} rlm={(uint)d.renderingLayerMask} mode={d.scaleMode}\n");
            }
            var ph = PrefabHandler.instance;
            if (ph != null) { if (ph.bloodDecalList != null) foreach (var g in ph.bloodDecalList) Decal("ph", g); if (ph.fleshHole != null) Decal("hole", ph.fleshHole.gameObject); }
            var seen = new HashSet<string>();
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GunHandler>()))
            {
                var g = o.TryCast<GunHandler>(); if (g == null) continue;
                for (int i = 0; g.wallBlooddDecals != null && i < g.wallBlooddDecals.Count; i++) if (g.wallBlooddDecals[i] != null && seen.Add(g.wallBlooddDecals[i].name)) Decal("wall", g.wallBlooddDecals[i]);
                foreach (var f in new[] { g.fleshDecal, g.fleshDecalMeaty }) if (f != null && seen.Add(f.name)) Decal("flesh", f);
            }
            foreach (var m in new[] { p.normalMaterial, p.lessBloodyMaterial, p.bloodyMaterial }) if (m != null) sb.Append($"arm {m.name} sh={m.shader.name} tex={m.mainTexture?.name}\n");
            MelonLoader.MelonLogger.Msg(sb.ToString());
            var res = DownedProbeState();
            res["chars"] = sb.Length;
            return res;
        }

        private static Dictionary<string, object> DownedProbeState()
        {
            var p = Player.instance;
            var pm = PlayerMovement.instance;
            var it = Interaction.instance;
            var res = new Dictionary<string, object> { ["isDowned"] = Sync.DownedState.IsDowned };
            if (pm != null)
            {
                res["canMove"] = pm.canMove;
                res["isCrouch"] = pm.isCrouch;
                res["height"] = pm.playerController != null ? pm.playerController.height : (float?)null;
            }
            if (p != null && Camera.main != null)
            {
                Sync.PlayerSync.LocalFeetAndYaw(out Vector3 feet, out _);
                res["cameraY"] = Camera.main.transform.position.y - feet.y;
            }
            if (it != null)
            {
                res["aim"] = it.interactGO != null ? it.interactGO.name : null;
                res["prompt"] = it.iconFollow != null && it.iconFollow.gameObject.activeSelf;
                res["noScan"] = it.isNoScan;
            }
            res["backpack"] = InventoryUI.instance != null && InventoryUI.instance.isBackpackToggled;
            res["map"] = WorldMap.instance != null && WorldMap.instance.isActive;
            var rs = ReadableSwapper.instance;
            res["journal"] = rs != null && rs.journalObject != null && rs.journalObject.activeSelf;
            res["belt"] = BeltUI.instance != null && BeltUI.instance.isToggled;
            res["weapon"] = p != null ? Sync.DownedState.ActiveGun(p)?.gameObject.name : null;
            res["doll"] = Sync.PlayerSync.DownedDollBench();
            res["meter"] = UI.ReviveMeter.Bench();
            res["screen"] = UI.DownedScreen.Bench();
            return res;
        }
    }
}
