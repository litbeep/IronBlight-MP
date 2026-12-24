using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using MelonLoader;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // RAW NATIVE DETOURS for the co-op save sync (docs/coop-sync-design.md section 7):
    //   SaveSystem.SaveGame(bool)        host: mirror the finished save file to the client
    //   SaveSystem.GetSlotPath(int)      client: redirect slot files into IBMP_Coop\<host>\
    //   SaveSystem.ResolveSavePath(int)  (same)
    //   SaveSystem.get_saveIndexPath     (same, saveindex.json)
    //   SaveSystem.get_saveDirectory     (same, root folder)
    //   SaveSystem.get_modifiersSavePath (same)
    //   SaveSystem.get_gameModeSavePath  (same)
    //   SaveSystem.get_tutorialSavePath  (same)
    //   MainMenu.OnContinue(bool)        host: announce a coordinated load; client: swallow -> LoadRequest
    //   SaveSystem.DeleteSave()          while redirected: delete the co-op files only (the original also deletes
    //                                    the map fog in persistentDataPath, which is not redirected)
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
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DeleteSaveDel(IntPtr mi);

        private static SaveGameDel _sgOrig;
        private static OnContinueDel _ocOrig;
        private static PathIntDel _gspOrig, _rspOrig;
        private static PathGetDel _sipOrig, _sdOrig, _modOrig, _gmOrig, _tutOrig;
        private static PathGetDel _fowOrig;   // FogOfWarManager.DefaultSavePath (map fog, 'FOW<scene>')
        private static DeleteSaveDel _dsOrig;
        private static IntPtr _sgPtr, _ocPtr;
        private static bool _sgDone, _ocDone, _gspDone, _rspDone, _sipDone, _sdDone, _modDone, _gmDone, _tutDone, _fowDone, _dsDone, _disabled;

        public static bool Ready => _sgDone && _ocDone && _gspDone && _rspDone && _sipDone && _sdDone && _modDone && _gmDone && _tutDone && _fowDone && _dsDone;

        // Urgent: the co-op save redirect must stand before the menu can be used.
        public static void TryInstall()
        {
            if (_disabled || Ready) return;
            if (SaveSync.Disabled) { _disabled = true; return; }

            if (!_sgDone) _sgDone = NativeHooks.Install(typeof(SaveSystem), "SaveGame", new[] { typeof(bool) },
                SaveGameDetour, ref _sgOrig, urgent: true);
            if (!_ocDone) _ocDone = NativeHooks.Install(typeof(MainMenu), "OnContinue", new[] { typeof(bool) },
                OnContinueDetour, ref _ocOrig, urgent: true);
            if (!_dsDone) _dsDone = NativeHooks.Install(typeof(SaveSystem), "DeleteSave", Type.EmptyTypes,
                DeleteSaveDetour, ref _dsOrig, urgent: true);
            if (!_gspDone) _gspDone = NativeHooks.Install(typeof(SaveSystem), "GetSlotPath", new[] { typeof(int) },
                GetSlotPathDetour, ref _gspOrig, urgent: true);
            if (!_rspDone) _rspDone = NativeHooks.Install(typeof(SaveSystem), "ResolveSavePath", new[] { typeof(int) },
                ResolveSavePathDetour, ref _rspOrig, urgent: true);
            if (!_sipDone) _sipDone = NativeHooks.InstallGetter(typeof(SaveSystem), "saveIndexPath", SaveIndexPathDetour, ref _sipOrig, urgent: true);
            if (!_sdDone) _sdDone = NativeHooks.InstallGetter(typeof(SaveSystem), "saveDirectory", SaveDirectoryDetour, ref _sdOrig, urgent: true);
            if (!_modDone) _modDone = NativeHooks.InstallGetter(typeof(SaveSystem), "modifiersSavePath", ModifiersSavePathDetour, ref _modOrig, urgent: true);
            if (!_gmDone) _gmDone = NativeHooks.InstallGetter(typeof(SaveSystem), "gameModeSavePath", GameModeSavePathDetour, ref _gmOrig, urgent: true);
            if (!_tutDone) _tutDone = NativeHooks.InstallGetter(typeof(SaveSystem), "tutorialSavePath", TutorialSavePathDetour, ref _tutOrig, urgent: true);
            if (!_fowDone) _fowDone = NativeHooks.InstallGetter(typeof(FogOfWarManager), "DefaultSavePath", FowSavePathDetour, ref _fowOrig, urgent: true);
        }

        /// <summary>Calls the saveDirectory trampoline to obtain the un-redirected vanilla save folder.</summary>
        public static string OriginalSaveDirectory()
        {
            if (_sdOrig == null) return null;
            try
            {
                IntPtr p = _sdOrig(IntPtr.Zero);
                return p == IntPtr.Zero ? null : IL2CPP.Il2CppStringToManaged(p);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[save-sync] OriginalSaveDirectory threw: " + e.Message);
                return null;
            }
        }

        // ---- our own calls (bypass our shims: invoke the trampolines / raw pointers) ----

        /// <summary>SaveSystem.SaveGame(isTriggerSave). viaDetour=true goes through the hooked entry (host mirror runs).</summary>
        public static bool CallSaveGame(bool isTrigger, bool viaDetour = true)
        {
            if (_sgPtr == IntPtr.Zero)
                _sgPtr = NativeHooks.ResolveNative(typeof(SaveSystem), "SaveGame", new[] { typeof(bool) }, "SaveSystem.SaveGame");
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
            if (_ocPtr == IntPtr.Zero)
                _ocPtr = NativeHooks.ResolveNative(typeof(MainMenu), "OnContinue", new[] { typeof(bool) }, "MainMenu.OnContinue");
            var d = (viaDetour || _ocOrig == null) ? (_ocPtr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<OnContinueDel>(_ocPtr) : null) : _ocOrig;
            if (d == null) { MelonLogger.Warning("[save-sync] OnContinue native not resolved"); return false; }
            d(mm.Pointer, (byte)(reset ? 1 : 0), IntPtr.Zero);
            return true;
        }

        /// <summary>MainMenu.OnMainMenu(isSave) without co-op session logic (see MenuDetours).</summary>
        public static bool CallOnMainMenu(bool isSave)
        {
            return MenuDetours.CallOnMainMenu(isSave, asPlayer: false);
        }

        /// <summary>SaveSystem.GetSlotPath(slot), redirected. Through the trampoline: an int argument.</summary>
        public static string SlotPath(int slot)
        {
            if (_gspOrig == null) return null;
            IntPtr p = _gspOrig(slot, IntPtr.Zero);
            return p == IntPtr.Zero ? null : SaveSync.Redirect(IL2CPP.Il2CppStringToManaged(p));
        }

        // ---- shims ----

        // persistentDataPath is not redirected, so the original would delete the real single-player map files.
        private static void DeleteSaveDetour(IntPtr mi)
        {
            bool redirected = false;
            try
            {
                redirected = SaveSync.RedirectActive;
                if (redirected) SaveSync.DeleteGameSaves();
            }
            catch (Exception e) { MelonLogger.Error("[save-sync] DeleteSave shim threw: " + e); }
            if (!redirected && _dsOrig != null) _dsOrig(mi);
        }

        private static void SaveGameDetour(byte isTrigger, IntPtr mi)
        {
            try { if (isTrigger != 0 && SavePointSync.HandToHost()) return; }
            catch (Exception e) { MelonLogger.Error("[savepoint] SaveGame shim threw: " + e); }
            SaveSync.LastSaveAt = UnityEngine.Time.realtimeSinceStartup;
            SaveSync.LastSaveStartUtc = DateTime.UtcNow;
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
        private static IntPtr SaveDirectoryDetour(IntPtr mi) => RedirectResult(_sdOrig(mi));
        private static IntPtr ModifiersSavePathDetour(IntPtr mi) => RedirectResult(_modOrig(mi));
        private static IntPtr GameModeSavePathDetour(IntPtr mi) => RedirectResult(_gmOrig(mi));
        private static IntPtr TutorialSavePathDetour(IntPtr mi) => RedirectResult(_tutOrig(mi));
        private static IntPtr FowSavePathDetour(IntPtr mi) => RedirectResult(_fowOrig(mi));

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
