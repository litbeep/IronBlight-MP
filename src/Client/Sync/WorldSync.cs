using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Interactive world-state sync (docs/coop-sync-design.md §6): doors, sealed bars, switches,
// generators, pumps.
//
// Design: patch the LOW-LEVEL state-changing methods on InteractionObject and force the same
// result on the other side (not the high-level InteractObject, which is tool/proximity-gated and
// does nothing when replayed on a client that isn't holding the tool). Each object is keyed by
// the stable GUID on its `ObjectStateSave` component.
//
// The catch with low-level methods: the game also calls them while RESTORING a save
// (LoadObjectState) right after a scene loads, which would broadcast a burst of bogus "changes."
// So we ignore a short GRACE WINDOW after each scene load — genuine player interactions happen
// later. A Suppress guard stops an applied remote change from echoing back.

namespace IronBlightMP.Sync
{
    internal static class WorldSync
    {
        internal enum Kind : byte
        {
            Door = 0,       // state = isDoorOpen (0/1)
            Unlock = 1,     // state unused
            SetState = 2,   // state = currentState (multi-state switch)
            Generator = 3,  // state = active (0/1)
            Pump = 4,       // state unused
            Seal = 5,       // state unused — the sealed "bar" moved away (SetTargetAsTransform)
            Misc = 6,       // state = pre-press mask + timer bit
            PuzzleSwitch = 7, // state = target index (-1 for a plain step)
            PuzzleUnlock = 8, // state unused — a PuzzleLock was unlocked with a key (e.g. blowtorch bar)
            Button = 9,     // state unused — PressButton (gate/elevator buttons; presses repeat, so no dedupe)
            // Switches and misc toggles: the host runs every press, in one order (docs/sync-gotchas.md "Switches")
            SwitchReq = 10, // client → host: I pressed it, run it (state unused)
            MiscReq = 11,
            SwitchOwn = 12, // host → pressing client: my copy is asleep, run it yourself with full effects (state as PuzzleSwitch)
            MiscOwn = 13,   // same, when the host can't find the object (-1)
            SwitchSet = 14, // replay only: resting index, applied without events
            MiscSet = 15,   // replay only: resting mask, applied without events
            Trigger = 16,   // NPCEventTrigger fired (state unused); run by TriggerSync
            TriggerSet = 17, // replay only: which of the trigger's targets are on
            TriggerRun = 18, // replay only: ms since it fired, for the entries still to come
            // Breakables, run by BreakableSync. 19-21: state = float bits
            BreakReq = 19,  // client -> host: damage of one hit (sign bit = no sound)
            BreakHit = 20,  // host -> clients: health left, play the hit (sign bit = with shake)
            BreakSet = 21,  // host -> clients: health left, silent; also in the replay
            Broke = 22,     // both ways, final (state unused)
            ButtonSet = 23, // replay only: float bits of the used button's gate endpoint along its move direction
            Pressure = 24,  // host -> clients: packed operation, pressure and hold timer
            PunchCard = 25, // host -> clients: packed digits and card state
            PunchTaken = 26, // client -> host: I took the ejected card (state unused)
        }

        // True while applying a received change, so our own Postfixes don't rebroadcast it.
        internal static bool Suppress;
        private static bool _executing;
        internal const int PlainStep = -1;
        private const int MiscTimer = 1 << 30;

        private sealed class Press
        {
            public InteractionObject Io;
            public Kind Kind;
            public int State;
            public string Group;
            public ChangeLog.Entry Recorded;
        }

        private static readonly List<Press> _presses = new List<Press>();
        private static int _replayPresses;
        private static readonly HashSet<int> _ranOnce = new HashSet<int>();   // single-state buttons pressed here since the scene load
        private static readonly Dictionary<int, (InteractionObject Io, Vector3 End)> _gateEnds = new Dictionary<int, (InteractionObject Io, Vector3 End)>();
        private static readonly HashSet<int> _closedBeforeStart = new HashSet<int>();   // isOpenAtStart doors a close reached before their Start

        // Its own press hid it: a second press must not wait for the reset that brings it back.
        private static bool Consumed(InteractionObject io) => io.maxStates <= 1 && !io.gameObject.activeSelf && _ranOnce.Contains(io.GetInstanceID());
        internal static void OnWorldReset() { _ranOnce.Clear(); _gateEnds.Clear(); _closedBeforeStart.Clear(); }

        // Grace window after a scene load during which we ignore state changes (they're the game
        // restoring the save, not player interactions).
        private static float _graceUntil = -1f;
        private const float GraceSeconds = 4f;

        public static void NotifySceneLoaded()
        {
            _graceUntil = Time.time + GraceSeconds;
            ForgetSent(); // states reset on (re)load
        }

        /// <summary>Drop the dedupe entries: the teammate's world was (re)loaded.</summary>
        internal static void ForgetSent()
        {
            _lastState.Clear();
            ChangeLog.OnSceneLoaded();
        }

        private static bool InGrace => Time.time < _graceUntil;
        internal static bool InGraceNow => InGrace;

        // World changes only make sense between players in the same scene. During a level load the NEW
        // scene restores its save (LoadObjectState) BEFORE scene init opens the grace window, which used to
        // broadcast a burst of door/generator "changes" to a teammate still elsewhere ("unknown object").
        internal static bool OutOfScene => SceneSync.LoadingLocally || !SceneSync.SameScene;

        // An autoload / save-load from the main menu goes through SaveSync, not the level-load hook: both peers
        // still report "MainMenu" while the gameplay scene restores. So the object itself must live in the
        // scene we're in.
        private static bool InLocalScene(Component c) => c != null && c.gameObject.scene.name == SceneSync.LocalScene;

        // The object a button's event powers on (Prasnova: generator button -> water pump button), else null.
        private static InteractionObject PowerTarget(InteractionObject io) => CallTarget(io.onStateChangedEvent, "ActivateGenerator");

        private static InteractionObject CallTarget(UnityEngine.Events.UnityEventBase ev, string method)
        {
            var calls = ev?.m_PersistentCalls?.m_Calls;
            if (calls == null) return null;
            for (int i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                if (call?.m_MethodName == method) return call.m_Target?.TryCast<InteractionObject>();
            }
            return null;
        }

        // Replayed "off": the reset event of the puzzle that owns this generator, as its own Awake already ran it once.
        private static void ReplayPowerReset(InteractionObject target)
        {
            foreach (var pl in UnityEngine.Object.FindObjectsOfType<PressurePuzzleLock>(true))
            {
                if (!InLocalScene(pl)) continue;
                var t = CallTarget(pl.onReset, "DeactivateGenerator");
                if (t != null && t.GetInstanceID() == target.GetInstanceID()) pl.onReset.Invoke();
            }
        }

        // Host, rejoin replay: the save holds no generator state, so send what is on now. The press restores the lights and buttons too.
        // Pressed and reset since the scene load = press, then off: the reset leaves the construction lights and the ambush on.
        internal static void AddPowerEntries(List<ChangeLog.Entry> list)
        {
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
            {
                try
                {
                    if (!InLocalScene(io) || io.objectType != InteractionObject.ObjectType.puzzleSwitch) continue;
                    var target = PowerTarget(io);
                    if (target == null) continue;
                    string key = KeyOf(target), source = KeyOf(io);
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(source)) continue;
                    bool on = target.isGeneratorActive;
                    var power = new ChangeLog.Entry { Type = ChangeLog.TypeWorld, Key = key, Kind = (byte)Kind.Generator, State = on ? 1 : 0 };
                    var press = new ChangeLog.Entry
                    {
                        Type = ChangeLog.TypeWorld, Key = source, Kind = (byte)Kind.PuzzleSwitch,
                        State = io.maxStates <= 1 ? PlainStep : io.currentState
                    };
                    if (on) { list.Add(power); list.Add(press); }
                    else
                    {
                        if (_ranOnce.Contains(io.GetInstanceID())) list.Add(press);
                        list.Add(power);
                    }
                }
                catch (System.Exception e) { MelonLogger.Warning($"[replay] power snapshot threw: {e.Message}"); }
            }
        }

        // Host, rejoin replay: Start opens an isOpenAtStart door on every load, whatever the save says, so send the closed ones.
        internal static void AddClosedDoorEntries(List<ChangeLog.Entry> list)
        {
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
            {
                try
                {
                    if (!InLocalScene(io) || io.objectType != InteractionObject.ObjectType.Door || io.isDoorOpen || io.isAnimating) continue;
                    if (io.isOpenAtStart ? io.originalPos == Vector3.zero : !_closedBeforeStart.Contains(io.GetInstanceID())) continue;
                    string key = KeyOf(io);
                    if (string.IsNullOrEmpty(key)) continue;
                    list.Add(new ChangeLog.Entry { Type = ChangeLog.TypeWorld, Key = key, Kind = (byte)Kind.Door, State = 0 });
                }
                catch (System.Exception e) { MelonLogger.Warning($"[replay] door snapshot threw: {e.Message}"); }
            }
        }

        internal static void AddPressedButtonEntries(List<ChangeLog.Entry> list)
        {
            foreach (var gate in _gateEnds.Values)
            {
                try
                {
                    var io = gate.Io;
                    if (!InLocalScene(io)) continue;
                    string key = KeyOf(io);
                    if (string.IsNullOrEmpty(key)) continue;
                    var offset = io.targetObjectMoveOffset;
                    if (offset.sqrMagnitude < 1e-6f) continue;
                    int state = System.BitConverter.SingleToInt32Bits(Vector3.Dot(gate.End, offset.normalized));
                    list.Add(new ChangeLog.Entry { Type = ChangeLog.TypeWorld, Key = key, Kind = (byte)Kind.ButtonSet, State = state });
                }
                catch (System.Exception e) { MelonLogger.Warning($"[replay] button snapshot threw: {e.Message}"); }
            }
        }

        // ---- Send side ----

        // Identity of an InteractionObject on the wire. Gates/barricades/elevator doors have NO
        // ObjectStateSave, and many buttons share their PARENT's guid, so a guid is only used when the
        // ObjectStateSave found maps back to this very object; otherwise a scene path key
        // "p:scene|name#k/name#k" (k = ordinal among same-NAME siblings, inactive included, so a destroyed
        // unrelated sibling can't shift it). Both peers load the same scene asset, so static objects match.
        internal static string KeyOf(InteractionObject io)
        {
            if (io == null) return null;
            var oss = io.GetComponent<ObjectStateSave>()
                   ?? io.GetComponentInParent<ObjectStateSave>(true)
                   ?? io.GetComponentInChildren<ObjectStateSave>(true);
            if (oss != null)
            {
                var mapped = oss.interactionObject;
                bool mine = mapped != null ? mapped.gameObject == io.gameObject
                                           : oss.gameObject == io.gameObject;
                if (mine)
                {
                    string guid = oss.GetGuid();
                    if (!string.IsNullOrEmpty(guid)) return guid;
                }
            }
            return PathKeyOf(io.transform);
        }

        internal static string PathKeyOf(Transform t)
        {
            var scene = t.gameObject.scene;
            var segs = new List<string>();
            for (var cur = t; cur != null; cur = cur.parent)
            {
                string name = cur.name;
                int k = 0;
                var parent = cur.parent;
                if (parent != null)
                {
                    int n = parent.childCount;
                    for (int i = 0; i < n; i++)
                    {
                        var c = parent.GetChild(i);
                        if (c.gameObject == cur.gameObject) break;
                        if (c.name == name) k++;
                    }
                }
                else
                {
                    var roots = scene.GetRootGameObjects();
                    for (int i = 0; i < roots.Length; i++)
                    {
                        var r = roots[i];
                        if (r == cur.gameObject) break;
                        if (r.name == name) k++;
                    }
                }
                segs.Add(name + "#" + k);
            }
            segs.Reverse();
            return "p:" + scene.name + "|" + string.Join("/", segs);
        }

        private static InteractionObject FindByPath(string key)
        {
            int bar = key.IndexOf('|');
            if (bar < 0) return null;
            string sceneName = key.Substring(2, bar - 2);
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(sceneName);
            if (!scene.isLoaded) return null;
            var segs = key.Substring(bar + 1).Split('/');
            Transform cur = null;
            foreach (var seg in segs)
            {
                int hash = seg.LastIndexOf('#');
                if (hash < 0 || !int.TryParse(seg.Substring(hash + 1), out int k)) return null;
                string name = seg.Substring(0, hash);
                Transform found = null;
                int seen = 0;
                if (cur == null)
                {
                    var roots = scene.GetRootGameObjects();
                    for (int i = 0; i < roots.Length; i++)
                    {
                        var r = roots[i];
                        if (r == null || r.name != name) continue;
                        if (seen++ == k) { found = r.transform; break; }
                    }
                }
                else
                {
                    int n = cur.childCount;
                    for (int i = 0; i < n; i++)
                    {
                        var c = cur.GetChild(i);
                        if (c == null || c.name != name) continue;
                        if (seen++ == k) { found = c; break; }
                    }
                }
                if (found == null) return null;
                cur = found;
            }
            return cur != null ? cur.GetComponent<InteractionObject>() : null;
        }

        internal static InteractionObject FindIo(string key) =>
            key.StartsWith("p:") ? FindByPath(key) : FindCopy(key, oss => oss.interactionObject ?? oss.GetComponent<InteractionObject>());

        // Last state we broadcast (or applied) per object+kind. The game re-calls state methods
        // like ToggleDoor periodically (auto-close/obstacle re-checks) with an UNCHANGED state; without
        // this dedupe each redundant call would rebroadcast and the two sides would echo forever.
        private static readonly Dictionary<string, int> _lastState = new Dictionary<string, int>();

        private static bool StateChanged(string guid, Kind kind, int state)
        {
            string key = guid + ":" + (int)kind;
            if (_lastState.TryGetValue(key, out int prev) && prev == state) return false;
            _lastState[key] = state;
            return true;
        }

        private static void Broadcast(InteractionObject io, Kind kind, int state, bool dedupe = true)
        {
            if (Suppress || (InGrace && !(kind == Kind.Generator && CoopNet.IsHost)) || SceneSync.LoadingLocally) return; // network echo, save-restore noise, or loading
            if (!InLocalScene(io)) return;   // the object's scene is still loading behind the menu
            string guid = KeyOf(io);
            if (string.IsNullOrEmpty(guid)) return;
            ChangeLog.RecordWorld(guid, (byte)kind, state, dedupe);   // host change log, independent of the teammate being here
            if (OutOfScene) return;   // not together: nothing to send
            if (dedupe && !StateChanged(guid, kind, state)) return; // unchanged — don't echo the same state
            CoopNet.SendObjectState(guid, (byte)kind, state);
            MelonLogger.Msg($"[world] local {kind} on {guid} (state={state}) → broadcast");
        }

        // ToggleDoor(float doorOpenSpeed), UnlockDoor(bool), SetState(int) carry value-type params that
        // crash Il2CppInterop's Harmony trampoline on Iron Blight 1.01 (and the game re-calls them during
        // save-restore at scene load — a deterministic crash). They're hooked with RAW NATIVE DETOURS
        // (Hooks/WorldStateDetours.cs); these plain handlers hold the logic the detour shims call (§6).
        //
        // ToggleDoor runs AFTER the original: on a locked/sealed door it only unlocks or rattles, and an
        // isOnlyOpen door that is already open skips the toggle. Every real toggle leaves isAnimating set
        // (the tween clears it), every no-op path doesn't. The TARGET comes from the pre-call state because
        // `isDoorOpen` only flips at the end of the animation.
        public static void HandleToggleDoor(InteractionObject io, bool forceClose, bool lockedBefore,
            bool sealedBefore, bool onlyOpenBefore, bool openBefore)
        {
            if (io == null) return;
            if (lockedBefore || sealedBefore || (onlyOpenBefore && openBefore && !forceClose)) return;
            if (!io.isAnimating) return;
            int target = forceClose ? 0 : (openBefore ? 0 : 1);
            Broadcast(io, Kind.Door, target);
        }

        // Runs BEFORE the original. Presses can repeat with the same "state", so no dedupe; echo is
        // blocked by Suppress and the game guards the target move itself.
        public static void HandlePressButton(InteractionObject io)
        {
            try
            {
                if (io != null)
                {
                    var target = io.targetObject;
                    if (target != null && !io.isButtonActivated && !io.isAnimatingTargetObject)
                        _gateEnds[io.GetInstanceID()] = (io, target.position + io.targetObjectMoveOffset);
                }
            }
            catch (System.Exception e) { MelonLogger.Warning($"[world] record button gate threw: {e.Message}"); }
            Broadcast(io, Kind.Button, 0, dedupe: false);
        }

        public static void HandleUnlockDoor(InteractionObject io) => Broadcast(io, Kind.Unlock, 0);

        public static void HandleSetState(InteractionObject io, int state) => Broadcast(io, Kind.SetState, state);

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ActivateGenerator))]
        private static class ActivateGeneratorPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Generator, 1);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.DeactivateGenerator))]
        private static class DeactivateGeneratorPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Generator, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ActivatePump))]
        private static class ActivatePumpPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Pump, 0);
        }

        // The sealed "bar" that a blowtorch cuts: the game moves a target Transform away.
        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.SetTargetAsTransform))]
        private static class SetTargetPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Seal, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.MiscInteraction))]
        private static class MiscPatch
        {
            private static bool Prefix(InteractionObject __instance)
            {
                if (_executing || Suppress || !CoopNet.IsRunning || !InLocalScene(__instance) || SceneSync.LoadingLocally || SaveSync.LoadInFlight)
                    return true;
                string key = KeyOf(__instance);
                if (string.IsNullOrEmpty(key)) return true;
                if (!CoopNet.IsHost) return RequestPress(key, Kind.MiscReq);

                bool timer = __instance.miscTween != null;
                if (timer && !__instance.isInterruptable) return true;
                int mask = MiscMask(__instance), bits = MiscToggleBits(__instance);
                // A timed start ends where it began, and a pure effect (no objects) leaves nothing to restore.
                if (bits != 0 && (timer || __instance.isOnOff || __instance.miscInteractionDuration <= 0f))
                    ChangeLog.RecordMisc(key, timer ? 0 : mask ^ bits);
                SendOutcome(key, Kind.Misc, timer ? mask | MiscTimer : mask);
                return true;
            }
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.NextPuzzleSwitchState))]
        private static class PuzzleSwitchPatch
        {
            private static bool Prefix(InteractionObject __instance)
            {
                if (__instance.maxStates <= 1 && __instance.isGeneratorActive && __instance.isPumpGaugeActive)
                    _ranOnce.Add(__instance.GetInstanceID());
                if (_executing || Suppress || !CoopNet.IsRunning || !InLocalScene(__instance) || SceneSync.LoadingLocally || SaveSync.LoadInFlight)
                    return true;
                string key = KeyOf(__instance);
                if (string.IsNullOrEmpty(key)) return true;
                if (!__instance.isGeneratorActive || !__instance.isPumpGaugeActive) return true;   // no power: vanilla only says so
                if (PunchCardSync.IsButton(__instance))
                    return CoopNet.IsHost || !PunchCardSync.Shared || RequestPress(key, Kind.SwitchReq);
                if (!CoopNet.IsHost) return RequestPress(key, Kind.SwitchReq);

                string group = PuzzleGroup(__instance, key);
                bool wait = SwitchMustWait(__instance, group);
                int target = NextTarget(__instance);
                var recorded = PressureSync.IsValve(__instance) ? null : ChangeLog.RecordSwitch(key, target, wait);
                if (wait)
                    _presses.Add(new Press { Io = __instance, Kind = Kind.PuzzleSwitch, State = target, Group = group, Recorded = recorded });
                SendOutcome(key, Kind.PuzzleSwitch, target);
                return !wait;
            }
        }

        private static bool RequestPress(string key, Kind kind)
        {
            if (!CoopNet.HasPeer || OutOfScene) return true;
            CoopNet.SendObjectState(key, (byte)kind, 0);
            return false;
        }

        private static void SendOutcome(string key, Kind kind, int state)
        {
            if (OutOfScene) return;
            CoopNet.SendObjectState(key, (byte)kind, state);
            MelonLogger.Msg($"[world] local {kind} on {key} (state={state}) → broadcast");
        }

        internal static void HandleRequest(int peerId, string key, byte kindByte)
        {
            var kind = (Kind)kindByte;
            if (OutOfScene || SaveSync.Loading)
            {
                MelonLogger.Msg($"[world] dropped {kind} on {key} from peer {peerId}: not in the same scene or loading");
                return;
            }
            if (string.IsNullOrEmpty(key)) return;
            if (kind == Kind.PunchTaken)
            {
                PunchCardSync.OnCardTaken();
                return;
            }

            bool isSwitch = kind == Kind.SwitchReq;
            var own = isSwitch ? Kind.SwitchOwn : Kind.MiscOwn;
            try
            {
                var io = FindIo(key);
                if (!InLocalScene(io))
                {
                    CoopNet.SendObjectStateTo(peerId, key, (byte)own, PlainStep);
                    return;
                }
                if (!isSwitch)
                {
                    io.MiscInteraction();
                    return;
                }
                if (PunchCardSync.IsButton(io))
                {
                    PunchCardSync.HostPress(io);
                    return;
                }
                if (PressureSync.IsIdleValve(io)) return;
                if (io.gameObject.activeInHierarchy)
                {
                    StepSwitch(io);
                    return;
                }

                int target = NextTarget(io);
                if (Consumed(io))
                {
                    CoopNet.SendObjectStateTo(peerId, key, (byte)own, target);
                    return;
                }
                var recorded = PressureSync.IsValve(io) ? null : ChangeLog.RecordSwitch(key, target, pending: true);
                _presses.Add(new Press { Io = io, Kind = Kind.PuzzleSwitch, State = target, Group = PuzzleGroup(io, key), Recorded = recorded });
                CoopNet.SendObjectStateTo(peerId, key, (byte)own, target);
            }
            catch (System.Exception e) { MelonLogger.Warning($"[world] request {kind} on {key} threw: {e.Message}"); }
        }

        private static string PuzzleGroup(InteractionObject io, string key)
        {
            var oss = io.GetComponentInParent<ObjectStateSave>(true);
            string guid = oss != null ? oss.GetGuid() : null;
            return string.IsNullOrEmpty(guid) ? key : guid;
        }

        private static bool SwitchMustWait(InteractionObject io, string group) =>
            !io.gameObject.activeInHierarchy || _presses.Exists(p => p.Io != null && p.Group == group);

        private static int NextTarget(InteractionObject io)
        {
            int count = io.maxStates;
            if (count <= 1) return PlainStep;
            int prev = io.currentState;
            for (int i = _presses.Count - 1; i >= 0; i--)
            {
                var p = _presses[i];
                if (p.Io != io) continue;
                prev = p.State;
                break;
            }
            return (prev + 1) % count;
        }

        private static void StepSwitch(InteractionObject io)
        {
            bool generator = io.isGeneratorActive, pump = io.isPumpGaugeActive;
            try
            {
                io.isGeneratorActive = io.isPumpGaugeActive = true;
                io.NextPuzzleSwitchState();
            }
            finally
            {
                io.isGeneratorActive = generator;
                io.isPumpGaugeActive = pump;
            }
        }

        private static int MiscMask(InteractionObject io)
        {
            int mask = io.miscObjectToActivate != null && io.miscObjectToActivate.activeSelf ? 1 : 0;
            var others = io.otherMiscObjectsToActivate;
            if (others != null)
                for (int i = 0; i < others.Count && i < 29; i++)
                    if (others[i] != null && others[i].activeSelf) mask |= 1 << (i + 1);
            return mask;
        }

        private static int MiscToggleBits(InteractionObject io)
        {
            int bits = io.miscObjectToActivate != null ? 1 : 0;
            var others = io.otherMiscObjectsToActivate;
            if (!io.isOnOff && others != null)
                for (int i = 0; i < others.Count && i < 29; i++)
                    if (others[i] != null) bits |= 1 << (i + 1);
            return bits;
        }

        private static void SetMiscMask(InteractionObject io, int mask, bool allOff = false)
        {
            if (io.miscObjectToActivate != null) io.miscObjectToActivate.SetActive((mask & 1) != 0);
            var others = io.otherMiscObjectsToActivate;
            if (others == null) return;
            for (int i = 0; i < others.Count && (allOff || i < 29); i++)
                if (others[i] != null) others[i].SetActive(!allOff && (mask & (1 << (i + 1))) != 0);
        }

        // A tool-gated puzzle lock (e.g. the blowtorch-cut sealed bar) succeeded. Its onUnlock
        // UnityEvent drives the bar-removal animation; UnlockByLoadGame() replays that on the peer
        // WITHOUT needing the tool. TryUnlock only runs on genuine key use, never at save-restore.
        // Was a Postfix reading `bool __result`; postfix trampolines AV on Iron Blight 1.01. Instead
        // a PREFIX records the lock, and Tick() (from OnUpdate) broadcasts once it actually flips to
        // unlocked — which is strictly more correct than the old success-flag check (it only fires on
        // a genuine locked→unlocked transition, never on a failed unlock attempt).
        private static readonly List<PuzzleLock> _pendingUnlock = new List<PuzzleLock>();

        [HarmonyPatch(typeof(PuzzleLock), nameof(PuzzleLock.TryUnlock))]
        private static class PuzzleUnlockPatch
        {
            private static void Prefix(PuzzleLock __instance)
            {
                if (Suppress || __instance == null || __instance.isUnlocked) return;
                if (!_pendingUnlock.Contains(__instance)) _pendingUnlock.Add(__instance);
            }
        }

        // Per-frame check for deferred presses and puzzle locks that flipped to unlocked.
        public static void Tick()
        {
            DrainPresses();
            for (int i = _pendingUnlock.Count - 1; i >= 0; i--)
            {
                var pl = _pendingUnlock[i];
                if (pl == null) { _pendingUnlock.RemoveAt(i); continue; }
                if (!pl.isUnlocked) continue; // still locked (failed/incomplete attempt) — keep waiting
                _pendingUnlock.RemoveAt(i);
                if (Suppress || SceneSync.LoadingLocally) continue;   // no grace check: restoring a save never calls TryUnlock
                if (!InLocalScene(pl)) continue;
                string guid = GuidOfPuzzle(pl);
                if (string.IsNullOrEmpty(guid)) continue;
                ChangeLog.RecordWorld(guid, (byte)Kind.PuzzleUnlock, 0, true);
                if (OutOfScene) continue;
                CoopNet.SendObjectState(guid, (byte)Kind.PuzzleUnlock, 0);
                MelonLogger.Msg($"[world] local PuzzleUnlock on {guid} → broadcast");
            }
        }

        internal static string GuidOfPuzzle(PuzzleLock pl)
        {
            if (pl == null) return null;
            var oss = pl.GetComponent<ObjectStateSave>()
                   ?? pl.GetComponentInParent<ObjectStateSave>()
                   ?? pl.GetComponentInChildren<ObjectStateSave>(true);
            return oss != null ? oss.GetGuid() : null;
        }

        // ---- Receive side ----

        public static void ApplyRemote(string guid, byte kindByte, int state, bool replay = false)
        {
            var kind = (Kind)kindByte;
            if (kind == Kind.ButtonSet && !replay) return;
            if (kind == Kind.Pressure && (PressureSync.IsDisabled || CoopNet.IsHost)) return;
            if (kind == Kind.PunchCard && (!PunchCardSync.Shared || !CoopNet.IsClient
                || (!replay && SaveSync.Loading && !ChangeLog.ReplayPending))) return;
            if (kind == Kind.Generator && state == 0 && !CoopNet.IsHost)
            {   // off: neither the snapshot a rejoin replay still holds nor a replayed press still waiting may turn it on again
                if (!replay) ChangeLog.PowerWentOff(guid);
                for (int i = _replayPresses - 1; i >= 0; i--)
                {
                    var source = _presses[i].Io;
                    if (source == null || KeyOf(PowerTarget(source)) != guid) continue;
                    _presses.RemoveAt(i);
                    _replayPresses--;
                }
            }
            if (kind == Kind.SwitchReq || kind == Kind.MiscReq || kind == Kind.BreakReq || kind == Kind.PunchTaken) return;
            bool press = kind == Kind.PuzzleSwitch || kind == Kind.Misc || (kind >= Kind.SwitchOwn && kind <= Kind.MiscSet);
            bool waitForReplay = !replay && kind != Kind.Generator && ChangeLog.ReplayPending;
            if (OutOfScene && !(waitForReplay && SceneSync.SameScene))
            {
                if (kind != Kind.Pressure && kind != Kind.PunchCard)
                    MelonLogger.Msg($"[world] dropped remote {kind} on {guid}: not in the teammate's scene (local '{SceneSync.LocalScene}', teammate '{SceneSync.RemoteScene}', loading={SceneSync.LoadingLocally})");
                return;
            }
            if (press)
            {
                ApplyRemotePress(guid, kind, state, replay, waitForReplay);
                return;
            }
            // The waiting replay is older than this change: run it behind the replay, or the replay would undo it.
            if (!replay && kind != Kind.Generator && ChangeLog.QueueBehindReplay(guid, kindByte, state)) return;
            if (kind == Kind.Pressure)
            {
                PressureSync.ApplyRemote(guid, state, replay);
                return;
            }
            if (kind == Kind.PunchCard)
            {
                PunchCardSync.ApplyRemote(guid, state, replay);
                return;
            }
            if (kind >= Kind.Trigger && kind <= Kind.TriggerRun)
            {
                TriggerSync.ApplyRemote(guid, kind, state, replay);
                return;
            }
            if (kind >= Kind.BreakHit && kind <= Kind.Broke)
            {
                BreakableSync.ApplyRemote(guid, kind, state, peerId: -1, replay: replay);
                return;
            }
            // Remember what we just applied, so if the local game re-affirms this same state
            // (e.g. an auto-close re-fires ToggleDoor) we don't echo it straight back.
            _lastState[guid + ":" + (int)kind] = state;

            // PuzzleUnlock resolves a PuzzleLock, not an InteractionObject.
            if (kind == Kind.PuzzleUnlock)
            {
                var pl = FindPuzzleByGuid(guid);
                if (pl == null) { MelonLogger.Warning($"[world] remote PuzzleUnlock for unknown lock {guid}"); return; }
                if (pl.isUnlocked) return; // already unlocked here
                if (!InLocalScene(pl)) { MelonLogger.Msg($"[world] dropped remote PuzzleUnlock on {guid}: lock is not in our scene"); return; }
                bool wasSuppressed = Suppress;
                Suppress = true;
                try { pl.UnlockByLoadGame(); MelonLogger.Msg($"[world] applied remote PuzzleUnlock on {guid}"); }
                catch (System.Exception e) { MelonLogger.Warning($"[world] apply PuzzleUnlock on {guid} threw: {e.Message}"); }
                finally { Suppress = wasSuppressed; }
                return;
            }

            var io = FindIo(guid);
            if (io == null)
            {
                MelonLogger.Warning($"[world] remote change for unknown object {guid} (kind={kindByte})");
                return;
            }
            if (!InLocalScene(io)) { MelonLogger.Msg($"[world] dropped remote {kind} on {guid}: object is not in our scene"); return; }

            bool wasSuppressedBeforeApply = Suppress;
            Suppress = true;
            try
            {
                switch (kind)
                {
                    case Kind.Door:
                        bool wantOpen = state != 0;
                        // Start opens this door unless a close arrives first.
                        if (io.isOpenAtStart && !io.isDoorOpen && io.originalPos == Vector3.zero)
                        {
                            if (!wantOpen) { io.isOpenAtStart = false; _closedBeforeStart.Add(io.GetInstanceID()); }
                            break;
                        }
                        if (wantOpen && io.isLocked)   // peer opened it, so it is unlocked there
                        {
                            io.UnlockDoor(false);
                            RemoveOneWayLock(io, replay);
                        }
                        // isDoorOpen flips at the end of the swing: a moving door that is not there yet is already on its way (both used it at once).
                        if (io.isDoorOpen != wantOpen && !io.isAnimating)
                            io.ToggleDoor(false, !wantOpen, 1f, true, true); // forceClose when closing
                        break;
                    case Kind.Unlock:       io.UnlockDoor(true); RemoveOneWayLock(io, replay); break;
                    case Kind.SetState:     io.SetState(state); break;
                    case Kind.Generator:    if (state != 0) io.ActivateGenerator();
                                            else { io.DeactivateGenerator(); if (replay) ReplayPowerReset(io); }
                                            break;
                    case Kind.Pump:         io.ActivatePump(); break;
                    case Kind.Seal:         io.SetTargetAsTransform(); break;
                    case Kind.Button:       ShareButtonUse(io); io.PressButton(true); break;
                    case Kind.ButtonSet:    ShareButtonUse(io); SetUsedButton(io, state); break;
                }
                MelonLogger.Msg($"[world] applied remote {kind} on {guid} (state={state})");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning($"[world] apply {kind} on {guid} threw: {e.Message}");
            }
            finally { Suppress = wasSuppressedBeforeApply; }
        }

        // InteractObject does this first for whatever the player uses, on that player's side only: one object off (a map
        // objective), one on (the ambush that comes with a Circuit Board).
        internal static void SwitchLinked(InteractionObject io)
        {
            var off = io.deactivateObject;
            if (off != null) off.SetActive(false);
            var on = io.activateObject;
            if (on == null || on.activeSelf) return;
            on.SetActive(true);
            MelonLogger.Msg($"[world] '{io.name}' was used by the teammate: '{on.name}' on");
        }

        // A door that opens from one side only has its lock as an object of its own, often with a plank across the door. The
        // game drops the plank and switches the lock off for the player who used it; UnlockDoor does neither. In a replay the
        // plank is just gone, as after a load.
        private static void RemoveOneWayLock(InteractionObject door, bool replay)
        {
            foreach (var io in UnityEngine.Object.FindObjectsOfType<InteractionObject>(true))
            {
                if (io == null || io.objectType != InteractionObject.ObjectType.unlockDoor || !io.gameObject.activeSelf || io.doorToUnlock != door) continue;
                if (!replay) SwitchLinked(io);
                else if (io.deactivateObject != null) io.deactivateObject.SetActive(false);
                io.gameObject.SetActive(false);
                MelonLogger.Msg($"[world] one-way lock {KeyOf(io)} of '{door.name}' removed");
            }
        }

        // PressButton only moves the button and its gate. The rest of a press is done by InteractObject, for the player who
        // pressed: the linked objects and the flag Player.CheckLevelLeave asks for before the Dormitory car leaves. The game
        // finds that switch by its name, too.
        private static void ShareButtonUse(InteractionObject io)
        {
            SwitchLinked(io);
            if (io.name != "Dorm Gate Switch") return;
            var player = Player.instance;
            if (player != null) player.isDormGateOpen = true;
            else MelonLogger.Warning("[world] gate switch: no player to remember the open gate");
        }

        private static void SetUsedButton(InteractionObject io, int state)
        {
            var target = io.targetObject;
            if (target == null) return;
            // A press during the load grace window may still be moving the gate.
            if (io.isAnimatingTargetObject)
            {
                LeanTween.cancel(target.gameObject);
                io.isAnimatingTargetObject = false;
            }
            io.isButtonActivated = true;
            var dir = io.targetObjectMoveOffset.normalized;
            float value = System.BitConverter.Int32BitsToSingle(state);
            var position = target.position;
            target.position = position + dir * (value - Vector3.Dot(position, dir));
        }

        private static void ApplyRemotePress(string key, Kind kind, int state, bool replay, bool waitForReplay)
        {
            if (string.IsNullOrEmpty(key)) return;
            var io = FindIo(key);
            if (!InLocalScene(io))
            {
                MelonLogger.Warning($"[world] remote {kind} for unknown local object {key}");
                return;
            }
            if ((kind == Kind.PuzzleSwitch || kind == Kind.SwitchOwn) && Consumed(io))
            {
                MelonLogger.Msg($"[world] dropped remote {kind} on {key}: switch already ran");
                return;
            }

            string group = null;
            bool wait = waitForReplay;
            if (kind == Kind.PuzzleSwitch || kind == Kind.SwitchOwn || kind == Kind.SwitchSet)
            {
                if (!waitForReplay && PressureSync.IsIdleValve(io)) return;   // the replay may still start the pump
                group = PuzzleGroup(io, key);
                wait |= !io.gameObject.activeInHierarchy;
                int limit = replay ? _replayPresses : _presses.Count;
                for (int i = 0; i < limit && !wait; i++)
                    wait = _presses[i].Io != null && _presses[i].Group == group;
            }
            else if (!replay && !wait)
                wait = _presses.Exists(p => p.Io == io);

            var p = new Press { Io = io, Kind = kind, State = state, Group = group };
            if (!wait) ExecutePress(p, suppress: kind != Kind.SwitchOwn && kind != Kind.MiscOwn);
            // Inactive replay steps must stay ahead of live steps for the same puzzle.
            else if (replay) _presses.Insert(_replayPresses++, p);
            else _presses.Add(p);
        }

        private static void DrainPresses()
        {
            if (!CoopNet.IsRunning || (!CoopNet.IsHost && !CoopNet.HasPeer))
            {
                foreach (var p in _presses) ChangeLog.DropSwitch(p.Recorded);
                _presses.Clear();
                _replayPresses = 0;
                return;
            }
            if (_presses.Count == 0 || SceneSync.LoadingLocally || SaveSync.LoadInFlight) return;   // not Loading: the host keeps playing while a client catches up
            bool host = CoopNet.IsHost;
            bool canApply = host || (SceneSync.SameScene && !ChangeLog.ReplayPending);
            var blocked = new HashSet<string>();
            for (int i = 0; i < _presses.Count;)
            {
                var p = _presses[i];
                if (!InLocalScene(p.Io) || ((p.Kind == Kind.PuzzleSwitch || p.Kind == Kind.SwitchOwn) && Consumed(p.Io))
                    || (!ChangeLog.ReplayPending && PressureSync.IsIdleValve(p.Io)))
                    ChangeLog.DropSwitch(p.Recorded);
                else
                {
                    if (!canApply || (p.Group != null && (!p.Io.gameObject.activeInHierarchy || blocked.Contains(p.Group))))
                    {
                        if (p.Group != null) blocked.Add(p.Group);
                        i++;
                        continue;
                    }
                    bool suppress = !host && p.Kind != Kind.SwitchOwn && p.Kind != Kind.MiscOwn;
                    if (ExecutePress(p, suppress)) ChangeLog.FinishSwitch(p.Recorded);
                    else ChangeLog.DropSwitch(p.Recorded);
                }
                _presses.RemoveAt(i);
                if (i < _replayPresses) _replayPresses--;
            }
        }

        internal static bool RunPunchCardButton(InteractionObject io) =>
            ExecutePress(new Press { Io = io, Kind = Kind.PunchCard, State = PlainStep }, suppress: true);

        private static bool ExecutePress(Press p, bool suppress)
        {
            var io = p.Io;
            bool wasExecuting = _executing, wasSuppressed = Suppress;
            _executing = true;
            Suppress = suppress;
            try
            {
                switch (p.Kind)
                {
                    case Kind.SwitchSet:
                        AlignSwitch(io, p.State);
                        io.UpdateVisualInstant();
                        break;
                    case Kind.PuzzleSwitch:
                    case Kind.SwitchOwn:
                        if (p.State >= 0 && p.State < io.maxStates)
                            AlignSwitch(io, p.State == 0 ? io.maxStates - 1 : p.State - 1);
                        StepSwitch(io);
                        break;
                    case Kind.PunchCard:
                        StepSwitch(io);
                        break;
                    case Kind.MiscSet:
                        DetachMiscTimer(io, finish: false);
                        SetMiscMask(io, p.State);
                        break;
                    case Kind.Misc:
                    case Kind.MiscOwn:
                        if (p.State == PlainStep) io.MiscInteraction();
                        else if ((p.State & MiscTimer) != 0)
                        {
                            DetachMiscTimer(io, finish: false);
                            SetMiscMask(io, 0, allOff: true);
                            if (io.miscObjectVFX != null) io.miscObjectVFX.Stop();
                        }
                        else
                        {
                            DetachMiscTimer(io, finish: true);
                            SetMiscMask(io, p.State);
                            io.MiscInteraction();
                        }
                        break;
                }
                MelonLogger.Msg($"[world] applied {p.Kind} on {io.name} (state={p.State})");
                return true;
            }
            catch (System.Exception e)
            {
                if (p.Kind == Kind.PunchCard) PunchCardSync.LogErrorOnce(nameof(RunPunchCardButton), e);
                else MelonLogger.Warning($"[world] apply {p.Kind} threw: {e.Message}");
                return false;
            }
            finally
            {
                Suppress = wasSuppressed;
                _executing = wasExecuting;
            }
        }

        private static void AlignSwitch(InteractionObject io, int index)
        {
            if (index < 0 || index >= io.maxStates) return;
            var objects = io.stateObjects;
            int prev = io.currentState;
            if (objects != null && prev != index && prev >= 0 && prev < objects.Count && objects[prev] != null)
                objects[prev].SetActive(false);
            io.currentState = index;
            if (objects != null && index < objects.Count && objects[index] != null)
                objects[index].SetActive(true);
        }

        private static void DetachMiscTimer(InteractionObject io, bool finish)
        {
            var timer = io.miscTween;
            if (timer == null) return;
            timer.setOnComplete((Il2CppSystem.Action)null);
            if (finish) io._MiscInteraction_b__33_0();
            else io.miscTween = null;
        }

        // Sleeping copies still hold state; the scene check matters because both big levels reuse guids.
        private static T FindCopy<T>(string guid, System.Func<ObjectStateSave, T> pick) where T : Component
        {
            T first = null;
            foreach (var oss in UnityEngine.Object.FindObjectsOfType<ObjectStateSave>(true))
            {
                if (oss == null || oss.GetGuid() != guid || oss.gameObject.scene.name != SceneSync.LocalScene) continue;
                var found = pick(oss);
                if (found == null) continue;
                if (found.gameObject.activeInHierarchy) return found;
                if (first == null) first = found;
            }
            return first;
        }

        private static PuzzleLock FindPuzzleByGuid(string guid) => FindCopy(guid, oss => oss.puzzleLock);
    }
}
