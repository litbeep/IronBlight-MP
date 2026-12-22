using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Net;
using LiteNetLib.Utils;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Sync
{
    internal static class EnemyLoot
    {
        internal static bool IsDisabled => DropSync.IsDisabled;

        private const byte MorphineIndex = 255;
        private const int MaxEnemies = 40, MaxEntries = MorphineIndex + 1;

        private sealed class Slots
        {
            public NPC Npc;
            public GameObject[] Items;
            public int[] Layers;
            public GameObject Morphine;
            public int MorphineLayer;
        }

        internal sealed class State
        {
            public readonly List<Entry> Entries = new List<Entry>();
        }

        internal struct Entry
        {
            public byte Index;
            public string Guid;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private static readonly State _empty = new State();
        private static readonly Dictionary<int, Slots> _clientSlots = new Dictionary<int, Slots>();
        private static readonly Dictionary<string, (NPC Npc, Slots Slots)> _host = new Dictionary<string, (NPC, Slots)>();
        private static readonly HashSet<string> _queued = new HashSet<string>();
        private static readonly HashSet<string> _taken = new HashSet<string>();
        private static readonly Dictionary<string, List<GameObject>> _orphans = new Dictionary<string, List<GameObject>>();
        private static int _nCaptured, _nSent, _nReceived, _nApplied, _nOrphans;

        private static Slots ReadSlots(NPC npc, bool restorePrefabLayers = false)
        {
            var list = npc.itemDropList;
            int count = list?.Count ?? 0;
            var morphine = npc.soldierMophineDrop;
            var slots = new Slots
            {
                Npc = npc,
                Items = new GameObject[count], Layers = new int[count],
                Morphine = morphine, MorphineLayer = morphine != null ? morphine.layer : 0
            };
            // A copy that died on its own may already have had its dormant drops moved to layer 0.
            var spawner = restorePrefabLayers ? npc.spawner : null;
            var prefab = spawner != null ? spawner.npcPrefab : null;
            var prefabNpc = prefab != null ? prefab.GetComponentInChildren<NPC>(true) : null;
            var prefabItems = prefabNpc != null ? prefabNpc.itemDropList : null;
            for (int i = 0; i < count; i++)
            {
                var go = list[i];
                slots.Items[i] = go;
                if (go == null) continue;
                int layer = go.layer;
                if (layer == 0 && prefabItems != null && i < prefabItems.Count && prefabItems[i] != null)
                    layer = prefabItems[i].layer;
                slots.Layers[i] = layer;
            }
            return slots;
        }

        internal static GameObject MorphineOf(NPC npc) =>
            _clientSlots.TryGetValue(npc.GetInstanceID(), out var slots) ? slots.Morphine : npc.soldierMophineDrop;

        internal static void OnClientDying(NPC npc)
        {
            if (IsDisabled || npc == null) return;
            int id = npc.GetInstanceID();
            if (!_clientSlots.TryGetValue(id, out var slots)) _clientSlots.Add(id, slots = ReadSlots(npc));
            npc.dropRate = -1;
            npc.soldierMophineDrop = null;
            SetSlot(slots.Morphine, slots.MorphineLayer, false, null);
            for (int i = 0; i < slots.Items.Length; i++)
                SetSlot(slots.Items[i], slots.Layers[i], true, null);
        }

        internal static void HideAll(NPC npc) => Apply(npc, _empty);

        internal static void Apply(NPC npc, State state)
        {
            if (IsDisabled || npc == null) return;
            int id = npc.GetInstanceID();
            if (!_clientSlots.TryGetValue(id, out var slots)) _clientSlots.Add(id, slots = ReadSlots(npc, restorePrefabLayers: true));
            SetSlot(slots.Morphine, slots.MorphineLayer, false, FindEntry(state, MorphineIndex));
            for (int i = 0; i < slots.Items.Length; i++)
            {
                var entry = i < MorphineIndex ? FindEntry(state, (byte)i) : null;
                SetSlot(slots.Items[i], slots.Layers[i], entry.HasValue, entry);
            }
            _nApplied++;
        }

        /// <summary>
        /// Loot of an enemy we have no copy of: a rejoining player's level no longer holds corpses from before the army came.
        /// The items are made from the enemy's prefab, at the host's position.
        /// </summary>
        internal static void ApplyWithoutCorpse(string enemy, NPCSpawner spawner, State state)
        {
            if (IsDisabled) return;
            var prefab = spawner != null && spawner.npcPrefab != null ? spawner.npcPrefab.GetComponentInChildren<NPC>(true) : null;
            if (prefab == null) return;
            if (!_orphans.TryGetValue(enemy, out var made)) _orphans.Add(enemy, made = new List<GameObject>());
            foreach (var go in made)
            {
                string guid = go != null ? SaveOf(go).GetGuid() : null;
                if (guid != null && go.activeSelf && !_taken.Contains(guid) && !state.Entries.Exists(e => e.Guid == guid)) go.SetActive(false);
            }
            foreach (var entry in state.Entries)
            {
                if (_taken.Contains(entry.Guid) || made.Exists(go => go != null && SaveOf(go).GetGuid() == entry.Guid)) continue;
                var list = prefab.itemDropList;
                var template = entry.Index == MorphineIndex ? prefab.soldierMophineDrop
                    : list != null && entry.Index < list.Count ? list[entry.Index] : null;
                if (template == null || SaveOf(template) == null) continue;
                var item = UnityEngine.Object.Instantiate(template, entry.Pos, entry.Rot);
                made.Add(item);
                SetSlot(item, template.layer, true, entry);
                _nOrphans++;
            }
        }

        /// <summary>The enemy respawned: what its last life left behind stays.</summary>
        internal static void KeepOrphans(string enemy) => _orphans.Remove(enemy);

        internal static void DropOrphans(string enemy)
        {
            if (!_orphans.Remove(enemy, out var made)) return;
            foreach (var go in made) if (go != null) UnityEngine.Object.Destroy(go);
        }

        private static Entry? FindEntry(State state, byte index)
        {
            foreach (var entry in state.Entries)
                if (entry.Index == index && !_taken.Contains(entry.Guid)) return entry;
            return null;
        }

        private static ObjectStateSave SaveOf(GameObject go) =>
            go.GetComponent<ObjectStateSave>() ?? go.GetComponentInChildren<ObjectStateSave>(true);

        private static void SetSlot(GameObject go, int layer, bool detach, Entry? entry)
        {
            if (go == null) return;
            try
            {
                var oss = SaveOf(go);
                if (oss != null && _taken.Contains(oss.GetGuid() ?? "")) return;   // still flying to whoever took it, then switched off
                if (!entry.HasValue && go.activeSelf) go.SetActive(false);
                var t = go.transform;
                if (detach && t.parent != null) t.SetParent(null);
                if (!entry.HasValue) return;

                var item = entry.Value;
                if (oss == null)
                {
                    if (go.activeSelf) go.SetActive(false);
                    return;
                }
                if (oss.guid != item.Guid) oss.guid = item.Guid;
                if (detach)   // morphine stays on the corpse, and the corpse's pose is synced
                {
                    if ((t.position - item.Pos).sqrMagnitude > 0.000001f) t.position = item.Pos;
                    if (Quaternion.Angle(t.rotation, item.Rot) > 0.1f) t.rotation = item.Rot;
                }
                if (go.layer != layer) go.layer = layer;
                if (!go.activeSelf) go.SetActive(true);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[enemy loot] apply slot threw: " + e.Message);
                try { if (go != null && go.activeSelf) go.SetActive(false); }
                catch (Exception hide) { MelonLogger.Warning("[enemy loot] hide slot threw: " + hide.Message); }
            }
        }

        internal static void HostCapture(string guid, NPC npc)
        {
            if (IsDisabled) return;
            try
            {
                var slots = ReadSlots(npc);
                if (slots.Items.Length == 0 && slots.Morphine == null) return;
                _host[guid] = (npc, slots);
                _queued.Add(guid);
                _nCaptured++;
                var morphine = slots.Morphine;
                if (morphine != null && !morphine.activeSelf && PlayerSync.AnyTeammateLow()) morphine.SetActive(true);
                foreach (var go in slots.Items) TagActive(go);
                TagActive(morphine);
            }
            catch (Exception e) { MelonLogger.Warning("[enemy loot] capture threw: " + e.Message); }
        }

        private static string TagActive(GameObject go)
        {
            if (go == null || !go.activeSelf) return null;
            var oss = SaveOf(go);
            if (oss == null) return null;
            string guid = oss.GetGuid();
            if (string.IsNullOrEmpty(guid)) oss.guid = guid = Guid.NewGuid().ToString("N").Substring(0, 8);
            return guid;
        }

        private static void CaptureEntry(State state, GameObject go, byte index)
        {
            string guid = TagActive(go);
            if (guid == null || _taken.Contains(guid)) return;
            var t = go.transform;
            state.Entries.Add(new Entry { Index = index, Guid = guid, Pos = t.position, Rot = t.rotation });
        }

        internal static void HostForget(string guid)
        {
            _host.Remove(guid);
            _queued.Remove(guid);
        }

        internal static void HostClear()
        {
            _host.Clear();
            _queued.Clear();
        }

        internal static void HostFlush(byte epoch, bool all)
        {
            if (IsDisabled || (!all && _queued.Count == 0)) return;
            try
            {
                var w = new NetDataWriter();
                int count = 0;
                IEnumerable<string> guids = all ? _host.Keys : _queued;
                foreach (string guid in guids)
                {
                    var rec = _host[guid];
                    State state;
                    try
                    {
                        state = new State();
                        for (int i = 0; i < rec.Slots.Items.Length && i < MorphineIndex; i++)
                            CaptureEntry(state, rec.Slots.Items[i], (byte)i);
                        CaptureEntry(state, rec.Slots.Morphine, MorphineIndex);
                    }
                    catch (Exception e) { MelonLogger.Warning("[enemy loot] read live state threw: " + e.Message); continue; }

                    if (count == 0)
                    {
                        w.Reset();
                        w.Put((byte)PacketType.NpcLoot); w.Put(epoch); w.Put((byte)0);
                    }
                    w.Put(guid);
                    w.Put((ushort)state.Entries.Count);
                    foreach (var entry in state.Entries)
                    {
                        w.Put(entry.Index); w.Put(entry.Guid);
                        w.Put(entry.Pos.x); w.Put(entry.Pos.y); w.Put(entry.Pos.z);
                        w.Put(entry.Rot.x); w.Put(entry.Rot.y); w.Put(entry.Rot.z); w.Put(entry.Rot.w);
                    }
                    if (++count == MaxEnemies) { Send(w, count); count = 0; }
                }
                if (count > 0) Send(w, count);
                _queued.Clear();
            }
            catch (Exception e) { MelonLogger.Warning("[enemy loot] send threw: " + e.Message); }
        }

        private static void Send(NetDataWriter w, int count)
        {
            w.Data[2] = (byte)count;
            CoopNet.SendReliable(w);
            _nSent += count;
        }

        internal static (string Guid, State State)[] ReadStates(NetDataReader r)
        {
            int count = r.GetByte();
            if (count == 0 || count > MaxEnemies) return null;
            var states = new (string, State)[count];
            for (int i = 0; i < count; i++)
            {
                string guid = r.GetString();
                int entries = r.GetUShort();
                if (string.IsNullOrEmpty(guid) || entries > MaxEntries) return null;
                var state = new State();
                var indices = new HashSet<byte>();
                for (int j = 0; j < entries; j++)
                {
                    byte index = r.GetByte();
                    string itemGuid = r.GetString();
                    if (string.IsNullOrEmpty(itemGuid) || !indices.Add(index) || r.AvailableBytes < 28) return null;
                    state.Entries.Add(new Entry
                    {
                        Index = index, Guid = itemGuid,
                        Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                        Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat())
                    });
                }
                states[i] = (guid, state);
            }
            _nReceived += count;
            return states;
        }

        internal static void NoteTaken(string guid)
        {
            if (!IsDisabled && CoopNet.IsRunning && !string.IsNullOrEmpty(guid)) _taken.Add(guid);
        }

        internal static void OnSceneInitialized()
        {
            // Corpses of the new level may have died already (NPC.Start runs before this), and their morphine is known only here.
            foreach (var kv in new List<KeyValuePair<int, Slots>>(_clientSlots))
                if (kv.Value.Npc == null) _clientSlots.Remove(kv.Key);
            _taken.Clear();
            _orphans.Clear();
            HostClear();
        }

        internal static void OnSessionEnded()
        {
            OnSceneInitialized();
            _clientSlots.Clear();
            _nCaptured = _nSent = _nReceived = _nApplied = _nOrphans = 0;
        }

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["disabled"] = IsDisabled, ["captured"] = _nCaptured, ["sent"] = _nSent,
            ["received"] = _nReceived, ["applied"] = _nApplied, ["orphans"] = _nOrphans,
        };
    }
}
