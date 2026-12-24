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

        /// <summary>True when both players are in the same (non-empty) scene AND the same campaign's world
        /// (a different campaign's world with an equal scene name is "apart").</summary>
        public static bool SameScene =>
            !string.IsNullOrEmpty(LocalScene) && LocalScene == RemoteScene && SaveSync.CampaignMatch;

        /// <summary>True only when we KNOW the players are in different scenes, or in different campaigns' worlds
        /// (the same scene name in another campaign is another world). Unknown (peer's
        /// scene not received yet, e.g. during the connect window) counts as together, so we don't
        /// wrongly hide the avatar before the scene exchange completes.</summary>
        public static bool Apart =>
            !string.IsNullOrEmpty(LocalScene) && ((!string.IsNullOrEmpty(RemoteScene) && LocalScene != RemoteScene) || !SaveSync.CampaignMatch);

        /// <summary>Connection established — (re)send our scene, since the on-load broadcast may have
        /// happened before the peer was connected (client joins with a delay).</summary>
        public static void OnConnected(int peerId = -1)
        {
            if (Net.CoopNet.IsHost)
            {
                if (peerId >= 0) { _ackedSeq[peerId] = 0; HostSendSceneTo(peerId); }   // fresh connection: its LevelLoadBegin counter restarts
                return;
            }
            _ownLoadSeq = 0;                              // client: new connection, our counter restarts (host reset its record)
            if (!string.IsNullOrEmpty(LocalScene)) Net.CoopNet.SendScene(LocalScene);
        }

        // ---- Host authority (docs/sync-gotchas.md "Scenes & cutscenes") ------------------------------
        // The host's scene is the truth. A client only moves the host through an in-game transition: its own
        // level load that starts FROM the host's current scene. Everything else is refused and the client is
        // pulled back with the host's authoritative PlayerScene (also sent as a 3 s heartbeat).
        // seq/ack: the client numbers each LevelLoadBegin it sends; the host acks the last one it processed
        // per peer in every PlayerScene to that peer. A client ignores host reports with ack < its own seq
        // (the host had not seen its latest transition yet -> that report is stale).
        private static int _ownLoadSeq; private static string _ownLoadScene;                  // client
        private static readonly System.Collections.Generic.Dictionary<int, int> _ackedSeq = new(); // host: peerId -> last seq
        private static readonly System.Collections.Generic.List<int> _peerScratch = new();
        private static int _acceptedPeer = -1; private static string _acceptedScene; private static float _acceptedAt;
        private static float _nextBeat;
        private const float HeartbeatSeconds = 3f;

        // The scene the host wants everybody in: the one it is loading into, else the one it is in.
        private static string HostTarget => LoadingLocally ? _loadingInto : LocalScene;

        private static void HostSendSceneTo(int peerId)
        {
            string t = HostTarget;
            if (string.IsNullOrEmpty(t)) return;
            _ackedSeq.TryGetValue(peerId, out int ack);
            Net.CoopNet.SendSceneTo(peerId, t, ack);
        }

        private static void HostSendSceneAll()
        {
            Net.CoopNet.GetClientPeerIds(_peerScratch);
            foreach (int id in _peerScratch) HostSendSceneTo(id);
        }

        /// <summary>Per-frame tick: the host re-announces its authoritative scene every 3 s so a client that
        /// missed a packet, sat out the follow breaker, or wandered off is pulled back.</summary>
        public static void Tick()
        {
            if (!Net.CoopNet.IsHost || !Net.CoopNet.HasPeer) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextBeat) return;
            _nextBeat = now + HeartbeatSeconds;
            if (SaveSync.Loading) return;                       // a coordinated save-load decides where everybody is
            if (!IsGameplayScene(HostTarget)) return;           // lobby / menu: the lobby-return logic owns that
            HostSendSceneAll();
        }

        // True while a follow-load is in flight (prevents re-triggering until we arrive).
        private static bool _following;

        /// <summary>Local player entered a scene — record it and tell the peer.</summary>
        public static void NotifyLocalScene(string sceneName)
        {
            if (Net.CoopNet.IsHost && LocalScene != sceneName) VisualHistory.Clear();   // decals belong to the scene they were made in
            LocalScene = sceneName;
            _following = false; // we've arrived somewhere; clear any in-flight follow
            _loadingInto = null;
            if (Net.CoopNet.IsHost) HostSendSceneAll(); else Net.CoopNet.SendScene(sceneName);
            MaybeFollow(); // teammate may have moved on while we were loading
        }

        // ---- Simultaneous level change -------------------------------------------------------------
        // PlayerScene is only sent once a load FINISHES, so following on it starts the teammate's load a
        // whole load-time late. Instead we announce the START of every level load (prefix on the game's
        // load entry points below) and the teammate begins the same load immediately. PlayerScene stays
        // as the fallback (missed packet, late join).
        private static string _lastAnnounced; private static float _lastAnnouncedAt;
        private static string _loadingInto; private static float _loadingSince;
        // A teammate scene report older than our own latest level-load start is STALE: it describes where
        // they were before the transition. Acting on it after we arrive sent us straight back (ping-pong).
        private static float _remoteAt = -1f, _lastLocalLoadAt = -1f;
        // Circuit breaker: never follow more than MaxFollows times in FollowWindow seconds.
        private const int MaxFollows = 3; private const float FollowWindow = 30f;
        private static readonly System.Collections.Generic.Queue<float> _followTimes = new();
        private static float _breakerUntil;
        internal static bool LoadingLocally =>
            _loadingInto != null && UnityEngine.Time.realtimeSinceStartup - _loadingSince < 60f;

        /// <summary>The local game is starting to load <paramref name="scene"/> (called from the load prefixes).</summary>
        internal static void OnLocalLevelLoadStart(string scene, string via)
        {
            // Remember we're mid-load (for ANY reason: own, follow, save-load) so a teammate who finishes
            // first and reports the same scene doesn't make us start a second load of it.
            _loadingInto = scene; _loadingSince = UnityEngine.Time.realtimeSinceStartup;
            _lastLocalLoadAt = _loadingSince;
            if (IsGameplayScene(scene)) PlaytimeSync.OnLevelLoadStart(scene);   // before the announcement below
            if (!IsGameplayScene(scene)) return;
            if (SaveSync.Loading) return;            // a coordinated save-load has its own protocol (LoadBegin)
            CutsceneSync.OnLevelChange();
            if (_following) return;                  // we're the follower: don't echo the leader's load back
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (scene == _lastAnnounced && now - _lastAnnouncedAt < 3f) return; // OnLoadLevel → LoadSceneAsync dedupe
            _lastAnnounced = scene; _lastAnnouncedAt = now;
            bool host = Net.CoopNet.IsHost;
            // Host following a client's accepted transition: the origin is already loading it, skip it.
            int except = host && _acceptedPeer >= 0 && _acceptedScene == scene && now - _acceptedAt < 10f ? _acceptedPeer : -1;
            int seq = 0;
            if (!host) { seq = ++_ownLoadSeq; _ownLoadScene = scene; }
            MelonLogger.Msg($"[scene] local level load START '{scene}' from '{LocalScene}' (via {via}, seq {seq}) -> telling teammate");
            Net.CoopNet.SendLevelLoadBegin(scene, LocalScene, seq, except);
        }

        /// <summary>Teammate just STARTED loading a level. Host: a client's load = a transition request (accept
        /// only from the host's own scene). Client: the host's load = start the same load now.</summary>
        public static void ApplyRemoteLevelLoad(string scene, string from, int seq, int peerId)
        {
            if (Net.CoopNet.IsHost) { HostHandleClientLoad(scene, from, seq, peerId); return; }
            MelonLogger.Msg($"[scene] teammate STARTED loading '{scene}' (we're in '{LocalScene}')");
            if (_following || SaveSync.Loading) return;
            if (scene == LocalScene || !IsGameplayScene(scene) || !IsGameplayScene(LocalScene)) return;
            // Already loading this very scene (own load, or the host re-announcing our accepted transition).
            if (LoadingLocally && _loadingInto == scene) return;
            // Our own load into the same scene may already be under way (e.g. both reached a cutscene's
            // end-of-cutscene level load): then there's nothing to do.
            if (scene == _lastAnnounced && UnityEngine.Time.realtimeSinceStartup - _lastAnnouncedAt < 10f) return;
            RemoteScene = scene;
            _remoteAt = UnityEngine.Time.realtimeSinceStartup;
            MaybeFollow();
        }

        private static void HostHandleClientLoad(string scene, string from, int seq, int peerId)
        {
            _ackedSeq[peerId] = seq;
            string reason = null;
            if (DebugNoFollow) reason = "host has follow disabled (bench nofollow)";
            else if (!IsGameplayScene(LocalScene)) reason = $"host is not in a gameplay scene ('{LocalScene}')";
            else if (LoadingLocally) reason = $"host is loading '{_loadingInto}'";
            else if (SaveSync.Loading || SaveSync.LoadInFlight) reason = "host is in a coordinated save-load";
            else if (!SaveSync.CampaignMatch) reason = "client is in another campaign's world";
            else if (from != LocalScene) reason = $"client started from '{from}', host is in '{LocalScene}'";
            else if (!IsGameplayScene(scene)) reason = "target is not a gameplay scene";
            else if (scene == LocalScene) reason = "target is the host's own scene";
            if (reason != null)
            {
                MelonLogger.Msg($"[scene] client load '{from}' -> '{scene}' REFUSED ({reason}); pulling client back to '{HostTarget}'");
                HostSendSceneTo(peerId);
                return;
            }
            MelonLogger.Msg($"[scene] client transition '{from}' -> '{scene}' accepted; host follows");
            _acceptedPeer = peerId; _acceptedScene = scene; _acceptedAt = UnityEngine.Time.realtimeSinceStartup;
            DoFollow(scene, LocalScene);
            if (_loadingInto == scene) HostSendSceneTo(peerId);   // ack it now; otherwise the next heartbeat does
        }

        /// <summary>Peer reported the scene they're in. Client: this is the HOST's authoritative scene.</summary>
        public static void ApplyRemoteScene(string sceneName, int ack)
        {
            bool changed = sceneName != RemoteScene;
            if (Net.CoopNet.IsHost)
            {
                RemoteScene = sceneName;
                _remoteAt = UnityEngine.Time.realtimeSinceStartup;
                if (changed) MelonLogger.Msg($"[scene] teammate is in '{sceneName}' (we're in '{LocalScene}') - " + (SameScene ? "TOGETHER" : "apart"));
                return;   // the host never follows a client's report
            }
            if (ack < _ownLoadSeq)
            {
                MelonLogger.Msg($"[scene] ignoring host report '{sceneName}' (ack {ack} < our load seq {_ownLoadSeq}: sent before the host saw our transition)");
                return;
            }
            if (_ownLoadSeq > 0 && ack == _ownLoadSeq && _ownLoadScene != null && sceneName != _ownLoadScene && sceneName != LocalScene)
                MelonLogger.Msg($"[scene] host did not accept our load of '{_ownLoadScene}'; returning to host scene '{sceneName}'");
            RemoteScene = sceneName;
            _remoteAt = UnityEngine.Time.realtimeSinceStartup;
            if (changed) MelonLogger.Msg($"[scene] host is in '{sceneName}' (we're in '{LocalScene}') - " + (SameScene ? "TOGETHER" : "apart"));
            MaybeFollow();
        }

        // Stay together: if the teammate moved to a DIFFERENT gameplay level (a cutscene advanced
        // them), follow them into it via the game's own load path so neither gets left behind.
        // The follower converges to the leader's scene, so this doesn't ping-pong in linear play.
        /// <summary>Re-evaluate follow after a coordinated load finishes (scene reports were ignored meanwhile).</summary>
        public static void Recheck() => MaybeFollow();

        /// <summary>AI test bench only: keep players in different scenes.</summary>
        internal static bool DebugNoFollow;

        private static void MaybeFollow()
        {
            if (Net.CoopNet.IsHost) return;               // the host's scene is the truth: only clients follow
            if (DebugNoFollow) return;
            if (_following) return;
            if (!SaveSync.CampaignMatch) return;          // the teammate is in another campaign's world: their scenes mean nothing here
            if (LoadingLocally) return;                   // already loading a level; re-check once we arrive
            if (SaveSync.Loading) return;                 // a coordinated save-load is in flight: it decides where we are
            if (string.IsNullOrEmpty(RemoteScene) || RemoteScene == LocalScene) return;
            if (!IsGameplayScene(RemoteScene)) return;   // never follow into the menu
            if (!IsGameplayScene(LocalScene)) return;    // we're at menu/loading — don't yank us
            if (_remoteAt < _lastLocalLoadAt)
            {
                MelonLogger.Msg($"[scene] ignoring stale teammate report '{RemoteScene}' (sent before our own load into '{LocalScene}')");
                return;
            }
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _breakerUntil) return;
            while (_followTimes.Count > 0 && now - _followTimes.Peek() > FollowWindow) _followTimes.Dequeue();
            if (_followTimes.Count >= MaxFollows)
            {
                _breakerUntil = now + FollowWindow;
                MelonLogger.Warning($"[scene] follow loop detected ({MaxFollows} follows in {FollowWindow:F0}s) — auto-follow paused {FollowWindow:F0}s; we stay in '{LocalScene}', teammate reported '{RemoteScene}'");
                return;
            }
            _followTimes.Enqueue(now);

            _following = true;
            // Dev: IBMP_DEBUG_CLIENT_LOAD_DELAY=<seconds> postpones the follow-load (repro for a late-loading client).
            if (float.TryParse(System.Environment.GetEnvironmentVariable("IBMP_DEBUG_CLIENT_LOAD_DELAY"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dly) && dly > 0f && !_delayedOnce)
            {
                _delayedOnce = true; _delayedAt = UnityEngine.Time.realtimeSinceStartup + dly; _delayedScene = RemoteScene;
                MelonLogger.Msg($"[scene] DEBUG: delaying follow into '{RemoteScene}' by {dly:F1}s");
                return;
            }
            DoFollow(RemoteScene, LocalScene);
        }

        private static bool _delayedOnce; private static float _delayedAt; private static string _delayedScene;
        public static void TickDelayed()
        {
            if (_delayedAt <= 0f || UnityEngine.Time.realtimeSinceStartup < _delayedAt) return;
            _delayedAt = 0f;
            DoFollow(_delayedScene, LocalScene);
        }

        private static void DoFollow(string RemoteScene, string LocalScene)
        {
            MelonLogger.Msg($"[scene] {(Net.CoopNet.IsHost ? "host following client transition" : "following host")} into '{RemoteScene}' (from '{LocalScene}')");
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
