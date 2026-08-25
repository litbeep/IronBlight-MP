using HarmonyLib;
using UnityEngine;
using Il2Cpp;
using MelonLoader;

// Co-op player death → DOWNED state (docs/coop-sync-design.md §9). Vanilla death runs Player.Die()
// which boots the player to the main menu — fatal to a co-op session. Instead we intercept Die()
// and put the player in an incapacitated "downed" state (alive but can't move), so a teammate can
// revive them. No menu boot.
//
// Slice 1: local interception only (die → downed, debug self-revive). Syncing the downed state to
// the other player and a real revive interaction come next.

namespace IronBlightMP.Sync
{
    internal static class DownedState
    {
        /// <summary>True while the LOCAL player is downed (incapacitated, awaiting revive).</summary>
        public static bool IsDowned { get; private set; }

        // Health the downed player is held at — positive so IsDead stays false and nothing
        // re-triggers the death flow.
        private const float DownedHealth = 1f;

        public static void EnterDowned()
        {
            var p = Player.instance;
            if (p == null) return;

            IsDowned = true;
            p.health = DownedHealth;

            var pm = PlayerMovement.instance;
            if (pm != null) pm.canMove = false;

            MelonLogger.Msg("[downed] local player DOWNED (incapacitated — awaiting revive)");
            ReviveSystem.NotifyLocalDowned(true); // let the teammate see + revive us
        }

        public static void Revive()
        {
            var p = Player.instance;
            if (p == null || !IsDowned) return;

            IsDowned = false;
            p.health = p.baseHealth > 0f ? p.baseHealth : 100f;

            var pm = PlayerMovement.instance;
            if (pm != null) pm.canMove = true;

            MelonLogger.Msg($"[downed] local player REVIVED (health {p.health})");
            ReviveSystem.NotifyLocalDowned(false); // clear our downed state on the teammate's side
        }
    }

    // Intercept death: in co-op, never run vanilla Die() (which boots to the menu) — go downed.
    [HarmonyPatch(typeof(Player), nameof(Player.Die))]
    internal static class Player_Die_Downed
    {
        private static bool Prefix()
        {
            if (!Net.CoopNet.IsHost && !Net.CoopNet.IsClient) return true; // singleplayer: vanilla death
            DownedState.EnterDowned();
            return false; // skip vanilla death/menu boot
        }
    }
}
