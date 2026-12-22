using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on BicycleMovement.HopOnBike(Transform, BikeColor) (enum arg). Its only caller disables the
    // bike's InteractionObject after it returns. Fails open. Kill switch: IBMP_NO_BIKE_SYNC=1.
    internal static unsafe class BikeDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void HopOnBikeDel(IntPtr self, IntPtr bike, int color, IntPtr methodInfo);
        private static NativeHook<HopOnBikeDel> _hook;
        private static HopOnBikeDel _detour, _orig;
        private static IntPtr _methodInfo;
        private static bool _done;

        internal static void TryInstall()
        {
            if (_done || BikeSync.IsDisabled || Player.instance == null) return;
            const string label = "BicycleMovement.HopOnBike";
            try
            {
                var method = AccessTools.Method(typeof(BicycleMovement), nameof(BicycleMovement.HopOnBike),
                    new[] { typeof(Transform), typeof(BicycleMovement.BikeColor) });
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

        private static void Detour(IntPtr self, IntPtr bike, int color, IntPtr mi)
        {
            _methodInfo = mi;
            try { if (BikeSync.OnHopOn(self, bike, color)) return; }
            catch (Exception e) { MelonLogger.Error("[bike] HopOnBike shim threw: " + e); }
            _orig?.Invoke(self, bike, color, mi);
        }

        internal static void CallOriginal(IntPtr self, IntPtr bike, int color) => _orig?.Invoke(self, bike, color, _methodInfo);
    }
}
