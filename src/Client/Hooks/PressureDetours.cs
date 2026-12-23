using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Common;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    // ResetPuzzle takes value params, so it needs a native detour. The solve is inlined in Update: the prefix keeps the client's
    // hold timer just below the goal instead.
    internal static unsafe class PressureDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ResetDel(IntPtr self, byte sfx, byte over, IntPtr methodInfo);

        private static NativeHook<ResetDel> _hook;
        private static ResetDel _detour, _orig;
        private static IntPtr _methodInfo;
        private static bool _done;
        private static float _nextTry;

        internal static void TryInstall()
        {
            if (_done || PressureSync.IsDisabled) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextTry) return;
            _nextTry = now + 2f;
            try
            {
                if (Player.instance == null) return;
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(PressurePuzzleLock).TypeHandle);
            }
            catch { return; }

            const string label = "PressurePuzzleLock.ResetPuzzle";
            try
            {
                var method = AccessTools.Method(typeof(PressurePuzzleLock), "ResetPuzzle", new[] { typeof(bool), typeof(bool) });
                if (method == null) throw new MissingMethodException(label);
                IntPtr ptr = NativeHooks.ResolveNative(method, label);
                if (ptr == IntPtr.Zero) return;
                var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
                _methodInfo = (IntPtr)field.GetValue(null);
                _detour = ResetDetour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                _done = true;
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={_orig != null}).");
            }
            catch (Exception e) { PressureSync.LogErrorOnce(label, e); _done = true; }
        }

        private static void ResetDetour(IntPtr self, byte sfx, byte over, IntPtr methodInfo)
        {
            PressurePuzzleLock puzzle = null;
            try
            {
                puzzle = new PressurePuzzleLock(self);
                if (PressureSync.BlockReset(puzzle)) return;
            }
            catch (Exception e) { PressureSync.LogErrorOnce("Reset guard", e); }

            _orig?.Invoke(self, sfx, over, methodInfo);

            try { PressureSync.OnReset(puzzle, over != 0); }
            catch (Exception e) { PressureSync.LogErrorOnce("Reset notification", e); }
        }

        internal static bool Ready => _orig != null;

        internal static bool CallReset(PressurePuzzleLock puzzle, bool sfx, bool over)
        {
            if (_orig == null) return false;
            _orig(puzzle.Pointer, sfx ? (byte)1 : (byte)0, over ? (byte)1 : (byte)0, _methodInfo);
            return true;
        }

        [HarmonyPatch(typeof(PressurePuzzleLock), "Update", new Type[] { })]
        private static class UpdatePatch
        {
            private static bool Prepare() => !PressureSync.IsDisabled;

            private static void Prefix(PressurePuzzleLock __instance)
            {
                try
                {
                    if (!PressureSync.Guarded(__instance) || __instance.hasSolved) return;
                    float limit = __instance.requiredHoldTime - Time.deltaTime - 0.01f;
                    if (__instance.holdTimer > limit) __instance.holdTimer = limit;
                }
                catch (Exception e) { PressureSync.LogErrorOnce("Update guard", e); }
            }
        }
    }
}
