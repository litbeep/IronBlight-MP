using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace IronBlightMP.Debugging
{
    /// <summary>Bench commands for the map.</summary>
    internal static unsafe partial class AiTest
    {
        private static string MapPath(Transform t)
        {
            string s = "";
            for (int i = 0; t != null && i < 12; i++, t = t.parent) s = "/" + t.name + s;
            return s;
        }

        // mapinfo: how the level's map is built: floors, cameras that draw it, the icons on it
        private static Dictionary<string, object> CmdMapInfo(Args args)
        {
            var res = new Dictionary<string, object>();
            var floors = new List<object>();
            var mm = MapManager.instance;
            if (mm != null && mm.mapObjects != null)
                foreach (var go in mm.mapObjects)
                {
                    if (go == null) continue;
                    var rows = new List<object>();
                    foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                        if (rows.Count < 6) rows.Add($"{r.name} layer={r.gameObject.layer} on={r.enabled && r.gameObject.activeInHierarchy} c={r.bounds.center} s={r.bounds.size} order={r.sortingLayerID}/{r.sortingOrder} mat={(r.sharedMaterial != null ? r.sharedMaterial.name : "-")}");
                    floors.Add(new Dictionary<string, object> { ["path"] = MapPath(go.transform), ["on"] = go.activeSelf, ["pos"] = go.transform.position.ToString(), ["parts"] = rows });
                }
            res["floors"] = floors;
            var cams = new List<object>();
            foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
                if (c != null && c.gameObject.scene.IsValid())
                    cams.Add($"{MapPath(c.transform)} on={c.isActiveAndEnabled} pos={c.transform.position} rot={c.transform.eulerAngles} ortho={c.orthographic}/{c.orthographicSize} aspect={c.aspect} depth={c.depth} near={c.nearClipPlane} far={c.farClipPlane} mask={c.cullingMask:x8} rt={(c.targetTexture != null ? c.targetTexture.name + " " + c.targetTexture.width : "-")}");
            res["cameras"] = cams;
            var icons = new List<object>();
            foreach (var i in Resources.FindObjectsOfTypeAll<MapIcon>())
            {
                if (i == null || !i.gameObject.scene.IsValid()) continue;
                var inst = i.iconInstance;
                var rows = new List<object>();
                if (inst != null) foreach (var r in inst.GetComponentsInChildren<Component>(true)) rows.Add($"{r.gameObject.name}:{r.GetIl2CppType().Name} layer={r.gameObject.layer}");
                if (inst != null) foreach (var r in inst.GetComponentsInChildren<Renderer>(true)) rows.Add($"b={r.bounds.center}/{r.bounds.size} mat={r.sharedMaterial?.name} shader={r.sharedMaterial?.shader?.name} q={r.sharedMaterial?.renderQueue} order={r.sortingLayerID}/{r.sortingOrder} color={r.TryCast<SpriteRenderer>()?.color} sprite={r.TryCast<SpriteRenderer>()?.sprite?.name}");
                icons.Add(new Dictionary<string, object>
                {
                    ["path"] = MapPath(i.transform), ["player"] = i.isPlayer, ["prefab"] = i.iconPrefab != null ? i.iconPrefab.name : null, ["offset"] = i.offset.ToString(),
                    ["rotates"] = i.isRotateIcon, ["hideOff"] = i.hideOnDisable, ["on"] = i.isActiveAndEnabled, ["at"] = i.transform.position.ToString(),
                    ["icon"] = inst != null ? MapPath(inst.transform) : null, ["iconOn"] = inst != null && inst.activeInHierarchy,
                    ["iconAt"] = inst != null ? inst.transform.position.ToString() : null, ["iconRot"] = inst != null ? inst.transform.eulerAngles.ToString() : null,
                    ["iconScale"] = inst != null ? inst.transform.lossyScale.ToString() : null, ["parts"] = rows,
                });
            }
            res["icons"] = icons;
            var tints = new HashSet<string>();   // what the level can put on its map
            foreach (var i in Resources.FindObjectsOfTypeAll<MapIcon>())
                if (i != null && i.iconPrefab != null)
                    foreach (var r in i.iconPrefab.GetComponentsInChildren<SpriteRenderer>(true))
                        tints.Add($"{i.iconPrefab.name}|{(r.sprite != null ? r.sprite.name : "-")}|{r.color.r:0.###},{r.color.g:0.###},{r.color.b:0.###},{r.color.a:0.###}");
            res["tints"] = new List<string>(tints);
            var w = WorldMap.instance;
            if (w != null) res["worldMap"] = $"map={(w.worldMap != null ? MapPath(w.worldMap) : null)} active={w.isActive} overall={(w.OveralMap != null ? MapPath(w.OveralMap.transform) + " on=" + w.OveralMap.activeSelf : null)}";
            return res;
        }
    }
}
