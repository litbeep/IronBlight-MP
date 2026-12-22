using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;

namespace IronBlightMP.Hooks
{
    internal static unsafe class DropDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SpawnDropDel(IntPtr self, IntPtr methodInfo);
        private static NativeHook<SpawnDropDel> _hook;
        private static SpawnDropDel _detour, _orig;
        private static bool _done;

        internal static void TryInstall()
        {
            if (_done || DropSync.IsDisabled || Player.instance == null) return;
            const string label = "ItemSpawnManager.SpawnItemInventoryDrop callback";
            try
            {
                var method = AccessTools.Method(typeof(ItemSpawnManager.__c__DisplayClass24_0),
                    nameof(ItemSpawnManager.__c__DisplayClass24_0._SpawnItemInventoryDrop_b__0), Type.EmptyTypes);
                if (method == null)
                {
                    MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)");
                    _done = true; return;
                }
                IntPtr ptr = NativeHooks.ResolveNative(method, label);
                if (ptr == IntPtr.Zero) return;
                _detour = Detour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                _done = true;
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={(_orig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); _done = true; }
        }

        private static void Detour(IntPtr self, IntPtr mi)
        {
            DropSync.Snapshot before = null;
            try { before = DropSync.Before(self); }
            catch (Exception e) { MelonLogger.Warning("[drop] before callback threw: " + e.Message); }
            _orig(self, mi);
            try { DropSync.After(before); }
            catch (Exception e) { MelonLogger.Warning("[drop] after callback threw: " + e.Message); }
        }
    }
}
