using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on NPCManager._KillAllZombiesRoutine_d__15.MoveNext(). A soldier spawn allocates and starts this
    // iterator itself (it never calls KillAllZombies), so its first step is the only place that sees both sources.
    // Fails open: vanilla behaviour. Kill switch: IBMP_NO_KILLZONE_SYNC=1.
    internal static unsafe class KillZoneDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte MoveNextDel(IntPtr self, IntPtr methodInfo);
        private static NativeHook<MoveNextDel> _hook;
        private static MoveNextDel _detour, _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done || KillZoneSync.Disabled || Player.instance == null) return;
            const string label = "KillAllZombiesRoutine.MoveNext";
            try
            {
                var method = AccessTools.Method(typeof(NPCManager._KillAllZombiesRoutine_d__15), "MoveNext", Type.EmptyTypes);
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

        private static byte Detour(IntPtr self, IntPtr mi)
        {
            try { if (KillZoneSync.TakeOver(self)) return 0; }   // 0 = routine over
            catch (Exception e) { MelonLogger.Error("[killzone] MoveNext shim threw: " + e); }
            return _orig != null ? _orig(self, mi) : (byte)0;
        }
    }
}
