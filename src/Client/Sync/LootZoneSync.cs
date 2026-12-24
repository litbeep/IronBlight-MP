using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;
using Object = UnityEngine.Object;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Random loot zones (ItemSpawnTrigger): each fires once per campaign for both players together. Whoever walks in rolls, the
    /// host takes the first roll and everyone gets the same items. Used zones are stamped into the host save.
    /// Kill switch (set it on both sides): IBMP_NO_LOOTZONE_SYNC=1. See docs/sync-gotchas.md, "Random loot zones".
    /// </summary>
    internal static class LootZoneSync
    {
        internal static bool IsDisabled { get; } = Environment.GetEnvironmentVariable("IBMP_NO_LOOTZONE_SYNC") == "1";
        internal static float BenchHealth = -1f;

        private const int MaxEntries = 256, MaxItems = 32;
        private const float ReadyTimeout = 15f, RetrySeconds = 5f, MatchDistanceSq = 0.05f * 0.05f;
        private const string CloneSuffix = "(Clone)";

        internal sealed class Item
        {
            public string Guid, Prefab;
            public Vector3 Position;
            public Quaternion Rotation;
            public bool Taken;
            public int Ammo;
        }

        private sealed class Roll
        {
            public readonly List<Item> Items = new List<Item>();
            public bool Applied, AppliedInCampaign;
        }

        private sealed class Fired
        {
            public ItemSpawnTrigger Zone;
            public int WorldRound;
            public readonly List<Vector3> Points = new List<Vector3>();
        }

        private sealed class Waiting
        {
            public Roll Roll;
            public int WorldRound;
            public float RetryAt;
            public readonly Dictionary<string, GameObject> Copies = new Dictionary<string, GameObject>();
        }

        private static HashSet<string> _used = new HashSet<string>();
        private static HashSet<string> _staged;
        private static readonly Dictionary<string, Roll> _rolls = new Dictionary<string, Roll>();
        private static readonly Dictionary<string, Waiting> _waiting = new Dictionary<string, Waiting>();
        private static readonly Dictionary<string, Fired> _fired = new Dictionary<string, Fired>();
        private static readonly Dictionary<string, ItemSpawnTrigger> _zones = new Dictionary<string, ItemSpawnTrigger>();
        private static readonly HashSet<string> _taken = new HashSet<string>();
        private static bool _restored, _ready, _firstRefresh, _fromSave;
        private static float _sceneAt;
        private static Player _benchPlayer;
        private static float _realHealth;
        private static int _nFired, _nRemote, _nLost, _nRetried, _nDoll, _nEarly;

        private static bool Linked => CoopNet.IsClient && CoopNet.HasPeer && SaveSync.CampaignMatch && !CoopNet.IsLoopback;
        private static bool Loading => SceneSync.LoadingLocally || SaveSync.LoadInFlight;
        private static bool InLocalScene(Component c) => c != null && c.gameObject.scene.name == SceneSync.LocalScene;
        private static string KeyOf(ItemSpawnTrigger z) => SceneSync.LocalScene + "|" + z.name;
        private static bool LocalKey(string key) => key.StartsWith(SceneSync.LocalScene + "|", StringComparison.Ordinal);

        internal static void OnSceneInitialized()
        {
            if (IsDisabled) return;
            RestoreHealth();
            if (_staged != null)
            {
                _used = _staged;
                _staged = null;
                _rolls.Clear();
                _taken.Clear();
            }
            foreach (var roll in _rolls.Values) roll.Applied = false;
            _fired.Clear();
            _waiting.Clear();
            _zones.Clear();
            _ready = _restored = false;
            _firstRefresh = true;
            _sceneAt = Time.realtimeSinceStartup;
            foreach (var zone in Object.FindObjectsOfType<ItemSpawnTrigger>(true))
                if (InLocalScene(zone)) _zones[KeyOf(zone)] = zone;
        }

        internal static void OnWorldRestored()
        {
            if (IsDisabled || !CoopNet.IsRunning) return;
            _restored = true;
            _fromSave = SaveSystem.IsThereSave();   // none in a New Campaign; the round's own save comes later
        }

        internal static void Tick()
        {
            if (IsDisabled || !CoopNet.IsRunning || (_zones.Count == 0 && _waiting.Count == 0)) return;
            try
            {
                Collect();
                if (Loading) { _ready = false; return; }

                float now = Time.realtimeSinceStartup;
                if (!_ready && _zones.Count > 0)
                {
                    if (!_restored)
                    {
                        if (now - _sceneAt < ReadyTimeout || Player.instance == null) return;
                        _restored = true;
                        MelonLogger.Warning("[lootzone] restore hook did not fire; using readiness timeout");
                    }
                    _ready = true;
                    Refresh();
                }

                if (_waiting.Count == 0 || !Linked) return;
                foreach (var kv in _waiting)
                {
                    if (now < kv.Value.RetryAt) continue;
                    SendRoll(kv.Key, kv.Value);
                    _nRetried++;
                }
            }
            catch (Exception e) { MelonLogger.Warning("[lootzone] tick threw: " + e.Message); }
        }

        private static void Refresh()
        {
            int repaired = LootZoneRepair.Run(new List<ItemSpawnTrigger>(_zones.Values), z => _used.Contains(KeyOf(z)), _firstRefresh && _fromSave);   // see docs/game-bugs.md
            _firstRefresh = false;
            int used = 0;
            foreach (var kv in _zones)
            {
                if (kv.Value == null) continue;
                var go = kv.Value.gameObject;
                if (_used.Contains(kv.Key)) { go.SetActive(false); used++; }
                else if (go.activeSelf)
                {   // off and on: a player already standing inside (entered before the world was ready) gets a fresh enter
                    go.SetActive(false);
                    go.SetActive(true);
                }
            }
            foreach (var kv in _rolls)
                if (!kv.Value.Applied) Apply(kv.Key, kv.Value);
            MelonLogger.Msg($"[lootzone] refresh zones={_zones.Count} repaired={repaired} used={used}");
        }

        [HarmonyPatch(typeof(ItemSpawnTrigger), nameof(ItemSpawnTrigger.OnTriggerEnter), typeof(Collider))]
        private static class EnterPatch
        {
            private static bool Prefix(ItemSpawnTrigger __instance, Collider other)
            {
                try { return OnEnter(__instance, other); }
                catch (Exception e)
                {
                    MelonLogger.Warning("[lootzone] enter threw: " + e.Message);
                    return true;
                }
            }
        }

        private static bool OnEnter(ItemSpawnTrigger zone, Collider other)
        {
            if (IsDisabled || !CoopNet.IsRunning || zone == null || other == null) return true;
            if (AvatarUtil.IsRemoteAvatarPart(other.transform)) { _nDoll++; return false; }
            var player = Player.instance;
            if (player == null || !other.transform.IsChildOf(player.transform) || !other.CompareTag("Player")) return true;
            if (!InLocalScene(zone)) return false;

            string key = KeyOf(zone);
            _zones[key] = zone;
            if (!_ready || Loading) { _nEarly++; return false; }   // Refresh lets it fire again
            if (_used.Contains(key) || _waiting.ContainsKey(key)) { zone.gameObject.SetActive(false); return false; }
            if (_fired.ContainsKey(key)) return false;

            var fired = new Fired { Zone = zone, WorldRound = SaveSync.WorldRound };
            var points = zone.spawnPoints;
            for (int i = 0; points != null && i < points.Count; i++)
            {
                var point = points[i];
                if (point != null) fired.Points.Add(point.position);
            }
            if (BenchHealth >= 0f)
            {
                if (_benchPlayer != player)
                {
                    RestoreHealth();
                    _realHealth = player.health;
                    _benchPlayer = player;
                }
                player.health = BenchHealth;
            }
            _fired.Add(key, fired);
            return true;
        }

        internal static void RestoreHealth()
        {
            var player = _benchPlayer;
            _benchPlayer = null;
            if (player != null) player.health = _realHealth;
        }

        private static void Collect()
        {
            RestoreHealth();
            if (_fired.Count == 0) return;

            var fired = _fired.ToArray();
            _fired.Clear();
            var candidates = Object.FindObjectsOfType<ObjectStateSave>();
            foreach (var kv in fired)
            {
                var fire = kv.Value;
                if (!InLocalScene(fire.Zone) || fire.Zone.gameObject.activeSelf) continue;
                var pending = new Waiting { Roll = new Roll { Applied = true }, WorldRound = fire.WorldRound };
                foreach (var oss in candidates)
                {
                    if (pending.Roll.Items.Count == MaxItems) break;
                    if (!InLocalScene(oss) || oss.wasSpawnedAtRuntime || !string.IsNullOrEmpty(oss.GetGuid())) continue;
                    var go = oss.gameObject;
                    string name = go.name;
                    if (!name.EndsWith(CloneSuffix, StringComparison.Ordinal)) continue;
                    var pos = go.transform.position;
                    if (!fire.Points.Exists(p => (pos - p).sqrMagnitude <= MatchDistanceSq)) continue;
                    string prefab = name.Substring(0, name.Length - CloneSuffix.Length);
                    if (FindPrefab(prefab) == null) continue;

                    var item = new Item
                    {
                        Guid = System.Guid.NewGuid().ToString("N").Substring(0, 8), Prefab = prefab,
                        Position = pos, Rotation = go.transform.rotation
                    };
                    Tag(oss, item);
                    pending.Roll.Items.Add(item);
                    pending.Copies.Add(item.Guid, go);
                }

                _nFired++;
                MelonLogger.Msg($"[lootzone] fired {kv.Key}: {pending.Roll.Items.Count} items ({string.Join(", ", pending.Roll.Items.Select(i => i.Prefab))})");
                if (CoopNet.IsHost || !Linked)
                {
                    pending.Roll.AppliedInCampaign = true;
                    _used.Add(kv.Key);
                    _rolls[kv.Key] = pending.Roll;
                    if (CoopNet.IsHost && CoopNet.HasPeer) SendState(new[] { kv.Key }, -1);
                }
                else
                {
                    foreach (var go in pending.Copies.Values) go.SetActive(false);
                    _waiting[kv.Key] = pending;
                    SendRoll(kv.Key, pending);
                }
            }
        }

        internal static GameObject FindPrefab(string name)
        {
            var pool = ItemSpawnManager.instance?.itemPrefabPool;
            for (int i = 0; pool != null && i < pool.Count; i++)
            {
                var prefab = pool[i];
                if (prefab != null && prefab.name == name) return prefab;
            }
            return null;
        }

        internal static void Tag(ObjectStateSave oss, Item item)
        {
            oss.guid = item.Guid;
            oss.wasSpawnedAtRuntime = true;
            oss.prefabName = item.Prefab;
        }

        private static void Apply(string key, Roll roll)
        {
            if (!_ready || Loading || !LocalKey(key)) return;
            if (_zones.TryGetValue(key, out var zone) && zone != null) zone.gameObject.SetActive(false);

            bool complete = true;
            var copies = FindCopies(roll.Items);
            foreach (var item in roll.Items)
            {
                item.Taken |= _taken.Contains(item.Guid);
                if (copies.TryGetValue(item.Guid, out var copy))
                {
                    if (item.Taken && copy.gameObject.activeSelf) copy.gameObject.SetActive(false);
                    continue;
                }
                if (item.Taken || roll.Applied) continue;
                var prefab = FindPrefab(item.Prefab);
                if (prefab == null)
                {
                    MelonLogger.Warning($"[lootzone] {key}: no prefab '{item.Prefab}' in the item pool");
                    complete = false; continue;
                }
                var go = Object.Instantiate(prefab, item.Position, item.Rotation);
                var oss = go.GetComponent<ObjectStateSave>();
                if (oss == null) { Object.Destroy(go); complete = false; continue; }
                Tag(oss, item);
                go.SetActive(true);
            }
            if (complete && !roll.Applied)
            {
                _nRemote++;
                MelonLogger.Msg($"[lootzone] remote roll applied {key}: {roll.Items.Count} items");
            }
            roll.Applied = complete;
            roll.AppliedInCampaign |= complete;
        }

        internal static Dictionary<string, ObjectStateSave> FindCopies(IEnumerable<Item> items)
        {
            var guids = new HashSet<string>(items.Select(i => i.Guid));
            var copies = new Dictionary<string, ObjectStateSave>();
            if (guids.Count == 0) return copies;
            foreach (var oss in Object.FindObjectsOfType<ObjectStateSave>(true))
            {
                if (!InLocalScene(oss)) continue;
                string guid = oss.GetGuid();
                if (guids.Contains(guid)) copies[guid] = oss;
            }
            return copies;
        }

        private static void MarkTaken(IEnumerable<Roll> rolls)
        {
            var items = new List<Item>();
            foreach (var roll in rolls)
                foreach (var item in roll.Items)
                    if (!item.Taken) items.Add(item);
            var copies = FindCopies(items);
            foreach (var item in items)
            {
                if (copies.TryGetValue(item.Guid, out var copy) && copy.gameObject.activeSelf) continue;
                item.Taken = true;
                _taken.Add(item.Guid);
            }
        }

        internal static void NoteTaken(string guid)
        {
            if (IsDisabled || !CoopNet.IsRunning || string.IsNullOrEmpty(guid)) return;
            _taken.Add(guid);
            foreach (var roll in _rolls.Values.Concat(_waiting.Values.Select(w => w.Roll)))
                foreach (var item in roll.Items)
                    if (item.Guid == guid) item.Taken = true;
        }

        internal static void OnLevelExit()
        {
            if (IsDisabled || !CoopNet.IsRunning) return;
            Collect();
            MarkTaken(_rolls.Where(kv => kv.Value.Applied && LocalKey(kv.Key)).Select(kv => kv.Value));
        }

        internal static void BeforeHostSave()
        {
            if (!IsDisabled) Collect();
        }

        internal static void StageFromSave(List<string> keys)
        {
            if (!IsDisabled) _staged = keys == null ? new HashSet<string>() : new HashSet<string>(keys);
        }

        internal static void DropStaged() => _staged = null;

        internal static List<string> KeysForSave() => IsDisabled ? null :
            _used.Where(key => !_rolls.TryGetValue(key, out var roll) || roll.AppliedInCampaign).ToList();

        internal static void OnNewCampaign()
        {
            RestoreHealth();
            DropStaged();
            _used.Clear();
            _rolls.Clear();
            _waiting.Clear();
            _fired.Clear();
            _taken.Clear();
            _ready = _restored = false;
            _sceneAt = Time.realtimeSinceStartup;
        }

        internal static void OnSessionEnded()
        {
            OnNewCampaign();
            _zones.Clear();
            _nFired = _nRemote = _nLost = _nRetried = _nDoll = _nEarly = 0;
        }

        private static void SendRoll(string key, Waiting waiting)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.LootZoneRoll);
            w.Put(waiting.WorldRound);
            w.Put(key);
            WriteItems(w, waiting.Roll);
            waiting.RetryAt = Time.realtimeSinceStartup + RetrySeconds;
            CoopNet.SendLootZoneRoll(w);
        }

        private static void SendState(IReadOnlyCollection<string> keys, int peerId)
        {
            MarkTaken(keys.Where(key => LocalKey(key) && _rolls.TryGetValue(key, out var roll) && roll.Applied)
                .Select(key => _rolls[key]));
            var w = new NetDataWriter();
            w.Put((byte)PacketType.LootZoneState);
            w.Put(keys.Count);
            foreach (string key in keys)
            {
                w.Put(key);
                _rolls.TryGetValue(key, out var roll);
                WriteItems(w, roll);
            }
            CoopNet.SendLootZoneState(w, peerId);
        }

        internal static void SendAll(int peerId)
        {
            if (IsDisabled || !CoopNet.IsHost) return;
            try { Collect(); SendState(_used, peerId); }
            catch (Exception e) { MelonLogger.Warning("[lootzone] send state threw: " + e.Message); }
        }

        private static void WriteItems(NetDataWriter w, Roll roll)
        {
            w.Put(roll?.Items.Count ?? 0);
            if (roll == null) return;
            foreach (var item in roll.Items) WriteItem(w, item);
        }

        internal static void WriteItem(NetDataWriter w, Item item)
        {
            w.Put(item.Guid);
            w.Put(item.Prefab);
            w.Put(item.Position.x); w.Put(item.Position.y); w.Put(item.Position.z);
            w.Put(item.Rotation.x); w.Put(item.Rotation.y); w.Put(item.Rotation.z); w.Put(item.Rotation.w);
            w.Put(item.Taken);
        }

        internal static Item ReadItem(NetDataReader r) => new Item
        {
            Guid = r.GetString(), Prefab = r.GetString(),
            Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
            Rotation = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
            Taken = r.GetBool()
        };

        private static bool ReadCount(NetDataReader r, int max, out int count)
        {
            count = r.GetInt();
            if (count >= 0 && count <= max) return true;
            MelonLogger.Warning($"[lootzone] bad count {count} (max {max})");
            return false;
        }

        private static Roll ReadRoll(NetDataReader r)
        {
            if (!ReadCount(r, MaxItems, out int count)) return null;
            var roll = new Roll();
            for (int i = 0; i < count; i++)
            {
                var item = ReadItem(r);
                item.Taken |= _taken.Contains(item.Guid);
                roll.Items.Add(item);
            }
            return roll;
        }

        internal static void OnRoll(NetDataReader r, int peerId)
        {
            if (IsDisabled) return;
            try
            {
                Collect();  // Poll runs before Tick, so let a local host roll finish first.
                if (SaveSync.IsStaleClientWorld(r.GetInt())) return;
                string key = r.GetString();
                var roll = ReadRoll(r);
                if (roll == null) return;
                if (!_used.Add(key)) { SendState(new[] { key }, peerId); return; }
                _rolls[key] = roll;
                SendState(new[] { key }, -1);
                Apply(key, roll);
            }
            catch (Exception e) { MelonLogger.Warning("[lootzone] receive roll threw: " + e.Message); }
        }

        internal static void OnState(NetDataReader r)
        {
            if (IsDisabled) return;
            try
            {
                Collect();
                if (!ReadCount(r, MaxEntries, out int count)) return;
                var entries = new Dictionary<string, Roll>();
                for (int i = 0; i < count; i++)
                {
                    string key = r.GetString();
                    var roll = ReadRoll(r);
                    if (roll == null) return;
                    entries[key] = roll;
                }
                foreach (var kv in entries) AcceptState(kv.Key, kv.Value);
            }
            catch (Exception e) { MelonLogger.Warning("[lootzone] receive state threw: " + e.Message); }
        }

        private static void AcceptState(string key, Roll roll)
        {
            _used.Add(key);
            foreach (var item in roll.Items)
                if (item.Taken) _taken.Add(item.Guid);
            if (_rolls.TryGetValue(key, out var previous) &&
                new HashSet<string>(previous.Items.Select(i => i.Guid)).SetEquals(roll.Items.Select(i => i.Guid)))
            {
                roll.Applied = previous.Applied;
                roll.AppliedInCampaign = previous.AppliedInCampaign;
            }
            _rolls[key] = roll;
            if (_waiting.Remove(key, out var pending))
            {
                var byGuid = new Dictionary<string, Item>();
                foreach (var item in roll.Items) byGuid[item.Guid] = item;
                bool won = pending.Copies.Count == roll.Items.Count && pending.Copies.Keys.All(byGuid.ContainsKey);
                foreach (var kv in pending.Copies)
                {
                    if (kv.Value == null) continue;
                    if (won) kv.Value.SetActive(!byGuid[kv.Key].Taken);
                    else Object.Destroy(kv.Value);
                }
                if (won) roll.Applied = roll.AppliedInCampaign = true;
                else
                {
                    _nLost++;
                    MelonLogger.Msg($"[lootzone] lost race {key}");
                }
            }
            if (_zones.TryGetValue(key, out var zone) && zone != null) zone.gameObject.SetActive(false);
            Apply(key, roll);
        }

        internal static Dictionary<string, object> Bench()
        {
            var rolls = new Dictionary<string, object>();
            foreach (var kv in _rolls)
            {
                var items = new List<string>();
                foreach (var i in kv.Value.Items) items.Add($"{i.Guid} {i.Prefab}{(i.Taken ? " taken" : "")}");
                rolls[kv.Key] = new Dictionary<string, object> { ["applied"] = kv.Value.Applied, ["items"] = items };
            }
            return new Dictionary<string, object>
            {
                ["disabled"] = IsDisabled, ["repair"] = !IsDisabled && LootZoneRepair.Enabled, ["ready"] = _ready && !Loading,
                ["used"] = _used.OrderBy(k => k).ToList(), ["rolls"] = rolls, ["waiting"] = _waiting.Count,
                ["fired"] = _nFired, ["remote"] = _nRemote, ["lost"] = _nLost, ["retried"] = _nRetried, ["doll"] = _nDoll, ["early"] = _nEarly,
            };
        }
    }
}
