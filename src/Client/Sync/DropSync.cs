using System;
using System.Collections.Generic;
using System.Linq;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;

namespace IronBlightMP.Sync
{
    internal static class DropSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_DROP_SYNC") == "1";

        private const int MaxEntries = 256;
        private const float ReadyTimeout = 15f, MatchDistanceSq = 0.05f * 0.05f;

        internal sealed class Snapshot
        {
            public Vector3 Position;
            public readonly HashSet<int> Existing = new HashSet<int>();
        }

        private sealed class Record
        {
            public string Scene;
            public LootZoneSync.Item Item;
            public bool Applied;
        }

        private static readonly Dictionary<string, Record> _records = new Dictionary<string, Record>();
        private static readonly HashSet<string> _taken = new HashSet<string>();
        private static bool _staged, _ready, _restored;
        private static float _sceneAt;
        private static int _nLocal, _nReceived, _nApplied, _nStale;

        private static bool Loading => SceneSync.LoadingLocally || SaveSync.LoadInFlight;

        private static IEnumerable<ObjectStateSave> Nearby(Vector3 position)
        {
            foreach (var oss in Object.FindObjectsOfType<ObjectStateSave>(true))
                if (oss != null && oss.wasSpawnedAtRuntime && (oss.transform.position - position).sqrMagnitude <= MatchDistanceSq)
                    yield return oss;
        }

        private static InteractionObject Interaction(GameObject go) =>
            go.GetComponent<InteractionObject>() ?? go.GetComponentInChildren<InteractionObject>(true);

        internal static Snapshot Before(IntPtr self)
        {
            if (IsDisabled || !CoopNet.IsRunning) return null;
            var before = new Snapshot { Position = new ItemSpawnManager.__c__DisplayClass24_0(self).position };
            foreach (var oss in Nearby(before.Position)) before.Existing.Add(oss.GetInstanceID());
            return before;
        }

        internal static void After(Snapshot before)
        {
            if (before == null || Loading) return;   // dropped just before a load: that world goes away
            foreach (var oss in Nearby(before.Position))
            {
                if (before.Existing.Contains(oss.GetInstanceID())) continue;
                var io = Interaction(oss.gameObject);
                string guid = oss.GetGuid();
                if (io == null || !io.isPlayerDropped || string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(oss.prefabName)) continue;

                var record = new Record
                {
                    Scene = oss.gameObject.scene.name,
                    Applied = _ready && !Loading,
                    Item = new LootZoneSync.Item
                    {
                        Guid = guid, Prefab = oss.prefabName, Position = oss.transform.position,
                        Rotation = oss.transform.rotation, Ammo = io.ammoCount, Taken = _taken.Contains(guid)
                    }
                };
                _records[guid] = record;
                _nLocal++;
                Send(new[] { record }, -1);
                return;
            }
        }

        internal static void NoteTaken(string guid)
        {
            if (IsDisabled || !CoopNet.IsRunning || string.IsNullOrEmpty(guid)) return;
            _taken.Add(guid);
            if (_records.TryGetValue(guid, out var record)) record.Item.Taken = true;
        }

        internal static void Tick()
        {
            if (IsDisabled || !CoopNet.IsRunning) return;
            try
            {
                if (Loading) { _ready = false; return; }
                if (!_ready)
                {
                    if (!_restored)
                    {
                        if (Time.realtimeSinceStartup - _sceneAt < ReadyTimeout || Player.instance == null) return;
                        _restored = true;
                        MelonLogger.Warning("[drop] restore hook did not fire; using readiness timeout");
                    }
                    _ready = true;
                }
                ApplyPending();
            }
            catch (Exception e) { MelonLogger.Warning("[drop] tick threw: " + e.Message); }
        }

        private static void ApplyPending()
        {
            if (!_ready || Loading) return;
            List<Record> pending = null;
            foreach (var record in _records.Values)
            {
                if (record.Applied || record.Scene != SceneSync.LocalScene) continue;
                pending ??= new List<Record>();
                pending.Add(record);
            }
            if (pending == null) return;
            var copies = LootZoneSync.FindCopies(pending.Select(r => r.Item));
            foreach (var record in pending)
            {
                Apply(record.Item, copies);
                record.Applied = true;
                _nApplied++;
            }
        }

        private static void Apply(LootZoneSync.Item item, Dictionary<string, ObjectStateSave> copies)
        {
            if (copies.TryGetValue(item.Guid, out var copy))
            {
                if (item.Taken && copy.gameObject.activeSelf) copy.gameObject.SetActive(false);
                return;
            }
            if (item.Taken) return;

            var prefab = LootZoneSync.FindPrefab(item.Prefab);
            if (prefab == null)
            {
                MelonLogger.Warning($"[drop] no prefab '{item.Prefab}' in the item pool");
                return;
            }
            var go = Object.Instantiate(prefab, item.Position, item.Rotation);
            var oss = go.GetComponent<ObjectStateSave>();
            var io = Interaction(go);
            if (oss == null || io == null) { Object.Destroy(go); return; }
            LootZoneSync.Tag(oss, item);
            io.ammoCount = item.Ammo;
            io.isPlayerDropped = true;
            go.SetActive(true);
        }

        internal static void OnSceneInitialized()
        {
            if (IsDisabled) return;
            if (_staged)
            {
                DropStaged();
                _records.Clear();
                _taken.Clear();
            }
            foreach (var record in _records.Values) record.Applied = false;
            _ready = _restored = false;
            _sceneAt = Time.realtimeSinceStartup;
        }

        internal static void OnWorldRestored()
        {
            if (!IsDisabled && CoopNet.IsRunning) _restored = true;
        }

        internal static void StageReset() { if (!IsDisabled) _staged = true; }
        internal static void DropStaged() => _staged = false;

        internal static void OnNewCampaign()
        {
            DropStaged();
            _records.Clear();
            _taken.Clear();
            _ready = _restored = false;
            _sceneAt = Time.realtimeSinceStartup;
        }

        internal static void OnSessionEnded()
        {
            OnNewCampaign();
            _nLocal = _nReceived = _nApplied = _nStale = 0;
        }

        private static void Send(Record[] records, int peerId)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.ItemDrop);
            w.Put(SaveSync.WorldRound);
            w.Put(records.Length);
            foreach (var record in records)
            {
                w.Put(record.Scene);
                LootZoneSync.WriteItem(w, record.Item);
                w.Put(record.Item.Ammo);
            }
            CoopNet.SendItemDrop(w, peerId);
        }

        internal static void SendAll(int peerId)
        {
            if (IsDisabled || !CoopNet.IsHost) return;
            try
            {
                foreach (var batch in _records.Values.Chunk(MaxEntries)) Send(batch, peerId);
            }
            catch (Exception e) { MelonLogger.Warning("[drop] send state threw: " + e.Message); }
        }

        internal static void OnPacket(NetDataReader r, int peerId, bool isHost)
        {
            if (IsDisabled || !CoopNet.IsRunning) return;
            try
            {
                int round = r.GetInt();
                if (isHost && SaveSync.IsStaleClientWorld(round)) { _nStale++; return; }
                int count = r.GetInt();
                if (count < 0 || count > MaxEntries)
                {
                    MelonLogger.Warning($"[drop] bad count {count} (max {MaxEntries})");
                    return;
                }
                var records = new Record[count];
                for (int i = 0; i < count; i++)
                {
                    string scene = r.GetString();
                    var item = LootZoneSync.ReadItem(r);
                    item.Ammo = r.GetInt();
                    if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(item.Guid) || string.IsNullOrEmpty(item.Prefab)) return;
                    records[i] = new Record { Scene = scene, Item = item };
                }
                for (int i = 0; i < records.Length; i++)
                {
                    var record = records[i];
                    var item = record.Item;
                    if (item.Taken) _taken.Add(item.Guid);
                    item.Taken |= _taken.Contains(item.Guid);
                    if (_records.TryGetValue(item.Guid, out var previous))
                    {
                        if (item.Taken && !previous.Item.Taken) previous.Applied = false;
                        previous.Item.Taken |= item.Taken;
                        records[i] = previous;
                    }
                    else _records.Add(item.Guid, record);
                }
                _nReceived += count;
                if (isHost && count > 0) Send(records, -1);
                ApplyPending();
            }
            catch (Exception e) { MelonLogger.Warning($"[drop] receive from {peerId} threw: " + e.Message); }
        }

        /// <summary>Bench: a drop with a chosen id, sent without having the item here.</summary>
        internal static void BenchSend(string guid, string prefab, Vector3 pos) => Send(new[]
        {
            new Record { Scene = SceneSync.LocalScene, Item = new LootZoneSync.Item { Guid = guid, Prefab = prefab, Position = pos, Rotation = Quaternion.identity } }
        }, -1);

        internal static Dictionary<string, object> Bench()
        {
            var records = new Dictionary<string, object>();
            foreach (var kv in _records)
                records[kv.Key] = new Dictionary<string, object>
                {
                    ["scene"] = kv.Value.Scene, ["prefab"] = kv.Value.Item.Prefab, ["ammo"] = kv.Value.Item.Ammo,
                    ["taken"] = kv.Value.Item.Taken, ["applied"] = kv.Value.Applied,
                };
            return new Dictionary<string, object>
            {
                ["disabled"] = IsDisabled, ["ready"] = _ready && !Loading, ["records"] = records,
                ["local"] = _nLocal, ["received"] = _nReceived, ["applied"] = _nApplied, ["stale"] = _nStale,
            };
        }
    }
}
