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

        // DISABLED on Iron Blight 1.01. Cutscene sync crashes networked co-op: replaying a received
        // cutscene calls `CutsceneManager.PlayCutscene(false)` from managed code, and invoking that
        // bool-argument il2cpp method boxes the arg through il2cpp_runtime_invoke, which access-violates
        // on 1.01 (the same detour/marshaling fragility that makes several methods unpatchable). Verified
        // by env-unpatch: removing these two patches makes two-instance co-op stable.
        // Impact while disabled: cutscenes are NOT shared — each player triggers their own; a teammate
        // isn't pulled into a story cutscene the other started. SceneSync still keeps players co-located.
        // TODO(coop-cutscene): re-home onto a marshaling-safe path (e.g. drive the peer's cutscene via a
        // no-arg entrypoint, or set cutsceneIDX + call a parameterless play).
        /*
        // action: 0 = play, 1 = stop.
        [HarmonyPatch(typeof(CutsceneManager), nameof(CutsceneManager.PlayCutscene))]
        private static class PlayCutscene_Broadcast
        {
            private static void Prefix(CutsceneManager __instance)
            {
                if (Suppress) return;
                CoopNet.SendCutscene(0, __instance.cutsceneIDX); // which cutscene (index into the list)
                MelonLogger.Msg($"[cut] local cutscene PLAY idx={__instance.cutsceneIDX} → broadcast");
            }
        }

        // StopCurrentCutscene is the canonical terminate — a real skip AND a natural end both route
        // through it. We broadcast the stop from HERE only. We deliberately do NOT broadcast from
        // StopCutscene(): that fires when a player opens the pause menu (Escape), which merely pauses
        // the cutscene locally — treating it as a stop would hard-skip the other player while the
        // pauser is only sitting in their menu.
        [HarmonyPatch(typeof(CutsceneManager), "StopCurrentCutscene")]
        private static class StopCurrentCutscene_Broadcast
        {
            private static void Prefix()
            {
                if (Suppress) return;
                CoopNet.SendCutscene(1, 0);
                MelonLogger.Msg("[cut] local cutscene StopCurrentCutscene → broadcast");
            }
        }
        */

        public static void ApplyRemote(byte action, int idx)
        {
            // The game doesn't reliably set the static CutsceneManager.instance, so find the scene's
            // manager directly (there's one per scene, and players are kept co-located).
            var mgr = CutsceneManager.instance;
            if (mgr == null) mgr = UnityEngine.Object.FindObjectOfType<CutsceneManager>();
            // No active manager = an interaction-spawned cutscene the peer never triggered (e.g. the
            // car). Those don't replay — known limitation; just ignore.
            if (mgr == null) return;
            Suppress = true;
            try
            {
                if (action == 0)
                {
                    if (!mgr.IsCutscenePlaying)
                    {
                        mgr.cutsceneIDX = idx;     // select the SAME cutscene the teammate played
                        mgr.PlayCutscene(false);
                        MelonLogger.Msg($"[cut] played idx={idx} (teammate started it)");
                    }
                }
                else
                {
                    // Mirror the teammate's canonical terminate (skip or natural end). This is the
                    // same call their StopCurrentCutscene made, so both sides end identically.
                    if (mgr.IsCutscenePlaying)
                    {
                        MelonLogger.Msg("[cut] stopping/skipping cutscene (teammate skipped/ended)");
                        try { mgr.StopCurrentCutscene(true); } catch (System.Exception e) { MelonLogger.Warning("[cut] StopCurrentCutscene threw: " + e.Message); }
                    }
                }
            }
            catch (System.Exception e) { MelonLogger.Warning("[cut] apply threw: " + e.Message); }
            finally { Suppress = false; }
        }
    }
}
