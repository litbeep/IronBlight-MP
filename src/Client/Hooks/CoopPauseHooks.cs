using HarmonyLib;
using Il2Cpp;
using MelonLoader;

// Co-op behavior: keep the shared world running when a player's window loses focus.
//
// Vanilla singleplayer pauses on focus loss (MainMenu.OnApplicationFocus(false) → the pause
// menu / OnPause path). That's correct for one player, but in co-op the world is shared: if
// the host alt-tabs, the whole session must NOT freeze for everyone. We already set
// Application.runInBackground = true (so the loop keeps ticking); this removes the game's own
// deliberate pause-on-blur so simulation actually continues.
//
// We only skip the original when focus is LOST. On focus regain (hasFocus == true) we let the
// vanilla handler run, in case it does useful restore work.

namespace IronBlightMP.Hooks
{
    [HarmonyPatch(typeof(MainMenu), "OnApplicationFocus")]
    internal static class MainMenu_OnApplicationFocus_NoPause
    {
        private static bool _loggedOnce;

        // Return false to skip the original method (suppress the pause); true to run it.
        private static bool Prefix(bool hasFocus)
        {
            if (hasFocus) return true; // regaining focus — let vanilla handle it

            if (!_loggedOnce)
            {
                MelonLogger.Msg("[coop] focus lost — suppressing vanilla pause (co-op keeps running)");
                _loggedOnce = true;
            }
            return false; // losing focus — do NOT pause
        }
    }
}
