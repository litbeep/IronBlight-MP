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
    // RAW NATIVE DETOUR on NPC.AnimateDeath(bool isPlaySFX, bool isStartDead, bool isKillAll) (bool params, so no
    // Harmony). Die() reaches it for every real death, so it is the exact instant the death clip is chosen:
    //   * host:   after the original ran, read the chosen DeathAnim and announce the death (EnemyHost.OnAnimateDeath)
    //   * client: after the original ran, overwrite the game's own roll with the clip the host chose, when the
    //             death is being played from a host event (EnemySync.OnClientAnimateDeath)
    // Fails open: any managed error just means vanilla behaviour. Install is lazy (methodinfo is 0 until the class
    // is live). Opt-out with IBMP_NO_DAMAGE_DETOUR=1, shared with the other combat detours.
    internal static unsafe class EnemyDeathDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AnimateDeathDel(IntPtr self, byte isPlaySfx, byte isStartDead, byte isKillAll, IntPtr methodInfo);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void FakeDeathDel(IntPtr self, byte isPlaySfx, IntPtr methodInfo);
        private static NativeHook<FakeDeathDel> _fakeHook;
        private static FakeDeathDel _fakeDetour, _fakeOrig;
        private static bool _fakeDone;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void OnStaggerDel(IntPtr self, byte first, byte second, IntPtr methodInfo);
        private static NativeHook<OnStaggerDel> _staggerHook;
        private static OnStaggerDel _staggerDetour, _staggerOrig;
        private static bool _staggerDone;

        private static NativeHook<AnimateDeathDel> _hook;
        private static AnimateDeathDel _detour, _orig;
        private static bool _done, _disabled;
        public static bool Installed => _done && _orig != null;

        public static void TryInstall()
        {
            if (_disabled || (_done && _fakeDone && _staggerDone)) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_DAMAGE_DETOUR") == "1") { _disabled = true; return; }
            if (Player.instance == null) return;
            if (!_fakeDone) InstallFakeDeath();
            if (!_staggerDone) InstallStagger();
            if (_done) return;
            try
            {
                if (HarmonyLib.AccessTools.Method(typeof(NPC), nameof(NPC.AnimateDeath), new Type[] { typeof(bool), typeof(bool), typeof(bool) }) == null)
                {
                    MelonLogger.Error("[native] NPC.AnimateDeath: method is null (signature changed by a game update?)");
                    _done = true; return;
                }
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.AnimateDeath),
                    new Type[] { typeof(bool), typeof(bool), typeof(bool) }, "NPC.AnimateDeath");
                if (ptr == IntPtr.Zero) return;
                _detour = Detour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                _done = true;
                MelonLogger.Msg($"[native] NPC.AnimateDeath native detour ATTACHED (orig={(_orig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.AnimateDeath install failed: " + e); _done = true; }
        }

        // NPC.FakeDeath(bool): the host's decision. On a mirrored copy the game's own call (NPC.Start of a level that
        // starts with downed enemies) must not run, nor start its get-up routine.
        private static void InstallFakeDeath()
        {
            try
            {
                if (HarmonyLib.AccessTools.Method(typeof(NPC), nameof(NPC.FakeDeath), new Type[] { typeof(bool) }) == null)
                {
                    MelonLogger.Error("[native] NPC.FakeDeath: method is null (signature changed by a game update?)");
                    _fakeDone = true; return;
                }
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.FakeDeath), new Type[] { typeof(bool) }, "NPC.FakeDeath");
                if (ptr == IntPtr.Zero) return;
                _fakeDetour = FakeDetour;
                _fakeOrig = NativeHooks.Attach(ptr, _fakeDetour, out _fakeHook);
                _fakeDone = true;
                MelonLogger.Msg($"[native] NPC.FakeDeath native detour ATTACHED (orig={(_fakeOrig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.FakeDeath install failed: " + e); _fakeDone = true; }
        }

        private static void FakeDetour(IntPtr self, byte play, IntPtr mi)
        {
            // also before the copy is bound to the host's enemy (NPC.Start at level load downs enemies before the roster)
            try { if (CoopNet.IsClient && !EnemySync.Alone) return; }
            catch (Exception e) { MelonLogger.Error("[enemy] FakeDeath shim threw: " + e); }
            if (_fakeOrig != null) _fakeOrig(self, play, mi);
        }

        // NPC.OnStagger(bool, bool): local hits on a mirrored copy (melee, kick) are sent to the host instead of
        // staggering and pushing the copy here.
        private static void InstallStagger()
        {
            try
            {
                if (HarmonyLib.AccessTools.Method(typeof(NPC), nameof(NPC.OnStagger), new Type[] { typeof(bool), typeof(bool) }) == null)
                {
                    MelonLogger.Error("[native] NPC.OnStagger: method is null (signature changed by a game update?)");
                    _staggerDone = true; return;
                }
                IntPtr ptr = NativeHooks.ResolveNative(typeof(NPC), nameof(NPC.OnStagger), new Type[] { typeof(bool), typeof(bool) }, "NPC.OnStagger");
                if (ptr == IntPtr.Zero) return;
                _staggerDetour = StaggerDetour;
                _staggerOrig = NativeHooks.Attach(ptr, _staggerDetour, out _staggerHook);
                _staggerDone = true;
                MelonLogger.Msg($"[native] NPC.OnStagger native detour ATTACHED (orig={(_staggerOrig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error("[native] NPC.OnStagger install failed: " + e); _staggerDone = true; }
        }

        private static void StaggerDetour(IntPtr self, byte first, byte second, IntPtr mi)
        {
            try
            {
                var npc = new NPC(self);
                if (EnemySync.IsMirroredCopy(npc)) { EnemySync.RequestStagger(npc, first, second); return; }
            }
            catch (Exception e) { MelonLogger.Error("[enemy] OnStagger shim threw: " + e); }
            if (_staggerOrig != null) _staggerOrig(self, first, second, mi);
        }

        private static void Detour(IntPtr self, byte play, byte startDead, byte killAll, IntPtr mi)
        {
            if (_orig != null) _orig(self, play, startDead, killAll, mi);
            try
            {
                var npc = new NPC(self);
                if (CoopNet.IsHost)
                {
                    string guid = EnemySync.GetNpcGuid(npc, out byte kind);
                    EnemyHost.OnAnimateDeath(npc, play != 0, startDead != 0, killAll != 0, guid, kind);
                }
                else if (CoopNet.IsClient)
                {
                    try { if (!EnemySync.Alone) EnemyLoot.OnClientDying(npc); }
                    catch (Exception e) { MelonLogger.Warning("[enemy loot] AnimateDeath shim threw: " + e.Message); }
                    EnemySync.OnClientAnimateDeath(npc);
                }
            }
            catch (Exception e) { MelonLogger.Error("[enemy] AnimateDeath shim threw: " + e); }
        }
    }

    // Client-only corpse hygiene (0-arg prefixes, no postfix): while this NPC is mirrored, the host streams the
    // corpse's real position and rotation, so the game's own post-death mutators must not run here:
    //   * NPC.AlignToGround()                    — LeanTweens pitch/roll/yaw to the ground
    //   * NPCDeathAnimationSafeMove.Die()        — slides the corpse to a "safe" spot
    [HarmonyPatch(typeof(NPC), nameof(NPC.AlignToGround))]
    internal static class NPC_AlignToGround_Patch
    {
        private static bool Prefix(NPC __instance) => !EnemySync.IsMirroredCopy(__instance);
    }

    [HarmonyPatch(typeof(NPC), nameof(NPC.UnFakeDeath))]
    internal static class NPC_UnFakeDeath_Patch
    {
        private static bool Prefix(NPC __instance) => !EnemySync.IsMirroredCopy(__instance);
    }

    [HarmonyPatch(typeof(NPCDeathAnimationSafeMove), nameof(NPCDeathAnimationSafeMove.Die))]
    internal static class NPCDeathSafeMove_Patch
    {
        private static bool Prefix(NPCDeathAnimationSafeMove __instance)
        {
            try
            {
                var npc = __instance != null ? __instance.GetComponentInParent<NPC>() : null;
                return !EnemySync.IsMirroredCopy(npc);
            }
            catch { return true; }
        }
    }
}
