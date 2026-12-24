using HarmonyLib;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    // The use key is consumed inside Interaction.ScanObject(), and with isNoScan set it drops the aimed object,
    // outline and prompt. No parameters, so a Harmony prefix is safe.
    [HarmonyPatch(typeof(Interaction), nameof(Interaction.ScanObject))]
    internal static class Interaction_ScanObject_Downed
    {
        private static bool _warned;

        private static void Prefix(Interaction __instance)
        {
            try
            {
                Sync.BikePassenger.OnScan(__instance);
                Sync.DownedState.ScanBlocked(__instance);
            }
            catch (System.Exception e)
            {
                if (!_warned) { _warned = true; MelonLogger.Warning("[downed] scan block threw: " + e.Message); }
            }
        }
    }
}
