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

        /// <summary>Local player entered a scene — record it and tell the peer.</summary>
        public static void NotifyLocalScene(string sceneName)
        {
            LocalScene = sceneName;
            Net.CoopNet.SendScene(sceneName);
        }

        /// <summary>Peer reported the scene they're in.</summary>
        public static void ApplyRemoteScene(string sceneName)
        {
            RemoteScene = sceneName;
            MelonLogger.Msg($"[scene] teammate is in '{sceneName}' (we're in '{LocalScene}') — " +
                            (SameScene ? "TOGETHER" : "apart"));
        }
    }
}
