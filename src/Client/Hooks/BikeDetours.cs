using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on BicycleMovement.HopOnBike(Transform, BikeColor) (enum arg). Its only caller disables the
    // bike's InteractionObject after it returns. Fails open. Kill switch: IBMP_NO_BIKE_SYNC=1.
    internal static unsafe class BikeDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void HopOnBikeDel(IntPtr self, IntPtr bike, int color, IntPtr methodInfo);
        private static HopOnBikeDel _orig;
        private static IntPtr _methodInfo;
        private static bool _done;

        internal static void TryInstall()
        {
            if (_done || BikeSync.IsDisabled) return;
            _done = NativeHooks.Install(typeof(BicycleMovement), nameof(BicycleMovement.HopOnBike),
                new[] { typeof(Transform), typeof(BicycleMovement.BikeColor) }, Detour, ref _orig);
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
