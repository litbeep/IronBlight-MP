using System;
using System.IO;
using System.Text;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace IronBlightMP.UI
{
    /// <summary>Dev probe (IBMP_UI_PROBE=1): dumps every Canvas hierarchy a few seconds after a scene loads
    /// (names, active state, rect, components, TMP text/font/size/colour, Button persistent onClick targets)
    /// to UserData\ibmp_ui_&lt;scene&gt;.txt. Used to mirror the game's own menu look.</summary>
    internal static class UiProbe
    {
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("IBMP_UI_PROBE") == "1";
        private static string _scene; private static float _at = -1f;

        public static void OnScene(string scene)
        {
            if (!Enabled) return;
            _scene = scene; _at = Time.realtimeSinceStartup + 4f;
        }

        public static void Tick()
        {
            if (!Enabled || _at < 0f || Time.realtimeSinceStartup < _at) return;
            _at = -1f;
            try { Dump(); } catch (Exception e) { MelonLogger.Error("[ui-probe] " + e); }
        }

        private static void Dump()
        {
            var sb = new StringBuilder();
            var canvases = Resources.FindObjectsOfTypeAll<Canvas>();
            foreach (var c in canvases)
            {
                if (c == null || !c.isRootCanvas || c.gameObject.scene.name == null) continue;
                sb.AppendLine($"=== Canvas '{c.name}' scene={c.gameObject.scene.name} mode={c.renderMode} sort={c.sortingOrder} active={c.gameObject.activeInHierarchy}");
                var scaler = c.GetComponent<CanvasScaler>();
                if (scaler != null) sb.AppendLine($"    scaler mode={scaler.uiScaleMode} ref={scaler.referenceResolution} match={scaler.matchWidthOrHeight}");
                Walk(c.transform, 1, sb);
            }
            string path = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, $"ibmp_ui_{_scene}.txt");
            File.WriteAllText(path, sb.ToString());
            MelonLogger.Msg($"[ui-probe] wrote {path} ({sb.Length} chars)");
        }

        private static void Walk(Transform t, int depth, StringBuilder sb)
        {
            string ind = new string(' ', depth * 2);
            var rt = t.TryCast<RectTransform>();
            string rect = rt != null ? $" pos={rt.anchoredPosition} size={rt.sizeDelta} amin={rt.anchorMin} amax={rt.anchorMax} piv={rt.pivot}" : "";
            var comps = t.GetComponents<Component>();
            var names = new StringBuilder();
            foreach (var co in comps) if (co != null && co.TryCast<Transform>() == null) names.Append(co.GetIl2CppType().Name).Append(',');
            sb.AppendLine($"{ind}- {t.name} [{(t.gameObject.activeSelf ? "on" : "OFF")}] {{{names}}}{rect}");
            var tmp = t.GetComponent<TextMeshProUGUI>();
            if (tmp != null)
                sb.AppendLine($"{ind}    TMP text='{tmp.text?.Replace("\n", "\\n")}' font='{tmp.font?.name}' size={tmp.fontSize} auto={tmp.enableAutoSizing} col={tmp.color} align={tmp.alignment} style={tmp.fontStyle} mat='{tmp.fontSharedMaterial?.name}'");
            var img = t.GetComponent<Image>();
            if (img != null) sb.AppendLine($"{ind}    Image sprite='{img.sprite?.name}' col={img.color} type={img.type}");
            var sel = t.GetComponent<Selectable>();
            if (sel != null)
            {
                var cb = sel.colors;
                sb.AppendLine($"{ind}    Selectable trans={sel.transition} normal={cb.normalColor} hi={cb.highlightedColor} press={cb.pressedColor} sel={cb.selectedColor} fade={cb.fadeDuration} nav={sel.navigation.mode}");
            }
            var btn = t.GetComponent<Button>();
            if (btn != null)
            {
                int n = btn.onClick.GetPersistentEventCount();
                for (int i = 0; i < n; i++)
                {
                    var tg = btn.onClick.GetPersistentTarget(i);
                    sb.AppendLine($"{ind}    onClick[{i}] {tg?.GetIl2CppType().Name}('{tg?.name}').{btn.onClick.GetPersistentMethodName(i)}");
                }
            }
            for (int i = 0; i < t.childCount; i++) Walk(t.GetChild(i), depth + 1, sb);
        }
    }
}
