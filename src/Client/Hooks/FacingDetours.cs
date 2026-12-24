using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // NPC.RotateTowards(Vector3) native detour (value-type param). Update calls it with Player.instance's position for
    // soldiers and for LookAtDistraction; on the host, when the enemy's target is a remote stand-in and the requested point
    // IS the host player, the stand-in's position is passed instead (in a local copy: the caller's buffer is not touched).
    // Fails open. Kill switch: IBMP_NO_FACING_DETOUR=1. (Goon facing during grab/bite is EnemyFacing, not this.)
    internal static unsafe class FacingDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void RotateTowardsDel(IntPtr self, IntPtr targetPos, IntPtr mi);

        private static RotateTowardsDel _orig;
        private static bool _done, _disabled;
        public static long Swapped;
        private static int _errs;

        public static void TryInstall()
        {
            if (_disabled || _done) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_FACING_DETOUR") == "1") { _disabled = true; return; }
            _done = NativeHooks.Install(typeof(NPC), nameof(NPC.RotateTowards), new[] { typeof(Vector3) }, Detour, ref _orig);
        }

        private static void Detour(IntPtr self, IntPtr targetPos, IntPtr mi)
        {
            IntPtr pass = targetPos;
            Vector3 copy = default;
            try
            {
                if (CoopNet.IsHost && targetPos != IntPtr.Zero && self != IntPtr.Zero)
                {
                    var npc = new NPC(self);
                    if (npc.WasCollected || npc.Pointer == IntPtr.Zero) goto run;
                    var tgt = npc.npcTarget;
                    var me = Player.instance;
                    if (tgt != null && me != null && !npc.isAttackingDoor && AvatarUtil.IsRemoteAvatar(tgt))
                    {
                        float* f = (float*)targetPos;
                        var want = new Vector3(f[0], f[1], f[2]);
                        if ((want - me.transform.position).sqrMagnitude < 1e-4f)
                        {
                            copy = tgt.position; pass = (IntPtr)(&copy); Swapped++;
                        }
                    }
                }
            }
            catch (Exception e) { if (_errs++ < 5) MelonLogger.Error("[facing] RotateTowards shim threw: " + e); pass = targetPos; }
            run:
            if (_orig != null) _orig(self, pass, mi);
        }
    }
}
