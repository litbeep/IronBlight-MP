using UnityEngine;
using UnityEngine.InputSystem;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// Co-op revive (docs/coop-sync-design.md §9). When a teammate is downed ([[DownedState]]), a
// standing player walks up and HOLDS the interact key to revive them; UI/ReviveMeter shows the hold.
//
// Flow: the downed player broadcasts PlayerDowned(true). The other player, if close enough and
// holding the key, accumulates progress; at 100% it sends PlayerRevive to the downed peer, who
// runs DownedState.Revive() and broadcasts PlayerDowned(false).

namespace IronBlightMP.Sync
{
    internal static class ReviveSystem
    {
        // Is the REMOTE teammate currently downed (so we can revive them)?
        private static bool _remoteDowned;

        /// <summary>Whether the remote teammate is currently downed.</summary>
        public static bool RemoteDowned => _remoteDowned;

        internal static bool InReach { get; private set; }       // teammate down and close enough to revive
        internal static float Progress { get; private set; }     // 0..1 revive hold progress
        internal static bool Holding { get; private set; }
        internal static float RevivedAt { get; private set; } = -999f; // unscaled time of our last completed revive
        internal static Vector3 DownedPos { get; private set; }
        internal static float CalledUntil { get; private set; } = -999f; // unscaled time the teammate's call for help ends

        private const float ReviveSeconds = 3f; // hold time to revive
        private const float ReviveRange = 3f;   // metres from the downed teammate
        private const float CallSeconds = 10f;
        private const float StaleDownedSeconds = 1f; // a PlayerDowned(true) sent before our revive arrived

        // Revive is held with the interact key. Iron Blight's interact is 'E'; change here if needed.
        internal static readonly Key InteractKey = Key.E;

        /// <summary>Clear all revive state (call on scene (re)load).</summary>
        public static void Reset()
        {
            _remoteDowned = false;
            ClearHold();
            RevivedAt = -999f;
            CalledUntil = -999f;
            DownedPos = Vector3.zero;
        }

        /// <summary>The teammate left: nobody to revive.</summary>
        public static void PeerLeft() => Reset();

        private static void ClearHold()
        {
            InReach = false;
            Holding = false;
            Progress = 0f;
        }

        /// <summary>Local player's downed state changed — tell the peer.</summary>
        public static void NotifyLocalDowned(bool downed) => CoopNet.SendDowned(downed);

        /// <summary>Peer reported their downed state (repeated while they stay down).</summary>
        public static void ApplyRemoteDowned(bool downed)
        {
            if (downed && Time.unscaledTime - RevivedAt < StaleDownedSeconds) return;

            if (!downed) CalledUntil = -999f;
            if (downed != _remoteDowned)
            {
                _remoteDowned = downed;
                if (!downed) ClearHold();
                MelonLogger.Msg($"[revive] remote teammate {(downed ? "is DOWN — hold " + InteractKey + " near them to revive" : "revived")}");
            }

            // If we're already down too, the whole party is down → game over.
            if (downed && DownedState.IsDowned) DownedState.TriggerGameOver();
        }

        /// <summary>The downed teammate called for help.</summary>
        public static void OnCallOut()
        {
            if (_remoteDowned) CalledUntil = Time.unscaledTime + CallSeconds;
        }

        /// <summary>Reviver logic — call every frame.</summary>
        public static void Tick()
        {
            // Can't revive if there's no downed teammate, or WE are downed ourselves.
            if (!_remoteDowned || DownedState.IsDowned || Player.instance == null) { ClearHold(); return; }

            Vector3 me = Player.instance.transform.position;
            if (!PlayerSync.TryGetNearestAvatarPos(me, out Vector3 downedPos)) { ClearHold(); return; }
            DownedPos = downedPos;

            InReach = (downedPos - me).sqrMagnitude <= ReviveRange * ReviveRange;
            var kb = Keyboard.current;
            Holding = InReach && !Hooks.MainMenu_Update_NoPauseFreeze.PersonalPauseActive
                      && kb != null && kb[InteractKey].isPressed;

            if (!Holding) { Progress = 0f; return; }

            Progress += Time.deltaTime / ReviveSeconds;
            if (Progress >= 1f)
            {
                ClearHold();
                CoopNet.SendRevive();  // tell the downed peer to get up
                _remoteDowned = false; // optimistic; the peer's PlayerDowned(false) confirms
                RevivedAt = Time.unscaledTime;
                CalledUntil = -999f;
                MelonLogger.Msg("[revive] revive complete — teammate up");
            }
        }
    }
}
