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
    // RAW NATIVE DETOURS for the InteractionObject state methods whose value-type params crash
    // Il2CppInterop's Harmony trampoline on Iron Blight 1.01 (il2cpp_value_box AV). The game re-calls
    // these during save-restore at scene load, so this is a DETERMINISTIC crash a few seconds in
    // (confirmed via IBMP_UNPATCH). The no-arg InteractionObject methods (ActivateGenerator, etc.) stay
    // on Harmony — they don't box. Thin shims over WorldSync's plain handlers (§6). Opt-out shared:
    // IBMP_NO_DAMAGE_DETOUR=1.
    internal static unsafe class WorldStateDetours
    {
        // il2cpp bools are 1 byte → `byte`. ToggleDoor(bool,bool,float,bool,bool); UnlockDoor(bool);
        // SetState(int) — all instance/void.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void ToggleDoorDel(IntPtr self, byte isNPC, byte forceClose, float doorOpenSpeed,
            byte isPlaySFX, byte enableObstacle, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void UnlockDoorDel(IntPtr self, byte isSFX, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SetStateDel(IntPtr self, int state, IntPtr methodInfo);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void PressButtonDel(IntPtr self, byte playSfx, IntPtr methodInfo);

        private static NativeHook<ToggleDoorDel> _tdHook;
        private static ToggleDoorDel _tdDetour, _tdOrig;
        private static NativeHook<UnlockDoorDel> _udHook;
        private static UnlockDoorDel _udDetour, _udOrig;
        private static NativeHook<SetStateDel> _ssHook;
        private static SetStateDel _ssDetour, _ssOrig;
        private static NativeHook<PressButtonDel> _pbHook;
        private static PressButtonDel _pbDetour, _pbOrig;

        private static bool _tdDone, _udDone, _ssDone, _pbDone, _disabled;

        public static void TryInstall()
        {
            if (_disabled) return;
            if (!_tdDone || !_udDone || !_ssDone || !_pbDone)
            {
                if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }
                if (Player.instance == null) return;
            }

            if (!_tdDone) _tdDone = InstallTd();
            if (!_udDone) _udDone = InstallUd();
            if (!_ssDone) _ssDone = InstallSs();
            if (!_pbDone) _pbDone = InstallPb();
        }

        private static bool InstallTd()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.ToggleDoor),
                    new Type[] { typeof(bool), typeof(bool), typeof(float), typeof(bool), typeof(bool) }, "InteractionObject.ToggleDoor");
                if (ptr == IntPtr.Zero) return false;
                _tdDetour = TdDetour;
                _tdOrig = NativeHooks.Attach(ptr, _tdDetour, out _tdHook);
                MelonLogger.Msg($"[native] InteractionObject.ToggleDoor native detour ATTACHED (orig={(_tdOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] InteractionObject.ToggleDoor install failed: " + e); return true; }
        }

        private static bool InstallUd()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.UnlockDoor),
                    new Type[] { typeof(bool) }, "InteractionObject.UnlockDoor");
                if (ptr == IntPtr.Zero) return false;
                _udDetour = UdDetour;
                _udOrig = NativeHooks.Attach(ptr, _udDetour, out _udHook);
                MelonLogger.Msg($"[native] InteractionObject.UnlockDoor native detour ATTACHED (orig={(_udOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] InteractionObject.UnlockDoor install failed: " + e); return true; }
        }

        private static bool InstallSs()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.SetState),
                    new Type[] { typeof(int) }, "InteractionObject.SetState");
                if (ptr == IntPtr.Zero) return false;
                _ssDetour = SsDetour;
                _ssOrig = NativeHooks.Attach(ptr, _ssDetour, out _ssHook);
                MelonLogger.Msg($"[native] InteractionObject.SetState native detour ATTACHED (orig={(_ssOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] InteractionObject.SetState install failed: " + e); return true; }
        }

        private static bool InstallPb()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(InteractionObject), nameof(InteractionObject.PressButton),
                    new Type[] { typeof(bool) }, "InteractionObject.PressButton");
                if (ptr == IntPtr.Zero) return false;
                _pbDetour = PbDetour;
                _pbOrig = NativeHooks.Attach(ptr, _pbDetour, out _pbHook);
                MelonLogger.Msg($"[native] InteractionObject.PressButton native detour ATTACHED (orig={(_pbOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] InteractionObject.PressButton install failed: " + e); return true; }
        }

        // ---- shims (broadcast BEFORE the original, matching the former prefixes; then run vanilla) ----

        // ToggleDoor on a locked/sealed door only unlocks or rattles, so the broadcast happens AFTER the
        // original and only if the door really started animating; the pre-call state is read first
        // (isDoorOpen flips at the end of the tween).
        private static void TdDetour(IntPtr self, byte isNPC, byte forceClose, float doorOpenSpeed, byte isPlaySFX, byte enableObstacle, IntPtr mi)
        {
            InteractionObject io = null;
            bool locked = false, sealedB = false, onlyOpen = false, open = false, pre = false;
            try
            {
                io = new InteractionObject(self);
                if (ElevatorSync.InterceptLandingDoor(io, isNPC != 0, forceClose != 0)) return;
                locked = io.isLocked; sealedB = io.isSealed; onlyOpen = io.isOnlyOpen; open = io.isDoorOpen;
                pre = true;
            }
            catch (Exception e) { MelonLogger.Error("[world] ToggleDoor shim (pre) threw: " + e); }
            if (_tdOrig != null) _tdOrig(self, isNPC, forceClose, doorOpenSpeed, isPlaySFX, enableObstacle, mi);
            if (!pre) return;
            try { WorldSync.HandleToggleDoor(io, forceClose != 0, locked, sealedB, onlyOpen, open); }
            catch (Exception e) { MelonLogger.Error("[world] ToggleDoor shim threw: " + e); }
        }

        private static void UdDetour(IntPtr self, byte isSFX, IntPtr mi)
        {
            try { WorldSync.HandleUnlockDoor(new InteractionObject(self)); }
            catch (Exception e) { MelonLogger.Error("[world] UnlockDoor shim threw: " + e); }
            if (_udOrig != null) _udOrig(self, isSFX, mi);
        }

        private static void SsDetour(IntPtr self, int state, IntPtr mi)
        {
            try { WorldSync.HandleSetState(new InteractionObject(self), state); }
            catch (Exception e) { MelonLogger.Error("[world] SetState shim threw: " + e); }
            if (_ssOrig != null) _ssOrig(self, state, mi);
        }

        private static void PbDetour(IntPtr self, byte playSfx, IntPtr mi)
        {
            try { WorldSync.HandlePressButton(new InteractionObject(self)); }
            catch (Exception e) { MelonLogger.Error("[world] PressButton shim threw: " + e); }
            if (_pbOrig != null) _pbOrig(self, playSfx, mi);
        }
    }
}
