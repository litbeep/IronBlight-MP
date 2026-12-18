using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using MelonLoader.NativeUtils;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // RAW NATIVE DETOURS for the co-op save sync (docs/coop-sync-design.md section 7):
    //   SaveSystem.SaveGame(bool)        host: mirror the finished save file to the client
    //   SaveSystem.GetSlotPath(int)      client: redirect slot files into IBMP_Coop\<host>\
    //   SaveSystem.ResolveSavePath(int)  (same)
    //   SaveSystem.get_saveIndexPath     (same, saveindex.json)
    //   MainMenu.OnContinue(bool)        host: announce a coordinated load; client: swallow -> LoadRequest
    // SaveSystem.saveDirectory / *SavePath are computed get-only properties (no static field to patch), so
    // the redirect is done on the slot/index path getters; modifiers/gameMode/tutorial paths stay shared.
    // Value-type args (bool/int) -> native detours only; our own calls go through the trampolines.
    // Opt-out: IBMP_NO_SAVE_SYNC=1.
    internal static unsafe class SaveDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SaveGameDel(byte isTrigger, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OnContinueDel(IntPtr self, byte reset, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr PathIntDel(int slot, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr PathGetDel(IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OnMainMenuDel(IntPtr self, byte isSave, IntPtr mi);

        private static NativeHook<SaveGameDel> _sgHook;      private static SaveGameDel _sgDetour, _sgOrig;
        private static NativeHook<OnContinueDel> _ocHook;    private static OnContinueDel _ocDetour, _ocOrig;
        private static NativeHook<PathIntDel> _gspHook;      private static PathIntDel _gspDetour, _gspOrig;
        private static NativeHook<PathIntDel> _rspHook;      private static PathIntDel _rspDetour, _rspOrig;
        private static NativeHook<PathGetDel> _sipHook;      private static PathGetDel _sipDetour, _sipOrig;
        private static IntPtr _sgPtr, _ocPtr, _omPtr;
        private static bool _sgDone, _ocDone, _gspDone, _rspDone, _sipDone, _disabled;

        public static bool Ready => _sgDone && _ocDone && _gspDone && _rspDone && _sipDone;

        public static void TryInstall()
        {
            if (_disabled || Ready) return;
            if (SaveSync.Disabled) { _disabled = true; return; }
            try
            {
                // Touch the classes so the interop static ctors run and the methodinfo pointers get filled.
                _ = SaveSystem.SAVE_SLOT_COUNT;
                _ = MainMenu.instance;
            }
            catch { return; }

            if (!_sgDone) _sgDone = Install(typeof(SaveSystem), "SaveGame", new[] { typeof(bool) }, ref _sgPtr,
                ref _sgDetour, SaveGameDetour, ref _sgOrig, ref _sgHook, "SaveSystem.SaveGame");
            if (!_ocDone) _ocDone = Install(typeof(MainMenu), "OnContinue", new[] { typeof(bool) }, ref _ocPtr,
                ref _ocDetour, OnContinueDetour, ref _ocOrig, ref _ocHook, "MainMenu.OnContinue");
            IntPtr dummy = IntPtr.Zero;
            if (!_gspDone) _gspDone = Install(typeof(SaveSystem), "GetSlotPath", new[] { typeof(int) }, ref dummy,
                ref _gspDetour, GetSlotPathDetour, ref _gspOrig, ref _gspHook, "SaveSystem.GetSlotPath");
            if (!_rspDone) _rspDone = Install(typeof(SaveSystem), "ResolveSavePath", new[] { typeof(int) }, ref dummy,
                ref _rspDetour, ResolveSavePathDetour, ref _rspOrig, ref _rspHook, "SaveSystem.ResolveSavePath");
            if (!_sipDone) _sipDone = InstallIndexGetter();
        }

        private static bool Install<T>(Type type, string name, Type[] ps, ref IntPtr ptrField, ref T detourField, T detour,
            ref T origField, ref NativeHook<T> hookField, string label) where T : Delegate
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(type, name, ps, label);
                if (ptr == IntPtr.Zero) return false;
                ptrField = ptr;
                detourField = detour;
                origField = NativeHooks.Attach(ptr, detourField, out hookField);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={(origField != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); return true; }
        }

        private static bool InstallIndexGetter()
        {
            try
            {
                var getter = typeof(SaveSystem).GetProperty("saveIndexPath")?.GetGetMethod(true);
                IntPtr ptr = NativeHooks.ResolveNative(getter, "SaveSystem.get_saveIndexPath");
                if (ptr == IntPtr.Zero) return false;
                _sipDetour = SaveIndexPathDetour;
                _sipOrig = NativeHooks.Attach(ptr, _sipDetour, out _sipHook);
                MelonLogger.Msg($"[native] SaveSystem.get_saveIndexPath native detour ATTACHED (orig={(_sipOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] SaveSystem.get_saveIndexPath install failed: " + e); return true; }
        }

        // ---- our own calls (bypass our shims: invoke the trampolines / raw pointers) ----

        /// <summary>SaveSystem.SaveGame(isTriggerSave). viaDetour=true goes through the hooked entry (host mirror runs).</summary>
        public static bool CallSaveGame(bool isTrigger, bool viaDetour = true)
        {
            var d = (viaDetour || _sgOrig == null) ? (_sgPtr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<SaveGameDel>(_sgPtr) : null) : _sgOrig;
            if (d == null) { MelonLogger.Warning("[save-sync] SaveGame native not resolved"); return false; }
            d((byte)(isTrigger ? 1 : 0), IntPtr.Zero);
            return true;
        }

        /// <summary>MainMenu.OnContinue(reset). viaDetour=false runs the ORIGINAL (no host announce / client swallow).</summary>
        public static bool CallOnContinue(bool reset, bool viaDetour)
        {
            var mm = MainMenu.instance;
            if (mm == null) { MelonLogger.Warning("[save-sync] MainMenu.instance null"); return false; }
            var d = (viaDetour || _ocOrig == null) ? (_ocPtr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<OnContinueDel>(_ocPtr) : null) : _ocOrig;
            if (d == null) { MelonLogger.Warning("[save-sync] OnContinue native not resolved"); return false; }
            d(mm.Pointer, (byte)(reset ? 1 : 0), IntPtr.Zero);
            return true;
        }

        /// <summary>MainMenu.OnMainMenu(isSave) via its native pointer (value-type arg).</summary>
        public static bool CallOnMainMenu(bool isSave)
        {
            var mm = MainMenu.instance;
            if (mm == null) return false;
            if (_omPtr == IntPtr.Zero) _omPtr = NativeHooks.ResolveNative(typeof(MainMenu), "OnMainMenu", new[] { typeof(bool) }, "MainMenu.OnMainMenu");
            if (_omPtr == IntPtr.Zero) return false;
            Marshal.GetDelegateForFunctionPointer<OnMainMenuDel>(_omPtr)(mm.Pointer, (byte)(isSave ? 1 : 0), IntPtr.Zero);
            return true;
        }

        // ---- shims ----

        private static void SaveGameDetour(byte isTrigger, IntPtr mi)
        {
            if (_sgOrig != null) _sgOrig(isTrigger, mi);
            try { SaveSync.HostOnSaveGame(isTrigger != 0); }
            catch (Exception e) { MelonLogger.Error("[save-sync] SaveGame shim threw: " + e); }
        }

        private static void OnContinueDetour(IntPtr self, byte reset, IntPtr mi)
        {
            bool runOrig = true;
            try { runOrig = SaveSync.OnContinueIntercept(); }
            catch (Exception e) { MelonLogger.Error("[save-sync] OnContinue shim threw: " + e); }
            if (runOrig && _ocOrig != null) _ocOrig(self, reset, mi);
        }

        private static IntPtr GetSlotPathDetour(int slot, IntPtr mi) => RedirectResult(_gspOrig(slot, mi));
        private static IntPtr ResolveSavePathDetour(int slot, IntPtr mi) => RedirectResult(_rspOrig(slot, mi));
        private static IntPtr SaveIndexPathDetour(IntPtr mi) => RedirectResult(_sipOrig(mi));

        private static IntPtr RedirectResult(IntPtr il2cppString)
        {
            try
            {
                if (il2cppString == IntPtr.Zero || !SaveSync.RedirectActive) return il2cppString;
                string s = IL2CPP.Il2CppStringToManaged(il2cppString);
                string t = SaveSync.Redirect(s);
                return ReferenceEquals(s, t) || s == t ? il2cppString : IL2CPP.ManagedStringToIl2Cpp(t);
            }
            catch (Exception e) { MelonLogger.Error("[save-sync] path redirect threw: " + e); return il2cppString; }
        }
    }
}
