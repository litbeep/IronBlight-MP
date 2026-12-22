using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;
using CureList = Il2CppSystem.Collections.Generic.List<Il2Cpp.InteractionObject.CureType>;

namespace IronBlightMP.Hooks
{
    // SaveSystem.GetObtainedCuresFromSave is static. The ending reads this list even when a player could not save.
    internal static unsafe class CureDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr GetCuresDel(int slotIndex, IntPtr methodInfo);

        private static NativeHook<GetCuresDel> _hook;
        private static GetCuresDel _detour, _orig;
        private static bool _done;
        private static float _nextTry;

        public static void TryInstall()
        {
            if (_done) return;
            if (UnlockSync.IsDisabled) { _done = true; return; }
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextTry) return;
            _nextTry = now + 2f;
            try { _ = Player.instance; }
            catch { return; }

            const string label = "SaveSystem.GetObtainedCuresFromSave";
            try
            {
                IntPtr ptr = NativeHooks.ResolveNative(typeof(SaveSystem), "GetObtainedCuresFromSave", new[] { typeof(int) }, label);
                if (ptr == IntPtr.Zero) return;
                _detour = GetCuresDetour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={_orig != null}).");
                _done = true;
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: {e}"); _done = true; }
        }

        /// <summary>Bench: what the ending would read now (through the hook), and what the save file alone holds.</summary>
        internal static (CureList Ending, CureList File) BenchRead()
        {
            IntPtr ptr = NativeHooks.ResolveNative(typeof(SaveSystem), "GetObtainedCuresFromSave", new[] { typeof(int) }, "SaveSystem.GetObtainedCuresFromSave");
            if (ptr == IntPtr.Zero || _orig == null) throw new InvalidOperationException("cure hook not attached");
            var fn = Marshal.GetDelegateForFunctionPointer<GetCuresDel>(ptr);
            return (new CureList(fn(-1, IntPtr.Zero)), new CureList(_orig(-1, IntPtr.Zero)));
        }

        private static IntPtr GetCuresDetour(int slotIndex, IntPtr methodInfo)
        {
            IntPtr result = _orig != null ? _orig(slotIndex, methodInfo) : IntPtr.Zero;
            if (!CoopNet.IsRunning || UnlockSync.IsDisabled) return result;
            try
            {
                var shared = UnlockSync.EndingCures();
                if (shared.Count == 0) return result;
                var cures = result != IntPtr.Zero ? new CureList(result) : new CureList();
                for (int i = 0; i < cures.Count; i++) shared.Remove((int)cures[i]);
                foreach (int value in shared) cures.Add((InteractionObject.CureType)value);
                return cures.Pointer;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[unlock] ending cure shim threw: " + e.Message);
                return result;
            }
        }
    }
}
