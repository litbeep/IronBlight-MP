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
        private enum Kind : byte
        {
            Door = 0,       // state = isDoorOpen (0/1)
            Unlock = 1,     // state unused
            SetState = 2,   // state = currentState (multi-state switch)
            Generator = 3,  // state = active (0/1)
            Pump = 4,       // state unused
            Seal = 5,       // state unused — the sealed "bar" moved away (SetTargetAsTransform)
            Misc = 6,       // state unused — MiscInteraction
            PuzzleSwitch = 7, // state unused — NextPuzzleSwitchState
            PuzzleUnlock = 8, // state unused — a PuzzleLock was unlocked with a key (e.g. blowtorch bar)
            Button = 9,     // state unused — PressButton (gate/elevator buttons; presses repeat, so no dedupe)
        }

        // True while applying a received change, so our own Postfixes don't rebroadcast it.
        internal static bool Suppress;

        // Grace window after a scene load during which we ignore state changes (they're the game
        // restoring the save, not player interactions).
        private static float _graceUntil = -1f;
        private const float GraceSeconds = 4f;

        public static void NotifySceneLoaded()
        {
            _graceUntil = Time.time + GraceSeconds;
            _lastState.Clear(); // states reset on (re)load; drop stale dedupe entries
            ChangeLog.OnSceneLoaded();
        }

        private static bool InGrace => Time.time < _graceUntil;
        internal static bool InGraceNow => InGrace;

        // World changes only make sense between players in the same scene. During a level load the NEW
        // scene restores its save (LoadObjectState) BEFORE scene init opens the grace window, which used to
        // broadcast a burst of door/generator "changes" to a teammate still elsewhere ("unknown object").
        private static bool OutOfScene => SceneSync.LoadingLocally || !SceneSync.SameScene;

        // An autoload / save-load from the main menu goes through SaveSync, not the level-load hook: both peers
        // still report "MainMenu" while the gameplay scene restores. So the object itself must live in the
        // scene we're in.
        private static bool InLocalScene(Component c) => c != null && c.gameObject.scene.name == SceneSync.LocalScene;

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
                   ?? io.GetComponentInParent<ObjectStateSave>()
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

        private static InteractionObject FindIo(string key) =>
            key.StartsWith("p:") ? FindByPath(key) : FindByGuid(key);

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
            if (Suppress || InGrace || SceneSync.LoadingLocally) return; // network echo, save-restore noise, or loading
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
        public static void HandlePressButton(InteractionObject io) => Broadcast(io, Kind.Button, 0, dedupe: false);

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
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Misc, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.NextPuzzleSwitchState))]
        private static class PuzzleSwitchPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.PuzzleSwitch, 0);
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

        // Per-frame check for puzzle locks that flipped to unlocked (see PuzzleUnlockPatch).
        public static void Tick()
        {
            for (int i = _pendingUnlock.Count - 1; i >= 0; i--)
            {
                var pl = _pendingUnlock[i];
                if (pl == null) { _pendingUnlock.RemoveAt(i); continue; }
                if (!pl.isUnlocked) continue; // still locked (failed/incomplete attempt) — keep waiting
                _pendingUnlock.RemoveAt(i);
                if (Suppress || InGrace || SceneSync.LoadingLocally) continue;
                if (!InLocalScene(pl)) continue;
                string guid = GuidOfPuzzle(pl);
                if (string.IsNullOrEmpty(guid)) continue;
                ChangeLog.RecordWorld(guid, (byte)Kind.PuzzleUnlock, 0, true);
                if (OutOfScene) continue;
                CoopNet.SendObjectState(guid, (byte)Kind.PuzzleUnlock, 0);
                MelonLogger.Msg($"[world] local PuzzleUnlock on {guid} → broadcast");
            }
        }

        private static string GuidOfPuzzle(PuzzleLock pl)
        {
            if (pl == null) return null;
            var oss = pl.GetComponent<ObjectStateSave>()
                   ?? pl.GetComponentInParent<ObjectStateSave>()
                   ?? pl.GetComponentInChildren<ObjectStateSave>(true);
            return oss != null ? oss.GetGuid() : null;
        }

        // ---- Receive side ----

        public static void ApplyRemote(string guid, byte kindByte, int state)
        {
            var kind = (Kind)kindByte;
            if (OutOfScene)   // sent from (or arriving in) another scene / mid-load: the object isn't ours to change
            {
                MelonLogger.Msg($"[world] dropped remote {kind} on {guid}: not in the teammate's scene (local '{SceneSync.LocalScene}', teammate '{SceneSync.RemoteScene}', loading={SceneSync.LoadingLocally})");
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
                Suppress = true;
                try { pl.UnlockByLoadGame(); MelonLogger.Msg($"[world] applied remote PuzzleUnlock on {guid}"); }
                catch (System.Exception e) { MelonLogger.Warning($"[world] apply PuzzleUnlock on {guid} threw: {e.Message}"); }
                finally { Suppress = false; }
                return;
            }

            var io = FindIo(guid);
            if (io == null)
            {
                MelonLogger.Warning($"[world] remote change for unknown object {guid} (kind={kindByte})");
                return;
            }
            if (!InLocalScene(io)) { MelonLogger.Msg($"[world] dropped remote {kind} on {guid}: object is not in our scene"); return; }

            Suppress = true;
            try
            {
                switch (kind)
                {
                    case Kind.Door:
                        bool wantOpen = state != 0;
                        if (wantOpen && io.isLocked) io.UnlockDoor(false); // peer opened it, so it is unlocked there
                        if (io.isDoorOpen != wantOpen)
                            io.ToggleDoor(false, !wantOpen, 1f, true, true); // forceClose when closing
                        break;
                    case Kind.Unlock:       io.UnlockDoor(true); break;
                    case Kind.SetState:     io.SetState(state); break;
                    case Kind.Generator:    if (state != 0) io.ActivateGenerator(); else io.DeactivateGenerator(); break;
                    case Kind.Pump:         io.ActivatePump(); break;
                    case Kind.Seal:         io.SetTargetAsTransform(); break;
                    case Kind.Misc:         io.MiscInteraction(); break;
                    case Kind.PuzzleSwitch: io.NextPuzzleSwitchState(); break;
                    case Kind.Button:       io.PressButton(true); break;
                }
                MelonLogger.Msg($"[world] applied remote {kind} on {guid} (state={state})");
            }
            catch (System.Exception e)
            {
                MelonLogger.Warning($"[world] apply {kind} on {guid} threw: {e.Message}");
            }
            finally { Suppress = false; }
        }

        // Linear scan of active ObjectStateSave components. Interactions are infrequent, so this
        // is fine; if it ever shows up hot, cache a guid→InteractionObject dictionary per scene.
        private static InteractionObject FindByGuid(string guid)
        {
            var all = UnityEngine.Object.FindObjectsOfType<ObjectStateSave>();
            foreach (var oss in all)
            {
                if (oss == null) continue;
                if (oss.GetGuid() != guid) continue;
                // Several objects can share a parent's guid; prefer one that actually has an InteractionObject.
                var io = oss.interactionObject ?? oss.GetComponent<InteractionObject>();
                if (io != null) return io;
            }
            return null;
        }

        private static PuzzleLock FindPuzzleByGuid(string guid)
        {
            var all = UnityEngine.Object.FindObjectsOfType<ObjectStateSave>();
            foreach (var oss in all)
            {
                if (oss == null) continue;
                if (oss.GetGuid() == guid && oss.puzzleLock != null)
                    return oss.puzzleLock;
            }
            return null;
        }
    }
}
