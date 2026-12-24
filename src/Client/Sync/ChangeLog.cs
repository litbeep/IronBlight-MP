using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

namespace IronBlightMP.Sync
{
    /// <summary>
    /// Host-side log of world changes (pickups hidden, doors/switches changed) since the last host save, replayed to
    /// a client right after a catch-up load (rejoin). The catch-up pushes the host's LAST save, so anything done
    /// after it (while the client was away) would otherwise be stale on the client. The log is trimmed when the host
    /// saves (SaveSync.SetHostBlob) and cleared when the host loads a save or the session ends.
    /// Kill switch: IBMP_NO_CHANGE_REPLAY=1.
    /// </summary>
    internal static class ChangeLog
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_CHANGE_REPLAY") == "1";

        internal const byte TypeHide = 0, TypeWorld = 1;
        internal const byte HideLoot = 0, HideItem = 1;   // HideLoot: the ObjectStateSave object; HideItem: its InteractionObject
        private const int Cap = 4000, MaxReplay = 8000;
        private const float ApplyTimeout = 30f;

        internal sealed class Entry
        {
            public float T;
            public byte Type;
            public string Key;
            public byte Kind;
            public int State;
            public bool Pending;
            public float MovingAt = -1f;   // door press: time of the last host save during its swing
        }

        private static readonly List<Entry> _log = new List<Entry>();
        private static readonly Dictionary<string, int> _recLast = new Dictionary<string, int>();
        private static readonly Dictionary<string, Entry> _baseline = new Dictionary<string, Entry>();
        private static readonly Dictionary<string, Entry> _switchesAtSave = new Dictionary<string, Entry>();
        private static readonly HashSet<Entry> _coveredSwitches = new HashSet<Entry>();
        private static float _switchSaveAt = -1f;
        private static bool _capWarned;

        // client
        private static List<Entry> _pending;
        private static float _pendingAt;
        private static string _lastResult = "none";
        internal static bool ReplayPending => _pending != null;

        // ---- record (host only, never throws) ----

        internal static void RecordHide(string guid, byte how)
        {
            if (Disabled || string.IsNullOrEmpty(guid)) return;
            try
            {
                if (!CoopNet.IsRunning || !CoopNet.IsHost) return;
                Add(new Entry { T = Time.realtimeSinceStartup, Type = TypeHide, Key = guid, Kind = how });
            }
            catch (Exception e) { MelonLogger.Warning("[replay] record hide threw: " + e.Message); }
        }

        internal static void RecordWorld(string key, byte kind, int state, bool dedupe)
        {
            if (kind == (byte)WorldSync.Kind.Generator || kind == (byte)WorldSync.Kind.Trigger
                || kind == (byte)WorldSync.Kind.Pressure
                || kind == (byte)WorldSync.Kind.PunchCard) return;   // SendReplay reads the live state
            if (kind >= (byte)WorldSync.Kind.BreakReq && kind <= (byte)WorldSync.Kind.Broke) return;
            if (Disabled || string.IsNullOrEmpty(key)) return;
            try
            {
                if (!CoopNet.IsRunning || !CoopNet.IsHost) return;
                string k = key + ":" + kind;
                if (dedupe && _recLast.TryGetValue(k, out int prev) && prev == state) return;
                _recLast[k] = state;
                Add(new Entry { T = Time.realtimeSinceStartup, Type = TypeWorld, Key = key, Kind = kind, State = state });
            }
            catch (Exception e) { MelonLogger.Warning("[replay] record world threw: " + e.Message); }
        }

        internal static Entry RecordSwitch(string key, int target, bool pending)
        {
            if (Disabled || !CoopNet.IsRunning || !CoopNet.IsHost || target < 0) return null;
            var e = new Entry
            {
                T = Time.realtimeSinceStartup, Type = TypeWorld, Key = key,
                Kind = (byte)WorldSync.Kind.PuzzleSwitch, State = target, Pending = pending
            };
            Add(e);
            return e;
        }

        internal static void FinishSwitch(Entry e)
        {
            if (e != null) e.Pending = false;
        }

        internal static void DropSwitch(Entry e)
        {
            if (e != null) _log.Remove(e);
        }

        internal static void RecordMisc(string key, int restingMask)
        {
            if (Disabled || !CoopNet.IsRunning || !CoopNet.IsHost) return;
            _baseline[key] = new Entry
            {
                Type = TypeWorld, Key = key, Kind = (byte)WorldSync.Kind.MiscSet, State = restingMask
            };
        }

        internal static void CaptureSwitchesAtSave(float t)
        {
            if (Disabled || !CoopNet.IsRunning || !CoopNet.IsHost) return;
            _switchSaveAt = t;
            _switchesAtSave.Clear();
            _coveredSwitches.Clear();
            var keys = new HashSet<string>();
            foreach (var e in _baseline.Values)
                if (e.Kind == (byte)WorldSync.Kind.SwitchSet) keys.Add(e.Key);
            foreach (var e in _log)
                if (e.Kind == (byte)WorldSync.Kind.PuzzleSwitch && e.Type == TypeWorld) keys.Add(e.Key);

            foreach (var key in keys)
            {
                try
                {
                    var io = WorldSync.FindIo(key);
                    if (io == null) continue;
                    _switchesAtSave[key] = new Entry
                    {
                        Type = TypeWorld, Key = key, Kind = (byte)WorldSync.Kind.SwitchSet, State = io.currentState
                    };
                }
                catch (Exception e) { MelonLogger.Warning($"[replay] capture switch on {key} threw: {e.Message}"); }
            }
            // A queued step is still needed even if it was sent before SaveGame.
            foreach (var e in _log)
                if (e.Type == TypeWorld && e.Kind == (byte)WorldSync.Kind.PuzzleSwitch && !e.Pending
                    && _switchesAtSave.ContainsKey(e.Key)) _coveredSwitches.Add(e);

            // isDoorOpen flips at the end of the swing, so this save still holds the old state.
            foreach (var e in _log)
            {
                if (e.Type != TypeWorld || e.Kind != (byte)WorldSync.Kind.Door || t - e.T >= 10f) continue;
                try
                {
                    var io = WorldSync.FindIo(e.Key);
                    if (io != null && io.isAnimating) e.MovingAt = t;
                }
                catch (Exception ex) { MelonLogger.Warning($"[replay] capture door on {e.Key} threw: {ex.Message}"); }
            }
        }

        private static void Add(Entry e)
        {
            _log.Add(e);
            if (_log.Count > Cap)
            {
                _log.RemoveAt(0);
                if (!_capWarned) { _capWarned = true; MelonLogger.Warning($"[replay] change log hit {Cap} entries - dropping the oldest"); }
            }
        }

        /// <summary>A scene (re)load restores state: forget the record-side dedupe.</summary>
        internal static void OnSceneLoaded() => _recLast.Clear();

        /// <summary>A scene was really loaded (not just a released load round): its switches and toggles are at their defaults
        /// again, since the save doesn't hold them. Also drops a capture of the scene we just left.</summary>
        internal static void OnWorldReset()
        {
            _log.RemoveAll(e => e.MovingAt >= 0f || (e.Type == TypeWorld && e.Kind == (byte)WorldSync.Kind.PuzzleSwitch));
            _baseline.Clear(); _switchesAtSave.Clear(); _coveredSwitches.Clear(); _switchSaveAt = -1f;
        }

        internal static void Clear()
        {
            if (_log.Count > 0) MelonLogger.Msg($"[replay] change log cleared ({_log.Count} entries)");
            _log.Clear(); _recLast.Clear(); _capWarned = false;
            _baseline.Clear(); _switchesAtSave.Clear(); _coveredSwitches.Clear(); _switchSaveAt = -1f;
        }

        /// <summary>The host saved at realtime t: entries before it are in the new blob.</summary>
        internal static void TrimBefore(float t)
        {
            bool captured = _switchSaveAt == t;
            if (captured)
            {
                foreach (var e in _switchesAtSave) _baseline[e.Key] = e.Value;
                _switchesAtSave.Clear();
                _switchSaveAt = -1f;
            }
            int n = _log.RemoveAll(e => e.Type == TypeWorld && e.Kind == (byte)WorldSync.Kind.PuzzleSwitch
                ? captured && _coveredSwitches.Contains(e) : e.T < t && e.MovingAt < t);
            if (captured) _coveredSwitches.Clear();
            if (n > 0) MelonLogger.Msg($"[replay] trimmed {n} entries covered by the host save ({_log.Count} left)");
        }

        // ---- host: send ----

        internal static void SendReplay(int peerId)
        {
            if (Disabled) return;
            try
            {
                var entries = new List<Entry>(_baseline.Values);
                entries.AddRange(_log);
                WorldSync.AddPowerEntries(entries);
                PressureSync.AddEntries(entries);
                WorldSync.AddClosedDoorEntries(entries);
                WorldSync.AddPressedButtonEntries(entries);
                TriggerSync.AddTriggerEntries(entries);
                BreakableSync.AddBreakEntries(entries);
                UnlockSync.AddHideEntries(entries);
                PunchCardSync.AddEntries(entries);
                if (entries.Count == 0) { MelonLogger.Msg("[replay] nothing to replay"); return; }
                CoopNet.SendWorldReplay(peerId, entries);
                MelonLogger.Msg($"[replay] sent {entries.Count} changes to peer {peerId}");
            }
            catch (Exception e) { MelonLogger.Warning("[replay] send threw: " + e.Message); }
        }

        // ---- client: receive + apply ----

        /// <summary>The generator went off after the host took the snapshot we still hold: turn its "on, press" into "press, off".</summary>
        internal static void PowerWentOff(string key)
        {
            if (_pending == null) return;
            for (int i = 0; i + 1 < _pending.Count; i++)
            {
                var e = _pending[i]; var press = _pending[i + 1];
                if (e.Type != TypeWorld || e.Kind != (byte)WorldSync.Kind.Generator || e.Key != key || e.State == 0) continue;
                if (press.Type != TypeWorld || press.Kind != (byte)WorldSync.Kind.PuzzleSwitch) continue;
                e.State = 0;
                _pending[i] = press; _pending[i + 1] = e;
                return;
            }
        }

        /// <summary>Client: a live change that arrived while the (older) replay still waits joins its end. False = nothing waits.</summary>
        internal static bool QueueBehindReplay(string key, byte kind, int state)
        {
            if (_pending == null) return false;
            if (kind == (byte)WorldSync.Kind.PunchCard)
                _pending.RemoveAll(e => e.Type == TypeWorld && e.Kind == kind && e.Key == key);
            _pending.Add(new Entry { Type = TypeWorld, Key = key, Kind = kind, State = state });
            return true;
        }

        internal static void OnReplay(NetDataReader r)
        {
            if (Disabled) return;
            try
            {
                int n = r.GetInt();
                if (n < 0 || n > MaxReplay) { MelonLogger.Warning($"[replay] bad count {n}"); return; }
                var list = new List<Entry>(n);
                for (int i = 0; i < n; i++)
                    list.Add(new Entry { Type = r.GetByte(), Key = r.GetString(), Kind = r.GetByte(), State = r.GetInt() });
                _pending = list; _pendingAt = Time.realtimeSinceStartup;
                MelonLogger.Msg($"[replay] received {n} changes - applying once the world is settled");
            }
            catch (Exception e) { MelonLogger.Warning("[replay] receive threw: " + e.Message); }
        }

        /// <summary>Client: a new load round starts, so a replay still waiting belongs to the world being replaced.</summary>
        internal static void DropPendingReplay()
        {
            if (_pending == null) return;
            MelonLogger.Msg($"[replay] dropped {_pending.Count} waiting changes: a new load started");
            _pending = null;
        }

        /// <summary>The catch-up load is over and the world is ours to modify (also gates VisualHistory's replay).</summary>
        internal static bool WorldSettled =>
            !SaveSync.Loading && !SceneSync.LoadingLocally && SceneSync.SameScene && !WorldSync.InGraceNow;

        internal static void Tick()
        {
            if (!CoopNet.IsRunning)
            {
                if (_log.Count > 0 || _baseline.Count > 0 || _switchSaveAt >= 0f || _recLast.Count > 0) Clear();
                _pending = null;
                return;
            }
            if (_pending == null) return;
            if (Time.realtimeSinceStartup - _pendingAt > ApplyTimeout)
            {
                _lastResult = $"dropped {_pending.Count} (world never settled in {ApplyTimeout:0}s)";
                MelonLogger.Warning("[replay] " + _lastResult);
                _pending = null; return;
            }
            // The replay arrives at LoadReady, before the host releases the round: SaveSync.Loading stays true until the
            // client's EndLoading, which then opens WorldSync's post-load grace (the save-restore noise). Wait for both.
            if (!WorldSettled) return;
            var list = _pending; _pending = null;
            Apply(list);
        }

        private static void Apply(List<Entry> list)
        {
            int hide = 0, world = 0, skipped = 0;
            Dictionary<string, ObjectStateSave> map = null;
            // A door ignores a second toggle while its ~3 s animation runs, so only its last state may run.
            var lastDoor = new Dictionary<string, Entry>();
            foreach (var e in list)
                if (e.Type == TypeWorld && e.Kind == (byte)WorldSync.Kind.Door) lastDoor[e.Key] = e;
            foreach (var e in list)
            {
                if (e.Type == TypeWorld && e.Kind == (byte)WorldSync.Kind.Door && lastDoor[e.Key] != e) continue;
                try
                {
                    if (e.Type == TypeHide)
                    {
                        if (map == null)
                        {
                            map = new Dictionary<string, ObjectStateSave>();
                            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>(true))
                            {
                                if (oss == null) continue;
                                string g = oss.GetGuid();
                                if (g == PunchCardSync.CardGuid && PunchCardSync.IsCard(LootSync.InteractionOf(oss))) continue;
                                if (!string.IsNullOrEmpty(g) && (!map.TryGetValue(g, out var existing)
                                    || (!existing.gameObject.activeInHierarchy && oss.gameObject.activeInHierarchy)))
                                    map[g] = oss;
                            }
                        }
                        if (map.TryGetValue(e.Key, out var o) && o != null && HideOne(o, e.Kind)) hide++; else skipped++;
                    }
                    else
                    {
                        WorldSync.ApplyRemote(e.Key, e.Kind, e.State, replay: true);
                        world++;
                    }
                }
                catch (Exception ex) { skipped++; MelonLogger.Warning("[replay] apply threw: " + ex.Message); }
            }
            _lastResult = $"applied {hide + world} (hide {hide}, world {world}), skipped {skipped}";
            MelonLogger.Msg("[replay] " + _lastResult);
        }

        private static bool HideOne(ObjectStateSave oss, byte how)
        {
            GameObject go = oss.gameObject;
            InteractionObject io = null;
            if (how == HideItem)
            {
                io = oss.GetComponent<InteractionObject>() ?? oss.GetComponentInChildren<InteractionObject>(true);
                if (io != null) go = io.gameObject;
            }
            if (!go.activeSelf) return false;   // already gone
            if (io != null)
            {
                try
                {
                    var icon = io.mapIcon;   // same rule as KeyItemSync: not when it is the item itself or a parent
                    if (icon != null)
                    {
                        var it = icon.transform;
                        if (it != go.transform && !go.transform.IsChildOf(it)) icon.gameObject.SetActive(false);
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[replay] map icon hide threw: " + e.Message); }
                try { if (KeyItemSync.TryGetItem(io, out _, out _)) WorldSync.SwitchLinked(io); }
                catch (Exception e) { MelonLogger.Warning("[replay] linked objects threw: " + e.Message); }
            }
            go.SetActive(false);
            return true;
        }

        // ---- bench ----

        internal static Dictionary<string, object> Bench()
        {
            var d = new Dictionary<string, object> { ["disabled"] = Disabled, ["host"] = CoopNet.IsHost };
            if (CoopNet.IsHost)
            {
                d["entries"] = _log.Count;
                d["baseline"] = _baseline.Count;
                var last = new List<string>();
                for (int i = Math.Max(0, _log.Count - 10); i < _log.Count; i++)
                {
                    var e = _log[i];
                    last.Add($"{e.T:0.0} {(e.Type == TypeHide ? "hide" : "world")} {e.Key} k={e.Kind} s={e.State}");
                }
                d["last"] = last;
                var entries = new List<Entry>();
                WorldSync.AddPowerEntries(entries);
                var power = new List<string>();
                foreach (var e in entries) power.Add($"{e.Key} k={e.Kind} s={e.State}");
                d["power"] = power;
            }
            else
            {
                d["pending"] = _pending?.Count ?? 0;
                d["lastReplay"] = _lastResult;
            }
            return d;
        }
    }
}
