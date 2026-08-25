using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Cutscene sync (docs/coop-sync-design.md §11): shared story beats. When one player's cutscene
// plays, the other plays it too; when one stops/skips, the other stops too — so nobody is left
// watching (or left behind) in the linear campaign.
//
// There's ONE CutsceneManager per scene (a singleton, no GUID), and we keep players co-located, so
// no cutscene id is needed — we just replicate play/stop on the peer's CutsceneManager.instance.
// A skip and a natural end both route through StopCurrentCutscene, so broadcasting "stop" covers
// both. Any level transition at a cutscene's end is additionally caught by the follow logic
// ([[SceneSync]]).

namespace IronBlightMP.Sync
{
    internal static class CutsceneSync
    {
        // True while replaying a received play/stop, so our own patches don't rebroadcast it.
        internal static bool Suppress;

        // action: 0 = play, 1 = stop.
        [HarmonyPatch(typeof(CutsceneManager), nameof(CutsceneManager.PlayCutscene))]
        private static class PlayCutscene_Broadcast
        {
            private static void Postfix(CutsceneManager __instance)
            {
                if (Suppress) return;
                CoopNet.SendCutscene(0, __instance.cutsceneIDX); // which cutscene (index into the list)
                MelonLogger.Msg($"[cut] local cutscene PLAY idx={__instance.cutsceneIDX} → broadcast");
            }
        }

        [HarmonyPatch(typeof(CutsceneManager), "StopCurrentCutscene")]
        private static class StopCutscene_Broadcast
        {
            private static void Postfix()
            {
                if (Suppress) return;
                CoopNet.SendCutscene(1, 0);
                MelonLogger.Msg("[cut] local cutscene STOP → broadcast");
            }
        }

        public static void ApplyRemote(byte action, int idx)
        {
            // The game doesn't reliably set the static CutsceneManager.instance, so find the scene's
            // manager directly (there's one per scene, and players are kept co-located).
            var mgr = CutsceneManager.instance;
            if (mgr == null) mgr = UnityEngine.Object.FindObjectOfType<CutsceneManager>();
            if (mgr == null) { MelonLogger.Warning($"[cut] apply action={action} idx={idx} — no CutsceneManager in scene"); return; }
            Suppress = true;
            try
            {
                if (action == 0)
                {
                    MelonLogger.Msg($"[cut] apply PLAY idx={idx} — mgr='{mgr.name}' playing={mgr.IsCutscenePlaying} listCount={(mgr.cutscenes != null ? mgr.cutscenes.Count : -1)}");
                    if (!mgr.IsCutscenePlaying)
                    {
                        mgr.cutsceneIDX = idx;     // select the SAME cutscene the teammate played
                        mgr.PlayCutscene(false);
                        MelonLogger.Msg($"[cut] played idx={idx} (teammate started it)");
                    }
                }
                else
                {
                    if (mgr.IsCutscenePlaying) { mgr.StopCutscene(); MelonLogger.Msg("[cut] stopped (teammate skipped/ended)"); }
                }
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] apply threw: " + e.Message); }
            finally { Suppress = false; }
        }
    }
}
