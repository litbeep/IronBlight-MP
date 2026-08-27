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
        }

        private static bool InGrace => Time.time < _graceUntil;

        // ---- Send side ----

        private static string GuidOf(InteractionObject io)
        {
            if (io == null) return null;
            var oss = io.GetComponent<ObjectStateSave>()
                   ?? io.GetComponentInParent<ObjectStateSave>()
                   ?? io.GetComponentInChildren<ObjectStateSave>(true);
            return oss != null ? oss.GetGuid() : null;
        }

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

        private static void Broadcast(InteractionObject io, Kind kind, int state)
        {
            if (Suppress || InGrace) return; // network echo, or save-restore noise
            string guid = GuidOf(io);
            if (string.IsNullOrEmpty(guid)) return;
            if (!StateChanged(guid, kind, state)) return; // unchanged — don't echo the same state
            CoopNet.SendObjectState(guid, (byte)kind, state);
            MelonLogger.Msg($"[world] local {kind} on {guid} (state={state}) → broadcast");
        }

        // Use a PREFIX and compute the TARGET state. ToggleDoor animates and only flips
        // `isDoorOpen` at the end, so reading it in a Postfix gives the stale pre-toggle value —
        // which broadcast the door's state one interaction behind and inverted it on the peer.
        // Before the call: forceClose ⇒ target closed; otherwise it toggles ⇒ target = !current.
        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ToggleDoor))]
        private static class ToggleDoorPatch
        {
            private static void Prefix(InteractionObject __instance, bool forceClose)
            {
                int target = forceClose ? 0 : (__instance.isDoorOpen ? 0 : 1);
                Broadcast(__instance, Kind.Door, target);
            }
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.UnlockDoor))]
        private static class UnlockDoorPatch
        {
            private static void Prefix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Unlock, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.SetState))]
        private static class SetStatePatch
        {
            private static void Prefix(InteractionObject __instance, int state) =>
                Broadcast(__instance, Kind.SetState, state);
        }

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
                if (Suppress || InGrace) continue;
                string guid = GuidOfPuzzle(pl);
                if (string.IsNullOrEmpty(guid)) continue;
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
            // Remember what we just applied, so if the local game re-affirms this same state
            // (e.g. an auto-close re-fires ToggleDoor) we don't echo it straight back.
            _lastState[guid + ":" + (int)kind] = state;

            // PuzzleUnlock resolves a PuzzleLock, not an InteractionObject.
            if (kind == Kind.PuzzleUnlock)
            {
                var pl = FindPuzzleByGuid(guid);
                if (pl == null) { MelonLogger.Warning($"[world] remote PuzzleUnlock for unknown lock {guid}"); return; }
                if (pl.isUnlocked) return; // already unlocked here
                Suppress = true;
                try { pl.UnlockByLoadGame(); MelonLogger.Msg($"[world] applied remote PuzzleUnlock on {guid}"); }
                catch (System.Exception e) { MelonLogger.Warning($"[world] apply PuzzleUnlock on {guid} threw: {e.Message}"); }
                finally { Suppress = false; }
                return;
            }

            var io = FindByGuid(guid);
            if (io == null)
            {
                MelonLogger.Warning($"[world] remote change for unknown object {guid} (kind={kindByte})");
                return;
            }

            Suppress = true;
            try
            {
                switch (kind)
                {
                    case Kind.Door:
                        bool wantOpen = state != 0;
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
                if (oss.GetGuid() == guid)
                    return oss.interactionObject ?? oss.GetComponent<InteractionObject>();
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
