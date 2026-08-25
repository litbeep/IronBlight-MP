using Il2Cpp;
using MelonLoader;

// Scene / co-location awareness (docs/coop-sync-design.md §3). Each instance broadcasts which scene
// it's in (PlayerScene packet on every scene load); `SameScene` tells us whether the two players
// are currently together.
//
// This is FOUNDATION, not the final policy. Iron Blight is a linear, cutscene-driven campaign, so
// players are meant to stay together — the intended behavior is that when one crosses into the next
// level, the other FOLLOWS (see the "follow" work built on top of this). Even so, the two players
// are transiently in different scenes during ANY transition, so we must gate cross-scene sync.
// `SameScene` gates (a safety net during the transition window, and while follow catches up):
//   - remote-player avatars (PlayerSync): only shown when together
//   - enemy mirroring (EnemySync, client): only mirror the host's enemies when in the host's scene
//   - client NPC-AI suppression (EnemySync): a client not co-located runs its own local enemy AI

namespace IronBlightMP.Sync
{
    internal static class SceneSync
    {
        /// <summary>The scene this instance is currently in.</summary>
        public static string LocalScene { get; private set; }

        /// <summary>The scene the remote peer last reported being in.</summary>
        public static string RemoteScene { get; private set; }

        /// <summary>True when both players are in the same (non-empty) scene.</summary>
        public static bool SameScene =>
            !string.IsNullOrEmpty(LocalScene) && LocalScene == RemoteScene;

        /// <summary>True only when we KNOW the players are in different scenes. Unknown (peer's
        /// scene not received yet, e.g. during the connect window) counts as together, so we don't
        /// wrongly hide the avatar before the scene exchange completes.</summary>
        public static bool Apart =>
            !string.IsNullOrEmpty(LocalScene) && !string.IsNullOrEmpty(RemoteScene) && LocalScene != RemoteScene;

        /// <summary>Connection established — (re)send our scene, since the on-load broadcast may have
        /// happened before the peer was connected (client joins with a delay).</summary>
        public static void OnConnected()
        {
            if (!string.IsNullOrEmpty(LocalScene)) Net.CoopNet.SendScene(LocalScene);
        }

        // True while a follow-load is in flight (prevents re-triggering until we arrive).
        private static bool _following;

        /// <summary>Local player entered a scene — record it and tell the peer.</summary>
        public static void NotifyLocalScene(string sceneName)
        {
            LocalScene = sceneName;
            _following = false; // we've arrived somewhere; clear any in-flight follow
            Net.CoopNet.SendScene(sceneName);
        }

        /// <summary>Peer reported the scene they're in.</summary>
        public static void ApplyRemoteScene(string sceneName)
        {
            RemoteScene = sceneName;
            MelonLogger.Msg($"[scene] teammate is in '{sceneName}' (we're in '{LocalScene}') — " +
                            (SameScene ? "TOGETHER" : "apart"));
            MaybeFollow();
        }

        // Stay together: if the teammate moved to a DIFFERENT gameplay level (a cutscene advanced
        // them), follow them into it via the game's own load path so neither gets left behind.
        // The follower converges to the leader's scene, so this doesn't ping-pong in linear play.
        private static void MaybeFollow()
        {
            if (_following) return;
            if (string.IsNullOrEmpty(RemoteScene) || RemoteScene == LocalScene) return;
            if (!IsGameplayScene(RemoteScene)) return;   // never follow into the menu
            if (!IsGameplayScene(LocalScene)) return;    // we're at menu/loading — don't yank us

            _following = true;
            MelonLogger.Msg($"[scene] following teammate into '{RemoteScene}' (from '{LocalScene}')");
            try
            {
                var mm = MainMenu.instance;
                if (mm != null) mm.OnLoadLevel(RemoteScene);
                else { _following = false; MelonLogger.Warning("[scene] no MainMenu.instance — can't follow"); }
            }
            catch (System.Exception e) { _following = false; MelonLogger.Warning("[scene] follow-load threw: " + e.Message); }
        }

        private static bool IsGameplayScene(string s) =>
            !string.IsNullOrEmpty(s) && s != "MainMenu";
    }
}
