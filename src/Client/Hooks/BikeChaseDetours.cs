using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using MelonLoader.NativeUtils;

namespace IronBlightMP.Hooks
{
    // NATIVE DETOUR on NPC.GetAgentSpeed() (float return). The game speeds up "fast" and "taller" enemies while
    // PlayerMovement.instance is on a bike, which on the host is the host player only. For an enemy that chases a teammate
    // the flag says whether THAT player rides, for the length of the call. Fails open. Kill switch: IBMP_NO_BIKE_SYNC=1.
    internal static unsafe class BikeChaseDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float GetAgentSpeedDel(IntPtr self, IntPtr methodInfo);
        private static NativeHook<GetAgentSpeedDel> _hook;
        private static GetAgentSpeedDel _detour, _orig;
        private static bool _done;
        private static int _errors;
        internal static long Calls;   // speeds worked out for an enemy that chases a teammate

        internal static void TryInstall()
        {
            if (_done || BikeSync.IsDisabled || Player.instance == null) return;
            const string label = "NPC.GetAgentSpeed";
            try
            {
                var method = AccessTools.Method(typeof(NPC), nameof(NPC.GetAgentSpeed), Type.EmptyTypes);
                if (method == null)
                {
                    MelonLogger.Error($"[native] {label}: method is null (signature changed by a game update?)");
                    _done = true; return;
                }
                IntPtr ptr = NativeHooks.ResolveNative(method, label);
                if (ptr == IntPtr.Zero) return;
                _detour = Detour;
                _orig = NativeHooks.Attach(ptr, _detour, out _hook);
                _done = true;
                MelonLogger.Msg($"[native] {label} native detour ATTACHED (orig={(_orig != null)}).");
            }
            catch (Exception e) { MelonLogger.Error($"[native] {label} install failed: " + e); _done = true; }
        }

        private static float Detour(IntPtr self, IntPtr mi)
        {
            bool? riding = null;
            try { riding = TeammateRides(self); }
            catch (Exception e) { if (_errors++ < 5) MelonLogger.Error("[bike] GetAgentSpeed shim threw: " + e); }
            if (!riding.HasValue) return _orig(self, mi);
            Calls++;
            return Run(self, mi, riding.Value);
        }

        /// <summary>Null = not chasing a teammate, the game's own flag is right.</summary>
        private static bool? TeammateRides(IntPtr self)
        {
            if (!CoopNet.IsHost || !CoopNet.HasPeer) return null;
            var npc = new NPC(self);
            if (npc.npcVariant != NPC.Variant.fast && npc.npcVariant != NPC.Variant.taller) return null;
            if (!PlayerSync.TryGetAvatarPeer(npc.npcTarget, out int peerKey)) return null;
            return BikeSync.IsRiding(BikeSync.PlayerIdOf(peerKey));
        }

        private static float Run(IntPtr self, IntPtr mi, bool riding)
        {
            var pm = PlayerMovement.instance;
            if (pm == null || pm.isBikeMode == riding) return _orig(self, mi);
            pm.isBikeMode = riding;
            try { return _orig(self, mi); }
            finally { pm.isBikeMode = !riding; }
        }

        /// <summary>Bench: the speed the game settles on now, and with the flag forced off and on. A single call only
        /// eases NPC.speed toward its goal, so each value is worked out over many calls and the field is put back.</summary>
        internal static (float Now, float Off, float On) Bench(NPC npc)
        {
            if (_orig == null) return default;
            var self = npc.Pointer;
            return (Settle(npc, () => Detour(self, IntPtr.Zero)), Settle(npc, () => Run(self, IntPtr.Zero, false)), Settle(npc, () => Run(self, IntPtr.Zero, true)));
        }

        private static float Settle(NPC npc, Func<float> once)
        {
            float before = npc.speed, value = 0f;
            try { for (int i = 0; i < 600; i++) value = once(); }
            finally { npc.speed = before; }
            return value;
        }
    }
}
