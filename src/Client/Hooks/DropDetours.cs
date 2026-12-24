using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    internal static unsafe class DropDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SpawnDropDel(IntPtr self, IntPtr methodInfo);
        private static SpawnDropDel _orig;
        private static bool _done;

        internal static void TryInstall()
        {
            if (_done || DropSync.IsDisabled) return;
            _done = NativeHooks.Install(typeof(ItemSpawnManager.__c__DisplayClass24_0),
                nameof(ItemSpawnManager.__c__DisplayClass24_0._SpawnItemInventoryDrop_b__0), Type.EmptyTypes, Detour, ref _orig,
                label: "ItemSpawnManager.SpawnItemInventoryDrop callback");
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
