using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using MelonLoader;
using MelonLoader.NativeUtils;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;

namespace IronBlightMP.Net
{
    // Shared plumbing for RAW NATIVE DETOURS (MelonLoader NativeHook = MinHook/Dobby), used to hook
    // il2cpp methods that Il2CppInterop's managed Harmony trampoline can't handle on Iron Blight 1.01
    // (value-type args boxed via il2cpp_value_box → access violation). A native detour receives args
    // through ordinary P/Invoke marshaling and never touches il2cpp_value_box.
    //
    // See docs/handoff-native-detours.md §4 (recipe) & §6 (keep the co-op LOGIC in a plain method and
    // let the detour body be a thin shim). Each concrete hook declares its own
    // [UnmanagedFunctionPointer] delegate (generics over those are awkward) and uses ResolveNative()
    // to get the native entry point.
    internal static unsafe class NativeHooks
    {
        // Resolve the native code pointer for an il2cpp method (an interop-generated managed MethodBase).
        // Returns IntPtr.Zero (with a logged reason) if the class isn't initialized yet — the caller
        // should retry later (e.g. once Player.instance != null). The methodinfo pointer field the
        // interop assembly generates stays 0 until the declaring class is live.
        public static IntPtr ResolveNative(MethodBase method, string label)
        {
            if (method == null) { MelonLogger.Error($"[native] {label}: method is null"); return IntPtr.Zero; }
            var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
            if (field == null) { MelonLogger.Error($"[native] {label}: no generated methodinfo field"); return IntPtr.Zero; }

            var methodInfoPtr = (IntPtr)field.GetValue(null);
            if (methodInfoPtr == IntPtr.Zero) return IntPtr.Zero; // class not initialized yet — retry later

            IntPtr nativePtr = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPtr).MethodPointer;
            if (nativePtr == IntPtr.Zero) { MelonLogger.Error($"[native] {label}: native method ptr is 0"); return IntPtr.Zero; }
            return nativePtr;
        }

        // Convenience overload: resolve by type + name + parameter types.
        public static IntPtr ResolveNative(Type type, string name, Type[] paramTypes, string label)
            => ResolveNative(AccessTools.Method(type, name, paramTypes), label);

        // Attach a native detour. Returns the trampoline (call it to run the original) or null on failure.
        // NOTE: the caller MUST keep a managed reference to `detour` alive for the process lifetime, or
        // the GC frees it and the native call jumps into freed memory. Storing the NativeHook<T> and the
        // delegate in static fields (as the concrete hook classes do) satisfies that.
        public static T Attach<T>(IntPtr nativePtr, T detour, out NativeHook<T> hook) where T : Delegate
        {
            hook = new NativeHook<T>(nativePtr, Marshal.GetFunctionPointerForDelegate(detour));
            hook.Attach();
            return hook.Trampoline;
        }
    }
}
