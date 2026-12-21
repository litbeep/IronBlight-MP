using System;
using System.Collections.Generic;
using Il2CppLocalization;
using MelonLoader;
using Il2CppTMPro;
using UnityEngine;
using UnityEngine.UI;
using UObject = UnityEngine.Object;

namespace IronBlightMP.UI
{
    /// <summary>
    /// Helpers for locating, cloning, and re-wiring the game's existing uGUI/TMP widgets.
    /// </summary>
    internal static class MenuClone
    {
        public static Transform Find(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string[] parts = path.Split('/');
            string leaf = parts[parts.Length - 1];
            try
            {
                var all = Resources.FindObjectsOfTypeAll<Transform>();
                for (int i = 0; i < all.Count; i++)
                {
                    var t = all[i];
                    if (t == null || t.name != leaf) continue;
                    var go = t.gameObject;
                    if (go == null) continue;
                    string sceneName = go.scene.name;
                    if (sceneName == null) continue;

                    if (MatchesPath(t, parts))
                        return t;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[lobby-ui] Find('{path}') threw: {e.Message}");
            }
            return null;
        }

        private static bool MatchesPath(Transform leaf, string[] parts)
        {
            var cur = leaf;
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                if (cur == null) return false;
                string n = cur.name;
                if (n.StartsWith("IBMP_", StringComparison.Ordinal) || n != parts[i])
                    return false;
                cur = cur.parent;
            }
            return true;   // suffix match: the first path element need not be a scene root
        }

        public static GameObject Clone(GameObject src, Transform parent, string name)
        {
            if (src == null || parent == null) return null;
            var go = UObject.Instantiate(src, parent, false);
            go.name = name;

            try
            {
                var locTexts = go.GetComponentsInChildren<TextObject>(true);
                for (int i = 0; i < locTexts.Count; i++)
                    if (locTexts[i] != null) UObject.Destroy(locTexts[i]);
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[lobby-ui] destroy TextObject on '{name}' threw: {e.Message}");
            }

            try
            {
                var buttons = go.GetComponentsInChildren<Button>(true);
                for (int i = 0; i < buttons.Count; i++)
                    if (buttons[i] != null) buttons[i].onClick = new Button.ButtonClickedEvent();
            }
            catch (Exception e)
            {
                MelonLogger.Warning($"[lobby-ui] reset Button.onClick on '{name}' threw: {e.Message}");
            }

            return go;
        }

        public static void OnClick(Button b, Action action)
        {
            if (b == null || action == null) return;
            Action wrapped = () =>
            {
                try { action(); }
                catch (Exception e) { MelonLogger.Warning("[lobby-ui] button click threw: " + e); }
            };
            b.onClick.AddListener((UnityEngine.Events.UnityAction)wrapped);
        }

        public static TextMeshProUGUI GetTmp(Transform t)
        {
            if (t == null) return null;
            var tmp = t.GetComponent<TextMeshProUGUI>();
            if (tmp != null) return tmp;
            return t.GetComponentInChildren<TextMeshProUGUI>(true);
        }

        public static void SetText(Transform t, string s)
        {
            var tmp = GetTmp(t);
            if (tmp != null) tmp.text = s ?? "";
        }

        public static void SetAlpha(Transform t, float alpha)
        {
            var tmp = GetTmp(t);
            if (tmp == null) return;
            Color c = tmp.color;
            c.a = alpha;
            tmp.color = c;
        }

        public static void SetInteractable(Button b, bool on)
        {
            if (b == null) return;
            b.interactable = on;
            SetAlpha(b.transform, on ? 1f : 0.35f);
        }
    }
}
