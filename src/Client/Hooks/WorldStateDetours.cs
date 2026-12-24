using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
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

        private static ToggleDoorDel _tdOrig;
        private static UnlockDoorDel _udOrig;
        private static SetStateDel _ssOrig;
        private static PressButtonDel _pbOrig;

        private static bool _tdDone, _udDone, _ssDone, _pbDone, _disabled;

        public static void TryInstall()
        {
            if (_disabled || (_tdDone && _udDone && _ssDone && _pbDone)) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }

            if (!_tdDone) _tdDone = NativeHooks.Install(typeof(InteractionObject), nameof(InteractionObject.ToggleDoor),
                new[] { typeof(bool), typeof(bool), typeof(float), typeof(bool), typeof(bool) }, TdDetour, ref _tdOrig);
            if (!_udDone) _udDone = NativeHooks.Install(typeof(InteractionObject), nameof(InteractionObject.UnlockDoor),
                new[] { typeof(bool) }, UdDetour, ref _udOrig);
            if (!_ssDone) _ssDone = NativeHooks.Install(typeof(InteractionObject), nameof(InteractionObject.SetState),
                new[] { typeof(int) }, SsDetour, ref _ssOrig);
            if (!_pbDone) _pbDone = NativeHooks.Install(typeof(InteractionObject), nameof(InteractionObject.PressButton),
                new[] { typeof(bool) }, PbDetour, ref _pbOrig);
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
