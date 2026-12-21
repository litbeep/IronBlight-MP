using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using IronBlightMP.Net;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on MainMenu.OnMainMenu(bool isSave) (the pause menu's "Main Menu" button; value-type arg).
    // The detour tells CoopSession the local player is quitting to the menu (host: ReturnToLobby to the clients,
    // client: leave the session once the menu is up), then runs the original.
    // Our own calls: asPlayer=false uses the trampoline (no session logic, e.g. Iron Man game over keeps everyone
    // in the session); asPlayer=true goes through the detour (as if the player pressed the button).
    // Opt-out: IBMP_NO_LOBBY_RETURN=1.
    internal static unsafe class MenuDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OnMainMenuDel(IntPtr self, byte isSave, IntPtr mi);

        private static NativeHook<OnMainMenuDel> _hook;
        private static OnMainMenuDel _detour, _orig;
        private static IntPtr _ptr;
        private static bool _done;
        private static float _nextTry;

        public static bool Disabled => Environment.GetEnvironmentVariable("IBMP_NO_LOBBY_RETURN") == "1";

        public static void TryInstall()
        {
            if (_done) return;
            if (Disabled) { _done = true; return; }
            float now = UnityEngine.Time.realtimeSinceStartup;   // a renamed method would log an error per try: retry every 2 s
            if (now < _nextTry) return;
            _nextTry = now + 2f;
            try { _ = MainMenu.instance; }
            catch { return; }

            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(MainMenu), "OnMainMenu", new[] { typeof(bool) }, "MainMenu.OnMainMenu");
                if (ptr == IntPtr.Zero) return;
                _ptr = ptr;
                _detour = OnMainMenuDetour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                MelonLogger.Msg($"[native] MainMenu.OnMainMenu native detour ATTACHED (orig={(_orig != null)}).");
                _done = true;
            }
            catch (Exception e) { MelonLogger.Error("[native] MainMenu.OnMainMenu install failed: " + e); _done = true; }
        }

        /// <summary>MainMenu.OnMainMenu(isSave). asPlayer=false runs the original only; true goes through the detour.</summary>
        public static bool CallOnMainMenu(bool isSave, bool asPlayer)
        {
            var mm = MainMenu.instance;
            if (mm == null) return false;
            if (_ptr == IntPtr.Zero) _ptr = NativeHooks.ResolveNative(typeof(MainMenu), "OnMainMenu", new[] { typeof(bool) }, "MainMenu.OnMainMenu");
            if (_ptr == IntPtr.Zero) return false;
            var d = (asPlayer || _orig == null)
                ? Marshal.GetDelegateForFunctionPointer<OnMainMenuDel>(_ptr)
                : _orig;
            d(mm.Pointer, (byte)(isSave ? 1 : 0), IntPtr.Zero);
            return true;
        }

        private static void OnMainMenuDetour(IntPtr self, byte isSave, IntPtr mi)
        {
            try { CoopSession.OnLocalQuitToMenu(isSave != 0); }
            catch (Exception e) { MelonLogger.Error("[session] OnMainMenu shim threw: " + e); }
            if (_orig != null) _orig(self, isSave, mi);
        }
    }
}
