using HarmonyLib;
using Il2Cpp;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    // Key items are single-owner in co-op. When the local player uses a locked door / puzzle lock whose key a
    // teammate holds, show "<name> has the <item>". Interaction.Interact() has no parameters, so a Harmony
    // prefix is safe; it only observes and never skips the original.
    [HarmonyPatch(typeof(Interaction), nameof(Interaction.Interact))]
    internal static class Interaction_Interact_LockNotice
    {
        private static void Prefix()
        {
            try { Sync.KeyItemSync.OnInteract(); }
            catch (System.Exception e) { MelonLogger.Warning("[keyitem] lock notice threw: " + e.Message); }
            try { Sync.UnlockSync.OnInteract(); }
            catch (System.Exception e) { MelonLogger.Warning("[unlock] interact observer threw: " + e.Message); }
        }
    }
}
