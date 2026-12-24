using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;

namespace IronBlightMP.Hooks
{
    // MultipleEndingObjectManager.ActivateObjects picks the ending from the live SaveSystem.totalPlayTimeSeconds.
    // Swap in the time both players agree on for that call only.
    internal static unsafe class EndingDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ActivateDel(IntPtr self, IntPtr methodInfo);

        private static ActivateDel _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done) return;
            if (PlaytimeSync.IsDisabled) { _done = true; return; }
            _done = NativeHooks.Install(typeof(MultipleEndingObjectManager), "ActivateObjects", Type.EmptyTypes, ActivateDetour, ref _orig);
        }

        private static void ActivateDetour(IntPtr self, IntPtr methodInfo)
        {
            float own = 0f;
            bool swapped = false;
            if (CoopNet.IsRunning && !PlaytimeSync.IsDisabled)
            {
                try
                {
                    float? agreed = PlaytimeSync.EndingTime(new MultipleEndingObjectManager(self).gameObject.scene.name);
                    if (agreed.HasValue)
                    {
                        own = SaveSystem.totalPlayTimeSeconds;
                        SaveSystem.totalPlayTimeSeconds = agreed.Value;
                        swapped = true;
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[playtime] ending shim threw: " + e.Message); }
            }

            try { _orig?.Invoke(self, methodInfo); }
            finally
            {
                if (swapped)
                {
                    try { SaveSystem.totalPlayTimeSeconds = own; }
                    catch (Exception e) { MelonLogger.Warning("[playtime] restore threw: " + e.Message); }
                }
            }
        }
    }
}
