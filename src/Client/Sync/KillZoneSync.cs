using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// "Kill Zombies" zones (TriggerObjectActivator.isKillAllZombies) and the kill-all a soldier spawn starts: the host runs the kill
    /// for both players, sparing the zombies near or after a teammate who is somewhere else.
    /// Kill switch (set it on both sides): IBMP_NO_KILLZONE_SYNC=1.
    /// </summary>
    internal static class KillZoneSync
    {
        internal static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_KILLZONE_SYNC") == "1";

        private const float ThereRadius = 40f, SpareRadius = 40f;
        private const int BatchSize = 5;

        // the run belongs to one NPCManager: a level change or reload drops it
        private static int _owner, _next, _batch, _runKilled, _runSpared;
        private static bool _running, _bypass;
        private static float _resumeAt;
        private static Vector3? _centre;                        // last entered zone
        private static TriggerObjectActivator _remembered;      // entered while a load was in flight
        private static readonly List<Transform> _players = new List<Transform>();
        private static int _nEntries, _nRequests, _nTakeovers, _nKilled, _nSpared, _nStale;

        private static bool Loading => SceneSync.LoadingLocally || SaveSync.LoadInFlight;
        private static bool Together => CoopNet.HasPeer && SceneSync.SameScene;
        // The peer's scene is not known immediately after connecting.
        private static bool Unknown => CoopNet.HasPeer && !SceneSync.SameScene && !SceneSync.Apart;

        private static NPCManager Own()
        {
            var mgr = NPCManager.instance;
            int id = mgr != null ? mgr.GetInstanceID() : 0;
            if (id != _owner)
            {
                _owner = id;
                _running = false;
                _next = _batch = _runKilled = _runSpared = 0;
                _resumeAt = 0f;
                _centre = null;
            }
            return mgr != null ? mgr : null;
        }

        [HarmonyPatch(typeof(TriggerObjectActivator), nameof(TriggerObjectActivator.OnTriggerEnter), typeof(Collider))]
        private static class EnterPatch
        {
            private static bool Prefix(TriggerObjectActivator __instance, Collider other)
            {
                try { return OnEnter(__instance, other); }
                catch (Exception e)
                {
                    MelonLogger.Warning("[killzone] enter threw: " + e.Message);
                    return true;
                }
            }
        }

        private static bool OnEnter(TriggerObjectActivator zone, Collider other)
        {
            if (Disabled || zone == null || !zone.isKillAllZombies) return true;
            if (!CoopNet.IsRunning || other == null) return true;
            if (AvatarUtil.IsRemoteAvatarPart(other.transform)) return false;
            var player = Player.instance;
            if (player == null || !other.transform.IsChildOf(player.transform)) return true;
            if ((zone.requireTag && !other.CompareTag(zone.requiredTag)) || (zone.triggerOnce && zone.hasTriggered)) return true;
            if (Loading || Unknown) { _remembered = zone; return false; }
            if (!Together) return true;
            Enter(zone.transform.position);
            return false;
        }

        private static void Enter(Vector3 pos)
        {
            _nEntries++;
            if (CoopNet.IsHost) { Begin(pos); return; }
            var w = new NetDataWriter();
            w.Put((byte)PacketType.KillZone);
            w.Put(SaveSync.WorldRound);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            CoopNet.SendKillZone(w);
        }

        private static void Begin(Vector3? centre)
        {
            Own();
            if (centre.HasValue) _centre = centre;
            bool fresh = !_running;   // one soldier group starts several at once
            _running = true;
            _next = _runKilled = _runSpared = 0;
            if (fresh) MelonLogger.Msg($"[killzone] run started, centre={_centre?.ToString() ?? "none"}");
        }

        /// <summary>The kill-all routine is about to take its first step. True = it must not run here.</summary>
        internal static bool TakeOver(IntPtr iterator)
        {
            if (_bypass || Disabled || !CoopNet.HasPeer || (SceneSync.Apart && !Loading)) return false;
            if (new NPCManager._KillAllZombiesRoutine_d__15(iterator).__1__state != 0) return false;
            _nTakeovers++;
            if (CoopNet.IsHost) Begin(null);   // a client's host runs the same spawn
            return true;
        }

        internal static void RunVanilla(NPCManager mgr)
        {
            _bypass = true;   // StartCoroutine takes the first step at once
            try { mgr.KillAllZombies(); }
            finally { _bypass = false; }
        }

        internal static void OnRequest(NetDataReader r)
        {
            int world = r.GetInt();
            var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            if (Disabled || !CoopNet.IsHost) return;
            _nRequests++;
            if (SaveSync.IsStaleClientWorld(world) || !Together || SceneSync.LoadingLocally
                || !float.IsFinite(pos.x) || !float.IsFinite(pos.y) || !float.IsFinite(pos.z)) { _nStale++; return; }
            Begin(pos);
        }

        internal static void Tick()
        {
            if (Disabled || (!_running && _remembered == null)) return;
            try
            {
                if (_remembered != null && !Loading && !Unknown && Player.instance != null) EnterRemembered();
                if (!_running) return;
                if (!CoopNet.IsRunning || !CoopNet.IsHost) { _running = false; return; }
                if (Loading) return;
                var mgr = Own();
                if (mgr == null) _running = false;
                else if (_running && Time.time >= _resumeAt) Step(mgr);
            }
            catch (Exception e) { MelonLogger.Warning("[killzone] tick threw: " + e.Message); }
        }

        private static void EnterRemembered()
        {
            var zone = _remembered;
            _remembered = null;
            var box = zone.GetComponent<Collider>();
            var cc = Player.instance.GetComponent<CharacterController>();
            if (box == null || cc == null || !box.bounds.Intersects(cc.bounds)) return;   // no longer inside
            if (Together) Enter(zone.transform.position);
            else if (NPCManager.instance != null) RunVanilla(NPCManager.instance);
        }

        // One kill per frame and a pause after every few, like the game's routine.
        private static void Step(NPCManager mgr)
        {
            var spawners = mgr.npcSpawnersWithInactive;
            while (spawners != null && _next < spawners.Count)
            {
                var spawner = spawners[_next++];
                try
                {
                    var npc = spawner != null ? spawner.npcInstance : null;
                    if (npc == null || npc.isSoldier || spawner.dontKillOnKillAll || npc.health <= 0f || npc.GetIsDead()) continue;
                    if (Spared(npc)) { _runSpared++; _nSpared++; continue; }
                    bool faking = npc.isFakingDeath;
                    npc.Die(false, false, true);
                    spawner.npcHealth = 0f;
                    spawner.isStartDead = true;
                    mgr.zombiesKilled = true;
                    if (faking) EnemyHost.OnSilentKill(npc);   // no death animation, so no death event from the hook
                    _runKilled++; _nKilled++;
                }
                catch (Exception e)
                {
                    MelonLogger.Warning("[killzone] kill threw: " + e.Message);
                    continue;
                }
                if (++_batch >= BatchSize)
                {
                    _batch = 0;
                    _resumeAt = Time.time + mgr.killDelay;
                }
                return;
            }
            _running = false;
            CollectPlayers();
            int elsewhere = 0;
            foreach (var p in _players)
                if (Elsewhere(p)) elsewhere++;
            MelonLogger.Msg($"[killzone] run done: killed={_runKilled} spared={_runSpared} centre={_centre?.ToString() ?? "none"} elsewhere={elsewhere}");
        }

        // nobody counts while we are not together
        private static void CollectPlayers()
        {
            _players.Clear();
            if (!Together) return;
            if (Player.instance != null) _players.Add(Player.instance.transform);
            PlayerSync.CollectAvatars(_players);
        }

        private static bool Elsewhere(Transform player) =>
            !_centre.HasValue || (player.position - _centre.Value).sqrMagnitude > ThereRadius * ThereRadius;

        private static bool Spared(NPC npc)
        {
            CollectPlayers();
            var pos = npc.transform.position;
            var target = npc.IsAlert ? npc.npcTarget : null;
            foreach (var p in _players)
            {
                if (!Elsewhere(p)) continue;
                if ((pos - p.position).sqrMagnitude <= SpareRadius * SpareRadius) return true;
                if (target != null && (target == p || target.IsChildOf(p))) return true;
            }
            return false;
        }

        internal static Dictionary<string, object> Bench()
        {
            Own();
            return new Dictionary<string, object>
            {
                ["disabled"] = Disabled, ["running"] = _running, ["next"] = _next, ["remembered"] = _remembered != null,
                ["centre"] = _centre.HasValue ? new[] { _centre.Value.x, _centre.Value.y, _centre.Value.z } : null,
                ["runKilled"] = _runKilled, ["runSpared"] = _runSpared,
                ["entries"] = _nEntries, ["requests"] = _nRequests, ["takeovers"] = _nTakeovers,
                ["killed"] = _nKilled, ["spared"] = _nSpared, ["stale"] = _nStale,
            };
        }
    }
}
