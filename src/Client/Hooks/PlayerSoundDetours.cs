using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime;
using IronBlightMP.Net;
using IronBlightMP.Sync;
using MelonLoader;
using UnityEngine;

namespace IronBlightMP.Hooks
{
    internal static unsafe class PlayerSoundDetours
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SoundDel(IntPtr self, IntPtr name, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void VariedDel(IntPtr self, IntPtr name, float pitch, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LocationDel(IntPtr self, IntPtr pos, IntPtr name, float pitch, byte longRange, IntPtr follow, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LocationVolumeDel(IntPtr self, IntPtr pos, IntPtr name, float pitch, float volume, byte longRange, IntPtr follow, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ScopeDel(IntPtr self, IntPtr mi);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float LosDel(IntPtr self, Vector3* source, Vector3* destination, IntPtr mi);

        private static SoundDel _origPlay, _origStop;
        private static VariedDel _origVaried;
        private static LocationDel _origLocation;
        private static LocationVolumeDel _origLocationVolume;
        private static ScopeDel _origStep, _origVertical, _origFixed;
        private static LosDel _los;
        private static IntPtr _losInfo, _playInfo, _stopInfo;
        private static bool _playDone, _stopDone, _variedDone, _locationDone, _locationVolumeDone, _stepDone, _verticalDone, _fixedDone, _losDone;
        private static int _mainThread, _errors;
        [ThreadStatic] private static bool _footScope;
        private static readonly bool BenchOn = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IBMP_AITEST_PORT"));

        internal static int Errors => _errors;
        internal static bool Ready => _origPlay != null && _origStop != null && _origVaried != null
            && _origLocation != null && _origLocationVolume != null && _origStep != null
            && _origVertical != null && _origFixed != null && _los != null;

        internal static void TryInstall()
        {
            if (Ready) return;
            _mainThread = Environment.CurrentManagedThreadId;   // before the first hook: the shims compare against it
            // also without the sounds: a passenger on a bike needs it
            if (!_fixedDone && !(PlayerSoundSync.Disabled && !BenchOn && BikePassenger.IsDisabled))
                _fixedDone = NativeHooks.Install(typeof(PlayerMovement), "FixedUpdate", Type.EmptyTypes,
                    Fixed, ref _origFixed, label: "PlayerMovement.FixedUpdate/0");
            if (PlayerSoundSync.Disabled && !BenchOn) return;
            var audio = typeof(AudioManager);
            var named = new[] { typeof(string) };
            if (!_playDone && (_playDone = NativeHooks.Install(audio, "Play", named, Play, ref _origPlay, label: "AudioManager.Play/1")))
                _playInfo = NativeHooks.MethodInfo(AccessTools.Method(audio, "Play", named));
            if (!_stopDone && (_stopDone = NativeHooks.Install(audio, "Stop", named, Stop, ref _origStop, label: "AudioManager.Stop/1")))
                _stopInfo = NativeHooks.MethodInfo(AccessTools.Method(audio, "Stop", named));
            if (!_variedDone) _variedDone = NativeHooks.Install(audio, "PlayVaried", new[] { typeof(string), typeof(float) },
                PlayVaried, ref _origVaried, label: "AudioManager.PlayVaried/2");
            if (!_locationDone) _locationDone = NativeHooks.Install(audio, "PlayAtLocationVaried",
                new[] { typeof(Vector3), typeof(string), typeof(float), typeof(bool), typeof(Transform) },
                PlayLocation, ref _origLocation, label: "AudioManager.PlayAtLocationVaried/5");
            if (!_locationVolumeDone) _locationVolumeDone = NativeHooks.Install(audio, "PlayAtLocationVaried",
                new[] { typeof(Vector3), typeof(string), typeof(float), typeof(float), typeof(bool), typeof(Transform) },
                PlayLocationVolume, ref _origLocationVolume, label: "AudioManager.PlayAtLocationVaried/6");
            if (!_stepDone) _stepDone = NativeHooks.Install(typeof(PlayerFootstepPlayer), "PlaySFX", Type.EmptyTypes,
                Footstep, ref _origStep, label: "PlayerFootstepPlayer.PlaySFX/0");
            if (!_verticalDone) _verticalDone = NativeHooks.Install(typeof(PlayerMovement), "SetVerticalSpeed", Type.EmptyTypes,
                Vertical, ref _origVertical, label: "PlayerMovement.SetVerticalSpeed/0");
            if (_playDone && _stopDone && _variedDone && _locationDone && _locationVolumeDone && _stepDone && _verticalDone
                && _fixedDone && !_losDone) _losDone = ResolveLos();
        }

        // Called, not hooked. False while the class is not live yet: try again next frame.
        private static bool ResolveLos()
        {
            try
            {
                var method = AccessTools.Method(typeof(AudioManager), "CheckLOS", new[] { typeof(Vector3), typeof(Vector3) });
                IntPtr ptr = NativeHooks.ResolveNative(method, "AudioManager.CheckLOS");
                if (method == null) return true;
                if (ptr == IntPtr.Zero) return false;
                _losInfo = NativeHooks.MethodInfo(method);
                _los = Marshal.GetDelegateForFunctionPointer<LosDel>(ptr);
            }
            catch (Exception e) { Warn("CheckLOS", e); }
            return true;
        }

        internal static float Lowpass(Vector3 source, Vector3 destination)
        {
            var audio = AudioManager.instance;
            return _los != null && audio != null ? 1f - Mathf.Clamp01(_los(audio.Pointer, &source, &destination, _losInfo)) : 0f;
        }

        private static bool Capture => Environment.CurrentManagedThreadId == _mainThread && (BenchOn || !PlayerSoundSync.Disabled);

        private static void Play(IntPtr self, IntPtr name, IntPtr mi)
        {
            try
            {
                _origPlay(self, name, mi);
                if (Capture && name != IntPtr.Zero) PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), 1f, 1f);
            }
            catch (Exception e) { Warn(nameof(Play), e); }
        }

        private static void Stop(IntPtr self, IntPtr name, IntPtr mi)
        {
            try
            {
                _origStop(self, name, mi);
                if (Capture && name != IntPtr.Zero && PlayerSoundSync.CanStop) PlayerSoundSync.OnLocalStop(IL2CPP.Il2CppStringToManaged(name));
            }
            catch (Exception e) { Warn(nameof(Stop), e); }
        }

        private static void PlayVaried(IntPtr self, IntPtr name, float pitch, IntPtr mi)
        {
            try
            {
                _origVaried(self, name, pitch, mi);
                if (Capture && name != IntPtr.Zero) PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, 1f);
            }
            catch (Exception e) { Warn(nameof(PlayVaried), e); }
        }

        private static void PlayLocation(IntPtr self, IntPtr pos, IntPtr name, float pitch, byte longRange, IntPtr follow, IntPtr mi)
        {
            try
            {
                _origLocation(self, pos, name, pitch, longRange, follow, mi);
                if (_footScope && Capture && name != IntPtr.Zero)
                    PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, 1f, feetOnly: true);
            }
            catch (Exception e) { Warn(nameof(PlayLocation), e); }
        }

        private static void PlayLocationVolume(IntPtr self, IntPtr pos, IntPtr name, float pitch, float volume, byte longRange, IntPtr follow, IntPtr mi)
        {
            try
            {
                _origLocationVolume(self, pos, name, pitch, volume, longRange, follow, mi);
                if (_footScope && Capture && name != IntPtr.Zero)
                    PlayerSoundSync.OnLocal(IL2CPP.Il2CppStringToManaged(name), pitch, volume, feetOnly: true);
            }
            catch (Exception e) { Warn(nameof(PlayLocationVolume), e); }
        }

        private static void Footstep(IntPtr self, IntPtr mi) => RunScope(_origStep, self, mi, nameof(Footstep));
        private static void Vertical(IntPtr self, IntPtr mi) => RunScope(_origVertical, self, mi, nameof(Vertical));
        private static void Fixed(IntPtr self, IntPtr mi)
        {
            if (!BikePassenger.Riding) RunScope(_origFixed, self, mi, nameof(Fixed));
        }

        private static void RunScope(ScopeDel original, IntPtr self, IntPtr mi, string label)
        {
            bool capture = Capture;
            bool previous = _footScope;
            try
            {
                if (capture) _footScope = true;
                original(self, mi);
            }
            catch (Exception e) { Warn(label, e); }
            finally { if (capture) _footScope = previous; }
        }

        internal static void BenchSound(string name, bool stop)
        {
            var audio = AudioManager.instance;
            if (audio == null || (stop ? _origStop : _origPlay) == null)
                throw new InvalidOperationException("Player sound hook unavailable.");
            var nativeName = IL2CPP.ManagedStringToIl2Cpp(name);
            if (stop) Stop(audio.Pointer, nativeName, _stopInfo);
            else Play(audio.Pointer, nativeName, _playInfo);
        }

        private static void Warn(string action, Exception e)
        {
            if (System.Threading.Interlocked.Increment(ref _errors) > 5) return;
            try { MelonLogger.Warning($"[player sound] {action}: {e.Message}"); }
            catch (Exception) { }
        }
    }
}
