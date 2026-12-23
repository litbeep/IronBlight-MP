using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// One playtime for the ending: the game picks it from SaveSystem.totalPlayTimeSeconds, and the host's value wins.
    /// The host sends its live value, plus the value it had when it started to load the current level. The client
    /// mirrors the live one; Hooks/EndingDetours.cs puts the other one in place while the ending is picked.
    /// Kill switch (set it on both sides): IBMP_NO_PLAYTIME_SYNC=1.
    /// </summary>
    internal static class PlaytimeSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_PLAYTIME_SYNC") == "1";

        private const float SendInterval = 5f, ApplyThreshold = 0.5f, LogThreshold = 5f;

        // host: its own; client: the host's ("" = none)
        private static string _endScene = "";
        private static float _endTime;
        private static float _nextSend;

        // bench: the last ending pick
        private static string _usedScene, _usedSource;
        private static float _used, _usedOwn;

        private static readonly HashSet<string> _loggedErrors = new HashSet<string>();

        private static void LogErrorOnce(string site, Exception e)
        {
            if (_loggedErrors.Add(site))
                MelonLogger.Warning($"[playtime] {site} failed (failing open): {e.Message}");
        }

        private static bool Hosting => !IsDisabled && CoopNet.IsRunning && CoopNet.IsHost;

        private static bool InGameplay => !string.IsNullOrEmpty(SceneSync.LocalScene) && SceneSync.LocalScene != "MainMenu";

        private static bool Valid(float v) => float.IsFinite(v) && v >= 0f;

        // ---- host ----

        public static void OnLevelLoadStart(string scene)
        {
            try
            {
                if (!Hosting) return;
                Remember(scene, SaveSystem.totalPlayTimeSeconds);
                HostSend();
            }
            catch (Exception e) { LogErrorOnce("OnLevelLoadStart", e); }
        }

        private static void Remember(string scene, float time)
        {
            if (scene != _endScene) MelonLogger.Msg($"[playtime] ending time for '{scene}': {time:F0} s");
            _endScene = scene ?? "";
            _endTime = time;
        }

        public static void HostSend()
        {
            try
            {
                if (!Hosting || !CoopNet.HasPeer) return;
                var w = new NetDataWriter();
                w.Put((byte)PacketType.PlayTime);
                w.Put(InGameplay ? SaveSystem.totalPlayTimeSeconds : -1f);
                w.Put(_endScene);
                w.Put(_endTime);
                CoopNet.SendReliable(w);
            }
            catch (Exception e) { LogErrorOnce("HostSend", e); }
        }

        public static void Tick()
        {
            try
            {
                if (!Hosting || !CoopNet.HasPeer) return;
                float now = Time.realtimeSinceStartup;
                if (now < _nextSend) return;
                if (!InGameplay || SaveSync.Loading || SceneSync.LoadingLocally) return;
                _nextSend = now + SendInterval;
                HostSend();
            }
            catch (Exception e) { LogErrorOnce("Tick", e); }
        }

        // ---- client ----

        public static void OnPacket(NetDataReader r, bool isHost)
        {
            try
            {
                if (IsDisabled || isHost) return;
                float live = r.GetFloat();
                string scene = r.GetString() ?? "";
                float time = r.GetFloat();
                if (!Valid(time)) { scene = ""; time = 0f; }

                if (scene != _endScene || Mathf.Abs(time - _endTime) > ApplyThreshold)
                    MelonLogger.Msg($"[playtime] host's ending time: '{scene}' {time:F0} s");
                _endScene = scene;
                _endTime = time;

                // Else it could reach the player's real saves.
                if (!Valid(live) || !SaveSync.CampaignMatch || SaveSync.Loading || SceneSync.LoadingLocally || !SaveSync.RedirectActive || !SaveSync.RedirectVerified) return;
                float own = SaveSystem.totalPlayTimeSeconds;
                float diff = Mathf.Abs(own - live);
                if (diff <= ApplyThreshold) return;
                SaveSystem.totalPlayTimeSeconds = live;
                if (diff > LogThreshold) MelonLogger.Msg($"[playtime] corrected {own:F0} s -> {live:F0} s (host)");
            }
            catch (Exception e) { LogErrorOnce("OnPacket", e); }
        }

        // ---- ending ----

        /// <summary>The time the ending of <paramref name="scene"/> has to be picked with; null = this machine's own.</summary>
        public static float? EndingTime(string scene)
        {
            try
            {
                if (IsDisabled || !CoopNet.IsRunning) return null;
                float own = SaveSystem.totalPlayTimeSeconds;
                float? result = null;
                string source = "own";
                if (CoopNet.IsHost)
                {
                    if (scene == _endScene) { result = _endTime; source = "host remembered"; }
                    else
                    {
                        Remember(scene, own);
                        HostSend();
                        result = own;
                        source = "host live";
                    }
                }
                // during a catch-up load the campaign is not committed yet when the scene starts
                else if (_endScene.Length > 0 && scene == _endScene && (SaveSync.Loading || SaveSync.CampaignMatch))
                {
                    result = _endTime;
                    source = "host's";
                }
                _usedScene = scene;
                _used = result ?? own;
                _usedOwn = own;
                _usedSource = source;
                MelonLogger.Msg($"[playtime] ending in '{scene}' uses {_used:F0} s (own {own:F0} s, {source})");
                return result;
            }
            catch (Exception e) { LogErrorOnce("EndingTime", e); return null; }
        }

        // ---- session reset & bench ----

        public static void Clear()
        {
            _endScene = "";
            _endTime = 0f;
            _nextSend = 0f;
        }

        public static void ForgetEnding()
        {
            if (!Hosting) return;
            _endScene = "";
            _endTime = 0f;
        }

        internal static Dictionary<string, object> Bench()
        {
            return new Dictionary<string, object>
            {
                ["own"] = SaveSystem.totalPlayTimeSeconds,
                ["endScene"] = _endScene,
                ["endTime"] = _endTime,
                ["lastEnding"] = _usedScene == null ? null : new Dictionary<string, object>
                {
                    ["scene"] = _usedScene, ["used"] = _used, ["own"] = _usedOwn, ["source"] = _usedSource,
                },
            };
        }
    }
}
