using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

// First real co-op sync: replicate the local player's shots to peers.
// (docs/coop-sync-design.md §3 — combat.)

namespace IronBlightMP.Sync
{
    /// <summary>
    /// When the local player fires, report it to the host so it can be shown on the remote
    /// player's avatar. Postfix (not Prefix) so we only send for shots the game actually
    /// took. Reading <see cref="GunHandler"/> fields here is safe: LiteNetLib is pumped on
    /// the main thread, and Harmony postfixes run on the calling (main) thread too.
    /// </summary>
    [HarmonyPatch(typeof(GunHandler), "TryShoot")]
    internal static class GunHandler_TryShoot_Sync
    {
        private static bool Prefix()
        {
            // Suppress shooting when clicking inside the debug menu
            if (Debugging.DebugMenu.IsOpen) return false;
            return true;
        }

        private static void Postfix(GunHandler __instance)
        {
            MelonLogger.Msg($"[sync] local shot (shotCount={__instance.shotCount}, aiming={__instance.isAiming}) -> host");
            CoopNet.ReportLocalShot(__instance.shotCount, __instance.isAiming);
        }
    }

}
