using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Client: a small file with the bag as it is NOW (the save's key names), so a catch-up load (rejoin) does not bring
// back the bag of the host's last save while the host's world has run on. Pieces:
//   * recording - while linked and in the host's world, every change goes to <co-op folder>\livebag.json
//   * world id  - the host's id per world load (LoadBegin); a copy only counts for the same one
//   * away      - leaving freezes the copy: what the client does on its own afterwards does not count
// SaveSync.MergeAndStage lays it over the profile in a catch-up round only. A coordinated reload never uses it.
// Kill switch: IBMP_NO_LIVE_BAG=1.
namespace IronBlightMP.Sync
{
    internal static class LiveBag
    {
        private static bool Disabled => (_disabled ??= Environment.GetEnvironmentVariable("IBMP_NO_LIVE_BAG") == "1") || SaveSync.Disabled;
        private static bool? _disabled;
        /// <summary>Client of a separate host only: loopback is one process with one bag.</summary>
        internal static bool Active => !Disabled && CoopNet.IsClient && !CoopNet.IsLoopback;

        private const float TickInterval = 0.25f;
        private const float RestoreTimeout = 10f;   // no restore hook for this Player: take its inventory as it is
        private const float WarnInterval = 5f;
        private const float SilentHost = 5f;        // quitting on a dead link that is not reported yet (Steam, up to 60 s) is no clean leave

        private static JsonObject _copy;     // the bag plus _world, _campaign, _at
        private static string _lastJson;     // bag part of the last record
        // Changes since the host's last packet (plus the one before): a lost link goes back to what the host could have seen.
        private static readonly List<(float time, JsonObject copy)> _history = new List<(float, JsonObject)>();
        private static string _world;        // the host's world we stand in, null = unknown
        private static bool _away = true;    // left the host's world (or never entered it): nothing is recorded
        private static bool _stripped;
        private static int _restoredPlayer, _seenPlayer;
        private static float _seenAt, _nextTick, _lastWarn = -100f;

        private static float Now => Time.realtimeSinceStartup;
        private static void Log(string m) => MelonLogger.Msg("[livebag] " + m);
        private static void Warn(string m)
        {
            if (Now - _lastWarn < WarnInterval) return;
            _lastWarn = Now;
            MelonLogger.Warning("[livebag] " + m);
        }

        internal static bool Away => Active && _away;
        internal static bool HasCopy => _copy != null;
        /// <summary>The last TryGet left the keys and single-use tools with the host.</summary>
        internal static bool Stripped => _stripped;

        private static string FilePath => Path.Combine(SaveSync.CoopFolder, "livebag.json");

        internal static void Tick()
        {
            if (!Active || !CoopNet.IsRunning) return;
            if (Now < _nextTick) return;
            _nextTick = Now + TickInterval;
            try
            {
                TrackPlayer();
                if (_world != null && !_away && !CoopNet.HasPeer) { Freeze(graceful: false); return; }
                if (CanRecord(duringLoad: false)) Record();
                while (_history.Count > 1 && _history[1].time <= CoopNet.LastHostPacket) _history.RemoveAt(0);
            }
            catch (Exception e) { Warn("tick threw: " + e.Message); }
        }

        private static void TrackPlayer()
        {
            var p = Player.instance;
            if (p == null || SaveSync.LocalLoading) { _seenPlayer = 0; return; }
            int id = p.GetInstanceID();
            if (id != _seenPlayer) { _seenPlayer = id; _seenAt = Now; }
            else if (id != _restoredPlayer && Now - _seenAt >= RestoreTimeout)
            {
                _restoredPlayer = id;
                Log("inventory restore hook timed out; recording the inventory as it is");
            }
        }

        private static bool CanRecord(bool duringLoad)
        {
            if (_away || _world == null || !CoopNet.HasPeer) return false;
            if (!duringLoad && SaveSync.LocalLoading) return false;
            if (string.IsNullOrEmpty(SceneSync.LocalScene) || SceneSync.LocalScene == "MainMenu") return false;
            return BagRestored;
        }

        /// <summary>The game has filled this Player's bag. A save taken before that would hold an empty one.</summary>
        internal static bool BagRestored
        {
            get
            {
                if (!Active) return true;
                var p = Player.instance;
                return p != null && p.GetInstanceID() == _restoredPlayer;
            }
        }

        private static void Record()
        {
            var bag = Build();
            if (bag == null) return;
            string json = bag.ToJsonString();
            if (json == _lastJson) return;
            _lastJson = json;
            bag["_world"] = _world;
            bag["_campaign"] = SaveSync.ClientCampaign ?? "";
            bag["_at"] = DateTime.Now.ToString("s");
            _copy = bag;
            _history.Add((Now, bag));
            Write();
        }

        /// <summary>The bag as SaveGame would write it (SaveData's key names); null without a player or inventory.</summary>
        private static JsonObject Build()
        {
            var player = Player.instance;
            var inv = PlayerInventory.instance;
            var handler = PuzzleKeyHandler.instance;
            if (player == null || inv == null || handler == null) return null;

            var o = new JsonObject();
            var names = new JsonArray();
            var items = inv.items;
            if (items != null)
            {
                int n = items.Count;
                for (int i = 0; i < n; i++)
                {
                    var it = items[i];
                    if (it != null) names.Add(it.itemName);
                }
            }
            o["itemNames"] = names;

            static int InGun(Gun g) => g != null ? g.ammoCount : 0;
            o["pistolAmmoCountInGun"] = InGun(inv.pistol);
            o["doubleBarrelAmmoCountInGun"] = InGun(inv.doubleBarrel);
            o["smgAmmoCountInGun"] = InGun(inv.smg);
            o["boltActionAmmoCountInGun"] = InGun(inv.boltAction);
            o["revolverAmmoCountInGun"] = InGun(inv.revolver);
            o["pipeAmmoCountInGun"] = InGun(inv.pipe);
            o["spadeAmmoCountInGun"] = InGun(inv.spade);
            o["clubAmmoCountInGun"] = InGun(inv.club);
            o["pumpActionAmmoCountInGun"] = InGun(inv.pumpAction);
            o["pp91AmmoCountInGun"] = InGun(inv.pp91);
            o["sr3mAmmoCountInGun"] = InGun(inv.sr3m);
            o["pistolAmmoCount"] = inv.pistolAmmoCount;
            o["shotgunAmmoCount"] = inv.shotgunAmmoCount;
            o["smgAmmoCount"] = inv.smgAmmoCount;
            o["rifleAmmoCount"] = inv.rifleAmmoCount;
            o["revolverAmmoCount"] = inv.revolverAmmoCount;
            o["assaultRifleAmmoCount"] = inv.assaultRifleAmmoCount;
            o["backpackType"] = inv.backpackType.ToString();

            var quick = new JsonArray();
            var slots = inv.quickSlotGuns;
            if (slots != null)
                for (int i = 0; i < slots.Length; i++)
                {
                    var g = slots[i];
                    quick.Add(g != null ? g.itemName : "");
                }
            o["quickSlotGunNames"] = quick;
            o["allowSmgAmmo"] = player.allowSmgAmmo;

            var attachments = new JsonArray();
            var active = player.activeAttachments;
            if (active != null)
            {
                int n = active.Count;
                for (int i = 0; i < n; i++) attachments.Add(active[i].ToString());
            }
            o["playerActiveAttachments"] = attachments;

            var doorKeys = new JsonArray();
            var keys = player.collectedKeys;
            if (keys != null)
                foreach (var k in keys) doorKeys.Add(k.ToString());
            o["collectedKeys"] = doorKeys;

            var tools = new JsonArray();
            var owned = handler.ownedKeyTypes;
            if (owned != null)
            {
                int n = owned.Count;
                for (int i = 0; i < n; i++) tools.Add(owned[i].ToString());
            }
            o["ownedPuzzleKeys"] = tools;
            return o;
        }

        private static void Write()
        {
            if (_copy == null || CoopNet.RemoteKey == null) return;
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path + ".tmp", _copy.ToJsonString());
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) { Warn("write failed: " + e.Message); }
        }

        /// <summary>Stop recording: we left the host's world. Without a goodbye of our own, what changed after the
        /// host's last packet never reached it.</summary>
        private static void Freeze(bool graceful)
        {
            _away = true;
            _world = null;
            if (_history.Count == 0) { Log("left the host's world (nothing recorded in it)"); return; }
            int i = _history.Count - 1;
            if (!graceful)
                while (i > 0 && _history[i].time > CoopNet.LastHostPacket) i--;
            var (time, copy) = _history[i];
            if (!ReferenceEquals(copy, _copy)) { _copy = copy; Write(); }
            Log($"left the host's world ({(graceful ? "leaving" : "link lost")}): bag kept as of {Now - time:0.0}s ago, {Count(copy)} item(s)");
        }

        private static int Count(JsonObject bag) => bag?["itemNames"] is JsonArray a ? a.Count : 0;

        internal static void OnInventoryRestored(Player player)
        {
            if (Disabled || player == null) return;
            _restoredPlayer = player.GetInstanceID();
        }

        /// <summary>A new link: read the copy of this host; it stays frozen until a load puts us into its world.</summary>
        internal static void OnWelcome()
        {
            if (!Active) return;
            _copy = null; _away = true; _world = null; _lastJson = null;
            _history.Clear();
            try
            {
                if (File.Exists(FilePath))
                {
                    _copy = JsonNode.Parse(File.ReadAllText(FilePath))?.AsObject();
                    Log($"loaded the live bag for this host ({Count(_copy)} item(s), from {_copy?["_at"]})");
                }
            }
            catch (Exception e) { Warn("load failed: " + e.Message); _copy = null; }
        }

        /// <summary>A load's scene is up: we stand in the host's world <paramref name="world"/>.</summary>
        internal static void OnWorldCommitted(string world)
        {
            if (!Active) return;
            _world = string.IsNullOrEmpty(world) ? null : world;
            _away = false;
            _lastJson = null;
            _history.Clear();
        }

        /// <summary>A load was abandoned half way: which world we are in is unknown.</summary>
        internal static void OnWorldLost()
        {
            if (Active) _world = null;
        }

        /// <summary>CoopNet.Stop, before the link is torn down.</summary>
        internal static void OnNetStopped()
        {
            if (!Active) return;
            try
            {
                if (_away) return;
                bool linked = _world != null && CoopNet.HasPeer && Now - CoopNet.LastHostPacket < SilentHost;
                if (linked && CanRecord(duringLoad: false)) Record();
                Freeze(graceful: linked);
            }
            catch (Exception e) { Warn("net stop threw: " + e.Message); }
        }

        /// <summary>The bag to lay over a catch-up load into the host's world <paramref name="world"/> (no _ keys).</summary>
        internal static bool TryGet(string world, out JsonObject bag)
        {
            bag = null;
            _stripped = false;
            if (!Active) return false;
            try
            {
                // Still linked: the client could act between LoadBegin and now.
                if (CanRecord(duringLoad: true)) Record();
                if (string.IsNullOrEmpty(world) || _copy == null || _copy["_world"]?.GetValue<string>() != world) return false;
                var copy = JsonNode.Parse(_copy.ToJsonString()).AsObject();
                if (_away && !KeyItemSync.IsDisabled)
                {   // the host took these over when we left (or has used them since)
                    copy["collectedKeys"] = new JsonArray();
                    var tools = new JsonArray();
                    if (copy["ownedPuzzleKeys"] is JsonArray owned)
                        foreach (var node in owned)
                        {
                            string name = node?.GetValue<string>();
                            if (name != null && !KeyItemSync.IsSingleUseName(name)) tools.Add(name);
                        }
                    copy["ownedPuzzleKeys"] = tools;
                    _copy = copy;
                    _stripped = true;
                }
                bag = new JsonObject();
                foreach (var kv in copy)
                    if (!kv.Key.StartsWith("_")) bag[kv.Key] = kv.Value == null ? null : JsonNode.Parse(kv.Value.ToJsonString());
                return true;
            }
            catch (Exception e) { Warn("reading the live bag threw: " + e.Message); bag = null; return false; }
        }

        /// <summary>Bench (AiTest livebag).</summary>
        internal static Dictionary<string, object> Bench()
        {
            bool hasFile = false;
            try { hasFile = CoopNet.RemoteKey != null && File.Exists(FilePath); } catch { }
            return new Dictionary<string, object>
            {
                ["away"] = _away, ["world"] = _world, ["hasFile"] = hasFile, ["historyCount"] = _history.Count,
                ["copy"] = _copy?.ToJsonString(), ["current"] = Build()?.ToJsonString(),
            };
        }
    }
}
