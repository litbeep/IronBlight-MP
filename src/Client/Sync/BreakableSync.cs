using System;
using System.Collections.Generic;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Hooks;
using IronBlightMP.Net;
using Kind = IronBlightMP.Sync.WorldSync.Kind;

// Breakables: doors, bottles and other DamageableObjects that are not enemies.
//
// Every hit runs at once on the machine that made it. The host's health is the one that counts: a client reports the
// damage of each hit, the host answers with the health that is left (absolute, in order), and a break by anyone is final.
// Rats, cockroaches and crows move on their own on each machine, so they stay local.

namespace IronBlightMP.Sync
{
    internal static class BreakableSync
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_BREAKABLE_SYNC") == "1";
        private static readonly Dictionary<string, DamageableObject> _byKey = new Dictionary<string, DamageableObject>();
        private static readonly Dictionary<int, (DamageableObject Object, float Health)> _pending =
            new Dictionary<int, (DamageableObject, float)>();
        private static readonly HashSet<string> _touched = new HashSet<string>();
        private static float _nextRebuild;
        private static int _nSent, _nReceived, _nBroke, _nEnemySkipped;

        private static bool InLocalScene(DamageableObject d) => d != null && d.gameObject.scene.name == SceneSync.LocalScene;

        internal static string KeyOf(DamageableObject d)
        {
            if (d == null || d.npc != null || d.isCritter || d.objectToDestroy == null) return null;
            if (!InLocalScene(d) || d.GetComponentInParent<Bird>(true) != null) return null;
            var save = d.GetComponentInParent<ObjectStateSave>(true);
            var mapped = save != null ? save.damageableObject : null;
            if (mapped == null || mapped.GetInstanceID() != d.GetInstanceID()) return null;
            string key = save.GetGuid();
            return string.IsNullOrEmpty(key) ? null : key;
        }

        private static DamageableObject Find(string key)
        {
            if (_byKey.TryGetValue(key, out var d) && InLocalScene(d)) return d;
            if (Time.realtimeSinceStartup < _nextRebuild) return null;
            _nextRebuild = Time.realtimeSinceStartup + 1f;
            _byKey.Clear();
            foreach (var x in UnityEngine.Object.FindObjectsOfType<DamageableObject>(true))
            {
                string guid = KeyOf(x);
                if (guid != null) _byKey[guid] = x;
            }
            return _byKey.TryGetValue(key, out d) ? d : null;
        }

        internal static void Settle(DamageableObject d)
        {
            if (_pending.Count == 0 || d == null) return;
            int id = d.GetInstanceID();
            if (!_pending.TryGetValue(id, out var pending) || pending.Object != d || d.col == null) return;
            d.health = pending.Health;
            if (pending.Health < 0f) d.col.enabled = false;
            _pending.Remove(id);
        }

        // Start fills col and resets health, so keep values for sleeping copies until then.
        private static float Health(DamageableObject d)
        {
            float health = d.health;
            if (d.col != null || health < 0f) return health;
            return _pending.TryGetValue(d.GetInstanceID(), out var pending) && pending.Object == d ? pending.Health : d.baseHealth;
        }

        private static void SetHealth(DamageableObject d, float health)
        {
            if (d.col != null) d.health = health;
            else
            {
                _pending[d.GetInstanceID()] = (d, health);
                if (health < 0f)
                {
                    var col = d.GetComponent<Collider>();
                    if (col != null) col.enabled = false;
                }
            }
        }

        internal static bool BeforeHit(DamageableObject d, float damage, float penetration, bool shake, out float before)
        {
            Settle(d);
            before = float.NaN;
            if (Disabled || !CoopNet.IsRunning || damage == 0f || SceneSync.LoadingLocally || SaveSync.LoadInFlight || KeyOf(d) == null)
                return true;
            // Only NPC.AttackDoor asks for a shake with penetration 1. Our copy of the enemy must not hit too: the host's BreakHit follows.
            if (!CoopNet.IsHost && CoopNet.HasPeer && SceneSync.SameScene && shake && penetration == 1f && damage > 0f)
            {
                _nEnemySkipped++;
                return false;
            }
            if (d.col == null) return true;   // never started: the game itself ignores hits on such a door
            before = d.health;
            return true;
        }

        internal static void AfterHit(DamageableObject d, float before, bool isFirst, bool shake)
        {
            Settle(d);
            if (float.IsNaN(before) || d == null || !CoopNet.IsRunning || SceneSync.LoadingLocally || SaveSync.LoadInFlight) return;
            float after = d.health;
            if (!(after < before) || before < 0f) return;
            string key = KeyOf(d);
            if (key == null) return;
            SetHealth(d, after);
            bool broke = before > 0f && after <= 0f;
            if (broke)
            {
                _nBroke++;
                MelonLogger.Msg($"[break] local {key} ({d.name})");
            }
            if (CoopNet.IsHost) _touched.Add(key);
            if (!CoopNet.HasPeer || !SceneSync.SameScene) return;
            if (broke) Send(key, Kind.Broke, 0);
            else if (CoopNet.IsHost) Send(key, isFirst ? Kind.BreakHit : Kind.BreakSet, Pack(after, isFirst && shake));
            else Send(key, Kind.BreakReq, Pack(before - after, !isFirst));
        }

        private static int Pack(float value, bool flag) =>
            BitConverter.SingleToInt32Bits(value) | (flag ? int.MinValue : 0);

        private static void Send(string key, Kind kind, int state)
        {
            CoopNet.SendObjectState(key, (byte)kind, state);
            _nSent++;
        }

        internal static void ApplyRemote(string key, Kind kind, int state, int peerId, bool replay)
        {
            if (Disabled || string.IsNullOrEmpty(key)) return;
            if (kind == Kind.BreakReq && (!CoopNet.IsHost || !SceneSync.SameScene || SceneSync.LoadingLocally || SaveSync.Loading)) return;
            try
            {
                var d = Find(key);
                if (d == null) { MelonLogger.Warning($"[break] remote {kind} for unknown breakable {key}"); return; }
                Settle(d);
                _nReceived++;
                if (kind == Kind.Broke)
                {
                    Break(d, replay);
                    return;
                }

                float value = BitConverter.Int32BitsToSingle(state & int.MaxValue);
                if (float.IsNaN(value)) return;
                float health = Health(d);
                if (kind == Kind.BreakReq)
                {
                    if (value > 0f && float.IsFinite(value)) ApplyRequest(d, key, health, value, state < 0, peerId);
                }
                else if (health >= 0f)
                {
                    SetHealth(d, value);
                    if (kind == Kind.BreakHit && !replay) PlayHit(d, state < 0);
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[break] apply {kind} on {key} threw: {e.Message}"); }
        }

        private static void ApplyRequest(DamageableObject d, string key, float health, float damage, bool silent, int peerId)
        {
            if (health < 0f)
            {
                CoopNet.SendObjectStateTo(peerId, key, (byte)Kind.Broke, 0);
                _nSent++;
                return;
            }
            float left = health - damage;
            if (damage >= left)
            {
                if (Break(d, silent)) Send(key, Kind.Broke, 0);
                return;
            }
            SetHealth(d, left);
            _touched.Add(key);
            int state = Pack(left, false);
            CoopNet.SendObjectStateTo(peerId, key, (byte)Kind.BreakSet, state);
            CoopNet.RelayObjectState(key, (byte)(silent ? Kind.BreakSet : Kind.BreakHit), state, peerId);
            _nSent += 2;
            if (!silent) PlayHit(d, false);
        }

        private static void PlayHit(DamageableObject d, bool shake)
        {
            if (!d.gameObject.activeInHierarchy || d.col == null || !(d.health > 0f) || AudioManager.instance == null || Player.instance == null) return;
            CombatDamageDetours.TakeDamageOriginal(d, 0f, 1f, true, shake, isNonRandom: true);   // no damage: the game's own sound and shake
        }

        internal static bool Break(DamageableObject d, bool silent)
        {
            Settle(d);
            if (d == null || Health(d) < 0f) return false;
            if (CoopNet.IsHost && KeyOf(d) is string key) _touched.Add(key);
            if (d.objectToDestroy == null)
            {   // a scripted barricade: the game only opens its collider, then fails on the missing object
                var col = d.GetComponent<Collider>();
                if (col != null) col.enabled = false;
                SetHealth(d, -5f);
                return true;
            }
            bool fx = !silent && d.gameObject.activeInHierarchy && AudioManager.instance != null && Player.instance != null;
            float mult = d.damageMult, oldHealth = d.health;
            bool spawned = d.isDeathObjectsSpawned, broke = false;
            try
            {
                // A door at zero ignores TakeDamage, and a scripted door may have effectively infinite health.
                d.health = 1f;
                d.damageMult = 1f;
                if (!fx) d.isDeathObjectsSpawned = true;
                CombatDamageDetours.TakeDamageOriginal(d, 9999f, 1f, fx, false, isNonRandom: true);
                broke = d.health < 0f;
            }
            finally
            {
                d.damageMult = mult;
                if (!broke)
                {
                    d.health = oldHealth;
                    d.isDeathObjectsSpawned = spawned;
                }
            }
            if (!broke) return false;
            SetHealth(d, -5f);
            _nBroke++;
            MelonLogger.Msg($"[break] remote {d.name}");
            return true;
        }

        internal static void Tick()
        {
            if (!CoopNet.IsRunning)
            {
                if (_pending.Count != 0 || _touched.Count != 0 || _nextRebuild != 0f) OnWorldReset();
                return;
            }
            foreach (var entry in _pending)
            {
                var d = entry.Value.Object;
                if (d == null) _pending.Remove(entry.Key);
                else Settle(d);
            }
        }

        internal static void AddBreakEntries(List<ChangeLog.Entry> list)
        {
            if (Disabled) return;
            foreach (string key in _touched)
            {
                try
                {
                    var d = Find(key);
                    if (d == null) continue;
                    Settle(d);
                    float health = Health(d);
                    list.Add(new ChangeLog.Entry
                    {
                        Type = ChangeLog.TypeWorld, Key = key, Kind = (byte)(health < 0f ? Kind.Broke : Kind.BreakSet),
                        State = health < 0f ? 0 : Pack(health, false),
                    });
                }
                catch (Exception e) { MelonLogger.Warning($"[break] snapshot of {key} threw: {e.Message}"); }
            }
        }

        internal static void OnWorldReset()
        {
            _byKey.Clear(); _pending.Clear(); _touched.Clear();
            _nextRebuild = 0f;
        }

        internal static float BenchHealth(DamageableObject d) => Health(d);

        internal static Dictionary<string, object> Bench() => new Dictionary<string, object>
        {
            ["disabled"] = Disabled, ["host"] = CoopNet.IsHost, ["touched"] = _touched.Count, ["pending"] = _pending.Count,
            ["sent"] = _nSent, ["received"] = _nReceived, ["broke"] = _nBroke, ["enemySkipped"] = _nEnemySkipped,
        };
    }
}
