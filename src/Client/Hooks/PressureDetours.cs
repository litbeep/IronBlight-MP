using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    // ResetPuzzle takes value params, so it needs a native detour. The solve is inlined in Update: the prefix keeps the client's
    // hold timer just below the goal instead.
    internal static unsafe class PressureDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ResetDel(IntPtr self, byte sfx, byte over, IntPtr methodInfo);

        private static ResetDel _orig;
        private static IntPtr _methodInfo;
        private static bool _done;

        internal static void TryInstall()
        {
            if (_done || PressureSync.IsDisabled) return;
            var args = new[] { typeof(bool), typeof(bool) };
            _done = NativeHooks.Install(typeof(PressurePuzzleLock), "ResetPuzzle", args, ResetDetour, ref _orig);
            if (_orig != null) _methodInfo = NativeHooks.MethodInfo(AccessTools.Method(typeof(PressurePuzzleLock), "ResetPuzzle", args));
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
