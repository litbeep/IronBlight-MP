using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // RAW NATIVE DETOURS for the enemy-AI methods whose value-type params crash Il2CppInterop's Harmony
    // trampoline on Iron Blight 1.01 (il2cpp_value_box AV — verified via IBMP_UNPATCH isolation):
    //   * NPC.UpdateHeadlessTarget(float)              — suppress vanilla headless-target reset in co-op
    //   * NPC.ZombieRanged(float,float,float,int,float) — capture ranged-attack args + flag avatar fire
    //   * NPC.CanSeeTarget(Vector3,bool,bool,bool) -> bool  (4th bool bypassHeadlessForAttackCheck added by a late-2026 game update)   — augment line-of-sight for co-op targets
    // Each detour is a thin shim over the plain logic in the corresponding *_Patch class (§6). Install
    // is lazy (methodinfo ptr is 0 until the NPC class initializes); TryInstall retries each frame.
    // Opt-out: IBMP_NO_DAMAGE_DETOUR=1 (shared with the other combat detours).
    internal static unsafe class EnemyAiDetours
    {
        // il2cpp bools are 1 byte → declare as `byte`. A Vector3 (12 bytes) is NOT 1/2/4/8 bytes, so the
        // x64 ABI passes it BY HIDDEN POINTER (in RDX), not by value — hence `IntPtr targetPosition`.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void UpdateHeadlessTargetDel(IntPtr self, float noiseRadius, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void ZombieRangedDel(IntPtr self, float damage, float projectileSpeed, float delay,
            int projectilesPerShot, float timeBetweenProjectiles, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public delegate bool CanSeeTargetDel(IntPtr self, IntPtr targetPosition, byte isInfiniteFOV,
            byte onlyCheckBack, byte bypassHeadlessForAttackCheck, IntPtr methodInfo);

        private static NativeHook<UpdateHeadlessTargetDel> _uhtHook;
        private static UpdateHeadlessTargetDel _uhtDetour, _uhtOrig;
        private static NativeHook<ZombieRangedDel> _zrHook;
        private static ZombieRangedDel _zrDetour, _zrOrig;
        private static NativeHook<CanSeeTargetDel> _csHook;
        private static CanSeeTargetDel _csDetour, _csOrig;

        private static bool _uhtDone, _zrDone, _csDone, _disabled;

        internal static int CsCalls, ZrCalls, UhtCalls;
        internal static bool AllInstalled => _uhtDone && _zrDone && _csDone;

        public static void TryInstall()
        {
            if (_disabled) return;
            if (!_uhtDone || !_zrDone || !_csDone)
            {
                if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }
                if (Player.instance == null) return; // gate on gameplay being live (NPC class not up at menu)
            }

            if (!_uhtDone) _uhtDone = InstallUht();
            if (!_zrDone) _zrDone = InstallZr();
            if (!_csDone) _csDone = InstallCs();
        }

        private static bool InstallUht()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.UpdateHeadlessTarget),
                    new Type[] { typeof(float) }, "NPC.UpdateHeadlessTarget");
                if (ptr == IntPtr.Zero) return false;
                _uhtDetour = UhtDetour;
                _uhtOrig = NativeHooks.Attach(ptr, _uhtDetour, out _uhtHook);
                MelonLogger.Msg($"[native] NPC.UpdateHeadlessTarget native detour ATTACHED (orig={(_uhtOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.UpdateHeadlessTarget install failed: " + e); return true; }
        }

        private static bool InstallZr()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.ZombieRanged),
                    new Type[] { typeof(float), typeof(float), typeof(float), typeof(int), typeof(float) }, "NPC.ZombieRanged");
                if (ptr == IntPtr.Zero) return false;
                _zrDetour = ZrDetour;
                _zrOrig = NativeHooks.Attach(ptr, _zrDetour, out _zrHook);
                MelonLogger.Msg($"[native] NPC.ZombieRanged native detour ATTACHED (orig={(_zrOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.ZombieRanged install failed: " + e); return true; }
        }

        private static bool InstallCs()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.CanSeeTarget),
                    new Type[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(bool) }, "NPC.CanSeeTarget");
                if (ptr == IntPtr.Zero) return false;
                _csDetour = CsDetour;
                _csOrig = NativeHooks.Attach(ptr, _csDetour, out _csHook);
                MelonLogger.Msg($"[native] NPC.CanSeeTarget native detour ATTACHED (orig={(_csOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.CanSeeTarget install failed: " + e); return true; }
        }

        // ---- shims (fail open: on any exception, run the original) ----

        private static void UhtDetour(IntPtr self, float noiseRadius, IntPtr mi)
        {
            UhtCalls++;
            bool runOriginal = true;
            try { runOriginal = NPC_UpdateHeadlessTarget_Patch.HandleUpdateHeadlessTarget(); }
            catch (Exception e) { MelonLogger.Error("[enemy-ai] UpdateHeadlessTarget shim threw: " + e); }
            if (runOriginal && _uhtOrig != null) _uhtOrig(self, noiseRadius, mi);
        }

        private static void ZrDetour(IntPtr self, float damage, float projectileSpeed, float delay,
            int projectilesPerShot, float timeBetweenProjectiles, IntPtr mi)
        {
            ZrCalls++;
            try { NPC_ZombieRanged_Patch.HandleZombieRanged(new NPC(self), damage, projectileSpeed, delay, projectilesPerShot, timeBetweenProjectiles); }
            catch (Exception e) { MelonLogger.Error("[enemy-ai] ZombieRanged shim threw: " + e); }
            if (_zrOrig != null) _zrOrig(self, damage, projectileSpeed, delay, projectilesPerShot, timeBetweenProjectiles, mi); // always run vanilla
        }

        private static bool CsDetour(IntPtr self, IntPtr targetPosition, byte isInfiniteFOV, byte onlyCheckBack, byte bypassHeadless, IntPtr mi)
        {
            CsCalls++;
            try
            {
                Vector3 tp = default;
                if (targetPosition != IntPtr.Zero)
                {
                    float* f = (float*)targetPosition;
                    tp = new Vector3(f[0], f[1], f[2]);
                }
                if (!NPC_CanSeeTarget_Patch.HandleCanSeeTarget(new NPC(self), tp, isInfiniteFOV != 0, out bool result))
                    return result; // suppress vanilla, report our value
            }
            catch (Exception e) { MelonLogger.Error("[enemy-ai] CanSeeTarget shim threw: " + e); }
            return _csOrig != null && _csOrig(self, targetPosition, isInfiniteFOV, onlyCheckBack, bypassHeadless, mi);
        }
    }
}
