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
    // RAW NATIVE DETOURS for CutsceneManager.PlayCutscene(bool) / StopCurrentCutscene(bool): both take a
    // bool, so Harmony prefixes and Il2CppInterop calls crash in il2cpp_value_box (0x80131506). The
    // detours broadcast to the peer (see CutsceneSync); CallPlay/CallStop invoke the natives directly
    // with a raw byte arg for applying a received cutscene. Opt-out: IBMP_NO_CUTSCENE_SYNC=1.
    internal static unsafe class CutsceneDetours
    {
        // il2cpp bool = byte; instance/void; trailing methodInfo.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void BoolArgDel(IntPtr self, byte arg, IntPtr methodInfo);

        private static NativeHook<BoolArgDel> _playHook, _stopHook;
        private static BoolArgDel _playDetour, _playOrig, _stopDetour, _stopOrig;
        private static IntPtr _playPtr, _stopPtr;
        private static bool _playDone, _stopDone, _disabled, _moveDone;

        // CutsceneManager._PlayCutsceneRoutine_d__29.MoveNext(): the cutscene timeline coroutine, driven every frame.
        // (PlayCutscene allocates this iterator itself and never calls PlayCutsceneRoutine, so the per-frame MoveNext
        // is the only place that sees the live iterator.) No value-type params -> plain native detour, fails open.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate byte MoveNextDel(IntPtr self, IntPtr methodInfo);
        private static NativeHook<MoveNextDel> _moveHook;
        private static MoveNextDel _moveDetour, _moveOrig;

        private static bool InstallMoveNext()
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(CutsceneManager._PlayCutsceneRoutine_d__29), "MoveNext", Type.EmptyTypes, "CutsceneRoutine.MoveNext");
                if (ptr == IntPtr.Zero) return false;
                _moveDetour = MoveNextDetour;
                _moveOrig = NativeHooks.Attach(ptr, _moveDetour, out _moveHook);
                MelonLogger.Msg($"[native] CutsceneRoutine.MoveNext native detour ATTACHED (orig={(_moveOrig != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error("[native] CutsceneRoutine.MoveNext install failed: " + e); return true; }
        }

        private static byte MoveNextDetour(IntPtr self, IntPtr mi)
        {
            try { if (CutsceneSync.OnMoveNext(self)) return 0; }   // true = we ended this cutscene (host already past it)
            catch (Exception e) { MelonLogger.Error("[cut] MoveNext shim threw: " + e); }
            return _moveOrig != null ? _moveOrig(self, mi) : (byte)0;
        }

        public static bool Disabled => _disabled || Environment.GetEnvironmentVariable("IBMP_NO_CUTSCENE_SYNC") == "1";

        public static void TryInstall()
        {
            if (_disabled) return;
            if (!_playDone || !_stopDone)
            {
                if (Environment.GetEnvironmentVariable("IBMP_NO_CUTSCENE_SYNC") == "1") { _disabled = true; return; }
                if (Player.instance == null) return;
            }
            if (!_playDone) _playDone = Install(nameof(CutsceneManager.PlayCutscene), "PlayCutscene",
                ref _playPtr, ref _playDetour, ref _playOrig, ref _playHook, PlayDetour);
            if (!_moveDone && !CutsceneSync.CatchupDisabled) _moveDone = InstallMoveNext();
            if (!_stopDone) _stopDone = Install("StopCurrentCutscene", "StopCurrentCutscene",
                ref _stopPtr, ref _stopDetour, ref _stopOrig, ref _stopHook, StopDetour);
        }

        private static bool Install(string name, string label, ref IntPtr ptrField, ref BoolArgDel detourField,
            ref BoolArgDel origField, ref NativeHook<BoolArgDel> hookField, BoolArgDel detour)
        {
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(CutsceneManager), name, new Type[] { typeof(bool) }, "CutsceneManager." + label);
                if (ptr == IntPtr.Zero) return false;
                ptrField = ptr;
                detourField = detour;
                origField = NativeHooks.Attach(ptr, detourField, out hookField);
                MelonLogger.Msg($"[native] CutsceneManager.{label} native detour ATTACHED (orig={(origField != null)}).");
                return true;
            }
            catch (Exception e) { MelonLogger.Error($"[native] CutsceneManager.{label} install failed: " + e); return true; }
        }

        // broadcast=false: invoke the ORIGINAL (bypasses our detour → no echo; used to apply a received
        // cutscene). broadcast=true: call the hooked entry point, so our detour runs and sends it to the
        // peer exactly as a game-triggered call would (debug menu). Either way no il2cpp_value_box.
        public static bool CallPlay(IntPtr mgr, bool arg, bool broadcast = false) =>
            Call(broadcast ? null : _playOrig, _playPtr, mgr, arg);
        public static bool CallStop(IntPtr mgr, bool arg, bool broadcast = false) =>
            Call(broadcast ? null : _stopOrig, _stopPtr, mgr, arg);

        private static bool Call(BoolArgDel orig, IntPtr nativePtr, IntPtr mgr, bool arg)
        {
            if (mgr == IntPtr.Zero) return false;
            var d = orig ?? (nativePtr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<BoolArgDel>(nativePtr) : null);
            if (d == null) { MelonLogger.Warning("[cut] native cutscene method not resolved yet"); return false; }
            d(mgr, (byte)(arg ? 1 : 0), IntPtr.Zero);
            return true;
        }

        private static void PlayDetour(IntPtr self, byte arg, IntPtr mi)
        {
            try
            {
                if (!CutsceneSync.Suppress && !CutsceneSync.IsReplayEcho(self))
                {
                    if (CutsceneSync.TryHold(self, arg)) return;   // coordinated load in flight: started together at release
                    var m = new CutsceneManager(self);
                    int idx = m.cutsceneIDX; // which cutscene in THIS manager's list
                    string name = m.gameObject.name; // which manager (a scene has several)
                    CoopNet.SendCutscene(0, idx, name);
                    MelonLogger.Msg($"[cut] local cutscene PLAY '{name}' idx={idx} → broadcast");
                }
            }
            catch (Exception e) { MelonLogger.Error("[cut] PlayCutscene shim threw: " + e); }
            if (_playOrig != null) _playOrig(self, arg, mi);
        }

        // StopCurrentCutscene is the canonical terminate — a real skip AND a natural end both route
        // through it. We broadcast the stop from HERE only. We deliberately do NOT hook StopCutscene():
        // that fires when a player opens the pause menu (Escape), which merely pauses the cutscene
        // locally — treating it as a stop would hard-skip the other player while the pauser is only
        // sitting in their menu.
        private static void StopDetour(IntPtr self, byte arg, IntPtr mi)
        {
            try
            {
                if (!CutsceneSync.Suppress)
                {
                    string name = new CutsceneManager(self).gameObject.name;
                    CoopNet.SendCutscene(1, 0, name);
                    MelonLogger.Msg($"[cut] local cutscene StopCurrentCutscene '{name}' → broadcast");
                }
            }
            catch (Exception e) { MelonLogger.Error("[cut] StopCurrentCutscene shim threw: " + e); }
            if (_stopOrig != null) _stopOrig(self, arg, mi);
        }
    }
}
