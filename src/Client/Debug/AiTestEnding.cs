using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using UnityEngine.UI;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        /// <summary>Every cutscene manager of the level, which one the game holds as the current one, and which cameras render.</summary>
        private static Dictionary<string, object> CmdCutscenes(Args args)
        {
            string send = args.Str("send", null);   // a PLAY as from a teammate who is behind; nothing happens here
            if (send != null) Net.CoopNet.SendCutscene(0, 0, send);
            var list = new List<Dictionary<string, object>>();
            foreach (var m in SceneAll<CutsceneManager>())
            {
                var c = m.cutscenes != null && m.cutsceneIDX >= 0 && m.cutsceneIDX < m.cutscenes.Count ? m.cutscenes[m.cutsceneIDX] : null;
                var ev = new List<string>();
                if (c != null && args.Bool("events", false))
                {
                    for (int i = 0; c.objectEvents != null && i < c.objectEvents.Count; i++) { var e = c.objectEvents[i]; ev.Add($"{e.startTime:F1} object {e.targetObject?.name} on={e.setActive} now={e.targetObject?.activeSelf}"); }
                    for (int i = 0; c.materialSwapEvents != null && i < c.materialSwapEvents.Count; i++) { var e = c.materialSwapEvents[i]; ev.Add($"{e.startTime:F1} material {e.meshRenderer?.name} -> {e.material?.name}"); }
                    for (int i = 0; c.playerTalkEvents != null && i < c.playerTalkEvents.Count; i++) { var e = c.playerTalkEvents[i]; ev.Add($"{e.startTime:F1} talk"); }
                    for (int i = 0; c.fadeEvents != null && i < c.fadeEvents.Count; i++) { var e = c.fadeEvents[i]; ev.Add($"{e.startTime:F1} fade {e.UIFaderCanvasGroup?.name} {e.fadeDuration:F1} s"); }
                    ev.Add($"start delay {c.startDelay:F1}/{c.startAnimDelay:F1} sfx '{c.sfxName}'");
                }
                list.Add(new Dictionary<string, object>
                {
                    ["events"] = ev, ["name"] = m.gameObject.name, ["active"] = m.gameObject.activeInHierarchy, ["playing"] = m.IsCutscenePlaying,
                    ["duration"] = c?.duration ?? 0f, ["toMenu"] = c != null && c.isReturnToMenu, ["toLevel"] = c != null && c.isLoadLevel ? c.levelToLoad : null,
                    ["object"] = c?.cutsceneObject != null ? c.cutsceneObject.name + (c.cutsceneObject.activeInHierarchy ? " on" : " off") : null,
                });
            }
            var cur = CutsceneManager.instance;
            var cams = new List<string>();
            foreach (var c in Camera.allCameras) cams.Add(c.name);
            return new Dictionary<string, object>
            {
                ["managers"] = list, ["instance"] = cur != null ? cur.gameObject.name : null, ["cameras"] = cams, ["beats"] = Sync.CutsceneSync.BeatsSent, ["talk"] = PlayerTalk.instance?.talkGUI != null ? PlayerTalk.instance.talkGUI.alpha : -1f,
                ["cursor"] = Cursor.lockState.ToString(), ["scene"] = Sync.SceneSync.LocalScene,
            };
        }

        /// <summary>The buttons whose own click list switches a cutscene manager; press=[name] clicks one as the player does.</summary>
        private static Dictionary<string, object> CmdEndingUi(Args args)
        {
            string press = args.Str("press", null);
            var list = new List<Dictionary<string, object>>();
            Button hit = null;
            foreach (var b in SceneAll<Button>())
            {
                var ev = b.onClick;
                var calls = new List<string>(); bool cut = false;
                for (int i = 0; i < ev.GetPersistentEventCount(); i++)
                {
                    var t = ev.GetPersistentTarget(i);
                    if (t == null) { calls.Add("destroyed"); cut = true; continue; }
                    var go = t.TryCast<GameObject>();
                    if (go != null && go.GetComponentInChildren<CutsceneManager>(true) != null) cut = true;
                    calls.Add($"{t.GetIl2CppType().Name}('{t.name}').{ev.GetPersistentMethodName(i)}");
                }
                if (!cut) continue;
                if (press != null && b.name == press && b.gameObject.activeInHierarchy) hit = b;
                list.Add(new Dictionary<string, object> { ["name"] = b.name, ["root"] = b.transform.root.name, ["parent"] = b.transform.parent?.name, ["active"] = b.gameObject.activeInHierarchy, ["calls"] = calls });
            }
            if (press != null && hit == null) throw new InvalidOperationException($"no visible button '{press}'");
            hit?.onClick.Invoke();
            return new Dictionary<string, object> { ["buttons"] = list, ["pressed"] = hit != null };
        }
    }
}
