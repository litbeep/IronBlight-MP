using HarmonyLib;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

// Co-op player death → DOWNED state (docs/coop-sync-design.md §9). Vanilla death runs Player.Die()
// which boots the player to the main menu — fatal to a co-op session. Instead we intercept Die()
// and put the player in an incapacitated "downed" state (alive but can't move), so a teammate can
// revive them. No menu boot.
//
// Slice 1: local interception only (die → downed, debug self-revive). Syncing the downed state to
// the other player and a real revive interaction come next.

namespace IronBlightMP.Sync
{
    internal static class DownedState
    {
        /// <summary>True while the LOCAL player is downed (incapacitated, awaiting revive).</summary>
        public static bool IsDowned { get; private set; }

        // Health the downed player is held at — positive so IsDead stays false and nothing
        // re-triggers the death flow.
        private const float DownedHealth = 1f;

        public static void EnterDowned()
        {
            var p = Player.instance;
            if (p == null) return;

            IsDowned = true;
            p.health = DownedHealth;

            var pm = PlayerMovement.instance;
            if (pm != null) pm.canMove = false;

            MelonLogger.Msg("[downed] local player DOWNED (incapacitated — awaiting revive)");
            ReviveSystem.NotifyLocalDowned(true); // let the teammate see + revive us

            // If the teammate is already down, the whole party is down → game over.
            if (ReviveSystem.RemoteDowned) TriggerGameOver();
        }

        public static void Revive()
        {
            var p = Player.instance;
            if (p == null || !IsDowned) return;

            IsDowned = false;
            p.health = p.baseHealth > 0f ? p.baseHealth : 100f;

            var pm = PlayerMovement.instance;
            if (pm != null) pm.canMove = true;

            MelonLogger.Msg($"[downed] local player REVIVED (health {p.health})");
            ReviveSystem.NotifyLocalDowned(false); // clear our downed state on the teammate's side
        }

        // ---- Both-down game over: fade to black, then revert to the last autosave ----

        private static bool _gameOver;
        private static float _fadeAlpha;
        private static bool _reloadTriggered;
        private const float FadeSeconds = 1.5f;

        public static void TriggerGameOver()
        {
            if (_gameOver) return;
            _gameOver = true;
            MelonLogger.Msg("[downed] BOTH players down — game over, reverting to last autosave…");
        }

        /// <summary>Drive the fade + trigger the reload once black. Call every frame.</summary>
        public static void Tick()
        {
            if (!_gameOver) return;
            _fadeAlpha = Mathf.Min(1f, _fadeAlpha + Time.unscaledDeltaTime / FadeSeconds);
            if (_fadeAlpha >= 1f && !_reloadTriggered)
            {
                _reloadTriggered = true;
                // Save sync: ONLY the host decides the outcome. A client just keeps its fade up until the
                // host's LoadBegin (reload) or GameOver (Iron Man) arrives.
                if (!SaveSync.Disabled && Net.CoopNet.IsClient)
                {
                    MelonLogger.Msg("[downed] [save-sync] both down — waiting for the HOST to decide (reload / game over)");
                    return;
                }
                if (!SaveSync.Disabled && SaveSync.IsIronMan())
                {
                    MelonLogger.Msg("[downed] [save-sync] Iron Man — both down is final: GameOver, no reload");
                    SaveSync.HostGameOver();
                    return;
                }
                try
                {
                    var menu = MainMenu.instance;
                    if (menu != null) menu.OnContinue(false); // reload the latest save
                    else MelonLogger.Warning("[downed] no MainMenu.instance — can't reload save");
                }
                catch (System.Exception e) { MelonLogger.Warning("[downed] reload threw: " + e.Message); }
            }
        }

        /// <summary>Draw the black fade overlay. Call from OnGUI.</summary>
        public static void OnGUI()
        {
            if (_fadeAlpha <= 0f) return;
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, _fadeAlpha);
            GUI.DrawTexture(new UnityEngine.Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = prev;
        }

        /// <summary>Reset all death state on a scene (re)load — the reloaded save is a clean slate.</summary>
        public static void ResetOnSceneLoad()
        {
            IsDowned = false;
            _gameOver = false;
            _fadeAlpha = 0f;
            _reloadTriggered = false;
            ReviveSystem.Reset();
        }
    }

    // Intercept death: in co-op, never run vanilla Die() (which boots to the menu) — go downed.
    [HarmonyPatch(typeof(Player), nameof(Player.Die))]
    internal static class Player_Die_Downed
    {
        private static bool Prefix()
        {
            if (!Net.CoopNet.IsHost && !Net.CoopNet.IsClient) return true; // singleplayer: vanilla death
            DownedState.EnterDowned();
            return false; // skip vanilla death/menu boot
        }
    }
}
