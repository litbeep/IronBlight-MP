using System;
using System.Runtime.InteropServices;
using Il2Cpp;
using Il2CppInterop.Runtime;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    internal static unsafe class TankDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void BiasDel(IntPtr self, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FleeDel(IntPtr self, byte playSfx, byte teleportAway, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SlowDel(IntPtr self, float duration, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SoundDel(IntPtr self, IntPtr location, IntPtr soundName, byte longRange, IntPtr transform, IntPtr mi);

        private static BiasDel _origBias;
        private static FleeDel _origFlee;
        private static SlowDel _origSlow;
        private static SoundDel _origSound;
        private static bool _biasDone, _fleeDone, _slowDone, _soundDone;
        private static int _errors;

        // The marked call supplies both the tank and the sound kind. Nested calls restore the outer scope.
        [ThreadStatic] private static (IntPtr Tank, byte SoundKind) _capture;

        internal static void TryInstall()
        {
            if (TankSync.Disabled) return;
            if (!_biasDone) _biasDone = NativeHooks.Install(typeof(TankZombie), "UpdateBias", Type.EmptyTypes, UpdateBias, ref _origBias);
            if (!_fleeDone) _fleeDone = NativeHooks.Install(typeof(TankZombie), nameof(TankZombie.Flee),
                new[] { typeof(bool), typeof(bool) }, Flee, ref _origFlee);
            if (!_slowDone) _slowDone = NativeHooks.Install(typeof(Player), nameof(Player.TankReduceSpeed),
                new[] { typeof(float) }, TankReduceSpeed, ref _origSlow);
            if (!_soundDone) _soundDone = NativeHooks.Install(typeof(AudioManager), nameof(AudioManager.PlayAtLocation),
                new[] { typeof(Vector3), typeof(string), typeof(bool), typeof(Transform) }, PlayAtLocation, ref _origSound);
        }

        private static void LogError(string method, Exception e)
        {
            if (_errors++ < 5) MelonLogger.Error($"[tank] {method} shim threw: " + e);
        }

        private static void UpdateBias(IntPtr self, IntPtr mi)
        {
            var previous = _capture;
            PlayerMovement movement = null;
            Player player = null;
            (bool Sprint, Vector3 Move, bool Kick) old = default;
            bool restore = false;
            try
            {
                try
                {
                    if (CoopNet.IsHost && CoopNet.HasPeer)
                    {
                        if (TankSync.CanSend) _capture = (self, TankSync.SuspenseSound);
                        movement = PlayerMovement.instance;
                        player = Player.instance;
                        if (movement != null && player != null)
                        {
                            old = (movement.isSprinting, movement.move, player.isKicking);
                            bool localNoise = (old.Move != Vector3.zero && old.Sprint) || old.Kick;
                            var pos = new TankZombie(self).transform.position;
                            bool want = TankSync.WantsNoise(pos, player, localNoise);
                            if (want != localNoise)
                            {
                                restore = true;
                                movement.isSprinting = want;
                                movement.move = want ? Vector3.forward : Vector3.zero;
                                player.isKicking = false;
                                TankSync.NoiseOverrides++;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RestoreBias(movement, player, old, ref restore);
                    LogError("UpdateBias", e);
                }
                _origBias(self, mi);
            }
            finally
            {
                _capture = previous;
                RestoreBias(movement, player, old, ref restore);
            }
        }

        private static void RestoreBias(PlayerMovement movement, Player player, (bool Sprint, Vector3 Move, bool Kick) old, ref bool restore)
        {
            if (!restore) return;
            restore = false;
            try { movement.isSprinting = old.Sprint; }
            catch (Exception e) { LogError("restore sprint", e); }
            try { movement.move = old.Move; }
            catch (Exception e) { LogError("restore move", e); }
            try { player.isKicking = old.Kick; }
            catch (Exception e) { LogError("restore kick", e); }
        }

        private static void Flee(IntPtr self, byte playSfx, byte teleportAway, IntPtr mi)
        {
            var previous = _capture;
            try
            {
                try
                {
                    if (TankSync.CanSend) _capture = (self, TankSync.Sound);
                    var tank = new TankZombie(self);
                    var target = TankSync.TargetFor(tank.npc);
                    if (tank.player != target) tank.player = target;
                }
                catch (Exception e) { LogError("Flee", e); }
                _origFlee(self, playSfx, teleportAway, mi);
            }
            finally { _capture = previous; }
        }

        private static void TankReduceSpeed(IntPtr self, float duration, IntPtr mi)
        {
            try
            {
                var capture = _capture;
                if (capture.Tank != IntPtr.Zero && capture.SoundKind == TankSync.Sound && TankSync.CanSend)
                {
                    var pos = new TankZombie(capture.Tank).transform.position;
                    var host = Player.instance;
                    bool near = host != null && TankSync.IsNear(host.transform.position, pos);
                    TankSync.SendSlow(pos, duration);
                    if (!near) { TankSync.SlowsSkipped++; return; }
                }
            }
            catch (Exception e) { LogError("TankReduceSpeed", e); }
            _origSlow(self, duration, mi);
        }

        private static void PlayAtLocation(IntPtr self, IntPtr location, IntPtr soundName, byte longRange, IntPtr transform, IntPtr mi)
        {
            var capture = _capture;
            byte kind = capture.SoundKind;
            Vector3 pos = default;
            string name = null;
            try
            {
                if (location != IntPtr.Zero && soundName != IntPtr.Zero)
                {
                    if (capture.Tank == IntPtr.Zero && !NoiseSync.Disabled && TankSync.CanSend && IsSuspenseSound(soundName))
                        kind = TankSync.Sound;   // unlike UpdateBias, the routine does not stop the cue before
                    if (kind != 0)
                    {
                        pos = *(Vector3*)location;
                        name = IL2CPP.Il2CppStringToManaged(soundName);
                    }
                }
            }
            catch (Exception e) { LogError("PlayAtLocation capture", e); }
            _origSound(self, location, soundName, longRange, transform, mi);
            if (kind == 0) return;
            try { TankSync.SendSound(kind, pos, name, longRange != 0); }
            catch (Exception e) { LogError("PlayAtLocation send", e); }
        }

        // Played by Distraction's routine while a tank hunts, outside every capture scope.
        private static bool IsSuspenseSound(IntPtr soundName)
        {
            if (IL2CPP.il2cpp_string_length(soundName) != 10) return false;
            var chars = (char*)IL2CPP.il2cpp_string_chars(soundName);
            return new ReadOnlySpan<char>(chars, 9).SequenceEqual("Tank Sus ".AsSpan())
                && chars[9] >= '1' && chars[9] <= '3';
        }

        internal static bool PlaySound(string name, Vector3 pos, bool longRange)
        {
            if (_origSound == null) return false;
            var audio = AudioManager.instance;
            var player = Player.instance;
            if (audio == null || player == null) return false;
            _origSound(audio.Pointer, (IntPtr)(&pos), IL2CPP.ManagedStringToIl2Cpp(name),
                (byte)(longRange ? 1 : 0), player.transform.Pointer, IntPtr.Zero);
            return true;
        }

        internal static bool ReduceSpeed(float duration)
        {
            if (_origSlow == null) return false;
            var player = Player.instance;
            if (player == null) return false;
            _origSlow(player.Pointer, duration, IntPtr.Zero);
            return true;
        }

        internal static bool BenchBias(TankZombie tank)
        {
            if (_origBias == null) return false;
            UpdateBias(tank.Pointer, IntPtr.Zero);
            return true;
        }
    }
}
