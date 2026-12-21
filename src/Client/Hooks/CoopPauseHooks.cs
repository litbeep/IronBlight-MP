using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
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
    // void Method(CallbackContext); when the personal pause is active we skip the original.
    // MainMenu.TogglePauseMenu is deliberately NOT in the list so Escape can still close the menu.
    //
    // These CANNOT be Harmony-patched on Iron Blight 1.01: CallbackContext is a large by-value struct,
    // and the Il2CppInterop trampoline access-violates boxing it (verified — the last two-instance
    // crasher). We hook each handler with a RAW NATIVE DETOUR instead. Every handler shares the same
    // ABI — void(self, CallbackContext* [by hidden pointer], MethodInfo*) — and we only need to DECIDE
    // whether to run the original (ignoring the struct's contents), so one delegate type + one suppress
    // predicate covers the whole list; each handler gets its own InputBlockHook (to hold its trampoline).
    internal static unsafe class CoopPauseInputBlock
    {
        // All handlers are instance void Method(CallbackContext). CallbackContext (>8 bytes) is passed
        // by hidden pointer; we never read it, so IntPtr suffices.
        [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        public delegate void CtxHandlerDel(IntPtr self, IntPtr ctx, IntPtr methodInfo);

        // One installed native detour over a single input handler.
        private sealed class InputBlockHook
        {
            private NativeHook<CtxHandlerDel> _hook;
            private CtxHandlerDel _detour, _orig;   // keep managed refs alive (GC)
            private readonly string _label;
            public bool Installed { get; private set; }

            // Release/close handlers still run while the F1 debug menu is open, so a trigger or aim
            // held when the menu opened is let go normally.
            private readonly bool _passWhileDebugMenu;
            public InputBlockHook(string label)
            {
                _label = label;
                _passWhileDebugMenu = Array.IndexOf(DebugMenuPassThrough, label) >= 0;
                _gateUse = label == "PuzzleKeyHandler.UseCurrentKey";   // single-use key arbitration
            }
            private readonly bool _gateUse;

            public bool Install(IntPtr nativePtr)
            {
                _detour = Detour;
                _orig = Net.NativeHooks.Attach(nativePtr, _detour, out _hook);
                Installed = true;
                return _orig != null;
            }

            private void Detour(IntPtr self, IntPtr ctx, IntPtr mi)
            {
                if (IsSuppressed(_passWhileDebugMenu)) return;   // swallow the input while paused / in the debug menu
                if (_gateUse && _orig != null)
                {
                    bool swallowed = false;
                    try { swallowed = Sync.KeyItemSync.GateUse(self, mi, _orig); }
                    catch (Exception e) { MelonLogger.Warning("[keyuse] gate threw (fail open): " + e.Message); }
                    if (swallowed) return;
                }
                if (_orig != null) _orig(self, ctx, mi);
            }
        }

        // True while the personal pause menu is open (or, unless exempt, the F1 debug menu).
        internal static bool IsSuppressed(bool passWhileDebugMenu)
        {
            try
            {
                return MainMenu_Update_NoPauseFreeze.PersonalPauseActive
                    || (!passWhileDebugMenu && Debugging.DebugMenu.IsOpen); // clicks in the F1 menu
            }
            catch { return false; }
        }

        private static readonly System.Collections.Generic.List<InputBlockHook> _hooks =
            new System.Collections.Generic.List<InputBlockHook>();
        private static readonly System.Collections.Generic.HashSet<string> _done =
            new System.Collections.Generic.HashSet<string>();
        private static bool _disabled;
        private static int _installedCount;

        private static readonly string[] DebugMenuPassThrough =
        {
            "GunHandler.OnUseReleased", "GunHandler.OnReloadCanceled", "GunHandler.ReleaseAim",
            "WorldMap.CloseMap", "ReadableSwapper.OnCloseJournal",
        };

        // (declaring type, method name) of every gameplay input handler to swallow while paused
        // (and, except DebugMenuPassThrough, while the F1 debug menu is open).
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

        // Called each frame from ModEntry.OnUpdate. Installs a native detour over each handler once its
        // declaring class is initialized (the interop methodinfo pointer is 0 until then), retrying the
        // stragglers on later frames. Honors the same opt-out flags ModEntry used for the old Apply().
        internal static void TryInstall()
        {
            if (_disabled) return;
            if (_done.Count >= Handlers.Length) return; // all handled

            if (!string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("IBMP_UNPATCH"))
                || System.Environment.GetEnvironmentVariable("IBMP_NO_INPUTBLOCK") == "1"
                || System.Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1")
            { _disabled = true; return; }
            if (Player.instance == null) return; // gameplay not live yet

            foreach (var (type, method) in Handlers)
            {
                string key = $"{type.Name}.{method}";
                if (_done.Contains(key)) continue;
                try
                {
                    var mi = AccessTools.Method(type, method);
                    if (mi == null) { MelonLogger.Warning($"[coop] pause-block: {key} not found"); _done.Add(key); continue; }

                    IntPtr ptr = Net.NativeHooks.ResolveNative(mi, key);
                    if (ptr == IntPtr.Zero) continue; // class not initialized yet — retry next frame

                    var hook = new InputBlockHook(key);
                    hook.Install(ptr);
                    _hooks.Add(hook);
                    _done.Add(key);
                    _installedCount++;
                }
                catch (System.Exception e)
                {
                    MelonLogger.Warning($"[coop] pause-block: failed to hook {key}: {e.Message}");
                    _done.Add(key);
                }
            }

            if (_done.Count >= Handlers.Length)
                MelonLogger.Msg($"[coop] pause-block: native-detoured {_installedCount}/{Handlers.Length} gameplay input handler(s).");
        }
    }
}
