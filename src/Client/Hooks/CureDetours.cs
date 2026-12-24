using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using CureList = Il2CppSystem.Collections.Generic.List<Il2Cpp.InteractionObject.CureType>;

namespace IronBlightMP.Hooks
{
    // SaveSystem.GetObtainedCuresFromSave is static. The ending reads this list even when a player could not save.
    internal static unsafe class CureDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr GetCuresDel(int slotIndex, IntPtr methodInfo);

        private static GetCuresDel _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done) return;
            if (UnlockSync.IsDisabled) { _done = true; return; }
            _done = NativeHooks.Install(typeof(SaveSystem), "GetObtainedCuresFromSave", new[] { typeof(int) }, GetCuresDetour, ref _orig);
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
