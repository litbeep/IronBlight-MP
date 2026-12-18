using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;

namespace IronBlightMP.Hooks
{
    // SPIKE (IBMP_NATIVE_TEST=1): intercept Player.TakeDamage(float) with a RAW NATIVE DETOUR instead
    // of a Harmony patch. Harmony's il2cpp support generates a managed (il2cpp->managed) trampoline
    // that BOXES every value-type arg via il2cpp_value_box — which access-violates on Unity 6000.3
    // (bad class pointer), making this method unpatchable via Harmony. A native detour receives the
    // float through ordinary P/Invoke marshaling (XMM register), never touching il2cpp_value_box.
    //
    // Success = attaches, the game reaches gameplay and does NOT crash when the player takes damage,
    // and the detour logs the correct amount. That would prove native detours can restore the
    // methods Harmony can't patch on 1.01.
    internal static unsafe class NativeDetourTest
    {
        // il2cpp instance-method ABI on x64: (Il2CppObject* this, <args...>, MethodInfo* method).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void TakeDamageDel(IntPtr self, float amount, IntPtr methodInfo);

        private static NativeHook<TakeDamageDel> _hook;
        private static TakeDamageDel _detourDel;   // keep a managed ref alive (GC)
        private static TakeDamageDel _orig;
        private static bool _installed;

        // Self-trigger: a few seconds after attach, call the (now-detoured) native TakeDamage directly
        // with a real amount, so we can confirm the detour fires + the original runs + health changes,
        // without needing an enemy to attack. Also contrasts with the boxing interop-wrapper call
        // (Player.instance.TakeDamage(x)) which AVs on 1.01.
        private static IntPtr _nativePtr, _methodInfoPtr;
        private static int _framesToSelfTest = -1;

        public static void TryInstall()
        {
            if (_installed) return;
            if (Player.instance == null) return; // wait until Player's class is live (methodinfo ptr populated)
            _installed = true;

            try
            {
                var mi = AccessTools.Method(typeof(Player), nameof(Player.TakeDamage), new Type[] { typeof(float) });
                if (mi == null) { MelonLogger.Error("[native] TakeDamage(float) not found"); return; }

                var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(mi);
                if (field == null) { MelonLogger.Error("[native] no generated methodinfo field"); return; }

                var methodInfoPtr = (IntPtr)field.GetValue(null);
                if (methodInfoPtr == IntPtr.Zero) { MelonLogger.Error("[native] methodinfo ptr is 0 (class not initialized?)"); return; }

                IntPtr nativePtr = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPtr).MethodPointer;
                MelonLogger.Msg($"[native] TakeDamage methodInfo=0x{methodInfoPtr.ToInt64():X} native=0x{nativePtr.ToInt64():X}");
                if (nativePtr == IntPtr.Zero) { MelonLogger.Error("[native] native method ptr is 0"); return; }

                _detourDel = Detour;
                IntPtr detourPtr = Marshal.GetFunctionPointerForDelegate(_detourDel);
                _hook = new NativeHook<TakeDamageDel>(nativePtr, detourPtr);
                _hook.Attach();
                _orig = _hook.Trampoline;
                _nativePtr = nativePtr;
                _methodInfoPtr = methodInfoPtr;
                _framesToSelfTest = 180; // ~3s later, self-trigger a damage call through the detour
                MelonLogger.Msg($"[native] Player.TakeDamage native detour ATTACHED (orig={(_orig != null)}). Self-test in ~3s…");
            }
            catch (Exception e) { MelonLogger.Error("[native] install failed: " + e); }
        }

        public static void Tick()
        {
            if (_framesToSelfTest < 0) return;
            if (--_framesToSelfTest != 0) return;

            var p = Player.instance;
            if (p == null) { MelonLogger.Warning("[native] self-test skipped — no Player.instance"); return; }
            try
            {
                float before = p.health;
                MelonLogger.Msg($"[native] self-test: calling native TakeDamage(3) directly (health before={before})");
                // Call the detoured native fn directly (executes our detour → orig). No il2cpp boxing.
                var call = Marshal.GetDelegateForFunctionPointer<TakeDamageDel>(_nativePtr);
                call(p.Pointer, 3f, _methodInfoPtr);
                MelonLogger.Msg($"[native] self-test done: health after={p.health} (was {before})");
            }
            catch (Exception e) { MelonLogger.Error("[native] self-test failed: " + e); }
        }

        private static void Detour(IntPtr self, float amount, IntPtr methodInfo)
        {
            MelonLogger.Msg($"[native] *** TakeDamage intercepted via native detour — amount={amount} (no il2cpp_value_box, no crash) ***");
            if (_orig != null) _orig(self, amount, methodInfo);
        }
    }
}
