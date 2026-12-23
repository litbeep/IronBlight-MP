using System;
using System.Collections.Generic;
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

        private static NativeHook<SaveGameDel> _sgHook;      private static SaveGameDel _sgDetour, _sgOrig;
        private static NativeHook<OnContinueDel> _ocHook;    private static OnContinueDel _ocDetour, _ocOrig;
        private static NativeHook<PathIntDel> _gspHook;      private static PathIntDel _gspDetour, _gspOrig;
        private static NativeHook<PathIntDel> _rspHook;      private static PathIntDel _rspDetour, _rspOrig;
        private static NativeHook<PathGetDel> _sipHook;      private static PathGetDel _sipDetour, _sipOrig;
        private static NativeHook<PathGetDel> _sdHook;       private static PathGetDel _sdDetour, _sdOrig;
        private static NativeHook<PathGetDel> _modHook;      private static PathGetDel _modDetour, _modOrig;
        private static NativeHook<PathGetDel> _gmHook;       private static PathGetDel _gmDetour, _gmOrig;
        private static NativeHook<PathGetDel> _tutHook;      private static PathGetDel _tutDetour, _tutOrig;
        private static NativeHook<PathGetDel> _fowHook;      private static PathGetDel _fowDetour, _fowOrig;   // FogOfWarManager.DefaultSavePath (map fog, 'FOW<scene>')
        private static NativeHook<DeleteSaveDel> _dsHook;    private static DeleteSaveDel _dsDetour, _dsOrig;
        private static IntPtr _sgPtr, _ocPtr;
        private static bool _sgDone, _ocDone, _gspDone, _rspDone, _sipDone, _sdDone, _modDone, _gmDone, _tutDone, _fowDone, _dsDone, _disabled;
        private static readonly HashSet<string> _nullLogged = new HashSet<string>();

        public static bool Ready => _sgDone && _ocDone && _gspDone && _rspDone && _sipDone && _sdDone && _modDone && _gmDone && _tutDone && _fowDone && _dsDone;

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
            if (!_dsDone) _dsDone = Install(typeof(SaveSystem), "DeleteSave", Type.EmptyTypes, ref dummy,
                ref _dsDetour, DeleteSaveDetour, ref _dsOrig, ref _dsHook, "SaveSystem.DeleteSave");
            if (!_gspDone) _gspDone = Install(typeof(SaveSystem), "GetSlotPath", new[] { typeof(int) }, ref dummy,
                ref _gspDetour, GetSlotPathDetour, ref _gspOrig, ref _gspHook, "SaveSystem.GetSlotPath");
            if (!_rspDone) _rspDone = Install(typeof(SaveSystem), "ResolveSavePath", new[] { typeof(int) }, ref dummy,
                ref _rspDetour, ResolveSavePathDetour, ref _rspOrig, ref _rspHook, "SaveSystem.ResolveSavePath");
            if (!_sipDone) _sipDone = InstallPathGetter("saveIndexPath", SaveIndexPathDetour, ref _sipDetour, ref _sipOrig, ref _sipHook);
            if (!_sdDone) _sdDone = InstallPathGetter("saveDirectory", SaveDirectoryDetour, ref _sdDetour, ref _sdOrig, ref _sdHook);
            if (!_modDone) _modDone = InstallPathGetter("modifiersSavePath", ModifiersSavePathDetour, ref _modDetour, ref _modOrig, ref _modHook);
            if (!_gmDone) _gmDone = InstallPathGetter("gameModeSavePath", GameModeSavePathDetour, ref _gmDetour, ref _gmOrig, ref _gmHook);
            if (!_tutDone) _tutDone = InstallPathGetter("tutorialSavePath", TutorialSavePathDetour, ref _tutDetour, ref _tutOrig, ref _tutHook);
            if (!_fowDone) _fowDone = InstallPathGetter("DefaultSavePath", FowSavePathDetour, ref _fowDetour, ref _fowOrig, ref _fowHook, typeof(FogOfWarManager));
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

        private static bool InstallPathGetter(string propName, PathGetDel detour, ref PathGetDel detourField,
            ref PathGetDel origField, ref NativeHook<PathGetDel> hookField, Type owner = null)
        {
            owner ??= typeof(SaveSystem);
            string label = $"{owner.Name}.get_{propName}";
            try
            {
                var getter = owner.GetProperty(propName)?.GetGetMethod(true);
                if (getter == null)
                {
                    if (_nullLogged.Add(label)) MelonLogger.Warning($"[native] {label}: method is null");
                    return false;
                }
                IntPtr ptr = NativeHooks.ResolveNative(getter, label);
                if (ptr == IntPtr.Zero) return false;
                detourField = detour;
                origField = NativeHooks.Attach(ptr, detourField, out hookField);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={(origField != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); return true; }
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
