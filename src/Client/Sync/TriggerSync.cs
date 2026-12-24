using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

// Scripted event triggers (NPCEventTrigger): ambushes, objectives, barred doors.
//
// The player who walks in runs the game's own trigger. The teammate runs only the SHARED entries (what changes
// the world) from a small scheduler here: their copy of the trigger may be inactive, and it switches itself off.
// Talk lines, camera looks and the other player-only entries stay with whoever walked in.

namespace IronBlightMP.Sync
{
    internal static class TriggerSync
    {
        private static readonly bool Disabled = Environment.GetEnvironmentVariable("IBMP_NO_TRIGGER_SYNC") == "1";

        private const int MaskBits = 31;
        private const float LateEntrySeconds = 10f, RebuildSeconds = 1f;

        private sealed class Step
        {
            public NPCEventTrigger Trigger;
            public NPCEventTrigger.EventEntry Entry;
            public int Index, Sub;   // Sub = destructible data index, else -1
            public float At;
            public bool Silent;
        }

        private static readonly List<Step> _scheduled = new List<Step>();
        private static readonly Dictionary<string, float> _fired = new Dictionary<string, float>();    // host: for the rejoin replay
        private static readonly Dictionary<string, float> _remote = new Dictionary<string, float>();   // fired by the teammate, our own entries not run
        private static readonly Dictionary<string, NPCEventTrigger> _byKey = new Dictionary<string, NPCEventTrigger>();
        private static readonly HashSet<int> _failed = new HashSet<int>();
        private static float _nextRebuild;
        private static int _nFired, _nReceived, _nIgnored;

        internal static string KeyOf(NPCEventTrigger t)
        {
            var oss = t.GetComponent<ObjectStateSave>();
            string guid = oss != null ? oss.GetGuid() : null;
            return string.IsNullOrEmpty(guid) ? WorldSync.PathKeyOf(t.transform) : guid;
        }

        private static bool InLocalScene(Component c) => c != null && c.gameObject.scene.name == SceneSync.LocalScene;

        private static NPCEventTrigger Find(string key)
        {
            if (_byKey.TryGetValue(key, out var t) && InLocalScene(t)) return t;
            if (Time.realtimeSinceStartup < _nextRebuild) return null;
            _nextRebuild = Time.realtimeSinceStartup + RebuildSeconds;
            _byKey.Clear();
            foreach (var x in UnityEngine.Object.FindObjectsOfType<NPCEventTrigger>(true))
                if (InLocalScene(x)) _byKey[KeyOf(x)] = x;
            return _byKey.TryGetValue(key, out t) ? t : null;
        }

        // ---- which entries are shared ----

        private static bool PlayerOnly(GameObject go) =>
            go.GetComponentInChildren<TutorialStopInput>(true) != null || go.GetComponentInChildren<Camera>(true) != null
            || go.GetComponentInChildren<CutsceneManager>(true) != null || go.GetComponentInChildren<Canvas>(true) != null;

        private static bool ChangesWorld(NPCEventTrigger t, NPCEventTrigger.EventEntry e)
        {
            switch (e.eventType)
            {
                case NPCEventTrigger.EventType.objectActivate:
                    var go = e.objectToActivate;
                    return go != null && go != t.gameObject && !PlayerOnly(go);
                case NPCEventTrigger.EventType.destructible:
                case NPCEventTrigger.EventType.doorBreakState:
                    return true;
                default:
                    return false;   // alertAll would be host only, but no scene has data for it
            }
        }

        private static bool SwitchesItselfOff(NPCEventTrigger t, NPCEventTrigger.EventEntry e) =>
            e.eventType == NPCEventTrigger.EventType.objectActivate && !e.isActivate && e.objectToActivate != null && e.objectToActivate == t.gameObject;

        // One flag per entry. All false = the trigger stays local.
        private static bool[] SharedEntries(NPCEventTrigger t)
        {
            var events = t.events;
            var shared = new bool[events != null ? events.Count : 0];
            bool any = false;
            for (int i = 0; i < shared.Length; i++)
                if (events[i] != null) any |= shared[i] = ChangesWorld(t, events[i]);
            if (!any) return shared;
            for (int i = 0; i < shared.Length; i++)
                if (events[i] != null) shared[i] |= SwitchesItselfOff(t, events[i]);
            return shared;
        }

        // A repeating trigger that switches an enemy group off (lift bottom) would empty the floor the teammate is still on.
        private static bool Withheld(NPCEventTrigger t, NPCEventTrigger.EventEntry e) =>
            t.triggerMultipleTimes && e.eventType == NPCEventTrigger.EventType.objectActivate && !e.isActivate && !SwitchesItselfOff(t, e);

        // The game runs entries as coroutines on the trigger, so when it switches itself off everything later never happens.
        private static bool Cancelled(NPCEventTrigger t, int index, float at)
        {
            var events = t.events;
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i] == null || !SwitchesItselfOff(t, events[i])) continue;
                float off = events[i].waitAfterSFX;
                if (off < at || (off == at && i < index)) return true;
            }
            return false;
        }

        // ---- local fire ----

        [HarmonyPatch(typeof(NPCEventTrigger), nameof(NPCEventTrigger.OnTriggerEnter))]
        private static class EnterPatch
        {
            private static bool Prefix(NPCEventTrigger __instance, Collider other)
            {
                try { return OnEnter(__instance, other); }
                catch (Exception e)
                {
                    if (__instance != null && _failed.Add(__instance.GetInstanceID()))
                        MelonLogger.Warning($"[trigger] enter on {__instance.name} threw: {e.Message}");
                    return true;
                }
            }
        }

        // False = skip the game's OnTriggerEnter.
        private static bool OnEnter(NPCEventTrigger t, Collider other)
        {
            if (Disabled || !CoopNet.IsRunning || t == null || other == null) return true;
            if (AvatarUtil.IsRemoteAvatarPart(other.transform)) return false;
            var player = Player.instance;
            if (player == null || !other.transform.IsChildOf(player.transform)) return true;
            if (SaveSync.HoldsLevelStart) { HoldEnter(t, other); return false; }
            // During a coordinated load the save restore still puts the world back, which would undo it here but not there.
            if (!InLocalScene(t) || SceneSync.LoadingLocally || SaveSync.LoadInFlight || !other.CompareTag("Player")) return true;

            string key = KeyOf(t);
            if (t.hasTriggered && !t.triggerMultipleTimes) return !RunOwnEntries(t, key);

            var shared = SharedEntries(t);
            if (Array.IndexOf(shared, true) < 0) return true;
            _remote.Remove(key);
            if (CoopNet.IsHost) _fired[key] = Time.time;
            bool together = CoopNet.HasPeer && SceneSync.SameScene;
            if (together) CoopNet.SendObjectState(key, (byte)WorldSync.Kind.Trigger, 0);
            _nFired++;
            MelonLogger.Msg($"[trigger] local fire {key} ({t.name})");

            if (!together) return true;
            var events = t.events;
            bool withhold = false;
            for (int i = 0; i < shared.Length; i++)
                if (events[i] != null) withhold |= Withheld(t, events[i]);
            if (!withhold) return true;
            t.hasTriggered = true;
            for (int i = 0; i < shared.Length; i++)
                if (events[i] != null && !Withheld(t, events[i])) t.StartCoroutine(t.HandleEvent(events[i]));
            return false;
        }

        // ---- the start of a New Campaign ----

        // The trigger a level starts in (Chapter 1: the radio talk that ends in the intro cutscene) runs on real time. While this machine
        // still loads or waits for the teammate, entering it is only remembered.
        private static readonly List<(NPCEventTrigger Trigger, Collider Other)> _held = new List<(NPCEventTrigger, Collider)>();

        private static void HoldEnter(NPCEventTrigger t, Collider other)
        {
            foreach (var h in _held)
                if (h.Trigger == t && h.Other == other) return;
            _held.Add((t, other));
            MelonLogger.Msg($"[trigger] {t.name}: entered during the start of the campaign, runs when both players are in");
        }

        internal static void ForgetHeld() => _held.Clear();

        internal static void FireHeld()
        {
            if (_held.Count == 0) return;
            var held = _held.ToArray();
            _held.Clear();
            foreach (var h in held)
            {
                try { if (h.Trigger != null && h.Other != null && h.Trigger.isActiveAndEnabled) h.Trigger.OnTriggerEnter(h.Other); }
                catch (Exception e) { MelonLogger.Warning("[trigger] held enter threw: " + e.Message); }
            }
        }

        // Both walked in together and the teammate's packet came first: our talk lines, look and input stop still belong to us.
        private static bool RunOwnEntries(NPCEventTrigger t, string key)
        {
            if (!_remote.TryGetValue(key, out float at)) return false;
            _remote.Remove(key);
            if (Time.time - at >= LateEntrySeconds) return false;
            var shared = SharedEntries(t);
            var events = t.events;
            for (int i = 0; i < shared.Length; i++)
                if (events[i] != null && !shared[i]) t.StartCoroutine(t.HandleEvent(events[i]));
            MelonLogger.Msg($"[trigger] local fire {key} ({t.name}): own entries only, the teammate fired it");
            return true;
        }

        // ---- remote fire and replay ----

        internal static void ApplyRemote(string key, WorldSync.Kind kind, int state, bool replay)
        {
            if (Disabled || string.IsNullOrEmpty(key)) return;
            try
            {
                var t = Find(key);
                if (t == null) { MelonLogger.Warning($"[trigger] remote {kind} for unknown trigger {key}"); return; }
                switch (kind)
                {
                    case WorldSync.Kind.Trigger: RemoteFire(t, key); break;
                    case WorldSync.Kind.TriggerSet: ApplyMask(t, state); break;
                    case WorldSync.Kind.TriggerRun: Run(t, key, state / 1000f); break;
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[trigger] apply {kind} on {key} threw: {e.Message}"); }
        }

        private static void RemoteFire(NPCEventTrigger t, string key)
        {
            _nReceived++;
            if (t.hasTriggered && !t.triggerMultipleTimes)
            {
                _nIgnored++;
                MelonLogger.Msg($"[trigger] ignored duplicate {key} ({t.name})");
                return;
            }
            t.hasTriggered = true;
            _remote[key] = Time.time;
            if (CoopNet.IsHost) _fired[key] = Time.time;

            var shared = SharedEntries(t);
            var events = t.events;
            int run = 0;
            for (int i = 0; i < shared.Length; i++)
            {
                if (!shared[i] || Withheld(t, events[i])) continue;
                var e = events[i];
                if (Schedule(t, i, e, 0f, replay: false) > 0) run++;
                PlaySfx(t, e);
            }
            MelonLogger.Msg($"[trigger] remote fire {key} ({t.name}): {run} of {shared.Length} entries");
        }

        // Replay: the targets as the host has them now. Bit i = entry i's target is on.
        private static void ApplyMask(NPCEventTrigger t, int mask)
        {
            t.hasTriggered = true;
            var shared = SharedEntries(t);
            var events = t.events;
            for (int i = 0; i < shared.Length && i < MaskBits; i++)
            {
                if (!shared[i] || events[i].eventType != NPCEventTrigger.EventType.objectActivate) continue;
                var go = events[i].objectToActivate;
                if (go != null) go.SetActive((mask & (1 << i)) != 0);
            }
        }

        // Replay: whatever was still to come when the host sent it.
        private static void Run(NPCEventTrigger t, string key, float elapsed)
        {
            t.hasTriggered = true;
            var shared = SharedEntries(t);
            var events = t.events;
            int later = 0;
            for (int i = 0; i < shared.Length; i++)
            {
                if (!shared[i] || Withheld(t, events[i])) continue;
                int added = Schedule(t, i, events[i], elapsed, replay: true);
                if (added > 0) PlaySfx(t, events[i]);
                later += added;
            }
            MelonLogger.Msg($"[trigger] replay applied {key} ({t.name}): {elapsed:0.0}s ago, {later} still to come");
        }

        // Returns how many actions were left for later. A replayed action that is already due runs at once, silently.
        private static int Schedule(NPCEventTrigger t, int index, NPCEventTrigger.EventEntry e, float elapsed, bool replay)
        {
            bool destructible = e.eventType == NPCEventTrigger.EventType.destructible;
            var datas = destructible ? e.destructibleEventDatas : null;
            int count = destructible ? (datas != null ? datas.Count : 0) : 1;
            int later = 0;
            for (int j = 0; j < count; j++)
            {
                if (destructible && datas[j] == null) continue;
                float at = e.waitAfterSFX + (destructible ? datas[j].dieDelay : 0f), due = at - elapsed;
                if (Cancelled(t, index, at)) continue;
                var a = new Step { Trigger = t, Entry = e, Index = index, Sub = destructible ? j : -1, At = Time.time + due };
                if (replay && due <= 0f)
                {
                    a.Silent = true;
                    Execute(a);
                }
                else if (!_scheduled.Exists(x => x.Trigger == t && x.Index == index && x.Sub == a.Sub))
                {
                    _scheduled.Add(a);
                    later++;
                }
            }
            return later;
        }

        private static void Execute(Step a)
        {
            var t = a.Trigger;
            var e = a.Entry;
            if (t == null) return;
            try
            {
                switch (e.eventType)
                {
                    case NPCEventTrigger.EventType.objectActivate:
                        // silent replay: the mask already holds the live state
                        if (!a.Silent && e.objectToActivate != null) e.objectToActivate.SetActive(e.isActivate);
                        SwitchHardSpawns(t);
                        break;
                    case NPCEventTrigger.EventType.destructible:
                        var data = e.destructibleEventDatas[a.Sub];
                        var dmg = data.damageableObject;
                        // activeSelf, not InHierarchy: an area streamed out on this machine still has to lose its door (never started = health 0: BreakableSync brings it)
                        if (dmg != null && dmg.gameObject.activeSelf && (dmg.health > 0f || dmg.objectToDestroy == null)) BreakableSync.Break(dmg, a.Silent);
                        break;
                    case NPCEventTrigger.EventType.doorBreakState:
                        BreakDoor(e);
                        break;
                }
                var icon = t.mapIcon;   // what MapIcon.SetInstanceState(false) does; it takes a bool, so not called
                if (icon != null && icon.iconInstance != null) icon.iconInstance.SetActive(false);
            }
            catch (Exception ex) { MelonLogger.Warning($"[trigger] {e.eventType} on {t.name} threw: {ex.Message}"); }
        }

        // The game's own rule after objectActivate.
        private static void SwitchHardSpawns(NPCEventTrigger t)
        {
            var manager = NPCManager.instance;
            var player = Player.instance;
            if (!t.hardSpawnCheck || manager == null || player == null || player.isStandartMode || player.isEasyMode) return;
            var difficulty = SaveSystem.currentDifficulty;
            if (difficulty != GameDifficulty.hard && difficulty != GameDifficulty.impossible) return;
            var spawns = manager.hardSpawns;
            for (int i = 0; spawns != null && i < spawns.Count; i++)
                if (spawns[i] != null) spawns[i].SetActive(true);
        }

        // Fields only: the camera look and talk line belong to who walked in, and an open door closes through Door sync.
        private static void BreakDoor(NPCEventTrigger.EventEntry e)
        {
            var door = e.door;
            if (door == null) return;
            door.isBreakOnClose = e.isBreakDoor;
            if (e.isBreakDoor && door.damageableObject != null) door.damageableObject.health = float.MaxValue;
            if (!door.isDoorOpen) door.isBroken = true;
        }

        // ---- sound (PlayAtLocation takes value params: native pointer) ----

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void PlayAtLocationDel(IntPtr self, ref Vector3 location, IntPtr soundName, byte isLongRange, IntPtr lowpass, IntPtr methodInfo);

        private static PlayAtLocationDel _play;

        private static void PlaySfx(NPCEventTrigger t, NPCEventTrigger.EventEntry e)
        {
            try
            {
                string name = e.eventSFX;
                var audio = AudioManager.instance;
                if (string.IsNullOrEmpty(name) || audio == null) return;
                if (_play == null)
                {
                    IntPtr ptr = NativeHooks.ResolveNative(typeof(AudioManager), nameof(AudioManager.PlayAtLocation),
                        new[] { typeof(Vector3), typeof(string), typeof(bool), typeof(Transform) }, "AudioManager.PlayAtLocation");
                    if (ptr == IntPtr.Zero) return;
                    _play = Marshal.GetDelegateForFunctionPointer<PlayAtLocationDel>(ptr);
                }
                var position = t.transform.position;
                _play(audio.Pointer, ref position, IL2CPP.ManagedStringToIl2Cpp(name), 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex) { MelonLogger.Warning($"[trigger] sound on {t.name} threw: {ex.Message}"); }
        }

        // ---- lifecycle ----

        internal static void Tick()
        {
            if (!CoopNet.IsRunning)
            {
                if (_scheduled.Count > 0 || _fired.Count > 0 || _remote.Count > 0) OnWorldReset();
                return;
            }
            if (_scheduled.Count == 0 || SceneSync.LoadingLocally) return;
            for (int i = 0; i < _scheduled.Count;)
            {
                var a = _scheduled[i];
                if (a.At > Time.time) { i++; continue; }
                _scheduled.RemoveAt(i);
                Execute(a);
            }
        }

        internal static void OnWorldReset()
        {
            _scheduled.Clear(); _fired.Clear(); _remote.Clear(); _byKey.Clear(); _failed.Clear();
            _nextRebuild = 0f;
        }

        // ---- host: rejoin replay ----

        internal static void AddTriggerEntries(List<ChangeLog.Entry> list)
        {
            if (Disabled) return;
            foreach (var fired in _fired)
            {
                try
                {
                    var t = Find(fired.Key);
                    if (t == null) continue;
                    var events = t.events;
                    int mask = 0;
                    for (int i = 0; events != null && i < events.Count && i < MaskBits; i++)
                    {
                        var go = events[i]?.objectToActivate;
                        if (go != null && go.activeSelf) mask |= 1 << i;
                    }
                    list.Add(new ChangeLog.Entry { Type = ChangeLog.TypeWorld, Key = fired.Key, Kind = (byte)WorldSync.Kind.TriggerSet, State = mask });
                    list.Add(new ChangeLog.Entry { Type = ChangeLog.TypeWorld, Key = fired.Key, Kind = (byte)WorldSync.Kind.TriggerRun, State = (int)((Time.time - fired.Value) * 1000f) });
                }
                catch (Exception e) { MelonLogger.Warning($"[trigger] snapshot of {fired.Key} threw: {e.Message}"); }
            }
        }

        // ---- bench ----

        internal static Dictionary<string, object> Bench()
        {
            var fired = new List<string>();
            foreach (var f in _fired) fired.Add($"{f.Key} {Time.time - f.Value:0.0}s");
            return new Dictionary<string, object>
            {
                ["disabled"] = Disabled, ["host"] = CoopNet.IsHost, ["keys"] = fired, ["scheduled"] = _scheduled.Count,
                ["fired"] = _nFired, ["received"] = _nReceived, ["ignored"] = _nIgnored,
            };
        }
    }
}
