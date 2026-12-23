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
    internal static class TankSync
    {
        internal static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_TANK_SYNC") == "1";
        private const string GuidPrefix = "tank:", NamePrefix = "NPC_Tank_";
        private static readonly Dictionary<string, (TankZombie Tank, NPC Npc)> _tanks =
            new Dictionary<string, (TankZombie, NPC)>();
        private static readonly List<Transform> _targets = new List<Transform>();
        private static readonly Dictionary<int, string> _guids = new Dictionary<int, string>();   // NPC instance id -> guid
        private static readonly List<string> _gone = new List<string>();
        private static bool _scanned, _rescanned;
        private static float _rescanAt;
        private static float _hostOnAt, _offSince, _offCheckedAt = -10f;   // client: last "group is on" from the host; since when ours is off
        private static float _nextState;
        private static int _sentOn = -1;
        private static int _wokeFrame = -1;
        internal const byte Sound = 1, SuspenseSound = 2;
        private const byte Slow = 3, GroupState = 4;
        private const float NoiseRangeSq = 60f * 60f;
        private static GameObject _alertMusic;
        private static bool _alertMusicOn;
        private static int _eventErrors;

        internal static long NoiseOverrides, SoundsSent, SoundsReceived, SoundsDropped;
        internal static long SlowsSent, SlowsReceived, SlowsApplied, SlowsSkipped;
        internal static string LastSoundName;
        internal static bool CanSend => !Disabled && CoopNet.IsHost && CoopNet.HasPeer && SceneSync.SameScene;

        internal static bool IsNear(Vector3 a, Vector3 b) => (a - b).sqrMagnitude <= NoiseRangeSq;

        internal static bool WantsNoise(Vector3 pos, Player player, bool localNoise) =>
            (localNoise && !DownedState.IsDowned && !player.IsDead && IsNear(player.transform.position, pos))
            || (!SceneSync.Apart && PlayerSync.AnyTeammateSprintingNear(pos, NoiseRangeSq));

        private static bool Finite(Vector3 pos) =>
            float.IsFinite(pos.x) && float.IsFinite(pos.y) && float.IsFinite(pos.z);

        private static NetDataWriter EventPacket(byte kind, Vector3 pos)
        {
            var w = new NetDataWriter();
            w.Put((byte)PacketType.TankEvent);
            w.Put(SaveSync.HostWorld);
            w.Put(kind);
            w.Put(pos.x); w.Put(pos.y); w.Put(pos.z);
            return w;
        }

        internal static void SendSound(byte kind, Vector3 pos, string name, bool longRange)
        {
            if (!CanSend) return;
            if (!Finite(pos) || string.IsNullOrEmpty(name)) { SoundsDropped++; return; }
            var w = EventPacket(kind, pos);
            w.Put(name);
            w.Put((byte)(longRange ? 1 : 0));
            CoopNet.SendReliable(w);
            SoundsSent++;
            LastSoundName = name;
        }

        internal static void SendSlow(Vector3 pos, float duration)
        {
            if (!CanSend || !Finite(pos) || !float.IsFinite(duration)) return;
            var w = EventPacket(Slow, pos);
            w.Put(duration);
            CoopNet.SendReliable(w);
            SlowsSent++;
        }

        /// <summary>Host, every enemy tick: tell the client once a second (and on a change) whether the tank group is on.</summary>
        internal static void HostTick()
        {
            if (!CanSend || _tanks.Count == 0) { _sentOn = -1; return; }
            bool living = false, on = false;
            foreach (var entry in _tanks.Values)
            {
                if (entry.Npc == null) continue;
                bool dead = entry.Npc.GetIsDead(), active = entry.Npc.gameObject.activeInHierarchy;
                if (dead && living) continue;               // a corpse only speaks for the group when no living tank does
                if (!dead && !living) { living = true; on = false; }
                on |= active;
            }
            float now = Time.realtimeSinceStartup;
            if (_sentOn == (on ? 1 : 0) && now < _nextState) return;
            _sentOn = on ? 1 : 0; _nextState = now + 1f;
            var w = EventPacket(GroupState, Vector3.zero);
            w.Put((byte)(on ? 1 : 0));
            CoopNet.SendReliable(w);
        }

        internal static void OnEvent(NetDataReader r)
        {
            if (Disabled || !CoopNet.IsClient || r.AvailableBytes < 5) return;
            int round = r.GetInt();
            byte kind = r.GetByte();
            if (kind == GroupState)
            {
                if (SaveSync.IsBehindHostWorld(round) || EnemySync.Alone || r.AvailableBytes < 13) return;
                r.SkipBytes(12);
                _hostOnAt = r.GetByte() == 1 ? Time.realtimeSinceStartup : 0f;
                return;
            }
            bool sound = kind == Sound || kind == SuspenseSound;
            if (!sound && kind != Slow) return;
            if (sound) SoundsReceived++; else SlowsReceived++;

            bool applied = false;
            try
            {
                if (SaveSync.IsBehindHostWorld(round) || EnemySync.Alone || SceneSync.LoadingLocally || r.AvailableBytes < 12) return;
                var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                if (!Finite(pos)) return;
                if (sound)
                {
                    if (r.AvailableBytes < 3 || !r.TryGetString(out string name) || string.IsNullOrEmpty(name) || r.AvailableBytes < 1) return;
                    byte longRange = r.GetByte();
                    if (longRange > 1) return;
                    LastSoundName = name;
                    if (kind == SuspenseSound) StopSuspense();
                    applied = TankDetours.PlaySound(name, pos, longRange != 0);
                }
                else
                {
                    if (r.AvailableBytes < 4) return;
                    float duration = r.GetFloat();
                    var player = Player.instance;
                    if (!float.IsFinite(duration) || player == null || !IsNear(player.transform.position, pos)) return;
                    applied = TankDetours.ReduceSpeed(duration);
                }
            }
            catch (Exception e)
            {
                if (_eventErrors++ < 5) MelonLogger.Warning("[tank] event threw: " + e.Message);
            }
            finally
            {
                if (sound) { if (!applied) SoundsDropped++; }
                else if (applied) SlowsApplied++;
                else SlowsSkipped++;
            }
        }

        private static void StopSuspense()
        {
            EnsureScanned();
            foreach (var entry in _tanks.Values)
            {
                if (entry.Tank == null) continue;
                entry.Tank.StopSusSound(); // The suspense names are shared by both tanks.
                return;
            }
        }

        internal static void UpdateAlertMusic(GameObject music, bool alert)
        {
            if (Disabled) return;
            bool changed = music != null && music != _alertMusic;
            if (changed)
            {
                ClearAlertMusic();
                _alertMusic = music;
            }
            if (_alertMusic == null || (!changed && _alertMusicOn == alert)) return;
            if (_alertMusic.activeSelf != alert) _alertMusic.SetActive(alert);
            _alertMusicOn = alert;
        }

        internal static void ClearAlertMusic()
        {
            if (_alertMusicOn && _alertMusic != null && _alertMusic.activeSelf) _alertMusic.SetActive(false);
            _alertMusic = null;
            _alertMusicOn = false;
        }

        internal static string GuidOf(NPC npc)
        {
            if (Disabled || npc == null || npc.spawner != null) return null;
            int id = npc.GetInstanceID();
            if (_guids.TryGetValue(id, out var known)) return known;   // NPC.Die destroys the TankZombie: a corpse keeps its id
            if (npc.GetComponent<TankZombie>() == null) return null;
            string name = npc.gameObject.name;
            return _guids[id] = GuidPrefix + (name.StartsWith(NamePrefix, StringComparison.Ordinal) ? name.Substring(NamePrefix.Length) : name);
        }

        internal static bool IsTankGuid(string guid) => guid != null && guid.StartsWith(GuidPrefix, StringComparison.Ordinal);

        internal static void ActiveNpcs(List<NPC> into)
        {
            into.Clear();
            if (Disabled) return;
            EnsureScanned();
            foreach (var entry in _tanks.Values)
                if (entry.Npc != null && entry.Npc.gameObject.activeInHierarchy) into.Add(entry.Npc);
        }

        /// <summary>Bench: every scene tank, inactive and dead ones too (their TankZombie is gone).</summary>
        internal static IEnumerable<(string Guid, TankZombie Tank, NPC Npc)> All()
        {
            if (!Disabled) EnsureScanned();
            foreach (var kv in _tanks) if (kv.Value.Npc != null) yield return (kv.Key, kv.Value.Tank, kv.Value.Npc);
        }

        internal static NPC Find(string guid)
        {
            if (Disabled || !IsTankGuid(guid)) return null;
            EnsureScanned();
            return _tanks.TryGetValue(guid, out var entry) ? entry.Npc : null;
        }

        private static void EnsureScanned()
        {
            float now = Time.realtimeSinceStartup;
            if (!_scanned)
            {
                Scan();
                _scanned = true;
                _rescanAt = now + 3f;
                return;
            }
            if (!_rescanned && now >= _rescanAt)
            {
                Scan();
                _rescanned = true;
                return;
            }
            foreach (var entry in _tanks.Values)
            {
                if (entry.Npc != null) continue;
                Scan();
                return;
            }
        }

        private static void Scan()
        {
            _gone.Clear();
            foreach (var kv in _tanks) if (kv.Value.Npc == null) _gone.Add(kv.Key);
            foreach (var guid in _gone) _tanks.Remove(guid);
            foreach (var tank in Resources.FindObjectsOfTypeAll<TankZombie>())
            {
                if (tank == null) continue;
                var go = tank.gameObject;
                if (go == null || !go.scene.IsValid() || !go.scene.isLoaded) continue;
                var npc = go.GetComponent<NPC>();
                string guid = GuidOf(npc);
                if (guid != null) _tanks[guid] = (tank, npc);
            }
        }

        // Waking one tank can activate its partner in the same group before either Start runs.
        internal static bool WokeThisFrame => _wokeFrame == Time.frameCount;

        internal static void Wake(NPC npc)
        {
            if (Disabled || npc == null || npc.gameObject.activeInHierarchy) return;
            // SaveSystem.LoadGame destroys every active NPC of the fresh scene: a tank woken before it is gone for good.
            if (WorldSync.InGraceNow || SaveSync.LoadInFlight || SceneSync.LoadingLocally) return;
            // Mirrors and corpse records outlive the group ("Tower Deactivate Trigger" switches it off), so only the host's word counts,
            // given well after we first saw it off: an older one may have crossed the switch-off on the wire.
            float now = Time.realtimeSinceStartup;
            if (now - _offCheckedAt > 1f) _offSince = now;
            _offCheckedAt = now;
            if (_hostOnAt < _offSince + 1.5f) return;
            _wokeFrame = Time.frameCount;
            for (var t = npc.transform; t != null && !t.gameObject.activeInHierarchy; t = t.parent)
                if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
        }

        internal static Transform TargetFor(NPC npc)
        {
            var local = Player.instance;
            var fallback = local != null ? local.transform : null;
            if (Disabled || npc == null || EnemySync.Alone) return fallback;

            PlayerSync.PopulatePlayerTargets(_targets);
            Vector3 pos = npc.transform.position;
            Transform best = fallback;
            float bestDistSq = float.MaxValue;
            foreach (var target in _targets)
            {
                if (target == null) continue;
                float distSq = (target.position - pos).sqrMagnitude;
                if (distSq >= bestDistSq) continue;
                bestDistSq = distSq;
                best = target;
            }
            return best;
        }

        internal static bool MayAlert(NPC npc)
        {
            if (Disabled || npc == null) return true;
            var tank = npc.GetComponent<TankZombie>();
            if (tank == null) return true;
            if (tank.isFlee) return false;
            var partner = tank.partner;
            var partnerNpc = partner != null ? partner.npc : null;
            return partnerNpc == null || !partnerNpc.IsAlert;
        }

        /// <summary>New scene only: a corpse has no TankZombie to be found by again.</summary>
        internal static void Clear()
        {
            ClearAlertMusic();
            _hostOnAt = _offSince = 0f; _offCheckedAt = -10f; _sentOn = -1;
            _tanks.Clear();
            _guids.Clear();
            _targets.Clear();
            _scanned = _rescanned = false;
            _wokeFrame = -1;
        }
    }

    [HarmonyPatch(typeof(TankZombie), nameof(TankZombie.Update))]
    internal static class TankZombie_Update_Patch
    {
        [HarmonyPrepare]
        private static bool Prepare() => !TankSync.Disabled;

        private static bool Prefix(TankZombie __instance)
        {
            if (TankSync.Disabled) return true;
            if (Debugging.AiTest.AiPaused) return false;
            if (CoopNet.IsRunning && CoopNet.IsClient) return EnemySync.Alone;
            if (CoopNet.IsRunning && CoopNet.IsHost)
            {
                var target = TankSync.TargetFor(__instance.npc);
                if (__instance.player != target) __instance.player = target;
                return true;
            }

            var local = Player.instance;
            if (__instance.player == null && local != null) __instance.player = local.transform;
            return true;
        }
    }
}
