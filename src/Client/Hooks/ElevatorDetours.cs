using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // Native detour on the private InteractionObject.StartElevator() (void, no value params, but it is the
    // point where the game starts the car's LeanTween and the shake, and the Harmony postfix path is unsafe on
    // this build). The shim tells ElevatorSync about a vanilla departure and skips the original while a
    // synced move already drives that car. Fails open; lazy install; kill-switch IBMP_NO_ELEVATOR_SYNC=1.
    internal static class ElevatorDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void StartElevatorDel(IntPtr self, IntPtr methodInfo);

        private static NativeHook<StartElevatorDel> _hook;
        private static StartElevatorDel _detour, _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done) return;
            if (ElevatorSync.Disabled) { _done = true; return; }
            if (Player.instance == null) return;
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.StartElevator),
                    new Type[0], "InteractionObject.StartElevator");
                if (ptr == IntPtr.Zero) return;
                _detour = StartDetour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                _done = true;
                MelonLogger.Msg($"[native] InteractionObject.StartElevator native detour ATTACHED (orig={(_orig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error("[native] InteractionObject.StartElevator install failed: " + e); _done = true; }
        }

        private static void StartDetour(IntPtr self, IntPtr mi)
        {
            var ctx = default(ElevatorSync.StartCtx);
            InteractionObject io = null;
            try { io = new InteractionObject(self); ctx = ElevatorSync.StartPre(io); }
            catch (Exception e) { MelonLogger.Error("[elevator] StartElevator shim (pre) threw: " + e); }
            if (ctx.Skip) return;
            if (_orig != null) _orig(self, mi);
            if (!ctx.Valid) return;
            try { ElevatorSync.StartPost(ctx, io); }
            catch (Exception e) { MelonLogger.Error("[elevator] StartElevator shim (post) threw: " + e); }
        }
    }
}
