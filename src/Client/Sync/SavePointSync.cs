using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Save points (TriggerObjectActivator.isSaveTrigger). A save point the client reaches makes the host save, and each one counts
    /// once for both players. The game forgot the "once" flag on all of them in Dormitory (docs/game-bugs.md, 7).
    /// Kill switch (set it on both sides): IBMP_NO_SAVEPOINT_SYNC=1.
    /// </summary>
    internal static class SavePointSync
    {
        private static readonly bool Disabled = SaveSync.Disabled || Environment.GetEnvironmentVariable("IBMP_NO_SAVEPOINT_SYNC") == "1";

        private static TriggerObjectActivator _entering;   // the save trigger whose OnTriggerEnter runs in this frame
        private static int _enteringFrame = -1;
        private static readonly List<string> _outbox = new List<string>();   // client: reached, not sent yet (a load is in flight)
        private static readonly HashSet<string> _unknown = new HashSet<string>();   // host: saved for a key it has no trigger for
        private static string _wanted;   // host: save as soon as it can, for this save point
        private static int _nSent, _nReceived, _nUsed, _nSaved, _nDropped;

        internal static string KeyOf(TriggerObjectActivator t) => WorldSync.PathKeyOf(t.transform);

        [HarmonyPatch(typeof(TriggerObjectActivator), nameof(TriggerObjectActivator.OnTriggerEnter), typeof(Collider))]
        private static class EnterPatch
        {
            private static bool Prefix(TriggerObjectActivator __instance, Collider other)
            {
                try { return OnEnter(__instance, other); }
                catch (Exception e)
                {
                    MelonLogger.Warning("[savepoint] enter threw: " + e.Message);
                    return true;
                }
            }
        }

        // False = skip the game's OnTriggerEnter.
        private static bool OnEnter(TriggerObjectActivator t, Collider other)
        {
            if (t == null || !t.isSaveTrigger || Disabled || !CoopNet.IsRunning || other == null) return true;
            if (AvatarUtil.IsRemoteAvatarPart(other.transform)) return false;   // tagged "Player" too; the teammate's own machine reports it
            t.triggerOnce = true;   // the game then switches it off itself after the save
            _entering = t;
            _enteringFrame = Time.frameCount;
            return true;
        }

        /// <summary>SaveGame(isTrigger: true) is about to run. True = the host saves instead of this client.</summary>
        internal static bool HandToHost()
        {
            var t = _entering;
            _entering = null;
            if (Disabled || t == null || _enteringFrame != Time.frameCount) return false;
            if (!CoopNet.IsClient || CoopNet.IsHost || !CoopNet.HasPeer) return false;
            if (SceneSync.Apart && !SaveSync.LoadInFlight) return false;   // alone in this level: the game's own save, as before
            string key = KeyOf(t);
            MelonLogger.Msg($"[savepoint] reached {t.name} - the host saves");
            _outbox.Add(key);
            Flush();
            return true;
        }

        private static void Flush()
        {
            if (_outbox.Count == 0) return;
            if (!CoopNet.HasPeer) { _outbox.Clear(); return; }
            if (SaveSync.LoadInFlight || SceneSync.LoadingLocally) return;
            if (!SceneSync.SameScene)
            {
                if (SceneSync.Apart) { _nDropped += _outbox.Count; _outbox.Clear(); }
                return;
            }
            foreach (string key in _outbox)
            {
                var w = new NetDataWriter();
                w.Put((byte)PacketType.SavePoint);
                w.Put(SaveSync.WorldRound);
                w.Put(key);
                CoopNet.SendSavePoint(w);
                _nSent++;
            }
            _outbox.Clear();
        }

        /// <summary>Host: a client reached a save point.</summary>
        internal static void OnReached(NetDataReader r)
        {
            int world = r.GetInt();
            string key = r.GetString();
            if (Disabled || !CoopNet.IsHost) return;
            _nReceived++;
            if (SaveSync.IsStaleClientWorld(world) || !SceneSync.SameScene || SceneSync.LoadingLocally || SaveSync.LocalLoading) { _nDropped++; return; }

            var t = Find(key);
            if (t == null)
            {
                if (!_unknown.Add(key)) return;
                MelonLogger.Warning($"[savepoint] the client reached '{key}', which is not in this world - saving anyway");
            }
            else
            {
                if (t.hasTriggered) { _nUsed++; return; }   // this player was there first
                t.triggerOnce = t.hasTriggered = true;
                t.gameObject.SetActive(false);
            }
            _wanted = t != null ? t.name : key;
        }

        private static TriggerObjectActivator Find(string key)
        {
            foreach (var t in UnityEngine.Object.FindObjectsOfType<TriggerObjectActivator>(true))
                if (t.isSaveTrigger && KeyOf(t) == key) return t;
            return null;
        }

        internal static void Tick()
        {
            if (Disabled) return;
            try
            {
                Flush();
                if (_wanted == null) return;
                if (!CoopNet.IsRunning || !CoopNet.IsHost) { _wanted = null; return; }
                // Downed, saving or loading: later. In a lift the save would hold a position inside the moving car.
                if (!SaveSync.CanHostSave() || SceneSync.LoadingLocally || ElevatorSync.LocalRideCar(out _)) return;
                MelonLogger.Msg($"[savepoint] saving for the teammate at {_wanted}");
                _wanted = null;
                _nSaved++;
                SaveDetours.CallSaveGame(true);
            }
            catch (Exception e) { _wanted = null; MelonLogger.Warning("[savepoint] tick threw: " + e.Message); }
        }

        /// <summary>A level came up: every save point is fresh, and a waiting save belongs to the old world.</summary>
        internal static void OnWorldReset()
        {
            _entering = null;
            _wanted = null;
            _outbox.Clear();
            _unknown.Clear();
        }

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["disabled"] = Disabled, ["wanted"] = _wanted, ["outbox"] = _outbox.Count, ["sent"] = _nSent, ["received"] = _nReceived,
            ["used"] = _nUsed, ["saved"] = _nSaved, ["dropped"] = _nDropped,
        };
    }
}
