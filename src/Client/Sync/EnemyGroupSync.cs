using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    internal static class EnemyGroupSync
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_ENEMYGROUP_SYNC") == "1";
        private const float PollSeconds = 0.5f, RepeatSeconds = 2f;

        private sealed class Group
        {
            internal GameObject Object;
            internal string Key;
            internal int Depth, Spawners;
            internal bool On => Object != null && Object.activeInHierarchy;
        }

        private static Group[] _groups;
        private static readonly HashSet<string> _hostOn = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> _askedAt = new(StringComparer.Ordinal);
        private static readonly List<string> _outgoing = new();
        private static int? _listRound;
        private static float _nextPoll, _nextList;
        private static long _sent, _received, _applied, _requests, _dropped;
        private static int _errors;

        private static bool Together => CoopNet.HasPeer && SceneSync.SameScene;
        private static bool CanSync => !SaveSync.LoadInFlight && ChangeLog.WorldSettled;

        internal static void Tick()
        {
            if (Disabled || _groups?.Length == 0) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextPoll) return;
                _nextPoll = now + PollSeconds;
                if (!Together) { ForgetList(); return; }
                if (!CanSync) return;
                EnsureScanned();
                if (_groups.Length == 0) return;
                if (CoopNet.IsHost) SendHostList(now, force: false);
                else if (_listRound == SaveSync.WorldRound) SendRequests(now);
            }
            catch (Exception e) { Warn("tick", e); }
        }

        internal static void OnWorldReset()
        {
            _groups = null;
            _outgoing.Clear();
            _nextPoll = 0f;
            ForgetList();
        }

        private static void ForgetList()
        {
            if (!_listRound.HasValue) return;
            _listRound = null;
            _hostOn.Clear();
            _askedAt.Clear();
        }

        private static void EnsureScanned()
        {
            if (_groups != null) return;
            _groups = Array.Empty<Group>();
            var spawnersByObject = new Dictionary<int, int>();
            string scene = SceneSync.LocalScene;
            foreach (var spawner in UnityEngine.Object.FindObjectsOfType<NPCSpawner>(true))
            {
                if (spawner == null || spawner.gameObject.scene.name != scene) continue;
                for (var t = spawner.transform; t != null; t = t.parent)
                {
                    int id = t.gameObject.GetInstanceID();
                    spawnersByObject.TryGetValue(id, out int count);
                    spawnersByObject[id] = count + 1;
                }
            }
            if (spawnersByObject.Count == 0) return;

            var candidates = new Dictionary<int, GameObject>();
            var excluded = new HashSet<int>();
            foreach (var trigger in UnityEngine.Object.FindObjectsOfType<TriggerObjectActivator>(true))
            {
                if (trigger == null || trigger.gameObject.scene.name != scene) continue;
                var off = trigger.objectsToDeactivate;
                for (int i = 0; off != null && i < off.Count; i++)
                {
                    var go = off[i];
                    if (go != null) excluded.Add(go.GetInstanceID());
                }

                var on = trigger.objectsToActivate;
                if (on == null || on.Count == 0) continue;
                bool streaming = trigger.deactivateOnExit || trigger.destroyOnExit || trigger.isDestroyObjectsTrigger;
                for (int i = 0; i < on.Count; i++)
                {
                    var go = on[i];
                    if (go == null) continue;
                    int id = go.GetInstanceID();
                    if (!spawnersByObject.ContainsKey(id)) continue;
                    if (streaming) excluded.Add(id);
                    else candidates[id] = go;
                }
            }

            var groups = new List<Group>();
            foreach (var pair in candidates)
            {
                if (excluded.Contains(pair.Key) || pair.Value == null) continue;
                var go = pair.Value;
                var save = go.GetComponent<ObjectStateSave>();
                string key = save != null ? save.GetGuid() : null;
                if (string.IsNullOrEmpty(key)) key = WorldSync.PathKeyOf(go.transform);
                int depth = 0;
                for (var t = go.transform.parent; t != null; t = t.parent) depth++;
                groups.Add(new Group { Object = go, Key = key, Depth = depth, Spawners = spawnersByObject[pair.Key] });
            }
            groups.Sort((a, b) => a.Depth.CompareTo(b.Depth));
            _groups = groups.ToArray();
        }

        private static void SendHostList(float now, bool force)
        {
            _outgoing.Clear();
            foreach (var group in _groups)
                if (group.On) _outgoing.Add(group.Key);

            int round = SaveSync.HostWorld;
            if (!force && _listRound == round && now < _nextList && _hostOn.SetEquals(_outgoing)) return;
            Send(round);
            _hostOn.Clear();
            _hostOn.UnionWith(_outgoing);
            _listRound = round;
            _nextList = now + RepeatSeconds;
        }

        private static void SendRequests(float now)
        {
            _outgoing.Clear();
            foreach (var group in _groups)
            {
                if (!group.On || _hostOn.Contains(group.Key)) continue;
                if (_askedAt.TryGetValue(group.Key, out float asked) && now - asked < RepeatSeconds) continue;
                _outgoing.Add(group.Key);
                if (_outgoing.Count == byte.MaxValue) break;
            }
            if (_outgoing.Count == 0) return;
            Send(SaveSync.WorldRound);
            foreach (string key in _outgoing) _askedAt[key] = now;
            _requests++;
        }

        private static void Send(int round)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.EnemyGroups);
            w.Put(round);
            w.Put(checked((byte)_outgoing.Count));
            foreach (string key in _outgoing) w.Put(key);
            CoopNet.SendReliable(w);
            _sent++;
        }

        internal static void OnPacket(NetDataReader r, int peerId, bool isHost)
        {
            if (Disabled) return;
            _received++;
            try
            {
                if (!Together) { ForgetList(); _dropped++; return; }
                if (!CanSync || r.AvailableBytes < 5) { _dropped++; return; }
                int round = r.GetInt();
                if (isHost ? SaveSync.IsStaleClientWorld(round) : SaveSync.IsBehindHostWorld(round))
                {
                    _dropped++;
                    return;
                }

                int count = r.GetByte();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    if (r.AvailableBytes < 2 || !r.TryGetString(out string key) || string.IsNullOrEmpty(key))
                    {
                        _dropped++;
                        return;
                    }
                    keys.Add(key);
                }
                if (r.AvailableBytes != 0) { _dropped++; return; }

                EnsureScanned();
                if (_groups.Length == 0) { _dropped++; return; }
                if (isHost) _requests++;
                else
                {
                    round = SaveSync.WorldRound;   // our own: the list holds for the world we stand in now
                    if (_listRound != round) _askedAt.Clear();
                    _listRound = round;
                    _hostOn.Clear();
                    _hostOn.UnionWith(keys);
                }

                Apply(keys, isHost ? $"peer {peerId}" : "host");
                if (isHost) SendHostList(Time.realtimeSinceStartup, force: true);
            }
            catch (Exception e)
            {
                _dropped++;
                Warn("packet", e);
            }
        }

        private static void Apply(HashSet<string> keys, string source)
        {
            foreach (var group in _groups)
            {
                var go = group.Object;
                if (!keys.Contains(group.Key) || go == null || go.activeInHierarchy) continue;
                // Listed parents have already run. Leave other parents to the game's triggers.
                var parent = go.transform.parent;
                if (parent != null && !parent.gameObject.activeInHierarchy) continue;
                go.SetActive(true);
                _applied++;
                MelonLogger.Msg($"[enemygroups] switched on {go.name} ({group.Key}) from {source}");
            }
        }

        private static void Warn(string operation, Exception e)
        {
            if (_errors++ < 5) MelonLogger.Warning($"[enemygroups] {operation} threw: {e.Message}");
        }

        internal static Dictionary<string, object> Bench()
        {
            if (Together && CanSync) EnsureScanned();
            var rows = new List<object>();
            bool haveList = Together && _listRound == (CoopNet.IsHost ? SaveSync.HostWorld : SaveSync.WorldRound);
            foreach (var group in _groups ?? Array.Empty<Group>())
            {
                if (group.Object == null) continue;
                rows.Add(new Dictionary<string, object>
                {
                    ["key"] = group.Key, ["name"] = group.Object.name, ["on"] = group.On,
                    ["hostOn"] = haveList && _hostOn.Contains(group.Key), ["spawners"] = group.Spawners,
                });
            }
            return new Dictionary<string, object>
            {
                ["disabled"] = Disabled, ["groups"] = rows, ["sent"] = _sent, ["received"] = _received,
                ["applied"] = _applied, ["requests"] = _requests, ["dropped"] = _dropped,
            };
        }
    }
}
