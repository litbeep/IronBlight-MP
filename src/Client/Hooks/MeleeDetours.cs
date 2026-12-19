using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using UnityEngine;
using MelonLoader;
using MelonLoader.NativeUtils;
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

        private static NativeHook<BiteDel> _biteHook;
        private static BiteDel _biteDetour, _biteOrig;
        private static NativeHook<PunchDel> _punchHook;
        private static PunchDel _punchDetour, _punchOrig;
        private static NativeHook<UnbiteDel> _unbiteHook;
        private static UnbiteDel _unbiteDetour, _unbiteOrig;
        private static bool _biteDone, _punchDone, _unbiteDone, _disabled;
        private static bool _biteWarned, _punchWarned, _unbiteWarned;

        // (this, MethodInfo*) — no value-type params, but it needs a before/after around the original (see Unbite).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void UnbiteDel(IntPtr self, IntPtr mi);

        // Each detour installs on its own: if one method is missing, enemies that use the other still behave as in
        // the base game (the missing one is simply never intercepted) and the miss is logged once.
        public static void TryInstall()
        {
            if (_disabled || (_biteDone && _punchDone && _unbiteDone)) return;
            if (Environment.GetEnvironmentVariable("IBMP_NO_MELEE_DETOUR") == "1") { _disabled = true; return; }
            if (Player.instance == null) return;
            if (!_biteDone) _biteDone = Install("Player.ZombieBite", typeof(Player), nameof(Player.ZombieBite),
                new Type[] { typeof(NPC), typeof(bool), typeof(float) }, ref _biteWarned,
                p => { _biteDetour = Bite; _biteOrig = NativeHooks.Attach(p, _biteDetour, out _biteHook); });
            if (!_punchDone) _punchDone = Install("Player.ZombiePunch", typeof(Player), nameof(Player.ZombiePunch),
                new Type[] { typeof(NPC), typeof(float), typeof(bool), typeof(float), typeof(bool), typeof(int), typeof(bool) }, ref _punchWarned,
                p => { _punchDetour = Punch; _punchOrig = NativeHooks.Attach(p, _punchDetour, out _punchHook); });
            if (!_unbiteDone) _unbiteDone = Install("NPC.Unbite", typeof(NPC), nameof(NPC.Unbite), new Type[0], ref _unbiteWarned,
                p => { _unbiteDetour = Unbite; _unbiteOrig = NativeHooks.Attach(p, _unbiteDetour, out _unbiteHook); });
        }

        private static readonly System.Collections.Generic.Dictionary<string, int> _tries = new System.Collections.Generic.Dictionary<string, int>();

        private static bool Install(string label, Type t, string name, Type[] sig, ref bool warned, Action<IntPtr> attach)
        {
            try
            {
                IntPtr p = NativeHooks.ResolveNative(t, name, sig, label);
                if (p == IntPtr.Zero)
                {
                    // The class is live (Player.instance exists), so a miss that persists is a real miss: log once and
                    // give up after a grace period instead of retrying every frame forever.
                    if (!_tries.TryGetValue(label, out int n)) n = 0;
                    _tries[label] = ++n;
                    if (n >= 300)
                    {
                        if (!warned) { warned = true; MelonLogger.Warning($"[melee] {label} not found; giving up, its enemies keep the base-game behaviour"); }
                        return true; // stop retrying
                    }
                    return false;
                }
                attach(p);
                MelonLogger.Msg($"[native] {label} native detour ATTACHED.");
                return true;
            }
            catch (Exception e)
            {
                if (!warned) { warned = true; MelonLogger.Error($"[native] {label} install failed: {e}"); }
                if (!_tries.TryGetValue(label, out int n)) n = 0;
                _tries[label] = ++n;
                return n >= 300; // retried for a while, then given up (logged once)
            }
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
