using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using IronBlightMP.Net;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on Player.UseCassette() (no params, returns il2cpp bool). Its only caller is the tape-recorder
    // branch of InteractionObject.InteractObject, right before SaveSystem.SaveGame(false). When it succeeds
    // (returns true) the tape was spent at a recorder: tell KeyItemSync so a client's save becomes a host save.
    // Fails open. Opt-out: IBMP_NO_KEYITEM_SYNC=1.
    internal static unsafe class CassetteDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte UseCassetteDel(IntPtr self, IntPtr mi);

        private static UseCassetteDel _orig;
        private static bool _done;

        public static void TryInstall()
        {
            if (_done) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_KEYITEM_SYNC") == "1") { _done = true; return; }
            _done = NativeHooks.Install(typeof(Player), "UseCassette", Type.EmptyTypes, UseCassetteDetour, ref _orig);
        }

        private static byte UseCassetteDetour(IntPtr self, IntPtr mi)
        {
            byte r = _orig != null ? _orig(self, mi) : (byte)0;
            if (r != 0)
            {
                try { Sync.KeyItemSync.OnTapeUsed(); }
                catch (Exception e) { MelonLogger.Error("[tapesave] UseCassette shim threw: " + e); }
            }
            return r;
        }
    }
}
