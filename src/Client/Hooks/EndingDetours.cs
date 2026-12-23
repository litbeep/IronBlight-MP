using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;

namespace IronBlightMP.Hooks
{
    // MultipleEndingObjectManager.ActivateObjects picks the ending from the live SaveSystem.totalPlayTimeSeconds.
    // Swap in the time both players agree on for that call only.
    internal static unsafe class EndingDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ActivateDel(IntPtr self, IntPtr methodInfo);

        private static NativeHook<ActivateDel> _hook;
        private static ActivateDel _detour, _orig;
        private static bool _done;
        private static float _nextTry;

        public static void TryInstall()
        {
            if (_done) return;
            if (PlaytimeSync.IsDisabled) { _done = true; return; }
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextTry) return;
            _nextTry = now + 2f;
            try
            {
                _ = Player.instance;
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MultipleEndingObjectManager).TypeHandle);
            }
            catch { return; }

            const string label = "MultipleEndingObjectManager.ActivateObjects";
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(MultipleEndingObjectManager), "ActivateObjects", Type.EmptyTypes, label);
                if (ptr == IntPtr.Zero) return;
                _detour = ActivateDetour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={_orig != null}).");
                _done = true;
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: {e}"); _done = true; }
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
