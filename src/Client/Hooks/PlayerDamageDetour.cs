using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

namespace IronBlightMP.Hooks
{
    // Player.TakeDamage(float) via a RAW NATIVE DETOUR (see docs/handoff-native-detours.md §5 #1).
    //
    // This method CANNOT be Harmony-patched on Iron Blight 1.01: the Il2CppInterop detour boxes its
    // by-value float arg via il2cpp_value_box, which access-violates on Unity 6000.3 (bad class
    // pointer). A native detour receives the float in an XMM register through plain P/Invoke marshaling
    // and never touches il2cpp_value_box (validated by NativeDetourTest / IBMP_NATIVE_TEST=1).
    //
    // Per §6, the detour body is a thin shim; the co-op LOGIC lives in
    // Player_DamageHelpers.HandleIncomingDamage so it can be reverted to a Harmony patch (or left as a
    // detour) by touching only the shim if an upstream toolchain fix ever lands.
    internal static unsafe class PlayerDamageDetour
    {
        // il2cpp instance-method ABI on x64: (Il2CppObject* this, float amount, MethodInfo* method).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void TakeDamageDel(IntPtr self, float amount, IntPtr methodInfo);

        private static TakeDamageDel _orig;
        private static bool _done;
        private static bool _disabled;

        public static void TryInstall()
        {
            if (_done || _disabled) return;

            // Opt-out (isolation / bisection): IBMP_NO_DAMAGE_DETOUR=1 leaves the method un-hooked.
            if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }

            _done = NativeHooks.Install(typeof(Player), nameof(Player.TakeDamage), new[] { typeof(float) }, Detour, ref _orig);
        }

        // Thin shim: delegate the decision to the plain logic method, then run the original unless
        // suppressed. Any exception must NOT propagate into native code, so guard it and fail open
        // (run the original) — a crash-free vanilla hit beats an AV.
        private static void Detour(IntPtr self, float amount, IntPtr methodInfo)
        {
            bool runOriginal = true;
            try { runOriginal = Player_DamageHelpers.HandleIncomingDamage(amount); }
            catch (Exception e) { MelonLogger.Error("[combat] HandleIncomingDamage threw: " + e); }
            if (runOriginal && _orig != null) _orig(self, amount, methodInfo);
        }
    }
}
