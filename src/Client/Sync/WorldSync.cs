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
        }

        // True while applying a received change, so our own Postfixes don't rebroadcast it.
        internal static bool Suppress;

        // Grace window after a scene load during which we ignore state changes (they're the game
        // restoring the save, not player interactions).
        private static float _graceUntil = -1f;
        private const float GraceSeconds = 4f;

        public static void NotifySceneLoaded() => _graceUntil = Time.time + GraceSeconds;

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

        private static void Broadcast(InteractionObject io, Kind kind, int state)
        {
            if (Suppress || InGrace) return; // network echo, or save-restore noise
            string guid = GuidOf(io);
            if (string.IsNullOrEmpty(guid)) return;
            CoopNet.SendObjectState(guid, (byte)kind, state);
            MelonLogger.Msg($"[world] local {kind} on {guid} (state={state}) → broadcast");
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ToggleDoor))]
        private static class ToggleDoorPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Door, __instance.isDoorOpen ? 1 : 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.UnlockDoor))]
        private static class UnlockDoorPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Unlock, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.SetState))]
        private static class SetStatePatch
        {
            private static void Postfix(InteractionObject __instance, int state) =>
                Broadcast(__instance, Kind.SetState, state);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ActivateGenerator))]
        private static class ActivateGeneratorPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Generator, 1);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.DeactivateGenerator))]
        private static class DeactivateGeneratorPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Generator, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.ActivatePump))]
        private static class ActivatePumpPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Pump, 0);
        }

        // The sealed "bar" that a blowtorch cuts: the game moves a target Transform away.
        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.SetTargetAsTransform))]
        private static class SetTargetPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Seal, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.MiscInteraction))]
        private static class MiscPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.Misc, 0);
        }

        [HarmonyPatch(typeof(InteractionObject), nameof(InteractionObject.NextPuzzleSwitchState))]
        private static class PuzzleSwitchPatch
        {
            private static void Postfix(InteractionObject __instance) =>
                Broadcast(__instance, Kind.PuzzleSwitch, 0);
        }

        // ---- Receive side ----

        public static void ApplyRemote(string guid, byte kindByte, int state)
        {
            var io = FindByGuid(guid);
            if (io == null)
            {
                MelonLogger.Warning($"[world] remote change for unknown object {guid} (kind={kindByte})");
                return;
            }

            var kind = (Kind)kindByte;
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
    }
}
