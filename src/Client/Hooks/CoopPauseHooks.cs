using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;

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
            if (System.Environment.GetEnvironmentVariable("IBMP_FOCUS_SKIP") == "1") return false; // diag: skip original entirely
            if (hasFocus) return true; // regaining focus — let vanilla handle it

            if (!_loggedOnce)
            {
                MelonLogger.Msg("[coop] focus lost — suppressing vanilla pause (co-op keeps running)");
                _loggedOnce = true;
            }
            return false; // losing focus — do NOT pause
        }
    }

    // Co-op behavior: the Escape pause menu must NOT freeze the shared world, but it must still
    // behave like a real menu for the player who opened it. We turn the vanilla global freeze into
    // a "personal pause":
    //   * the world keeps running for everyone (Time.timeScale held at 1);
    //   * the LOCAL player's look (PlayerCamera) and movement (PlayerMovement) are suspended;
    //   * the cursor is freed so menu buttons are clickable;
    //   * all gameplay input handlers (fire/reload/cock/aim/use/inventory/heal/save/…) are swallowed
    //     via CoopPauseInputBlock so you can't act on the world while the menu is up.
    //
    // Why not just disable the input action map: the game's fire/reload paths do NOT gate on the
    // InputAction's enabled state (verified — actions read disabled yet still fired), so we block at
    // the handler-method level instead (see CoopPauseInputBlock). Driven from MainMenu.Update (which
    // keeps firing at any timeScale) so it also self-heals if the pause coroutine zeroes timeScale a
    // frame late.
    [HarmonyPatch(typeof(MainMenu), "Update")]
    internal static class MainMenu_Update_NoPauseFreeze
    {
        private static bool _personalPaused;
        private static PlayerCamera _cam;
        private static PlayerMovement _move;
        private static bool _camWasEnabled, _moveWasEnabled;

        // True while the local pause menu is open during a co-op session. Read by CoopPauseInputBlock.
        internal static bool PersonalPauseActive => _personalPaused;

        private static void Prefix(MainMenu __instance)
        {
            if (!CoopNet.IsRunning)            // singleplayer: leave vanilla pause fully intact
            {
                if (_personalPaused) Restore();
                return;
            }

            if (__instance.isPaused)
            {
                if (Time.timeScale != 1f) Time.timeScale = 1f; // keep the shared world running

                if (!_personalPaused) Apply();

                // Hold the cursor free every frame — the look controller and other systems may
                // otherwise re-lock it.
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else if (_personalPaused)
            {
                Restore();
            }
        }

        private static void Apply()
        {
            _cam = PlayerCamera.instance;
            var player = Player.instance;
            _move = player != null ? player.GetComponentInChildren<PlayerMovement>(true) : null;

            if (_cam != null) { _camWasEnabled = _cam.enabled; _cam.enabled = false; }
            if (_move != null) { _moveWasEnabled = _move.enabled; _move.enabled = false; }

            _personalPaused = true; // arms CoopPauseInputBlock (swallows gameplay input handlers)
            MelonLogger.Msg("[coop] pause menu open — personal pause (world runs, gameplay input off, cursor freed)");
        }

        private static void Restore()
        {
            _personalPaused = false; // disarm the input block first

            if (_cam != null) _cam.enabled = _camWasEnabled;
            if (_move != null) _move.enabled = _moveWasEnabled;
            _cam = null;
            _move = null;

            // Hand the cursor back to the first-person controller.
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }
    }

    // Swallows gameplay input while the co-op pause menu is open. The game's input handlers are all
    // void Method(CallbackContext); we prefix the gameplay ones with a shared guard that skips the
    // original when the personal pause is active. MainMenu.TogglePauseMenu is deliberately NOT in the
    // list so Escape can still close the menu. Patched manually (not via attributes) from ModEntry so
    // one prefix can cover the whole curated list.
    internal static class CoopPauseInputBlock
    {
        // (declaring type, method name) of every gameplay input handler to swallow while paused.
        private static readonly (System.Type type, string method)[] Handlers = new (System.Type, string)[]
        {
            (typeof(GunHandler), "OnUsePressed"),        // fire / trigger press → TryShoot
            (typeof(GunHandler), "OnUseReleased"),
            (typeof(GunHandler), "OnCockGun"),           // rack / clear jam
            (typeof(GunHandler), "OnReloadPerformed"),
            (typeof(GunHandler), "OnReloadCanceled"),
            (typeof(GunHandler), "ToggleAim"),
            (typeof(GunHandler), "ReleaseAim"),
            (typeof(InventoryUI), "OnToggleInventory"),  // open/close inventory
            (typeof(InventoryUI), "UseOrEquipItem"),
            (typeof(InventoryUI), "DropItem"),
            (typeof(InventoryUI), "GunToQuickSlot1"),
            (typeof(InventoryUI), "GunToQuickSlot2"),
            (typeof(InventoryUI), "GunToQuickSlot3"),
            (typeof(InventorySlotSelector), "UseCurrentKey"),
            (typeof(PuzzleKeyHandler), "UseCurrentKey"),
            (typeof(Player), "Kick"),
            (typeof(Player), "QuickHeal"),
            (typeof(Player), "SaveGame"),                // no saving from a co-op pause menu
            (typeof(Player), "LoadGame"),
            (typeof(BeltUI), "OnBelt"),
            (typeof(WorldMap), "ToggleMap"),
            (typeof(WorldMap), "CloseMap"),
            (typeof(ReadableSwapper), "OnJournal"),
            (typeof(ReadableSwapper), "OnCloseJournal"),
        };

        // Shared prefix: return false to swallow the input while the co-op pause menu is open.
        private static bool BlockPrefix()
        {
            return !MainMenu_Update_NoPauseFreeze.PersonalPauseActive;
        }

        // Called once from ModEntry after Harmony PatchAll. Patches every handler with BlockPrefix.
        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            var prefix = new HarmonyMethod(typeof(CoopPauseInputBlock).GetMethod(
                nameof(BlockPrefix), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));

            int n = 0;
            foreach (var (type, method) in Handlers)
            {
                try
                {
                    var mi = AccessTools.Method(type, method);
                    if (mi == null) { MelonLogger.Warning($"[coop] pause-block: {type.Name}.{method} not found"); continue; }
                    harmony.Patch(mi, prefix: prefix);
                    n++;
                }
                catch (System.Exception e)
                {
                    MelonLogger.Warning($"[coop] pause-block: failed to patch {type.Name}.{method}: {e.Message}");
                }
            }
            MelonLogger.Msg($"[coop] pause-block: guarded {n} gameplay input handler(s).");
        }
    }
}
