using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using UnityEngine;
using MelonLoader;
using IronBlightMP.Net;
using IronBlightMP.Sync;

namespace IronBlightMP.Hooks
{
    // Player.ZombieBite / Player.ZombiePunch via RAW NATIVE DETOURS (value-type params: bool/float/int).
    // On the host, when the attacking enemy's target is a remote stand-in, the original is NOT run (it would
    // hurt/pin the host's own Player); MeleeProxy records the attack and delivers the damage to the client.
    // Every other case runs the original unchanged. Opt-out: IBMP_NO_MELEE_DETOUR=1. See docs/sync-gotchas.md.
    internal static unsafe class MeleeDetours
    {
        // x64 il2cpp ABI: (this, NPC npc, bool isOnlyPin, float baseDamage, MethodInfo*)
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void BiteDel(IntPtr self, IntPtr npc, byte isOnlyPin, float baseDamage, IntPtr mi);

        // (this, NPC npc, float damage, bool isFlyOff, float delay, bool isSFX, int attackCount, bool isSicken, MethodInfo*)
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void PunchDel(IntPtr self, IntPtr npc, float damage, byte isFlyOff, float delay,
            byte isSFX, int attackCount, byte isSicken, IntPtr mi);

        private static BiteDel _biteOrig;
        private static PunchDel _punchOrig;
        private static UnbiteDel _unbiteOrig;
        private static bool _biteDone, _punchDone, _unbiteDone, _disabled;

        // (this, MethodInfo*) — no value-type params, but it needs a before/after around the original (see Unbite).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void UnbiteDel(IntPtr self, IntPtr mi);

        // Each detour installs on its own: if one method is missing, enemies that use the other still behave as in
        // the base game (the missing one is simply never intercepted) and the miss is logged once.
        public static void TryInstall()
        {
            if (_disabled || (_biteDone && _punchDone && _unbiteDone)) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_MELEE_DETOUR") == "1") { _disabled = true; return; }
            if (!_biteDone) _biteDone = NativeHooks.Install(typeof(Player), nameof(Player.ZombieBite),
                new[] { typeof(NPC), typeof(bool), typeof(float) }, Bite, ref _biteOrig);
            if (!_punchDone) _punchDone = NativeHooks.Install(typeof(Player), nameof(Player.ZombiePunch),
                new[] { typeof(NPC), typeof(float), typeof(bool), typeof(float), typeof(bool), typeof(int), typeof(bool) }, Punch, ref _punchOrig);
            if (!_unbiteDone) _unbiteDone = NativeHooks.Install(typeof(NPC), nameof(NPC.Unbite), Type.EmptyTypes, Unbite, ref _unbiteOrig);
        }

        // NPC.Unbite acts on Player.instance: it stops the host's bite coroutine (Player.getDamagedRoutine), clears
        // canBePunched, re-enables movement. An enemy whose attack was on the STAND-IN (we skipped the game's
        // ZombieBite/Punch) must not release a bite another enemy has on the host. Instead of skipping the original
        // (it also runs the enemy's own cleanup) we hide the host's routine from it for the duration of the call:
        // with getDamagedRoutine == null the game's own code takes its "no bite" path.
        private static void Unbite(IntPtr self, IntPtr mi)
        {
            Coroutine saved = null; bool shield = false; Player pl = null;
            try
            {
                if (self != IntPtr.Zero && MeleeProxy.CancelForUnbite(new NPC(self)))
                {
                    pl = Player.instance;
                    if (pl != null && pl.getDamagedRoutine != null) { saved = pl.getDamagedRoutine; pl.getDamagedRoutine = null; shield = true; }
                }
            }
            catch (Exception e) { MelonLogger.Error("[melee] Unbite shield threw: " + e); }
            try { if (_unbiteOrig != null) _unbiteOrig(self, mi); }
            finally
            {
                if (shield) { try { pl.getDamagedRoutine = saved; } catch { } }
            }
        }

        private static void Bite(IntPtr self, IntPtr npc, byte isOnlyPin, float baseDamage, IntPtr mi)
        {
            bool run = true;
            try { run = !MeleeProxy.CaptureBite(npc, isOnlyPin != 0, baseDamage); }
            catch (Exception e) { MelonLogger.Error("[melee] CaptureBite threw: " + e); run = true; }
            if (run && _biteOrig != null) _biteOrig(self, npc, isOnlyPin, baseDamage, mi);
        }

        private static void Punch(IntPtr self, IntPtr npc, float damage, byte isFlyOff, float delay,
            byte isSFX, int attackCount, byte isSicken, IntPtr mi)
        {
            bool run = true;
            try { run = !MeleeProxy.CapturePunch(npc, damage, delay, isSFX != 0, attackCount, isSicken != 0); }
            catch (Exception e) { MelonLogger.Error("[melee] CapturePunch threw: " + e); run = true; }
            if (run && _punchOrig != null) _punchOrig(self, npc, damage, isFlyOff, delay, isSFX, attackCount, isSicken, mi);
        }
    }
}
