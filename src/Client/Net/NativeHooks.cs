using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.NativeUtils;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;

namespace IronBlightMP.Net
{
    // Shared plumbing for RAW NATIVE DETOURS (MelonLoader NativeHook = MinHook/Dobby), used to hook
    // il2cpp methods that Il2CppInterop's managed Harmony trampoline can't handle on Iron Blight 1.01
    // (value-type args boxed via il2cpp_value_box → access violation). A native detour receives args
    // through ordinary P/Invoke marshaling and never touches il2cpp_value_box.
    //
    // See docs/handoff-native-detours.md §4 (recipe, installing) & §6 (keep the co-op LOGIC in a plain method and
    // let the detour body be a thin shim). Each concrete hook declares its own [UnmanagedFunctionPointer] delegate.
    //
    // The hooks go in while the player is in the main menu, one per frame; what is left when a level comes up is
    // installed at once.
    internal static unsafe class NativeHooks
    {
        private const int MaxTries = 10;
        private const float RetryPause = 2f;

        private sealed class Retry { public int Tries; public float At; }

        private static readonly Dictionary<string, Retry> _retries = new Dictionary<string, Retry>();   // by label
        private static readonly List<object> _keep = new List<object>();   // hooks and delegates: the GC must not free them
        private static bool _live, _free, _asked, _settled;

        // MelonLoader's attach without its check of the detour. The check takes a snapshot of the whole process for every hook:
        // 0.15-0.7 s, and sometimes Windows refuses (Error 1450). One of ten starts with such snapshots between the frames of the
        // menu crashed in the renderer. The check looks for detours that are a bare managed method; Attach only passes native
        // pointers made from delegates.
        // Null = this loader does not have it: NativeHook with the check, and nothing is installed in the menu.
        private static readonly Action<nint, nint> _attachDirect = FindAttachDirect();

        private static float _spent;
        private static int _attached, _off;

        /// <summary>Once per frame, before the TryInstall calls: may this frame install a hook?</summary>
        public static void Tick()
        {
            if (_settled) return;
            if (_free && !_asked)   // the last frame was free and nobody wanted it
            {
                _settled = true;
                MelonLogger.Msg($"[native] {_attached} hooks attached, {_off} off; {_spent:0.00} s of installing, done {(_live ? "with a level loaded" : "without a level")}.");
                return;
            }
            _asked = false;
            _live = Player.instance != null;
            _free = _live || _attachDirect != null;
        }

        private static Action<nint, nint> FindAttachDirect()
        {
            if (Environment.GetEnvironmentVariable("IBMP_HOOK_CHECK") == "1") return null;   // test switch: as with an unknown loader
            try
            {
                var method = typeof(MelonBase).Assembly.GetType("MelonLoader.InternalUtils.BootstrapInterop")?.GetMethod("NativeHookAttachDirect",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(nint), typeof(nint) }, null);
                if (method != null) return (Action<nint, nint>)Delegate.CreateDelegate(typeof(Action<nint, nint>), method);
            }
            catch (Exception e) { MelonLogger.Warning("[native] looking for the loader's direct attach: " + e.Message); }
            MelonLogger.Warning("[native] this MelonLoader has no direct attach: the hooks go in with the first level, which takes longer.");
            return null;
        }

        /// <summary>
        /// Puts <paramref name="detour"/> on a game method. True = settled: attached (<paramref name="original"/> runs the game's
        /// code), or off for good, with an error in the log. False = not yet, call again next frame.
        /// </summary>
        /// <param name="args">Parameter types; null = by name only.</param>
        /// <param name="urgent">Does not wait for its turn in the menu.</param>
        /// <param name="quiet">No line for the attached hook.</param>
        public static bool Install<T>(Type type, string name, Type[] args, T detour, ref T original,
            string label = null, bool urgent = false, bool quiet = false) where T : Delegate
        {
            label ??= type.Name + "." + name;
            return MayTry(label, urgent) && Attach(AccessTools.Method(type, name, args), label, detour, ref original, quiet);
        }

        /// <summary>As Install, for the getter of a property.</summary>
        public static bool InstallGetter<T>(Type type, string property, T detour, ref T original, bool urgent = false) where T : Delegate
        {
            string label = type.Name + ".get_" + property;
            return MayTry(label, urgent) && Attach(AccessTools.PropertyGetter(type, property), label, detour, ref original, false);
        }

        private static bool MayTry(string label, bool urgent)
        {
            _asked = true;
            if (!_free && !urgent) return false;
            return !_retries.TryGetValue(label, out var retry) || Time.realtimeSinceStartup >= retry.At;
        }

        private static bool Attach<T>(MethodBase method, string label, T detour, ref T original, bool quiet) where T : Delegate
        {
            if (method == null)
            {
                _off++;
                MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)");
                return true;
            }

            float start = Time.realtimeSinceStartup;
            IntPtr target = IntPtr.Zero;
            ulong code = 0;
            try
            {
                target = Resolve(method, out string why);
                if (target == IntPtr.Zero)
                {
                    if (_live) return Failed(label, why);
                    _retries[label] = new Retry { At = start + RetryPause };   // the class may only come up with a level: not a failure
                    return false;
                }
                code = *(ulong*)target;
                Simulate(label);
                _keep.Add(detour);
                IntPtr native = Marshal.GetFunctionPointerForDelegate(detour);
                if (_attachDirect != null)
                {
                    IntPtr trampoline = target;   // in: the method, out: the way to the game's code
                    _attachDirect((nint)(&trampoline), native);
                    if (trampoline == IntPtr.Zero || trampoline == target) throw new InvalidOperationException("the loader did not hook it");
                    original = Marshal.GetDelegateForFunctionPointer<T>(trampoline);
                }
                else
                {
                    var hook = new NativeHook<T>(target, native);
                    hook.Attach();
                    original = hook.Trampoline;
                    _keep.Add(hook);
                }
            }
            catch (Exception e)
            {
                // The loader's check fails before the game's code is changed. Never put a second hook on code that did change.
                if (target != IntPtr.Zero && *(ulong*)target != code)
                {
                    _off++;
                    MelonLogger.Error($"[native] {label} install failed half way, not tried again: " + e);
                    return true;
                }
                return Failed(label, e.Message);
            }
            finally
            {
                _spent += Time.realtimeSinceStartup - start;
                if (!_live && target != IntPtr.Zero) _free = false;
            }

            _attached++;
            int failed = _retries.TryGetValue(label, out var retry) ? retry.Tries : 0;
            if (!quiet || failed > 0)
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={original != null}){(failed > 0 ? $" after {failed} failed tries" : "")}.");
            return true;
        }

        // Windows can be out of resources for a moment (Error 1450): try again a little later. True = given up.
        private static bool Failed(string label, string why)
        {
            if (!_retries.TryGetValue(label, out var retry)) _retries[label] = retry = new Retry();
            retry.At = Time.realtimeSinceStartup + RetryPause;
            if (++retry.Tries < MaxTries) return false;
            _off++;
            MelonLogger.Error($"[native] {label} NOT hooked after {retry.Tries} tries, it stays off until the game is restarted: {why}");
            return true;
        }

        // Test switch IBMP_HOOKFAIL="<part of a label>:<n>,...": the first n tries of those hooks fail like a real Error 1450.
        private static Dictionary<string, int> _simulate;

        private static void Simulate(string label)
        {
            if (_simulate == null)
            {
                _simulate = new Dictionary<string, int>();
                foreach (string entry in (Environment.GetEnvironmentVariable("IBMP_HOOKFAIL") ?? "").Split(','))
                {
                    int colon = entry.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(entry.Substring(colon + 1), out int n)) _simulate[entry.Substring(0, colon).Trim()] = n;
                }
            }
            foreach (string part in new List<string>(_simulate.Keys))
            {
                if (!label.Contains(part) || _simulate[part] <= 0) continue;
                _simulate[part]--;
                throw new InvalidOperationException("Could not create snapshot to process. Error 1450. (IBMP_HOOKFAIL)");
            }
        }

        /// <summary>The il2cpp MethodInfo of an interop-generated method, for calls that pass it on. Zero = not available.</summary>
        public static IntPtr MethodInfo(MethodBase method)
        {
            if (method == null) return IntPtr.Zero;
            // Fills the pointers of the generated class, and makes the game's class live. That is safe without a level: of the
            // hooked classes only GunHandler has a static constructor (v1.08), and our Harmony patches run that at start anyway.
            RuntimeHelpers.RunClassConstructor(method.DeclaringType.TypeHandle);
            var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
            return field == null ? IntPtr.Zero : (IntPtr)field.GetValue(null);
        }

        private static IntPtr Resolve(MethodBase method, out string why)
        {
            why = null;
            IntPtr info = MethodInfo(method);
            if (info == IntPtr.Zero) { why = "no methodinfo pointer"; return IntPtr.Zero; }
            IntPtr code = UnityVersionHandler.Wrap((Il2CppMethodInfo*)info).MethodPointer;
            if (code == IntPtr.Zero) why = "native method pointer is 0";
            return code;
        }

        // Native code pointer of an il2cpp method (an interop-generated managed MethodBase), for calling it ourselves.
        // Zero = the class is not live yet, try again later.
        public static IntPtr ResolveNative(MethodBase method, string label)
        {
            if (method == null) { MelonLogger.Error($"[native] {label}: method is null"); return IntPtr.Zero; }
            return Resolve(method, out _);
        }

        // Convenience overload: resolve by type + name + parameter types.
        public static IntPtr ResolveNative(Type type, string name, Type[] paramTypes, string label)
            => ResolveNative(AccessTools.Method(type, name, paramTypes), label);
    }
}
